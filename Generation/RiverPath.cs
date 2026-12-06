using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        // Trace grid: the natural terrain over the whole world, 56 m cells.
        private const int kTraceRes = 1024;
        private const float kTraceCell = 2f * GenRequest.kWorldHalf / kTraceRes;

        /// <summary>A river's head stops where its catchment falls below this many trace cells (~1 km^2).</summary>
        private const int kHeadAcc = 300;
        /// <summary>Catchment (trace cells) a stream rising on the map is followed up to, to find its spring.</summary>
        private const int kSpringAcc = 12;
        /// <summary>How far the land within 1.5 km must rise above a spring: springs lie under high ground.</summary>
        private const float kSpringRelief = 45f;
        /// <summary>
        /// How far the stream's own course must rise within 1 km above a spring. At 20 m many springs sat on small
        /// steps out on the plain.
        /// </summary>
        private const float kSpringRise = 40f;
        private const float kRiverIncision = 4f;
        /// <summary>Steepest water near the head, and on the river once it is 6 km long.</summary>
        private const float kRiverMaxGradeHead = 0.10f;
        private const float kRiverMaxGrade = 0.06f;
        /// <summary>A spring sits where the water is at most this far under the land (not deep in a notch).</summary>
        private const float kSpringGap = 3f;
        /// <summary>
        /// ...unless the slope below is too steep for the water: then the spring stays up the slope while the water
        /// lies at most this deep all the way down, in a gully (BuildRiverLine).
        /// </summary>
        private const float kGullyDepth = 30f;
        /// <summary>How much the land may rise over the 150 m above a gully's head.</summary>
        private const float kGullyHeadRise = 15f;
        /// <summary>Without sea, the river reaches sea level this far (along it) before the map edge.</summary>
        private const float kMouthBeforeEdge = 1500f;
        /// <summary>
        /// Edge land higher than this (m above sea): the river leaves the map at its own level, not sea level.
        /// </summary>
        private const float kHighExit = 10f;
        /// <summary>How deep a hollow on the river's way may be filled (a lake on the river) instead of cut.</summary>
        private const float kRiverFillDepth = 4f;
        /// <summary>Least fall (m/m) of a river leaving the map at its own level.</summary>
        private const float kRiverMinGrade = 0.0008f;
        /// <summary>Valley side slope where cut through high ground, and the widest valley (half-width).</summary>
        private const float kValleySide = 0.25f;
        private const float kValleyMaxW = 3000f;
        /// <summary>
        /// How deep the river may cut through a rim before the water behind is raised instead, and how high it may then
        /// stand over the hollow (whose floor becomes an alluvial flat). Deeper basins are cut through as gorges.
        /// </summary>
        private const float kBreachCap = 30f;
        private const float kAlluvialMax = 8f;
        /// <summary>Narrowest river half-width (at a spring): a few cells of the game's water.</summary>
        private const float kMinHalfWidth = 10f;
        private const float kFieldReach = 4500f;

        /// <summary>Preview only: log the land and water along the river.</summary>
        public static bool DebugRiver;

        // The river: a polyline from its head (a spring, or a point off the map) to its outlet, ~50 m steps.
        // Per vertex: distance from the head, water surface above sea, half-width, valley width factor.
        private float[] m_RvX, m_RvZ, m_RvS, m_RvSurf, m_RvW, m_RvNarrow;
        /// <summary>Valley half-width (m): the style's, narrower near a spring.</summary>
        private float[] m_RvValleyW;
        /// <summary>
        /// 0..1 where the river cuts through high ground: a gorge (narrow floor, 37 degree sides) instead of a valley.
        /// And how far the water stands over the land (a hollow behind a rim): the floor there is raised.
        /// </summary>
        private float[] m_RvGorge, m_RvAlluv;
        private bool m_RvHasGorge;
        /// <summary>
        /// 0 at a spring, 1 from 1 km below it (and along an inflowing river): how far the channel has grown.
        /// </summary>
        private float[] m_RvHead;
        /// <summary>How far the water stands above its usual level (a hollow on the way, filled as a lake).</summary>
        private float[] m_RvFill;
        private float[] m_RvDX, m_RvDZ, m_RvLen2;
        private int m_RvCount;
        private bool m_RvSpring;
        /// <summary>Nearest river segment for each trace cell (-1: farther than kFieldReach).</summary>
        private int[] m_RvField;

        /// <summary>
        /// The valley's flattening on the trace grid (BuildValleyField): share of relief above the floodplain removed
        /// (f), and f times the floodplain level (g). Null until a river is traced.
        /// </summary>
        private float[] m_ValleyF, m_ValleyG;

        /// <summary>
        /// For TrendBesideRiver: how much the land beside the river is held at the floodplain (1 within 150 m, 0 from
        /// 450 m), and that weight times the floodplain level.
        /// </summary>
        private float[] m_BankW, m_BankWL;

        /// <summary>
        /// The river's water level as a smooth field (weight, weight times level; exact near the channel, blurred
        /// beyond) for the outer bank cut. Taking the nearest segment's level stepped inside tight bends.
        /// </summary>
        private float[] m_SurfW, m_SurfWL, m_SurfWW, m_SurfWH, m_SurfWG;
        /// <summary>
        /// Raising of land to the floodplain where water stands over a hollow: weight and weight times level.
        /// </summary>
        private float[] m_RaiseW, m_RaiseWL;

        /// <summary>The river as seen from one point.</summary>
        private struct RiverSample
        {
            public bool m_Has;
            public float m_D, m_W, m_Surface, m_Valley, m_Narrow, m_Head, m_Fill, m_ValleyW, m_Gorge, m_Alluv;
            /// <summary>Where it was sampled (for the smooth fields).</summary>
            public float m_X, m_Z;
        }

        /// <summary>
        /// Terrain first, then the river. The natural terrain of the whole world is drained (priority flood to the
        /// world edge and sea), a stream is picked, and the river follows it from where it gathers enough water to the
        /// sea, or without sea to a sea-level mouth just inside the edge (the game's sea is the only drain). The water
        /// lies 4 m under the land, never rises downstream and climbs at most 1-3 %. Springs start where the stream
        /// leaves the hills.
        /// </summary>
        private void TraceRiver()
        {
            int n = kTraceRes;
            int cells = n * n;
            float half = GenRequest.kWorldHalf;
            var h = new float[cells];
            Parallel.For(0, n, z =>
            {
                float wz = -half + (z + 0.5f) * kTraceCell;
                for (int x = 0; x < n; x++)
                {
                    h[z * n + x] = Shape(-half + (x + 0.5f) * kTraceCell, wz, lod: true, river: false);
                }
            });

            // Open sea: below sea level and connected to the world edge.
            var isSea = new bool[cells];
            var queue = new Queue<int>();
            for (int i = 0; i < n; i++)
            {
                foreach (int c in new[] { i, (n - 1) * n + i, i * n, i * n + n - 1 })
                {
                    if (!isSea[c] && h[c] < 0f)
                    {
                        isSea[c] = true;
                        queue.Enqueue(c);
                    }
                }
            }
            while (queue.Count > 0)
            {
                int c = queue.Dequeue();
                int cx = c % n, cz = c / n;
                for (int k = 0; k < 4; k++)
                {
                    int nx = cx + kDx[k], nz = cz + kDz[k];
                    int nb = nz * n + nx;
                    if (nx >= 0 && nz >= 0 && nx < n && nz < n && !isSea[nb] && h[nb] < 0f)
                    {
                        isSea[nb] = true;
                        queue.Enqueue(nb);
                    }
                }
            }

            // Drain the natural terrain; the starting area is chosen afterwards, off the river. If the base map's start
            // is kept (its roads lead there), a 40 m mound over it (drainage only) sends streams round it.
            StyleParams p = m_P;
            float[] hd = h;
            if (!m_Req.m_ChooseStart)
            {
                float mx = p.m_StartX * kHalf, mz = p.m_StartZ * kHalf, mr = Math.Max(400f, p.m_StartRadius * kHalf);
                hd = new float[cells];
                Parallel.For(0, n, z =>
                {
                    float wz = -half + (z + 0.5f) * kTraceCell;
                    for (int x = 0; x < n; x++)
                    {
                        float d = Dist(-half + (x + 0.5f) * kTraceCell, wz, mx, mz);
                        hd[z * n + x] = h[z * n + x] + 40f * (1f - SmoothStep(0.8f * mr, 1.7f * mr, d));
                    }
                });
            }

            // Drainage: priority flood from the world edge; each cell drains to the cell it was reached from. Hollows
            // are breached, not filled: cells queue at their own height, so streams follow valleys to the lowest rim.
            // Filling them made streams fan straight out over ridges, and rivers ended up cut through mountains.
            var parent = new int[cells];
            var order = new int[cells];
            var done = new bool[cells];
            int count = 0;
            var heap = new MinHeap(n * 8);
            for (int i = 0; i < cells; i++)
            {
                parent[i] = -1;
                int x = i % n, z = i / n;
                if (x == 0 || z == 0 || x == n - 1 || z == n - 1)
                {
                    done[i] = true;
                    heap.Push(hd[i], i);
                }
            }
            while (heap.Count > 0)
            {
                heap.Pop(out float level, out int c);
                order[count++] = c;
                int cx = c % n, cz = c / n;
                for (int k = 0; k < 8; k++)
                {
                    int nx = cx + kDx[k], nz = cz + kDz[k];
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
                    parent[nb] = c;
                    heap.Push(hd[nb], nb);
                }
            }
            var acc = new int[cells];
            for (int i = 0; i < cells; i++)
            {
                acc[i] = 1;
            }
            for (int k = count - 1; k >= 0; k--)
            {
                int c = order[k];
                if (parent[c] >= 0)
                {
                    acc[parent[c]] += acc[c];
                }
            }
            // Kept for the tributaries (Tributaries.cs).
            m_TrParent = parent;
            m_TrAcc = acc;

            // Pick the river from all streams that leave the map or reach the sea, weighted towards big streams and
            // long runs across the map. 60 % of mountain maps and 35 % of others favour one rising on the map.
            var rr = new Rng(m_Req.m_Seed ^ 0x5B71D6);
            float startX = p.m_StartX * kHalf, startZ = p.m_StartZ * kHalf, startR = Math.Max(400f, p.m_StartRadius * kHalf);
            bool preferSpring = rr.NextFloat() < (p.m_Style == MapStyle.Mountains ? 0.6f : 0.35f);
            if (p.m_RiverSpring >= 0)
            {
                preferSpring = p.m_RiverSpring == 1;
            }
            // River Valley is about a big river flowing through, so it rarely gets a creek rising on the map.
            bool flowWanted = p.m_RiverSpring == 0 || (p.m_RiverSpring < 0 && p.m_Style == MapStyle.RiverValley);
            if (flowWanted)
            {
                preferSpring = false;
            }
            var exits = new List<int>();
            for (int i = 0; i < cells; i++)
            {
                int pc = parent[i];
                if (pc < 0 || isSea[i] || acc[i] < kHeadAcc)
                {
                    continue;
                }
                float wx = -half + (i % n + 0.5f) * kTraceCell, wz = -half + (i / n + 0.5f) * kTraceCell;
                float px = -half + (pc % n + 0.5f) * kTraceCell, pz = -half + (pc / n + 0.5f) * kTraceCell;
                if (InMap(wx, wz, 0f) && (isSea[pc] || !InMap(px, pz, 0f)))
                {
                    exits.Add(i);
                }
            }
            if (exits.Count == 0)
            {
                Log("river: no stream found, map has no river");
                p.m_River = false;
                return;
            }
            exits.Sort((a2, b2) => acc[b2].CompareTo(acc[a2]));
            int biggest = acc[exits[0]];
            if (DebugRiver)
            {
                // Diagnostics: per exit, the longest stretch above it on the map that never climbs over 15 m.
                int c4 = 0, c6 = 0, full4 = 0;
                var lines = new List<string>();
                for (int e = 0; e < exits.Count && e < 400; e++)
                {
                    List<int> path = PathThrough(exits[e], parent, acc, isSea, kSpringAcc);
                    int ex = path.IndexOf(exits[e]);
                    float maxDown = float.MinValue, climb = 0f, clean = 0f, inMapLen = 0f;
                    bool cleanAll = true;
                    for (int k = ex; k >= 0; k--)
                    {
                        int c = path[k];
                        bool inm = InMap(-half + (c % n + 0.5f) * kTraceCell, -half + (c / n + 0.5f) * kTraceCell, 0f);
                        if (!inm)
                        {
                            break;
                        }
                        float hk = h[c];
                        maxDown = Math.Max(maxDown, hk);
                        climb = Math.Max(climb, maxDown - hk);
                        inMapLen += kTraceCell;
                        if (climb <= 15f)
                        {
                            clean = inMapLen;
                        }
                        else
                        {
                            cleanAll = false;
                        }
                    }
                    if (clean >= 4000f) c4++;
                    if (clean >= 6000f) c6++;
                    if (cleanAll && clean >= 4000f) full4++;
                    if (clean >= 3000f || e < 8)
                    {
                        lines.Add($"exit acc {acc[exits[e]]}: in map {inMapLen / 1000f:F1} km, clean {clean / 1000f:F1} km{(cleanAll ? " (all)" : "")}, climb {climb:F0}");
                    }
                }
                Log($"river exits: {exits.Count}, clean >= 4 km: {c4}, >= 6 km: {c6}, all clean >= 4 km: {full4}");
                foreach (string l in lines)
                {
                    Log("  " + l);
                }
            }
            var picks = new List<(int exit, List<int> path, double weight, float inMap, bool spring, List<int> above, bool lake)>();
            // A river rising on the map may come out of a lake: always for "from a lake", never for "from the hills",
            // otherwise 30 %. The head sits on a gentle valley floor (ChooseLakeHead) and the lake is flooded above it
            // (TryHeadLake), unless the stream passes a hollow just above (FindHollowAbove).
            bool lakeHead = p.m_RiverLakeHead == 1 || (p.m_RiverLakeHead < 0 && new Rng(m_Req.m_Seed ^ 0x1A4E5D).NextFloat() < 0.3f);
            double total = 0;
            // Streams rising on the map are small next to rivers draining half the world, so look at smaller ones when
            // wanted.
            float minAcc = preferSpring ? Math.Min(0.08f * biggest, 3f * kHeadAcc) : 0.08f * biggest;
            var springHigh = new float[cells];
            Array.Fill(springHigh, float.NaN);
            int lowSprings = 0, reentering = 0;
            for (int e = 0; e < exits.Count && e < 400 && acc[exits[e]] >= minAcc; e++)
            {
                // A stream rising on the map is followed up into the hills and starts where its valley floor flattens
                // out under high ground (ChooseSpring). Starting where the catchment first reached kHeadAcc left blunt
                // trenches in meadows.
                List<int> path = PathThrough(exits[e], parent, acc, isSea, kSpringAcc);
                int top = path[0];
                bool spring = InMap(-half + (top % n + 0.5f) * kTraceCell, -half + (top / n + 0.5f) * kTraceCell, 1000f);
                // Fallbacks (a spring without high ground, a river leaving and re-entering) keep a tiny weight, so a
                // map still gets a river when nothing better crosses it.
                double fallback = 1.0;
                int at = -1;
                bool lakeAt = false;
                if (spring || preferSpring)
                {
                    int exitAt = path.IndexOf(exits[e]);
                    if (lakeHead)
                    {
                        at = ChooseLakeHead(path, h, exitAt, isSea);
                        lakeAt = at >= 0;
                    }
                    if (at < 0)
                    {
                        at = ChooseSpring(path, h, exitAt, springHigh, isSea);
                    }
                }
                // The stream above a spring: its ravine (BuildRavine).
                List<int> above = at >= 0 ? path.GetRange(0, at + 1) : null;
                if (!spring && at >= 0)
                {
                    // A stream from off the map that passes a spring site: rises there when a river from the hills is
                    // wanted. On mountain maps nearly every long stream comes from off the map.
                    spring = true;
                    path = path.GetRange(at, path.Count - at);
                }
                else if (spring)
                {
                    if (at < 0)
                    {
                        lowSprings++;
                        // A spring in a meadow only when a river is asked for outright and nothing better crosses the
                        // map. Below an inflowing river when "from the hills" is asked for.
                        if (p.m_RiverSpring != 1 && p.m_Style != MapStyle.RiverValley)
                        {
                            continue;
                        }
                        fallback *= 1e-6;
                        // Old head: where the catchment reaches kHeadAcc.
                        path = PathThrough(exits[e], parent, acc, isSea);
                        above = null;
                    }
                    else
                    {
                        path = path.GetRange(at, path.Count - at);
                    }
                }
                else
                {
                    // Flowing in: from where the catchment reaches kHeadAcc, unless that is on the map; then from the
                    // top, off the map.
                    List<int> shorter = PathThrough(exits[e], parent, acc, isSea);
                    int sh = shorter[0];
                    if (!InMap(-half + (sh % n + 0.5f) * kTraceCell, -half + (sh / n + 0.5f) * kTraceCell, 0f))
                    {
                        path = shorter;
                    }
                }
                // Not out of the map and back in. The river is its longest stretch on the map (for a spring, the one it
                // rises in), plus its course outside before and after (all of it if it never re-enters, else 1.4 km;
                // drawn in the scenery).
                {
                    bool In(int k) => InMap(-half + (path[k] % n + 0.5f) * kTraceCell, -half + (path[k] / n + 0.5f) * kTraceCell, 0f);
                    int bestFrom = -1, bestTo = -1, runFrom = -1;
                    for (int k = 0; k <= path.Count; k++)
                    {
                        bool isIn = k < path.Count && In(k);
                        if (isIn && runFrom < 0)
                        {
                            runFrom = k;
                        }
                        else if (!isIn && runFrom >= 0)
                        {
                            if (bestFrom < 0 || (!spring && k - runFrom > bestTo - bestFrom + 1))
                            {
                                bestFrom = runFrom;
                                bestTo = k - 1;
                            }
                            runFrom = -1;
                        }
                    }
                    if (bestFrom < 0)
                    {
                        continue;
                    }
                    int before = bestFrom - 1;
                    while (before >= 0 && !In(before))
                    {
                        before--;
                    }
                    int after = bestTo + 1;
                    while (after < path.Count && !In(after))
                    {
                        after++;
                    }
                    int from = before < 0 ? 0 : Math.Max(before + 1, bestFrom - 25);
                    int to = after >= path.Count ? path.Count - 1 : Math.Min(after - 1, bestTo + 25);
                    if (from > 0 || to < path.Count - 1)
                    {
                        reentering++;
                        fallback *= 0.3;
                        path = path.GetRange(from, to - from + 1);
                    }
                }
                float inMap = 0f, nearMiddle = float.MaxValue, inStart = 0f, edgeHug = 0f;
                foreach (int c in path)
                {
                    float cx = -half + (c % n + 0.5f) * kTraceCell, cz = -half + (c / n + 0.5f) * kTraceCell;
                    if (InMap(cx, cz, 0f))
                    {
                        inMap += kTraceCell;
                        nearMiddle = Math.Min(nearMiddle, Dist(cx, cz, 0f, 0f));
                    }
                    if (InMap(cx, cz, -600f) && !InMap(cx, cz, 600f))
                    {
                        edgeHug += kTraceCell;
                    }
                    if (!m_Req.m_ChooseStart && Dist(cx, cz, startX, startZ) < 1.3f * startR)
                    {
                        inStart += kTraceCell;
                    }
                }
                // River Valley's river should cross a good part of the map, not clip a corner.
                bool valley = p.m_Style == MapStyle.RiverValley;
                if (inMap < (valley ? 7000f : 4000f))
                {
                    continue;
                }
                double weight = Math.Pow(acc[exits[e]], 0.6) * Math.Pow(Math.Min(1f, inMap / (valley ? 14000f : 8000f)), valley ? 2.0 : 1.5);
                if (valley)
                {
                    // ...and it should come within a few km of the middle somewhere, not only hug an edge.
                    weight *= 0.2 + 0.8 * (1f - SmoothStep(2500f, 6000f, nearMiddle));
                }
                if (inStart > 0f)
                {
                    // The base map's starting tiles are kept: a river through them would flood the town, so last resort
                    // only.
                    weight *= 0.01;
                }
                if (preferSpring && !spring)
                {
                    // "From the hills": a river flowing in only when no stream rises on the map.
                    weight *= p.m_RiverSpring == 1 ? 1e-4 : 0.05;
                }
                else if (!preferSpring && spring)
                {
                    // Small streams only when a spring is wanted; otherwise a river flowing in wins.
                    if (acc[exits[e]] < 0.08f * biggest)
                    {
                        continue;
                    }
                    if (flowWanted)
                    {
                        weight *= 0.05;
                    }
                }
                // Penalise running along the map edge, half in and half out (only beyond 2 km: entry and exit cross it
                // anyway).
                weight *= 1.0 - 0.95 * SmoothStep(2000f, 5000f, edgeHug);
                // A river that would lie in a canyon (Entrenchment) only when nothing better crosses the map.
                // Grading and valley widening soften deep cuts, but the less reshaping the better.
                float entr = Entrenchment(path, 0, h, isSea, float.MaxValue, out float gorgeArea);
                weight *= 1.0 - 0.95 * SmoothStep(15f, 150f, entr);
                // ...and the least gorge: cut beyond the breach cap summed along it (30,000 m^2 = 1 km of 30 m extra).
                weight /= 1.0 + gorgeArea / 30000.0;
                weight *= fallback;
                if (p.m_RiverIntoLake == 1)
                {
                    // Into a lake: a river flowing in, long on the map, whose middle stretch is gentle enough for a lake
                    // to sit in its valley (a steep or deeply cut course floods nothing at its level).
                    if (spring)
                    {
                        weight *= 0.01;
                    }
                    int a0 = (int)(path.Count * 0.4f), a1 = Math.Max(a0 + 1, (int)(path.Count * 0.75f));
                    a1 = Math.Min(path.Count - 1, a1);
                    float midSlope = a1 > a0 ? Math.Max(0f, h[path[a0]] - h[path[a1]]) / ((a1 - a0) * kTraceCell) : 1f;
                    weight *= Math.Pow(Math.Min(1f, inMap / 10000f), 2.0) / (1.0 + Math.Pow(midSlope / 0.015f, 2.0));
                }
                if (lakeHead && p.m_RiverLakeHead == 1 && spring && !lakeAt)
                {
                    // Lake wanted: a spring only when no stream has room for one.
                    weight *= 0.01;
                }
                if (DebugRiver)
                {
                    Log($"river candidate: acc {acc[exits[e]]}, {inMap / 1000f:F1} km on map, {(spring ? "spring" : "flowing")}, entrenchment {entr:F0} m, fallback {fallback:G2}, weight {weight:G3}");
                }
                picks.Add((exits[e], path, weight, inMap, spring, above, lakeAt));
                total += weight;
            }
            if (DebugRiver)
            {
                Log($"spring tests failed: climbs {m_SpringWhy[0]}, steep {m_SpringWhy[1]}, no rise above {m_SpringWhy[2]}, no high ground {m_SpringWhy[3]}, notch {m_SpringWhy[4]}");
            }
            if (lowSprings + reentering > 0)
            {
                Log($"river: left out {lowSprings} stream(s) rising on the map with no high ground above their spring, {reentering} leaving the map and coming back");
            }
            if (picks.Count == 0)
            {
                Log("river: no stream crosses enough of the map, map has no river");
                p.m_River = false;
                return;
            }
            double roll = rr.NextFloat() * total;
            int chosen = 0;
            for (int k = 0; k < picks.Count; k++)
            {
                roll -= picks[k].weight;
                if (roll <= 0)
                {
                    chosen = k;
                    break;
                }
            }
            var pick = picks[chosen];
            int exitCell = pick.exit;
            List<int> pickPath = pick.path, pickAbove = pick.above;
            float exitX = -half + (exitCell % n + 0.5f) * kTraceCell, exitZ = -half + (exitCell / n + 0.5f) * kTraceCell;
            m_RvLakeHead = false;
            m_RvHollowHead = false;
            m_HlMask = null;
            bool digLake = false;
            if (pick.spring && pickAbove != null)
            {
                int j = FindHollowAbove(pickAbove, h, out float hollowArea, out float hollowDepth);
                if (j >= 0)
                {
                    // The river comes out of the hollow: its head moves up to the hollow's outlet.
                    var longer = pickAbove.GetRange(j, pickAbove.Count - 1 - j);
                    longer.AddRange(pickPath);
                    float moved = 0f;
                    for (int k = j; k + 1 < pickAbove.Count; k++)
                    {
                        moved += Dist(-half + (pickAbove[k] % n + 0.5f) * kTraceCell, -half + (pickAbove[k] / n + 0.5f) * kTraceCell,
                            -half + (pickAbove[k + 1] % n + 0.5f) * kTraceCell, -half + (pickAbove[k + 1] / n + 0.5f) * kTraceCell);
                    }
                    pickPath = longer;
                    pickAbove = pickAbove.GetRange(0, j + 1);
                    m_RvLakeHead = true;
                    m_RvHollowHead = true;
                    Log($"river: comes out of a hollow on its course {moved:F0} m above the {(pick.lake ? "lake head" : "spring")} chosen, " +
                        $"{hollowArea / 1e6f:F2} km^2 and {hollowDepth:F0} m deep on the trace grid");
                }
                else if (pick.lake)
                {
                    // Dug once the line's head has settled (BuildRiverLine may move it down).
                    digLake = true;
                    m_RvLakeHead = true;
                }
            }
            Log($"river: {picks.Count} streams cross the map; picked one with a {acc[exitCell] * kTraceCell * kTraceCell / 1e6f:F0} km^2 catchment, " +
                $"{pick.inMap / 1000f:F1} km on the map, {(pick.spring ? "rising on it" : "flowing in")}{(preferSpring ? " (spring preferred)" : "")}, " +
                $"leaving it at ({-half + (exitCell % n + 0.5f) * kTraceCell:F0},{-half + (exitCell / n + 0.5f) * kTraceCell:F0})");
            void Trace(List<int> course)
            {
                m_Out.m_RiverTrace = new float[course.Count * 3];
                for (int k = 0; k < course.Count; k++)
                {
                    m_Out.m_RiverTrace[3 * k] = -half + (course[k] % n + 0.5f) * kTraceCell;
                    m_Out.m_RiverTrace[3 * k + 1] = -half + (course[k] / n + 0.5f) * kTraceCell;
                    m_Out.m_RiverTrace[3 * k + 2] = h[course[k]];
                }
            }
            Trace(pickPath);
            BuildRiverLine(pickPath, h, acc, isSea, exitX, exitZ);
            if (m_RvCount < 2)
            {
                Log("river: traced line too short, map has no river");
                p.m_River = false;
                return;
            }
            if (m_RvHollowHead && !TryHeadLake(0, true, commit: true))
            {
                // The hollow cannot join the river (its flood leaks): go back to the head chosen before, or the river
                // starts high in a gorge with no lake.
                Log("river: the hollow above cannot be joined to the river; back to the head chosen");
                m_RvHollowHead = false;
                m_RvLakeHead = pick.lake;
                digLake = pick.lake;
                pickPath = pick.path;
                pickAbove = pick.above;
                Trace(pickPath);
                BuildRiverLine(pickPath, h, acc, isSea, exitX, exitZ);
            }
            if (digLake)
            {
                // The head lake; if none fits there, the first place within 2 km down the river where one does.
                if (!TryHeadLake(0, false, commit: true))
                {
                    // First place with a lake of 0.1 km2 or more, else the biggest.
                    int found = -1;
                    float foundArea = 0f;
                    for (int k = 4; k <= Math.Min(40, m_RvCount - 41); k += 4)
                    {
                        if (TryHeadLake(k, false, commit: false, out float a) && a > foundArea)
                        {
                            found = k;
                            foundArea = a;
                            if (a >= 100000f)
                            {
                                break;
                            }
                        }
                    }
                    if (found > 0)
                    {
                        Log($"river: no lake fits at its head; it starts {found * 50} m further down, where one does");
                        BuildRiverLine(pickPath, h, acc, isSea, exitX, exitZ, found);
                        TryHeadLake(0, false, commit: true);
                    }
                    else
                    {
                        Log("river: no lake fits within 2 km of its head; it rises from a spring");
                        m_RvLakeHead = false;
                    }
                }
            }
            BuildRiverField();
            BuildValleyField();
            // A river flowing in may end in a big lake on the map (TryTerminalLake): when asked for, or on 35 % of
            // inland maps left to chance. Searched on the land with the river's valley, then the river is cut at the
            // lake and its segment field rebuilt. The valley fields stay, so the valley runs on into the lake bed.
            m_TlMask = null;
            m_RvIntoLake = false;
            if (!m_RvSpring && (p.m_RiverIntoLake == 1 || p.m_RiverIntoLake < 0 && new Rng(m_Req.m_Seed ^ 0x6C1E2B).NextFloat() < 0.35f))
            {
                m_RvIntoLake = TryTerminalLake();
                if (m_RvIntoLake)
                {
                    BuildRiverField();
                }
            }
            BuildRavine(pickAbove, acc, h);
            m_Out.m_RiverLineX = (float[])m_RvX.Clone();
            m_Out.m_RiverLineZ = (float[])m_RvZ.Clone();
            m_Out.m_RiverLineSurface = (float[])m_RvSurf.Clone();
            m_Out.m_RiverLineHalfWidth = (float[])m_RvW.Clone();
            m_Out.m_RiverLakeHead = m_RvLakeHead;
            m_Out.m_RiverIntoLake = m_RvIntoLake;
        }

        /// <summary>
        /// Head (up the biggest tributary while catchment >= minAcc) to outlet (world edge, or 1.1 km into the sea).
        /// </summary>
        private static List<int> PathThrough(int cell, int[] parent, int[] acc, bool[] isSea, int minAcc = kHeadAcc)
        {
            int n = kTraceRes;
            var up = new List<int>();
            int cur = cell;
            while (true)
            {
                int best = -1;
                int cx = cur % n, cz = cur / n;
                for (int k = 0; k < 8; k++)
                {
                    int nx = cx + kDx[k], nz = cz + kDz[k];
                    if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                    {
                        continue;
                    }
                    int nb = nz * n + nx;
                    if (parent[nb] == cur && (best < 0 || acc[nb] > acc[best]))
                    {
                        best = nb;
                    }
                }
                if (best < 0 || acc[best] < minAcc)
                {
                    break;
                }
                up.Add(best);
                cur = best;
            }
            up.Reverse();
            up.Add(cell);
            // Run 1.1 km into the sea so the channel cuts through the beach; stopping at the first sea cell left a sand
            // bar.
            int inSea = 0;
            for (int c = parent[cell]; c >= 0; c = parent[c])
            {
                up.Add(c);
                if (isSea[c] && ++inSea >= 20)
                {
                    break;
                }
            }
            return up;
        }

        /// <summary>
        /// The river comes out of a lake (a hollow on its course or one dug at its head): gentler inflow.
        /// </summary>
        private bool m_RvLakeHead;

        /// <summary>
        /// The river comes out of a hollow on its course (FindHollowAbove): its head stays at the outlet.
        /// </summary>
        private bool m_RvHollowHead;

        /// <summary>
        /// The head lake (TryHeadLake) on a 28 m grid from (m_HlX0, m_HlZ0), m_HlRes across: its soft mask (m_HlMask),
        /// a wider blur for depth (m_HlDeep), water level above sea, drowning contour and centre depth. Null mask:
        /// none.
        /// </summary>
        private float[] m_HlMask, m_HlDeep;
        private int m_HlRes;
        private float m_HlX0, m_HlZ0, m_HlL, m_HlC, m_HlD;
        private const float kHlCell = 28f;

        /// <summary>
        /// Where a river out of a lake starts (the lake's outlet). Walking down from the stream's top: the first point
        /// 1 km inside the map with 4 km of stream below it, not in a hollow or notch, on a valley floor falling at
        /// most 5 % over the next 400 m and rising at most 12 % over the 400 m above. No high ground needed. -1 if
        /// none.
        /// </summary>
        private int ChooseLakeHead(List<int> path, float[] h, int exitAt, bool[] isSea)
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int m = path.Count;
            if (exitAt < 0)
            {
                exitAt = m - 1;
            }
            var along = new float[m];
            for (int i = 1; i < m; i++)
            {
                int a = path[i - 1], b = path[i];
                along[i] = along[i - 1] + (a % n != b % n && a / n != b / n ? 1.414f : 1f) * kTraceCell;
            }
            for (int i = 0; i < exitAt; i++)
            {
                if (along[exitAt] - along[i] < 4000f)
                {
                    break;
                }
                int c = path[i];
                if (!InMap(-half + (c % n + 0.5f) * kTraceCell, -half + (c / n + 0.5f) * kTraceCell, 1000f))
                {
                    continue;
                }
                int j = i;
                bool climbs = false;
                while (j < m - 1 && along[j] - along[i] < 400f)
                {
                    j++;
                    climbs |= h[path[j]] > h[c] + 2f;
                }
                if (climbs || (h[c] - h[path[j]]) / Math.Max(1f, along[j] - along[i]) > 0.05f)
                {
                    continue;
                }
                float rise = 0f;
                for (int k = i - 1; k >= 0 && along[i] - along[k] <= 400f; k--)
                {
                    rise = Math.Max(rise, h[path[k]] - h[c]);
                }
                if (rise > 0.12f * 400f)
                {
                    continue;
                }
                if (Entrenchment(path, i, h, isSea, 1500f) <= 12f)
                {
                    if (DebugRiver)
                    {
                        Log($"river: lake head test passed at ({-half + (c % n + 0.5f) * kTraceCell:F0},{-half + (c / n + 0.5f) * kTraceCell:F0}): rises {rise:F0} m in 400 m above");
                    }
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// A hollow on the stream's course within 2.5 km above its head (above: course from top down to the head), so
        /// the river can come out of it. Needs 2 m more than the lake minimum depth, 0.05 km2 (16 trace cells), the
        /// outlet 800 m inside the map, and the course falling at most 9 % over 400 m below the outlet (steeper, the
        /// game's water runs off). Returns the index in above of the outlet, or -1. TryHeadLake joins the two.
        /// </summary>
        private int FindHollowAbove(List<int> above, float[] h, out float area, out float depth)
        {
            area = 0f;
            depth = 0f;
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int m = above.Count;
            if (m < 3)
            {
                return -1;
            }
            float Step(int a, int b) => (a % n != b % n && a / n != b / n ? 1.414f : 1f) * kTraceCell;
            int top = m - 1;
            float up = 0f;
            while (top > 0)
            {
                up += Step(above[top - 1], above[top]);
                if (up > 2500f)
                {
                    break;
                }
                top--;
            }
            int x0 = int.MaxValue, x1 = int.MinValue, z0 = int.MaxValue, z1 = int.MinValue;
            for (int k = top; k < m; k++)
            {
                int c = above[k];
                x0 = Math.Min(x0, c % n);
                x1 = Math.Max(x1, c % n);
                z0 = Math.Min(z0, c / n);
                z1 = Math.Max(z1, c / n);
            }
            const int kMargin = 30;
            x0 = Math.Max(0, x0 - kMargin);
            z0 = Math.Max(0, z0 - kMargin);
            x1 = Math.Min(n - 1, x1 + kMargin);
            z1 = Math.Min(n - 1, z1 + kMargin);
            int ww = x1 - x0 + 1, wh = z1 - z0 + 1;
            int Local(int c) => (c / n - z0) * ww + (c % n - x0);
            int Global(int l) => (l / ww + z0) * n + (l % ww + x0);
            // Priority flood from the window's border: fill = the level each cell's water would stand at.
            var fill = new float[ww * wh];
            var done = new bool[ww * wh];
            var heap = new MinHeap(4 * (ww + wh) + 16);
            for (int l = 0; l < ww * wh; l++)
            {
                int lx = l % ww, lz = l / ww;
                if (lx == 0 || lz == 0 || lx == ww - 1 || lz == wh - 1)
                {
                    fill[l] = h[Global(l)];
                    done[l] = true;
                    heap.Push(fill[l], l);
                }
            }
            while (heap.Count > 0)
            {
                heap.Pop(out float lv, out int l);
                int lx = l % ww, lz = l / ww;
                for (int k = 0; k < 8; k++)
                {
                    int nx = lx + kDx[k], nz = lz + kDz[k];
                    if (nx < 0 || nz < 0 || nx >= ww || nz >= wh)
                    {
                        continue;
                    }
                    int nb = nz * ww + nx;
                    if (!done[nb])
                    {
                        done[nb] = true;
                        fill[nb] = Math.Max(h[Global(nb)], lv);
                        heap.Push(fill[nb], nb);
                    }
                }
            }
            var seen = new bool[ww * wh];
            var queue = new Queue<int>();
            for (int k = m - 2; k >= top; k--)
            {
                int l0 = Local(above[k]);
                if (seen[l0] || fill[l0] - h[above[k]] < 1f)
                {
                    continue;
                }
                // The hollow: cells under their rim connected to this one.
                int count = 0;
                float deepest = 0f;
                bool nearEdge = false;
                seen[l0] = true;
                queue.Enqueue(l0);
                while (queue.Count > 0)
                {
                    int l = queue.Dequeue();
                    count++;
                    deepest = Math.Max(deepest, fill[l] - h[Global(l)]);
                    int lx = l % ww, lz = l / ww;
                    for (int d = 0; d < 8; d++)
                    {
                        int nx = lx + kDx[d], nz = lz + kDz[d];
                        if (nx < 0 || nz < 0 || nx >= ww || nz >= wh)
                        {
                            continue;
                        }
                        int nb = nz * ww + nx;
                        if (!seen[nb] && fill[nb] - h[Global(nb)] > 0.3f)
                        {
                            seen[nb] = true;
                            queue.Enqueue(nb);
                            int g = Global(nb);
                            nearEdge |= !InMap(-half + (g % n + 0.5f) * kTraceCell, -half + (g / n + 0.5f) * kTraceCell, 300f);
                        }
                    }
                }
                // Deep enough to stay a lake once the outlet cuts its rim 1-2 m (shallower hollows are filled by the
                // hydrology), and not touching the map edge, where the game's water drains off.
                if (deepest < m_P.m_MinLakeDepth + 2f || count < 16 || nearEdge)
                {
                    continue;
                }
                int j = k + 1;
                int oc = above[j];
                if (!InMap(-half + (oc % n + 0.5f) * kTraceCell, -half + (oc / n + 0.5f) * kTraceCell, 800f))
                {
                    return -1;
                }
                // The fall below the outlet, down to the head at most (the head passed the steepness test itself).
                float run = 0f, fall = 0f;
                for (int q = j; q + 1 < m && run < 400f; q++)
                {
                    run += Step(above[q], above[q + 1]);
                    fall = Math.Max(fall, h[oc] - h[above[q + 1]]);
                }
                if (fall / Math.Max(400f, run) > 0.9f * kRiverMaxGradeHead)
                {
                    if (DebugRiver)
                    {
                        Log($"river: hollow above the head left out: the course falls {fall:F0} m in {run:F0} m below its outlet");
                    }
                    return -1;
                }
                area = count * kTraceCell * kTraceCell;
                depth = deepest;
                return j;
            }
            return -1;
        }

        /// <summary>
        /// The lake a river comes out of: land upstream of its head (line vertex at) flooded up to a contour over the
        /// river's water; false if none fits. commit: keep it. The lake is every 28 m cell within 1.5 km reachable over
        /// land under the contour and at most 40 m downstream of the head, so it follows the valley. For a hollow the
        /// contour is 2.5 m, enough to drown the sill between river and hollow. Otherwise it rises from 2 m in 1 m
        /// steps until the lake covers 0.15-0.6 km2 (at most 10 m).
        /// </summary>
        private bool TryHeadLake(int at, bool hollow, bool commit) => TryHeadLake(at, hollow, commit, out _);

        private bool TryHeadLake(int at, bool hollow, bool commit, out float lakeArea)
        {
            lakeArea = 0f;
            float hx = m_RvX[at], hz = m_RvZ[at];
            int dn = Math.Min(m_RvCount - 1, at + 4);
            float ux = hx - m_RvX[dn], uz = hz - m_RvZ[dn];
            float ul = Math.Max(1e-3f, (float)Math.Sqrt(ux * ux + uz * uz));
            ux /= ul;
            uz /= ul;
            float level = m_RvSurf[at];
            int r = (int)(1500f / kHlCell);
            int res = 2 * r + 1;
            float x0 = hx - r * kHlCell, z0 = hz - r * kHlCell;
            var land = new float[res * res];
            Parallel.For(0, res, zi =>
            {
                for (int xi = 0; xi < res; xi++)
                {
                    // At full detail (the coarse layers stand metres higher round heads), without the river's valley
                    // (built later).
                    land[zi * res + xi] = Shape(x0 + xi * kHlCell, z0 + zi * kHlCell, lod: false, river: false);
                }
            });
            var rng = new Rng(m_Req.m_Seed ^ 0x7E4D1);
            float targetArea = hollow ? 0f : rng.Range(150000f, 600000f);
            float depth = hollow ? 3f : rng.Range(4f, 10f);
            var lake = new bool[res * res];
            var queue = new Queue<int>();
            // Flood at one contour: cells reached, and whether it leaks (land under the water +1 m it may not take:
            // beyond 2 km, within 300 m of the map edge, or over 100 m downstream of the head).
            int Flood(float contour, out bool leak)
            {
                leak = false;
                Array.Clear(lake, 0, lake.Length);
                int start = r * res + r;
                lake[start] = true;
                queue.Enqueue(start);
                int count = 0;
                while (queue.Count > 0)
                {
                    int c = queue.Dequeue();
                    count++;
                    int cx = c % res, cz = c / res;
                    for (int k = 0; k < 4; k++)
                    {
                        int nx = cx + kDx[k], nz = cz + kDz[k];
                        if (nx < 0 || nz < 0 || nx >= res || nz >= res)
                        {
                            leak = true;
                            continue;
                        }
                        int nb = nz * res + nx;
                        if (lake[nb] || land[nb] >= level + contour)
                        {
                            continue;
                        }
                        float dx = (nx - r) * kHlCell, dz = (nz - r) * kHlCell;
                        float down = -(dx * ux + dz * uz);
                        bool outward = dx * dx + dz * dz > 1500f * 1500f || !InMap(x0 + nx * kHlCell, z0 + nz * kHlCell, 300f);
                        if (outward || down > 40f)
                        {
                            // Left out, it is not lowered and holds the lake back, unless it lies under the water (+1 m
                            // for the soft edge).
                            leak |= land[nb] < level + 1f && (outward || dx * dx + dz * dz > 100f * 100f);
                            continue;
                        }
                        lake[nb] = true;
                        queue.Enqueue(nb);
                    }
                }
                return count;
            }
            // Hollow: the highest contour up to 2.5 m that joins it without a leak. Dug: rise from 2 m until the lake
            // is big enough, as long as it does not leak (at most 20 m).
            float contour = 0f, area = 0f;
            // (12-20 m: a steep mountain head, where only a strip lies within 10 m of the water: a tarn in a deep
            // hollow.)
            float[] tries = hollow ? new[] { 2.5f, 2f, 1.5f, 1f, 0.5f } : new[] { 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f, 10f, 12f, 14f, 17f, 20f };
            foreach (float tc in tries)
            {
                int count = Flood(tc, out bool leak);
                if (leak)
                {
                    if (hollow)
                    {
                        continue;
                    }
                    break;
                }
                contour = tc;
                area = count * kHlCell * kHlCell;
                if (hollow || area >= targetArea)
                {
                    break;
                }
            }
            lakeArea = area;
            // At least 0.05 km2: smaller ones never reach full depth under the soft edge.
            if (contour <= 0f || area < 50000f)
            {
                return false;
            }
            if (!commit)
            {
                return true;
            }
            Flood(contour, out _);
            // Widen by two cells before the blur: a one-cell neck kept a fifth of its strength, so the far part stayed
            // a separate hollow and was filled. Land over the contour is not lowered anyway.
            var mask = new float[res * res];
            for (int zi = 0; zi < res; zi++)
            {
                for (int xi = 0; xi < res; xi++)
                {
                    float dx = (xi - r) * kHlCell, dz = (zi - r) * kHlCell;
                    if (-(dx * ux + dz * uz) > 40f || !InMap(x0 + xi * kHlCell, z0 + zi * kHlCell, 300f))
                    {
                        continue;
                    }
                    bool near = false;
                    for (int oz = -2; oz <= 2 && !near; oz++)
                    {
                        for (int ox = -2; ox <= 2; ox++)
                        {
                            int qx = xi + ox, qz = zi + oz;
                            if (qx >= 0 && qz >= 0 && qx < res && qz < res && lake[qz * res + qx])
                            {
                                near = true;
                                break;
                            }
                        }
                    }
                    mask[zi * res + xi] = near ? 1f : 0f;
                }
            }
            var deep = (float[])mask.Clone();
            var tmp = new float[res * res];
            BoxBlurGrid(mask, tmp, res, 2);
            BoxBlurGrid(deep, tmp, res, 5);
            m_HlMask = mask;
            m_HlDeep = deep;
            m_Out.m_RiverLakeCheck = DeepestPoint(lake, deep, res, x0, z0, kHlCell, level);
            m_HlRes = res;
            m_HlX0 = x0;
            m_HlZ0 = z0;
            m_HlL = level;
            m_HlC = contour;
            m_HlD = depth;
            float sx = 0f, sz = 0f;
            int sc = 0;
            for (int i = 0; i < lake.Length; i++)
            {
                if (lake[i])
                {
                    sx += x0 + (i % res) * kHlCell;
                    sz += z0 + (i / res) * kHlCell;
                    sc++;
                }
            }
            Log((hollow
                ? $"river: hollow joined to the head, land up to {contour:F1} m over the river's water there drowned ({area / 1e6f:F2} km^2 reached)"
                : $"river: comes out of a lake at its head, {area / 1e6f:F2} km^2 up to {contour:F0} m over the river's water there, {depth:F0} m deep")
                + $", round ({sx / sc:F0},{sz / sc:F0}), water {level:F1} m above sea");
            return true;
        }

        /// <summary>Box blur of radius rad, rows then columns, in place (tmp: scratch).</summary>
        private static void BoxBlurGrid(float[] f, float[] tmp, int n, int rad)
        {
            BoxBlur(f, tmp, n, rad, true);
            BoxBlur(tmp, f, n, rad, false);
        }

        /// <summary>The head lake's mask (or depth field) at (x, z), 0 off its grid.</summary>
        private float HeadLakeField(float[] f, float x, float z)
        {
            float fx = (x - m_HlX0) / kHlCell, fz = (z - m_HlZ0) / kHlCell;
            if (fx < 0f || fz < 0f || fx > m_HlRes - 1 || fz > m_HlRes - 1)
            {
                return 0f;
            }
            return BilinearN(f, m_HlRes, fx, fz);
        }

        /// <summary>
        /// Land h (above sea) at (x, z) with the head lake: under the mask, land up to the contour goes to 1 m under
        /// the water at the shore and 1 + m_HlD m further in; land up to 6 m over the contour less and less. The soft
        /// mask edge makes the shore a slope. Never raises.
        /// </summary>
        private float HeadLake(float x, float z, float h)
        {
            float m = HeadLakeField(m_HlMask, x, z);
            if (m <= 1e-3f)
            {
                return h;
            }
            float target = m_HlL - 1f - m_HlD * HeadLakeField(m_HlDeep, x, z);
            if (h <= target)
            {
                return h;
            }
            float w = m * (1f - SmoothStep(m_HlL + m_HlC, m_HlL + m_HlC + 6f, h));
            return h - (h - target) * w;
        }

        /// <summary>
        /// Whether (x, z) with land h is in the head lake (for start tiles and routes, before the hydrology).
        /// </summary>
        internal bool InHeadLake(float x, float z, float h) => m_HlMask != null && h < m_HlL && HeadLakeField(m_HlMask, x, z) > 0.5f;

        /// <summary>Debug tally of why points were not springs: climbs, steep, no rise above, no high ground,
        /// notch.</summary>
        private readonly int[] m_SpringWhy = new int[5];

        /// <summary>
        /// Where a river rising on the map starts. Walking down its valley from the top of the traced stream: the first
        /// point 1 km inside the map, not in a hollow or notch (land over the next 400 m no higher, over 1.5 km at most
        /// 12 m higher), whose floor falls at most 0.9 kRiverMaxGradeHead over 400 m (steeper, the game's water runs off
        /// and shows as puddles), at the foot of the slope (course rises kSpringRise within 1 km above), under high ground
        /// (land within 1.5 km kSpringRelief above, course climbing a third of that or 100 m within 2.5 km), with 4 km of
        /// stream below it on the map. -1 if none. high caches the highest land within 1.5 km per cell (NaN: unknown).
        /// </summary>
        private int ChooseSpring(List<int> path, float[] h, int exitAt, float[] high, bool[] isSea)
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int m = path.Count;
            if (exitAt < 0)
            {
                exitAt = m - 1;
            }
            var along = new float[m];
            for (int i = 1; i < m; i++)
            {
                int a = path[i - 1], b = path[i];
                along[i] = along[i - 1] + (a % n != b % n && a / n != b / n ? 1.414f : 1f) * kTraceCell;
            }
            int r = (int)(1500f / kTraceCell);
            for (int i = 0; i < exitAt; i++)
            {
                if (along[exitAt] - along[i] < 4000f)
                {
                    break;
                }
                int c = path[i];
                int cx = c % n, cz = c / n;
                if (!InMap(-half + (cx + 0.5f) * kTraceCell, -half + (cz + 0.5f) * kTraceCell, 1000f))
                {
                    continue;
                }
                int j = i;
                bool climbs = false;
                while (j < m - 1 && along[j] - along[i] < 400f)
                {
                    j++;
                    // Not in a hollow: the ground below the spring may not rise over it.
                    climbs |= h[path[j]] > h[c] + 2f;
                }
                // A mountain stream may fall up to 9 % over its first 400 m. At 2 % springs ended up far out in the
                // meadow.
                if (climbs || (h[c] - h[path[j]]) / Math.Max(1f, along[j] - along[i]) > 0.9f * kRiverMaxGradeHead)
                {
                    m_SpringWhy[climbs ? 0 : 1]++;
                    continue;
                }
                // Under the slope the stream comes down: its own course rises kSpringRise within 1 km above.
                // (Any high ground nearby passed springs on flat land with a lone hill in view.)
                float rise = 0f;
                for (int k = i - 1; k >= 0 && along[i] - along[k] <= 1000f; k--)
                {
                    rise = Math.Max(rise, h[path[k]] - h[c]);
                }
                if (rise < kSpringRise)
                {
                    m_SpringWhy[2]++;
                    continue;
                }
                if (float.IsNaN(high[c]))
                {
                    float top = float.MinValue;
                    for (int dz = -r; dz <= r; dz += 2)
                    {
                        for (int dx = -r; dx <= r; dx += 2)
                        {
                            int x = cx + dx, z = cz + dz;
                            if (x >= 0 && z >= 0 && x < n && z < n && dx * dx + dz * dz <= r * r)
                            {
                                top = Math.Max(top, h[z * n + x]);
                            }
                        }
                    }
                    high[c] = top;
                }
                // ...and the stream comes from that high ground: within 2.5 km its course climbs a third of the way up,
                // or 100 m.
                float relief = high[c] - h[c], climb = 0f;
                for (int k = i - 1; k >= 0 && along[i] - along[k] <= 2500f; k--)
                {
                    climb = Math.Max(climb, h[path[k]] - h[c]);
                }
                // Not in a notch: over its first 1.5 km the river lies at most 12 m under the land (Entrenchment).
                // Further down, the valley is widened where it cuts high ground (ValleyWidths).
                if (relief < kSpringRelief || climb < Math.Min(relief / 3f, 100f))
                {
                    m_SpringWhy[3]++;
                    continue;
                }
                if (Entrenchment(path, i, h, isSea, 1500f) <= 12f)
                {
                    if (DebugRiver)
                    {
                        float r3 = 0f, r6 = 0f;
                        for (int k = i - 1; k >= 0 && along[i] - along[k] <= 600f; k--)
                        {
                            r6 = Math.Max(r6, h[path[k]] - h[c]);
                            if (along[i] - along[k] <= 300f) r3 = Math.Max(r3, h[path[k]] - h[c]);
                        }
                        Log($"river: spring test passed at ({-half + (cx + 0.5f) * kTraceCell:F0},{-half + (cz + 0.5f) * kTraceCell:F0}): course rises {r3:F0} m in 300 m, {r6:F0} m in 600 m, {rise:F0} m in 1 km, {climb:F0} m in 2.5 km above; land within 1.5 km {relief:F0} m higher");
                    }
                    return i;
                }
                m_SpringWhy[4]++;
            }
            return -1;
        }

        /// <summary>
        /// The river's water from from to to: never rising downstream, at most kRiverFillDepth over the target (deeper
        /// hollows become lakes on the river), as close to the target as that allows (higher rims are cut).
        /// Before from: the target.
        /// </summary>
        private static void FillLimitedSurface(float[] target, int from, int to, float[] surf)
        {
            var upper = new float[to + 1];
            float u = float.MaxValue;
            for (int i = 0; i <= to; i++)
            {
                if (i >= from)
                {
                    u = Math.Min(u, target[i] + kRiverFillDepth);
                }
                upper[i] = i < from ? target[i] : u;
            }
            surf[to] = Math.Min(upper[to], target[to]);
            for (int i = to - 1; i >= 0; i--)
            {
                surf[i] = i < from ? target[i] : Math.Min(upper[i], Math.Max(target[i], surf[i + 1]));
            }
        }

        /// <summary>
        /// Constrained breaching (Lindsay's hybrid): where the graded water lies more than the breach cap under the
        /// land further down, it is raised, so behind a rim it stands at most the cap below it. The cap is the smallest
        /// of 30-200 m that keeps the water within kAlluvialMax over the land behind. If none fits (deep mountain
        /// hollows), the river cuts through in a gorge (m_RvGorge).
        /// </summary>
        private static void CapBreach(float[] target, float[] surf, int from, int to)
        {
            if (to - from < 2)
            {
                return;
            }
            var raised = new float[to + 1];
            foreach (float cap in new[] { kBreachCap, 40f, 55f, 75f, 100f, 140f, 200f })
            {
                float rim = float.MinValue, over = 0f;
                for (int i = to; i >= from; i--)
                {
                    rim = Math.Max(rim, target[i] - cap);
                    raised[i] = Math.Max(surf[i], rim);
                    over = Math.Max(over, raised[i] - target[i]);
                }
                if (over <= kAlluvialMax)
                {
                    for (int i = from; i <= to; i++)
                    {
                        surf[i] = raised[i];
                    }
                    return;
                }
            }
        }

        /// <summary>
        /// Half-width along the line from the catchment of the nearest traced cell (width grows as area^0.3-0.5 and
        /// steps up at tributaries). A river rising on the map is 20 m * (A/km^2)^0.4 wide (20 m at 1 km^2, 126 m at
        /// 100), counted from its spring, capped at the style's width. One flowing in starts at the style's width and
        /// grows as (A / A at the edge)^0.4, at most +25 %. Steps ease in over about four widths.
        /// </summary>
        private float[] RiverWidths(List<int> path, int[] acc, List<float> xs, List<float> zs, float[] along, int first, int entryAt)
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int m = xs.Count;
            float cellKm2 = kTraceCell * kTraceCell / 1e6f;
            var area = new float[m];
            int k = 0;
            for (int i = 0; i < m; i++)
            {
                // Walk down the path with the line, so a bend never matches a stretch further on.
                float Dist2At(int j)
                {
                    float px = -half + (path[j] % n + 0.5f) * kTraceCell - xs[i], pz = -half + (path[j] / n + 0.5f) * kTraceCell - zs[i];
                    return px * px + pz * pz;
                }
                float best = Dist2At(k);
                for (int j = k + 1; j < Math.Min(path.Count, k + 40); j++)
                {
                    float d2 = Dist2At(j);
                    if (d2 < best)
                    {
                        best = d2;
                        k = j;
                    }
                }
                area[i] = acc[path[k]] * cellKm2;
            }
            float style = m_P.m_RiverHalfWidth;
            var target = new float[m];
            for (int i = 0; i < m; i++)
            {
                if (m_RvSpring)
                {
                    float a0 = area[first];
                    float a = Math.Max(0f, area[i] - a0) + Math.Min(a0, 1f);
                    target[i] = Clamp(10f * (float)Math.Pow(a, 0.4), kMinHalfWidth, style);
                }
                else
                {
                    float a0 = Math.Max(cellKm2, area[Math.Min(entryAt, m - 1)]);
                    target[i] = Clamp(style * (float)Math.Pow(area[i] / a0, 0.4), kMinHalfWidth, 1.25f * style);
                }
            }
            var w = new float[m];
            int start = m_RvSpring ? first : 0;
            w[start] = target[start];
            for (int i = start + 1; i < m; i++)
            {
                float ds = along[i] - along[i - 1];
                w[i] = w[i - 1] + (target[i] - w[i - 1]) * Math.Min(1f, ds / (8f * w[i - 1]));
            }
            for (int i = 0; i < start; i++)
            {
                w[i] = w[start];
            }
            return w;
        }

        /// <summary>
        /// A graded river from index from to to: the highest concave profile under the water (its lower convex hull
        /// along the river), steep near the head and flattening downstream. Only cuts, never raises. Without grading
        /// the water lay flat for km and then dropped in rapids. end: the level at to (sea level at a mouth); NaN for a
        /// river leaving the map at its own level, which then falls at least kRiverMinGrade throughout.
        /// </summary>
        private static void GradeSurface(float[] along, float[] surf, int from, int to, float end)
        {
            if (to - from < 2)
            {
                return;
            }
            if (float.IsNaN(end))
            {
                // At least kRiverMinGrade below every point above it, so the convex profile falls at least that
                // everywhere.
                end = surf[to];
                for (int i = from; i < to; i++)
                {
                    end = Math.Min(end, surf[i] - kRiverMinGrade * (along[to] - along[i]));
                }
                end = Math.Max(0f, end);
            }
            surf[to] = end;
            var hull = new List<int>();
            for (int i = from; i <= to; i++)
            {
                while (hull.Count >= 2)
                {
                    int a = hull[hull.Count - 2], b = hull[hull.Count - 1];
                    float cross = (along[b] - along[a]) * (surf[i] - surf[a]) - (surf[b] - surf[a]) * (along[i] - along[a]);
                    if (cross > 0f)
                    {
                        break;
                    }
                    hull.RemoveAt(hull.Count - 1);
                }
                hull.Add(i);
            }
            for (int k = 0; k + 1 < hull.Count; k++)
            {
                int a = hull[k], b = hull[k + 1];
                for (int i = a + 1; i < b; i++)
                {
                    surf[i] = surf[a] + (surf[b] - surf[a]) * (along[i] - along[a]) / Math.Max(1e-3f, along[b] - along[a]);
                }
            }
        }

        /// <summary>
        /// How deep the river along the path from start to outlet would lie under the land (m). Its water is the land
        /// less kRiverIncision, never rising downstream, climbing from the outlet at most kRiverMaxGrade
        /// (kRiverMaxGradeHead near the start). Steep valleys or rims to cut through make a canyon. measureLen: only
        /// the first metres count.
        /// </summary>
        private static float Entrenchment(List<int> path, int start, float[] h, bool[] isSea, float measureLen = float.MaxValue) =>
            Entrenchment(path, start, h, isSea, measureLen, out _);

        /// <summary>excess: the cut beyond kBreachCap summed along the river (m^2): how much gorge it needs.</summary>
        private static float Entrenchment(List<int> path, int start, float[] h, bool[] isSea, float measureLen, out float excess)
        {
            excess = 0f;
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int m = path.Count;
            // From where it is on the map (a river flowing in: from where it enters).
            while (start < m - 1 && !InMap(-half + (path[start] % n + 0.5f) * kTraceCell, -half + (path[start] / n + 0.5f) * kTraceCell, 0f))
            {
                start++;
            }
            int end = m - 1;
            for (int k = start; k < m; k++)
            {
                int c = path[k];
                if (isSea[c] || !InMap(-half + (c % n + 0.5f) * kTraceCell, -half + (c / n + 0.5f) * kTraceCell, 0f))
                {
                    end = k;
                    break;
                }
            }
            if (end <= start)
            {
                return 0f;
            }
            var target = new float[end + 1];
            for (int k = start; k <= end; k++)
            {
                target[k] = Math.Max(0f, h[path[k]]) - kRiverIncision;
            }
            var water = new float[end + 1];
            FillLimitedSurface(target, start, end, water);
            float outletLevel = isSea[path[end]] || h[path[end]] <= kHighExit ? 0f : water[end];
            var along = new float[end + 1];
            for (int k = start + 1; k <= end; k++)
            {
                int a = path[k - 1], b = path[k];
                along[k] = along[k - 1] + (a % n != b % n && a / n != b / n ? 1.414f : 1f) * kTraceCell;
            }
            float limit = outletLevel;
            float worst = 0f;
            for (int k = end; k >= start; k--)
            {
                if (k < end)
                {
                    // As in BuildRiverLine: steeper near the head, easing within 1.5 km.
                    float cap = kRiverMaxGradeHead + (kRiverMaxGrade - kRiverMaxGradeHead) * SmoothStep(0f, 1500f, along[k]);
                    limit += cap * (along[k + 1] - along[k]);
                }
                float w = Math.Min(water[k], limit);
                if (along[k] <= measureLen)
                {
                    float under = Math.Max(0f, h[path[k]]) - kRiverIncision - w;
                    worst = Math.Max(worst, under);
                    if (k < end)
                    {
                        excess += Math.Max(0f, under - kBreachCap) * (along[k + 1] - along[k]);
                    }
                }
            }
            return worst;
        }

        /// <summary>Natural land (trace grid, bilinear), metres above sea.</summary>
        private static float TraceHeight(float[] h, float x, float z)
        {
            int n = kTraceRes;
            float fx = Clamp((x + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, n - 1.001f);
            float fz = Clamp((z + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, n - 1.001f);
            int x0 = (int)fx, z0 = (int)fz;
            float tx = fx - x0, tz = fz - z0;
            float a = h[z0 * n + x0] + (h[z0 * n + x0 + 1] - h[z0 * n + x0]) * tx;
            float b = h[(z0 + 1) * n + x0] + (h[(z0 + 1) * n + x0 + 1] - h[(z0 + 1) * n + x0]) * tx;
            return a + (b - a) * tz;
        }

        private static bool InMap(float x, float z, float margin) => Math.Abs(x) < kHalf - margin && Math.Abs(z) < kHalf - margin;

        private static readonly float[] kBankOffsets = { 70f, 90f, 120f, 180f, 240f };
        private static readonly float[] kSides = { -1f, 1f };

        /// <summary>Grid path -> smooth line with water surface, width and the spring or mouth.</summary>
        /// <param name="townX">Where the chosen stream leaves the map or reaches the sea; a spring stays at least 4 km above it.</param>
        private void BuildRiverLine(List<int> path, float[] h, int[] acc, bool[] isSea, float townX, float townZ, int headSkip = 0)
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            var xs = new List<float>();
            var zs = new List<float>();
            foreach (int c in path)
            {
                xs.Add(-half + (c % n + 0.5f) * kTraceCell);
                zs.Add(-half + (c / n + 0.5f) * kTraceCell);
            }
            Simplify(xs, zs, 40f);
            for (int s = 0; s < 3; s++)
            {
                Chaikin(xs, zs);
            }
            Resample(xs, zs, 50f);
            Meander(xs, zs, h);
            Resample(xs, zs, 50f);
            SnapToValleyFloor(xs, zs);
            LimitBends(xs, zs, kMinBendRadius);
            // Between first entry and last exit the line stays 30 m inside the edge; smoothed, it crossed back and
            // forth.
            {
                int fi = 0, li = xs.Count - 1;
                while (fi < xs.Count && !InMap(xs[fi], zs[fi], 0f))
                {
                    fi++;
                }
                while (li >= 0 && !InMap(xs[li], zs[li], 0f))
                {
                    li--;
                }
                for (int i = fi + 1; i < li; i++)
                {
                    xs[i] = Clamp(xs[i], -kHalf + 30f, kHalf - 30f);
                    zs[i] = Clamp(zs[i], -kHalf + 30f, kHalf - 30f);
                }
            }
            // Drop leading points heading more than 80 degrees off the first kilometre's direction (the top of the
            // traced path wanders, and the river started in a J).
            var hookX = new List<float>();
            var hookZ = new List<float>();
            if (InMap(xs[0], zs[0], 500f) && !m_RvHollowHead)
            {
                int k = Math.Min(xs.Count - 1, 20);
                int dropped = 0;
                while (xs.Count > 40 && dropped < 10)
                {
                    float fx = xs[k] - xs[0], fz = zs[k] - zs[0], lx = xs[1] - xs[0], lz = zs[1] - zs[0];
                    float fl = (float)Math.Sqrt(fx * fx + fz * fz), ll = (float)Math.Sqrt(lx * lx + lz * lz);
                    if (fl < 1f || ll < 1f || (fx * lx + fz * lz) / (fl * ll) > 0.17f)
                    {
                        break;
                    }
                    hookX.Add(xs[0]);
                    hookZ.Add(zs[0]);
                    xs.RemoveAt(0);
                    zs.RemoveAt(0);
                    dropped++;
                }
            }

            int m = xs.Count;
            var along = new float[m];
            for (int i = 1; i < m; i++)
            {
                along[i] = along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }

            // Land under the line: the lowest ground within 150 m either side (the smoothed line can sit off the valley
            // floor), then averaged over 600 m. A lake bowl on the way is crossed at the level of the land round it, as
            // a lake on the river. rawBowl: the land with the bowls, to find them.
            var raw = new float[m];
            var rawBowl = new float[m];
            for (int i = 0; i < m; i++)
            {
                int a = Math.Max(0, i - 1), b = Math.Min(m - 1, i + 1);
                float tx = xs[b] - xs[a], tz = zs[b] - zs[a];
                float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                // Full-detail land: the finer layers lie up to 10 m below the coarse trace grid.
                float low = float.MaxValue, lowBowl = float.MaxValue;
                for (int k = -2; k <= 2; k++)
                {
                    float o = 75f * k;
                    float px = xs[i] - tz / tl * o, pz = zs[i] + tx / tl * o;
                    low = Math.Min(low, Math.Min(Shape(px, pz, lod: true, river: false, bowls: false), Shape(px, pz, lod: false, river: false, bowls: false)));
                    if (m_P.m_Bowls)
                    {
                        // The same land with its bowls (the coarse grid differs by metres and mistook banks for lakes).
                        lowBowl = Math.Min(lowBowl, Math.Min(Shape(px, pz, lod: true, river: false), Shape(px, pz, lod: false, river: false)));
                    }
                }
                raw[i] = low;
                rawBowl[i] = m_P.m_Bowls ? lowBowl : low;
            }
            var land = new float[m];
            for (int i = 0; i < m; i++)
            {
                float sum = 0f;
                int cnt = 0;
                for (int j = Math.Max(0, i - 6); j <= Math.Min(m - 1, i + 6); j++)
                {
                    sum += raw[j];
                    cnt++;
                }
                // Never above the lowest ground beside this point: averaging along a hillside lifted the water over the
                // low side.
                land[i] = Math.Min(sum / cnt, raw[i]);
            }


            // Outlet: the first vertex in the open sea. Without sea: a mouth 1.5 km before the edge, then a sea-level
            // channel (the game's sea drains it).
            int last = m - 1;
            int mouth = -1;
            for (int i = 0; i < m; i++)
            {
                int c = Clamp((int)((zs[i] + half) / kTraceCell), 0, n - 1) * n + Clamp((int)((xs[i] + half) / kTraceCell), 0, n - 1);
                if (isSea[c])
                {
                    mouth = i;
                    // 800 m on into the sea, so the channel is cut clean through the beach and the shallows.
                    last = Math.Min(m - 1, i + 16);
                    break;
                }
            }
            bool toSea = mouth >= 0;
            bool highExit = false;
            int outlet = mouth;
            if (!toSea)
            {
                int exit = -1;
                for (int i = m - 1; i >= 0; i--)
                {
                    if (InMap(xs[i], zs[i], 0f))
                    {
                        exit = i;
                        break;
                    }
                }
                if (exit < 0)
                {
                    m_RvCount = 0;
                    return;
                }
                mouth = exit;
                while (mouth > 0 && along[exit] - along[mouth] < kMouthBeforeEdge)
                {
                    mouth--;
                }
                // Where the land at the edge stands well above sea level the river leaves at its own level; dug to sea
                // level it ran in a deep canyon. The water outside the map continues downhill (BuildBackdropWater).
                outlet = mouth;
                if (land[exit] > kHighExit)
                {
                    highExit = true;
                    mouth = m;
                    outlet = exit;
                }
            }

            // Water: 4 m under the land, never rising downstream (cutting through rims), sea level from the mouth, and
            // climbing upstream at most 3 % near the head, easing to 1 % after 6 km.
            var surf = new float[m];
            // A spring starts 1 m under the land and sinks to kRiverIncision over 800 m (4 m at once left a blunt
            // trench).
            bool risesHere = InMap(xs[0], zs[0], 500f);
            // A river flowing in counts its land from the map edge: a low spot far outside held its water down all
            // along.
            int entryAt = 0;
            while (!risesHere && entryAt < m - 1 && !InMap(xs[entryAt], zs[entryAt], 0f))
            {
                entryAt++;
            }
            var target = new float[m];
            for (int i = 0; i < m; i++)
            {
                target[i] = land[i] - kRiverIncision * (risesHere ? 0.25f + 0.75f * SmoothStep(0f, 800f, along[i]) : 1f);
            }
            // Never rising downstream: hollows up to kRiverFillDepth are crossed as lakes, higher rims cut. (Using the
            // lowest land so far ran rivers through canyons beyond a lake bowl.) Up to the map exit; beyond, the lowest
            // so far.
            int fillEnd = toSea || !highExit ? Math.Min(mouth, m - 1) : outlet;
            FillLimitedSurface(target, entryAt, fillEnd, surf);
            GradeSurface(along, surf, entryAt, fillEnd, highExit ? float.NaN : 0f);
            CapBreach(target, surf, entryAt, fillEnd);
            for (int i = fillEnd + 1; i < m; i++)
            {
                surf[i] = Math.Min(target[i], surf[i - 1]);
            }
            for (int i = mouth; i < m; i++)
            {
                surf[i] = 0f;
            }
            // From the map edge for a river leaving at its own level (from the line's end, the climb limit held a
            // spring far under the land).
            for (int i = (highExit ? outlet : Math.Min(mouth, m - 1)) - 1; i >= 0; i--)
            {
                float ds = along[i + 1] - along[i];
                // Steep at a spring, easing within 1.5 km.
                float cap = kRiverMaxGradeHead + (kRiverMaxGrade - kRiverMaxGradeHead) * SmoothStep(0f, 1500f, along[i]);
                surf[i] = Math.Max(0f, Math.Min(surf[i], surf[i + 1] + cap * ds));
            }

            // A hollow crossed "as a lake" holds water only if the land beside it does: on flat land the water stood
            // over low banks and spilled. Capped at the lowest land 70-240 m to either side (not the sea), at most 8 m
            // lower, then never rising downstream again.
            int capped = 0;
            float cappedMax = 0f;
            for (int i = entryAt + 1; i + 1 < Math.Min(m, fillEnd + 1); i++)
            {
                if (surf[i] <= 0.3f || !InMap(xs[i], zs[i], 0f))
                {
                    continue;
                }
                float tx = xs[i + 1] - xs[i - 1], tz = zs[i + 1] - zs[i - 1];
                float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                float low = float.MaxValue;
                foreach (float off in kBankOffsets)
                {
                    foreach (float side in kSides)
                    {
                        float g = Shape(xs[i] - tz / tl * off * side, zs[i] + tx / tl * off * side, lod: false, river: false);
                        if (g >= 0.3f)
                        {
                            low = Math.Min(low, g);
                        }
                    }
                }
                float limit = Math.Max(surf[i] - 8f, low - 0.5f);
                if (limit < surf[i])
                {
                    capped++;
                    cappedMax = Math.Max(cappedMax, surf[i] - limit);
                    surf[i] = Math.Max(0f, limit);
                }
            }
            if (capped > 0)
            {
                for (int i = entryAt + 1; i < m; i++)
                {
                    surf[i] = Math.Min(surf[i], surf[i - 1]);
                }
                // Off the map it stays level with where it comes in.
                for (int i = entryAt - 1; i >= 0; i--)
                {
                    surf[i] = Math.Min(surf[i], surf[i + 1]);
                }
                Log($"river: water lowered under low banks at {capped} points, up to {cappedMax:F1} m");
            }

            // Head: on the map a spring, moved down to where the water is at most 20 m under the land. Off the map the
            // water stays level upstream of the edge (no sources out there, so falling water would drain away).
            int first = 0;
            m_RvSpring = InMap(xs[0], zs[0], 500f);
            if (m_RvSpring)
            {
                int town = 0;
                float townD = float.MaxValue;
                for (int i = 0; i < m; i++)
                {
                    float d = Dist(xs[i], zs[i], townX, townZ);
                    if (d < townD)
                    {
                        townD = d;
                        town = i;
                    }
                }
                int limit = Math.Max(0, Math.Min(mouth - 1, town - (int)(4000f / 50f)));
                int pick = -1;
                float minGap = float.MaxValue;
                int minAt = 0;
                for (int i = 0; i <= limit; i++)
                {
                    float gap = land[i] - kRiverIncision - surf[i];
                    if (gap <= kSpringGap)
                    {
                        pick = i;
                        break;
                    }
                    if (gap < minGap)
                    {
                        minGap = gap;
                        minAt = i;
                    }
                }
                first = pick >= 0 ? pick : minAt;
                // Gully: where the land below the spring falls faster than the water may (kRiverMaxGradeHead), the
                // spring stays up the slope as long as its water lies at most kGullyDepth under the land all the way
                // down; the channel banks cut the gully. Only where the land above rises gently (kGullyHeadRise over
                // 150 m), or the gully ends in a headwall. Not for lakes or hollows: there the lake is the head.
                bool gully = false;
                if (pick > 0 && !m_RvLakeHead && !m_RvHollowHead)
                {
                    float deepest = 0f;
                    for (int i = pick - 1; i >= 0 && Math.Max(deepest, land[i] - surf[i]) <= kGullyDepth; i--)
                    {
                        deepest = Math.Max(deepest, land[i] - surf[i]);
                        // The land above i: the line's own points, then the line carried on straight.
                        float rise = 0f;
                        for (float up = 25f; up <= 150f; up += 25f)
                        {
                            float a = along[i] - up;
                            float above;
                            if (a >= 0f)
                            {
                                int k = i;
                                while (k > 0 && along[k] > a)
                                {
                                    k--;
                                }
                                above = land[k];
                            }
                            else
                            {
                                float dx = xs[0] - xs[1], dz = zs[0] - zs[1];
                                float dl = Math.Max(1e-3f, (float)Math.Sqrt(dx * dx + dz * dz));
                                above = Shape(xs[0] + dx / dl * -a, zs[0] + dz / dl * -a, lod: false, river: false);
                            }
                            rise = Math.Max(rise, above - land[i]);
                        }
                        if (rise <= kGullyHeadRise)
                        {
                            first = i;
                            gully = true;
                        }
                    }
                }
                if (DebugRiver)
                {
                    var sb = new System.Text.StringBuilder("river: head settle (along land target surf gap):");
                    for (int i = 0; i < Math.Min(m, 40); i += 2)
                    {
                        sb.Append($" [{along[i]:F0} {land[i]:F1} {target[i]:F1} {surf[i]:F1} {land[i] - kRiverIncision - surf[i]:F1}]");
                    }
                    Log(sb + $"; gap pick {pick}, first {first}");
                }
                if (m_RvHollowHead)
                {
                    // Out of a hollow: start at the outlet (FindHollowAbove checked the fall).
                    first = 0;
                }
                // On the final line, move down to where the first kilometre falls at most kRiverMaxGrade (the coarse
                // trace passed steep heads), down to 2 km above the outlet if need be.
                int lowest = Math.Max(limit, Math.Min(m - 1, outlet) - 40);
                while (first < lowest && !m_RvHollowHead)
                {
                    int k = first;
                    while (k < m - 1 && along[k] - along[first] < 400f)
                    {
                        k++;
                    }
                    if ((surf[first] - surf[k]) / Math.Max(1f, along[k] - along[first]) <= 0.95f * kRiverMaxGradeHead)
                    {
                        break;
                    }
                    first++;
                }
                if (gully && pick > first)
                {
                    float deepest = 0f;
                    for (int i = first; i < pick; i++)
                    {
                        deepest = Math.Max(deepest, land[i] - surf[i]);
                    }
                    Log($"river: spring kept {along[pick] - along[first]:F0} m up the slope, in a gully (its water up to {deepest:F0} m " +
                        $"under the natural land; {land[first] - land[pick]:F0} m higher than where its water meets the land)");
                }
                // Further down, where a head lake fits (TryHeadLake); keep at least 2 km of river.
                first = Math.Max(first, Math.Min(first + headSkip, m - 41));
            }
            else
            {
                int entry = 0;
                while (entry < m - 1 && !InMap(xs[entry], zs[entry], 0f))
                {
                    entry++;
                }
                for (int i = 0; i < entry; i++)
                {
                    surf[i] = surf[entry];
                }
            }

            // The line above the settled spring, part of its ravine (with the hook dropped, or the ravine doubled
            // back).
            m_LineAboveX = hookX.Concat(xs.GetRange(0, first)).ToList();
            m_LineAboveZ = hookZ.Concat(zs.GetRange(0, first)).ToList();
            m_RvCount = last - first + 1;
            m_Out.m_RiverLineLand = new float[m_RvCount];
            Array.Copy(land, first, m_Out.m_RiverLineLand, 0, m_RvCount);
            m_RvX = new float[m_RvCount];
            m_RvZ = new float[m_RvCount];
            m_RvS = new float[m_RvCount];
            m_RvSurf = new float[m_RvCount];
            m_RvW = new float[m_RvCount];
            m_RvNarrow = new float[m_RvCount];
            m_RvHead = new float[m_RvCount];
            m_RvFill = new float[m_RvCount];
            m_RvAlluv = new float[m_RvCount];
            var cutRaw = new float[m_RvCount];
            float headAlong = m_RvSpring ? along[first] : 0f;
            float[] halfW = RiverWidths(path, acc, xs, zs, along, first, entryAt);
            for (int i = 0; i < m_RvCount; i++)
            {
                int j = first + i;
                m_RvX[i] = xs[j];
                m_RvZ[i] = zs[j];
                m_RvS[i] = along[j] - along[first];
                m_RvSurf[i] = surf[j];
                // Width and valley grow with the distance from the stream's traced head (off the map for an inflowing
                // river).
                float fromHead = along[j] - (m_RvSpring ? headAlong : 0f);
                m_RvW[i] = halfW[j];
                m_RvNarrow[i] = 0.4f + 0.6f * SmoothStep(0f, 4000f, fromHead);
                m_RvHead[i] = m_RvSpring ? SmoothStep(0f, 1000f, fromHead) : 1f;
                // How far the water stands over the land with its bowls: a lake the river crosses.
                m_RvFill[i] = Math.Max(0f, surf[j] - rawBowl[j]);
                // Not on the sea-level stretch: the "land" there is the sea bed, and raising it built a tongue of land
                // round the river's end.
                m_RvAlluv[i] = surf[j] > 0.3f && land[j] > 0f ? Math.Max(0f, surf[j] - target[j]) : 0f;
                cutRaw[i] = SmoothStep(20f, 50f, land[j] - kRiverIncision - surf[j]);
            }
            // Gorge factor eased along the river: max within 400 m, averaged over 400 m.
            m_RvGorge = new float[m_RvCount];
            m_RvHasGorge = false;
            {
                var wide = new float[m_RvCount];
                for (int i = 0; i < m_RvCount; i++)
                {
                    float mx = 0f;
                    for (int j = Math.Max(0, i - 8); j <= Math.Min(m_RvCount - 1, i + 8); j++)
                    {
                        mx = Math.Max(mx, cutRaw[j]);
                    }
                    wide[i] = mx;
                }
                for (int i = 0; i < m_RvCount; i++)
                {
                    float sum = 0f;
                    int cnt = 0;
                    for (int j = Math.Max(0, i - 8); j <= Math.Min(m_RvCount - 1, i + 8); j++)
                    {
                        sum += wide[j];
                        cnt++;
                    }
                    m_RvGorge[i] = sum / cnt;
                    m_RvHasGorge |= m_RvGorge[i] > 0.01f;
                }
            }
            ValleyWidths();
            m_RvDX = new float[m_RvCount];
            m_RvDZ = new float[m_RvCount];
            m_RvLen2 = new float[m_RvCount];
            for (int i = 0; i + 1 < m_RvCount; i++)
            {
                m_RvDX[i] = m_RvX[i + 1] - m_RvX[i];
                m_RvDZ[i] = m_RvZ[i + 1] - m_RvZ[i];
                m_RvLen2[i] = Math.Max(1e-4f, m_RvDX[i] * m_RvDX[i] + m_RvDZ[i] * m_RvDZ[i]);
            }

            int inMap = 0;
            float steepest = 0f;
            for (int i = 0; i < m_RvCount; i++)
            {
                if (InMap(m_RvX[i], m_RvZ[i], 0f))
                {
                    inMap++;
                }
                if (i > 0)
                {
                    steepest = Math.Max(steepest, (m_RvSurf[i - 1] - m_RvSurf[i]) / Math.Max(1f, m_RvS[i] - m_RvS[i - 1]));
                }
            }
            float high = float.MinValue;
            if (m_RvSpring)
            {
                for (float dz = -1500f; dz <= 1500f; dz += 100f)
                {
                    for (float dx = -1500f; dx <= 1500f; dx += 100f)
                    {
                        if (dx * dx + dz * dz <= 1500f * 1500f)
                        {
                            high = Math.Max(high, TraceHeight(h, m_RvX[0] + dx, m_RvZ[0] + dz));
                        }
                    }
                }
            }
            string head = m_RvSpring
                ? $"rises on the map at ({m_RvX[0]:F0},{m_RvZ[0]:F0}), {m_RvSurf[0]:F0} m above sea, under land rising to {high:F0} m within 1.5 km"
                : $"flows in from outside the map";
            string end = toSea ? "runs into the sea" : highExit ? $"leaves the map at its own level, {surf[outlet]:F0} m above sea," : "reaches sea level 1.5 km before leaving the map";
            Log($"river course: {head}; {end} at ({xs[outlet]:F0},{zs[outlet]:F0}); {inMap * 0.05f:F1} km on the map, steepest {steepest * 1000f:F0} m/km");
            if (DebugRiver)
            {
                for (int i = 0; i < m_RvCount; i += 20)
                {
                    Log($"  river profile {m_RvS[i] / 1000f,5:F1} km ({m_RvX[i]:F0},{m_RvZ[i]:F0}): land {land[first + i],6:F1} water {m_RvSurf[i],6:F1} half-width {m_RvW[i],4:F0}");
                }
            }
        }


        /// <summary>The valley's half-width per vertex (m_RvValleyW): the style's, narrower towards a spring.</summary>
        private void ValleyWidths()
        {
            m_RvValleyW = new float[m_RvCount];
            for (int i = 0; i < m_RvCount; i++)
            {
                m_RvValleyW[i] = m_P.m_ValleyWidth * kHalf * m_RvNarrow[i];
            }
        }

        // The ravine above a spring: streams begin as a steep dry ravine, with flowing water lower down. A V-shaped
        // notch (33 degree sides) along the course above the spring, its floor falling all the way to a small pool.
        private float[] m_RavX, m_RavZ, m_RavAlong;
        private float m_RavLen, m_RavDepth;
        private float[] m_RavDepthAt, m_RavSideAt;
        private int m_RavCount;
        private float m_RavMinX, m_RavMaxX, m_RavMinZ, m_RavMaxZ, m_RavReach;
        private List<float> m_LineAboveX, m_LineAboveZ;
        /// <summary>A ravine starts where drainage area x slope^2 reaches this (m^2; 2,000-16,000 in nature).</summary>
        private const float kRavineAS2 = 4000f;
        private const float kRavineMaxLen = 2000f;
        /// <summary>
        /// Steepest ravine side: 0.42 (23 degrees) stays grassed; steeper bare walls look like a dry river bed.
        /// </summary>
        private const float kRavineSide = 0.42f;

        private void BuildRavine(List<int> above, int[] acc, float[] h)
        {
            m_RavCount = 0;
            if (!m_RvSpring || above == null || above.Count < 3)
            {
                return;
            }
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            float X(int c) => -half + (c % n + 0.5f) * kTraceCell;
            float Z(int c) => -half + (c / n + 0.5f) * kTraceCell;
            // From the spring up: while the stream stays on the map, within kRavineMaxLen, up to the first point (from
            // the top) with enough water on a steep enough slope to cut a channel.
            int top = above.Count - 1;
            float up = 0f;
            while (top > 0)
            {
                int c = above[top - 1];
                up += Dist(X(c), Z(c), X(above[top]), Z(above[top]));
                if (up > kRavineMaxLen || !InMap(X(c), Z(c), 200f))
                {
                    break;
                }
                top--;
            }
            int head = top;
            for (; head < above.Count - 2; head++)
            {
                int a = above[head], b = above[Math.Min(above.Count - 1, head + 2)];
                float slope = Math.Max(0f, h[a] - h[b]) / Math.Max(1f, Dist(X(a), Z(a), X(b), Z(b)));
                if (acc[a] * kTraceCell * kTraceCell * slope * slope >= kRavineAS2)
                {
                    break;
                }
            }
            var xs = new List<float>();
            var zs = new List<float>();
            for (int k = head; k < above.Count; k++)
            {
                xs.Add(X(above[k]));
                zs.Add(Z(above[k]));
            }
            if (m_LineAboveX != null)
            {
                xs.AddRange(m_LineAboveX);
                zs.AddRange(m_LineAboveZ);
            }
            xs.Add(m_RvX[0]);
            zs.Add(m_RvZ[0]);
            if (xs.Count < 3)
            {
                return;
            }
            Chaikin(xs, zs);
            Chaikin(xs, zs);
            Resample(xs, zs, 25f);
            // The end on the spring exactly.
            xs[xs.Count - 1] = m_RvX[0];
            zs[zs.Count - 1] = m_RvZ[0];
            // Wander a little (~15 m either way over 150-300 m); a straight grid line reads as a cut.
            {
                int c = xs.Count;
                float tot = 0f;
                var al = new float[c];
                for (int i = 1; i < c; i++)
                {
                    al[i] = al[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
                }
                tot = al[c - 1];
                var ox = new float[c];
                var oz = new float[c];
                for (int i = 1; i < c - 1; i++)
                {
                    float tx = xs[i + 1] - xs[i - 1], tz = zs[i + 1] - zs[i - 1];
                    float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                    float o = 15f * m_NMicro.Fbm(al[i] / 220f + 3.7f, 11.3f, 2) * SmoothStep(0f, 100f, al[i]) * (1f - SmoothStep(tot - 150f, tot, al[i]));
                    ox[i] = -tz / tl * o;
                    oz[i] = tx / tl * o;
                }
                for (int i = 1; i < c - 1; i++)
                {
                    xs[i] += ox[i];
                    zs[i] += oz[i];
                }
            }
            int m = xs.Count;
            var along = new float[m];
            for (int i = 1; i < m; i++)
            {
                along[i] = along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }
            float len = along[m - 1];
            if (len < 150f)
            {
                return;
            }
            // Depth and sides follow the slope (V-shaped on a mountainside, a shallow swale on gentler ground) with
            // +-25 % noise. 2-6 m deep; deeper with bare walls it looked like a dry river bed.
            float dMax = Clamp(len / 250f, 2f, 6f);
            var depthAt = new float[m];
            var sideAt = new float[m];
            for (int i = 0; i < m; i++)
            {
                int a = Math.Max(0, i - 2), b = Math.Min(m - 1, i + 2);
                float slope = Math.Max(0f, TraceHeight(h, xs[a], zs[a]) - TraceHeight(h, xs[b], zs[b])) / Math.Max(1f, along[b] - along[a]);
                float steep = SmoothStep(0.04f, 0.3f, slope);
                depthAt[i] = (1f + (dMax - 1f) * steep) * (1f + 0.25f * m_NMicro.Fbm(along[i] / 260f - 5.1f, 2.9f, 2));
                sideAt[i] = 0.2f + (kRavineSide - 0.2f) * steep;
            }
            // A notch in the final ground (road trends and fitting change the land later): deepest mid-slope, shallow
            // at the head. Over its last 300 m the floor grades down at most 25 % to 0.4 m above the spring's water, so
            // it opens onto the pool instead of ending in a step.
            m_RavX = xs.ToArray();
            m_RavZ = zs.ToArray();
            m_RavAlong = along;
            m_RavLen = len;
            m_RavDepth = dMax;
            m_RavDepthAt = depthAt;
            m_RavSideAt = sideAt;
            m_RavCount = m;
            // How far out from its course the ravine (and its grading to the pool) cuts.
            float reach = 1.3f * dMax / 0.2f + 40f;
            m_RavReach = reach;
            m_RavMinX = m_RavX.Min() - reach;
            m_RavMaxX = m_RavX.Max() + reach;
            m_RavMinZ = m_RavZ.Min() - reach;
            m_RavMaxZ = m_RavZ.Max() + reach;
            Log($"river: ravine above the spring, {len:F0} m long, up to {m_RavDepth:F0} m deep");
        }

        /// <summary>The ravine above a spring and the spring's pool, cut into the land h at (x, z).</summary>
        private float RavineCarve(float x, float z, float h)
        {
            if (!m_RvSpring || m_RvCount < 2)
            {
                return h;
            }
            // The pool: a round basin 1.6 m deep, three channel widths across, with a 1-in-2 rim fading out over 60 m
            // (without the rim, a pool under a steep slope got an 8 m wall).
            float pr = Math.Max(3f * m_RvW[0], 14f);
            float r = Dist(x, z, m_RvX[0], m_RvZ[0]);
            if (r < pr)
            {
                float q = r / pr;
                h = Math.Min(h, m_RvSurf[0] - 1.6f * (1f - q * q));
            }
            else if (r < pr + 60f)
            {
                float rim = m_RvSurf[0] + 0.5f * (r - pr);
                if (h > rim)
                {
                    h -= (h - rim) * (1f - SmoothStep(pr, pr + 60f, r));
                }
            }
            if (m_RavCount < 2 || x < m_RavMinX || x > m_RavMaxX || z < m_RavMinZ || z > m_RavMaxZ)
            {
                return h;
            }
            // Deepest cut over all pieces, not the nearest piece's (the nearest jumps where the course comes back near
            // itself).
            float notch = 0f, mouthCut = 0f;
            for (int i = 0; i + 1 < m_RavCount; i++)
            {
                float ax = m_RavX[i], az = m_RavZ[i];
                float dx = m_RavX[i + 1] - ax, dz = m_RavZ[i + 1] - az;
                float l2 = Math.Max(1e-4f, dx * dx + dz * dz);
                float t = Clamp(((x - ax) * dx + (z - az) * dz) / l2, 0f, 1f);
                float px = ax + dx * t - x, pz = az + dz * t - z;
                float d2 = px * px + pz * pz;
                if (d2 > m_RavReach * m_RavReach)
                {
                    continue;
                }
                float at = m_RavAlong[i] + (m_RavAlong[i + 1] - m_RavAlong[i]) * t;
                float dep = m_RavDepthAt[i] + (m_RavDepthAt[i + 1] - m_RavDepthAt[i]) * t;
                float sd = m_RavSideAt[i] + (m_RavSideAt[i + 1] - m_RavSideAt[i]) * t;
                // V-shaped with a rounded floor 3 m across.
                float side = sd * ((float)Math.Sqrt(d2 + 9f) - 3f);
                float u = at / m_RavLen;
                float depth = dep * SmoothStep(0f, 0.35f, u) * (1f - 0.7f * SmoothStep(0.75f, 1f, u));
                notch = Math.Max(notch, depth - side);
                float toEnd = m_RavLen - at;
                if (toEnd < 300f)
                {
                    // Grading down to the pool, at most 8 m more.
                    float mouth = m_RvSurf[0] + 0.4f + 0.25f * toEnd + side;
                    // Fade out towards the edge of the ravine's box, or it ends in straight walls.
                    float extra = Math.Min(8f, h - SmoothMin(h, mouth, kBankSoft));
                    float fade = 1f - SmoothStep(0.5f * m_RavReach, m_RavReach, (float)Math.Sqrt(d2));
                    mouthCut = Math.Max(mouthCut, extra * (1f - SmoothStep(200f, 300f, toEnd)) * fade);
                }
            }
            // Eased in over its last metre and a half, so the rim is not a crease.
            notch *= SmoothStep(0f, 1.5f, notch);
            return h - Math.Max(notch, mouthCut);
        }

        /// <summary>
        /// Back onto the valley floor: rounding the traced path cuts across spurs, and the water set under that line lies
        /// deep under the mountainside. Each point moves to the lowest ground within 120 m across the line where there is
        /// a valley (over 8 m relief across it; on flat land meanders stay), moves smoothed along the line; twice.
        /// </summary>
        private void SnapToValleyFloor(List<float> xs, List<float> zs)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                int m = xs.Count;
                if (m < 5)
                {
                    return;
                }
                var mx = new float[m];
                var mz = new float[m];
                Parallel.For(0, m, i =>
                {
                    int a = Math.Max(0, i - 1), b = Math.Min(m - 1, i + 1);
                    float tx = xs[b] - xs[a], tz = zs[b] - zs[a];
                    float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                    float nx = -tz / tl, nz = tx / tl;
                    float low = float.MaxValue, high = float.MinValue, at = 0f;
                    for (int k = -8; k <= 8; k++)
                    {
                        float o = 15f * k;
                        float g = Shape(xs[i] + nx * o, zs[i] + nz * o, lod: false, river: false) + 0.002f * Math.Abs(o);
                        if (g < low)
                        {
                            low = g;
                            at = o;
                        }
                        high = Math.Max(high, g);
                    }
                    float valley = SmoothStep(4f, 12f, high - low);
                    mx[i] = nx * at * valley;
                    mz[i] = nz * at * valley;
                });
                // The spring stays where it was chosen.
                mx[0] = mz[0] = 0f;
                for (int i = 0; i < m; i++)
                {
                    float sx = 0f, sz = 0f;
                    int c = 0;
                    for (int j = Math.Max(0, i - 2); j <= Math.Min(m - 1, i + 2); j++)
                    {
                        sx += mx[j];
                        sz += mz[j];
                        c++;
                    }
                    xs[i] += sx / c;
                    zs[i] += sz / c;
                }
                Resample(xs, zs, 50f);
            }
        }

        /// <summary>Tightest bend the river line may make (the bank cut folds along the inside of a sharper corner).</summary>
        private const float kMinBendRadius = 100f;

        /// <summary>
        /// Round the line's corners out to at least minRadius: a vertex turning more than spacing / minRadius is pulled
        /// halfway to its neighbours' midpoint, until none does. Ends stay. Sharp corners made the bank cut crease.
        /// </summary>
        private static void LimitBends(List<float> xs, List<float> zs, float minRadius)
        {
            for (int round = 0; round < 400; round++)
            {
                int m = xs.Count;
                bool moved = false;
                for (int i = 1; i < m - 1; i++)
                {
                    float ax = xs[i] - xs[i - 1], az = zs[i] - zs[i - 1], bx = xs[i + 1] - xs[i], bz = zs[i + 1] - zs[i];
                    float la = (float)Math.Sqrt(ax * ax + az * az), lb = (float)Math.Sqrt(bx * bx + bz * bz);
                    if (la < 1e-3f || lb < 1e-3f)
                    {
                        continue;
                    }
                    float turn = (float)Math.Acos(Clamp((ax * bx + az * bz) / (la * lb), -1f, 1f));
                    if (turn > 0.5f * (la + lb) / minRadius)
                    {
                        xs[i] += (0.5f * (xs[i - 1] + xs[i + 1]) - xs[i]) * 0.5f;
                        zs[i] += (0.5f * (zs[i - 1] + zs[i + 1]) - zs[i]) * 0.5f;
                        moved = true;
                    }
                }
                if (!moved)
                {
                    break;
                }
                // Pulling corners in shortens the segments round them, so even out the spacing now and then.
                if (round % 10 == 9)
                {
                    Resample(xs, zs, 50f);
                }
            }
            Resample(xs, zs, 50f);
        }

        /// <summary>
        /// Gentle meanders where the river runs over flat land (a drained grid path is straight there):
        /// up to 120 m sideways, fading out where the land falls 4 % or more and within 500 m of the ends.
        /// </summary>
        private void Meander(List<float> xs, List<float> zs, float[] h)
        {
            int m = xs.Count;
            if (m < 5)
            {
                return;
            }
            var along = new float[m];
            for (int i = 1; i < m; i++)
            {
                along[i] = along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }
            var nx = new float[m];
            var nz = new float[m];
            for (int i = 0; i < m; i++)
            {
                int a = Math.Max(0, i - 1), b = Math.Min(m - 1, i + 1);
                float tx = xs[b] - xs[a], tz = zs[b] - zs[a];
                float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                int a5 = Math.Max(0, i - 5), b5 = Math.Min(m - 1, i + 5);
                float slope = Math.Abs(TraceHeight(h, xs[b5], zs[b5]) - TraceHeight(h, xs[a5], zs[a5])) / Math.Max(1f, along[b5] - along[a5]);
                float flat = 1f - SmoothStep(0.01f, 0.04f, slope);
                // ...and flat across it: in a narrow valley a meander ran up the wall and the water sat in a deep
                // trench. Relief over 300 m across: none from 20 m.
                float lowA = float.MaxValue, highA = float.MinValue;
                for (int k = -2; k <= 2; k++)
                {
                    float g = TraceHeight(h, xs[i] - tz / tl * 150f * k, zs[i] + tx / tl * 150f * k);
                    lowA = Math.Min(lowA, g);
                    highA = Math.Max(highA, g);
                }
                flat *= 1f - SmoothStep(6f, 20f, highA - lowA);
                float ends = SmoothStep(0f, 500f, along[i]) * SmoothStep(0f, 500f, along[m - 1] - along[i]);
                float off = 240f * flat * ends * m_NRiver.Fbm(along[i] / 1800f, 0.37f, 3);
                nx[i] = xs[i] - tz / tl * off;
                nz[i] = zs[i] + tx / tl * off;
            }
            for (int i = 0; i < m; i++)
            {
                xs[i] = nx[i];
                zs[i] = nz[i];
            }
        }

        /// <summary>Squared distance from (x, z) to river segment k, and the unclamped position t along it.</summary>
        private float SegDist2(int k, float x, float z, out float t)
        {
            float rx = x - m_RvX[k], rz = z - m_RvZ[k];
            t = (rx * m_RvDX[k] + rz * m_RvDZ[k]) / m_RvLen2[k];
            float tc = t < 0f ? 0f : (t > 1f ? 1f : t);
            float px = rx - m_RvDX[k] * tc, pz = rz - m_RvDZ[k] * tc;
            return px * px + pz * pz;
        }

        /// <summary>Nearest segment per trace cell: seeded along the line, then two sweeps each way.</summary>
        private void BuildRiverField()
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int segs = m_RvCount - 1;
            var seg = new int[n * n];
            var dist = new float[n * n];
            for (int i = 0; i < seg.Length; i++)
            {
                seg[i] = -1;
                dist[i] = float.MaxValue;
            }
            for (int k = 0; k < segs; k++)
            {
                int x0 = Clamp((int)((Math.Min(m_RvX[k], m_RvX[k + 1]) + half) / kTraceCell) - 2, 0, n - 1);
                int x1 = Clamp((int)((Math.Max(m_RvX[k], m_RvX[k + 1]) + half) / kTraceCell) + 2, 0, n - 1);
                int z0 = Clamp((int)((Math.Min(m_RvZ[k], m_RvZ[k + 1]) + half) / kTraceCell) - 2, 0, n - 1);
                int z1 = Clamp((int)((Math.Max(m_RvZ[k], m_RvZ[k + 1]) + half) / kTraceCell) + 2, 0, n - 1);
                for (int z = z0; z <= z1; z++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        float d = SegDist2(k, -half + (x + 0.5f) * kTraceCell, -half + (z + 0.5f) * kTraceCell, out _);
                        if (d < dist[z * n + x])
                        {
                            dist[z * n + x] = d;
                            seg[z * n + x] = k;
                        }
                    }
                }
            }
            int[] fdx = { -1, -1, 0, 1 }, fdz = { 0, -1, -1, -1 };
            // Only over the line's box, widened by the field's reach: no cell outside can come within reach of a
            // segment.
            float mnx = float.MaxValue, mxx = float.MinValue, mnz = float.MaxValue, mxz = float.MinValue;
            for (int k = 0; k < m_RvCount; k++)
            {
                mnx = Math.Min(mnx, m_RvX[k]);
                mxx = Math.Max(mxx, m_RvX[k]);
                mnz = Math.Min(mnz, m_RvZ[k]);
                mxz = Math.Max(mxz, m_RvZ[k]);
            }
            int pad = (int)(kFieldReach / kTraceCell) + 24;
            int bx0 = Clamp((int)((mnx + half) / kTraceCell) - pad, 0, n - 1), bx1 = Clamp((int)((mxx + half) / kTraceCell) + pad, 0, n - 1);
            int bz0 = Clamp((int)((mnz + half) / kTraceCell) - pad, 0, n - 1), bz1 = Clamp((int)((mxz + half) / kTraceCell) + pad, 0, n - 1);
            int bw = bx1 - bx0 + 1, bh = bz1 - bz0 + 1;
            for (int round = 0; round < 2; round++)
            {
                for (int dir = 0; dir < 2; dir++)
                {
                    int sgn = dir == 0 ? 1 : -1;
                    for (int zi = 0; zi < bh; zi++)
                    {
                        int z = dir == 0 ? bz0 + zi : bz1 - zi;
                        float wz = -half + (z + 0.5f) * kTraceCell;
                        for (int xi = 0; xi < bw; xi++)
                        {
                            int x = dir == 0 ? bx0 + xi : bx1 - xi;
                            float wx = -half + (x + 0.5f) * kTraceCell;
                            int i = z * n + x;
                            for (int q = 0; q < 4; q++)
                            {
                                int nx = x + sgn * fdx[q], nz = z + sgn * fdz[q];
                                if (nx < bx0 || nz < bz0 || nx > bx1 || nz > bz1)
                                {
                                    continue;
                                }
                                int k = seg[nz * n + nx];
                                if (k < 0)
                                {
                                    continue;
                                }
                                for (int kk = Math.Max(0, k - 1); kk <= Math.Min(segs - 1, k + 1); kk++)
                                {
                                    float d = SegDist2(kk, wx, wz, out _);
                                    if (d < dist[i])
                                    {
                                        dist[i] = d;
                                        seg[i] = kk;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            float reach2 = kFieldReach * kFieldReach;
            for (int i = 0; i < seg.Length; i++)
            {
                if (dist[i] > reach2)
                {
                    seg[i] = -1;
                }
            }
            m_RvField = seg;
        }

        /// <summary>
        /// The valley as two smooth fields, so the terrain has no seams where the nearest river piece changes (taking
        /// the nearest piece made cliffs at bends). Exact within 350 m of the channel (the floodplain), blurred
        /// (~200 m) farther out, where the valley only eases the relief.
        /// </summary>
        private void BuildValleyField()
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            var f = new float[n * n];
            var g = new float[n * n];
            var fixedCell = new bool[n * n];
            var exactF = new float[n * n];
            var exactG = new float[n * n];
            var bw = new float[n * n];
            var bwl = new float[n * n];
            var exactBw = new float[n * n];
            var exactBwl = new float[n * n];
            var sw = new float[n * n];
            var swl = new float[n * n];
            var sww = new float[n * n];
            var swh = new float[n * n];
            var exactSwl = new float[n * n];
            var exactSww = new float[n * n];
            var exactSwh = new float[n * n];
            var swg = new float[n * n];
            var exactSwg = new float[n * n];
            var rw = new float[n * n];
            var rwl = new float[n * n];
            var exactRw = new float[n * n];
            var exactRwl = new float[n * n];
            var nearChannel = new bool[n * n];
            Parallel.For(0, n, z =>
            {
                float wz = -half + (z + 0.5f) * kTraceCell;
                for (int x = 0; x < n; x++)
                {
                    int i = z * n + x;
                    if (m_RvField[i] < 0)
                    {
                        continue;
                    }
                    float wx = -half + (x + 0.5f) * kTraceCell;
                    RiverSample r = SampleRiver(wx, wz);
                    if (!r.m_Has)
                    {
                        continue;
                    }
                    float v = SmoothStep(0f, r.m_ValleyW, r.m_D);
                    float keep = (0.1f + 0.9f * v) * SmoothStep(r.m_W + 60f, r.m_W + 60f + 250f * (0.5f + 0.5f * r.m_Narrow), r.m_D);
                    // Near a spring the valley is young: a fifth of the flattening at the spring, all of it ~2.5 km
                    // below (m_Narrow 0.4 -> 0.85). Full flattening sank the hills over a spring.
                    float young = 0.2f + 0.8f * SmoothStep(0.4f, 0.85f, r.m_Narrow);
                    // In a gorge the land round it stays (no valley flattened through the ridge).
                    f[i] = exactF[i] = (1f - keep) * r.m_Valley * young * (1f - r.m_Gorge);
                    g[i] = exactG[i] = f[i] * (Floodplain(r.m_W) + r.m_Surface);
                    // Where the water stands over a hollow (CapBreach), its floor is raised to the floodplain.
                    rw[i] = exactRw[i] = (1f - keep) * r.m_Valley * SmoothStep(0.5f, 2f, r.m_Alluv);
                    rwl[i] = exactRwl[i] = rw[i] * (Floodplain(r.m_W) + r.m_Surface);
                    if (r.m_Surface > 0.3f)
                    {
                        bw[i] = exactBw[i] = 1f - SmoothStep(r.m_W + 150f, r.m_W + 450f, r.m_D);
                        bwl[i] = exactBwl[i] = bw[i] * (Floodplain(r.m_W) + r.m_Surface);
                    }
                    sw[i] = 1f;
                    swl[i] = exactSwl[i] = r.m_Surface;
                    sww[i] = exactSww[i] = r.m_W;
                    swh[i] = exactSwh[i] = r.m_Head;
                    swg[i] = exactSwg[i] = r.m_Gorge;
                    nearChannel[i] = r.m_D < r.m_W + 100f;
                    fixedCell[i] = r.m_D < r.m_W + 350f;
                }
            });
            // The level field: blurred everywhere but within 100 m of the channel.
            var tmp = new float[n * n];
            // Outside the cells with a field segment every field stays 0. Three radius-3 blur passes spread 9 cells, so
            // blurring that box plus 10 gives identical numbers.
            int vx0 = n, vx1 = -1, vz0 = n, vz1 = -1;
            for (int i = 0; i < n * n; i++)
            {
                if (m_RvField[i] >= 0)
                {
                    int xx = i % n, zz = i / n;
                    vx0 = Math.Min(vx0, xx);
                    vx1 = Math.Max(vx1, xx);
                    vz0 = Math.Min(vz0, zz);
                    vz1 = Math.Max(vz1, zz);
                }
            }
            vx0 = Math.Max(0, vx0 - 10);
            vz0 = Math.Max(0, vz0 - 10);
            vx1 = Math.Min(n - 1, vx1 + 10);
            vz1 = Math.Min(n - 1, vz1 + 10);
            for (int pass = 0; pass < 3; pass++)
            {
                foreach (float[] field in new[] { sw, swl, sww, swh, swg })
                {
                    BoxBlurBox(field, tmp, n, 3, true, vx0, vx1, vz0, vz1);
                    BoxBlurBox(tmp, field, n, 3, false, vx0, vx1, vz0, vz1);
                }
                for (int i = 0; i < n * n; i++)
                {
                    if (nearChannel[i])
                    {
                        sw[i] = 1f;
                        swl[i] = exactSwl[i];
                        sww[i] = exactSww[i];
                        swh[i] = exactSwh[i];
                        swg[i] = exactSwg[i];
                    }
                }
            }
            m_SurfW = sw;
            m_SurfWL = swl;
            m_SurfWW = sww;
            m_SurfWH = swh;
            m_SurfWG = swg;
            // Three passes of a 7-cell box blur, rows then columns, keeping the floodplain cells as they are.
            for (int pass = 0; pass < 3; pass++)
            {
                foreach (float[] field in new[] { f, g, bw, bwl, rw, rwl })
                {
                    BoxBlurBox(field, tmp, n, 3, true, vx0, vx1, vz0, vz1);
                    BoxBlurBox(tmp, field, n, 3, false, vx0, vx1, vz0, vz1);
                }
                // Put the exact floodplain values back over the blurred ones.
                for (int i = 0; i < n * n; i++)
                {
                    if (fixedCell[i])
                    {
                        f[i] = exactF[i];
                        g[i] = exactG[i];
                        bw[i] = exactBw[i];
                        bwl[i] = exactBwl[i];
                        rw[i] = exactRw[i];
                        rwl[i] = exactRwl[i];
                    }
                }
            }
            m_ValleyF = f;
            m_ValleyG = g;
            m_BankW = bw;
            m_BankWL = bwl;
            m_RaiseW = rw;
            m_RaiseWL = rwl;
        }

        /// <summary>BoxBlur over [x0..x1] x [z0..z1] only, same taps and order; dst outside is untouched.</summary>
        private static void BoxBlurBox(float[] src, float[] dst, int n, int r, bool rows, int x0, int x1, int z0, int z1)
        {
            int a0 = rows ? z0 : x0, a1 = rows ? z1 : x1, b0 = rows ? x0 : z0, b1 = rows ? x1 : z1;
            Parallel.For(a0, a1 + 1, a =>
            {
                for (int b = b0; b <= b1; b++)
                {
                    float sum = 0f;
                    int count = 0;
                    for (int k = Math.Max(0, b - r); k <= Math.Min(n - 1, b + r); k++)
                    {
                        sum += rows ? src[a * n + k] : src[k * n + a];
                        count++;
                    }
                    if (rows) dst[a * n + b] = sum / count; else dst[b * n + a] = sum / count;
                }
            });
        }

        /// <summary>
        /// Box blur of radius r along rows (or columns) from src into dst, same sum order for every run.
        /// </summary>
        private static void BoxBlur(float[] src, float[] dst, int n, int r, bool rows)
        {
            Parallel.For(0, n, a =>
            {
                for (int b = 0; b < n; b++)
                {
                    float sum = 0f;
                    int count = 0;
                    for (int k = Math.Max(0, b - r); k <= Math.Min(n - 1, b + r); k++)
                    {
                        sum += rows ? src[a * n + k] : src[k * n + a];
                        count++;
                    }
                    if (rows) dst[a * n + b] = sum / count; else dst[b * n + a] = sum / count;
                }
            });
        }

        /// <summary>
        /// Water level and half-width from the smooth fields at the sample (the sample's own until they are built).
        /// </summary>
        private void SmoothSurface(in RiverSample r, out float surface, out float halfWidth, out float head, out float gorge)
        {
            surface = r.m_Surface;
            halfWidth = r.m_W;
            head = r.m_Head;
            gorge = r.m_Gorge;
            if (m_SurfW == null)
            {
                return;
            }
            float fx = Clamp((r.m_X + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1);
            float fz = Clamp((r.m_Z + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1);
            float w = BilinearN(m_SurfW, kTraceRes, fx, fz);
            if (w > 1e-3f)
            {
                surface = BilinearN(m_SurfWL, kTraceRes, fx, fz) / w;
                halfWidth = BilinearN(m_SurfWW, kTraceRes, fx, fz) / w;
                head = BilinearN(m_SurfWH, kTraceRes, fx, fz) / w;
                gorge = BilinearN(m_SurfWG, kTraceRes, fx, fz) / w;
            }
        }

        /// <summary>The river at a point: nearest segment among those listed by the four surrounding trace cells.</summary>
        private RiverSample SampleRiver(float x, float z)
        {
            var r = default(RiverSample);
            int[] field = m_RvField;
            if (field == null)
            {
                return r;
            }
            int n = kTraceRes;
            float fx = (x + GenRequest.kWorldHalf) / kTraceCell - 0.5f;
            float fz = (z + GenRequest.kWorldHalf) / kTraceCell - 0.5f;
            int x0 = fx < 0f ? 0 : (fx > n - 2 ? n - 2 : (int)fx);
            int z0 = fz < 0f ? 0 : (fz > n - 2 ? n - 2 : (int)fz);
            int k0 = field[z0 * n + x0], k1 = field[z0 * n + x0 + 1], k2 = field[(z0 + 1) * n + x0], k3 = field[(z0 + 1) * n + x0 + 1];
            float best = float.MaxValue, bt = 0f;
            int bk = -1;
            TrySegments(k0, x, z, ref best, ref bk, ref bt);
            if (k1 != k0) TrySegments(k1, x, z, ref best, ref bk, ref bt);
            if (k2 != k0 && k2 != k1) TrySegments(k2, x, z, ref best, ref bk, ref bt);
            if (k3 != k0 && k3 != k1 && k3 != k2) TrySegments(k3, x, z, ref best, ref bk, ref bt);
            if (bk < 0)
            {
                return r;
            }
            float tc = bt < 0f ? 0f : (bt > 1f ? 1f : bt);
            r.m_Has = true;
            r.m_X = x;
            r.m_Z = z;
            r.m_D = (float)Math.Sqrt(best);
            r.m_Surface = m_RvSurf[bk] + (m_RvSurf[bk + 1] - m_RvSurf[bk]) * tc;
            r.m_W = m_RvW[bk] + (m_RvW[bk + 1] - m_RvW[bk]) * tc;
            r.m_Narrow = m_RvNarrow[bk] + (m_RvNarrow[bk + 1] - m_RvNarrow[bk]) * tc;
            r.m_ValleyW = m_RvValleyW[bk] + (m_RvValleyW[bk + 1] - m_RvValleyW[bk]) * tc;
            r.m_Gorge = m_RvGorge[bk] + (m_RvGorge[bk + 1] - m_RvGorge[bk]) * tc;
            r.m_Alluv = m_RvAlluv[bk] + (m_RvAlluv[bk + 1] - m_RvAlluv[bk]) * tc;
            r.m_Head = m_RvHead[bk] + (m_RvHead[bk + 1] - m_RvHead[bk]) * tc;
            r.m_Fill = m_RvFill[bk] + (m_RvFill[bk + 1] - m_RvFill[bk]) * tc;
            r.m_Valley = 1f;
            if (m_RvSpring && bk == 0 && bt < 0f)
            {
                // Past the spring the valley fades out over 900 m: the river rises at the head of its valley.
                float past = -bt * (float)Math.Sqrt(m_RvLen2[0]);
                r.m_Valley = 1f - SmoothStep(0f, 900f, past);
            }
            return r;
        }

        private void TrySegments(int k, float x, float z, ref float best, ref int bk, ref float bt)
        {
            if (k < 0)
            {
                return;
            }
            int last = m_RvCount - 2;
            for (int kk = Math.Max(0, k - 2); kk <= Math.Min(last, k + 2); kk++)
            {
                float d = SegDist2(kk, x, z, out float t);
                if (d < best)
                {
                    best = d;
                    bk = kk;
                    bt = t;
                }
            }
        }
    }
}
