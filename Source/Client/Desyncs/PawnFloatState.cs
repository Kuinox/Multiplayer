using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Verse;

namespace Multiplayer.Client.Desyncs;

// Floats that drift silently: a tiny difference in a need or a hediff severity changes nothing until it crosses a
// threshold (mood >= 0.5 for random inspirations...), hours later, far from its cause. The random state can't see it.
// - Hash(map) goes into the sync opinion every map tick, so the first tick where the floats differ is a desync of its
//   own ("Pawn floats drifted"), close to the cause.
// - Record(map) keeps, for the last ChangeTicksKept map ticks, the hash and every value that changed that tick, and
//   the raw values every SnapshotInterval map ticks. Both sides of a desync report write them at the same map ticks:
//   the first tick whose hash differs, and the change lines at it, name the pawn, the need or hediff and its value.
// Spawned pawns only: AllPawns scans every container of the map and reuses shared result lists.
// Field reads only (no getters with caches, no Rand) so it can't change the simulation.
public static class PawnFloatState
{
    public const int SnapshotInterval = 250;
    private const int SnapshotsKept = 12;
    // Desyncs are noticed a few hundred map ticks after the drift (opinions are compared late and the host dumps
    // later still), so keep a margin
    private const int ChangeTicksKept = 1000;

    // A need or hediff of a pawn. Hediffs of the same def (MissingBodyPart...) are told apart by their occurrence.
    private readonly record struct Key(int pawnId, string what, int occurrence);

    private readonly record struct Change(Key key, bool hadOld, float old, bool hasNew, float value);

    private class TickChanges
    {
        public int mapTicks;
        public int hash;
        public List<Change> changes;
    }

    private class Snapshot
    {
        public int mapTicks;
        public List<(Key key, float value)> values;
    }

    private class MapRecord
    {
        public int lastMapTicks = int.MinValue;
        public Dictionary<Key, float> previous = new();
        public Dictionary<Key, float> current = new();
        public readonly Queue<TickChanges> ticks = new();
        public readonly Queue<Snapshot> snapshots = new();
    }

    private static readonly ConditionalWeakTable<Map, MapRecord> records = new();
    private static readonly Dictionary<string, int> tmpOccurrences = new();

    public static int Hash(Map map)
    {
        int hash = map.uniqueID;
        foreach (var pawn in map.mapPawns.pawnsSpawned)
        {
            hash = Gen.HashCombineInt(hash, pawn.thingIDNumber);

            if (pawn.needs?.needs is { } needs)
                foreach (var need in needs)
                    hash = Gen.HashCombineInt(Gen.HashCombineInt(hash, need.def.shortHash), FloatBits(need.curLevelInt));

            if (pawn.health?.hediffSet?.hediffs is { } hediffs)
                foreach (var hediff in hediffs)
                    hash = Gen.HashCombineInt(Gen.HashCombineInt(hash, hediff.def.shortHash), FloatBits(hediff.severityInt));
        }

        return hash;
    }

