using System;
using System.Collections.Generic;

namespace RandomMap.Generation
{
    public enum PlannedKind
    {
        Road,
        Rail,
        Ship,
        Power,
    }

    /// <summary>One of the mod's own connections: a polyline with absolute heights, built by the game layer.</summary>
    public sealed class PlannedNet
    {
        public PlannedKind m_Kind;
        public readonly List<float> m_X = new List<float>();
        public readonly List<float> m_Z = new List<float>();
        /// <summary>Absolute height of the net at each point.</summary>
        public readonly List<float> m_Y = new List<float>();
        /// <summary>Absolute height of the natural ground before route-filled and road fitting (diagnostics).</summary>
        public readonly List<float> m_NaturalGround = new List<float>();
        /// <summary>Height above the natural ground the route was planned on (bridge > 0, tunnel or cut &lt; 0).</summary>
        public readonly List<float> m_Elevation = new List<float>();
        /// <summary>Per point: 0 ground, 1 bridge, -1 tunnel or cut (the game layer reads it with the final ground).</summary>
        public readonly List<sbyte> m_Mode = new List<sbyte>();
        /// <summary>Per point: under the sea (island tunnel), where the seabed is raised over the tunnel.</summary>
        public readonly List<bool> m_UnderSea = new List<bool>();
        /// <summary>Per point: an end of a piece that crosses a river, so always a bridge point.</summary>
        public readonly List<bool> m_OverRiver = new List<bool>();
        /// <summary>
        /// Per point: an end of a piece made a covered tunnel (terrain kept over it), set with the constraints.
        /// </summary>
        public bool[] m_Covered;

        public int Count => m_X.Count;
    }

    /// <summary>
    /// Plans the mod's own outside connections on the finished Stage-A natural terrain, then hands them to Stage-B civil
    /// earthworks as constraints. 16-direction Dijkstra on a 512x512 grid (28 m cells) with per-kind slope, contour, and
    /// water costs, then corner-cutting, resampling and a grade-limited height profile.
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        private const int kRouteRes = 512;
        private const float kRouteCell = 2f * kHalf / kRouteRes;
        /// <summary>Ships need at least this much water below sea level (both for the lane search and the cost).</summary>
        private const float kShipDeepWater = Cs2Contract.kShipDeepWater;

        private float[] m_RouteH;
        private float[] m_RouteGx, m_RouteGz;
        private bool[] m_RouteStart;

        /// <summary>Route cells in a river channel (water to cross on a bridge even above sea level).</summary>
        private bool[] m_RouteRiver;

        /// <summary>
        /// Route cells within 300 m of a river bank. Roads and railways pay to be there, so they cross the river
        /// instead of running along it (an avenue on the bank filled the channel).
        /// </summary>
        private bool[] m_RouteRiverNear;

        /// <summary>
        /// Route cells in a closed natural hollow at least 2 m deep: future lakes. A line across one holds the lake
        /// below it, so a railway through a basin could all but empty it.
        /// </summary>
        private bool[] m_RouteLake;

        /// <summary>
        /// Dry route cells within two cells (~110 m) of the sea or a lake. Railways pay to be there, or they run along
        /// the shore half on viaducts.
        /// </summary>
        private bool[] m_RouteShore;

        /// <summary>
        /// Route cells in a closed hollow at least 0.3 m deep: where any lake, even a shallow edge, may be.
        /// </summary>
        private bool[] m_RouteWet;

        /// <summary>
        /// Route heights smoothed over ~200 m (sea floor as sea level): the lie of the land a railway follows. The
        /// railway judges grade on it and pays separately for leftover bumps (cuts, fills, bridges, tunnels) and for
        /// steep ground across its way.
        /// </summary>
        private float[] m_RouteHs;

        // Routing policies (permanent defaults since 2026-12-18 M1; legacy no-* switches retired to Flags.s_LegacyNoOps).
        private const bool m_FRailValley = true, m_FRailTunnelCross = true, m_FRoadTunnelCross = true, m_FPillarFallback = true;
        private const bool m_FRouteLakes = true, m_FRouteFilled = true;
        private const bool m_FRouteWaterAvoid = true, m_FRoadBridgeCost = true, m_FRailBridgeLimit = true, m_FRoutePolish = true;

        /// <summary>Stage-A water surface level (above sea) of actual admitted lakes on the route grid (float.MinValue: none).</summary>
        private float[] m_RouteLakeLvl;

        private void PlanConnections()
        {
            int n = kRouteRes;
            int f = kCtrlRes / n;
            float sea = m_Req.m_SeaLevel;
            m_RouteH = new float[n * n];
            m_RouteRiver = new bool[n * n];
            m_RouteRiverNear = new bool[n * n];
            m_RouteLake = new bool[n * n];
            m_RouteWet = new bool[n * n];
            m_RouteLakeLvl = new float[n * n];
            m_RouteStart = new bool[n * n];
            System.Threading.Tasks.Parallel.For(0, n, z =>
            {
                for (int x = 0; x < n; x++)
                {
                    int i = z * n + x;
                    float wx = -kHalf + (x + 0.5f) * kRouteCell, wz = -kHalf + (z + 0.5f) * kRouteCell;
                    float sumH = 0f;
                    float maxLakeLvl = float.MinValue;
                    bool isLake = false, isSea = false, isChannel = false;
                    for (int dz = 0; dz < f; dz++)
                    {
                        int row = (z * f + dz) * kCtrlRes + x * f;
                        for (int dx = 0; dx < f; dx++)
                        {
                            int ci = row + dx;
                            float hAbs = m_Hydro[ci];
                            sumH += hAbs - sea;
                            if (m_IsSea[ci]) isSea = true;
                            if (m_RiverBand[ci]) isChannel = true;
                            else if (!m_IsSea[ci] && m_Surface[ci] > hAbs + 0.05f)
                            {
                                isLake = true;
                                float lvl = m_Surface[ci] - sea;
                                if (lvl > maxLakeLvl) maxLakeLvl = lvl;
                            }
                        }
                    }
                    m_RouteH[i] = sumH / (f * f);
                    bool inCh = isChannel || !float.IsNaN(ChannelSurfaceAt(wx, wz, 14f));
                    m_RouteRiver[i] = inCh;
                    m_RouteRiverNear[i] = !inCh && !float.IsNaN(RiverSurfaceAt(wx, wz, 300f));
                    m_RouteLake[i] = isLake;
                    m_RouteWet[i] = isLake || isSea;
                    m_RouteLakeLvl[i] = isLake ? maxLakeLvl : float.MinValue;
                    m_RouteStart[i] = m_StartMask[CtrlIndexOfRouteCell(i)] > 0.5f;
                }
            });

            m_RouteHs = SmoothedRouteHeights();
            BuildRouteGradient();
            m_RouteShore = FindShore(m_RouteWet);

            StyleParams p = m_P;
            int start = Cell(m_SiteX, m_SiteZ);
            bool island = p.m_Sea == SeaMode.Island;

            // Road: an avenue from the start to a land edge, or on an island to the coast and on in a tunnel.
            PlannedNet road = island ? PlanIslandRoad(start) : PlanAvenue(start);
            if (road != null)
            {
                m_Out.m_Planned.Add(road);
                Occupy(road);
            }

            if (!island && m_Req.m_WantRail)
            {
                PlannedNet rail = PlanRail(road);
                if (rail != null)
                {
                    LiftOverCrossings(rail, road);
                    m_Out.m_Planned.Add(rail);
                    Occupy(rail);
                }
            }
            if (m_Req.m_WantShip)
            {
                PlannedNet ship = PlanShipLane(start);
                if (ship != null)
                {
                    m_Out.m_Planned.Add(ship);
                }
            }
            if (!island && m_Req.m_WantPower)
            {
                // Start 200 m beside the avenue's end, so the first pylon does not stand on the road.
                int powerStart = start;
                if (road != null && road.Count > 2)
                {
                    float dx = road.m_X[2] - road.m_X[0], dz = road.m_Z[2] - road.m_Z[0];
                    float l = Math.Max(1f, (float)Math.Sqrt(dx * dx + dz * dz));
                    powerStart = Cell(road.m_X[0] - dz / l * 200f, road.m_Z[0] + dx / l * 200f);
                }
                PlannedNet power = PlanRoute(PlannedKind.Power, powerStart, road != null ? EdgeSideOf(road) : -1, out _);
                if (power != null)
                {
                    KeepPylonsOffNets(power);
                    m_Out.m_Planned.Add(power);
                }
            }

            foreach (PlannedNet net in m_Out.m_Planned)
            {
                AddConstraints(net);
                Log($"planned {net.m_Kind}: {net.Count} points, {Length(net) / 1000f:F1} km, ends at ({net.m_X[net.Count - 1]:F0},{net.m_Z[net.Count - 1]:F0})" +
                    $", bridge points {CountMode(net, 1)}, tunnel points {CountMode(net, -1)}");
            }
        }

