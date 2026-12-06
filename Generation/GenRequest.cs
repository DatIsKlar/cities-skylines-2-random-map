using System.Collections.Generic;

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
    }

    public struct LakeSource
    {
        public float m_X, m_Z;
        /// <summary>Absolute water surface height.</summary>
        public float m_Level;
        public float m_Radius;
    }

    public sealed class GenResult
    {
        public MapStyle m_Style;
        /// <summary>What went into the map, e.g. "coast + hilly + river" (Surprise Me rolls it).</summary>
        public string m_Recipe;
        public int m_Resolution;
        /// <summary>Playable heights, absolute metres, row-major with z as the row (index = z * res + x).</summary>
        public float[] m_Heights;
        public int m_WorldResolution;
        public float[] m_WorldHeights;

        /// <summary>Water surface on the hydrology grid (absolute metres, float.MinValue where dry).</summary>
        public int m_HydroResolution;
        public float[] m_WaterSurface;

        /// <summary>
        /// River water outside the playable map (absolute metres, float.MinValue where none), or null.
        /// </summary>
        public int m_BackdropWaterResolution;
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
        /// <summary>The river ends in a big lake on the map (TryTerminalLake).</summary>
        public bool m_RiverIntoLake;
        /// <summary>Deepest point of the river's head or end lake: x, z, level above sea. Null if none.</summary>
        public float[] m_RiverLakeCheck;
        /// <summary>Diagnostics: land under each river point, and the traced grid course (x, z pairs).</summary>
        public float[] m_RiverLineLand, m_RiverTrace;

        /// <summary>Starting tiles as indices on the 23 x 23 grid (z * 23 + x), or null.</summary>
        public int[] m_StartTiles;
        public float[] m_StartCentre;

        public readonly List<LakeSource> m_Lakes = new List<LakeSource>();

        /// <summary>The mod's own connections (stage 2), empty when the base map's are kept.</summary>
        public readonly List<PlannedNet> m_Planned = new List<PlannedNet>();

        /// <summary>Points along the river channel (x, z, water surface above sea) and beside it, for the self-test.</summary>
        public readonly List<float[]> m_RiverProbes = new List<float[]>();
        /// <summary>Points on the tributaries' channels (x, z, sea-relative level): should hold water.</summary>
        public readonly List<float[]> m_CreekProbes = new List<float[]>();
        /// <summary>Points 50 m beside the tributaries (x, z): should stay dry.</summary>
        public readonly List<float[]> m_CreekBankProbes = new List<float[]>();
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
        public readonly List<string> m_Log = new List<string>();
    }
}
