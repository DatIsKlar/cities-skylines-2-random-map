using System;
using System.Collections.Generic;
using System.IO;

namespace RandomMap.Generation
{
    public enum MapStyle
    {
        Island = 0,
        Coast = 1,
        RiverValley = 2,
        Mountains = 3,
        Lakes = 4,
        Surprise = 5,
        Archipelago = 6,
        /// <summary>The generator panel's own mix: GenRequest.m_Sea/m_Land/m_River/m_Lakes, each chosen or random.</summary>
        Custom = 7,
    }

    /// <summary>The parts of a custom mix (map generator panel); Random lets the seed decide, as Surprise Me does.</summary>
    public enum SeaChoice
    {
        Random = 0,
        None = 1,
        Coast = 2,
        Island = 3,
        Archipelago = 4,
    }

    public enum LandChoice
    {
        Random = 0,
        Flat = 1,
        Gentle = 2,
        Hilly = 3,
        Mountainous = 4,
    }

    /// <summary>How many streams join the river: tributaries, head streams, side streams.</summary>
    public enum StreamChoice
    {
        Normal = 0,
        None = 1,
        Few = 2,
        /// <summary>A land of streams and wetland: about twice as many, with more branches.</summary>
        Many = 3,
    }

    public enum RiverChoice
    {
        Random = 0,
        None = 1,
        FlowingThrough = 2,
        FromTheHills = 3,
        /// <summary>Rises on the map out of a lake: a hollow on its course, or one dug at its head.</summary>
        FromALake = 4,
        /// <summary>Flows in from beyond the map and ends in a big lake on it.</summary>
        IntoALake = 5,
    }

    public enum LakeChoice
    {
        Random = 0,
        None = 1,
        Few = 2,
        Many = 3,
    }

    public enum ConstraintKind
    {
        /// <summary>Road or track at grade: the ground has to meet it.</summary>
        Ground,
        /// <summary>Bridge or elevated section: the ground must stay below it.</summary>
        Elevated,
        /// <summary>Tunnel: the ground must stay above it.</summary>
        Tunnel,
        /// <summary>Ship lane: needs navigable sea under it.</summary>
        Water,
        /// <summary>
        /// Shallow cutting (the game digs the trench): ground untouched, but no lake may rise above the net.
        /// </summary>
        Cut,
    }

    /// <summary>One straight piece of an existing net the new terrain has to respect.</summary>
    public struct Constraint
    {
        public ConstraintKind m_Kind;
        public float m_X0, m_Z0, m_Y0;
        public float m_X1, m_Z1, m_Y1;
        public float m_HalfWidth;
        /// <summary>Tunnel only: ground kept this far above the tunnel (0 = the default 15 m).</summary>
        public float m_Cover;
    }

    /// <summary>
    /// Everything the generator needs. World metres: playable square [-7168, 7168], world map [-28672, 28672].
    /// Heights are absolute world Y.
    /// </summary>
    public sealed class GenRequest
    {
        public const float kPlayableHalf = 7168f;
        public const float kWorldHalf = 28672f;

        /// <summary>
        /// Canonical filename stem for a dumped base-map request TSV, shared by RandomMapLoadSystem.DumpRequest
        /// and Preview/MapSpec.BaseFile so writer and reader agree on spaces, hyphens, and invalid characters.
        /// </summary>
        public static string SanitizeBaseName(string name) =>
            string.Join("_", (name ?? string.Empty).Trim().Split(Path.GetInvalidFileNameChars())).Replace(' ', '_').Replace('-', '_');

        public int m_Seed;
        public MapStyle m_Style;

        /// <summary>Custom style only: the mix's parts.</summary>
        public SeaChoice m_Sea;
        public LandChoice m_Land;
        public RiverChoice m_River;
        public LakeChoice m_Lakes;

        /// <summary>Region the map is modelled on (climate, trees, terrain tendencies); BaseMap = as before regions.</summary>
        public RegionChoice m_Region;

        /// <summary>The base map's sea level; ship lanes float at it, so it never changes.</summary>
        public float m_SeaLevel;

        /// <summary>The heightmap's representable range (offset .. offset + scale).</summary>
        public float m_MinHeight;
        public float m_MaxHeight;

        /// <summary>Relief multiplier, 0.5 .. 2.</summary>
        public float m_Hilliness = 1f;

