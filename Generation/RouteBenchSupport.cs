#if FLOOD_BENCH
// Preview-only (Preview.csproj defines FLOOD_BENCH; the mod build does not compile any of this): the capture hook for the
// route searches (Routing.cs Search), the ORIGINAL MinHeap Dijkstra kept as the reference, and counters. `Preview routebench`.
using System;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>One captured Search call: the generator (its route grids stay alive) and the inputs StepCost reads.</summary>
        public sealed class RouteInput
        {
            public TerrainGenerator m_Gen;
            public PlannedKind m_Kind;
            public int m_Source;
            /// <summary>1 PlanRouteCells, 2 PlanToEdge, 3 PlanIslandRoad.</summary>
            public int m_Mode;
            public bool m_LandOnly;
            public bool[] m_Avoid, m_Occupied;
            public Func<int, bool> m_Preferred;
            public bool m_Rail4;   // one of the rail via-candidate searches (mode 2, kind Rail, no avoid)
        }

        public sealed class RouteBenchStats
        {
            public long m_Settled, m_Pushed, m_Stale;
            public int m_MaxHeap;
            /// <summary>Key of the pop that ended the search early (cells with cost below it are settled); +inf if it ran out.</summary>
            public float m_ExitKey = float.PositiveInfinity;
        }

        /// <summary>Set by the benchmark only; null = generation behaves exactly as without it.</summary>
        public static Action<RouteInput> RouteCapture;

        [ThreadStatic] public static RouteBenchStats t_RouteBenchStats;

        private void CaptureRoute(PlannedKind kind, int source, int mode, Func<int, bool> preferred)
        {
            Action<RouteInput> h = RouteCapture;
            if (h == null)
            {
                return;
            }
            h(new RouteInput
            {
                m_Gen = this, m_Kind = kind, m_Source = source, m_Mode = mode, m_LandOnly = m_LandOnly,
                m_Avoid = (bool[])m_Avoid?.Clone(), m_Occupied = (bool[])m_Occupied?.Clone(), m_Preferred = preferred,
                m_Rail4 = mode == 2 && kind == PlannedKind.Rail && m_Avoid == null,
            });
        }

        /// <summary>Sets the captured state, runs body, restores.</summary>
        public static void WithRouteState(RouteInput r, Action body)
        {
            TerrainGenerator g = r.m_Gen;
            bool[] av = g.m_Avoid, oc = g.m_Occupied;
            bool lo = g.m_LandOnly;
            g.m_Avoid = r.m_Avoid;
            g.m_Occupied = r.m_Occupied;
            g.m_LandOnly = r.m_LandOnly;
            try
            {
                body();
            }
            finally
            {
                g.m_Avoid = av;
                g.m_Occupied = oc;
                g.m_LandOnly = lo;
            }
        }

        private RouteStop MakeStop(RouteInput r) =>
            new RouteStop(this, r.m_Mode == 1 ? RouteStop.Mode.FirstEdge : r.m_Mode == 2 ? RouteStop.Mode.GreedyEdges : RouteStop.Mode.Coast, r.m_Kind, r.m_Preferred, r.m_Source);

        public static class RouteRef
        {
            /// <summary>The original Routing.Search, verbatim (MinHeap, StepCost on the fly), plus counters.</summary>
            public static void Search(RouteInput r, float[] cost, int[] parent, RouteBenchStats s)
            {
                TerrainGenerator g = r.m_Gen;
                WithRouteState(r, () =>
                {
                    PlannedKind kind = r.m_Kind;
                    int n = kRouteRes;
                    for (int i = 0; i < cost.Length; i++)
                    {
                        cost[i] = float.PositiveInfinity;
                        parent[i] = -1;
                    }
                    var heap = new MinHeap(4096);
                    cost[r.m_Source] = 0f;
                    heap.Push(0f, r.m_Source);
                    while (heap.Count > 0)
                    {
                        if (s != null && heap.Count > s.m_MaxHeap) s.m_MaxHeap = heap.Count;
                        heap.Pop(out float c, out int a);
                        if (c > cost[a])
                        {
                            if (s != null) s.m_Stale++;
                            continue;
                        }
                        if (s != null) s.m_Settled++;
                        int ax = a % n, az = a / n;
                        for (int k = 0; k < kRouteDirs; k++)
                        {
                            int bx = ax + kRouteDx[k], bz = az + kRouteDz[k];
                            if (bx < 0 || bz < 0 || bx >= n || bz >= n)
                            {
                                continue;
                            }
                            int b = bz * n + bx;
                            float step = g.StepCost16(kind, a, b, k);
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
                                if (s != null) s.m_Pushed++;
                            }
                        }
                    }
                });
            }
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

        /// <summary>The rail via-candidate searches (the captured rail4 group): shared step costs, one after another or side by side.</summary>
        public static void RouteRailGroup(RouteInput[] group, bool parallel)
        {
            if (group == null || group.Length == 0)
            {
                return;
            }
            TerrainGenerator g = group[0].m_Gen;
            WithRouteState(group[0], () =>
            {
                float[] edge = g.ComputeNodeCosts(PlannedKind.Rail);
                void One(int i)
                {
                    RouteInput r = group[i];
                    RouteScratch sc = g.RentScratch();
                    try
                    {
                        g.Search(r.m_Kind, r.m_Source, sc, edge, g.MakeStop(r));
                    }
                    finally
                    {
                        g.ReturnScratch(sc);
                    }
                }
                if (parallel)
                {
                    System.Threading.Tasks.Parallel.For(0, group.Length, One);
                }
                else
                {
                    for (int i = 0; i < group.Length; i++) One(i);
                }
            });
        }

        /// <summary>The production path for a captured input, as the caller drives it. Leaves the scratch rented (cost/parent in it): give it back with RouteDone.</summary>
        public static RouteScratch RouteNew(RouteInput r, RouteBenchStats s)
        {
            t_RouteBenchStats = s;
            RouteScratch sc = r.m_Gen.RentScratch();
            try
            {
                WithRouteState(r, () => r.m_Gen.Search(r.m_Kind, r.m_Source, sc, r.m_Gen.ComputeNodeCosts(r.m_Kind), r.m_Gen.MakeStop(r)));
            }
            finally
            {
                t_RouteBenchStats = null;
            }
            return sc;
        }

        public static void RouteDone(RouteInput r, RouteScratch sc) => r.m_Gen.ReturnScratch(sc);
    }
}
#endif
