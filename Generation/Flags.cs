using System;
using System.Collections.Generic;
using System.Linq;

namespace RandomMap.Generation
{
    /// <summary>
    /// Named feature flags: a flag is "on" when it is in GenRequest.m_Flags (mix key <c>flag.name=1</c>).
    /// Completed-phase switches and retired experiments live in <see cref="s_LegacyNoOps"/> so older scripts and
    /// autotest lines remain accepted as logged no-ops.
    /// </summary>
    public static class Flags
    {
        // Active runtime switches (used by RandomMapUISystem 2D previews and SelfTest).
        public const string NoProceduralRocks = "no-procedural-rocks";
        public const string NoPaintedSurfaces = "no-painted-surfaces";

        /// <summary>
        /// Retired ENABLE/NO-* names from completed phases and historical experiments. Kept out of <see cref="Known"/>
        /// so they consume zero <see cref="GenRequest"/> flag-read bit slots while still being accepted as logged
        /// no-ops by old autotest lines and scripts.
        /// </summary>
        private static readonly HashSet<string> s_LegacyNoOps = new HashSet<string>(StringComparer.Ordinal)
        {
            "bluff-fade-long", "bank-cap-line", "torrent-head-step", "bucket-flood",
            "creek-sea-avoid", "creek-sea-drain", "rail-tunnel-cross", "pillar-fallback",
            "erosion-smooth", "river-edge-bend", "dry-below-sea-raise", "tl-short-rivers",
            "fertile-fallback", "road-tunnel-cross", "spring-high-pick", "lake-head-fix",
            "retry-restore-all", "no-retry-restore-all", "exit-own-level-narrow", "mix-own-streams",
            "rail-valley-cost", "route-lakes", "route-filled",
            "rock-hardness",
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
            // Retired completed-phase switches (2026-12-19 final audit D1):
            "no-hardness-erosion", "no-hardness-resources", "no-hardness-gorge",
            "no-slope-diffusion", "no-valley-catchment", "no-alluvial-fans", "no-talus-scree",
            "no-relief-ranges", "no-relief-basins", "no-relief-escarpments",
            "no-coast-mouths", "no-coast-headlands", "no-coast-rias", "no-coast-archipelago", "no-coast-lagoons",
            "no-climate-streams", "no-climate-desert", "no-climate-glacial", "no-floodplain-meanders",
            "no-world-backdrop", "no-border-forest-fade",
        };

        public sealed class Info
        {
            public string Name, Description;
            /// <summary>True: turns ON new behaviour (default off). False: turns OFF a default behaviour.</summary>
            public bool Enables;
        }

        public static readonly Info[] Known =
        {
            new Info { Name = NoProceduralRocks, Description = "Disable geology-driven procedural rock/boulder placement (used by 2D UI preview)" },
            new Info { Name = NoPaintedSurfaces, Description = "Disable painted Extra1..4 terrain surfaces (used by 2D UI preview)" },
        };

        private static readonly Dictionary<string, int> s_Index = Known.Select((k, i) => (k.Name, i)).ToDictionary(t => t.Name, t => t.i);

        /// <summary>Most entries <see cref="Known"/> may have: GenRequest records each flag read as one bit in a long.</summary>
        private const int kMaxKnown = 64;

        static Flags()
        {
            if (Known.Length > kMaxKnown)
            {
                throw new InvalidOperationException($"Flags.Known has {Known.Length} entries, but GenRequest.m_FlagsRead holds only {kMaxKnown} bits: widen it, or remove old entries.");
            }
        }

        /// <summary>Position in <see cref="Known"/> (the bit GenRequest records a read in), -1 for a name not in the list.</summary>
        public static int IndexOf(string name) => name != null && s_Index.TryGetValue(name, out int i) ? i : -1;

        /// <summary>True for a retired flag name that is accepted as a logged no-op.</summary>
        public static bool LegacyNoOp(string name) => name != null && s_LegacyNoOps.Contains(name);

        public static bool IsFlag(string name)
        {
            if (name != null && s_LegacyNoOps.Contains(name))
            {
                return true;
            }
            return IndexOf(name) >= 0;
        }

        public static string KnownList() => string.Join(", ", Known.Select(k => k.Name));

        /// <summary>Throws ArgumentException (listing the known flags) for an unknown name.</summary>
        public static string Validate(string name, string where)
        {
            string n = (name ?? "").Trim().ToLowerInvariant();
            if (!IsFlag(n))
            {
                throw new ArgumentException($"{where}: unknown flag '{name}' (known flags: {KnownList()})");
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
            Known.Select(k => $"{k.Name,-24} {(k.Enables ? "enables" : "disables")}  {k.Description}");
    }
}