        /// <summary>How much of the map is water, 0.5 .. 2.</summary>
        public float m_WaterAmount = 1f;

        public readonly List<Constraint> m_Constraints = new List<Constraint>();

        /// <summary>Starting tiles as xz polygons (x0, z0, x1, z1, ...).</summary>
        public readonly List<float[]> m_StartAreas = new List<float[]>();

        /// <summary>Playable heightmap resolution; the game requires 4096.</summary>
        public int m_Resolution = 4096;

        /// <summary>World (backdrop) heightmap resolution, 0 for none.</summary>
        public int m_WorldResolution = 4096;

        /// <summary>Cells across the game's water layer for the world outside the map (0: not needed).</summary>
        public int m_BackdropWaterResolution;

        /// <summary>Stage 2: plan the mod's own connections instead of fitting the base map's (m_Constraints then starts empty).</summary>
        public bool m_OwnConnections;

        /// <summary>
        /// Choose the starting tiles on the new terrain. m_StartAreas holds the base map's tiles in, the chosen ones
        /// out.
        /// </summary>
        public bool m_ChooseStart;
        public int m_StartTileCount = 9;
        public bool m_WantRail = true;
        public bool m_WantShip = true;
        public bool m_WantPower = true;

        /// <summary>Stage 2: number of trees to plant (0 = keep thinning the base map's trees instead).</summary>
        public int m_TreeTarget;

        /// <summary>
        /// Resource amount in 56 m cells at full strength. The game scales each resource to the base map's total.
        /// </summary>
        public float m_OreCells = 4000f;
        public float m_OilCells = 4000f;
        public float m_FertileCells = 4000f;
        public float m_GroundWaterCells = 4000f;
        /// <summary>Side streams joining the river: -1 = 1 to 3 by seed, 0 = none, else that many (if they fit).</summary>
        public int m_Tributaries = -1;
        /// <summary>How many streams: 0 none, 0.5 few, 1 normal, 2 many (a land of streams and wetland).</summary>
        public float m_Streams = 1f;

        public static float StreamDensity(StreamChoice c) => c == StreamChoice.None ? 0f : c == StreamChoice.Few ? 0.5f : c == StreamChoice.Many ? 2f : 1f;
        /// <summary>Gully erosion on hill and mountain sides: 0 none, 1 normal.</summary>
        public float m_Erosion = 1f;
        /// <summary>
        /// Land shaping by stream-power erosion on the trace grid before the river is traced (StreamPower.cs, P4): 0 off
        /// (bit-exact with the old generator), 1 full; scales the carved depth.
        /// </summary>
        public float m_LandShape = 0f;
        /// <summary>Named feature flags that are on (Flags.cs); empty = defaults, bit-exact. Private on purpose: the ONLY way the
        /// generator learns a flag's value is <see cref="Flag"/>, which records the name (the sweep cache skips a flag that was never read).</summary>
        private readonly HashSet<string> m_Flags = new HashSet<string>();
        // Names read through Flag(): a bit per Flags.Known entry (two longs = 128 bits) plus a locked set for names outside
        // the list. Per request, so two maps generating at once record separately; generation may call Flag from Parallel.For.
        private long m_FlagsRead0, m_FlagsRead1; // enforced <= 128 entries by Flags' static constructor
        private HashSet<string> m_FlagsReadOther;
        private readonly object m_FlagsLock = new object();

        /// <summary>Self-test only: when the terminal-lake retry restores the first river, record in
        /// GenResult.m_RetryRestoreDiff which fields differ from before the retry. No effect on the map.</summary>
        public bool m_CheckRetryRestore;

        /// <summary>Offline discovery audit only: capture pre-fitting natural+carved heights (GenResult.m_NaturalHeights512)
        /// at m_DiscoverNaturalRes (default 512; 2048 for close-up crops) for |final - natural| anomaly detection. Zero cost when false.</summary>
        public bool m_CaptureDiscover;
        public int m_DiscoverNaturalRes = 512;

        public void SetFlag(string name) => m_Flags.Add(name);
        public void ClearFlag(string name) => m_Flags.Remove(name);

        public bool Flag(string name)
        {
            NoteFlagRead(name);
            return m_Flags.Contains(name);
        }

