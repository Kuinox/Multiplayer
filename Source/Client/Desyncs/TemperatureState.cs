using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using Multiplayer.Client.AsyncTime;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Client.Desyncs;

// Room and outdoor temperatures, tracked like PawnFloatState: a room temperature a few ULPs off changes nothing
// until a pawn in it gets hypothermia (severity grows with the temperature) or a threshold is crossed. Desyncs
// 173-175 were exactly that, first seen as a Hypothermia severity drifting hundreds of ticks after the room did.
// - Record(map) returns a hash of every room's temperature and the map tile's cached outdoor temperature (value,
//   next refresh tick, eviction slot). It is combined into the pawn float hash, so the first map tick where a
//   temperature differs is a desync of its own.
// - It keeps, for the last ChangeTicksKept map ticks, what changed at each tick, and all rooms every SnapshotInterval.
// - Separately, it logs temperature state touched outside the simulation (not ticking, not executing a command):
//   a room temperature written, a dirty region/room rebuild, an outdoor temperature cache entry created in the
//   simulation's cache. Each one comes with a stack: one side doing that and not the other is the likely cause.
// Field reads only (Room.Temperature's getter can create an outdoor temperature cache entry) so it can't change the
// simulation.
public static class TemperatureState
{
    private const int SnapshotInterval = 250;
    private const int SnapshotsKept = 4;
    private const int ChangeTicksKept = 1000;
    private const int EventsKept = 200;

    // The outdoor temperature cache entry of a map tile: absent (slot -1) or its cached values
    private readonly record struct OutdoorCache(int slot, float outdoor, float seasonal, int needsReset);

    private readonly record struct RoomChange(long key, bool hadOld, float old, bool hasNew, float value);

    private class TickChanges
    {
        public int mapTicks;
        public int hash;
        public OutdoorCache? outdoorChange;
        public List<RoomChange> rooms;
    }

    private class Snapshot
    {
        public int mapTicks;
        public OutdoorCache outdoor;
        public List<(long key, float value)> rooms;
    }

    private class MapRecord
    {
        public int lastMapTicks = int.MinValue;
        public OutdoorCache outdoor;
        public Dictionary<long, float> previous = new();
        public Dictionary<long, float> current = new();
        public readonly Queue<TickChanges> ticks = new();
        public readonly Queue<Snapshot> snapshots = new();
    }

    private static readonly ConditionalWeakTable<Map, MapRecord> records = new();
    private static readonly Queue<string> events = new();

    public static int Record(Map map, int mapTicks)
    {
        var record = records.GetValue(map, _ => new MapRecord());

        if (mapTicks <= record.lastMapTicks)
        {
            record.ticks.Clear();
            record.snapshots.Clear();
            record.previous.Clear();
            record.lastMapTicks = int.MinValue;
        }

        var outdoor = ReadOutdoorCache(map);
        int hash = Gen.HashCombineInt(map.uniqueID, outdoor.slot);
        hash = Gen.HashCombineInt(hash, FloatBits(outdoor.outdoor));
        hash = Gen.HashCombineInt(hash, FloatBits(outdoor.seasonal));
        hash = Gen.HashCombineInt(hash, outdoor.needsReset);

        // Keyed by the room's place, not Room.ID (a static counter) nor its position in AllRooms (rebuild history):
        // the sum keeps the hash independent of the order
        var current = record.current;
        current.Clear();
        int roomsHash = 0;
        foreach (var room in map.regionGrid.allRooms)
        {
            if (room.tempTracker == null) continue;
            long key = RoomKey(map, room);
            if (key == long.MinValue) continue;
            while (current.ContainsKey(key)) key += 1L << 32;

            float temp = room.tempTracker.temperatureInt;
            current[key] = temp;
            roomsHash += Gen.HashCombineInt((int)key ^ (int)(key >> 32), FloatBits(temp));
        }
        hash = Gen.HashCombineInt(hash, roomsHash);

        if (record.lastMapTicks != int.MinValue)
        {
            TickChanges tick = null;
            if (outdoor != record.outdoor)
                (tick ??= new TickChanges()).outdoorChange = outdoor;

            var previous = record.previous;
            foreach (var (key, value) in current)
                if (!previous.TryGetValue(key, out var old))
                    ((tick ??= new TickChanges()).rooms ??= new()).Add(new RoomChange(key, false, 0, true, value));
                else if (FloatBits(old) != FloatBits(value))
                    ((tick ??= new TickChanges()).rooms ??= new()).Add(new RoomChange(key, true, old, true, value));

            foreach (var (key, old) in previous)
                if (!current.ContainsKey(key))
                    ((tick ??= new TickChanges()).rooms ??= new()).Add(new RoomChange(key, true, old, false, 0));

            tick ??= new TickChanges();
            tick.mapTicks = mapTicks;
            tick.hash = hash;
            record.ticks.Enqueue(tick);
            while (record.ticks.Count > ChangeTicksKept) record.ticks.Dequeue();
        }

        if (mapTicks % SnapshotInterval == 0)
        {
            record.snapshots.Enqueue(new Snapshot
                { mapTicks = mapTicks, outdoor = outdoor, rooms = current.Select(kv => (kv.Key, kv.Value)).ToList() });
            while (record.snapshots.Count > SnapshotsKept) record.snapshots.Dequeue();
        }

        (record.previous, record.current) = (current, record.previous);
        record.outdoor = outdoor;
        record.lastMapTicks = mapTicks;
        return hash;
    }