        // ------------------------------------------------------------------ search

        private int Cell(float x, float z)
        {
            int cx = Clamp((int)((x + kHalf) / kRouteCell), 0, kRouteRes - 1);
            int cz = Clamp((int)((z + kHalf) / kRouteCell), 0, kRouteRes - 1);
            return cz * kRouteRes + cx;
        }

        /// <summary>When set, Road steps cannot enter water (island roads stay on the island until the tunnel).</summary>
        private bool m_LandOnly;

        /// <summary>Route cells taken by nets planned so far: later routes may cross them but not run along them.</summary>
        private bool[] m_Occupied;

        /// <summary>While planning the railway's second half: the first half's corridor, not to be followed back.</summary>
        private bool[] m_Avoid;

        /// <summary>Cost of a step from a to b, or +inf if the kind cannot go there.</summary>
        private const float kRouteWaterH = 0.5f;
        private const float kCoastEdgeWeight = 3f;
        private const float kMaxWaterRun = 1500f;
        private const float kRailMaxGrade = 0.025f, kRoadMaxGrade = 0.06f;
        private const float kStepOccupied = 25f, kStepAvoid = 60f, kStepStart = 15f;
        private const float kStepLake = 20f, kStepShore = 8f, kStepRailWater = 30f, kStepRoadWater = 20f;
        // The same surcharges under route-water-avoid.
        private const float kWaRailBank = 14f, kWaRailLake = 95f, kWaOtherLake = 65f, kWaRailShore = 28f, kWaRailWater = 110f, kWaRoadWater = 55f;
        // Smoothing window (m) of a rail / road profile; the real profile and MeasureRoute share them.
        private const float kRailWindow = 350f, kRoadWindow = 180f;
        // PlanToEdge scoring: the profile cost counts twice, and long water runs and rail bridges are penalised beyond a free allowance.
        private const float kEdgeProfileWeight = 2f, kEdgeWaterFree = 260f, kEdgeWaterPenalty = 160f;
        private const float kEdgeBridgeFracFree = 0.30f, kEdgeBridgeFracPenalty = 60000f, kEdgeBridgeHeightFree = 48f, kEdgeBridgeHeightPenalty = 600f;
        // A second rail half costing more than this per metre (about half tunnel) is dropped.
        private const float kMaxSecondStructure = 3f;

        /// <summary>Per-metre direction-independent cost at route cell b, or +inf if the kind cannot enter b.</summary>
        private float NodePenaltyPerMetre(PlannedKind kind, int b)
        {
            float hb = m_RouteH[b];
            bool water = hb < kRouteWaterH || m_RouteRiver[b];
            if (kind == PlannedKind.Ship)
            {
                if (hb > kShipDeepWater) return float.PositiveInfinity;
                float sExtra = 0f;
                if (m_Occupied != null && m_Occupied[b]) sExtra += kStepOccupied;
                if (m_Avoid != null && m_Avoid[b]) sExtra += kStepAvoid;
                if (m_RouteStart[b]) sExtra += kStepStart;
                // Prefer deep water away from the shore.
                return 1f + 20f / Math.Max(1f, -hb) + sExtra;
            }
            if (water && (kind == PlannedKind.Power || (kind == PlannedKind.Road && m_LandOnly)))
            {
                return float.PositiveInfinity;
            }
            float nc = 1f;
            if (m_Occupied != null && m_Occupied[b]) nc += kStepOccupied;
            if (m_Avoid != null && m_Avoid[b]) nc += kStepAvoid;
            if (kind != PlannedKind.Road && m_RouteStart[b]) nc += kStepStart;
            if (m_RouteRiverNear[b])
            {
                nc += kind == PlannedKind.Power ? 2f : (m_FRouteWaterAvoid && kind == PlannedKind.Rail ? kWaRailBank : 4f);
            }
            if (m_RouteLake[b])
            {
                nc += m_FRouteWaterAvoid ? (kind == PlannedKind.Rail ? kWaRailLake : kWaOtherLake) : kStepLake;
            }
            if (m_RouteShore[b] && kind == PlannedKind.Rail)
            {
                nc += m_FRouteWaterAvoid ? kWaRailShore : kStepShore;
            }
            if (kind == PlannedKind.Rail)
            {
                float bump = Math.Abs(hb - m_RouteHs[b]);
                float bumpTerm = Math.Min(6f, 0.02f * bump * bump);
                if (m_FRailValley && bump > 4f)
                {
                    bumpTerm = Math.Max(bumpTerm, Math.Min(kRvRailCap, kRvRailScale * BridgeCostPerMetre(bump)));
                }
                nc += bumpTerm;
                if (water) nc += m_FRouteWaterAvoid ? kWaRailWater : kStepRailWater;
            }
            else if (kind == PlannedKind.Road)
            {
                if (m_LandShape != null)
                {
                    float bump = Math.Abs(hb - m_RouteHs[b]);
                    nc += Math.Min(kLsRoadBumpCap, kLsRoadBumpK * bump * bump);
                }
                else if (m_FRoadBridgeCost)
                {
                    // Deep chasm penalty (> 12 m below smoothed land) steers avenues around 60-100 m gorges,
                    // while a milder bump penalty (> 6 m) encourages following valley benches instead of slicing sharp spurs.
                    float chasm = m_RouteHs[b] - hb;
                    if (chasm > 12f)
                    {
                        float ex = chasm - 12f;
                        nc += Math.Min(22f, 0.05f * ex * ex);
                    }
                    float bump = Math.Abs(hb - m_RouteHs[b]);
                    if (bump > 6f)
                    {
                        float ex = bump - 6f;
                        nc += Math.Min(12f, 0.03f * ex * ex);
                    }
                }
                if (water) nc += m_FRouteWaterAvoid ? kWaRoadWater : kStepRoadWater;
            }
            return nc;
        }