        private void NoteFlagRead(string name)
        {
            int i = Flags.IndexOf(name);
            if (i >= 0)
            {
                ref long word = ref (i < 64 ? ref m_FlagsRead0 : ref m_FlagsRead1);
                long bit = 1L << (i & 63);
                if ((System.Threading.Volatile.Read(ref word) & bit) != 0) { return; }
                lock (m_FlagsLock) { System.Threading.Volatile.Write(ref word, word | bit); }
                return;
            }
            lock (m_FlagsLock) { (m_FlagsReadOther ??= new HashSet<string>()).Add(name); }
        }

        /// <summary>Every flag name Flag() was asked about so far, sorted (also those that were off).</summary>
        public string[] FlagsRead()
        {
            var list = new List<string>();
            lock (m_FlagsLock)
            {
                for (int i = 0; i < Flags.Known.Length; i++)
                {
                    long word = i < 64 ? m_FlagsRead0 : m_FlagsRead1;
                    int shift = i < 64 ? i : i - 64;
                    if ((word & (1L << shift)) != 0) { list.Add(Flags.Known[i].Name); }
                }
                if (m_FlagsReadOther != null) { list.AddRange(m_FlagsReadOther); }
            }
            list.Sort(StringComparer.Ordinal);
            return list.ToArray();
        }

        /// <summary>Counts the reads of another request as read here too (a second generation that belongs to the same output).</summary>
        public void MergeFlagsRead(GenRequest other)
        {
            foreach (string n in other.FlagsRead()) { NoteFlagRead(n); }
        }
    }

    public struct LakeSource
    {
        public float m_X, m_Z;
        /// <summary>Absolute water surface height.</summary>
        public float m_Level;
        public float m_Radius;
    }

    /// <summary>Where a water channel ends.</summary>
    public enum WaterTerminus
    {
        Channel = 0,
        Sea = 1,
        Lake = 2,
        MapEdge = 3,
    }

    /// <summary>Exported tributary/stream geometry and confluence metadata (diagnostics &amp; autotest; zero effect on map output).</summary>
    public sealed class CreekInfo
    {
        public float[] m_X, m_Z, m_Surf, m_W;
        public int m_Wet;
        public float m_ParentX, m_ParentZ, m_ParentTx, m_ParentTz, m_ParentSurf, m_ParentW;
        public bool m_IsSideStream;
        public bool m_FlowsIn;
        public bool m_FromLake;
        public bool m_IsMajorBranch;
        public float m_SpringRelief;
        public WaterTerminus m_Terminus;
    }

    /// <summary>The planner's route grids (256 x 256, cell 2 * playable half / 256), by reference; read-only for diagnostics.</summary>
    public sealed class RouteDiagData
    {
        public int m_N;
        public float[] m_H, m_Hs;
        public bool[] m_River, m_RiverNear, m_Lake, m_Wet;
    }

    public sealed class GenResult
    {
        /// <summary>Sentinel for a dry cell in m_WaterSurface / m_BackdropWater (no water).</summary>
        public const float Dry = float.MinValue;

        public MapStyle m_Style;
        /// <summary>What went into the map, e.g. "coast + hilly + river" (Surprise Me rolls it).</summary>
        public string m_Recipe;
        public int m_Resolution;
        /// <summary>Playable heights, absolute metres, row-major with z as the row (index = z * res + x).</summary>
        public float[] m_Heights;
        public int m_WorldResolution;
        public float[] m_WorldHeights;

        public int m_HydroResolution;
        /// <summary>Water surface on the hydrology grid (absolute metres, float.MinValue where dry).</summary>
        public float[] m_WaterSurface;

        public int m_BackdropWaterResolution;
        /// <summary>
        /// River water outside the playable map (absolute metres, float.MinValue where none), or null.
        /// </summary>
        public float[] m_BackdropWater;

        /// <summary>Where the river enters the map or rises (x, z), for the self-test; null without a flowing river.</summary>
        public float[] m_RiverInflow;

        /// <summary>Where the railway crosses over the avenue (x, z), for the self-test; null if it does not.</summary>
        public float[] m_RailCrossing;