    // The lowest corner of the room's regions, as a cell index: stable across rebuilds of the same room
    private static long RoomKey(Map map, Room room)
    {
        int min = int.MaxValue;
        foreach (var district in room.districts)
            foreach (var region in district.regions)
            {
                var r = region.extentsClose;
                int index = map.cellIndices.CellToIndex(r.minX, r.minZ);
                if (index < min) min = index;
            }
        return min == int.MaxValue ? long.MinValue : min;
    }

    private static OutdoorCache ReadOutdoorCache(Map map)
    {
        var tile = map.Tile;
        var comp = Find.World?.tileTemperatures;
        if (comp == null || !tile.Valid) return new OutdoorCache(-1, 0, 0, 0);

        if (!comp.cache.TryGetValue(tile.LayerDef, out var arr) || tile.tileId >= arr.Length || arr[tile.tileId] is not { } data)
            return new OutdoorCache(-1, 0, 0, 0);

        int slot = comp.usedSlots.TryGetValue(tile.LayerDef, out var slots) ? slots.IndexOf(tile.tileId) : -2;
        return new OutdoorCache(slot, data.cachedOutdoorTemp, data.cachedSeasonalTemp, data.tickCachesNeedReset);
    }

    // Not ticking nor executing a command, in a loaded game (loading and reloading rebuild everything, on every side)
    private static bool OutsideSimulation =>
        Multiplayer.Client != null
        && !Multiplayer.Ticking
        && !Multiplayer.ExecutingCmds
        && !Multiplayer.reloading
        && Current.ProgramState == ProgramState.Playing;

    private static void AddEvent(Map map, string what)
    {
        int mapTicks = map?.AsyncTime()?.mapTicks ?? -1;
        var context = $"interface={Multiplayer.InInterface} longEvent={LongEventHandler.currentEvent != null} " +
                      $"timer={TickPatch.Timer}";
        var stack = new StackTrace(2, false).ToString().Replace("\n", "\n    ");
        events.Enqueue($"{map?.uniqueID ?? -1} {mapTicks} {what} {context}\n    {stack}");
        while (events.Count > EventsKept) events.Dequeue();
    }

    [HarmonyPatch(typeof(RoomTempTracker), nameof(RoomTempTracker.Temperature), MethodType.Setter)]
    static class RoomTemperatureSetPatch
    {
        static void Prefix(RoomTempTracker __instance, float value)
        {
            if (!OutsideSimulation) return;
            var map = __instance.room?.Map;
            var key = map != null ? RoomKey(map, __instance.room) : long.MinValue;
            AddEvent(map, $"room {RoomName(map, key)} temperature set {__instance.temperatureInt:R} -> {value:R}");
        }
    }

    [HarmonyPatch(typeof(RegionAndRoomUpdater), nameof(RegionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms))]
    static class RebuildPatch
    {
        // Same conditions as the method doing work; MapUpdate's call is cancelled by CancelMapManagersUpdate
        static void Prefix(RegionAndRoomUpdater __instance)
        {
            if (!OutsideSimulation || MapUpdateMarker.updating) return;
            if (__instance.working || !__instance.Enabled || !__instance.map.regionDirtyer.AnyDirty) return;
            AddEvent(__instance.map, "dirty regions and rooms rebuilt");
        }
    }

