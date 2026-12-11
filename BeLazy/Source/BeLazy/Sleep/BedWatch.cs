using System.Collections.Generic;
using BeLazy.Core;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace BeLazy.Sleep
{
    // bl-architecture.md section 13 - claim beds on return, rejoin partners.
    // Zero Harmony patches (decision 67.11): a 250-tick poll keeps the ids of
    // free colonists and colony slaves spawned on each map; an id that is
    // there now and was not at the last poll is an arrival. Save load and
    // the first sight of a map after load seed the set and count as no
    // arrival (67.12).
    public class BedWatch : GameComponent
    {
        private const int PollIntervalTicks = 250;
        private const string UseBedrollsPackageId = "Uuugggg.UseBedrolls";

        // CompAssignableToPawn.uninstalledAssignedPawns is protected: a minified
        // bed remembers who owned it and PostSpawnSetup re-assigns them.
        private static readonly AccessTools.FieldRef<CompAssignableToPawn, List<Pawn>> UninstalledOwners =
            AccessTools.FieldRefAccess<CompAssignableToPawn, List<Pawn>>("uninstalledAssignedPawns");

        private readonly Dictionary<int, HashSet<int>> lastSeen = new Dictionary<int, HashSet<int>>();

        public BedWatch(Game game)
        {
        }

        // Not saved: after a load every map is re-seeded on the first poll.
        public override void LoadedGame()
        {
            lastSeen.Clear();
        }

        public override void GameComponentTick()
        {
            if (Find.TickManager.TicksGame % PollIntervalTicks != 0)
            {
                return;
            }
            bool enabled = BeLazyMod.Settings == null || BeLazyMod.Settings.autoClaimBeds;

            var liveMaps = new HashSet<int>();
            foreach (Map map in Find.Maps)
            {
                liveMaps.Add(map.uniqueID);
                var now = new HashSet<int>();
                var pawns = new List<Pawn>();
                foreach (Pawn p in map.mapPawns.FreeColonistsSpawned)
                {
                    now.Add(p.thingIDNumber);
                    pawns.Add(p);
                }
                foreach (Pawn p in map.mapPawns.SlavesOfColonySpawned)
                {
                    if (now.Add(p.thingIDNumber))
                    {
                        pawns.Add(p);
                    }
                }
                // A carried pawn (a baby, a rescued downed colonist) is
                // despawned inside its carrier; count it as present so being
                // put down is not an arrival.
                foreach (Pawn carrier in map.mapPawns.AllPawnsSpawned)
                {
                    Pawn carried = carrier.carryTracker?.CarriedThing as Pawn;
                    if (carried != null)
                    {
                        now.Add(carried.thingIDNumber);
                    }
                }

                HashSet<int> before;
                bool seeded = lastSeen.TryGetValue(map.uniqueID, out before);
                lastSeen[map.uniqueID] = now;
                if (!seeded || !enabled || !map.IsPlayerHome)
                {
                    continue;
                }

                var arrivals = new List<Pawn>();
                foreach (Pawn p in pawns)
                {
                    if (!before.Contains(p.thingIDNumber))
                    {
                        arrivals.Add(p);
                    }
                }
                if (arrivals.Count > 0)
                {
                    Handle(map, arrivals);
                }
            }

            // Forget maps that no longer exist so a reused id cannot look seeded.
            var gone = new List<int>();
            foreach (int id in lastSeen.Keys)
            {
                if (!liveMaps.Contains(id))
                {
                    gone.Add(id);
                }
            }
            foreach (int id in gone)
            {
                lastSeen.Remove(id);
            }
        }

        // One event per poll that saw arrivals; one line per arrival and one
        // per claim, bump or handout.
        private static void Handle(Map map, List<Pawn> arrivals)
        {
            Core.Logger.Message("BedWatch: " + arrivals.Count + " arrival(s) on " + BedFixer.MapText(map));
            foreach (Pawn pawn in arrivals)
            {
                if (pawn.Dead || pawn.Destroyed || !pawn.Spawned || pawn.Map != map || pawn.ownership == null)
                {
                    continue;
                }
                string skip = BedFixer.PawnSkipReason(pawn);
                if (skip == null && pawn.IsQuestLodger())
                {
                    skip = "the pawn is a quest lodger";
                }
                if (skip != null)
                {
                    Core.Logger.Message("BedWatch: " + pawn.LabelShort + " skipped - " + skip);
                    continue;
                }
                if (!TryRejoinPartner(pawn, map))
                {
                    TryClaimFree(pawn, map);
                }
            }
        }

        // Step B, run first so a partner's bed beats a single bed.
        private static bool TryRejoinPartner(Pawn pawn, Map map)
        {
            Building_Bed current = pawn.ownership.OwnedBed;
            foreach (Pawn partner in BedFixer.PartnersOf(pawn, map))
            {
                Building_Bed bed = partner.ownership?.OwnedBed;
                if (bed == null || bed.Map != map || bed.SleepingSlotsCount < 2)
                {
                    continue;
                }
                if (bed == current)
                {
                    // Already sharing the partner's bed.
                    return true;
                }

                Pawn bumped = null;
                string why = BedFixer.BedUnfit(pawn, bed, map, null, null);
                if (why == "no free slot")
                {
                    bumped = FindBumpable(pawn, partner, bed);
                    if (bumped == null)
                    {
                        Core.Logger.Message("BedWatch: " + pawn.LabelShort + " cannot rejoin " + partner.LabelShort + " in "
                            + Describe(bed) + " - full, nobody bumpable");
                        continue;
                    }
                    var tmp = new HashSet<Pawn> { bumped };
                    why = BedFixer.BedUnfit(pawn, bed, map, null, tmp);
                }
                if (why != null)
                {
                    Core.Logger.Message("BedWatch: " + pawn.LabelShort + " cannot rejoin " + partner.LabelShort + " in "
                        + Describe(bed) + " - " + why);
                    continue;
                }

                if (bumped != null)
                {
                    bumped.ownership.UnclaimBed();
                    Core.Logger.Message("BedWatch: BUMP " + bumped.LabelShort + " out of " + Describe(bed)
                        + " - reason: " + pawn.LabelShort + " rejoins partner " + partner.LabelShort);
                }
                string old = current == null ? "no bed" : Describe(current);
                if (pawn.ownership.ClaimBedIfNonMedical(bed))
                {
                    bed.NotifyRoomAssignedPawnsChanged();
                    Core.Logger.Message("BedWatch: CLAIM " + pawn.LabelShort + " -> " + Describe(bed)
                        + " - reason: rejoins partner " + partner.LabelShort + " (left " + old + ")");
                    if (bumped != null)
                    {
                        Rehome(bumped, map);
                    }
                    return true;
                }
                Core.Logger.Message("BedWatch: " + pawn.LabelShort + " claim of " + Describe(bed) + " refused by the game");
                if (bumped != null)
                {
                    // The bump already happened; give the bed back.
                    bumped.ownership.ClaimBedIfNonMedical(bed);
                }
            }
            return false;
        }

        // The co-owner to bump from the partner's full double bed: not the
        // pawn, not the partner, not a love partner of either (67.1, 67.8).
        private static Pawn FindBumpable(Pawn pawn, Pawn partner, Building_Bed bed)
        {
            foreach (Pawn owner in bed.OwnersForReading)
            {
                if (owner == null || owner == pawn || owner == partner || owner.Dead || owner.Destroyed
                    || BedFixer.IsLovePartner(owner, pawn) || BedFixer.IsLovePartner(pawn, owner)
                    || BedFixer.IsLovePartner(owner, partner) || BedFixer.IsLovePartner(partner, owner)
                    || BedFixer.DropsDownedSleeper(bed, owner))
                {
                    continue;
                }
                return owner;
            }
            return null;
        }

        // Step A: a free bed, nearest the partner (67.2).
        private static void TryClaimFree(Pawn pawn, Map map)
        {
            Building_Bed current = pawn.ownership.OwnedBed;
            string reason;
            if (current == null)
            {
                reason = "no bed";
            }
            else if (current.Map != map)
            {
                reason = "owned bed is on another map";
            }
            else if (IsBedroll(current))
            {
                // 67.5: claim a real bed; the bedroll stays Use Bedrolls' to pick up.
                reason = "owned bed is a bedroll";
            }
            else
            {
                return;
            }

            IntVec3 anchor = pawn.Position;
            string anchorText = "the pawn";
            List<Pawn> partners = BedFixer.PartnersOf(pawn, map);
            if (partners.Count > 0)
            {
                Pawn p0 = partners[0];
                anchor = p0.ownership?.OwnedBed != null && p0.ownership.OwnedBed.Map == map
                    ? p0.ownership.OwnedBed.Position : p0.Position;
                anchorText = "partner " + p0.LabelShort;
            }

            Building_Bed best = FindFreeBed(pawn, map, anchor, current);
            if (best == null)
            {
                Core.Logger.Message("BedWatch: " + pawn.LabelShort + " (" + reason + ") - no free bed to claim");
                return;
            }
            if (pawn.ownership.ClaimBedIfNonMedical(best))
            {
                best.NotifyRoomAssignedPawnsChanged();
                Core.Logger.Message("BedWatch: CLAIM " + pawn.LabelShort + " -> " + Describe(best)
                    + " - reason: " + reason + ", free bed nearest " + anchorText);
            }
            else
            {
                Core.Logger.Message("BedWatch: " + pawn.LabelShort + " claim of " + Describe(best) + " refused by the game");
            }
        }

        private static Building_Bed FindFreeBed(Pawn pawn, Map map, IntVec3 anchor, Building_Bed exclude)
        {
            Building_Bed best = null;
            int bestDist = int.MaxValue;
            List<string> passed = null;
            foreach (Building_Bed bed in map.listerBuildings.AllBuildingsColonistOfClass<Building_Bed>())
            {
                if (bed == exclude || IsBedroll(bed) || BedFixer.BedUnfit(pawn, bed, map, null, null) != null)
                {
                    continue;
                }
                // 67.7: a free slot beside an owner whose love partner is away
                // is that partner's.
                string keptFor = SlotKeptForAwayPartner(bed, map);
                if (keptFor != null)
                {
                    if (passed == null)
                    {
                        passed = new List<string>();
                    }
                    passed.Add(Describe(bed) + " (for " + keptFor + ")");
                    continue;
                }
                int d = (bed.Position - anchor).LengthHorizontalSquared;
                if (d < bestDist)
                {
                    bestDist = d;
                    best = bed;
                }
            }
            if (passed != null)
            {
                // One line per search, not per bed.
                Core.Logger.Message("BedWatch: " + pawn.LabelShort + " passes over " + passed.Count
                    + " bed(s) with a slot kept for an away partner: " + string.Join(", ", passed));
            }
            return best;
        }

        private static string SlotKeptForAwayPartner(Building_Bed bed, Map map)
        {
            if (bed.SleepingSlotsCount < 2)
            {
                return null;
            }
            foreach (Pawn owner in bed.OwnersForReading)
            {
                if (owner == null || owner.relations == null)
                {
                    continue;
                }
                foreach (DirectPawnRelation rel in owner.relations.DirectRelations)
                {
                    Pawn other = rel.otherPawn;
                    if (!LovePartnerRelationUtility.IsLovePartnerRelation(rel.def) || other == null || other.Dead
                        || other.Destroyed || bed.OwnersForReading.Contains(other)
                        || !(other.IsFreeColonist || other.IsSlaveOfColony))
                    {
                        continue;
                    }
                    if (!(other.Spawned && other.Map == map))
                    {
                        return other.LabelShort;
                    }
                }
            }
            return null;
        }

        // 67.8: a bumped pawn claims a free bed, else an unowned bedroll
        // lying in a stockpile on the map, else stays bedless.
        private static void Rehome(Pawn pawn, Map map)
        {
            if (pawn.Dead || pawn.Destroyed || !pawn.Spawned || pawn.Map != map)
            {
                Core.Logger.Message("BedWatch: bumped " + pawn.LabelShort + " is away - will claim a bed on return");
                return;
            }
            Building_Bed free = FindFreeBed(pawn, map, pawn.Position, null);
            if (free != null && pawn.ownership.ClaimBedIfNonMedical(free))
            {
                free.NotifyRoomAssignedPawnsChanged();
                Core.Logger.Message("BedWatch: CLAIM " + pawn.LabelShort + " -> " + Describe(free)
                    + " - reason: bumped, nearest free bed");
                return;
            }

            if (pawn.inventory != null && ModLister.GetActiveModWithIdentifier(UseBedrollsPackageId, true) != null)
            {
                Thing roll = FindStockpileBedroll(pawn, map);
                if (roll != null)
                {
                    IntVec3 at = roll.Position;
                    roll.DeSpawn();
                    if (pawn.inventory.innerContainer.TryAdd(roll, false))
                    {
                        Core.Logger.Message("BedWatch: HANDOUT " + roll.LabelCap + " from the stockpile at " + at
                            + " to " + pawn.LabelShort + " - reason: bumped, no free bed");
                        return;
                    }
                    GenSpawn.Spawn(roll, at, map);
                    Core.Logger.Message("BedWatch: handout of " + roll.LabelCap + " to " + pawn.LabelShort
                        + " failed (inventory refused); put back at " + at);
                }
            }
            Core.Logger.Message("BedWatch: " + pawn.LabelShort + " is bedless - bumped, no free bed and no stockpiled bedroll");
        }

        private static Thing FindStockpileBedroll(Pawn pawn, Map map)
        {
            Thing best = null;
            int bestDist = int.MaxValue;
            foreach (Thing t in map.listerThings.ThingsInGroup(ThingRequestGroup.MinifiedThing))
            {
                var mini = t as MinifiedThing;
                var inner = mini?.InnerThing as Building_Bed;
                if (inner == null || !IsBedroll(inner) || !t.Spawned || t.GetSlotGroup() == null
                    || RemembersOwner(inner)
                    || t.IsForbidden(pawn) || !RestUtility.CanUseBedEver(pawn, inner.def)
                    || !pawn.CanReserveAndReach(t, PathEndMode.Touch, Danger.Some))
                {
                    continue;
                }
                int d = (t.Position - pawn.Position).LengthHorizontalSquared;
                if (d < bestDist)
                {
                    bestDist = d;
                    best = t;
                }
            }
            return best;
        }

        // 67.8 "unowned": a minified bed still remembering a living owner is
        // that owner's, re-assigned to them when placed.
        private static bool RemembersOwner(Building_Bed bed)
        {
            CompAssignableToPawn comp = bed.CompAssignableToPawn;
            if (comp == null)
            {
                return false;
            }
            List<Pawn> owners = UninstalledOwners(comp);
            if (owners == null)
            {
                return false;
            }
            foreach (Pawn o in owners)
            {
                if (o != null && !o.Dead && !o.Destroyed)
                {
                    return true;
                }
            }
            return false;
        }

        // Core's two bedroll defs (bl-architecture.md 3.7).
        private static bool IsBedroll(Building_Bed bed)
        {
            string n = bed.def.defName;
            return n == "Bedroll" || n == "BedrollDouble";
        }

        private static string Describe(Building_Bed bed)
        {
            return (bed.LabelShort ?? "bed") + " " + bed.Position;
        }
    }
}
