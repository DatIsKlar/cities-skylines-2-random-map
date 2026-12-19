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
        private static float TraceX(int c) => -GenRequest.kWorldHalf + (c % kTraceRes + 0.5f) * kTraceCell;
        private static float TraceZ(int c) => -GenRequest.kWorldHalf + (c / kTraceRes + 0.5f) * kTraceCell;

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
        /// <summary>Minimum land rise within 1.5 km for the spring fallback pick.</summary>
        private const float kSpringPickRelief = kSpringRelief;
        private const float kRiverIncision = 4f;
        /// <summary>Steepest water near the head (10 %), easing to kRiverMaxGrade (6 %) over 1.5 km.</summary>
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
        /// <summary>At most this far (m) the sea-mouth minimum grade lifts the graded water: on long flat plains the full floor stood tens of metres over the hull.</summary>
        private const float kMouthLiftMax = 5f;
        /// <summary>How far the minimum grade may lower a river's exit below its own level: only when it would end below sea level
        /// (default), or always with flag exit-own-level.</summary>
        private const float kExitDropMax = 5f;
        /// <summary>Segments either side of a field cell's segment searched for the nearest one, shared by the field build and sampling.</summary>
        private const int kSegWindow = 2;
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

        /// <summary>Env RANDOMMAP_REPAIRSTATS=1: log "repairstats:" for default-pipeline rivers too (measurement, no effect on the output).</summary>
        private static readonly bool s_RepairStats = Environment.GetEnvironmentVariable("RANDOMMAP_REPAIRSTATS") == "1";

        // The river: a polyline from its head (a spring, or a point off the map) to its outlet, ~50 m steps.
        // Per vertex: distance from the head, water surface above sea, half-width, valley width factor.
        private float[] m_RvX, m_RvZ, m_RvS, m_RvSurf, m_RvW, m_RvNarrow;
        /// <summary>Valley half-width (m): the style's, narrower near a spring.</summary>
        private float[] m_RvValleyW;
        /// <summary>Smoothed upstream catchment area (km^2) along the river line, used by valley-catchment.</summary>
        private float[] m_RvArea;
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
            public float m_D, m_W, m_Surface, m_Valley, m_Narrow, m_Head, m_Fill, m_ValleyW, m_Gorge, m_Alluv, m_Area;
            /// <summary>Where it was sampled (for the smooth fields).</summary>
            public float m_X, m_Z;
        }

        /// <summary>
        /// Computes whole-world natural drainage once on the 1024×1024 (56 m) trace grid: natural heights m_TrH,
        /// sea mask m_TrIsSea, downhill parent m_TrParent, and flow accumulation m_TrAcc. Shared by TraceRiver
        /// and BuildWaterNetwork so coastal/lake creeks obey the exact same drainage tree even when River = None.
        /// </summary>
        private void EnsureWorldDrainage()
        {
            if (m_TrParent != null)
            {
                return;
            }
            int n = kTraceRes;
            int cells = n * n;
            float half = GenRequest.kWorldHalf;
            var h = new float[cells];
            Parallel.For(0, n, z =>
            {
                float wz = -half + (z + 0.5f) * kTraceCell;
                for (int x = 0; x < n; x++)
                {
                    h[z * n + x] = Shape(-half + (x + 0.5f) * kTraceCell, wz, lod: true);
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

            // Drain the natural terrain; the starting area is chosen afterwards, off the river. If a fixed start is
            // requested (legacy tests), a 40 m drainage-only mound sends streams round it.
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
#if FLOOD_BENCH
            CaptureBreach("trace", hd, n, false);
#endif
            BreachFlood(hd, n, false, true, out int[] parent, out int[] acc);
            m_TrParent = parent;
            m_TrAcc = acc;
            m_TrH = h;
            m_TrIsSea = isSea;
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
            EnsureWorldDrainage();
            int n = kTraceRes;
            int cells = n * n;
            float half = GenRequest.kWorldHalf;
            StyleParams p = m_P;
            float[] h = m_TrH;
            bool[] isSea = m_TrIsSea;
            int[] parent = m_TrParent;
            int[] acc = m_TrAcc;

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
                        int hi = ChooseSpringHigh(path, h, path.IndexOf(exits[e]), springHigh, isSea);
                        if (hi >= 0)
                        {
                            // spring-high-pick: no point passed every spring test, so the one under the highest ground
                            // (still a gentle, not hollow, not notched course with 4 km below it) instead of the old head.
                            at = hi;
                            above = path.GetRange(0, at + 1);
                            path = path.GetRange(at, path.Count - at);
                        }
                        else
                        {
                            // Old head: where the catchment reaches kHeadAcc.
                            path = PathThrough(exits[e], parent, acc, isSea);
                            above = null;
                        }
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
                    else if (!InMap(-half + (path[0] % n + 0.5f) * kTraceCell, -half + (path[0] / n + 0.5f) * kTraceCell, 1000f))
                    {
                        // spring-high-pick: the stream's top lies within 1 km of the map edge. A river that begins there
                        // reads as a spring without high ground; it flows in from beyond the edge instead (straight
                        // out, the water surface never rises downstream anyway).
                        float tx = -half + (path[0] % n + 0.5f) * kTraceCell, tz = -half + (path[0] / n + 0.5f) * kTraceCell;
                        bool alongX = Math.Abs(tx) >= Math.Abs(tz);
                        int step = (alongX ? tx : tz) > 0f ? 1 : -1;
                        var ext = new List<int>();
                        int ex = path[0] % n, ez = path[0] / n, extra = 0;
                        for (int k = 0; k < 200; k++)
                        {
                            if (alongX) ex += step; else ez += step;
                            if (ex < 0 || ez < 0 || ex >= n || ez >= n)
                            {
                                break;
                            }
                            ext.Add(ez * n + ex);
                            if (!InMap(-half + (ex + 0.5f) * kTraceCell, -half + (ez + 0.5f) * kTraceCell, 0f) && ++extra >= 3)
                            {
                                break;
                            }
                        }
                        if (extra >= 3)
                        {
                            ext.Reverse();
                            ext.AddRange(path);
                            path = ext;
                        }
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
                int candExit = path[path.Count - 1];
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
                double weight = Math.Pow(acc[candExit], 0.6) * Math.Pow(Math.Min(1f, inMap / (valley ? 14000f : 8000f)), valley ? 2.0 : 1.5);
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
                    if (acc[candExit] < 0.08f * biggest)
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
                    Log($"river candidate: acc {acc[candExit]}, {inMap / 1000f:F1} km on map, {(spring ? "spring" : "flowing")}, entrenchment {entr:F0} m, fallback {fallback:G2}, weight {weight:G3}");
                }
                picks.Add((candExit, path, weight, inMap, spring, above, lakeAt));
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
            RecordRiverTrace(pickPath, h);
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
                RecordRiverTrace(pickPath, h);
                BuildRiverLine(pickPath, h, acc, isSea, exitX, exitZ);
                if (m_RvCount < 2)
                {
                    Log("river: fallback line too short, map has no river");
                    p.m_River = false;
                    return;
                }
            }
            if (digLake)
            {
                // The head lake; if none fits there, the first place within 4 km down the river where one does.
                if (!TryHeadLake(0, false, commit: true))
                {
                    // First place with a lake of 0.1 km2 or more, else the biggest.
                    int found = -1;
                    float foundArea = 0f;
                    for (int k = 4; k <= Math.Min(kHeadSearchMax, m_RvCount - 41); k += 4)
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
                        if (m_RvCount < 2)
                        {
                            Log("river: shifted head-lake line too short, map has no river");
                            p.m_River = false;
                            return;
                        }
                        if (!TryHeadLake(0, false, commit: true))
                        {
                            m_RvLakeHead = false;
                        }
                    }
                    else
                    {
                        Log($"river: no lake fits within {kHeadSearchMax * 50 / 1000f:F0} km of its head; it rises from a spring");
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
            if ((!m_RvSpring || p.m_RiverIntoLake == 1) && (p.m_RiverIntoLake == 1 || p.m_RiverIntoLake < 0 && new Rng(m_Req.m_Seed ^ 0x6C1E2B).NextFloat() < 0.35f))
            {
                m_RvIntoLake = TryTerminalLake();
                if (m_RvIntoLake)
                {
                    BuildRiverField();
                }
                else if (p.m_RiverIntoLake == 1 && !digLake && !m_RvHollowHead && !m_RvLakeHead)
                {
                    // A lake was asked for and the river picked has none (a short or deeply cut course has no valley
                    // floor wide enough): try the other streams, the heaviest first, up to three, on the same terms. Only
                    // streams without a head lake or a hollow above them (their setup is the plain one); if none fits,
                    // the first river is restored from a snapshot of every field.
                    RetryTerminalLakeOnOtherStreams(picks, chosen, h, acc, isSea, ref pickPath, ref pickAbove);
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
        /// A lake was asked for and the river picked has none: try the other streams, the heaviest first, up to three, on the same
        /// terms. Only streams without a head lake or a hollow above them (their setup is the plain one); if none fits, the first
        /// river is restored from a snapshot of every field. A stream that fits replaces pickPath / pickAbove.
        /// </summary>
        private void RetryTerminalLakeOnOtherStreams(List<(int exit, List<int> path, double weight, float inMap, bool spring, List<int> above, bool lake)> picks,
            int chosen, float[] h, int[] acc, bool[] isSea, ref List<int> pickPath, ref List<int> pickAbove)
        {
            int tried = 0;
            var before = m_Req.m_CheckRetryRestore ? FingerprintState() : null;
            SavedField[] all = CaptureAllState();
            foreach (int k in Enumerable.Range(0, picks.Count).Where(k => k != chosen && !picks[k].lake).OrderByDescending(k => picks[k].weight))
            {
                if (tried >= 3)
                {
                    break;
                }
                var alt = picks[k];
                if (alt.spring && alt.above != null && FindHollowAbove(alt.above, h, out _, out _) >= 0)
                {
                    continue;
                }
                tried++;
                if (DebugRiver) Log($"river: re-pick try {tried}: {alt.inMap / 1000f:F1} km, spring {alt.spring}");
                // Clear previous attempt's valley, river-surface, and lake fields so BuildRiverLine / Shape
                // evaluate each candidate on uncarved terrain instead of the earlier attempt's valley.
                m_RvField = null;
                m_ValleyF = m_ValleyG = null;
                m_RaiseW = m_RaiseWL = null;
                m_SurfW = m_SurfWL = m_SurfWW = m_SurfWH = m_SurfWG = null;
                m_TlMask = m_TlDeep = m_TlDam = null;
                m_HlMask = null;
                m_RvHollowHead = m_RvLakeHead = m_RvIntoLake = false;
                float ax = TraceX(alt.exit), az = TraceZ(alt.exit);
                RecordRiverTrace(alt.path, h);
                BuildRiverLine(alt.path, h, acc, isSea, ax, az);
                if (m_RvCount < 2)
                {
                    continue;
                }
                BuildRiverField();
                BuildValleyField();
                m_TlMask = null;
                if (TryTerminalLake())
                {
                    Log($"river: no lake on the first stream; the stream with a {acc[alt.exit] * kTraceCell * kTraceCell / 1e6f:F0} km^2 catchment, {alt.inMap / 1000f:F1} km on the map, ends in one");
                    BuildRiverField();
                    m_RvIntoLake = true;
                    pickPath = alt.path;
                    pickAbove = alt.above;
                    break;
                }
            }
            if (!m_RvIntoLake && tried > 0)
            {
                RestoreAllState(all);
                if (before != null)
                {
                    m_Out.m_RetryRestoreDiff = ChangedFields(before, FingerprintState());
                }
                Log($"river: no lake on {tried} other stream(s) either; back to the first");
            }
        }

        /// <summary>The traced course (world x, z and trace height per cell) for the self-test and the preview.</summary>
        private void RecordRiverTrace(List<int> course, float[] h)
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            m_Out.m_RiverTrace = new float[course.Count * 3];
            for (int k = 0; k < course.Count; k++)
            {
                m_Out.m_RiverTrace[3 * k] = -half + (course[k] % n + 0.5f) * kTraceCell;
                m_Out.m_RiverTrace[3 * k + 1] = -half + (course[k] / n + 0.5f) * kTraceCell;
                m_Out.m_RiverTrace[3 * k + 2] = h[course[k]];
            }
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
    }
}
