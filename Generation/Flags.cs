using System;
using System.Collections.Generic;
using System.Linq;

namespace RandomMap.Generation
{
    /// <summary>
    /// Named feature flags: every recent generator change that can be switched for an A/B without editing code.
    /// A flag is "on" when it is in GenRequest.m_Flags (mix key <c>flag.name=1</c>). A DISABLE flag (name starts with
    /// "no-") restores the exact earlier behaviour of a change; an ENABLE flag turns on opt-in new behaviour. With no
    /// flag set the generator is bit-exact with the defaults. Since 2026-12-09 C1b, FA, torrent-head-step and bucket-flood are defaults (no-bluff-fade-long,
    /// no-bank-cap-line, no-torrent-head-step, no-bucket-flood undo them), and since 2026-12-10 rail-tunnel-cross, pillar-fallback, erosion-smooth, river-edge-bend, dry-below-sea-raise, fertile-fallback,
    /// creek-sea-avoid and creek-sea-drain, tl-short-rivers, road-tunnel-cross, spring-high-pick and lake-head-fix (their no-* names undo them; no-creek-sea-avoid also disables the drain, no-creek-sea-drain keeps the avoidance only), and since 2026-12-11 retry-restore-all, exit-own-level-narrow and mix-own-streams (their no-* names undo them); their old enable names are legacy no-ops. The mod never sets any.
    /// </summary>
    public static class Flags
    {
        public const string MeanderNew = "meander-new";
        public const string RiverFlatCalm = "river-flat-calm";
        public const string NoTorrentTopup = "no-torrent-topup";
        public const string NoTunnelClampFix = "no-tunnel-clamp-fix";
        public const string NoStartNearHeadlake = "no-start-near-headlake";
        public const string NoDischargeSources = "no-discharge-sources";
        public const string NoCreekFit = "no-creek-fit";
        public const string NoMouthLift = "no-mouth-lift";
        public const string NoCreekSeaAvoid = "no-creek-sea-avoid";
        public const string NoCreekSeaDrain = "no-creek-sea-drain";
        public const string NoBluffFadeLong = "no-bluff-fade-long";
        public const string NoBankCapLine = "no-bank-cap-line";
        public const string NoTorrentHeadStep = "no-torrent-head-step";
        public const string NoBucketFlood = "no-bucket-flood";
        public const string HydroBase = "hydrobase";
        public const string HydroKeepErosion = "hydrobase-erosion";
        // Parked A1b sub-flags (reports/closed/A1b plan 2026-12-10.md), all only read with hydrobase on.
        public const string HbShore = "hb-shore";
        public const string HbLakes = "hb-lakes";
        // Rail routing (reports/closed/Rail routing items 2+6 2026-12-10.md; rail-valley-cost default since 2026-12-15).
        public const string NoRailValleyCost = "no-rail-valley-cost";
        public const string NoRailTunnelCross = "no-rail-tunnel-cross";
        public const string NoPillarFallback = "no-pillar-fallback";
        // Road tunnel lever (reports/closed/Road tunnel lever 2026-12-10.md), default since 2026-12-10.
        public const string NoRoadTunnelCross = "no-road-tunnel-cross";
        // Spring high pick (reports/closed/Spring high pick 2026-12-10.md), default since 2026-12-10.
        public const string NoSpringHighPick = "no-spring-high-pick";
        // Head lake rim kept (reports/closed/Lake heads 2026-12-10.md), default since 2026-12-10.
        public const string NoLakeHeadFix = "no-lake-head-fix";
        // Erosion smoothing (reports/closed/Erosion attribution + C2 2026-12-10.md): erosion-smooth default since 2026-12-10, erosion-lake-keep opt-in.
        public const string NoErosionSmooth = "no-erosion-smooth";
        public const string ErosionLakeKeep = "erosion-lake-keep";
        // Route-grid lake prediction and filled ground (reports/closed/Rail routing item 5 + C1 2026-12-10.md), default since 2026-12-15.
        public const string NoRouteLakes = "no-route-lakes";
        public const string NoRouteFilled = "no-route-filled";
        // River edge bend, dry-below-sea raise, and fertile fallback (reports/closed/Small fixes D1-D3 2026-12-10.md), default since 2026-12-10.
        public const string NoRiverEdgeBend = "no-river-edge-bend";
        public const string NoDryBelowSeaRaise = "no-dry-below-sea-raise";
        public const string NoFertileFallback = "no-fertile-fallback";
        // Short-river terminal lake retries (reports/closed/Erosion images + D5 2026-12-10.md), default since 2026-12-10.
        public const string NoTlShortRivers = "no-tl-short-rivers";
        // Retry restore and exit-own-level (reports/closed/Full audit 2026-12-10.md): retry-restore-all and narrow exit-own-level default since 2026-12-11,
        // wide exit-own-level stays opt-in.
        public const string NoRetryRestoreAll = "no-retry-restore-all";
        public const string ExitOwnLevel = "exit-own-level";
        public const string NoExitOwnLevelNarrow = "no-exit-own-level-narrow";
        // Independent custom-mix RNG streams (reports/closed/Full audit 2026-12-10.md), default since 2026-12-11.
        public const string NoMixOwnStreams = "no-mix-own-streams";
        // Phase 5 (Rock hardness shapes the land, 2026-12-14): rock-hardness preview opt-in, 5b-5d default since 2026-12-15.
        public const string RockHardness = "rock-hardness";
        public const string NoHardnessErosion = "no-hardness-erosion";
        public const string NoHardnessResources = "no-hardness-resources";
        public const string NoHardnessGorge = "no-hardness-gorge";
        // Phase 6 (Slopes and sediment, 2026-12-14), default since 2026-12-15.
        public const string NoSlopeDiffusion = "no-slope-diffusion";
        public const string NoValleyCatchment = "no-valley-catchment";
        public const string NoAlluvialFans = "no-alluvial-fans";
        public const string NoTalusScree = "no-talus-scree";
        // Phase 7 (Structure in the relief, 2026-12-14), default since 2026-12-15.
        public const string NoReliefRanges = "no-relief-ranges";
        public const string NoReliefBasins = "no-relief-basins";
        public const string NoReliefEscarpments = "no-relief-escarpments";
        // Phase 8 (Coast from land and rivers, 2026-12-15), default since 2026-12-15.
        public const string NoCoastMouths = "no-coast-mouths";
        public const string NoCoastHeadlands = "no-coast-headlands";
        public const string NoCoastRias = "no-coast-rias";
        public const string NoCoastArchipelago = "no-coast-archipelago";
        // Phase 9 (Climate drives water, 2026-12-15), default since 2026-12-15.
        public const string NoClimateStreams = "no-climate-streams";
        public const string NoClimateDesert = "no-climate-desert";
        public const string NoClimateGlacial = "no-climate-glacial";
        public const string NoFloodplainMeanders = "no-floodplain-meanders";
        // Phase 11 (Routing, 2026-12-15), default since 2026-12-15.
        public const string NoRouteWaterAvoid = "no-route-water-avoid";
        public const string NoRoadBridgeCost = "no-road-bridge-cost";
        public const string NoRailBridgeLimit = "no-rail-bridge-limit";
        /// <summary>Old ENABLE names (opt-in until 2026-12-09, now the default behaviour): still accepted, no effect (the generator never
        /// reads them), so old autotest lines / mix strings keep working. <see cref="LegacyNoOp"/> tells callers to log a note.</summary>
        public const string LegacyBluffFadeLong = "bluff-fade-long";
        public const string LegacyBankCapLine = "bank-cap-line";
        public const string LegacyTorrentHeadStep = "torrent-head-step";
        public const string LegacyBucketFlood = "bucket-flood";
        // Opt-in until 2026-12-10, default since (switch off with the matching no-*):
        public const string LegacyCreekSeaAvoid = "creek-sea-avoid";
        public const string LegacyCreekSeaDrain = "creek-sea-drain";
        public const string LegacyRailTunnelCross = "rail-tunnel-cross";
        public const string LegacyPillarFallback = "pillar-fallback";
        public const string LegacyErosionSmooth = "erosion-smooth";
        public const string LegacyRiverEdgeBend = "river-edge-bend";
        public const string LegacyDryBelowSeaRaise = "dry-below-sea-raise";
        public const string LegacyTlShortRivers = "tl-short-rivers";
        public const string LegacyFertileFallback = "fertile-fallback";
        public const string LegacyRoadTunnelCross = "road-tunnel-cross";
        public const string LegacySpringHighPick = "spring-high-pick";
        public const string LegacyLakeHeadFix = "lake-head-fix";
        // Opt-in until 2026-12-11, default since:
        public const string LegacyRetryRestoreAll = "retry-restore-all";
        public const string LegacyExitOwnLevelNarrow = "exit-own-level-narrow";
        public const string LegacyMixOwnStreams = "mix-own-streams";
        // Opt-in until 2026-12-15 (Phases 5-9 + 11), default since (switch off with no-*):
        public const string LegacyRailValleyCost = "rail-valley-cost";
        public const string LegacyRouteLakes = "route-lakes";
        public const string LegacyRouteFilled = "route-filled";
        public const string LegacyHardnessErosion = "hardness-erosion";
        public const string LegacyHardnessResources = "hardness-resources";
        public const string LegacyHardnessGorge = "hardness-gorge";
        public const string LegacySlopeDiffusion = "slope-diffusion";
        public const string LegacyValleyCatchment = "valley-catchment";
        public const string LegacyAlluvialFans = "alluvial-fans";
        public const string LegacyTalusScree = "talus-scree";
        public const string LegacyReliefRanges = "relief-ranges";
        public const string LegacyReliefBasins = "relief-basins";
        public const string LegacyReliefEscarpments = "relief-escarpments";
        public const string LegacyCoastMouths = "coast-mouths";
        public const string LegacyCoastHeadlands = "coast-headlands";
        public const string LegacyCoastRias = "coast-rias";
        public const string LegacyCoastArchipelago = "coast-archipelago";
        public const string LegacyClimateStreams = "climate-streams";
        public const string LegacyClimateDesert = "climate-desert";
        public const string LegacyClimateGlacial = "climate-glacial";
        public const string LegacyFloodplainMeanders = "floodplain-meanders";
        public const string LegacyRouteWaterAvoid = "route-water-avoid";
        public const string LegacyRoadBridgeCost = "road-bridge-cost";
        public const string LegacyRailBridgeLimit = "rail-bridge-limit";