    [HarmonyPatch(typeof(TileTemperaturesComp), nameof(TileTemperaturesComp.RetrieveCachedData))]
    static class OutdoorCacheCreatedPatch
    {
        // The simulation's cache only: the interface is redirected to MultiplayerWorldComp.uiTemperatures
        static void Prefix(TileTemperaturesComp __instance, PlanetTile tile)
        {
            // InInterface calls are redirected by RetrieveCachedData_Patch
            if (!OutsideSimulation || Multiplayer.InInterface || __instance != Find.World?.tileTemperatures) return;
            if (__instance.cache.TryGetValue(tile.LayerDef, out var arr) && tile.tileId < arr.Length && arr[tile.tileId] != null)
                return;
            AddEvent(Current.Game.FindMap(tile), $"outdoor temperature cache entry missing for tile {tile}, served from the UI cache (RetrieveCachedData_Patch)");
        }
    }

    private static string RoomName(Map map, long key)
    {
        if (map == null || key == long.MinValue) return "?";
        var cell = map.cellIndices.IndexToCell((int)(key & 0xFFFFFFFF));
        int dup = (int)(key >> 32);
        return dup == 0 ? $"({cell.x},{cell.z})" : $"({cell.x},{cell.z})#{dup}";
    }

    private static string CacheText(OutdoorCache c) =>
        c.slot == -1 ? "absent" : $"slot={c.slot} outdoor={c.outdoor:R} seasonal={c.seasonal:R} needsReset={c.needsReset}";

    public static string Dump()
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine($"# Temperatures: rooms (by lowest region corner) and the map tile's outdoor temperature cache, every {SnapshotInterval} map ticks, last {SnapshotsKept} per map");
        sb.AppendLine("# T map mapTicks outdoor: slot outdoor seasonal needsReset | rooms: (x,z)=temp...");
        foreach (var map in Find.Maps)
        {
            if (!records.TryGetValue(map, out var record)) continue;
            foreach (var s in record.snapshots)
            {
                sb.Append($"T {map.uniqueID} {s.mapTicks} outdoor: {CacheText(s.outdoor)} | rooms:");
                foreach (var (key, value) in s.rooms.OrderBy(r => r.key))
                    sb.Append($" {RoomName(map, key)}={value:R}");
                sb.AppendLine();
            }
        }

        sb.AppendLine();
        sb.AppendLine($"# Temperatures every map tick, last {ChangeTicksKept} per map: the hash, then what changed");
        sb.AppendLine("# T map mapTicks h=hash");
        sb.AppendLine("# T map mapTicks outdoor <cache>  |  T map mapTicks room (x,z) old -> new   (- = absent)");
        foreach (var map in Find.Maps)
        {
            if (!records.TryGetValue(map, out var record)) continue;
            foreach (var tick in record.ticks)
            {
                sb.AppendLine($"T {map.uniqueID} {tick.mapTicks} h={tick.hash}");
                if (tick.outdoorChange is { } c)
                    sb.AppendLine($"T {map.uniqueID} {tick.mapTicks} outdoor {CacheText(c)}");
                if (tick.rooms == null) continue;
                foreach (var r in tick.rooms.OrderBy(r => r.key))
                    sb.AppendLine($"T {map.uniqueID} {tick.mapTicks} room {RoomName(map, r.key)} " +
                                  $"{(r.hadOld ? r.old.ToString("R") : "-")} -> {(r.hasNew ? r.value.ToString("R") : "-")}");
            }
        }

        sb.AppendLine();
        sb.AppendLine($"# Temperature state touched outside the simulation, last {EventsKept} (local only: the other side may have none)");
        sb.AppendLine("# map mapTicks what context, then the stack");
        foreach (var e in events)
            sb.AppendLine(e);

        return sb.ToString();
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct FloatInt
    {
        [FieldOffset(0)] public float f;
        [FieldOffset(0)] public int i;
    }

    private static int FloatBits(float f) => new FloatInt { f = f }.i;
}
