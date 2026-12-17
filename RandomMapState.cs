#if DEV_BUILD
using System.Collections.Generic;
#endif
using RandomMap.Generation;

namespace RandomMap
{
    public sealed class PendingMap
    {
        public MapStyle m_Style;
        public int m_Seed;
        public string m_TemplateName;
        /// <summary>Custom style only: the mix's parts, as set when the game was started.</summary>
        public SeaChoice m_Sea;
        public LandChoice m_Land;
        public RiverChoice m_River;
        public LakeChoice m_Lakes;
        /// <summary>Region (climate, trees, terrain tendencies) as set when the game was started; Random rolled by the generator.</summary>
        public RegionChoice m_Region;
        public StreamChoice m_Streams;
        /// <summary>Also the new city's map name, which is how the load system recognises it.</summary>
        public string m_DisplayName;
    }

    public static class RandomMapState
    {
        public static PendingMap Pending;

#if DEV_BUILD
        /// <summary>Flags the self-test line of the running map sets (tokens flag.name=1); added to the options field's.</summary>
        public static readonly List<string> AutoTestFlags = new List<string>();

        /// <summary>Splits flag names on spaces, commas and semicolons; known ones go to <paramref name="known"/>, the rest to <paramref name="unknown"/>.</summary>
        public static void ParseFlags(string text, List<string> known, List<string> unknown) =>
            RandomMap.Generation.Flags.ParseList(text, known, unknown);

        /// <summary>Self-test look=x,z: world point the extra screenshots aim at (set per map, null = none).</summary>
        public static float[] AutoTestLook;

        /// <summary>
        /// Self-test fail=name (set per map, null = none): where the load is forced to fail, so the test can check
        /// what survives. "none" forces nothing but checks the same expectations for a load that succeeds.
        /// </summary>
        public static string AutoTestFail;
        /// <summary>Test switch for rebuilding base connections, set only by the dev-build self-test.</summary>
        public static bool ExperimentRebuildConnections;

        /// <summary>Points the self-test re-measures in game once the map is running.</summary>
        public static readonly List<CheckPoint> LastChecks = new List<CheckPoint>();

        /// <summary>Where the last random map's river enters the map or rises (x, z), or null.</summary>
        public static float[] LastRiverInflow;

        /// <summary>
        /// Deepest point of the last map's head or end lake and its level above sea (x, z, level), or null.
        /// </summary>
        public static float[] LastRiverLake;
        /// <summary>A point on the first tributary (x, z, water height), or null without one.</summary>
        public static float[] LastCreek;
        /// <summary>First tributary confluence point (x, z) for close-up autotest framing.</summary>
        public static float[] LastConfluenceShot;
        /// <summary>River crossing the playable border (x, z) for close-up autotest framing.</summary>
        public static float[] LastBorderRiverShot;
        /// <summary>Worst road/rail Ground fill point (x, z) for close-up autotest framing.</summary>
        public static float[] LastWorstFillShot;
        /// <summary>River probes OUTSIDE the playable square (±7168 m): (x, z, expected surface) for WaterBackdropTexture readback.</summary>
        public static readonly List<float[]> LastBackdropRiverProbes = new List<float[]>();
        /// <summary>Resolved region of the last generated random map (for climate-aware snow audit).</summary>
        public static RegionChoice LastRegion;

        /// <summary>
        /// The last map's planned water for the self-test table: (kind 0 = lake/river source, 1 = river line point
        /// every 500 m; x; z; planned absolute surface).
        /// </summary>
        public static readonly List<float[]> LastWaterPlan = new List<float[]>();

        /// <summary>Where the last random map's railway crosses over the avenue (x, z), or null.</summary>
        public static float[] LastRailCrossing;

        /// <summary>Centre of the last random map's chosen starting tiles (x, z), or null when the base map's were kept.</summary>
        public static float[] LastStartCentre;
#endif

        /// <summary>Build the mod's own connections instead of keeping the base map's.</summary>
        public static bool OwnConnections;
    }

#if DEV_BUILD
    // Wire formats across tools stay as-is: Preview TSV uses "findings"; autotest logs "CheckKind"/"checks_ok".
    public enum CheckKind
    {
        Sea,
        Lake,
        Dry,
        Road,
        /// <summary>On the river channel between sources: should hold water.</summary>
        River,
        /// <summary>150 m beside the river: should stay dry (no flooding).</summary>
        Bank,
        /// <summary>On a tributary's channel: should hold some water.</summary>
        Creek,
        /// <summary>At a tributary's mouth/confluence (0-50 m upstream of the parent bank): must connect without a dirt dam.</summary>
        CreekMouth,
        /// <summary>50 m beside a tributary: should stay dry.</summary>
        CreekBank,
    }

    public struct CheckPoint
    {
        public CheckKind m_Kind;
        public float m_X, m_Z;
        /// <summary>Road: the road's ground height; Sea/Lake: the expected water surface.</summary>
        public float m_Y;
    }
#endif
}
