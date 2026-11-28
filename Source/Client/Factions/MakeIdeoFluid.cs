using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Client.Factions;

// Turns a player faction's primary ideoligion fluid at any point of the game (vanilla only allows it at game start),
// and brings all the faction's pawns into it.
// The faction keeps the ideoligion itself: its roles, relics, rituals and styled buildings all point at it and stay
// as they are. Other factions believing in it (an NPC faction generated with it, another player faction) are moved
// to a fixed copy, so the change doesn't touch them.
public static class MakeIdeoFluid
{
    public static bool CanMakeFluid(Faction faction, Ideo ideo) =>
        ModsConfig.IdeologyActive
        && !Find.IdeoManager.classicMode
        && ideo is { Fluid: false }
        && faction is { IsPlayer: true }
        && faction.ideos?.PrimaryIdeo == ideo;

    [SyncMethod]
    public static void MakeFluid(Faction faction, Ideo ideo)
    {
        if (!CanMakeFluid(faction, ideo)) return;

        var others = Find.FactionManager.AllFactionsListForReading
            .Where(f => f != faction && f.ideos != null && f.ideos.Has(ideo))
            .ToList();

        if (others.Count > 0)
        {
            var copy = FixedCopy(ideo);
            Find.IdeoManager.Add(copy);

            foreach (var other in others)
            {
                if (other.ideos.PrimaryIdeo == ideo)
                    other.ideos.SetPrimary(copy);
                var minor = other.ideos.IdeosMinorListForReading;
                for (int i = 0; i < minor.Count; i++)
                    if (minor[i] == ideo)
                        minor[i] = copy;
            }

            foreach (var pawn in PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead.ToList())
            {
                if (pawn.ideo?.Ideo != ideo || pawn.Faction == null || !others.Contains(pawn.Faction)) continue;

                if (pawn.Faction.IsPlayer)
                    pawn.ideo.SetIdeo(copy); // Unassigns its roles in the original
                else
                    pawn.ideo.ideo = copy; // NPCs: no history event, certainty kept
            }
        }

        ideo.Fluid = true;

        // Commands run with the issuer's faction as Faction.OfPlayer, which SetIdeo's recalculation of the faction's
        // ideoligions relies on
        foreach (var pawn in PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive.ToList())
            if (pawn.Faction == faction && pawn.ideo != null && pawn.Ideo != ideo)
                pawn.ideo.SetIdeo(ideo);

        if (Multiplayer.Client == null || TickPatch.currentExecutingCmdIssuedBySelf)
            Messages.Message("MpMakeIdeoFluidDone".Translate(ideo.name), MessageTypeDefOf.PositiveEvent, historical: false);
    }

    // A standalone copy of the ideoligion, for the factions that keep it fixed
    private static Ideo FixedCopy(Ideo ideo)
    {
        var copy = IdeoGenerator.MakeIdeo(ideo.foundation.def);
        ideo.CopyTo(copy);
        copy.initialPlayerIdeo = false;
        copy.style.ideo = copy;

        foreach (var precept in copy.PreceptsListForReading)
        {
            // CopyTo keeps the precept ids, made for a throwaway copy: two live precepts can't share one
            precept.ID = Find.UniqueIDsManager.GetNextPreceptID();

            // Role holders stay with the original
            switch (precept)
            {
                case Precept_RoleSingle single:
                    single.chosenPawn = new IdeoRoleInstance(single);
                    break;
                case Precept_RoleMulti multi:
                    multi.chosenPawns.Clear();
                    multi.chosenPawnsCache.Clear();
                    break;
            }
        }

        copy.RecachePrecepts();
        return copy;
    }
}

// A "Make fluid" button under the name of the player's primary ideoligion, in the Ideoligion tab
[HarmonyPatch(typeof(IdeoUIUtility), nameof(IdeoUIUtility.DoName))]
static class MakeIdeoFluidButtonPatch
{
    static void Postfix(ref float curY, float width, Ideo ideo, IdeoEditMode editMode)
    {
        if (editMode != IdeoEditMode.None || Current.ProgramState != ProgramState.Playing) return;
        var faction = Faction.OfPlayer;
        if (!MakeIdeoFluid.CanMakeFluid(faction, ideo)) return;

        curY += 4f;
        var rect = new Rect((width - 200f) / 2f, curY, 200f, 28f);
        TooltipHandler.TipRegion(rect, "MpMakeIdeoFluidDesc".Translate());
        if (Widgets.ButtonText(rect, "MpMakeIdeoFluid".Translate()))
        {
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                "MpMakeIdeoFluidConfirm".Translate(ideo.name),
                () => MakeIdeoFluid.MakeFluid(faction, ideo)));
        }

        curY += 32f;
    }
}
