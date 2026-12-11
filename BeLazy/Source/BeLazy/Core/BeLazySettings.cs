using UnityEngine;
using Verse;

namespace BeLazy.Core
{
    // One setting, per bl-architecture.md section 6 and section 8 ("It does
    // not add a settings screen beyond verbose logging"). Same shape as
    // RimWarOdds/Core/RimWarOddsSettings.cs.
    public class BeLazySettings : ModSettings
    {
        public bool verboseLogging = true;
        public bool bedAlertEnabled = true;
        public bool autoClaimBeds = true;

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref verboseLogging, "verboseLogging", true);
            Scribe_Values.Look(ref bedAlertEnabled, "bedAlertEnabled", true);
            Scribe_Values.Look(ref autoClaimBeds, "autoClaimBeds", true);

            // Same trap RimWar Odds' settings hit - a saved "on" reads as
            // off until the settings window is opened unless it is synced
            // on load too.
            Logger.VerboseLogging = verboseLogging;
        }

        public void DoWindowContents(Rect inRect)
        {
            var listing = new Listing_Standard();
            listing.Begin(inRect);

            listing.CheckboxLabeled("Verbose logging", ref verboseLogging,
                "Writes [BeLazy] lines to the log. Off unless you're chasing something.");
            Logger.VerboseLogging = verboseLogging;

            listing.CheckboxLabeled("Bed problems alert", ref bedAlertEnabled,
                "Alert listing colonists on the current map with no owned bed, or one outdoors or on another map.");

            listing.CheckboxLabeled("Claim beds on return", ref autoClaimBeds,
                "When a colonist or slave arrives on a map, claim a free bed and rejoin a partner's double bed (bl-architecture.md 13).");

            listing.End();
        }
    }
}