        /// <summary>
        /// River centre line (head to outlet, ~50 m steps) and water surface above sea; null without a river.
        /// </summary>
        public float[] m_RiverLineX, m_RiverLineZ, m_RiverLineSurface, m_RiverLineHalfWidth;
        /// <summary>The river comes out of a lake at its head (a hollow on its course or one flooded there).</summary>
        public bool m_RiverLakeHead;
        /// <summary>The head lake TryHeadLake committed: centre x, z, water level above sea, planned area (m2); null if none.</summary>
        public float[] m_HeadLake;
        /// <summary>The head lake's planned cells (28 m grid) as x, z pairs; null if none.</summary>
        public float[] m_HeadLakeCells;
        /// <summary>The river ends in a big lake on the map (TryTerminalLake).</summary>
        public bool m_RiverIntoLake;
        /// <summary>Deepest point of the river's head or end lake: x, z, level above sea. Null if none.</summary>
        public float[] m_RiverLakeCheck;
        /// <summary>Diagnostics: land under each river point, and the traced grid course (x, z, h triples).</summary>
        public float[] m_RiverLineLand, m_RiverTrace;

        /// <summary>Starting tiles as indices on the 23 x 23 grid (z * 23 + x), or null.</summary>
        public int[] m_StartTiles;
        public float[] m_StartCentre;

        public readonly List<LakeSource> m_Lakes = new List<LakeSource>();

        /// <summary>Water sources outside the playable square (±7168 m) feeding simulated backdrop rivers.</summary>
        public readonly List<LakeSource> m_BackdropSources = new List<LakeSource>();

        /// <summary>The mod's own planned connections, empty when the base map's are kept.</summary>
        public readonly List<PlannedNet> m_Planned = new List<PlannedNet>();

        /// <summary>Diagnostics only (env RANDOMMAP_ROUTEDIAG=1, else null): the route grids the planner used (Preview/RouteDiag.cs).</summary>
        public RouteDiagData m_RouteDiag;

        /// <summary>Offline discovery audit only (GenRequest.m_CaptureDiscover): 512x512 pre-fitting natural+carved heights (absolute m).</summary>
        public int m_NaturalResolution;
        public float[] m_NaturalHeights512;

        /// <summary>Points along the river channel (x, z, water surface above sea) and beside it, for the self-test.</summary>
        public readonly List<float[]> m_RiverProbes = new List<float[]>();
        /// <summary>Points on the tributaries' channels (x, z, sea-relative level): should hold water.</summary>
        public readonly List<float[]> m_CreekProbes = new List<float[]>();
        /// <summary>Points 50 m beside the tributaries (x, z): should stay dry.</summary>
        public readonly List<float[]> m_CreekBankProbes = new List<float[]>();
        /// <summary>Geometry and confluence metadata of each generated tributary creek (for offline &amp; in-game audits).</summary>
        public readonly List<CreekInfo> m_CreekInfos = new List<CreekInfo>();
        /// <summary>Worst head step of any creek: the steepest drop over 50 m of its bed within 300 m of its spring, as a fraction (0.05 = 5 %); NaN without creeks. Metric only.</summary>
        public float m_CreekHeadStep = float.NaN;
        public readonly List<float[]> m_BankProbes = new List<float[]>();

        /// <summary>The region after Random was rolled, and its biome (null for the base map's own trees and climate).</summary>
        public RegionChoice m_Region;
        public Biome m_Biome;

        /// <summary>
        /// With a biome: each tree's species as an index into m_Biome.m_Palette (m_TreeSpecies is then unused).
        /// </summary>
        public readonly List<int> m_TreeKind = new List<int>();

        /// <summary>Trees to plant: position, species pick 0..1, age 0..1, rotation (radians).</summary>
        public readonly List<float> m_TreeX = new List<float>();
        public readonly List<float> m_TreeZ = new List<float>();
        public readonly List<float> m_TreeSpecies = new List<float>();
        public readonly List<float> m_TreeAge = new List<float>();
        public readonly List<float> m_TreeRotation = new List<float>();

        /// <summary>
        /// Track 3a (procedural-rocks): geology-driven rock/boulder placements (tier 0 = small boulder, 1 = medium rock,
        /// 2 = large outcrop). Empty when flag off.
        /// </summary>
        public readonly List<float> m_RockX = new List<float>();
        public readonly List<float> m_RockZ = new List<float>();
        public readonly List<float> m_RockRot = new List<float>();
        public readonly List<byte> m_RockTier = new List<byte>();