    public static void Record(Map map, int mapTicks)
    {
        var record = records.GetValue(map, _ => new MapRecord());

        // A rejoin reloads the maps; a map's clock going back means it's a new timeline
        if (mapTicks <= record.lastMapTicks)
        {
            record.ticks.Clear();
            record.snapshots.Clear();
            record.previous.Clear();
        }

        var current = record.current;
        current.Clear();
        foreach (var pawn in map.mapPawns.pawnsSpawned)
        {
            if (pawn.needs?.needs is { } needs)
                foreach (var need in needs)
                    current[new Key(pawn.thingIDNumber, need.def.defName, 0)] = need.curLevelInt;

            if (pawn.health?.hediffSet?.hediffs is { } hediffs)
            {
                tmpOccurrences.Clear();
                foreach (var hediff in hediffs)
                {
                    var name = hediff.def.defName;
                    tmpOccurrences.TryGetValue(name, out var occurrence);
                    tmpOccurrences[name] = occurrence + 1;
                    current[new Key(pawn.thingIDNumber, name, occurrence)] = hediff.severityInt;
                }
            }
        }

        // Right after a (re)load everything would show up as added: the snapshots carry the values instead
        List<Change> changes = null;
        if (record.lastMapTicks != int.MinValue && record.previous.Count > 0)
        {
            foreach (var (key, value) in current)
                if (!record.previous.TryGetValue(key, out var old))
                    (changes ??= new()).Add(new Change(key, false, 0, true, value));
                else if (FloatBits(old) != FloatBits(value))
                    (changes ??= new()).Add(new Change(key, true, old, true, value));

            foreach (var (key, old) in record.previous)
                if (!current.ContainsKey(key))
                    (changes ??= new()).Add(new Change(key, true, old, false, 0));
        }

        record.ticks.Enqueue(new TickChanges { mapTicks = mapTicks, hash = Hash(map), changes = changes });
        while (record.ticks.Count > ChangeTicksKept) record.ticks.Dequeue();

        if (mapTicks % SnapshotInterval == 0)
        {
            record.snapshots.Enqueue(new Snapshot
                { mapTicks = mapTicks, values = current.Select(kv => (kv.Key, kv.Value)).ToList() });
            while (record.snapshots.Count > SnapshotsKept) record.snapshots.Dequeue();
        }

        (record.previous, record.current) = (current, record.previous);
        record.lastMapTicks = mapTicks;
    }

    // Diffable between local and host:
    // - "map mapTicks pawn what=value..." per pawn and snapshot
    // - "map mapTicks h=hash" per tick, then "map mapTicks pawn what#n old -> new" per change at that tick
    public static string Dump()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Pawn needs and hediff severities every {SnapshotInterval} map ticks, last {SnapshotsKept} per map");
        sb.AppendLine("# map mapTicks pawn what=value...");

        foreach (var map in Find.Maps)
        {
            if (!records.TryGetValue(map, out var record)) continue;
            foreach (var snapshot in record.snapshots)
                foreach (var pawn in snapshot.values.GroupBy(v => v.key.pawnId))
                {
                    sb.Append($"{map.uniqueID} {snapshot.mapTicks} {pawn.Key}");
                    foreach (var (key, value) in pawn)
                        sb.Append($" {KeyName(key)}={value:R}");
                    sb.AppendLine();
                }
        }

        sb.AppendLine();
        sb.AppendLine($"# Every map tick, last {ChangeTicksKept} per map: the hash of the tick (the one in the sync opinion), then each value that changed during it");
        sb.AppendLine("# map mapTicks h=hash");
        sb.AppendLine("# map mapTicks pawn what#occurrence old -> new   (- = absent)");

        foreach (var map in Find.Maps)
        {
            if (!records.TryGetValue(map, out var record)) continue;
            foreach (var tick in record.ticks)
            {
                sb.AppendLine($"{map.uniqueID} {tick.mapTicks} h={tick.hash}");
                if (tick.changes == null) continue;
                foreach (var c in tick.changes.OrderBy(c => c.key.pawnId).ThenBy(c => c.key.what).ThenBy(c => c.key.occurrence))
                    sb.AppendLine($"{map.uniqueID} {tick.mapTicks} {c.key.pawnId} {c.key.what}#{c.key.occurrence} " +
                                  $"{(c.hadOld ? c.old.ToString("R") : "-")} -> {(c.hasNew ? c.value.ToString("R") : "-")}");
            }
        }

        return sb.ToString();
    }

    private static string KeyName(Key key) => key.occurrence == 0 ? key.what : $"{key.what}#{key.occurrence}";

    [StructLayout(LayoutKind.Explicit)]
    private struct FloatInt
    {
        [FieldOffset(0)] public float f;
        [FieldOffset(0)] public int i;
    }

    // Exact bits: any difference, however small, is drift
    private static int FloatBits(float f) => new FloatInt { f = f }.i;
}
