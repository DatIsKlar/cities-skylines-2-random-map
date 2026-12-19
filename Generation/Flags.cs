using System;
using System.Collections.Generic;
using System.Linq;

namespace RandomMap.Generation
{
    /// <summary>
    /// Named feature flags for A/B runs: a flag is "on" when it is in GenRequest.m_Flags (mix key <c>flag.name=1</c>). Enable flags turn on opt-in behaviour;
    /// "no-*" flags switch a default behaviour off again; the old enable names of changes that are now default are accepted but do nothing (<see cref="LegacyNoOp"/>).
    /// </summary>
    public static class Flags
    {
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
        public const string NoCoastLagoons = "no-coast-lagoons";
        // Phase 9 (Climate drives water, 2026-12-15), default since 2026-12-15.
        public const string NoClimateStreams = "no-climate-streams";
        public const string NoClimateDesert = "no-climate-desert";
        public const string NoClimateGlacial = "no-climate-glacial";
        public const string NoFloodplainMeanders = "no-floodplain-meanders";
        // Post-Phase-11 polish (2026-12-15): world backdrop, border forest fade, procedural rocks & painted surfaces.
        public const string NoWorldBackdrop = "no-world-backdrop";
        public const string NoBorderForestFade = "no-border-forest-fade";
        public const string NoProceduralRocks = "no-procedural-rocks";
        public const string NoPaintedSurfaces = "no-painted-surfaces";

        /// <summary>
        /// Retired ENABLE names and historical bugfix/micro-bandaid flags that are now permanent default behaviour (or
        /// retired experiments). Kept out of <see cref="Known"/> so they consume zero <see cref="GenRequest"/>
        /// flag-read bit slots while still being accepted as logged no-ops by old autotest lines and scripts.
        /// </summary>
        private static readonly HashSet<string> s_LegacyNoOps = new HashSet<string>(StringComparer.Ordinal)
        {
            "bluff-fade-long", "bank-cap-line", "torrent-head-step", "bucket-flood",
            "creek-sea-avoid", "creek-sea-drain", "rail-tunnel-cross", "pillar-fallback",
            "erosion-smooth", "river-edge-bend", "dry-below-sea-raise", "tl-short-rivers",
            "fertile-fallback", "road-tunnel-cross", "spring-high-pick", "lake-head-fix",
            "retry-restore-all", "no-retry-restore-all", "exit-own-level-narrow", "mix-own-streams",
            "rail-valley-cost", "route-lakes", "route-filled",
            "hardness-erosion", "hardness-resources", "hardness-gorge",
            "slope-diffusion", "valley-catchment", "alluvial-fans", "talus-scree",
            "relief-ranges", "relief-basins", "relief-escarpments",
            "coast-mouths", "coast-headlands", "coast-rias", "coast-archipelago",
            "climate-streams", "climate-desert", "climate-glacial", "floodplain-meanders",
            "route-water-avoid", "road-bridge-cost", "rail-bridge-limit",
            "world-backdrop", "border-forest-fade",
            "procedural-rocks", "painted-surfaces",
            "route-polish", "coast-lagoons",
            // Retired micro-bandaid & obsolete pre-Nature-First flags (2026-12-18 M1):
            "meander-new", "river-flat-calm", "no-torrent-topup", "no-tunnel-clamp-fix",
            "no-start-near-headlake", "no-discharge-sources", "no-creek-fit", "no-mouth-lift",
            "no-creek-sea-avoid", "no-creek-sea-drain", "no-bluff-fade-long", "no-bank-cap-line",
            "no-torrent-head-step", "no-bucket-flood", "no-rail-valley-cost", "no-rail-tunnel-cross",
            "no-road-tunnel-cross", "no-pillar-fallback", "no-lake-head-fix", "no-spring-high-pick",
            "no-erosion-smooth", "erosion-lake-keep", "no-route-lakes", "no-route-filled",
            "no-river-edge-bend", "no-dry-below-sea-raise", "no-fertile-fallback", "no-tl-short-rivers",
            "exit-own-level", "no-exit-own-level-narrow", "no-mix-own-streams",
            "no-route-water-avoid", "no-road-bridge-cost", "no-rail-bridge-limit", "no-route-polish",
        };

        public sealed class Info
        {
            public string Name, Description;
            /// <summary>True: turns ON new behaviour (default off). False: turns OFF a recent change (default on).</summary>
            public bool Enables;
            /// <summary>Not a switch: a numeric mix key listed for completeness (landshape=0..1).</summary>
            public bool Numeric;
        }

        public static readonly Info[] Known =
        {
            new Info { Name = "landshape", Numeric = true, Enables = true, Description = "P4 stream-power land shaping, numeric mix key landshape=0..1 (default 0 = off), not a flag" },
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
            new Info { Name = NoCoastLagoons, Description = "Track 4.2 (2026-12-16): disable coastal barrier spits, sandy barrier islands and sheltered lagoons on gentle/flat depositional coasts" },
            new Info { Name = NoClimateStreams, Description = "DEFAULT since 2026-12-15 (Phase 9a): switches off region-climate tributary stream density scaling" },
            new Info { Name = NoClimateDesert, Description = "DEFAULT since 2026-12-15 (Phase 9b): switches off desert salt-pan playas and incised dry washes" },
            new Info { Name = NoClimateGlacial, Description = "DEFAULT since 2026-12-15 (Phase 9c): switches off ice-fed parabolic U-shaped glacial troughs and cirques" },
            new Info { Name = NoFloodplainMeanders, Description = "DEFAULT since 2026-12-15 (Phase 9d): switches off width-scaled Kinoshita meanders on alluvial floodplains" },
            new Info { Name = NoWorldBackdrop, Description = "Track 1a (2026-12-15): disable full-octave eroded world backdrop & C1 delta border blend (restore old lod:true 300 m clamp)" },
            new Info { Name = NoBorderForestFade, Description = "Track 1b (2026-12-15): disable organic forest density fade near the playable ±7168 m border" },
            new Info { Name = NoProceduralRocks, Description = "Track 3a (2026-12-15): disable geology-driven procedural rock/boulder placement (keep thinning base-map rocks instead)" },
            new Info { Name = NoPaintedSurfaces, Description = "Track 3b (2026-12-15): disable painted Extra1..4 terrain surfaces (clear m_UserSplatmap instead)" },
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
        public static bool LegacyNoOp(string name) => name != null && s_LegacyNoOps.Contains(name);

        public static bool IsFlag(string name)
        {
            if (name != null && s_LegacyNoOps.Contains(name))
            {
                return true;
            }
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
            Known.Select(k => $"{k.Name,-24} {(k.Numeric ? "info   " : k.Enables ? "enables" : "disables")}  {k.Description}");
    }
}