        /// <summary>
        /// Track 3b (painted-surfaces): Extra1..4 terrain surface weights (4 bytes/cell, 0..255) on a 1024x1024
        /// playable grid, and pre-packed R8G8_UNorm (2 bytes/cell) on the 1024x1024 world backdrop. Null when flag off.
        /// </summary>
        public int m_SurfaceSplatResolution;
        public byte[] m_SurfaceSplat;
        public byte[] m_WorldSurfaceSplat;

        /// <summary>Resource fields on the game's 256 x 256 cell grid, 0..1, before calibration.</summary>
        public const int kCellResolution = 256;
        public float[] m_Fertility;
        /// <summary>Share of the base map's fertility the map gets (less where gentle low land is scarce).</summary>
        public float m_FertilityScale = 1f;
        /// <summary>Share of the base map's groundwater the map gets (dry regions have less).</summary>
        public float m_GroundWaterScale = 1f;
        /// <summary>Hard old rock (1) vs soft sediment (0) on the 256 grid, for previews.</summary>
        public float[] m_Geology;
        public float[] m_Ore;
        public float[] m_Oil;
        public float[] m_GroundWater;

        /// <summary>Forest density on the hydrology grid, 0..1 (trees are thinned against it).</summary>
        public float[] m_Forest;

        public float m_LandFraction;
        public float m_StartAreaLandFraction;
        /// <summary>With GenRequest.m_CheckRetryRestore: fields the terminal-lake retry left changed; null if it did not restore.</summary>
        public string[] m_RetryRestoreDiff;
        public readonly List<string> m_Log = new List<string>();

        /// <summary>
        /// Ground height at world (x, z), bilinear between heightmap pixel centres.
        /// Shared by Preview (SweepShared.Sample) and Systems (RandomMapLoadSystem.SampleHeights);
        /// Preview/tools/ground_check.py mirrors this formula in Python.
        /// </summary>
        public float SampleHeight(float x, float z)
        {
            int n = m_Resolution;
            float fx = (x + GenRequest.kPlayableHalf) / (2f * GenRequest.kPlayableHalf) * n - 0.5f;
            float fz = (z + GenRequest.kPlayableHalf) / (2f * GenRequest.kPlayableHalf) * n - 0.5f;
            int x0 = Math.Clamp((int)Math.Floor(fx), 0, n - 1);
            int z0 = Math.Clamp((int)Math.Floor(fz), 0, n - 1);
            int x1 = Math.Min(x0 + 1, n - 1);
            int z1 = Math.Min(z0 + 1, n - 1);
            float tx = Math.Clamp(fx - x0, 0f, 1f);
            float tz = Math.Clamp(fz - z0, 0f, 1f);
            float[] h = m_Heights;
            float a = h[z0 * n + x0] + (h[z0 * n + x1] - h[z0 * n + x0]) * tx;
            float b = h[z1 * n + x0] + (h[z1 * n + x1] - h[z1 * n + x0]) * tx;
            return a + (b - a) * tz;
        }

        /// <summary>World backdrop ground height at world (x, z) in [-28672, 28672], bilinear between world heightmap pixels.</summary>
        public float SampleWorldHeight(float x, float z)
        {
            if (m_WorldHeights == null || m_WorldResolution <= 0)
            {
                return SampleHeight(x, z);
            }
            int n = m_WorldResolution;
            float fx = (x + GenRequest.kWorldHalf) / (2f * GenRequest.kWorldHalf) * n - 0.5f;
            float fz = (z + GenRequest.kWorldHalf) / (2f * GenRequest.kWorldHalf) * n - 0.5f;
            int x0 = Math.Clamp((int)Math.Floor(fx), 0, n - 1);
            int z0 = Math.Clamp((int)Math.Floor(fz), 0, n - 1);
            int x1 = Math.Min(x0 + 1, n - 1);
            int z1 = Math.Min(z0 + 1, n - 1);
            float tx = Math.Clamp(fx - x0, 0f, 1f);
            float tz = Math.Clamp(fz - z0, 0f, 1f);
            float[] h = m_WorldHeights;
            float a = h[z0 * n + x0] + (h[z0 * n + x1] - h[z0 * n + x0]) * tx;
            float b = h[z1 * n + x0] + (h[z1 * n + x1] - h[z1 * n + x0]) * tx;
            return a + (b - a) * tz;
        }
    }
}
