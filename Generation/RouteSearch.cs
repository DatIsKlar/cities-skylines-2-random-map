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
        internal readonly MinHeap m_Heap = new MinHeap(16384);
    }

    public sealed partial class TerrainGenerator
    {
        internal const int kRouteCellsTotal = kRouteRes * kRouteRes;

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
        /// The step costs for one search, or null where computing all 8 x 65k of them would not pay: ship lanes and land-only
        /// roads reach only part of the grid (measured: precomputing was slower there).
        /// </summary>
        private float[] EdgeCostsFor(PlannedKind kind) => kind == PlannedKind.Ship || m_LandOnly ? null : ComputeEdgeCosts(kind);

        /// <summary>
        /// Every step cost of the route grid for one kind, computed once in parallel: edge[a * 8 + k] is StepCost(kind, a, b, dist)
        /// for the k-th neighbour b of a (the order of kDx/kDz), +inf where b is off the grid or the kind cannot go there. Same
        /// function, same arguments as the on-the-fly call in Search, so the values are bit-identical. Depends on kind, m_Avoid,
        /// m_Occupied and m_LandOnly: compute again whenever one of them changed (the rail via-candidate searches share one).
        /// </summary>
        private float[] ComputeEdgeCosts(PlannedKind kind)
        {
            int n = kRouteRes;
            var edge = new float[n * n * 8];
            Parallel.For(0, n, az =>
            {
                for (int ax = 0; ax < n; ax++)
                {
                    int a = az * n + ax;
                    for (int k = 0; k < 8; k++)
                    {
                        int bx = ax + kDx[k], bz = az + kDz[k];
                        if (bx < 0 || bz < 0 || bx >= n || bz >= n)
                        {
                            edge[a * 8 + k] = float.PositiveInfinity;
                            continue;
                        }
                        float dist = (k < 4 ? 1f : kDiag4) * kRouteCell;
                        edge[a * 8 + k] = StepCost(kind, a, bz * n + bx, dist);
                    }
                }
            });
            return edge;
        }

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
            private readonly Func<int, bool> m_Preferred;
            private float m_Best = float.PositiveInfinity;
            private bool m_Found;
            private readonly List<Pending> m_Pending = new List<Pending>();

            /// <summary>GreedyEdges: the picked edge cells, in pick order (what the sorted full list gave).</summary>
            public readonly List<int> m_Picked = new List<int>();

            public RouteStop(TerrainGenerator gen, Mode mode, PlannedKind kind, Func<int, bool> preferred)
            {
                m_Gen = gen;
                m_Mode = mode;
                m_Kind = kind;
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
                        return m_Picked.Count >= kGreedyEdgeCap;
                }
            }

            private const int kGreedyEdgeCap = 6;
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
                        if (m_Picked.Count < kGreedyEdgeCap && IsEdge(a))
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
                for (int i = 0; i < upto && m_Picked.Count < kGreedyEdgeCap; i++)
                {
                    int e = m_Pending[i].m_Cell;
                    bool near = false;
                    foreach (int q in m_Picked)
                    {
                        near |= Math.Max(Math.Abs(q % n - e % n), Math.Abs(q / n - e / n)) * kRouteCell < kGreedyEdgeSpacing;
                    }
                    if (!near)
                    {
                        m_Picked.Add(e);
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
        /// Dijkstra from source over the route grid into sc.m_Cost / sc.m_Parent (reset first). edge: the precomputed step costs
        /// (ComputeEdgeCosts, same kind and state), or null to call StepCost as it goes. The tie-break is the heap's pop order.
        /// stop: ends the search early (see RouteStop for what that leaves valid); null = settle everything reachable.
        /// </summary>
        private void Search(PlannedKind kind, int source, RouteScratch sc, float[] edge, RouteStop stop = null)
        {
            int n = kRouteRes;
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
                for (int k = 0; k < 8; k++)
                {
                    int bx = ax + kDx[k], bz = az + kDz[k];
                    if (bx < 0 || bz < 0 || bx >= n || bz >= n)
                    {
                        continue;
                    }
                    int b = bz * n + bx;
                    float step;
                    if (edge != null)
                    {
                        step = edge[a * 8 + k];
                    }
                    else
                    {
                        float dist = (k < 4 ? 1f : kDiag4) * kRouteCell;
                        step = StepCost(kind, a, b, dist);
                    }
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
