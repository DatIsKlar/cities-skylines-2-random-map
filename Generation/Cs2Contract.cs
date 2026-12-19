namespace RandomMap.Generation
{
    /// <summary>
    /// Single source of truth for Cities: Skylines II engine thresholds, grid spacings, and clearances transcribed
    /// directly from decompiled Game.dll / prefab data and live in-game verification. Shared by Generation/,
    /// Systems/, and Preview/ detectors so planning, earthworks, water simulation, and offline QA agree.
    /// </summary>
    public static class Cs2Contract
    {
        // ---- Net elevation thresholds (Game.Prefabs.NetCompositionHelpers.GetElevationFlags) ----

        /// <summary>Default m_ElevationLimit (m) for standard highway and double train track prefabs.</summary>
        public const float kElevationLimit = 4f;

        /// <summary>Relative elevation &lt;= -m_ElevationLimit activates Side.Lowered (concrete retaining-wall trench).</summary>
        public const float kLoweredThreshold = -kElevationLimit;

        /// <summary>Relative elevation &lt;= -3 * m_ElevationLimit activates General.Tunnel (covered bore).</summary>
        public const float kTunnelThreshold = -3f * kElevationLimit;

        /// <summary>Planning threshold (m) where tunnel pricing and tunnel cover engage so segments clear -12 m cleanly.</summary>
        public const float kTunnelPlanSafe = -11.5f;

        /// <summary>Minimum existing natural rock cover (m) above grade required for a land tunnel with zero roof lifting.</summary>
        public const float kMinRockCover = 13.5f;

        /// <summary>Relative elevation &gt;= +2 * m_ElevationLimit activates General.Elevated (bridge / viaduct).</summary>
        public const float kElevatedThreshold = 2f * kElevationLimit;

        /// <summary>Planned elevation thresholds dividing Ground (0), Bridge (+1), and Cut/Tunnel (-1) modes.</summary>
        public const float kModeBridgeElev = 4f;
        public const float kModeCutElev = -7.5f;
        public const float kModeSeaCutElev = -1.5f;

        /// <summary>Offline detector ceiling (m) below which a contiguous Mode=-1 run renders as an open concrete trench.</summary>
        public const float kOpenTrenchDetectorDepth = 10.5f;

        // ---- Navigation and grade-separation clearances ----

        public const float kBridgeSeaClear = 12f;
        public const float kBridgeRiverClear = 10f;
        public const float kRoadCrossUnder = 12f;
        public const float kRoadCrossOver = 9f;

        /// <summary>kElevClearance - kBridgeFillSlack = 5 m vertical water clearance below bridge decks.</summary>
        public const float kElevClearance = 8f;
        public const float kBridgeFillSlack = 3f;

        /// <summary>Navigable ship-lane target depth below sea level (seaway search and seabed dredge cap).</summary>
        public const float kShipDeepWater = -14f;
        public const float kShipLaneFloor = -10f;

        // ---- Water simulation grids and channel contracts ----

        /// <summary>Playable WaterSystem cell size (14336 m / 1024).</summary>
        public const float kPlayableWaterCell = 2f * GenRequest.kPlayableHalf / 1024f;

        /// <summary>World backdrop WaterBackdropTexture cell size (57344 m / 1024).</summary>
        public const float kBackdropWaterCell = 2f * GenRequest.kWorldHalf / 1024f;

        /// <summary>Minimum channel half-widths so CS2's 14 m playable / 56 m backdrop water grids never pinch dry.</summary>
        public const float kMinPlayableHalfWidth = 9f;
        public const float kMinInflowingHalfWidth = 11f;
        public const float kMinBackdropHalfWidth = 52f;

        /// <summary>Minimum water depth (m) over ground for a WaterSourceData entity to hold its target level.</summary>
        public const float kMinSourceDepth = 0.5f;

        /// <summary>Minimum water depth (m) considered wet in water prefill textures.</summary>
        public const float kMinWaterDepth = 0.05f;

        /// <summary>Maximum bank slope (~17.2 deg) that stays grassed instead of rendering bare brown dirt walls.</summary>
        public const float kGrassedBankMaxSlope = 0.31f;
    }
}
