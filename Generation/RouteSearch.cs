using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    /// <summary>The buffers of one route search: cost and parent per route cell, and the heap. Rented from the generator.</summary>
    public sealed class RouteScratch
    {
        public readonly float[] m_Cost = new float[TerrainGenerator.kRouteCellsTotal];
        public readonly int[] m_Parent = new int[TerrainGenerator.kRouteCellsTotal];
        internal readonly MinHeap m_Heap = new MinHeap(65536);
    }

    public sealed partial class TerrainGenerator
    {
        internal const int kRouteCellsTotal = kRouteRes * kRouteRes;
        internal const int kRouteDirs = 16;

        // 16-direction neighborhood: 4 cardinal, 4 diagonal, and 8 knight moves (~26.6 deg angular resolution)
        // for smooth contour-following along slopes and valley benches.
        private static readonly int[] kRouteDx = { 1, -1, 0, 0, 1, 1, -1, -1, 2, 2, -2, -2, 1, -1, 1, -1 };
        private static readonly int[] kRouteDz = { 0, 0, 1, -1, 1, -1, 1, -1, 1, -1, 1, -1, 2, 2, -2, -2 };
        private static readonly int[] kRouteMid1Dx = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, -1, -1, 0, 0, 0, 0 };
        private static readonly int[] kRouteMid1Dz = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, -1, -1 };
        private static readonly int[] kRouteMid2Dx = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, -1, -1, 1, -1, 1, -1 };
        private static readonly int[] kRouteMid2Dz = { 0, 0, 0, 0, 0, 0, 0, 0, 1, -1, 1, -1, 1, 1, -1, -1 };
        private static readonly float[] kRouteDist;
        private static readonly float[] kRouteInvDist;
        private static readonly float[] kRouteUx;
        private static readonly float[] kRouteUz;
        private static readonly int[] kRouteDOff;
        private static readonly int[] kRouteM1Off;
        private static readonly int[] kRouteM2Off;

        static TerrainGenerator()
        {
            kRouteDist = new float[kRouteDirs];
            kRouteInvDist = new float[kRouteDirs];
            kRouteUx = new float[kRouteDirs];
            kRouteUz = new float[kRouteDirs];
            kRouteDOff = new int[kRouteDirs];
            kRouteM1Off = new int[kRouteDirs];
            kRouteM2Off = new int[kRouteDirs];
            for (int k = 0; k < kRouteDirs; k++)
            {
                float dx = kRouteDx[k], dz = kRouteDz[k];
                float len = (float)Math.Sqrt(dx * dx + dz * dz);
                kRouteDist[k] = len * kRouteCell;
                kRouteInvDist[k] = 1f / kRouteDist[k];
                kRouteUx[k] = dx / len;
                kRouteUz[k] = dz / len;
                kRouteDOff[k] = kRouteDz[k] * kRouteRes + kRouteDx[k];
                kRouteM1Off[k] = kRouteMid1Dz[k] * kRouteRes + kRouteMid1Dx[k];
                kRouteM2Off[k] = kRouteMid2Dz[k] * kRouteRes + kRouteMid2Dx[k];
            }
        }

        private readonly Stack<RouteScratch> m_RouteScratchPool = new Stack<RouteScratch>();

        /// <summary>A scratch set (searches that run side by side each rent their own); give it back with ReturnScratch.</summary>
        private RouteScratch RentScratch()
        {
            lock (m_RouteScratchPool)
            {
                return m_RouteScratchPool.Count > 0 ? m_RouteScratchPool.Pop() : new RouteScratch();
            }
        }

        private void ReturnScratch(RouteScratch sc)
        {
            lock (m_RouteScratchPool)
            {
                m_RouteScratchPool.Push(sc);
            }
        }

        /// <summary>
        /// Precomputed per-cell direction-independent step cost (per metre) for one search (~1 MB, &lt;1 ms parallel),
        /// +inf where the kind cannot enter. Keeps 512x512 16-dir Dijkstra cache-hot with zero 16 MB edge array.
        /// </summary>
        private float[] ComputeNodeCosts(PlannedKind kind)
        {
            int n = kRouteRes;
            var node = new float[n * n];
            Parallel.For(0, n, z =>
            {
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    node[row + x] = NodePenaltyPerMetre(kind, row + x);
                }
            });
            return node;
        }

        /// <summary>Node cost array for one search (all kinds benefit at 512x512 because 16 neighbors share each cell).</summary>
        private float[] EdgeCostsFor(PlannedKind kind) => ComputeNodeCosts(kind);

        /// <summary>
        /// When a search may stop before it has settled the whole grid. Dijkstra settles cells in nondecreasing cost, so once
        /// the popped key c is strictly above a caller's threshold nothing it still wants can change: every cell with a cost
        /// below c is settled with its final cost and parent, and every cell not yet settled costs at least c.
        /// PITFALL: after an early exit only SETTLED cells hold a final cost[] and parent[]. Unsettled cells that were reached
        /// hold a tentative (too high) cost and a parent that may still change; the rest are +inf. Every reader must either
        /// work only on cells below the exit key (the threshold) or on the stop object's answer, never on a bare cost[i].
        /// Readers audited 2026-12-09: PlanRouteCells (scan: a tentative cost is above the threshold, so it cannot win),
        /// PlanToEdge (uses RouteStop.m_Picked and cost/parent of those only), PlanIslandRoad (scan: score >= tentative cost >
        /// the best score, so it cannot win); Backtrack follows parents of settled cells only (a settled cell's parent is settled).
        /// </summary>
        private sealed class RouteStop
        {
            public enum Mode
            {
                /// <summary>PlanRouteCells: the cheapest usable preferred edge cell (lowest index among equal costs).</summary>
                FirstEdge,
                /// <summary>PlanToEdge: the greedy pick of up to six usable preferred edges 1 km apart, cheapest first.</summary>
                GreedyEdges,
                /// <summary>PlanIslandRoad: the coast cell with the lowest cost + 3 * distance to the map edge.</summary>
                Coast,
            }

            private struct Pending
            {
                public int m_Cell;
                public float m_Cost;
            }

            private readonly TerrainGenerator m_Gen;
            private readonly Mode m_Mode;
            private readonly PlannedKind m_Kind;
            private readonly int m_Source;
            private readonly Func<int, bool> m_Preferred;
            private float m_Best = float.PositiveInfinity;
            private float m_FirstEdgeCost = float.PositiveInfinity;
            private bool m_Found;
            private int m_EasyPicked;
            private readonly List<Pending> m_Pending = new List<Pending>();

            /// <summary>GreedyEdges: the picked edge cells, in pick order (what the sorted full list gave).</summary>
            public readonly List<int> m_Picked = new List<int>();

            public RouteStop(TerrainGenerator gen, Mode mode, PlannedKind kind, Func<int, bool> preferred, int source = -1)
            {
                m_Gen = gen;
                m_Mode = mode;
                m_Kind = kind;
                m_Source = source;
                m_Preferred = preferred;
            }

            /// <summary>Called for each settled cell before it is expanded, with its final cost c: true = stop now.</summary>
            public bool Done(float c)
            {
                switch (m_Mode)
                {
                    case Mode.FirstEdge:
                        return m_Found && c > m_Best;
                    case Mode.Coast:
                        return c > m_Best;
                    case Mode.GreedyEdges:
                    default:
                        // Edges below c are all settled: they are final, in order once ties are sorted by index.
                        if (m_Pending.Count > 0 && m_Pending[0].m_Cost < c)
                        {
                            FlushBelow(c);
                        }
                        if (m_Picked.Count < kGreedyEdgeCap)
                        {
                            return false;
                        }
                        // If all initial picks are steep mountaintop/high-rim edges, keep searching up to 2.5x the first
                        // edge's cost so a slightly farther low-valley exit can still be discovered and scored.
                        return m_EasyPicked >= kGreedyEasyMin || c > 2.5f * m_FirstEdgeCost;
                }
            }

            private const int kGreedyEdgeCap = 6;
            private const int kGreedyEasyMin = 2;
            private const float kGreedyEdgeSpacing = 1000f;
            private static readonly Comparer<Pending> s_PendingComparer =
                Comparer<Pending>.Create((x, y) => x.m_Cost != y.m_Cost ? x.m_Cost.CompareTo(y.m_Cost) : x.m_Cell.CompareTo(y.m_Cell));

            /// <summary>Called for each settled cell that is going to be expanded (not stopped at).</summary>
            public void Visit(int a, float c)
            {
                switch (m_Mode)
                {
                    case Mode.FirstEdge:
                        if (!m_Found && IsEdge(a))
                        {
                            m_Found = true;
                            m_Best = c;
                        }
                        break;
                    case Mode.Coast:
                        if (m_Gen.IsCoastCell(a, out float toEdge))
                        {
                            float score = c + kCoastEdgeWeight * toEdge;
                            if (score < m_Best)
                            {
                                m_Best = score;
                            }
                        }
                        break;
                    case Mode.GreedyEdges:
                    default:
                        if (IsEdge(a) && (m_Picked.Count < kGreedyEdgeCap || (m_EasyPicked < kGreedyEasyMin && IsEasyEdge(a))))
                        {
                            m_Pending.Add(new Pending { m_Cell = a, m_Cost = c });
                        }
                        break;
                }
            }

            /// <summary>The search ran out of cells: the remaining pending edges are final too.</summary>
            public void Finish()
            {
                if (m_Mode == Mode.GreedyEdges)
                {
                    FlushBelow(float.PositiveInfinity);
                }
            }

            private bool IsEdge(int a) => Side(a) >= 0 && m_Gen.EdgeUsable(m_Kind, a) && (m_Preferred == null || m_Preferred(a));

            private bool IsEasyEdge(int a)
            {
                if (m_Source < 0 || (m_Kind != PlannedKind.Road && m_Kind != PlannedKind.Rail))
                {
                    return true;
                }
                int n = kRouteRes;
                float dx = (a % n - m_Source % n) * kRouteCell;
                float dz = (a / n - m_Source / n) * kRouteCell;
                float dist = Math.Max(500f, (float)Math.Sqrt(dx * dx + dz * dz));
                float dh = Math.Abs(m_Gen.m_RouteH[a] - m_Gen.m_RouteH[m_Source]);
                float easyGrade = m_Kind == PlannedKind.Rail ? 0.65f * kRailMaxGrade : 0.65f * kRoadMaxGrade;
                return dh <= easyGrade * dist && dh <= 180f;
            }

            private void FlushBelow(float c)
            {
                int upto = 0;
                while (upto < m_Pending.Count && m_Pending[upto].m_Cost < c)
                {
                    upto++;
                }
                // Same order as the full list's sort: cost, then index.
                m_Pending.Sort(0, upto, s_PendingComparer);
                int n = kRouteRes;
                for (int i = 0; i < upto; i++)
                {
                    if (m_Picked.Count >= kGreedyEdgeCap && m_EasyPicked >= kGreedyEasyMin)
                    {
                        break;
                    }
                    int e = m_Pending[i].m_Cell;
                    bool easy = IsEasyEdge(e);
                    if (m_Picked.Count >= kGreedyEdgeCap && !easy)
                    {
                        continue;
                    }
                    bool near = false;
                    foreach (int q in m_Picked)
                    {
                        near |= Math.Max(Math.Abs(q % n - e % n), Math.Abs(q / n - e / n)) * kRouteCell < kGreedyEdgeSpacing;
                    }
                    if (!near)
                    {
                        if (m_Picked.Count == 0)
                        {
                            m_FirstEdgeCost = m_Pending[i].m_Cost;
                        }
                        m_Picked.Add(e);
                        if (easy)
                        {
                            m_EasyPicked++;
                        }
                    }
                }
                m_Pending.RemoveRange(0, upto);
            }
        }

        /// <summary>A coast cell the island road may leave from (land of 2 m or more with sea beside it), and its distance to the nearest map edge in metres.</summary>
        private bool IsCoastCell(int i, out float toEdge)
        {
            int n = kRouteRes;
            toEdge = 0f;
            if (m_RouteH[i] < 2f)
            {
                return false;
            }
            int x = i % n, z = i / n;
            bool coast = false;
            for (int k = 0; k < 4 && !coast; k++)
            {
                int bx = x + kDx[k], bz = z + kDz[k];
                coast = bx >= 0 && bz >= 0 && bx < n && bz < n && m_RouteH[bz * n + bx] < 0f;
            }
            if (!coast)
            {
                return false;
            }
            toEdge = Math.Min(Math.Min(x, n - 1 - x), Math.Min(z, n - 1 - z)) * kRouteCell;
            return true;
        }

        /// <summary>
        /// 16-direction Dijkstra from source over the 512x512 (28 m) route grid into sc.m_Cost / sc.m_Parent (reset first).
        /// nodeCost: precomputed per-cell direction-independent penalty per metre (ComputeNodeCosts), or null to compute now.
        /// stop: ends the search early (see RouteStop for what that leaves valid); null = settle everything reachable.
        /// </summary>
        private void Search(PlannedKind kind, int source, RouteScratch sc, float[] nodeCost, RouteStop stop = null)
        {
            int n = kRouteRes;
            int n2 = n - 2;
            float[] ncArr = nodeCost ?? ComputeNodeCosts(kind);
            float[] h = m_RouteH;
            float[] hs = m_RouteHs;
            float[] gx = m_RouteGx;
            float[] gz = m_RouteGz;
            float[] dists = kRouteDist;
            float[] invDists = kRouteInvDist;
            float[] uxs = kRouteUx;
            float[] uzs = kRouteUz;
            int[] dOff = kRouteDOff;
            int[] m1Off = kRouteM1Off;
            int[] m2Off = kRouteM2Off;
            float[] cost = sc.m_Cost;
            int[] parent = sc.m_Parent;
            MinHeap heap = sc.m_Heap;
            Array.Fill(cost, float.PositiveInfinity);
            Array.Fill(parent, -1);
            heap.Clear();
#if FLOOD_BENCH
            RouteBenchStats st = t_RouteBenchStats;
#endif
            cost[source] = 0f;
            heap.Push(0f, source);
            const float invRailGrade = 1f / kRailMaxGrade;
            while (heap.Count > 0)
            {
#if FLOOD_BENCH
                if (st != null && heap.Count > st.m_MaxHeap) st.m_MaxHeap = heap.Count;
#endif
                heap.Pop(out float c, out int a);
                if (c > cost[a])
                {
#if FLOOD_BENCH
                    if (st != null) st.m_Stale++;
#endif
                    continue;
                }
                if (stop != null)
                {
                    if (stop.Done(c))
                    {
#if FLOOD_BENCH
                        if (st != null) st.m_ExitKey = c;
#endif
                        return;
                    }
                    stop.Visit(a, c);
                }
#if FLOOD_BENCH
                if (st != null) st.m_Settled++;
#endif
                int ax = a % n, az = a / n;
                bool interior = ax >= 2 && ax < n2 && az >= 2 && az < n2;
                float ha = h[a];
                float hsa = hs[a];
                for (int k = 0; k < kRouteDirs; k++)
                {
                    int b;
                    if (interior)
                    {
                        b = a + dOff[k];
                    }
                    else
                    {
                        int bx = ax + kRouteDx[k], bz = az + kRouteDz[k];
                        if ((uint)bx >= (uint)n || (uint)bz >= (uint)n)
                        {
                            continue;
                        }
                        b = bz * n + bx;
                    }
                    float nb = ncArr[b];
                    if (float.IsPositiveInfinity(nb))
                    {
                        continue;
                    }
                    if (k >= 8)
                    {
                        // Knight move: verify and integrate the two intermediate cells so narrow creeks, barriers,
                        // headlands, or occupied corridors cannot be jumped over.
                        float nm1 = ncArr[a + m1Off[k]];
                        float nm2 = ncArr[a + m2Off[k]];
                        if (float.IsPositiveInfinity(nm1) || float.IsPositiveInfinity(nm2))
                        {
                            continue;
                        }
                        nb = 0.5f * nb + 0.25f * (nm1 + nm2);
                    }
                    float dist = dists[k];
                    float step;
                    if (kind == PlannedKind.Road)
                    {
                        float g = Math.Abs(h[b] - ha) * invDists[k];
                        float gr = g * 20f;
                        float across = Math.Abs(-gx[b] * uzs[k] + gz[b] * uxs[k]);
                        float ac = across > 0.14f ? across - 0.14f : 0f;
                        float acTerm = 18f * ac * ac;
                        if (acTerm > 5f) acTerm = 5f;
                        step = dist * (nb + 3f * gr * gr + acTerm);
                    }
                    else if (kind == PlannedKind.Rail)
                    {
                        float gs = Math.Abs(hs[b] - hsa) * invDists[k];
                        float gr = gs * invRailGrade;
                        float across = Math.Abs(-gx[b] * uzs[k] + gz[b] * uxs[k]);
                        float ac = across > 0.1f ? across - 0.1f : 0f;
                        float acTerm = 25f * ac * ac;
                        if (acTerm > 6f) acTerm = 6f;
                        step = dist * (nb + 4f * gr * gr + acTerm);
                    }
                    else if (kind == PlannedKind.Ship)
                    {
                        step = dist * nb;
                    }
                    else
                    {
                        float g = Math.Abs(h[b] - ha) * invDists[k];
                        float gr = g * 5f;
                        step = dist * (nb + gr * gr);
                    }
                    float nc = c + step;
                    if (nc < cost[b])
                    {
                        cost[b] = nc;
                        parent[b] = a;
                        heap.Push(nc, b);
#if FLOOD_BENCH
                        if (st != null) st.m_Pushed++;
#endif
                    }
                }
            }
            stop?.Finish();
        }
    }
}