        public sealed class Info
        {
            public string Name, Description;
            /// <summary>True: turns ON new behaviour (default off). False: turns OFF a recent change (default on).</summary>
            public bool Enables;
            /// <summary>Old name of a change that is now the default: accepted, does nothing.</summary>
            public bool Legacy;
            /// <summary>Not a switch: a numeric mix key listed for completeness (landshape=0..1).</summary>
            public bool Numeric;
        }

        public static readonly Info[] Known =
        {
            new Info { Name = RiverFlatCalm, Enables = true, Description = "C6 (opt-in): fine noise (micro noise, dunes) damped in the river band on low-gradient ground, so no river-side pools in noise hollows below the river level (ponds, spills)" },
            new Info { Name = MeanderNew, Enables = true, Description = "P3.1 curvature-migration Meander instead of MeanderOld (opt-in, not adopted)" },
            new Info { Name = "landshape", Numeric = true, Enables = true, Description = "P4 stream-power land shaping, numeric mix key landshape=0..1 (default 0 = off), not a flag" },
            new Info { Name = NoTorrentTopup, Description = "P3.4: short-torrent pass only when no tributary fitted (old lenient thresholds), no top-up" },
            new Info { Name = NoTunnelClampFix, Description = "P5.1: tunnel-branch river-fill clamp in FinalHeight not weighted by (1 - onRoad)" },
            new Info { Name = NoStartNearHeadlake, Description = "StartArea: tile search avoids only the head lake itself, not 3 cells around it" },
            new Info { Name = NoDischargeSources, Description = "P3.3: Hydrology.PlaceDischargeSources not called" },
            new Info { Name = NoCreekFit, Description = "Creek profile: no head start-down, no mouth trim, mouth drop floor 4 % (not 2 %), no short-torrent refusal" },
            new Info { Name = NoMouthLift, Description = "P1.D3: no minimum-grade floor lift above a sea mouth" },
            new Info { Name = NoCreekSeaAvoid, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: Creek sea-level avoidance (opt-in, NOT default: +11 pond findings): cut creeks where bed < sea+3 m within 300 m of sea water (the game water sim resets those cells below sea level) no-creek-sea-avoid also switches the drain off (the drain needs the avoidance)." },
            new Info { Name = NoCreekSeaDrain, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: Sub-flag of creek-sea-avoid (opt-in): a creek reaching the near-sea zone is not cut (no dead-end pond); its lower stretch stays as a dry drain to the river and is not probed in game. Creeks mostly inside the zone are still dropped no-creek-sea-drain keeps the avoidance and drops the drain (creeks reaching the near-sea zone are cut or dropped instead)." },
            new Info { Name = NoBluffFadeLong, Description = "C1b (default since 2026-12-09) off: head bluff fade only (w+10, w+60, d) as before, no long fade beyond 270-340 m of the spring (river-canyon findings below springs return)" },
            new Info { Name = NoBankCapLine, Description = "FA (default since 2026-12-09) off: low-bank water cap samples natural ground at {70,90,120,180,240} m only (no channel line) and lowers the water at most 8 m (not 12 m): river-spills at spring heads and wide reaches return" },
            new Info { Name = NoTorrentHeadStep, Description = "torrent-head-step (default since 2026-12-09) off: a creek bed that falls steeper than 4.5 % over 50 m within 300 m of its spring keeps its spring (a small source runs dry over such a step)" },
            new Info { Name = NoBucketFlood, Description = "bucket-flood (default since 2026-12-09) off: breach floods (Erosion DrainGrid, TraceRiver) use the exact binary heap instead of the 1 cm bucket queue (slower; parent[] order within 1 cm of height differs)" },
            new Info { Name = HydroBase, Enables = true, Description = "Parked stream-power base prototype (reports/closed/A1 prototype 2026-12-09.md): base terrain = steady-state stream power on the flow tree (HydroBase.cs), uplift from the noise land; the erosion stage is skipped (opt-in, offline experiment)" },
            new Info { Name = HbShore, Enables = true, Description = "A1b step 1 (needs hydrobase): cells draining straight into the sea keep at least their noise-land height (no -500 m delta wall at cliff coasts, no sea-level roots)" },
            new Info { Name = HbLakes, Enables = true, Description = "A1b step 2 (needs hydrobase): lake bowls are flat nodes in the flow tree (flood on the bowled land, lake cells at their outlet's height)" },
            new Info { Name = NoRailValleyCost, Description = "DEFAULT since 2026-12-15, this switch restores the old behaviour. Was: Rail routing item 2 (rail-valley-cost): route search bump term follows OptimalProfile bridge cost" },
            new Info { Name = NoRailTunnelCross, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: Rail routing item 2b (profile cost): a rail bridge above 10 m costs more per metre, so the profile tunnels deep crossings it used to bridge (opt-in; combine with or without rail-valley-cost)" },
            new Info { Name = NoRoadTunnelCross, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: Road tunnel lever (twin of the rail crossover): a road bridge above ~10 m costs more per metre in the profile search, so the profile dips lower and tunnels the ridges instead of bridging deep valleys high up" },
            new Info { Name = NoLakeHeadFix, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: Head lake rim kept: streams (creeks) stop short of the head lake's mask, and the lake may not reach within the river's own reach of a later stretch of the river that runs 2 m+ under its water (their later carving breached the rim and drained the lake dry)" },
            new Info { Name = NoSpringHighPick, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: River spring fallback: when no point of the stream passes the spring tests, the spring goes under the highest ground (45 m+ within 1.5 km, gentle, not in a hollow or notch, 4 km of stream below) instead of where the catchment first reaches the head size" },
            new Info { Name = NoErosionSmooth, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: Harvest C2: the gully cut grid (14 m cells) is sampled with a cubic B-spline instead of bilinear, removing the 14 m grid crease pattern on eroded slopes (opt-in)" },
            new Info { Name = ErosionLakeKeep, Enables = true, Description = "Harvest C2: no gully erosion within ~300 m of the head lake and terminal lake masks (fading in), so stream power does not cut a lake rim (opt-in)" },
            new Info { Name = NoPillarFallback, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: Rail routing item 6: when sliding a railway pillar off the avenue fails (70 % of the gap), drop the point (longer span) if the span still clears the avenue vertically (opt-in)" },
            new Info { Name = NoRouteLakes, Description = "DEFAULT since 2026-12-15, this switch restores the old behaviour. Was: Rail routing item 5 (route-lakes): route grid predicts lakes hydrology keeps" },
            new Info { Name = NoRouteFilled, Description = "DEFAULT since 2026-12-15, this switch restores the old behaviour. Was: Harvest C1 (route-filled): route planning ground uses predicted pit-fill level" },
            new Info { Name = NoRiverEdgeBend, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: Small fix D1: where the edge clamp (30 m inside the playable edge) pressed the river line flat against the edge, the line starts / ends at the clamp's first / last vertex instead of running along the edge into a sharp corner (river-bend findings at the edge; opt-in)" },
            new Info { Name = NoDryBelowSeaRaise, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: Small fix D2: after Hydrology, dry land below sea level that no sea water touches is raised to sea + 0.3 m (dry-below-sea findings; opt-in)" },
            new Info { Name = NoFertileFallback, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: Small fix D3: when the fertility field sums to under 50, one fertile region is placed on the flattest low land (resource-missing: fertile; opt-in)" },
            new Info { Name = NoTlShortRivers, Description = "DEFAULT since 2026-12-10, this switch restores the old behaviour. Was: D5: river into a lake asked for and no lake fits the river picked: a river that rises on the map may end in a lake too, and the other streams (up to three, heaviest first) are tried before giving up (opt-in)" },
            new Info { Name = HydroKeepErosion, Enables = true, Description = "With hydrobase: keep the erosion stage (BuildErosion) anyway" },
            new Info { Name = NoRetryRestoreAll, Legacy = true, Description = "LEGACY NO-OP: the buggy prefix-only snapshot path was removed; full retry restore is always active" },
            new Info { Name = ExitOwnLevel, Enables = true, Description = "Audit V17: a river leaving the map at its own level is lowered at most 5 m by the minimum grade, instead of as far as sea level (long flat rivers ran out in a deep canyon) (opt-in)" },
            new Info { Name = NoExitOwnLevelNarrow, Description = "DEFAULT since 2026-12-11, this switch restores the old behaviour. Was: Narrow exit-own-level: the 5 m limit applies only when the minimum grade asks for an exit below sea level (the old code then clamps to sea level and digs a canyon); rivers lowered further but staying above sea level are unchanged. No effect with exit-own-level on" },
            new Info { Name = NoMixOwnStreams, Description = "DEFAULT since 2026-12-11, this switch restores the old behaviour. Was: Audit V13: Surprise / Custom maps roll sea, land, river and lakes from a random stream each, so changing one part keeps the others' rolls for a seed (without it one shared stream: another sea type re-rolls the land, river, lakes and warp)" },
            new Info { Name = RockHardness, Enables = true, Description = "Phase 5a (opt-in debug): regional-strike rock hardness field written to the 256x256 geology preview layer when hardness-resources is off" },
            new Info { Name = NoHardnessErosion, Description = "DEFAULT since 2026-12-15 (Phase 5b): switches off rock-hardness differential denudation and dendritic V-valley erosion" },
            new Info { Name = NoHardnessResources, Description = "DEFAULT since 2026-12-15 (Phase 5c): switches off rock-hardness ore-on-ridge and oil-in-vale placement" },
            new Info { Name = NoHardnessGorge, Description = "DEFAULT since 2026-12-15 (Phase 5d): switches off narrow steep-walled hard-rock river water gaps" },
            new Info { Name = NoSlopeDiffusion, Description = "DEFAULT since 2026-12-15 (Phase 6a): switches off nonlinear hillslope creep and colluvial dimple infill" },
            new Info { Name = NoValleyCatchment, Description = "DEFAULT since 2026-12-15 (Phase 6b): switches off catchment-scaled floodplain width and alluvial terraces" },
            new Info { Name = NoAlluvialFans, Description = "DEFAULT since 2026-12-15 (Phase 6c): switches off conical mountain-front alluvial fans" },
            new Info { Name = NoTalusScree, Description = "DEFAULT since 2026-12-15 (Phase 6d): switches off angle-of-repose talus/scree aprons" },
            new Info { Name = NoReliefRanges, Description = "DEFAULT since 2026-12-15 (Phase 7a): switches off directional mountain ranges, ridges and foothill aprons" },
            new Info { Name = NoReliefBasins, Description = "DEFAULT since 2026-12-15 (Phase 7b): switches off intermontane drainage basins and regional basin slope" },
            new Info { Name = NoReliefEscarpments, Description = "DEFAULT since 2026-12-15 (Phase 7c): switches off asymmetric fault-block escarpments and tilted dip-slopes" },
            new Info { Name = NoCoastMouths, Description = "DEFAULT since 2026-12-15 (Phase 8a): switches off river-mouth sandy bay-head beaches and estuarine aprons" },
            new Info { Name = NoCoastHeadlands, Description = "DEFAULT since 2026-12-15 (Phase 8b): switches off rock-hardness headlands, bays, fractal shore detail and natural cliffs" },
            new Info { Name = NoCoastRias, Description = "DEFAULT since 2026-12-15 (Phase 8c): switches off drowned coastal valleys (rias) outside Fjords" },
            new Info { Name = NoCoastArchipelago, Description = "DEFAULT since 2026-12-15 (Phase 8d): switches off fractured strike-aligned drowned-terrain archipelagos" },
            new Info { Name = NoClimateStreams, Description = "DEFAULT since 2026-12-15 (Phase 9a): switches off region-climate tributary stream density scaling" },
            new Info { Name = NoClimateDesert, Description = "DEFAULT since 2026-12-15 (Phase 9b): switches off desert salt-pan playas and incised dry washes" },
            new Info { Name = NoClimateGlacial, Description = "DEFAULT since 2026-12-15 (Phase 9c): switches off ice-fed parabolic U-shaped glacial troughs and cirques" },
            new Info { Name = NoFloodplainMeanders, Description = "DEFAULT since 2026-12-15 (Phase 9d): switches off width-scaled Kinoshita meanders on alluvial floodplains" },
            new Info { Name = NoRouteWaterAvoid, Description = "DEFAULT since 2026-12-15 (Phase 11a): switches off rail/road water & lake avoidance and lake-level clearance" },
            new Info { Name = NoRoadBridgeCost, Description = "DEFAULT since 2026-12-15 (Phase 11b): switches off island road OptimalProfile and tall road viaduct penalties" },
            new Info { Name = NoRailBridgeLimit, Description = "DEFAULT since 2026-12-15 (Phase 11c): switches off rail viaduct-vs-tunnel crossover and candidate bridge penalties" },
            new Info { Name = LegacyBluffFadeLong, Legacy = true, Enables = true, Description = "LEGACY NO-OP: C1b is the default now (switch it off with no-bluff-fade-long)" },
            new Info { Name = LegacyBankCapLine, Legacy = true, Enables = true, Description = "LEGACY NO-OP: FA is the default now (switch it off with no-bank-cap-line)" },
            new Info { Name = LegacyTorrentHeadStep, Legacy = true, Enables = true, Description = "LEGACY NO-OP: torrent-head-step is the default now (switch it off with no-torrent-head-step)" },
            new Info { Name = LegacyBucketFlood, Legacy = true, Enables = true, Description = "LEGACY NO-OP: bucket-flood is the default now (switch it off with no-bucket-flood)" },
            new Info { Name = LegacyCreekSeaAvoid, Legacy = true, Enables = true, Description = "LEGACY NO-OP: creek-sea-avoid is the default now (switch it off with no-creek-sea-avoid)" },
            new Info { Name = LegacyCreekSeaDrain, Legacy = true, Enables = true, Description = "LEGACY NO-OP: creek-sea-drain is the default now (switch it off with no-creek-sea-drain)" },
            new Info { Name = LegacyRailTunnelCross, Legacy = true, Enables = true, Description = "LEGACY NO-OP: rail-tunnel-cross is the default now (switch it off with no-rail-tunnel-cross)" },
            new Info { Name = LegacyPillarFallback, Legacy = true, Enables = true, Description = "LEGACY NO-OP: pillar-fallback is the default now (switch it off with no-pillar-fallback)" },
            new Info { Name = LegacyErosionSmooth, Legacy = true, Enables = true, Description = "LEGACY NO-OP: erosion-smooth is the default now (switch it off with no-erosion-smooth)" },
            new Info { Name = LegacyRiverEdgeBend, Legacy = true, Enables = true, Description = "LEGACY NO-OP: river-edge-bend is the default now (switch it off with no-river-edge-bend)" },
            new Info { Name = LegacyDryBelowSeaRaise, Legacy = true, Enables = true, Description = "LEGACY NO-OP: dry-below-sea-raise is the default now (switch it off with no-dry-below-sea-raise)" },
            new Info { Name = LegacyFertileFallback, Legacy = true, Enables = true, Description = "LEGACY NO-OP: fertile-fallback is the default now (switch it off with no-fertile-fallback)" },
            new Info { Name = LegacyTlShortRivers, Legacy = true, Enables = true, Description = "LEGACY NO-OP: tl-short-rivers is the default now (switch it off with no-tl-short-rivers)" },
            new Info { Name = LegacyRoadTunnelCross, Legacy = true, Enables = true, Description = "LEGACY NO-OP: road-tunnel-cross is the default now (switch it off with no-road-tunnel-cross)" },
            new Info { Name = LegacySpringHighPick, Legacy = true, Enables = true, Description = "LEGACY NO-OP: spring-high-pick is the default now (switch it off with no-spring-high-pick)" },
            new Info { Name = LegacyLakeHeadFix, Legacy = true, Enables = true, Description = "LEGACY NO-OP: lake-head-fix is the default now (switch it off with no-lake-head-fix)" },
            new Info { Name = LegacyRetryRestoreAll, Legacy = true, Enables = true, Description = "LEGACY NO-OP: retry-restore-all is the default now (switch it off with no-retry-restore-all)" },
            new Info { Name = LegacyExitOwnLevelNarrow, Legacy = true, Enables = true, Description = "LEGACY NO-OP: exit-own-level-narrow is the default now (switch it off with no-exit-own-level-narrow)" },
            new Info { Name = LegacyMixOwnStreams, Legacy = true, Enables = true, Description = "LEGACY NO-OP: mix-own-streams is the default now (switch it off with no-mix-own-streams)" },
            new Info { Name = LegacyRailValleyCost, Legacy = true, Enables = true, Description = "LEGACY NO-OP: rail-valley-cost is the default now (switch off with no-rail-valley-cost)" },
            new Info { Name = LegacyRouteLakes, Legacy = true, Enables = true, Description = "LEGACY NO-OP: route-lakes is the default now (switch off with no-route-lakes)" },
            new Info { Name = LegacyRouteFilled, Legacy = true, Enables = true, Description = "LEGACY NO-OP: route-filled is the default now (switch off with no-route-filled)" },
            new Info { Name = LegacyHardnessErosion, Legacy = true, Enables = true, Description = "LEGACY NO-OP: hardness-erosion is the default now (switch off with no-hardness-erosion)" },
            new Info { Name = LegacyHardnessResources, Legacy = true, Enables = true, Description = "LEGACY NO-OP: hardness-resources is the default now (switch off with no-hardness-resources)" },
            new Info { Name = LegacyHardnessGorge, Legacy = true, Enables = true, Description = "LEGACY NO-OP: hardness-gorge is the default now (switch off with no-hardness-gorge)" },
            new Info { Name = LegacySlopeDiffusion, Legacy = true, Enables = true, Description = "LEGACY NO-OP: slope-diffusion is the default now (switch off with no-slope-diffusion)" },
            new Info { Name = LegacyValleyCatchment, Legacy = true, Enables = true, Description = "LEGACY NO-OP: valley-catchment is the default now (switch off with no-valley-catchment)" },
            new Info { Name = LegacyAlluvialFans, Legacy = true, Enables = true, Description = "LEGACY NO-OP: alluvial-fans is the default now (switch off with no-alluvial-fans)" },
            new Info { Name = LegacyTalusScree, Legacy = true, Enables = true, Description = "LEGACY NO-OP: talus-scree is the default now (switch off with no-talus-scree)" },
            new Info { Name = LegacyReliefRanges, Legacy = true, Enables = true, Description = "LEGACY NO-OP: relief-ranges is the default now (switch off with no-relief-ranges)" },
            new Info { Name = LegacyReliefBasins, Legacy = true, Enables = true, Description = "LEGACY NO-OP: relief-basins is the default now (switch off with no-relief-basins)" },
            new Info { Name = LegacyReliefEscarpments, Legacy = true, Enables = true, Description = "LEGACY NO-OP: relief-escarpments is the default now (switch off with no-relief-escarpments)" },
            new Info { Name = LegacyCoastMouths, Legacy = true, Enables = true, Description = "LEGACY NO-OP: coast-mouths is the default now (switch off with no-coast-mouths)" },
            new Info { Name = LegacyCoastHeadlands, Legacy = true, Enables = true, Description = "LEGACY NO-OP: coast-headlands is the default now (switch off with no-coast-headlands)" },
            new Info { Name = LegacyCoastRias, Legacy = true, Enables = true, Description = "LEGACY NO-OP: coast-rias is the default now (switch off with no-coast-rias)" },
            new Info { Name = LegacyCoastArchipelago, Legacy = true, Enables = true, Description = "LEGACY NO-OP: coast-archipelago is the default now (switch off with no-coast-archipelago)" },
            new Info { Name = LegacyClimateStreams, Legacy = true, Enables = true, Description = "LEGACY NO-OP: climate-streams is the default now (switch off with no-climate-streams)" },
            new Info { Name = LegacyClimateDesert, Legacy = true, Enables = true, Description = "LEGACY NO-OP: climate-desert is the default now (switch off with no-climate-desert)" },
            new Info { Name = LegacyClimateGlacial, Legacy = true, Enables = true, Description = "LEGACY NO-OP: climate-glacial is the default now (switch off with no-climate-glacial)" },
            new Info { Name = LegacyFloodplainMeanders, Legacy = true, Enables = true, Description = "LEGACY NO-OP: floodplain-meanders is the default now (switch off with no-floodplain-meanders)" },
            new Info { Name = LegacyRouteWaterAvoid, Legacy = true, Enables = true, Description = "LEGACY NO-OP: route-water-avoid is the default now (switch off with no-route-water-avoid)" },
            new Info { Name = LegacyRoadBridgeCost, Legacy = true, Enables = true, Description = "LEGACY NO-OP: road-bridge-cost is the default now (switch off with no-road-bridge-cost)" },
            new Info { Name = LegacyRailBridgeLimit, Legacy = true, Enables = true, Description = "LEGACY NO-OP: rail-bridge-limit is the default now (switch off with no-rail-bridge-limit)" },
        };

        private static readonly Dictionary<string, int> s_Index = Known.Select((k, i) => (k.Name, i)).ToDictionary(t => t.Name, t => t.i);

        /// <summary>Most entries <see cref="Known"/> may have: GenRequest records each flag read as one bit across two longs.</summary>
        private const int kMaxKnown = 128;

        static Flags()
        {
            // GenRequest stores bits 0..63 in m_FlagsRead0 and 64..127 in m_FlagsRead1; enforce the cap so indices never alias.
            if (Known.Length > kMaxKnown)
            {
                throw new InvalidOperationException($"Flags.Known has {Known.Length} entries, but GenRequest.m_FlagsRead holds only {kMaxKnown} bits: widen it, or remove old entries.");
            }
        }

        /// <summary>Position in <see cref="Known"/> (the bit GenRequest records a read in), -1 for a name not in the list.</summary>
        public static int IndexOf(string name) => name != null && s_Index.TryGetValue(name, out int i) ? i : -1;

        /// <summary>True for an old opt-in name that is accepted but does nothing (the change is the default now).</summary>
        public static bool LegacyNoOp(string name)
        {
            int i = IndexOf(name);
            return i >= 0 && Known[i].Legacy;
        }

        public static bool IsFlag(string name)
        {
            int i = IndexOf(name);
            return i >= 0 && !Known[i].Numeric;
        }

        public static string KnownList() => string.Join(", ", Known.Where(k => !k.Numeric).Select(k => k.Name));

        /// <summary>Throws ArgumentException (listing the known flags) for an unknown or non-flag name.</summary>
        public static string Validate(string name, string where)
        {
            string n = (name ?? "").Trim().ToLowerInvariant();
            if (!IsFlag(n))
            {
                throw new ArgumentException($"{where}: unknown flag '{name}' (known flags: {KnownList()}; landshape is a numeric key: landshape=<n>)");
            }
            return n;
        }

        private static readonly char[] kDefaultSeparators = { ' ', ',', ';', '\t' };

        /// <summary>
        /// Splits a delimited list of flag names into deduplicated lowercase <paramref name="known"/> and
        /// <paramref name="unknown"/> lists. Callers keep their own error policy (throw, warn, or collect).
        /// </summary>
        public static void ParseList(string text, List<string> known, List<string> unknown, char[] separators = null)
        {
            foreach (string raw in (text ?? string.Empty).Split(separators ?? kDefaultSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                string n = raw.Trim().ToLowerInvariant();
                if (IsFlag(n))
                {
                    if (!known.Contains(n)) { known.Add(n); }
                }
                else if (unknown != null && !unknown.Contains(n))
                {
                    unknown.Add(n);
                }
            }
        }

        public static IEnumerable<string> Lines() =>
            Known.Select(k => $"{k.Name,-24} {(k.Numeric ? "info   " : k.Legacy ? "legacy " : k.Enables ? "enables" : "disables")}  {k.Description}");
    }
}
