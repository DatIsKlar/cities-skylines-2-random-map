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
    /// Plans the mod's own outside connections on the natural terrain, then hands them to the fitting as constraints.
    /// Dijkstra on a 256 grid (56 m cells) with per-kind slope and water costs, then corner-cutting, resampling and
    /// a grade-limited height profile.
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        private const int kRouteRes = 256;
        private const float kRouteCell = 2f * kHalf / kRouteRes;

        private float[] m_RouteH;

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

        private void PlanConnections()
        {
            int n = kRouteRes;
            m_RouteH = new float[n * n];
            m_RouteRiver = new bool[n * n];
            m_RouteRiverNear = new bool[n * n];
            System.Threading.Tasks.Parallel.For(0, n, z =>
            {
                for (int x = 0; x < n; x++)
                {
                    float wx = -kHalf + (x + 0.5f) * kRouteCell, wz = -kHalf + (z + 0.5f) * kRouteCell;
                    m_RouteH[z * n + x] = NaturalCtrlHeight(wx, wz);
                    m_RouteRiver[z * n + x] = !float.IsNaN(RiverSurfaceAt(wx, wz, 30f));
                    m_RouteRiverNear[z * n + x] = !m_RouteRiver[z * n + x] && !float.IsNaN(RiverSurfaceAt(wx, wz, 300f));
                }
            });

            m_RouteHs = SmoothedRouteHeights();
            m_RouteLake = FindRouteHollows(2f);
            m_RouteWet = FindRouteHollows(0.3f);
            if (m_HlMask != null || m_TlMask != null)
            {
                // The head lake: everything under its set water level, not only the deep hollow (a road across its
                // shallow end held it down).
                for (int i = 0; i < n * n; i++)
                {
                    float wx = -kHalf + (i % n + 0.5f) * kRouteCell, wz = -kHalf + (i / n + 0.5f) * kRouteCell;
                    if (InHeadLake(wx, wz, m_RouteH[i]) || InTerminalLake(wx, wz, m_RouteH[i]))
                    {
                        m_RouteLake[i] = true;
                        m_RouteWet[i] = true;
                    }
                }
            }
            // No lake forms on the starting tiles (the hydrology fills them), so they do not count as hollows.
            for (int i = 0; i < n * n; i++)
            {
                if (m_StartMask[CtrlIndexOfRouteCell(i)] > 0.5f)
                {
                    m_RouteLake[i] = false;
                    m_RouteWet[i] = false;
                }
            }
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
                PlannedNet rail = PlanRail(start, road);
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
        private float StepCost(PlannedKind kind, int a, int b, float dist)
        {
            float ha = m_RouteH[a], hb = m_RouteH[b];
            bool water = hb < 0.5f || m_RouteRiver[b];
            float g = Math.Abs(hb - ha) / dist;
            float extra = 0f;
            if (m_Occupied != null && m_Occupied[b])
            {
                extra += dist * 25f;
            }
            if (m_Avoid != null && m_Avoid[b])
            {
                extra += dist * 60f;
            }
            if (kind != PlannedKind.Road && m_StartMask[CtrlIndexOfRouteCell(b)] > 0.5f)
            {
                extra += dist * 15f;
            }
            if (m_RouteRiverNear[b] && kind != PlannedKind.Ship)
            {
                extra += dist * (kind == PlannedKind.Power ? 2f : 4f);
            }
            if (m_RouteLake[b] && kind != PlannedKind.Ship)
            {
                // Like water: a line through a future lake ends up on a long bridge or under it.
                extra += dist * 20f;
            }
            if (m_RouteShore[b] && kind == PlannedKind.Rail)
            {
                extra += dist * 8f;
            }
            switch (kind)
            {
                case PlannedKind.Ship:
                    if (hb > -14f)
                    {
                        return float.PositiveInfinity;
                    }
                    // Prefer deep water away from the shore.
                    return dist * (1f + 20f / Math.Max(1f, -hb)) + extra;
                case PlannedKind.Power:
                    if (water)
                    {
                        return float.PositiveInfinity;
                    }
                    return dist * (1f + (g / 0.2f) * (g / 0.2f)) + extra;
                case PlannedKind.Rail:
                {
                    if (m_RouteHs != null)
                    {
                        // Grade on the lie of the land, not cell to cell: otherwise every gully counts as a climb, and
                        // the line winds along whatever is locally flat, mostly on bridges and in tunnels.
                        float gs = Math.Abs(m_RouteHs[b] - m_RouteHs[a]) / dist;
                        float bump = Math.Abs(m_RouteH[b] - m_RouteHs[b]);
                        float across = CrossSlope(a, b);
                        float cs = dist * (1f + 4f * (gs / 0.025f) * (gs / 0.025f) + Math.Min(6f, 0.02f * bump * bump)
                                           + Math.Min(6f, 25f * Math.Max(0f, across - 0.1f) * Math.Max(0f, across - 0.1f))) + extra;
                        return water ? cs + dist * 30f : cs;
                    }
                    // Water costs enough that a railway crosses it rather than following it (at 8x it ran along rivers
                    // on bridges).
                    float c = dist * (1f + 4f * (g / 0.025f) * (g / 0.025f)) + extra;
                    return water ? c + dist * 30f : c;
                }
                default:
                {
                    if (water && m_LandOnly)
                    {
                        return float.PositiveInfinity;
                    }
                    float c = dist * (1f + 3f * (g / 0.05f) * (g / 0.05f)) + extra;
                    return water ? c + dist * 20f : c;
                }
            }
        }

        private float[] SmoothedRouteHeights()
        {
            int n = kRouteRes;
            var h = new float[n * n];
            var tmp = new float[n * n];
            for (int i = 0; i < n * n; i++)
            {
                h[i] = Math.Max(0f, m_RouteH[i]);
            }
            for (int pass = 0; pass < 3; pass++)
            {
                BoxBlur(h, tmp, n, 2, true);
                BoxBlur(tmp, h, n, 2, false);
            }
            return h;
        }

        /// <summary>Slope of the smoothed land across the step from a to b, at b.</summary>
        private float CrossSlope(int a, int b)
        {
            int n = kRouteRes;
            int bx = b % n, bz = b / n;
            int x0 = Math.Max(0, bx - 1), x1 = Math.Min(n - 1, bx + 1), z0 = Math.Max(0, bz - 1), z1 = Math.Min(n - 1, bz + 1);
            float gx = (m_RouteHs[bz * n + x1] - m_RouteHs[bz * n + x0]) / ((x1 - x0) * kRouteCell);
            float gz = (m_RouteHs[z1 * n + bx] - m_RouteHs[z0 * n + bx]) / ((z1 - z0) * kRouteCell);
            float dx = bx - a % n, dz = bz - a / n;
            float l = (float)Math.Sqrt(dx * dx + dz * dz);
            return Math.Abs(-gx * dz + gz * dx) / l;
        }

        /// <summary>Dry, non-river cells within two cells of the sea or a hollow (see m_RouteShore).</summary>
        private bool[] FindShore(bool[] hollow)
        {
            int n = kRouteRes;
            var shore = new bool[n * n];
            for (int i = 0; i < n * n; i++)
            {
                if (m_RouteH[i] >= 0.5f && !hollow[i])
                {
                    continue;
                }
                int cx = i % n, cz = i / n;
                for (int dz = -2; dz <= 2; dz++)
                {
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int x = cx + dx, z = cz + dz;
                        if (x < 0 || z < 0 || x >= n || z >= n)
                        {
                            continue;
                        }
                        int c = z * n + x;
                        if (m_RouteH[c] >= 0.5f && !m_RouteRiver[c] && !m_RouteLake[c])
                        {
                            shore[c] = true;
                        }
                    }
                }
            }
            return shore;
        }

        /// <summary>
        /// Priority flood of the route grid from the edge, the sea and the river: cells at least minDepth under their
        /// spill level.
        /// </summary>
        private bool[] FindRouteHollows(float minDepth)
        {
            int n = kRouteRes;
            var filled = new float[n * n];
            var done = new bool[n * n];
            var heap = new MinHeap(n * 8);
            for (int i = 0; i < n * n; i++)
            {
                int x = i % n, z = i / n;
                if (x == 0 || z == 0 || x == n - 1 || z == n - 1 || m_RouteH[i] < 0f || m_RouteRiver[i])
                {
                    filled[i] = m_RouteH[i];
                    done[i] = true;
                    heap.Push(m_RouteH[i], i);
                }
            }
            while (heap.Count > 0)
            {
                heap.Pop(out float level, out int c);
                int cx = c % n, cz = c / n;
                for (int k = 0; k < 8; k++)
                {
                    int nx = cx + kRx[k], nz = cz + kRz[k];
                    if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                    {
                        continue;
                    }
                    int nb = nz * n + nx;
                    if (done[nb])
                    {
                        continue;
                    }
                    done[nb] = true;
                    filled[nb] = Math.Max(m_RouteH[nb], level);
                    heap.Push(filled[nb], nb);
                }
            }
            var hollow = new bool[n * n];
            for (int i = 0; i < n * n; i++)
            {
                hollow[i] = filled[i] - m_RouteH[i] >= minDepth;
            }
            return hollow;
        }

        private static int CtrlIndexOfRouteCell(int c)
        {
            int f = kCtrlRes / kRouteRes;
            return (c / kRouteRes * f + f / 2) * kCtrlRes + c % kRouteRes * f + f / 2;
        }

        /// <summary>Marks the route cells within ~110 m of a planned net as taken.</summary>
        private void Occupy(PlannedNet net)
        {
            int n = kRouteRes;
            if (m_Occupied == null)
            {
                m_Occupied = new bool[n * n];
            }
            for (int i = 0; i < net.Count; i++)
            {
                int c = Cell(net.m_X[i], net.m_Z[i]);
                int cx = c % n, cz = c / n;
                for (int dz = -2; dz <= 2; dz++)
                {
                    for (int dx = -2; dx <= 2; dx++)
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

        private static readonly int[] kRx = { 1, -1, 0, 0, 1, 1, -1, -1 };
        private static readonly int[] kRz = { 0, 0, 1, -1, 1, -1, 1, -1 };

        /// <summary>Dijkstra from source; fills cost and parent arrays.</summary>
        private void Search(PlannedKind kind, int source, float[] cost, int[] parent)
        {
            int n = kRouteRes;
            for (int i = 0; i < cost.Length; i++)
            {
                cost[i] = float.PositiveInfinity;
                parent[i] = -1;
            }
            var heap = new MinHeap(4096);
            cost[source] = 0f;
            heap.Push(0f, source);
            while (heap.Count > 0)
            {
                heap.Pop(out float c, out int a);
                if (c > cost[a])
                {
                    continue;
                }
                int ax = a % n, az = a / n;
                for (int k = 0; k < 8; k++)
                {
                    int bx = ax + kRx[k], bz = az + kRz[k];
                    if (bx < 0 || bz < 0 || bx >= n || bz >= n)
                    {
                        continue;
                    }
                    int b = bz * n + bx;
                    float dist = (k < 4 ? 1f : 1.4142f) * kRouteCell;
                    float step = StepCost(kind, a, b, dist);
                    if (float.IsPositiveInfinity(step))
                    {
                        continue;
                    }
                    float nc = c + step;
                    if (nc < cost[b])
                    {
                        cost[b] = nc;
                        parent[b] = a;
                        heap.Push(nc, b);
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
            int n = kRouteRes;
            var cost = new float[n * n];
            var parent = new int[n * n];
            Search(kind, source, cost, parent);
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
            if (kind != PlannedKind.Ship && (m_RouteH[i] < 1f || NearWet(i, 2)))
            {
                // Not out over water: an edge beside a future lake or the river put the connection in it (the edge cell
                // itself drains, so it never counts as a hollow).
                return false;
            }
            // A railway not out through the avenue's gap (both left at the same point, the rail piers on the road).
            return kind != PlannedKind.Rail || !NearOccupied(i, 4);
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
            out float score)
        {
            int n = kRouteRes;
            float grade = kind == PlannedKind.Rail ? 0.025f : 0.06f;
            var cost = new float[n * n];
            var parent = new int[n * n];
            Search(kind, source, cost, parent);
            var edges = new List<int>();
            for (int i = 0; i < n * n; i++)
            {
                if (Side(i) >= 0 && !float.IsPositiveInfinity(cost[i]) && EdgeUsable(kind, i) && (preferred == null || preferred(i)))
                {
                    edges.Add(i);
                }
            }
            edges.Sort((a, b) => cost[a] != cost[b] ? cost[a].CompareTo(cost[b]) : a.CompareTo(b));
            var picked = new List<int>();
            foreach (int e in edges)
            {
                bool near = false;
                foreach (int q in picked)
                {
                    near |= Math.Max(Math.Abs(q % n - e % n), Math.Abs(q / n - e / n)) * kRouteCell < 1000f;
                }
                if (!near)
                {
                    picked.Add(e);
                    if (picked.Count == 6)
                    {
                        break;
                    }
                }
            }
            edgeCell = -1;
            structure = float.PositiveInfinity;
            score = float.PositiveInfinity;
            if (picked.Count == 0)
            {
                return null;
            }
            float bestScore = float.PositiveInfinity;
            foreach (int e in picked)
            {
                List<int> cells = Backtrack(parent, e);
                if (LongestWaterRun(cells) > 1500f)
                {
                    // Not across a bay on a 5 km bridge.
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
                var along = new float[xs.Count];
                for (int i = 1; i < xs.Count; i++)
                {
                    along[i] = along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
                }
                OptimalProfile(xs, zs, along, grade, 50f, startAtGrade, true, out float pc);
                float sc = cost[e] + 2f * pc;
                if (sc < bestScore)
                {
                    bestScore = sc;
                    edgeCell = e;
                    structure = pc / Math.Max(1f, along[along.Length - 1]);
                }
            }
            if (edgeCell < 0)
            {
                // None reaches its edge at ground level: the cheapest, for the caller to judge.
                edgeCell = picked[0];
            }
            score = bestScore;
            return Backtrack(parent, edgeCell);
        }

        /// <summary>Whether the river, a hollow (future lake) or the sea lies within r cells.</summary>
        private bool NearWet(int cell, int r)
        {
            int n = kRouteRes, cx = cell % n, cz = cell / n;
            for (int z = Math.Max(0, cz - r); z <= Math.Min(n - 1, cz + r); z++)
            {
                for (int x = Math.Max(0, cx - r); x <= Math.Min(n - 1, cx + r); x++)
                {
                    int c = z * n + x;
                    if (m_RouteH[c] < 0.5f || m_RouteRiver[c] || m_RouteWet[c])
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>Whether an occupied cell (a road planned before) lies within r cells.</summary>
        private bool NearOccupied(int cell, int r)
        {
            if (m_Occupied == null)
            {
                return false;
            }
            int n = kRouteRes, cx = cell % n, cz = cell / n;
            for (int z = Math.Max(0, cz - r); z <= Math.Min(n - 1, cz + r); z++)
            {
                for (int x = Math.Max(0, cx - r); x <= Math.Min(n - 1, cx + r); x++)
                {
                    if (m_Occupied[z * n + x])
                    {
                        return true;
                    }
                }
            }
            return false;
        }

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
        private PlannedNet PlanRail(int start, PlannedNet road)
        {
            int n = kRouteRes;
            StyleParams p = m_P;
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
            foreach (int candidate in ViaCandidates(ax, az))
            {
                List<int> half = PlanToEdge(PlannedKind.Rail, candidate, null, true, out int e, out float st, out float sc);
                if (half != null && sc < firstScore)
                {
                    first = half;
                    via = candidate;
                    edgeA = e;
                    firstStructure = st;
                    firstScore = sc;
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
            // The second half may not follow the first back out (beyond 400 m of the via point), or it makes a hairpin
            // with the tracks side by side.
            m_Avoid = new bool[n * n];
            int vxi = via % n, vzi = via / n;
            // Nor leave the via point on the first half's side (a tight U-turn).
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
            for (int z = Math.Max(0, vzi - reach); z <= Math.Min(n - 1, vzi + reach); z++)
            {
                for (int x = Math.Max(0, vxi - reach); x <= Math.Min(n - 1, vxi + reach); x++)
                {
                    float dx = x - vxi, dz = z - vzi;
                    float dl = (float)Math.Sqrt(dx * dx + dz * dz);
                    if (dl >= 2f && dl <= reach && (dx * lx + dz * lz) / (dl * ll) > 0.3f)
                    {
                        m_Avoid[z * n + x] = true;
                    }
                }
            }
            foreach (int c in first)
            {
                int cx = c % n, cz = c / n;
                if (Math.Max(Math.Abs(cx - vxi), Math.Abs(cz - vzi)) * kRouteCell < 400f)
                {
                    continue;
                }
                for (int dz = -3; dz <= 3; dz++)
                {
                    for (int dx = -3; dx <= 3; dx++)
                    {
                        int x = cx + dx, z = cz + dz;
                        if (x >= 0 && z >= 0 && x < n && z < n)
                        {
                            m_Avoid[z * n + x] = true;
                        }
                    }
                }
            }
            List<int> second = PlanToEdge(PlannedKind.Rail, via, c => Cos(c) <= -0.5f, true, out int edgeB, out float secondStructure);
            m_Avoid = null;
            float secondWater = second == null ? 0f : LongestWaterRun(second);
            // No reasonable way out on the other side: the line ends at the town. A profile costing over 3 per metre is
            // about half tunnel.
            if (second == null || Cos(edgeB) > -0.2f || secondWater > 1500f || secondStructure > 3f)
            {
                if (secondWater > 1500f)
                {
                    Log($"railway: no second outside connection, the way out the other side crosses {secondWater:F0} m of water");
                }
                else if (second != null && secondStructure > 3f)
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
            int removed = RemoveLoops(cells, ref viaIndex);
            if (removed > 20)
            {
                // The second half retraced the first for over a kilometre before turning off, leaving a tight U-turn:
                // there is no way out on the other side.
                Log($"railway: no second outside connection, the way out the other side retraces the first for {removed} cells");
                return BuildNet(PlannedKind.Rail, first, toEdge: true, startAtGrade: true, crossing: road);
            }
            if (removed > 0)
            {
                Log($"railway: cut out {removed} cells where the line came back to itself");
            }
            return BuildNet(PlannedKind.Rail, cells, toEdge: true, fromEdge: true, anchor: viaIndex, crossing: road);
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
                if (m_RouteH[c] < 0.5f)
                {
                    int p = cells[i - 1];
                    run += (p % n != c % n && p / n != c / n ? 1.414f : 1f) * kRouteCell;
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
                fixedSpot = Cell(m_SiteX + az * (m_SiteR + 600f), m_SiteZ - ax * (m_SiteR + 600f));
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
                    if (Math.Abs(x) > kHalf - 2f * kRouteCell || Math.Abs(z) > kHalf - 2f * kRouteCell)
                    {
                        continue;
                    }
                    int c = Cell(x, z);
                    if (m_RouteH[c] < 1f || NearWet(c, 1))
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
                if (m_RouteH[i] > -16f)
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
            PlannedNet lane = PlanRoute(PlannedKind.Ship, target, -1, out _);
            return lane;
        }

        /// <summary>Island: avenue to the coast nearest a map edge, then a tunnel under the sea to that edge.</summary>
        private PlannedNet PlanIslandRoad(int start)
        {
            int n = kRouteRes;
            var cost = new float[n * n];
            var parent = new int[n * n];
            // Road search, but only over land.
            m_LandOnly = true;
            Search(PlannedKind.Road, start, cost, parent);
            m_LandOnly = false;
            int portal = -1;
            float best = float.PositiveInfinity;
            for (int i = 0; i < n * n; i++)
            {
                if (float.IsPositiveInfinity(cost[i]) || m_RouteH[i] < 2f)
                {
                    continue;
                }
                int x = i % n, z = i / n;
                bool coast = false;
                for (int k = 0; k < 4 && !coast; k++)
                {
                    int bx = x + kRx[k], bz = z + kRz[k];
                    coast = bx >= 0 && bz >= 0 && bx < n && bz < n && m_RouteH[bz * n + bx] < 0f;
                }
                if (!coast)
                {
                    continue;
                }
                float toEdge = Math.Min(Math.Min(x, n - 1 - x), Math.Min(z, n - 1 - z)) * kRouteCell;
                float score = cost[i] + 3f * toEdge;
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
            return BuildNet(PlannedKind.Road, land, toEdge: true, tunnelFromCell: land.IndexOf(portal));
        }

        // ------------------------------------------------------------------ geometry and profile

        /// <summary>Cells -> smooth polyline with a height profile.</summary>
        private PlannedNet BuildNet(PlannedKind kind, List<int> cells, bool toEdge, int tunnelFromCell = -1, bool fromEdge = false, int anchor = -1,
            bool startAtGrade = false, PlannedNet crossing = null)
        {
            int n = kRouteRes;
            var xs = new List<float>();
            var zs = new List<float>();
            foreach (int c in cells)
            {
                xs.Add(-kHalf + (c % n + 0.5f) * kRouteCell);
                zs.Add(-kHalf + (c / n + 0.5f) * kRouteCell);
            }
            float anchorX = anchor >= 0 ? xs[anchor] : float.NaN, anchorZ = anchor >= 0 ? zs[anchor] : float.NaN;
            if (toEdge && xs.Count > 0)
            {
                // Put the last point exactly on the map edge, where the game makes it an outside connection.
                int last = cells[cells.Count - 1];
                SnapToEdge(xs, zs, xs.Count - 1, Side(last));
            }
            if (fromEdge && xs.Count > 0)
            {
                SnapToEdge(xs, zs, 0, Side(cells[0]));
            }
            float tunnelStartLen = -1f;
            if (tunnelFromCell >= 0)
            {
                tunnelStartLen = 0f;
                for (int i = 1; i <= tunnelFromCell && i < xs.Count; i++)
                {
                    tunnelStartLen += Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
                }
            }

            // The grid path is a staircase: straighten it first, then round the corners.
            if (kind == PlannedKind.Rail || kind == PlannedKind.Road && tunnelFromCell < 0)
            {
                // A railway runs in long straights joined by wide curves: the grid path is pulled straight wherever
                // that costs no deeper cuts or fills and no more water, town or river bank, and the corners become
                // circular arcs. The avenue the same way with tighter curves.
                bool rail = kind == PlannedKind.Rail;
                int straights = StringPull(xs, zs, anchor, rail);
                Simplify(xs, zs, 30f);
                float radius = rail ? 900f : 350f;
                float minRadius = rail ? 300f : 60f;
                int merged = MergeTightCorners(xs, zs, minRadius, rail);
                int shrunk = Fillet(xs, zs, radius, minRadius);
                Log($"{(rail ? "railway" : "avenue")}: {straights} straight stretches, curves of {minRadius:F0}-{radius:F0} m radius" +
                    (shrunk > 0 ? $", {shrunk} tightened to stay out of water" : "") + (merged > 0 ? $", {merged} cramped corners merged" : ""));
            }
            else
            {
                Simplify(xs, zs, kind == PlannedKind.Ship ? 120f : 45f);
                for (int s = 0; s < 4; s++)
                {
                    Chaikin(xs, zs);
                }
            }
            // Nothing a net does lies outside the map; a point that does is a broken curve (see Fillet).
            int outside = 0;
            for (int i = 0; i < xs.Count; i++)
            {
                if (Math.Abs(xs[i]) > kHalf + 1f || Math.Abs(zs[i]) > kHalf + 1f || float.IsNaN(xs[i]) || float.IsNaN(zs[i]))
                {
                    outside++;
                    xs[i] = float.IsNaN(xs[i]) ? 0f : Clamp(xs[i], -kHalf, kHalf);
                    zs[i] = float.IsNaN(zs[i]) ? 0f : Clamp(zs[i], -kHalf, kHalf);
                }
            }
            if (outside > 0)
            {
                Log($"{kind}: {outside} point(s) off the map put back on it (a broken curve)");
            }
            int loops = CutPolylineLoops(xs, zs);
            if (loops > 0)
            {
                Log($"{kind}: cut out {loops} loop(s) where the smoothed line crossed itself");
            }
            float spacing = kind == PlannedKind.Rail ? 90f : kind == PlannedKind.Ship ? 150f : kind == PlannedKind.Power ? 120f : 70f;
            Resample(xs, zs, spacing);
            if (kind == PlannedKind.Rail || kind == PlannedKind.Road)
            {
                int eased = RelaxTightCurves(xs, zs, kind == PlannedKind.Rail ? 280f : 55f);
                if (eased > 0)
                {
                    Log($"{kind}: eased {eased} point(s) of too tight curves");
                }
            }

            var net = new PlannedNet { m_Kind = kind };
            int count = xs.Count;
            var ground = new float[count];
            var along = new float[count];
            for (int i = 0; i < count; i++)
            {
                ground[i] = NaturalCtrlHeight(xs[i], zs[i]);
                along[i] = i == 0 ? 0f : along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }

            // Both ends of every piece crossing a river are bridge points, checked along the whole piece (sparse points
            // stepped over narrow streams, and a crossing became a dam).
            var riverUnder = new float[count];
            for (int i = 0; i < count; i++)
            {
                riverUnder[i] = float.NaN;
            }
            if (kind == PlannedKind.Road || kind == PlannedKind.Rail)
            {
                for (int i = 0; i + 1 < count; i++)
                {
                    float rs = RiverAlong(xs[i], zs[i], xs[i + 1], zs[i + 1]);
                    if (!float.IsNaN(rs))
                    {
                        riverUnder[i] = float.IsNaN(riverUnder[i]) ? rs : Math.Max(riverUnder[i], rs);
                        riverUnder[i + 1] = float.IsNaN(riverUnder[i + 1]) ? rs : Math.Max(riverUnder[i + 1], rs);
                    }
                }
            }

            var y = new float[count];
            float coastAlong = float.MaxValue;
            switch (kind)
            {
                case PlannedKind.Ship:
                    for (int i = 0; i < count; i++) y[i] = 0f;
                    break;
                case PlannedKind.Power:
                    for (int i = 0; i < count; i++) y[i] = ground[i];
                    break;
                default:
                {
                    float grade = kind == PlannedKind.Rail ? 0.025f : 0.06f;
                    float window = kind == PlannedKind.Rail ? 350f : 180f;
                    if (tunnelStartLen < 0f)
                    {
                        float anchorAlong = -1f;
                        if (!float.IsNaN(anchorX))
                        {
                            float best = float.MaxValue;
                            for (int i = 0; i < count; i++)
                            {
                                float d = Dist(xs[i], zs[i], anchorX, anchorZ);
                                if (d < best)
                                {
                                    best = d;
                                    anchorAlong = along[i];
                                }
                            }
                        }
                        y = OptimalProfile(xs, zs, along, grade, 25f, fromEdge || startAtGrade, toEdge, out float profileCost, crossing, anchorAlong);
                        if (float.IsPositiveInfinity(profileCost))
                        {
                            // No profile reaches the edge at ground level within the grade: the best one anyway.
                            y = OptimalProfile(xs, zs, along, grade, 25f, startAtGrade, false, out _, crossing, anchorAlong);
                            Log($"{kind}: the edge cannot be reached at ground level within the grade");
                        }
                        // Both ends of a piece over the river stay a bridge 10 m above its water; ramps keep the grade.
                        for (int i = 0; i < count; i++)
                        {
                            if (!float.IsNaN(riverUnder[i]))
                            {
                                y[i] = Math.Max(y[i], riverUnder[i] + 10f);
                            }
                        }
                        ClampGradeUp(y, along, grade);
                        break;
                    }
                    // Over water a deck stands above the water, else the profile follows smoothed ground.
                    var target = new float[count];
                    for (int i = 0; i < count; i++)
                    {
                        target[i] = Math.Max(ground[i], 0f);
                    }
                    Smooth(target, along, window);
                    for (int i = 0; i < count; i++)
                    {
                        y[i] = ground[i] < 0.5f ? Math.Max(target[i], 12f) : target[i];
                        // A river is bridged 10 m above its own water (above sea level on a flowing river).
                        if (!float.IsNaN(riverUnder[i]))
                        {
                            y[i] = Math.Max(y[i], riverUnder[i] + 10f);
                        }
                    }
                    if (tunnelStartLen >= 0f)
                    {
                        // The coast on the smoothed line: the last land before the first sea past the portal (not the
                        // last land on the whole line, which may be another island).
                        int lastLand = 0;
                        for (int i = 0; i < count; i++)
                        {
                            if (ground[i] >= 0.5f)
                            {
                                lastLand = i;
                            }
                            else if (along[i] >= tunnelStartLen - 100f)
                            {
                                break;
                            }
                        }
                        TunnelProfile(y, along, along[lastLand]);
                        coastAlong = along[lastLand];
                    }
                    ClampGrade(y, along, grade);
                    break;
                }
            }

            for (int i = 0; i < count; i++)
            {
                float e = y[i] - ground[i];
                bool underSea = along[i] > coastAlong;
                bool overRiver = !float.IsNaN(riverUnder[i]) && !underSea;
                sbyte mode = kind == PlannedKind.Ship || kind == PlannedKind.Power ? (sbyte)0
                    : underSea ? (sbyte)-1
                    : overRiver || e > 4f ? (sbyte)1
                    : e < -1.5f ? (sbyte)-1
                    : (sbyte)0;
                net.m_X.Add(xs[i]);
                net.m_Z.Add(zs[i]);
                net.m_Y.Add(y[i] + m_Req.m_SeaLevel);
                net.m_Elevation.Add(e);
                net.m_Mode.Add(mode);
                net.m_UnderSea.Add(underSea);
                net.m_OverRiver.Add(overRiver);
            }
            return net;
        }

        /// <summary>
        /// The track's heights: the cheapest profile within the grade, by dynamic programming over heights (samples
        /// every ~25 m, height steps of half the per-sample grade). Per metre: at grade free; low embankments and cuts
        /// grow with height squared; a bridge (over 4 m) costs a fixed amount plus height, a tunnel (from ~9 m deep) a
        /// fixed amount; rivers and sea are bridged with clearance.
        /// </summary>
        private float[] OptimalProfile(List<float> xs, List<float> zs, float[] along, float grade, float spacing,
            bool startAtGrade, bool endAtGrade, out float totalCost, PlannedNet crossing = null, float atGradeAlong = -1f)
        {
            const int k = 2;
            int count = xs.Count;
            float total = along[count - 1];
            // At most 8000 samples (200 km at 25 m), so a broken line cannot make a huge table (see Fillet).
            int m = Math.Max(2, Math.Min(8000, (int)Math.Ceiling(total / spacing) + 1));
            float step = total / (m - 1);
            var g = new float[m];
            var minY = new float[m];
            var sea = new bool[m];
            // Where the line meets the avenue (within 45 m): the road's height, which the track must clear by 9 m above
            // or 12 m below. (Lifting afterwards with grade-limited ramps made huge viaducts.)
            var roadAt = new float[m];
            float lo = float.MaxValue, hi = float.MinValue;
            int seg = 0;
            for (int j = 0; j < m; j++)
            {
                float s = j * step;
                while (seg < count - 2 && along[seg + 1] < s)
                {
                    seg++;
                }
                float len = along[seg + 1] - along[seg];
                float f = len > 1e-3f ? Clamp((s - along[seg]) / len, 0f, 1f) : 0f;
                float x = xs[seg] + (xs[seg + 1] - xs[seg]) * f, z = zs[seg] + (zs[seg + 1] - zs[seg]) * f;
                g[j] = NaturalCtrlHeight(x, z);
                roadAt[j] = float.NaN;
                if (crossing != null && DistanceTo(crossing, x, z, out float roadY) < 45f)
                {
                    roadAt[j] = roadY - m_Req.m_SeaLevel;
                }
                minY[j] = float.MinValue;
                if (g[j] < 0.5f)
                {
                    sea[j] = true;
                    minY[j] = 12f;
                }
                float rs = RiverSurfaceAt(x, z, 30f);
                if (!float.IsNaN(rs))
                {
                    minY[j] = Math.Max(minY[j], rs + 10f);
                }
                lo = Math.Min(lo, g[j]);
                hi = Math.Max(hi, Math.Max(g[j], minY[j]));
            }
            lo -= 30f;
            hi += 30f;
            float q = step * grade / k;
            int levels = (int)Math.Ceiling((hi - lo) / q) + 1;
            // The station beside the town (the railway's via point) at ground level too.
            int atGradeJ = atGradeAlong >= 0f ? (int)Math.Round(Clamp(atGradeAlong / step, 0f, m - 1)) : -1;

            float Cost(int j, float y)
            {
                if (y < minY[j] || y > roadAt[j] - 12f && y < roadAt[j] + 9f)
                {
                    return float.PositiveInfinity;
                }
                // An outside connection leaves the map at ground level, not deep in a tunnel.
                if ((j == 0 && startAtGrade || j == m - 1 && endAtGrade || j == atGradeJ) && Math.Abs(y - Math.Max(g[j], minY[j])) > 1.5f)
                {
                    return float.PositiveInfinity;
                }
                if (sea[j])
                {
                    return 6f + 0.05f * y;
                }
                float e = y - g[j];
                if (minY[j] > float.MinValue)
                {
                    return 5f + 0.08f * Math.Max(0f, e);
                }
                if (e >= 0f)
                {
                    // Viaduct piers grow with height squared; with a gentle cost the profile crossed basins high up
                    // instead of tunnelling lower.
                    return e <= 4f ? 0.1f * e * e : 4f + 0.05f * e + 0.002f * e * e;
                }
                return Math.Min(0.1f * e * e, 8f - 0.005f * e);
            }

            var cost = new float[levels];
            var next = new float[levels];
            var from = new sbyte[m * levels];
            for (int l = 0; l < levels; l++)
            {
                cost[l] = Cost(0, lo + l * q) * step * 0.5f;
            }
            for (int j = 1; j < m; j++)
            {
                float w = j == m - 1 ? step * 0.5f : step;
                for (int l = 0; l < levels; l++)
                {
                    float best = float.PositiveInfinity;
                    int bd = 0;
                    for (int d = -k; d <= k; d++)
                    {
                        int pl = l + d;
                        if (pl < 0 || pl >= levels)
                        {
                            continue;
                        }
                        // A little for every change of height, so the line does not saw up and down for nothing.
                        float c = cost[pl] + 0.02f * Math.Abs(d);
                        if (c < best)
                        {
                            best = c;
                            bd = d;
                        }
                    }
                    next[l] = best + Cost(j, lo + l * q) * w;
                    from[j * levels + l] = (sbyte)bd;
                }
                float[] t = cost;
                cost = next;
                next = t;
            }
            int bl = 0;
            for (int l = 1; l < levels; l++)
            {
                if (cost[l] < cost[bl])
                {
                    bl = l;
                }
            }
            totalCost = cost[bl];
            var yd = new float[m];
            var sd = new float[m];
            for (int j = m - 1; j >= 0; j--)
            {
                yd[j] = lo + bl * q;
                sd[j] = j * step;
                if (j > 0)
                {
                    bl += from[j * levels + bl];
                }
            }
            // Round off the corners between grades a little (the steps are whole multiples of the height step).
            Smooth(yd, sd, 60f);
            ClampGrade(yd, sd, grade);

            var y = new float[count];
            for (int i = 0; i < count; i++)
            {
                float fj = Clamp(along[i] / step, 0f, m - 1);
                int j0 = Math.Min((int)fj, m - 2);
                y[i] = yd[j0] + (yd[j0 + 1] - yd[j0]) * (fj - j0);
            }
            return y;
        }

        /// <summary>
        /// Island road: from 450 m before the coast it descends at 5 % to 35 m below sea level and stays there to the
        /// edge. Island shelves drop far faster than a road can, so the seabed along the tunnel is raised to 10 m above
        /// it instead (m_UnderSea -> tunnel constraint with 10 m cover).
        /// </summary>
        private const float kSeaTunnelDepth = -35f;

        private static void TunnelProfile(float[] y, float[] along, float coastLen)
        {
            int count = y.Length;
            float descentStart = Math.Max(0f, coastLen - 450f);
            int k0 = 0;
            while (k0 < count - 1 && along[k0] < descentStart)
            {
                k0++;
            }
            float y0 = y[k0];
            for (int i = k0; i < count; i++)
            {
                float ramp = y0 - 0.05f * (along[i] - along[k0]);
                y[i] = Math.Max(ramp, kSeaTunnelDepth);
            }
        }

        /// <summary>The highest river surface within 30 m of a straight piece (sampled every 10 m), or NaN.</summary>
        private float RiverAlong(float x0, float z0, float x1, float z1)
        {
            float best = float.NaN;
            int steps = Math.Max(1, (int)(Dist(x0, z0, x1, z1) / 10f));
            for (int k = 0; k <= steps; k++)
            {
                float f = k / (float)steps;
                float rs = RiverSurfaceAt(x0 + (x1 - x0) * f, z0 + (z1 - z0) * f, 30f);
                if (!float.IsNaN(rs) && !(rs <= best))
                {
                    best = rs;
                }
            }
            return best;
        }

        /// <summary>
        /// Where a grid path comes back within 2 cells (110 m) of where it was 12+ cells earlier, the part between is a
        /// loop or spur: cut out, the path goes straight across. Returns the cells removed; anchor (an index into the
        /// path) moves with the cut, or to the joint if cut out.
        /// </summary>
        private static int RemoveLoops(List<int> cells, ref int anchor)
        {
            int n = kRouteRes;
            int removed = 0;
            for (int i = 0; i < cells.Count; i++)
            {
                int ix = cells[i] % n, iz = cells[i] / n;
                for (int j = cells.Count - 1; j > i + 12; j--)
                {
                    if (Math.Max(Math.Abs(cells[j] % n - ix), Math.Abs(cells[j] / n - iz)) > 2)
                    {
                        continue;
                    }
                    int count = j - i - 1;
                    cells.RemoveRange(i + 1, count);
                    removed += count;
                    if (anchor > i && anchor < j)
                    {
                        anchor = i;
                    }
                    else if (anchor >= j)
                    {
                        anchor -= count;
                    }
                    break;
                }
            }
            return removed;
        }

        /// <summary>
        /// Where the smoothed line crosses itself, the loop between is cut out and the line runs straight through the
        /// crossing. Returns the loops removed.
        /// </summary>
        private static int CutPolylineLoops(List<float> xs, List<float> zs)
        {
            int cut = 0;
            bool found = true;
            while (found && cut < 50)
            {
                found = false;
                for (int i = 0; i + 1 < xs.Count && !found; i++)
                {
                    for (int j = xs.Count - 2; j > i + 1; j--)
                    {
                        if (!SegmentIntersection(xs[i], zs[i], xs[i + 1], zs[i + 1], xs[j], zs[j], xs[j + 1], zs[j + 1], out float px, out float pz))
                        {
                            continue;
                        }
                        xs.RemoveRange(i + 1, j - i);
                        zs.RemoveRange(i + 1, j - i);
                        xs.Insert(i + 1, px);
                        zs.Insert(i + 1, pz);
                        cut++;
                        found = true;
                        break;
                    }
                }
            }
            return cut;
        }

        private static bool SegmentIntersection(float ax, float az, float bx, float bz, float cx, float cz, float dx, float dz, out float px, out float pz)
        {
            px = pz = 0f;
            float rX = bx - ax, rZ = bz - az, sX = dx - cx, sZ = dz - cz;
            float den = rX * sZ - rZ * sX;
            if (Math.Abs(den) < 1e-6f)
            {
                return false;
            }
            float t = ((cx - ax) * sZ - (cz - az) * sX) / den;
            float u = ((cx - ax) * rZ - (cz - az) * rX) / den;
            if (t <= 0f || t >= 1f || u <= 0f || u >= 1f)
            {
                return false;
            }
            px = ax + rX * t;
            pz = az + rZ * t;
            return true;
        }

        /// <summary>
        /// Final pass on the resampled line: wherever three neighbours bend tighter than minRadius, the middle one
        /// moves halfway to its neighbours' midpoint, repeated until none do (max 300 rounds), so a kink spreads into a
        /// curve. Ends stay put. Returns the points moved.
        /// </summary>
        private static int RelaxTightCurves(List<float> xs, List<float> zs, float minRadius)
        {
            int moved = 0;
            var touched = new HashSet<int>();
            for (int round = 0; round < 300; round++)
            {
                bool any = false;
                for (int i = 1; i + 1 < xs.Count; i++)
                {
                    float ax = xs[i - 1], az = zs[i - 1], bx = xs[i], bz = zs[i], cx = xs[i + 1], cz = zs[i + 1];
                    float a = Dist(bx, bz, cx, cz), b = Dist(ax, az, cx, cz), c = Dist(ax, az, bx, bz);
                    float area2 = Math.Abs((bx - ax) * (cz - az) - (bz - az) * (cx - ax));
                    if (area2 < 1e-3f || a * b * c / (2f * area2) >= minRadius)
                    {
                        continue;
                    }
                    xs[i] = 0.5f * bx + 0.25f * (ax + cx);
                    zs[i] = 0.5f * bz + 0.25f * (az + cz);
                    touched.Add(i);
                    any = true;
                }
                if (!any)
                {
                    break;
                }
            }
            moved = touched.Count;
            return moved;
        }

        private static void SnapToEdge(List<float> xs, List<float> zs, int i, int side)
        {
            // The game makes a node exactly on the map edge an outside connection.
            switch (side)
            {
                case 0: xs[i] = -kHalf; break;
                case 1: xs[i] = kHalf; break;
                case 2: zs[i] = -kHalf; break;
                case 3: zs[i] = kHalf; break;
            }
        }

        private const float kRailCutFill = 10f;
        private const float kRoadCutFill = 6f;

        /// <summary>
        /// Greedy line of sight over the grid path: from each kept point, jump to the farthest later point whose
        /// straight line is no worse than the path between them (RouteStats). Never past the anchor. Returns the
        /// straight count.
        /// </summary>
        private int StringPull(List<float> xs, List<float> zs, int anchor, bool rail)
        {
            int last = xs.Count - 1;
            if (last < 2)
            {
                return last;
            }
            var keep = new List<int> { 0 };
            var sx = new List<float>();
            var sz = new List<float>();
            int i = 0;
            while (i < last)
            {
                int limit = anchor > i ? anchor : last;
                int next = i + 1;
                for (int j = limit; j > i + 1; j--)
                {
                    sx.Clear();
                    sz.Clear();
                    for (int k = i; k <= j; k++)
                    {
                        sx.Add(xs[k]);
                        sz.Add(zs[k]);
                    }
                    RouteStats path = MeasureRoute(sx, sz, rail);
                    sx.Clear();
                    sz.Clear();
                    sx.Add(xs[i]);
                    sz.Add(zs[i]);
                    sx.Add(xs[j]);
                    sz.Add(zs[j]);
                    RouteStats line = MeasureRoute(sx, sz, rail);
                    // The avenue starts in the town, so the town does not count for it.
                    if (line.m_Water <= path.m_Water + 15f && (!rail || line.m_Town <= path.m_Town + 1f) && line.m_Bank <= path.m_Bank + 60f
                        && line.m_Taken <= path.m_Taken + 60f && line.m_CutFill <= Math.Max(rail ? kRailCutFill : kRoadCutFill, path.m_CutFill + 1f))
                    {
                        next = j;
                        break;
                    }
                }
                keep.Add(next);
                i = next;
            }
            var nx = new List<float>(keep.Count);
            var nz = new List<float>(keep.Count);
            foreach (int k in keep)
            {
                nx.Add(xs[k]);
                nz.Add(zs[k]);
            }
            xs.Clear();
            xs.AddRange(nx);
            zs.Clear();
            zs.AddRange(nz);
            return keep.Count - 1;
        }

        private struct RouteStats
        {
            /// <summary>Metres over water (sea or river).</summary>
            public float m_Water;
            /// <summary>Metres through the starting area.</summary>
            public float m_Town;
            /// <summary>Metres beside a river.</summary>
            public float m_Bank;
            /// <summary>Metres on cells taken by nets planned before.</summary>
            public float m_Taken;
            /// <summary>Deepest cut or highest fill over land against a railway profile (smoothed, 2.5 % grade).</summary>
            public float m_CutFill;
        }

        /// <summary>Samples a polyline every 28 m against the route grid.</summary>
        private RouteStats MeasureRoute(List<float> xs, List<float> zs, bool rail = true)
        {
            const float step = kRouteCell * 0.5f;
            var stats = new RouteStats();
            var ground = new List<float>();
            var along = new List<float>();
            var land = new List<bool>();
            float s0 = 0f;
            for (int k = 0; k + 1 < xs.Count; k++)
            {
                float len = Dist(xs[k], zs[k], xs[k + 1], zs[k + 1]);
                int pieces = Math.Max(1, (int)Math.Ceiling(len / step));
                for (int q = (k == 0 ? 0 : 1); q <= pieces; q++)
                {
                    float f = q / (float)pieces;
                    float x = xs[k] + (xs[k + 1] - xs[k]) * f, z = zs[k] + (zs[k + 1] - zs[k]) * f;
                    int c = Cell(x, z);
                    float g = RouteHeightAt(x, z);
                    bool water = g < 0.5f || m_RouteRiver[c] || m_RouteLake[c];
                    float w = len / pieces;
                    if (water) stats.m_Water += w;
                    if (m_StartMask[CtrlIndexOfRouteCell(c)] > 0.5f) stats.m_Town += w;
                    if (m_RouteRiverNear[c]) stats.m_Bank += w;
                    if (m_Occupied != null && m_Occupied[c]) stats.m_Taken += w;
                    ground.Add(g);
                    along.Add(s0 + len * f);
                    land.Add(!water);
                }
                s0 += len;
            }
            var y = new float[ground.Count];
            for (int k = 0; k < y.Length; k++)
            {
                y[k] = Math.Max(ground[k], 0f);
            }
            float[] a = along.ToArray();
            Smooth(y, a, rail ? 350f : 180f);
            ClampGrade(y, a, rail ? 0.025f : 0.06f);
            for (int k = 0; k < y.Length; k++)
            {
                if (land[k])
                {
                    stats.m_CutFill = Math.Max(stats.m_CutFill, Math.Abs(ground[k] - y[k]));
                }
            }
            return stats;
        }

        /// <summary>Natural height (above sea) from the route grid, bilinear.</summary>
        private float RouteHeightAt(float x, float z)
        {
            int n = kRouteRes;
            float fx = Clamp((x + kHalf) / kRouteCell - 0.5f, 0f, n - 1.001f);
            float fz = Clamp((z + kHalf) / kRouteCell - 0.5f, 0f, n - 1.001f);
            int x0 = (int)fx, z0 = (int)fz;
            float tx = fx - x0, tz = fz - z0;
            float a = m_RouteH[z0 * n + x0] + (m_RouteH[z0 * n + x0 + 1] - m_RouteH[z0 * n + x0]) * tx;
            float b = m_RouteH[(z0 + 1) * n + x0] + (m_RouteH[(z0 + 1) * n + x0 + 1] - m_RouteH[(z0 + 1) * n + x0]) * tx;
            return a + (b - a) * tz;
        }

        /// <summary>
        /// Replaces each inner corner with a circular arc of the given radius (smaller if the straights are too short),
        /// sampled every 30 m. An arc that would cut across water, a river or a future lake where its corner does not
        /// is tightened (halved, not below minRadius). Returns the corners tightened.
        /// </summary>
        private int Fillet(List<float> xs, List<float> zs, float radius, float minRadius)
        {
            if (xs.Count < 3)
            {
                return 0;
            }
            int tightened = 0;
            var nx = new List<float> { xs[0] };
            var nz = new List<float> { zs[0] };
            var arcX = new List<float>();
            var arcZ = new List<float>();
            for (int k = 1; k < xs.Count - 1; k++)
            {
                float inX = xs[k] - xs[k - 1], inZ = zs[k] - zs[k - 1];
                float outX = xs[k + 1] - xs[k], outZ = zs[k + 1] - zs[k];
                float inLen = (float)Math.Sqrt(inX * inX + inZ * inZ), outLen = (float)Math.Sqrt(outX * outX + outZ * outZ);
                if (inLen < 1e-3f || outLen < 1e-3f)
                {
                    continue;
                }
                inX /= inLen; inZ /= inLen; outX /= outLen; outZ /= outLen;
                float cos = Clamp(inX * outX + inZ * outZ, -1f, 1f);
                float turn = (float)Math.Acos(cos);
                float tanHalf = (float)Math.Tan(turn * 0.5f);
                // Straight on, or turning back over ~170 degrees: no arc. Near 180 degrees the half-angle tangent blows
                // up in float, putting the arc start 2e10 m away, and resampling ate all memory.
                if (turn < 0.01f || turn > 2.97f || !(tanHalf > 0f))
                {
                    nx.Add(xs[k]);
                    nz.Add(zs[k]);
                    continue;
                }
                bool cornerBad = Unbuildable(xs[k], zs[k]);
                float want = radius;
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    arcX.Clear();
                    arcZ.Clear();
                    // Each straight is shared by two corners, so a corner may use up to half of it.
                    float tangent = Math.Min(want * tanHalf, 0.5f * Math.Min(inLen, outLen));
                    float r = tangent / tanHalf;
                    float ax = xs[k] - inX * tangent, az = zs[k] - inZ * tangent;
                    float side = inX * outZ - inZ * outX > 0f ? 1f : -1f;
                    // Centre: from the arc's start, perpendicular to the incoming direction, towards the turn.
                    float cx = ax - inZ * r * side, cz = az + inX * r * side;
                    float a0 = (float)Math.Atan2(az - cz, ax - cx);
                    int steps = Math.Max(2, (int)Math.Ceiling(r * turn / 30f));
                    bool bad = false;
                    for (int q = 0; q <= steps; q++)
                    {
                        float ang = a0 + side * turn * q / steps;
                        float px = cx + r * (float)Math.Cos(ang), pz = cz + r * (float)Math.Sin(ang);
                        arcX.Add(px);
                        arcZ.Add(pz);
                        bad |= !cornerBad && Unbuildable(px, pz);
                    }
                    // Never below the minimum radius: a 30 m railway curve is worse than a bridge.
                    if (!bad || attempt == 5 || want * 0.5f < minRadius)
                    {
                        break;
                    }
                    want *= 0.5f;
                    if (attempt == 0)
                    {
                        tightened++;
                    }
                }
                nx.AddRange(arcX);
                nz.AddRange(arcZ);
            }
            nx.Add(xs[xs.Count - 1]);
            nz.Add(zs[zs.Count - 1]);
            xs.Clear();
            xs.AddRange(nx);
            zs.Clear();
            zs.AddRange(nz);
            return tightened;
        }

        /// <summary>
        /// A corner whose straights are too short for a minRadius curve would become a kink: drop it when the straight
        /// line past it is no worse (string pulling rules). Repeat until stable. Returns the corners dropped.
        /// </summary>
        private int MergeTightCorners(List<float> xs, List<float> zs, float minRadius, bool rail)
        {
            int dropped = 0;
            var path = new List<float>(3);
            var pathZ = new List<float>(3);
            var line = new List<float>(2);
            var lineZ = new List<float>(2);
            bool changed = true;
            while (changed && xs.Count > 3)
            {
                changed = false;
                for (int k = 1; k < xs.Count - 1; k++)
                {
                    float inX = xs[k] - xs[k - 1], inZ = zs[k] - zs[k - 1];
                    float outX = xs[k + 1] - xs[k], outZ = zs[k + 1] - zs[k];
                    float inLen = (float)Math.Sqrt(inX * inX + inZ * inZ), outLen = (float)Math.Sqrt(outX * outX + outZ * outZ);
                    if (inLen < 1e-3f || outLen < 1e-3f)
                    {
                        continue;
                    }
                    float cos = Clamp((inX * outX + inZ * outZ) / (inLen * outLen), -1f, 1f);
                    float turn = (float)Math.Acos(cos);
                    if (turn < 0.01f || minRadius * (float)Math.Tan(turn * 0.5f) <= 0.5f * Math.Min(inLen, outLen))
                    {
                        continue;
                    }
                    path.Clear(); pathZ.Clear(); line.Clear(); lineZ.Clear();
                    path.Add(xs[k - 1]); path.Add(xs[k]); path.Add(xs[k + 1]);
                    pathZ.Add(zs[k - 1]); pathZ.Add(zs[k]); pathZ.Add(zs[k + 1]);
                    line.Add(xs[k - 1]); line.Add(xs[k + 1]);
                    lineZ.Add(zs[k - 1]); lineZ.Add(zs[k + 1]);
                    RouteStats a = MeasureRoute(path, pathZ, rail), b = MeasureRoute(line, lineZ, rail);
                    // A corner that could only take a really tight curve (under half the minimum) goes even at the
                    // price of a deeper cut or fill: a kink is worse.
                    float room = 0.5f * Math.Min(inLen, outLen) / (float)Math.Tan(turn * 0.5f);
                    float cutFillLimit = room < 0.5f * minRadius ? 25f : Math.Max(rail ? kRailCutFill : kRoadCutFill, a.m_CutFill + 2f);
                    if (b.m_Water <= a.m_Water + 15f && (!rail || b.m_Town <= a.m_Town + 1f) && b.m_CutFill <= cutFillLimit)
                    {
                        xs.RemoveAt(k);
                        zs.RemoveAt(k);
                        dropped++;
                        changed = true;
                        break;
                    }
                }
            }
            return dropped;
        }

        /// <summary>Water, a river channel or a future lake: where a curve should not swing out to.</summary>
        private bool Unbuildable(float x, float z)
        {
            int c = Cell(x, z);
            return RouteHeightAt(x, z) < 0.5f || m_RouteRiver[c] || m_RouteLake[c];
        }

        /// <summary>Douglas-Peucker: drops grid points that lie within tolerance of a straighter line.</summary>
        private static void Simplify(List<float> xs, List<float> zs, float tolerance)
        {
            if (xs.Count < 3)
            {
                return;
            }
            var keep = new bool[xs.Count];
            keep[0] = keep[xs.Count - 1] = true;
            var stack = new Stack<(int, int)>();
            stack.Push((0, xs.Count - 1));
            while (stack.Count > 0)
            {
                var (a, b) = stack.Pop();
                float best = 0f;
                int idx = -1;
                for (int i = a + 1; i < b; i++)
                {
                    float d = PointSegmentDistance(xs[i], zs[i], xs[a], zs[a], xs[b], zs[b]);
                    if (d > best)
                    {
                        best = d;
                        idx = i;
                    }
                }
                if (idx >= 0 && best > tolerance)
                {
                    keep[idx] = true;
                    stack.Push((a, idx));
                    stack.Push((idx, b));
                }
            }
            var nx = new List<float>();
            var nz = new List<float>();
            for (int i = 0; i < xs.Count; i++)
            {
                if (keep[i])
                {
                    nx.Add(xs[i]);
                    nz.Add(zs[i]);
                }
            }
            xs.Clear();
            xs.AddRange(nx);
            zs.Clear();
            zs.AddRange(nz);
        }

        private static float PointSegmentDistance(float px, float pz, float ax, float az, float bx, float bz)
        {
            float dx = bx - ax, dz = bz - az;
            float l2 = dx * dx + dz * dz;
            float t = l2 > 1e-4f ? ((px - ax) * dx + (pz - az) * dz) / l2 : 0f;
            t = t < 0f ? 0f : (t > 1f ? 1f : t);
            return Dist(px, pz, ax + dx * t, az + dz * t);
        }

        /// <summary>Distance from a point to a planned net's polyline, and that net's height there.</summary>
        private static float DistanceTo(PlannedNet net, float x, float z, out float y)
        {
            float best = float.MaxValue;
            y = 0f;
            for (int i = 0; i + 1 < net.Count; i++)
            {
                float d = PointSegmentDistance(x, z, net.m_X[i], net.m_Z[i], net.m_X[i + 1], net.m_Z[i + 1]);
                if (d < best)
                {
                    best = d;
                    y = 0.5f * (net.m_Y[i] + net.m_Y[i + 1]);
                }
            }
            return best;
        }

        /// <summary>Where the railway crosses the avenue it goes over it on a bridge 9 m up, with embankment ramps.</summary>
        private void LiftOverCrossings(PlannedNet rail, PlannedNet road)
        {
            if (road == null)
            {
                return;
            }
            int count = rail.Count;
            var along = new float[count];
            var y = new float[count];
            var ground = new float[count];
            var crossings = new List<float>();
            float meet = -1f;
            for (int i = 0; i < count; i++)
            {
                along[i] = i == 0 ? 0f : along[i - 1] + Dist(rail.m_X[i - 1], rail.m_Z[i - 1], rail.m_X[i], rail.m_Z[i]);
                y[i] = rail.m_Y[i];
                ground[i] = rail.m_Y[i] - rail.m_Elevation[i];
                if (meet < 0f && DistanceTo(road, rail.m_X[i], rail.m_Z[i], out _) < 45f)
                {
                    meet = along[i];
                }
            }
            // Where the centre lines cross, with the heights there (sparse points can both miss the road at a slant).
            for (int i = 0; i + 1 < count; i++)
            {
                for (int j = 0; j + 1 < road.Count; j++)
                {
                    if (!SegmentIntersection(rail.m_X[i], rail.m_Z[i], rail.m_X[i + 1], rail.m_Z[i + 1],
                            road.m_X[j], road.m_Z[j], road.m_X[j + 1], road.m_Z[j + 1], out float px, out float pz))
                    {
                        continue;
                    }
                    float segLen = Math.Max(1e-3f, along[i + 1] - along[i]);
                    float t = Dist(rail.m_X[i], rail.m_Z[i], px, pz) / segLen;
                    float roadLen = Math.Max(1e-3f, Dist(road.m_X[j], road.m_Z[j], road.m_X[j + 1], road.m_Z[j + 1]));
                    float u = Dist(road.m_X[j], road.m_Z[j], px, pz) / roadLen;
                    float railY = y[i] + (y[i + 1] - y[i]) * t;
                    float roadY = road.m_Y[j] + (road.m_Y[j + 1] - road.m_Y[j]) * u;
                    if (meet < 0f)
                    {
                        meet = along[i] + segLen * t;
                    }
                    // Only what the profile left too close to the road (it already passes 9 m over or 12 m under).
                    if (railY > roadY - 12f && railY < roadY + 9f)
                    {
                        crossings.Add(along[i] + segLen * t);
                        y[i] = Math.Max(y[i], roadY + 9f);
                        y[i + 1] = Math.Max(y[i + 1], roadY + 9f);
                    }
                }
            }
            if (meet < 0f)
            {
                // No crossing, but a bridge beside the avenue (over a river) can still put a pillar on it.
                MovePillarsOffRoad(rail, road);
                return;
            }
            // Keep the deck level over the road for 150 m either side, then let the grade limit make the ramps.
            for (int i = 0; i < count; i++)
            {
                foreach (float c in crossings)
                {
                    if (Math.Abs(along[i] - c) < 150f)
                    {
                        int k = IndexAt(along, c);
                        y[i] = Math.Max(y[i], y[k]);
                    }
                }
            }
            if (crossings.Count > 0)
            {
                ClampGradeUp(y, along, 0.025f);
            }
            int raised = 0;
            for (int i = 0; i < count; i++)
            {
                rail.m_Y[i] = y[i];
                rail.m_Elevation[i] = y[i] - ground[i];
                float e = rail.m_Elevation[i];
                rail.m_Mode[i] = rail.m_OverRiver[i] || e > 4f ? (sbyte)1 : e < -1.5f ? (sbyte)-1 : (sbyte)0;
                // Beside the avenue and well above it (the crossing's ramps) the railway is a viaduct, not an
                // embankment.
                if (rail.m_Mode[i] == 0 && DistanceTo(road, rail.m_X[i], rail.m_Z[i], out float roadY) < 80f && y[i] - roadY > 3f)
                {
                    rail.m_Mode[i] = 1;
                    raised++;
                }
            }
            if (raised > 0)
            {
                Log($"railway on viaduct beside the avenue at {raised} point(s)");
            }
            if (crossings.Count > 0)
            {
                Log($"railway lifted over the avenue at {crossings.Count} point(s)");
            }

            MovePillarsOffRoad(rail, road);
            int at = IndexAt(along, meet);
            m_Out.m_RailCrossing = new[] { rail.m_X[at], rail.m_Z[at] };
        }

        /// <summary>
        /// Every railway point in the air gets a pillar, and one can land on the avenue. Such points slide along the
        /// line, whichever way clears the road sooner, until 32 m from its centre line (the avenue is ~40 m wide).
        /// </summary>
        private void MovePillarsOffRoad(PlannedNet rail, PlannedNet road)
        {
            int count = rail.Count;
            int moved = 0;
            for (int i = 1; i < count - 1; i++)
            {
                if (rail.m_Mode[i] != 1 || DistanceTo(road, rail.m_X[i], rail.m_Z[i], out _) >= kPillarClear)
                {
                    continue;
                }
                float dx = rail.m_X[i + 1] - rail.m_X[i - 1], dz = rail.m_Z[i + 1] - rail.m_Z[i - 1];
                float l = Math.Max(1f, (float)Math.Sqrt(dx * dx + dz * dz));
                dx /= l;
                dz /= l;
                // Up to 70 % of the way to the next point either side (a 45 degree crossing needs ~45 m).
                float roomAhead = 0.7f * Dist(rail.m_X[i], rail.m_Z[i], rail.m_X[i + 1], rail.m_Z[i + 1]);
                float roomBack = 0.7f * Dist(rail.m_X[i], rail.m_Z[i], rail.m_X[i - 1], rail.m_Z[i - 1]);
                float best = float.NaN;
                for (float shift = 8f; shift <= Math.Max(roomAhead, roomBack) && float.IsNaN(best); shift += 4f)
                {
                    foreach (float sign in new[] { 1f, -1f })
                    {
                        if (shift <= (sign > 0f ? roomAhead : roomBack)
                            && DistanceTo(road, rail.m_X[i] + sign * shift * dx, rail.m_Z[i] + sign * shift * dz, out _) >= kPillarClear)
                        {
                            best = sign * shift;
                            break;
                        }
                    }
                }
                if (float.IsNaN(best))
                {
                    continue;
                }
                rail.m_X[i] += best * dx;
                rail.m_Z[i] += best * dz;
                rail.m_Elevation[i] = rail.m_Y[i] - m_Req.m_SeaLevel - NaturalCtrlHeight(rail.m_X[i], rail.m_Z[i]);
                moved++;
            }
            if (moved > 0)
            {
                Log($"moved {moved} railway pillar point(s) off the avenue");
            }
        }

        private const float kPillarClear = 32f;

        private static int IndexAt(float[] along, float s)
        {
            int k = 0;
            while (k < along.Length - 1 && along[k] < s)
            {
                k++;
            }
            return k;
        }

        /// <summary>Grade limit that only raises points (ramps up to a bridge, never lowering the bridge).</summary>
        private static void ClampGradeUp(float[] y, float[] along, float grade)
        {
            for (int i = 1; i < y.Length; i++)
            {
                y[i] = Math.Max(y[i], y[i - 1] - grade * (along[i] - along[i - 1]));
            }
            for (int i = y.Length - 2; i >= 0; i--)
            {
                y[i] = Math.Max(y[i], y[i + 1] - grade * (along[i + 1] - along[i]));
            }
        }

        /// <summary>Moves power-line nodes (pylons) that would stand on a road or track 40 m along the line.</summary>
        private void KeepPylonsOffNets(PlannedNet power)
        {
            int moved = 0;
            for (int i = 0; i < power.Count - 1; i++)
            {
                foreach (PlannedNet other in m_Out.m_Planned)
                {
                    if (other.m_Kind != PlannedKind.Road && other.m_Kind != PlannedKind.Rail)
                    {
                        continue;
                    }
                    if (DistanceTo(other, power.m_X[i], power.m_Z[i], out _) < 35f)
                    {
                        float dx = power.m_X[i + 1] - power.m_X[Math.Max(0, i - 1)], dz = power.m_Z[i + 1] - power.m_Z[Math.Max(0, i - 1)];
                        float l = Math.Max(1f, (float)Math.Sqrt(dx * dx + dz * dz));
                        power.m_X[i] += dx / l * 40f;
                        power.m_Z[i] += dz / l * 40f;
                        float g = NaturalCtrlHeight(power.m_X[i], power.m_Z[i]);
                        power.m_Y[i] = g + m_Req.m_SeaLevel;
                        power.m_Elevation[i] = 0f;
                        moved++;
                    }
                }
            }
            if (moved > 0)
            {
                Log($"moved {moved} pylon point(s) off roads and tracks");
            }
        }

        private static void Chaikin(List<float> xs, List<float> zs)
        {
            if (xs.Count < 3)
            {
                return;
            }
            var nx = new List<float> { xs[0] };
            var nz = new List<float> { zs[0] };
            for (int i = 0; i < xs.Count - 1; i++)
            {
                nx.Add(0.75f * xs[i] + 0.25f * xs[i + 1]);
                nz.Add(0.75f * zs[i] + 0.25f * zs[i + 1]);
                nx.Add(0.25f * xs[i] + 0.75f * xs[i + 1]);
                nz.Add(0.25f * zs[i] + 0.75f * zs[i + 1]);
            }
            nx.Add(xs[xs.Count - 1]);
            nz.Add(zs[zs.Count - 1]);
            xs.Clear();
            xs.AddRange(nx);
            zs.Clear();
            zs.AddRange(nz);
        }

        private static void Resample(List<float> xs, List<float> zs, float spacing)
        {
            if (xs.Count < 2)
            {
                return;
            }
            float total = 0f;
            for (int i = 1; i < xs.Count; i++)
            {
                total += Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }
            // A net is at most a few tens of km; a broken line (NaN or runaway coordinates) must not become millions of
            // points.
            if (float.IsNaN(total) || float.IsInfinity(total))
            {
                total = 0f;
            }
            int pieces = Math.Max(1, Math.Min(4000, (int)Math.Round(total / spacing)));
            float step = total / pieces;
            var nx = new List<float> { xs[0] };
            var nz = new List<float> { zs[0] };
            float want = step, acc = 0f;
            for (int i = 1; i < xs.Count && nx.Count < pieces; i++)
            {
                float d = Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
                while (acc + d >= want && nx.Count < pieces)
                {
                    float t = (want - acc) / d;
                    nx.Add(xs[i - 1] + (xs[i] - xs[i - 1]) * t);
                    nz.Add(zs[i - 1] + (zs[i] - zs[i - 1]) * t);
                    want += step;
                }
                acc += d;
            }
            nx.Add(xs[xs.Count - 1]);
            nz.Add(zs[zs.Count - 1]);
            xs.Clear();
            xs.AddRange(nx);
            zs.Clear();
            zs.AddRange(nz);
        }

        private static void Smooth(float[] v, float[] along, float window)
        {
            var copy = (float[])v.Clone();
            int lo = 0, hi = 0;
            double sum = 0;
            for (int i = 0; i < v.Length; i++)
            {
                while (hi < v.Length && along[hi] <= along[i] + window)
                {
                    sum += copy[hi++];
                }
                while (along[lo] < along[i] - window)
                {
                    sum -= copy[lo++];
                }
                v[i] = (float)(sum / (hi - lo));
            }
        }

        private static void ClampGrade(float[] y, float[] along, float grade)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 1; i < y.Length; i++)
                {
                    float d = along[i] - along[i - 1];
                    y[i] = Math.Min(Math.Max(y[i], y[i - 1] - grade * d), y[i - 1] + grade * d);
                }
                for (int i = y.Length - 2; i >= 0; i--)
                {
                    float d = along[i + 1] - along[i];
                    y[i] = Math.Min(Math.Max(y[i], y[i + 1] - grade * d), y[i + 1] + grade * d);
                }
            }
        }

        /// <summary>Planned nets become fitting constraints, like the base map's nets used to be.</summary>
        private void AddConstraints(PlannedNet net)
        {
            if (net.m_Kind == PlannedKind.Power)
            {
                return;
            }
            float halfWidth = net.m_Kind == PlannedKind.Road ? 16f : net.m_Kind == PlannedKind.Rail ? 6f : 40f;
            net.m_Covered = new bool[net.Count];
            for (int i = 0; i + 1 < net.Count; i++)
            {
                float e = 0.5f * (net.m_Elevation[i] + net.m_Elevation[i + 1]);
                float cover = 0f;
                ConstraintKind kind;
                if (net.m_Kind == PlannedKind.Ship) kind = ConstraintKind.Water;
                else if (net.m_UnderSea[i] || net.m_UnderSea[i + 1])
                {
                    kind = ConstraintKind.Tunnel;
                    cover = 10f;
                }
                else if (net.m_Mode[i] == 1 && net.m_Mode[i + 1] == 1) kind = ConstraintKind.Elevated;
                else if (e < -15f) kind = ConstraintKind.Tunnel;
                else if (net.m_Mode[i] == -1 || net.m_Mode[i + 1] == -1)
                {
                    float groundHere = 0.5f * (net.m_Y[i] + net.m_Y[i + 1]) - m_Req.m_SeaLevel - e;
                    if (groundHere < 6f && 0.5f * (net.m_Y[i] + net.m_Y[i + 1]) < m_Req.m_SeaLevel + 1f)
                    {
                        // A cutting below sea level by the shore would flood: make it a tunnel with 8 m of ground over
                        // it. Threshold 6 m, since the planning ground is higher than the final shore.
                        kind = ConstraintKind.Tunnel;
                        cover = 8f;
                    }
                    else
                    {
                        // Shallow cut: the game makes its own trench; only the lake planner needs to know.
                        kind = ConstraintKind.Cut;
                    }
                }
                else kind = ConstraintKind.Ground;
                if (kind == ConstraintKind.Tunnel)
                {
                    net.m_Covered[i] = net.m_Covered[i + 1] = true;
                }
                m_Req.m_Constraints.Add(new Constraint
                {
                    m_Kind = kind,
                    m_X0 = net.m_X[i], m_Z0 = net.m_Z[i], m_Y0 = net.m_Y[i],
                    m_X1 = net.m_X[i + 1], m_Z1 = net.m_Z[i + 1], m_Y1 = net.m_Y[i + 1],
                    m_HalfWidth = halfWidth,
                    m_Cover = cover,
                });
            }
        }

        private static float Dist(float x0, float z0, float x1, float z1)
        {
            float dx = x1 - x0, dz = z1 - z0;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }

        private static float Length(PlannedNet net)
        {
            float l = 0f;
            for (int i = 1; i < net.Count; i++)
            {
                l += Dist(net.m_X[i - 1], net.m_Z[i - 1], net.m_X[i], net.m_Z[i]);
            }
            return l;
        }

        private static int CountMode(PlannedNet net, int mode)
        {
            int c = 0;
            foreach (sbyte m in net.m_Mode)
            {
                if (m == mode) c++;
            }
            return c;
        }
    }
}