        /// <summary>Reference single-edge 16-dir step cost (used by Preview routebench to verify Search bit-for-bit).</summary>
        private float StepCost16(PlannedKind kind, int a, int b, int k)
        {
            float nb = NodePenaltyPerMetre(kind, b);
            if (float.IsPositiveInfinity(nb)) return float.PositiveInfinity;
            if (k >= 8)
            {
                float nm1 = NodePenaltyPerMetre(kind, a + kRouteM1Off[k]);
                float nm2 = NodePenaltyPerMetre(kind, a + kRouteM2Off[k]);
                if (float.IsPositiveInfinity(nm1) || float.IsPositiveInfinity(nm2)) return float.PositiveInfinity;
                nb = 0.5f * nb + 0.25f * (nm1 + nm2);
            }
            float dist = kRouteDist[k], invDist = kRouteInvDist[k];
            switch (kind)
            {
                case PlannedKind.Ship:
                    return dist * nb;
                case PlannedKind.Power:
                {
                    float g = Math.Abs(m_RouteH[b] - m_RouteH[a]) * invDist;
                    float gr = g * 5f;
                    return dist * (nb + gr * gr);
                }
                case PlannedKind.Rail:
                {
                    float gs = Math.Abs(m_RouteHs[b] - m_RouteHs[a]) * invDist;
                    float gr = gs * (1f / kRailMaxGrade);
                    float across = Math.Abs(-m_RouteGx[b] * kRouteUz[k] + m_RouteGz[b] * kRouteUx[k]);
                    float ac = across > 0.1f ? across - 0.1f : 0f;
                    float acTerm = 25f * ac * ac;
                    if (acTerm > 6f) acTerm = 6f;
                    return dist * (nb + 4f * gr * gr + acTerm);
                }
                case PlannedKind.Road:
                default:
                {
                    float g = Math.Abs(m_RouteH[b] - m_RouteH[a]) * invDist;
                    float gr = g * 20f;
                    float across = Math.Abs(-m_RouteGx[b] * kRouteUz[k] + m_RouteGz[b] * kRouteUx[k]);
                    float ac = across > 0.14f ? across - 0.14f : 0f;
                    float acTerm = 18f * ac * ac;
                    if (acTerm > 5f) acTerm = 5f;
                    return dist * (nb + 3f * gr * gr + acTerm);
                }
            }
        }

        private const float kLsRoadBumpK = 0.05f, kLsRoadBumpCap = 40f;

        // Rail valley-cost caps/scale (reports/closed/Rail routing items 2+6 2026-12-10.md). A road valley-bump term
        // made road bridges taller, so roads do not apply it.
        private const float kRvRailCap = 40f, kRvRailScale = 1f;
        // Extra bridge cost kRtcK * (e - kRtcFrom)^2 per metre above kRtcFrom.
        private const float kRtcFrom = 10f, kRtcK = 0.02f;

        /// <summary>The profile's cost per metre of a viaduct b m over the ground (OptimalProfile's Cost), for b over 4 m.</summary>
        private static float BridgeCostPerMetre(float b) => 4f + 0.05f * b + 0.002f * b * b;

        /// <summary>Per-metre cost of a railway bridge e m (> 4) above ground under rail-bridge-limit: steeper than a plain bridge above kRtcFrom and 35 m.</summary>
        private static float RailBridgeLimitCost(float e)
        {
            float bc = 5.5f + 0.09f * e + 0.0035f * e * e;
            if (e > kRtcFrom) bc += 0.035f * (e - kRtcFrom) * (e - kRtcFrom);
            if (e > 35f) bc += 0.06f * (e - 35f) * (e - 35f);
            return bc;
        }

        /// <summary>Per-metre cost of a bridge e m (> kRtcFrom) above ground under rail/road tunnel-cross: extra squared cost so tunnels win lower down.</summary>
        private float TunnelCrossBridgeCost(float e, bool railProfile)
        {
            float bc = BridgeCostPerMetre(e) + kRtcK * (e - kRtcFrom) * (e - kRtcFrom);
            if (!railProfile && m_FRoadBridgeCost && e > 28f)
            {
                bc += 0.05f * (e - 28f) * (e - 28f);
            }
            return bc;
        }

        private float[] SmoothedRouteHeights()
        {
            int n = kRouteRes;
            int blurR = Math.Max(1, (int)Math.Round(112f / kRouteCell));
            var h = new float[n * n];
            var tmp = new float[n * n];
            for (int i = 0; i < n * n; i++)
            {
                h[i] = Math.Max(0f, m_RouteH[i]);
            }
            for (int pass = 0; pass < 3; pass++)
            {
                BoxBlur(h, tmp, n, blurR, true);
                BoxBlur(tmp, h, n, blurR, false);
            }
            return h;
        }

        /// <summary>Precomputes the smoothed terrain gradient (m/m) once per map for O(1) cross-slope in 16-dir Search.</summary>
        private void BuildRouteGradient()
        {
            int n = kRouteRes;
            m_RouteGx = new float[n * n];
            m_RouteGz = new float[n * n];
            System.Threading.Tasks.Parallel.For(0, n, z =>
            {
                int z0 = Math.Max(0, z - 1), z1 = Math.Min(n - 1, z + 1);
                float invDz = 1f / ((z1 - z0) * kRouteCell);
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int x0 = Math.Max(0, x - 1), x1 = Math.Min(n - 1, x + 1);
                    m_RouteGx[row + x] = (m_RouteHs[row + x1] - m_RouteHs[row + x0]) / ((x1 - x0) * kRouteCell);
                    m_RouteGz[row + x] = (m_RouteHs[z1 * n + x] - m_RouteHs[z0 * n + x]) * invDz;
                }
            });
        }

        /// <summary>Dry, non-river cells within ~112 m of the sea or a lake (separable dilation, O(N)).</summary>
        private bool[] FindShore(bool[] hollow)
        {
            int n = kRouteRes;
            int r = Math.Max(1, (int)Math.Round(112f / kRouteCell));
            var hDil = new bool[n * n];
            for (int z = 0; z < n; z++)
            {
                int row = z * n;
                int lastWet = -r - 1;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    if (m_RouteH[i] < 0.5f || hollow[i]) lastWet = x;
                    if (x - lastWet <= r) hDil[i] = true;
                }
                lastWet = n + r;
                for (int x = n - 1; x >= 0; x--)
                {
                    int i = row + x;
                    if (m_RouteH[i] < 0.5f || hollow[i]) lastWet = x;
                    if (lastWet - x <= r) hDil[i] = true;
                }
            }
            var shore = new bool[n * n];
            for (int x = 0; x < n; x++)
            {
                int lastWet = -r - 1;
                for (int z = 0; z < n; z++)
                {
                    int i = z * n + x;
                    if (hDil[i]) lastWet = z;
                    if (z - lastWet <= r && m_RouteH[i] >= 0.5f && !m_RouteRiver[i] && !m_RouteLake[i]) shore[i] = true;
                }
                lastWet = n + r;
                for (int z = n - 1; z >= 0; z--)
                {
                    int i = z * n + x;
                    if (hDil[i]) lastWet = z;
                    if (lastWet - z <= r && m_RouteH[i] >= 0.5f && !m_RouteRiver[i] && !m_RouteLake[i]) shore[i] = true;
                }
            }
            return shore;
        }

        /// <summary>Stage-B planning ground (metres above sea): exact finished Stage-A control height (incl. erosion, creeks, pit-fill).</summary>
        private float PlanGround(float x, float z) => NaturalCtrlHeight(x, z);

        /// <summary>Actual Stage-A lake surface (metres above sea) at (x, z), or float.MinValue when dry/sea/river.</summary>
        private float RouteLakeLevelAt(float x, float z)
        {
            if (m_Surface == null || m_Hydro == null || m_IsSea == null)
            {
                return float.MinValue;
            }
            int cx = Clamp((int)((x + kHalf) / kCtrlCell), 0, kCtrlRes - 1);
            int cz = Clamp((int)((z + kHalf) / kCtrlCell), 0, kCtrlRes - 1);
            int ci = cz * kCtrlRes + cx;
            if (!m_IsSea[ci] && !m_RiverBand[ci] && m_Surface[ci] > m_Hydro[ci] + 0.05f)
            {
                return m_Surface[ci] - m_Req.m_SeaLevel;
            }
            return float.MinValue;
        }

        private static int CtrlIndexOfRouteCell(int c)
        {
            int f = kCtrlRes / kRouteRes;
            return (c / kRouteRes * f + f / 2) * kCtrlRes + c % kRouteRes * f + f / 2;
        }

        /// <summary>Marks the route cells within ~112 m of a planned net as taken.</summary>
        private void Occupy(PlannedNet net)
        {
            int n = kRouteRes;
            int r = Math.Max(1, (int)Math.Round(112f / kRouteCell));
            if (m_Occupied == null)
            {
                m_Occupied = new bool[n * n];
            }
            for (int i = 0; i < net.Count; i++)
            {
                int c = Cell(net.m_X[i], net.m_Z[i]);
                int cx = c % n, cz = c / n;
                for (int dz = -r; dz <= r; dz++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        int x = cx + dx, z = cz + dz;
                        if (x >= 0 && z >= 0 && x < n && z < n)
                        {
                            m_Occupied[z * n + x] = true;
                        }
                    }
                }
            }
        }

        /// <summary>Which side an edge cell is on: 0 west, 1 east, 2 south, 3 north, -1 not an edge.</summary>
        private static int Side(int c)
        {
            int n = kRouteRes, x = c % n, z = c / n;
            if (x == 0) return 0;
            if (x == n - 1) return 1;
            if (z == 0) return 2;
            if (z == n - 1) return 3;
            return -1;
        }

        private static int EdgeSideOf(PlannedNet net)
        {
            float x = net.m_X[net.Count - 1], z = net.m_Z[net.Count - 1];
            if (Math.Abs(x) >= Math.Abs(z)) return x < 0 ? 0 : 1;
            return z < 0 ? 2 : 3;
        }

        /// <summary>The avenue: from the town, at ground level, to the edge it costs least to build to.</summary>
        private PlannedNet PlanAvenue(int start)
        {
            List<int> cells = PlanToEdge(PlannedKind.Road, start, null, true, out _, out _);
            if (cells == null)
            {
                Log("no route for Road");
                return null;
            }
            int noAnchor = -1;
            RemoveLoops(cells, ref noAnchor);
            return BuildNet(PlannedKind.Road, cells, toEdge: true, startAtGrade: true);
        }

        /// <summary>Cheapest route from source to any usable edge cell (optionally not on avoidSide).</summary>
        private PlannedNet PlanRoute(PlannedKind kind, int source, int avoidSide, out int edgeCell)
        {
            List<int> cells = PlanRouteCells(kind, source, avoidSide < 0 ? null : (Func<int, bool>)(c => Side(c) != avoidSide), out edgeCell);
            if (cells == null)
            {
                return null;
            }
            int noAnchor = -1;
            RemoveLoops(cells, ref noAnchor);
            return BuildNet(kind, cells, toEdge: true);
        }

        /// <summary>Cheapest route from source to an edge cell, one that passes preferred if any can be reached.</summary>
        private List<int> PlanRouteCells(PlannedKind kind, int source, Func<int, bool> preferred, out int edgeCell)
        {
            int edge = -1;
            List<int> cells = WithScratch(sc => PlanRouteCells(kind, source, preferred, sc, out edge));
            edgeCell = edge;
            return cells;
        }

        /// <summary>Runs f with a rented scratch set and gives it back afterwards.</summary>
        private T WithScratch<T>(Func<RouteScratch, T> f)
        {
            RouteScratch sc = RentScratch();
            try
            {
                return f(sc);
            }
            finally
            {
                ReturnScratch(sc);
            }
        }

        private List<int> PlanRouteCells(PlannedKind kind, int source, Func<int, bool> preferred, RouteScratch sc, out int edgeCell)
        {
            int n = kRouteRes;
#if FLOOD_BENCH
            CaptureRoute(kind, source, 1, preferred);
#endif
            // Ends once the cheapest usable preferred edge is settled (no preferred edge reachable = the whole grid, for the
            // avoid-side fallback below). The scan below then sees tentative costs on unsettled cells: all above best, never chosen.
            Search(kind, source, sc, EdgeCostsFor(kind), new RouteStop(this, RouteStop.Mode.FirstEdge, kind, preferred));
            float[] cost = sc.m_Cost;
            int[] parent = sc.m_Parent;
            edgeCell = -1;
            float best = float.PositiveInfinity, bestAvoid = float.PositiveInfinity;
            int bestAvoidCell = -1;
            for (int i = 0; i < n * n; i++)
            {
                int side = Side(i);
                if (side < 0 || float.IsPositiveInfinity(cost[i]))
                {
                    continue;
                }
                if (!EdgeUsable(kind, i))
                {
                    continue;
                }
                if (preferred != null && !preferred(i))
                {
                    if (cost[i] < bestAvoid)
                    {
                        bestAvoid = cost[i];
                        bestAvoidCell = i;
                    }
                    continue;
                }
                if (cost[i] < best)
                {
                    best = cost[i];
                    edgeCell = i;
                }
            }
            if (edgeCell < 0)
            {
                edgeCell = bestAvoidCell;
            }
            if (edgeCell < 0)
            {
                Log($"no route for {kind}");
                return null;
            }
            return Backtrack(parent, edgeCell);
        }

        /// <summary>Whether an edge cell may take this kind's outside connection.</summary>
        private bool EdgeUsable(PlannedKind kind, int i)
        {
            int rWet = Math.Max(1, (int)Math.Round(112f / kRouteCell));
            int rOcc = Math.Max(1, (int)Math.Round(224f / kRouteCell));
            if (kind != PlannedKind.Ship && (m_RouteH[i] < 1f || NearWet(i, rWet)))
            {
                // Not out over water: an edge beside a lake or the river puts the connection in it.
                return false;
            }
            // A railway not out through the avenue's gap (both left at the same point, the rail piers on the road).
            return kind != PlannedKind.Rail || !NearOccupied(i, rOcc);
        }

        /// <summary>
        /// A railway half (from the via point) or the avenue (from the town) to the map edge. Of up to six cheapest
        /// reachable edges (1 km apart), the one whose line costs least to build wins: search cost plus twice
        /// OptimalProfile's, reaching the edge (and for the avenue leaving the town) at ground level. The cheapest
        /// search path alone could lead over a pass to an edge hundreds of metres up, all in tunnel.
        /// structure: the chosen profile's cost per metre (infinite if no edge is reachable at ground level).
        /// </summary>
        private List<int> PlanToEdge(PlannedKind kind, int source, Func<int, bool> preferred, bool startAtGrade, out int edgeCell, out float structure)
            => PlanToEdge(kind, source, preferred, startAtGrade, out edgeCell, out structure, out _);

        private List<int> PlanToEdge(PlannedKind kind, int source, Func<int, bool> preferred, bool startAtGrade, out int edgeCell, out float structure,
            out float score, float[] edgeCosts = null, List<string> logBuffer = null)
        {
            int edge = -1;
            float st = float.PositiveInfinity, sco = float.PositiveInfinity;
            List<int> cells = WithScratch(sc => PlanToEdge(kind, source, preferred, startAtGrade, out edge, out st, out sco, edgeCosts, logBuffer, sc));
            edgeCell = edge;
            structure = st;
            score = sco;
            return cells;
        }

        private List<int> PlanToEdge(PlannedKind kind, int source, Func<int, bool> preferred, bool startAtGrade, out int edgeCell, out float structure,
            out float score, float[] edgeCosts, List<string> logBuffer, RouteScratch sc)
        {
            int n = kRouteRes;
            float grade = kind == PlannedKind.Rail ? kRailMaxGrade : kRoadMaxGrade;
#if FLOOD_BENCH
            CaptureRoute(kind, source, 2, preferred);
#endif
            // Settles cells until the six picks (the cheapest usable preferred edges, 1 km apart) are final; cost[] and parent[] are
            // valid for settled cells only, which is all the picks and their paths use.
            var stop = new RouteStop(this, RouteStop.Mode.GreedyEdges, kind, preferred, source);
            Search(kind, source, sc, edgeCosts ?? EdgeCostsFor(kind), stop);
            float[] cost = sc.m_Cost;
            int[] parent = sc.m_Parent;
            List<int> picked = stop.m_Picked;
            edgeCell = -1;
            structure = float.PositiveInfinity;
            score = float.PositiveInfinity;
            if (picked.Count == 0)
            {
                return null;
            }
            float bestScore = float.PositiveInfinity;
            int tooMuchWater = 0;
            foreach (int e in picked)
            {
                List<int> cells = Backtrack(parent, e);
                int noAnchor = -1;
                RemoveLoops(cells, ref noAnchor);
                float waterRun = LongestWaterRun(cells);
                if (waterRun > kMaxWaterRun)
                {
                    // Not across a bay on a 5 km bridge.
                    tooMuchWater++;
                    continue;
                }
                var xs = new List<float>(cells.Count);
                var zs = new List<float>(cells.Count);
                foreach (int c in cells)
                {
                    xs.Add(-kHalf + (c % n + 0.5f) * kRouteCell);
                    zs.Add(-kHalf + (c / n + 0.5f) * kRouteCell);
                }
                if (xs.Count < 2)
                {
                    continue;
                }
                SnapToEdge(xs, zs, xs.Count - 1, Side(e));
                // Collapse grid staircases and tight switchbacks (matching BuildNet) in <0.1 ms before OptimalProfile
                // so PlanToEdge sees the true post-smoothing climb length and bridge height instead of a 16 km zig-zag.
                bool isRail = kind == PlannedKind.Rail;
                Simplify(xs, zs, 45f);
                MergeTightCorners(xs, zs, isRail ? 300f : 60f, isRail);
                CutPolylineLoops(xs, zs);
                var along = new float[xs.Count];
                for (int i = 1; i < xs.Count; i++)
                {
                    along[i] = along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
                }
                float[] py = OptimalProfile(xs, zs, along, grade, 50f, startAtGrade, true, out float pc);
                float total = cost[e] + kEdgeProfileWeight * pc;
                if (m_FRouteWaterAvoid && waterRun > kEdgeWaterFree)
                {
                    total += (waterRun - kEdgeWaterFree) * kEdgeWaterPenalty;
                }
                if (m_FRailBridgeLimit && (kind == PlannedKind.Rail || kind == PlannedKind.Road) && !float.IsPositiveInfinity(pc))
                {
                    float brLen = 0f, maxBr = 0f;
                    for (int i = 0; i < xs.Count; i++)
                    {
                        float eH = py[i] - PlanGround(xs[i], zs[i]);
                        if (eH > kModeBridgeElev)
                        {
                            float segL = (i > 0 ? 0.5f * (along[i] - along[i - 1]) : 0f) + (i + 1 < xs.Count ? 0.5f * (along[i + 1] - along[i]) : 0f);
                            brLen += segL;
                            if (eH > maxBr) maxBr = eH;
                        }
                    }
                    float brFrac = brLen / Math.Max(1f, along[along.Length - 1]);
                    if (brFrac > kEdgeBridgeFracFree) total += (brFrac - kEdgeBridgeFracFree) * kEdgeBridgeFracPenalty;
                    if (maxBr > kEdgeBridgeHeightFree) total += (maxBr - kEdgeBridgeHeightFree) * kEdgeBridgeHeightPenalty;
                }
                if (total < bestScore)
                {
                    bestScore = total;
                    edgeCell = e;
                    structure = pc / Math.Max(1f, along[along.Length - 1]);
                }
            }
            if (edgeCell < 0)
            {
                // None reaches its edge at ground level: the cheapest, for the caller to judge.
                string line = tooMuchWater == picked.Count
                    ? "route to edge: every candidate crosses too much water; using the cheapest anyway"
                    : "route to edge: no candidate reached its edge at ground level; using the cheapest anyway";
                if (logBuffer != null)
                {
                    logBuffer.Add(line);
                }
                else
                {
                    Log(line);
                }
                edgeCell = picked[0];
            }
            score = bestScore;
            return Backtrack(parent, edgeCell);
        }

        /// <summary>A cell test for Near; a struct so the scan below is specialised per test, with no delegate call per cell.</summary>
        private interface ICellTest
        {
            bool Test(int c);
        }

        private readonly struct WetTest : ICellTest
        {
            private readonly float[] m_H;
            private readonly bool[] m_River, m_Wet;

            public WetTest(float[] h, bool[] river, bool[] wet)
            {
                m_H = h;
                m_River = river;
                m_Wet = wet;
            }

            public bool Test(int c) => m_H[c] < 0.5f || m_River[c] || m_Wet[c];
        }

        private readonly struct OccupiedTest : ICellTest
        {
            private readonly bool[] m_Occupied;

            public OccupiedTest(bool[] occupied) => m_Occupied = occupied;

            public bool Test(int c) => m_Occupied[c];
        }

        /// <summary>Whether test holds for any cell within r cells of the given one.</summary>
        private static bool Near<T>(int cell, int r, T test) where T : struct, ICellTest
        {
            int n = kRouteRes, cx = cell % n, cz = cell / n;
            for (int z = Math.Max(0, cz - r); z <= Math.Min(n - 1, cz + r); z++)
            {
                for (int x = Math.Max(0, cx - r); x <= Math.Min(n - 1, cx + r); x++)
                {
                    if (test.Test(z * n + x))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>Whether the river, a hollow (future lake) or the sea lies within r cells.</summary>
        private bool NearWet(int cell, int r) => Near(cell, r, new WetTest(m_RouteH, m_RouteRiver, m_RouteWet));

        /// <summary>Whether an occupied cell (a road planned before) lies within r cells.</summary>
        private bool NearOccupied(int cell, int r) => m_Occupied != null && Near(cell, r, new OccupiedTest(m_Occupied));

        private static List<int> Backtrack(int[] parent, int end)
        {
            var cells = new List<int>();
            for (int c = end; c >= 0; c = parent[c])
            {
                cells.Add(c);
            }
            cells.Reverse();
            return cells;
        }

        /// <summary>Railway: edge to edge, through a point beside the start (not through the town site).</summary>
        private PlannedNet PlanRail(PlannedNet road)
        {
            int n = kRouteRes;
            // Beside the start, across from where the avenue leaves.
            float ax = 1f, az = 0f;
            if (road != null && road.Count > 4)
            {
                ax = road.m_X[4] - road.m_X[0];
                az = road.m_Z[4] - road.m_Z[0];
                float l = (float)Math.Sqrt(ax * ax + az * az);
                if (l > 1f)
                {
                    ax /= l;
                    az /= l;
                }
            }
            // The station point: of a few candidates, the one whose first half to an edge costs least to build.
            int via = -1, edgeA = -1;
            float firstStructure = float.PositiveInfinity, firstScore = float.PositiveInfinity;
            List<int> first = null;
            // All candidates see the same read-only route state (m_Avoid unset, m_Occupied unchanged), so they share one
            // node-cost array and run in parallel; per-candidate logs are flushed in candidate order for deterministic output.
            float[] railEdgeCosts = ComputeNodeCosts(PlannedKind.Rail);
            List<int> candidates = ViaCandidates(ax, az);
            int nc = candidates.Count;
            var halves = new List<int>[nc];
            var halfEdge = new int[nc];
            var halfStructure = new float[nc];
            var halfScore = new float[nc];
            var halfLog = new List<string>[nc];
            System.Threading.Tasks.Parallel.For(0, nc, i =>
            {
                halfLog[i] = new List<string>();
                halves[i] = PlanToEdge(PlannedKind.Rail, candidates[i], null, true, out halfEdge[i], out halfStructure[i], out halfScore[i],
                    railEdgeCosts, halfLog[i]);
            });
            for (int i = 0; i < nc; i++)
            {
                foreach (string line in halfLog[i])
                {
                    Log(line);
                }
                if (halves[i] != null && halfScore[i] < firstScore)
                {
                    first = halves[i];
                    via = candidates[i];
                    edgeA = halfEdge[i];
                    firstStructure = halfStructure[i];
                    firstScore = halfScore[i];
                }
            }
            if (first == null || float.IsPositiveInfinity(firstStructure))
            {
                // Every way out climbs faster than a railway can.
                Log("no railway: no map edge can be reached at ground level from beside the town");
                return null;
            }
            // The other half leaves the via point the opposite way (at least 120 degrees from the first half's end),
            // or both halves can head the same way and meet in a hairpin.
            float vx = via % n, vz = via / n;
            float dax = edgeA % n - vx, daz = edgeA / n - vz;
            float la = Math.Max(1f, (float)Math.Sqrt(dax * dax + daz * daz));
            float Cos(int c)
            {
                float dx = c % n - vx, dz = c / n - vz;
                float l = Math.Max(1f, (float)Math.Sqrt(dx * dx + dz * dz));
                return (dx * dax + dz * daz) / (l * la);
            }
            List<int> second;
            float secondStructure;
            m_Avoid = BuildRailAvoidMask(n, via, first);
            try
            {
                second = PlanToEdge(PlannedKind.Rail, via, c => Cos(c) <= -0.5f, true, out _, out secondStructure);
            }
            finally
            {
                m_Avoid = null;
            }
            float secondWater = second == null ? 0f : LongestWaterRun(second);
            // No reasonable way out on the other side: the line ends at the town.
            if (second == null || secondWater > kMaxWaterRun || secondStructure > kMaxSecondStructure)
            {
                if (secondWater > kMaxWaterRun)
                {
                    Log($"railway: no second outside connection, the way out the other side crosses {secondWater:F0} m of water");
                }
                else if (second != null && secondStructure > kMaxSecondStructure)
                {
                    Log(float.IsPositiveInfinity(secondStructure)
                        ? "railway: no second outside connection, no edge on the other side can be reached at ground level"
                        : $"railway: no second outside connection, the way out the other side would be mostly bridges and tunnels ({secondStructure:F1} per metre)");
                }
                return BuildNet(PlannedKind.Rail, first, toEdge: true, startAtGrade: true, crossing: road);
            }
            // Edge A -> via -> edge B as one line, so the turn at the via point is a proper curve.
            var cells = new List<int>(first.Count + second.Count);
            for (int i = first.Count - 1; i >= 0; i--)
            {
                cells.Add(first[i]);
            }
            int viaIndex = cells.Count - 1;
            for (int i = 1; i < second.Count; i++)
            {
                cells.Add(second[i]);
            }
            float removedLen = RemoveLoops(cells, ref viaIndex, out int removed);
            if (removedLen > 1100f)
            {
                // The second half retraced the first for over a kilometre before turning off, leaving a tight U-turn:
                // there is no way out on the other side.
                Log($"railway: no second outside connection, the way out the other side retraces the first for {removedLen:F0} m");
                return BuildNet(PlannedKind.Rail, first, toEdge: true, startAtGrade: true, crossing: road);
            }
            if (removed > 0)
            {
                Log($"railway: cut out {removed} cells ({removedLen:F0} m) where the line came back to itself");
            }
            PlannedNet both = BuildNet(PlannedKind.Rail, cells, toEdge: true, fromEdge: true, anchor: viaIndex, crossing: road);
            if (m_FRoutePolish && both != null)
            {
                RailBridgeStats(both, out float brShare, out float maxBr);
                if (maxBr > 48f || brShare > 0.35f)
                {
                    PlannedNet one = BuildNet(PlannedKind.Rail, first, toEdge: true, startAtGrade: true, crossing: road);
                    if (one != null)
                    {
                        RailBridgeStats(one, out float oneShare, out float oneMaxBr);
                        bool oneCleaner = (maxBr > 48f && oneMaxBr < maxBr - 4f) || (brShare > 0.35f && oneShare < brShare - 0.05f);
                        if (oneCleaner)
                        {
                            Log($"railway: dropped second half (2-sided bridge {brShare * 100f:F0}% / {maxBr:F0} m vs 1-sided {oneShare * 100f:F0}% / {oneMaxBr:F0} m)");
                            return one;
                        }
                    }
                }
            }
            return both;
        }

        private static void RailBridgeStats(PlannedNet net, out float bridgeShare, out float maxBridge)
        {
            float total = 0f, br = 0f;
            maxBridge = 0f;
            for (int i = 0; i + 1 < net.Count; i++)
            {
                float seg = Dist(net.m_X[i], net.m_Z[i], net.m_X[i + 1], net.m_Z[i + 1]);
                total += seg;
                if (net.m_Mode[i] == 1 || net.m_Mode[i + 1] == 1)
                {
                    br += seg;
                }
            }
            for (int i = 0; i < net.Count; i++)
            {
                if (net.m_Mode[i] == 1 && net.m_Elevation[i] > maxBridge)
                {
                    maxBridge = net.m_Elevation[i];
                }
            }
            bridgeShare = br / Math.Max(1f, total);
        }

        private static bool[] BuildRailAvoidMask(int n, int via, List<int> first)
        {
            // Keep the second half from leaving on the first half's side (tight U-turn) or retracing it beyond 400 m.
            var avoid = new bool[n * n];
            int vxi = via % n, vzi = via / n;
            int lead = first[first.Count - 1];
            foreach (int c in first)
            {
                if (Math.Max(Math.Abs(c % n - vxi), Math.Abs(c / n - vzi)) * kRouteCell >= 600f)
                {
                    lead = c;
                    break;
                }
            }
            float lx = lead % n - vxi, lz = lead / n - vzi;
            float ll = Math.Max(1f, (float)Math.Sqrt(lx * lx + lz * lz));
            int reach = (int)(700f / kRouteCell);
            float minDl = 112f / kRouteCell;
            for (int z = Math.Max(0, vzi - reach); z <= Math.Min(n - 1, vzi + reach); z++)
            {
                for (int x = Math.Max(0, vxi - reach); x <= Math.Min(n - 1, vxi + reach); x++)
                {
                    float dx = x - vxi, dz = z - vzi;
                    float dl = (float)Math.Sqrt(dx * dx + dz * dz);
                    if (dl >= minDl && dl <= reach && (dx * lx + dz * lz) / (dl * ll) > 0.3f)
                    {
                        avoid[z * n + x] = true;
                    }
                }
            }
            int pad = Math.Max(1, (int)Math.Round(168f / kRouteCell));
            foreach (int c in first)
            {
                int cx = c % n, cz = c / n;
                if (Math.Max(Math.Abs(cx - vxi), Math.Abs(cz - vzi)) * kRouteCell < 400f)
                {
                    continue;
                }
                for (int dz = -pad; dz <= pad; dz++)
                {
                    for (int dx = -pad; dx <= pad; dx++)
                    {
                        int x = cx + dx, z = cz + dz;
                        if (x >= 0 && z >= 0 && x < n && z < n)
                        {
                            avoid[z * n + x] = true;
                        }
                    }
                }
            }
            return avoid;
        }

        /// <summary>The longest run of sea cells along a path, in metres (hollows are not counted: in the mountains
        /// most are filled, not lakes).</summary>
        private float LongestWaterRun(List<int> cells)
        {
            int n = kRouteRes;
            float run = 0f, worst = 0f;
            for (int i = 1; i < cells.Count; i++)
            {
                int c = cells[i];
                bool isWater = m_RouteH[c] < 0.5f || (m_FRouteWaterAvoid && (m_RouteRiver[c] || m_RouteLake[c]));
                if (isWater)
                {
                    int p = cells[i - 1];
                    int dx = c % n - p % n, dz = c / n - p / n;
                    run += (float)Math.Sqrt(dx * dx + dz * dz) * kRouteCell;
                    worst = Math.Max(worst, run);
                }
                else
                {
                    run = 0f;
                }
            }
            return worst;
        }

        /// <summary>
        /// Candidate railway station points beside the town (PlanRail keeps the cheapest line): the old spot 600 m out
        /// square to the avenue, plus the best spot (near town height, gentle, dry, off the avenue's way out) on a ring
        /// 300-900 m outside the starting tiles, in each of three directions.
        /// </summary>
        private List<int> ViaCandidates(float ax, float az)
        {
            int n = kRouteRes;
            var list = new List<int>();
            int fixedSpot = Cell(m_SiteX - az * (m_SiteR + 600f), m_SiteZ + ax * (m_SiteR + 600f));
            if (m_RouteH[fixedSpot] < 1f)
            {
                // Prefer the dry side; when both are wet, the less shallow one.
                int otherSpot = Cell(m_SiteX + az * (m_SiteR + 600f), m_SiteZ - ax * (m_SiteR + 600f));
                if (m_RouteH[otherSpot] > m_RouteH[fixedSpot])
                {
                    fixedSpot = otherSpot;
                }
                Log($"via candidates: station spot under water; kept the less wet side (ground {m_RouteH[fixedSpot]:F1} m)");
            }
            list.Add(fixedSpot);
            int start = Cell(m_SiteX, m_SiteZ);
            float townH = m_RouteHs[start];
            // Best spot per 120 degree sector.
            var best = new int[] { -1, -1, -1 };
            var bestScore = new float[] { float.MaxValue, float.MaxValue, float.MaxValue };
            for (int a = 0; a < 24; a++)
            {
                float ang = a * (float)Math.PI / 12f;
                float dx = (float)Math.Cos(ang), dz = (float)Math.Sin(ang);
                float along = dx * ax + dz * az;
                if (along > 0.5f)
                {
                    continue;
                }
                int sector = a / 8;
                for (float off = m_SiteR + 300f; off <= m_SiteR + 900f; off += 150f)
                {
                    float x = m_SiteX + dx * off, z = m_SiteZ + dz * off;
                    if (Math.Abs(x) > kHalf - 112f || Math.Abs(z) > kHalf - 112f)
                    {
                        continue;
                    }
                    int c = Cell(x, z);
                    if (m_RouteH[c] < 1f || NearWet(c, Math.Max(1, (int)Math.Round(56f / kRouteCell))))
                    {
                        continue;
                    }
                    int cx = c % n, cz = c / n;
                    float sx = (m_RouteHs[cz * n + Math.Min(n - 1, cx + 1)] - m_RouteHs[cz * n + Math.Max(0, cx - 1)]) / (2f * kRouteCell);
                    float sz = (m_RouteHs[Math.Min(n - 1, cz + 1) * n + cx] - m_RouteHs[Math.Max(0, cz - 1) * n + cx]) / (2f * kRouteCell);
                    float slope = (float)Math.Sqrt(sx * sx + sz * sz);
                    // Metres of height difference, slope in %, a little for heading the avenue's way and for distance.
                    float score = Math.Abs(m_RouteHs[c] - townH) + 2f * slope * 100f + 10f * (along + 1f) + off / 100f;
                    if (score < bestScore[sector])
                    {
                        bestScore[sector] = score;
                        best[sector] = c;
                    }
                }
            }
            foreach (int c in best)
            {
                if (c >= 0 && !list.Contains(c))
                {
                    list.Add(c);
                }
            }
            return list;
        }

        /// <summary>Ship lane: deep water from the edge to a spot off the coast nearest the start.</summary>
        private PlannedNet PlanShipLane(int start)
        {
            int n = kRouteRes;
            int sx = start % n, sz = start / n;
            int target = -1;
            float bestD = float.MaxValue;
            for (int i = 0; i < n * n; i++)
            {
                if (m_RouteH[i] > kShipDeepWater)
                {
                    continue;
                }
                float dx = i % n - sx, dz = i / n - sz;
                float d = dx * dx + dz * dz;
                if (d < bestD)
                {
                    bestD = d;
                    target = i;
                }
            }
            if (target < 0 || Math.Sqrt(bestD) * kRouteCell > 6000f)
            {
                Log("no ship lane: no deep water near the start");
                return null;
            }
            return PlanRoute(PlannedKind.Ship, target, -1, out _);
        }

        /// <summary>Island: avenue to the coast nearest a map edge, then a tunnel under the sea to that edge.</summary>
        private PlannedNet PlanIslandRoad(int start)
        {
            return WithScratch(sc => PlanIslandRoad(start, sc));
        }

        private PlannedNet PlanIslandRoad(int start, RouteScratch sc)
        {
            int n = kRouteRes;
            // Road search, but only over land.
            m_LandOnly = true;
            try
            {
#if FLOOD_BENCH
                CaptureRoute(PlannedKind.Road, start, 3, null);
#endif
                Search(PlannedKind.Road, start, sc, EdgeCostsFor(PlannedKind.Road), new RouteStop(this, RouteStop.Mode.Coast, PlannedKind.Road, null));
            }
            finally
            {
                m_LandOnly = false;
            }
            float[] cost = sc.m_Cost;
            int[] parent = sc.m_Parent;
            int portal = -1;
            float best = float.PositiveInfinity;
            for (int i = 0; i < n * n; i++)
            {
                if (float.IsPositiveInfinity(cost[i]) || !IsCoastCell(i, out float toEdge))
                {
                    continue;
                }
                float score = cost[i] + kCoastEdgeWeight * toEdge;
                if (score < best)
                {
                    best = score;
                    portal = i;
                }
            }
            if (portal < 0)
            {
                Log("no island road: no coast reachable");
                return null;
            }
            List<int> land = Backtrack(parent, portal);
            int portalIdx = land.Count - 1;
            // Straight on under the sea to the nearest edge.
            int px = portal % n, pz = portal / n;
            int dW = px, dE = n - 1 - px, dS = pz, dN = n - 1 - pz;
            int m = Math.Min(Math.Min(dW, dE), Math.Min(dS, dN));
            int stepX = m == dW ? -1 : m == dE ? 1 : 0;
            int stepZ = stepX != 0 ? 0 : (m == dS ? -1 : 1);
            int cx = px, cz = pz;
            while (cx > 0 && cz > 0 && cx < n - 1 && cz < n - 1)
            {
                cx += stepX;
                cz += stepZ;
                land.Add(cz * n + cx);
            }
            return BuildNet(PlannedKind.Road, land, toEdge: true, tunnelFromCell: portalIdx);
        }
    }
}
