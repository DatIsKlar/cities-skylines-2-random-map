using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        private struct PrelimLake
        {
            public int Id;
            public float Surf;
            public float MinH;
            public float Area;
            public float DeepX, DeepZ;
            public List<int> Cells;
        }

        // Persistent Stage-A drainage workspace shared between Phase 1 (pre-erosion major branches) and Phase 2 (post-erosion water network).
        private int[] m_WaterNetUp;
        private bool[] m_WaterNetUsed;
        private int m_MajorBranchCount;

        private void EnsureWaterNetState()
        {
            int n = kTraceRes;
            if (m_WaterNetUp == null && m_TrParent != null)
            {
                var up = new int[n * n];
                for (int i = 0; i < up.Length; i++) up[i] = -1;
                for (int c = 0; c < n * n; c++)
                {
                    int p = m_TrParent[c];
                    if (p >= 0 && (up[p] < 0 || m_TrAcc[c] > m_TrAcc[up[p]]))
                    {
                        up[p] = c;
                    }
                }
                m_WaterNetUp = up;
            }
            if (m_WaterNetUsed == null)
            {
                m_WaterNetUsed = new bool[n * n];
            }
            if (m_Creeks == null)
            {
                m_Creeks = new List<Creek>();
            }
            if (m_CkGrid == null)
            {
                m_CkGrid = new List<int>[kCkRes * kCkRes];
            }
        }

        private bool[] BuildRiverTraceMask()
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            var river = new bool[n * n];
            for (int i = 0; i + 1 < m_RvCount; i++)
            {
                float len = Dist(m_RvX[i], m_RvZ[i], m_RvX[i + 1], m_RvZ[i + 1]);
                int steps = Math.Max(1, (int)(len / 15f));
                for (int k = 0; k <= steps; k++)
                {
                    float t = k / (float)steps;
                    float x = m_RvX[i] + (m_RvX[i + 1] - m_RvX[i]) * t, z = m_RvZ[i] + (m_RvZ[i + 1] - m_RvZ[i]) * t;
                    float r = m_RvW[i] + 30f;
                    int x0 = TraceCell(x - r, half), x1 = TraceCell(x + r, half), z0 = TraceCell(z - r, half), z1 = TraceCell(z + r, half);
                    for (int cz = z0; cz <= z1; cz++)
                    {
                        for (int cx = x0; cx <= x1; cx++)
                        {
                            river[cz * n + cx] = true;
                        }
                    }
                }
            }
            return river;
        }

        /// <summary>
        /// Stage-A Phase 1 (runs right after TraceRiver, BEFORE BuildErosion): traces 1-3 major branching rivers
        /// (prioritizing border-inflowing rivers >= 1.8 km and major highland valley rivers >= 2.0 km), carves wide
        /// natural valleys so BuildErosion cuts dendritic side gullies into BOTH the trunk and every major branch, and
        /// widens the trunk river downstream of each confluence (W_down ~ sqrt(W_trunk^2 + 0.65 * W_branch^2)).
        /// </summary>
        private void BuildMajorRiverBranches()
        {
            m_Creeks = null;
            m_CkGrid = null;
            m_WaterNetUp = null;
            m_WaterNetUsed = null;
            m_MajorBranchCount = 0;
            m_CkWhy = new int[kWhyCount];
            m_CkSeaRefused = m_CkSeaDrained = 0;
            m_HeadStepMoved = m_HeadStepKept = 0;

            float streamScale = ClimateStreamScale();
            float density = m_Req.m_Streams * streamScale;
            if (!m_P.m_River || m_RvCount < 2 || m_TrParent == null || m_Req.m_Tributaries == 0 || density <= 0f)
            {
                return;
            }

            EnsureWaterNetState();
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            bool many = density >= 1.5f;
            int wantBranches = many ? 4 : density >= 0.85f ? 3 : 1;
            if (m_Req.m_Tributaries > 0)
            {
                wantBranches = Math.Min(wantBranches, m_Req.m_Tributaries);
            }

            bool[] river = BuildRiverTraceMask();
            int minMouthAcc = many ? 20 : 28;
            var mouths = new List<int>();
            for (int c = 0; c < n * n; c++)
            {
                int p = m_TrParent[c];
                if (!river[c] && p >= 0 && river[p] && m_TrAcc[c] >= minMouthAcc)
                {
                    float x = -half + (c % n + 0.5f) * kTraceCell, z = -half + (c / n + 0.5f) * kTraceCell;
                    if (InMap(x, z, 750f))
                    {
                        mouths.Add(c);
                    }
                }
            }
            if (mouths.Count == 0)
            {
                return;
            }

            // Trace each candidate upstream all the way to minAcc=3 so real valleys reach the border or steep canyon head.
            var cands = new List<(int mouth, List<int> cells, bool flowsIn, float inMapLen, float relief, int acc)>();
            int minAcc = 3;
            int minBorderAcc = 6;
            float reqRelief = many ? 26f : 30f;
            float reqUpRise = many ? 17f : 20f;

            mouths.Sort((a, b) => m_TrAcc[b].CompareTo(m_TrAcc[a]));
            int maxScan = Math.Min(mouths.Count, 120);
            for (int i = 0; i < maxScan; i++)
            {
                int mouth = mouths[i];
                var cells = new List<int>();
                int cur = mouth;
                int inMapCells = 0, outCells = 0;
                bool flowsIn = false;
                while (cur >= 0 && m_TrAcc[cur] >= minAcc && !river[cur] && !m_WaterNetUsed[cur])
                {
                    float x = -half + (cur % n + 0.5f) * kTraceCell, z = -half + (cur / n + 0.5f) * kTraceCell;
                    bool inPlayable = InMap(x, z, 0f);
                    if (!flowsIn)
                    {
                        if (!inPlayable)
                        {
                            if (m_TrAcc[cur] < minBorderAcc) break;
                            flowsIn = true;
                            outCells = 1;
                            cells.Add(cur);
                            cur = m_WaterNetUp[cur];
                            continue;
                        }
                        if (Built(x, z)) break;
                        inMapCells++;
                    }
                    else
                    {
                        if (inPlayable || outCells >= 80) break;
                        outCells++;
                    }
                    cells.Add(cur);
                    cur = m_WaterNetUp[cur];
                }
                float inLen = inMapCells * kTraceCell;
                float needLen = flowsIn ? 1400f : 1600f;
                if (inLen < needLen) continue;

                float relief = 0f;
                if (!flowsIn)
                {
                    int sc = cells[cells.Count - 1];
                    int scDown = cells[Math.Max(0, cells.Count - 5)];
                    float sx = -half + (sc % n + 0.5f) * kTraceCell, sz = -half + (sc / n + 0.5f) * kTraceCell;
                    float dxDown = (-half + (scDown % n + 0.5f) * kTraceCell) - sx;
                    float dzDown = (-half + (scDown / n + 0.5f) * kTraceCell) - sz;
                    if (!CheckCreekSpring(sx, sz, dxDown, dzDown, m_WaterNetUp, half, reqRelief, reqUpRise, out relief))
                    {
                        continue;
                    }
                }
                cands.Add((mouth, cells, flowsIn, inLen, relief, m_TrAcc[mouth]));
            }

            // Prioritize true border-inflowing branch rivers first, then biggest watershed / longest valley.
            cands.Sort((a, b) =>
            {
                int cmp = b.flowsIn.CompareTo(a.flowsIn);
                if (cmp != 0) return cmp;
                return (b.acc * b.inMapLen).CompareTo(a.acc * a.inMapLen);
            });

            var at = new List<(float x, float z)>();
            float apart = many ? 1400f : 1900f;
            bool anyAdded = false;
            foreach (var cand in cands)
            {
                if (m_MajorBranchCount >= wantBranches) break;
                if (m_WaterNetUsed[cand.mouth]) continue;
                float mx = -half + (cand.mouth % n + 0.5f) * kTraceCell, mz = -half + (cand.mouth / n + 0.5f) * kTraceCell;
                bool ok = true;
                for (int i = 0; i < at.Count && ok; i++)
                {
                    ok = Dist(mx, mz, at[i].x, at[i].z) > apart;
                }
                if (!ok) continue;

                // Ensure this branch doesn't overlap an already-accepted branch upstream.
                bool overlaps = false;
                for (int k = 0; k < cand.cells.Count; k++)
                {
                    if (m_WaterNetUsed[cand.cells[k]]) { overlaps = true; break; }
                }
                if (overlaps) continue;

                Creek ck = MakeCreek(cand.cells, half, null, cand.flowsIn ? 1400f : 1600f, cand.flowsIn, reqRelief, reqUpRise, m_WaterNetUp, isMajorBranch: true);
                if (ck == null) continue;
                if (!cand.flowsIn && ck.SpringRelief <= 0f) ck.SpringRelief = cand.relief;
                ck.Cells = cand.cells;
                MarkCreekUsed(cand.cells, m_WaterNetUsed);
                m_Creeks.Add(ck);
                AddCreekToGrid(m_Creeks.Count - 1);
                at.Add((mx, mz));
                m_MajorBranchCount++;
                anyAdded = true;

                // Widen the trunk river downstream of the confluence so the merge reads as two real rivers joining!
                if (ck.JoinRvIndex >= 0 && ck.JoinRvIndex < m_RvCount)
                {
                    WidenTrunkBelowConfluence(ck.JoinRvIndex, ck.W[ck.N - 1]);
                }

                string origin = ck.FlowsIn
                    ? $"flowing in from outside ({ck.X[0]:F0},{ck.Z[0]:F0})"
                    : $"from canyon head ({ck.X[0]:F0},{ck.Z[0]:F0}) (450m relief {ck.SpringRelief:F0} m)";
                Log($"major branch river ({m_Creeks.Count}): {CreekLength(ck):F0} m {origin}, {ck.Surf[0]:F1} m down to ({ck.X[ck.N - 1]:F0},{ck.Z[ck.N - 1]:F0}), {ck.Surf[ck.N - 1]:F1} m; {2f * ck.W[0]:F0}-{2f * ck.W[ck.N - 1]:F0} m wide");
            }

            if (anyAdded)
            {
                // WidenTrunkBelowConfluence only mutates m_RvW (never m_RvX/Z/DX/DZ/Len2), so m_RvField is unchanged.
                // Skip BuildValleyField on terminal-lake rivers so TryTerminalLake's pre-truncation valley floor stays intact.
                if (!m_RvIntoLake)
                {
                    BuildValleyField();
                }
                m_Out.m_RiverLineHalfWidth = (float[])m_RvW.Clone();
                Log($"river network: {m_MajorBranchCount} pre-erosion major branch river(s) carved with confluence widening");
            }
            else
            {
                m_Creeks = null;
                m_CkGrid = null;
            }
        }

        private void WidenTrunkBelowConfluence(int kJoin, float branchHalfW)
        {
            float addW2 = 0.65f * branchHalfW * branchHalfW;
            float capW = Math.Max(m_P.m_RiverHalfWidth * 1.35f, 40f);
            float sJoin = m_RvS[kJoin];
            for (int k = kJoin; k < m_RvCount; k++)
            {
                float ramp = SmoothStep(sJoin - 80f, sJoin + 320f, m_RvS[k]);
                float target = MathF.Sqrt(m_RvW[k] * m_RvW[k] + addW2);
                float widened = Math.Min(capW, m_RvW[k] + (target - m_RvW[k]) * ramp);
                if (widened > m_RvW[k])
                {
                    m_RvW[k] = widened;
                }
            }
        }

        /// <summary>
        /// Stage-A Phase 2 (runs after BuildSlopesAndSediment): builds secondary valley-head/inflowing river
        /// tributaries, Order-3 side streams, lake-to-river/sea outflows (Real-Earth Yardstick: 18% of branches),
        /// and independent mountain-to-sea &amp; mountain-to-lake streams — all under one strict Real-Earth origin law.
        /// </summary>
        private void BuildWaterNetwork()
        {
            float streamScale = ClimateStreamScale();
            float density = m_Req.m_Streams * streamScale;
            if (m_Req.m_Tributaries == 0 || density <= 0f)
            {
                m_Creeks = null;
                m_CkGrid = null;
                m_Out.m_CreekInfos.Clear();
                return;
            }

            bool hasRiver = m_P.m_River && m_RvCount >= 2;
            if (!hasRiver)
            {
                if (!HasHighlandReliefForStreams())
                {
                    m_Creeks = null;
                    m_CkGrid = null;
                    m_Out.m_CreekInfos.Clear();
                    return;
                }
                EnsureWorldDrainage();
            }
            if (m_TrParent == null)
            {
                return;
            }

            EnsureWaterNetState();
            var rng = new Rng(m_Req.m_Seed ^ 0x7B1B07);
            int[] up = m_WaterNetUp;
            bool[] used = m_WaterNetUsed;
            List<Creek> creeks = m_Creeks;
            int rejected = 0;

            bool[] riverMask = hasRiver ? BuildRiverTraceMask() : null;
            int mains = 0, heads = 0, sides = 0, fromMouths = 0, headCand = -1, want = 0;
            float onMap = 0f;
            if (hasRiver)
            {
                BuildRiverTributaries(density, streamScale, riverMask, ref rng, up, used, creeks,
                    ref rejected, out mains, out heads, out sides, out fromMouths, out headCand, out want, out onMap);
            }

            // Grade narrow (< 68 m) un-adopted shoreline erosion slots BEFORE discovering preliminary lakes so lake
            // outflows and inflows see the exact final clean lake shapes (never bridging across a doomed gully slot).
            List<PrelimLake> prelimLakes = null;
            int[] lakeGrid = null;
            bool[] lakeMask14 = null;
            if (m_P.m_MaxLakes > 0)
            {
                GradeShorelineGulliesToLakes(out float[] cachedHy, out float[] cachedFilled, out bool[] cachedIsSea);
                prelimLakes = FindPreliminaryLakes(hasRiver, cachedHy, cachedFilled, cachedIsSea, out lakeGrid, out lakeMask14);
            }

            int lakeOutflows = density >= 0.3f ? PlaceLakeOutflows(density, hasRiver, riverMask, prelimLakes, lakeGrid, up, used, creeks, ref rejected) : 0;
            int coastal = PlaceCoastalCreeks(density, hasRiver, lakeGrid, ref rng, up, used, creeks, ref rejected);
            int lakeInflows = density >= 0.3f ? PlaceLakeCreeks(density, hasRiver, prelimLakes, lakeGrid, ref rng, up, used, creeks, ref rejected) : 0;

            if (creeks.Count == 0)
            {
                m_Creeks = null;
                m_CkGrid = null;
                m_Out.m_CreekInfos.Clear();
                Log($"water network: none fit ({fromMouths} river mouths; {rejected} rejected: {m_CkWhy[kWhyShort]} short, " +
                    $"{m_CkWhy[kWhyBlocked]} blocked, {m_CkWhy[kWhyFarFromLine]} far from line, {m_CkWhy[kWhyBackwater]} backwater, " +
                    $"{m_CkWhy[kWhyLittleFall]} too little fall, {m_CkWhy[kWhyTooDeep]} too deep a cut, {m_CkWhy[kWhyPerched]} perched/steep, {m_CkWhy[kWhyLowSpring]} no valley head within 450m)");
                return;
            }

            ExportCreekInfos(creeks);
            Log($"water network: {m_MajorBranchCount} major branches, {mains} tributaries" +
                (hasRiver ? $" (wanted {want} for {onMap / 1000f:F1} km of river)" : "") +
                $", {heads} head streams{(headCand >= 0 ? $" (of {headCand} candidates)" : "")}, {sides} side streams, " +
                $"{lakeOutflows} lake outflows, {coastal} coastal creeks, {lakeInflows} lake inflows (density {density:F1}; {rejected} rejected)");
            if (m_HeadStepMoved + m_HeadStepKept > 0)
            {
                Log($"creek head step: {m_HeadStepMoved} springs moved below a step, {m_HeadStepKept} kept (too short to move)");
            }
            if (m_CkSeaRefused + m_CkSeaDrained > 0)
            {
                Log($"creek sea avoidance: 0 creeks cut above the sea, {m_CkSeaRefused} refused" + (m_CkSeaDrained > 0 ? $", {m_CkSeaDrained} drained (dry lower stretch kept)" : ""));
            }
            ProtectCreekCorridors(lakeMask14);
        }

        /// <summary>
        /// Fast pre-check (~0.3 ms) on riverless maps so flat plains/atolls skip whole-world drainage while hilly or
        /// mountainous Coast/Fjords/Island/Archipelago/Lakes maps run it.
        /// </summary>
        private bool HasHighlandReliefForStreams()
        {
            if (m_P.m_HillAmp + m_P.m_MtnAmp >= 32f)
            {
                return true;
            }
            const int kS = 24;
            float step = 2f * kHalf / kS;
            float maxH = float.MinValue;
            for (int iz = 0; iz < kS; iz++)
            {
                float z = -kHalf + (iz + 0.5f) * step;
                for (int ix = 0; ix < kS; ix++)
                {
                    float h = Shape(-kHalf + (ix + 0.5f) * step, z, lod: true);
                    if (h > maxH) maxH = h;
                }
            }
            return maxH >= 32f;
        }

        /// <summary>
        /// Real-Earth Yardstick (17.8% of real branches, up to 18/map in fjords &amp; highlands): connects substantial
        /// natural lakes to the main river, a major branch river, or the sea via a carved spillway outlet stream.
        /// Starts submerged inside the lake so the stream has an unmistakable natural source!
        /// </summary>
        private int PlaceLakeOutflows(float density, bool hasRiver, bool[] riverMask, List<PrelimLake> lakes, int[] lakeGrid,
            int[] up, bool[] used, List<Creek> creeks, ref int rejected)
        {
            if (lakes == null || lakes.Count == 0 || lakeGrid == null)
            {
                return 0;
            }
            int n = kTraceRes;
            const int kPlayOff = 384;
            const int kPlayN = 256;
            float half = GenRequest.kWorldHalf;
            bool many = density >= 1.5f;
            int want = many ? 4 : density >= 0.85f ? 3 : 2;

            int LakeIdAtTrace(int traceCell)
            {
                int lx = (traceCell % n) - kPlayOff;
                int lz = (traceCell / n) - kPlayOff;
                if (lx < 0 || lz < 0 || lx >= kPlayN || lz >= kPlayN) return -1;
                return lakeGrid[lz * kPlayN + lx];
            }

            var at = new List<(float x, float z)>();
            foreach (Creek existing in creeks)
            {
                at.Add((existing.X[existing.N - 1], existing.Z[existing.N - 1]));
            }

            int placed = 0;
            float minOutflowArea = Math.Max(200_000f, m_P.m_MinLakeArea * 1.25f);
            float minOutflowDepth = Math.Max(4.0f, m_P.m_MinLakeDepth + 1.2f);
            for (int li = 0; li < lakes.Count && placed < want; li++)
            {
                PrelimLake lk = lakes[li];
                if (lk.Cells == null || lk.Cells.Count < 35 || lk.Area < minOutflowArea || lk.Surf - lk.MinH < minOutflowDepth) continue;

                // Gather candidate rim exits around this lake sorted lowest rim first, and pick the lowest rim cell
                // whose natural downstream drainage path actually reaches the river, sea, or a lower lake!
                var rimCands = new List<(float rimH, int rimCell, int insideCell)>();
                var rimSeen = new HashSet<int>();
                foreach (int lc in lk.Cells)
                {
                    int lx = lc % kPlayN, lz = lc / kPlayN;
                    int tc = (kPlayOff + lz) * n + (kPlayOff + lx);
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = lx + kDx[k], nz = lz + kDz[k];
                        if (nx < 2 || nz < 2 || nx >= kPlayN - 2 || nz >= kPlayN - 2) continue;
                        int nlc = nz * kPlayN + nx;
                        if (lakeGrid[nlc] == li) continue;
                        int ntc = (kPlayOff + nz) * n + (kPlayOff + nx);
                        if (used[ntc] || !rimSeen.Add(ntc)) continue;
                        int p = m_TrParent[ntc];
                        if (p < 0 || LakeIdAtTrace(p) == li) continue;
                        rimCands.Add((m_TrH[ntc], ntc, tc));
                    }
                }
                if (rimCands.Count == 0) continue;
                rimCands.Sort((a, b) => a.rimH.CompareTo(b.rimH));

                List<(float x, float z)> bestEntryPts = null;
                List<int> bestDown = null;
                bool hitRiver = false, hitSea = false, hitLake = false;
                int hitSeaCell = -1, hitLakeId = -1, hitLakeCell = -1;
                float playCell = 2f * kHalf / kPlayN;

                int maxTry = Math.Min(rimCands.Count, 24);
                for (int rci = 0; rci < maxTry; rci++)
                {
                    int rCell = rimCands[rci].rimCell;
                    int inCell = rimCands[rci].insideCell;
                    // Require the rim exit to connect continuously through submerged lake cells (following curved bays via
                    // 8-connected lakeGrid BFS) to >= 2.2 m deep water within ~280 m, rejecting shallow < 1.0 m marsh lobes.
                    int ilx0 = (inCell % n) - kPlayOff, ilz0 = (inCell / n) - kPlayOff;
                    if (ilx0 < 0 || ilz0 < 0 || ilx0 >= kPlayN || ilz0 >= kPlayN) continue;
                    int startPlay = ilz0 * kPlayN + ilx0;
                    float inCandX = -half + (inCell % n + 0.5f) * kTraceCell, inCandZ = -half + (inCell / n + 0.5f) * kTraceCell;
                    bool IsOpenLakeAnchor(float ax, float az)
                    {
                        if (CreekGround(ax, az) > lk.Surf - 2.2f) return false;
                        int openSides = 0;
                        const float kOff = 80f;
                        for (int dir4 = 0; dir4 < 4; dir4++)
                        {
                            float ox = ax + kDx[dir4] * kOff, oz = az + kDz[dir4] * kOff;
                            if (!InMap(ox, oz, 20f)) continue;
                            int olx = Clamp((int)((ox + kHalf) / playCell), 0, kPlayN - 1);
                            int olz = Clamp((int)((oz + kHalf) / playCell), 0, kPlayN - 1);
                            if (lakeGrid[olz * kPlayN + olx] == li && CreekGround(ox, oz) <= lk.Surf - 1.0f)
                            {
                                openSides++;
                            }
                        }
                        return openSides >= 3;
                    }

                    var entryPts = new List<(float x, float z)>();
                    bool deepConnected = false;
                    if (IsOpenLakeAnchor(inCandX, inCandZ))
                    {
                        deepConnected = true;
                        entryPts.Add((inCandX, inCandZ));
                    }
                    else if (CreekGround(inCandX, inCandZ) <= lk.Surf + 0.1f)
                    {
                        var bfsPrev = new Dictionary<int, int> { [startPlay] = -1 };
                        var bfsDist = new Dictionary<int, int> { [startPlay] = 0 };
                        var bfsQ = new Queue<int>();
                        bfsQ.Enqueue(startPlay);
                        int foundDeep = -1;
                        while (bfsQ.Count > 0)
                        {
                            int curP = bfsQ.Dequeue();
                            int dP = bfsDist[curP];
                            int cpx = curP % kPlayN, cpz = curP / kPlayN;
                            float wxP = -kHalf + (cpx + 0.5f) * playCell, wzP = -kHalf + (cpz + 0.5f) * playCell;
                            if (dP > 0 && IsOpenLakeAnchor(wxP, wzP))
                            {
                                foundDeep = curP;
                                break;
                            }
                            if (dP >= 8) continue;
                            for (int dir = 0; dir < 8; dir++)
                            {
                                int npx = cpx + kDx[dir], npz = cpz + kDz[dir];
                                if (npx < 0 || npz < 0 || npx >= kPlayN || npz >= kPlayN) continue;
                                int nbP = npz * kPlayN + npx;
                                if (lakeGrid[nbP] != li || bfsPrev.ContainsKey(nbP)) continue;
                                float nwx = -kHalf + (npx + 0.5f) * playCell, nwz = -kHalf + (npz + 0.5f) * playCell;
                                float midX = 0.5f * (wxP + nwx), midZ = 0.5f * (wzP + nwz);
                                if (CreekGround(midX, midZ) > lk.Surf - 0.85f || CreekGround(nwx, nwz) > lk.Surf - 0.85f) continue;
                                bfsPrev[nbP] = curP;
                                bfsDist[nbP] = dP + 1;
                                bfsQ.Enqueue(nbP);
                            }
                        }
                        if (foundDeep >= 0)
                        {
                            deepConnected = true;
                            int walk = foundDeep;
                            while (walk >= 0)
                            {
                                float wxW = -kHalf + (walk % kPlayN + 0.5f) * playCell;
                                float wzW = -kHalf + (walk / kPlayN + 0.5f) * playCell;
                                entryPts.Add((wxW, wzW));
                                walk = bfsPrev[walk];
                            }
                        }
                    }
                    if (!deepConnected) continue;

                    var downCells = new List<int> { rCell };
                    int cur = m_TrParent[rCell];
                    bool hr = false, hs = false, hl = false, aborted = false;
                    int hsc = -1, hlid = -1, hlc = -1;
                    int steps = 0;
                    while (cur >= 0 && steps < 130)
                    {
                        float wx = -half + (cur % n + 0.5f) * kTraceCell, wz = -half + (cur / n + 0.5f) * kTraceCell;
                        if (!InMap(wx, wz, 120f) || Built(wx, wz))
                        {
                            aborted = true;
                            break;
                        }
                        if (riverMask != null && riverMask[cur])
                        {
                            hr = true;
                            break;
                        }
                        if (m_TrIsSea != null && m_TrIsSea[cur])
                        {
                            hs = true;
                            hsc = cur;
                            break;
                        }
                        int otherLake = LakeIdAtTrace(cur);
                        if (otherLake == li || used[cur])
                        {
                            aborted = true;
                            break;
                        }
                        if (otherLake >= 0)
                        {
                            if (lakes[otherLake].Surf <= lk.Surf - 3.5f)
                            {
                                hl = true;
                                hlid = otherLake;
                                hlc = cur;
                            }
                            else
                            {
                                aborted = true;
                            }
                            break;
                        }
                        downCells.Add(cur);
                        cur = m_TrParent[cur];
                        steps++;
                    }
                    if (aborted || (!hr && !hs && !hl)) continue;
                    float rLen = downCells.Count * kTraceCell;
                    if (rLen < 300f || rLen > 6500f) continue;
                    bestEntryPts = entryPts;
                    bestDown = downCells;
                    hitRiver = hr; hitSea = hs; hitLake = hl;
                    hitSeaCell = hsc; hitLakeId = hlid; hitLakeCell = hlc;
                    break;
                }
                if (bestDown == null) continue;
                List<int> downCellsFinal = bestDown;

                // Build polyline starting submerged in >= 2.2 m deep water inside the lake -> inside shore -> rim -> downstream to mouth.
                float startX = bestEntryPts[0].x, startZ = bestEntryPts[0].z;
                var xs = new List<float>(downCellsFinal.Count + bestEntryPts.Count + 2);
                var zs = new List<float>(downCellsFinal.Count + bestEntryPts.Count + 2);
                foreach (var pt in bestEntryPts)
                {
                    if (xs.Count == 0 || Dist(xs[xs.Count - 1], zs[zs.Count - 1], pt.x, pt.z) > 18f)
                    {
                        xs.Add(pt.x);
                        zs.Add(pt.z);
                    }
                }
                for (int k = 0; k < downCellsFinal.Count; k++)
                {
                    xs.Add(-half + (downCellsFinal[k] % n + 0.5f) * kTraceCell);
                    zs.Add(-half + (downCellsFinal[k] / n + 0.5f) * kTraceCell);
                }

                float mx = xs[xs.Count - 1], mz = zs[zs.Count - 1];
                bool spaced = true;
                for (int i = 0; i < at.Count && spaced; i++)
                {
                    spaced = Dist(mx, mz, at[i].x, at[i].z) > 700f;
                }
                if (!spaced) continue;

                float jx = 0f, jz = 0f, jw = 22f, targetSurf = 0f, ptx = 0f, ptz = 0f;
                WaterTerminus terminus;
                if (hitRiver)
                {
                    terminus = WaterTerminus.Channel;
                    int bi = 0;
                    float bestD = float.MaxValue;
                    for (int i = 0; i < m_RvCount; i++)
                    {
                        float d = Dist(m_RvX[i], m_RvZ[i], mx, mz);
                        if (d < bestD) { bestD = d; bi = i; }
                    }
                    if (bestD > 400f) continue;
                    int kApp = Math.Max(0, xs.Count - 4);
                    float appX = xs[kApp], appZ = zs[kApp];
                    float shift = Clamp(0.85f * bestD + 1.1f * m_RvW[bi], 80f, 220f);
                    float baseS = m_RvS[bi];
                    int bj = bi;
                    while (bj + 1 < m_RvCount && m_RvS[bj + 1] - baseS < shift && InMap(m_RvX[bj + 1], m_RvZ[bj + 1], 180f)) bj++;
                    while (bj + 1 < m_RvCount && m_RvS[bj + 1] - baseS < 320f && InMap(m_RvX[bj + 1], m_RvZ[bj + 1], 180f))
                    {
                        int ti0 = Math.Max(0, bj - 2), ti1 = Math.Min(m_RvCount - 1, bj + 2);
                        float tx = m_RvX[ti1] - m_RvX[ti0], tz = m_RvZ[ti1] - m_RvZ[ti0];
                        float tl = MathF.Sqrt(tx * tx + tz * tz);
                        float dx = m_RvX[bj] - appX, dz = m_RvZ[bj] - appZ;
                        float dl = MathF.Sqrt(dx * dx + dz * dz);
                        if (tl > 1e-3f && dl > 20f && (dx * tx + dz * tz) / (dl * tl) >= 0.45f) break;
                        bj++;
                    }
                    jx = m_RvX[bj];
                    jz = m_RvZ[bj];
                    jw = m_RvW[bj];
                    targetSurf = Math.Max(m_RvSurf[bj], 0f);
                    int i0 = Math.Max(0, bj - 2), i1 = Math.Min(m_RvCount - 1, bj + 2);
                    ptx = m_RvX[i1] - m_RvX[i0];
                    ptz = m_RvZ[i1] - m_RvZ[i0];
                    float ptl = MathF.Sqrt(ptx * ptx + ptz * ptz);
                    if (ptl > 1e-3f) { ptx /= ptl; ptz /= ptl; }
                    if (lk.Surf < targetSurf + 3.5f) continue;
                }
                else if (hitSea)
                {
                    terminus = WaterTerminus.Sea;
                    targetSurf = 0f;
                    if (lk.Surf < 3.5f) continue;
                    float sxSea = -half + (hitSeaCell % n + 0.5f) * kTraceCell, szSea = -half + (hitSeaCell / n + 0.5f) * kTraceCell;
                    if (!ExtendRayToWater(mx, mz, sxSea - mx, szSea - mz,
                        (tx, tz, gh) => gh < -0.8f && m_TrIsSea[TraceCell(tz, half) * n + TraceCell(tx, half)],
                        deepThresh: -2.5f, out jx, out jz))
                    {
                        continue;
                    }
                }
                else
                {
                    terminus = WaterTerminus.Lake;
                    PrelimLake dstLk = lakes[hitLakeId];
                    targetSurf = dstLk.Surf;
                    jw = 20f;
                    float lx0 = hitLakeCell >= 0 ? -half + (hitLakeCell % n + 0.5f) * kTraceCell : dstLk.DeepX;
                    float lz0 = hitLakeCell >= 0 ? -half + (hitLakeCell / n + 0.5f) * kTraceCell : dstLk.DeepZ;
                    float eX = lx0 - mx, eZ = lz0 - mz;
                    float eL = MathF.Sqrt(eX * eX + eZ * eZ);
                    float dX = dstLk.DeepX - lx0, dZ = dstLk.DeepZ - lz0;
                    float dL = MathF.Sqrt(dX * dX + dZ * dZ);
                    float dir1X = (eL > 1e-3f ? 0.65f * eX / eL : 0f) + (dL > 1e-3f ? 0.35f * dX / dL : 0f);
                    float dir1Z = (eL > 1e-3f ? 0.65f * eZ / eL : 0f) + (dL > 1e-3f ? 0.35f * dZ / dL : 0f);
                    float dir2X = dstLk.DeepX - mx, dir2Z = dstLk.DeepZ - mz;

                    bool IsDstLake(float tx, float tz, float gh)
                    {
                        int lx = Clamp((int)((tx + kHalf) / (2f * kHalf / kPlayN)), 0, kPlayN - 1);
                        int lz = Clamp((int)((tz + kHalf) / (2f * kHalf / kPlayN)), 0, kPlayN - 1);
                        return lakeGrid[lz * kPlayN + lx] == hitLakeId && gh < targetSurf - 1.5f;
                    }

                    if (!ExtendRayToWater(mx, mz, dir1X, dir1Z, IsDstLake, targetSurf - 2.5f, out jx, out jz)
                        && !ExtendRayToWater(mx, mz, dir2X, dir2Z, IsDstLake, targetSurf - 2.5f, out jx, out jz))
                    {
                        continue;
                    }
                }

                float rimX = -half + (downCellsFinal[0] % n + 0.5f) * kTraceCell;
                float rimZ = -half + (downCellsFinal[0] / n + 0.5f) * kTraceCell;
                xs.Add(jx);
                zs.Add(jz);
                Simplify(xs, zs, 35f);
                for (int pass = 0; pass < 3; pass++) Chaikin(xs, zs);
                SnapToValleyFloor(xs, zs);
                PruneChannelLoopsAndSpurs(xs, zs, 85f, 130f, 25f);
                LimitBends(xs, zs, 100f);
                xs[0] = startX; zs[0] = startZ;
                if (terminus == WaterTerminus.Channel)
                {
                    CurveConfluenceDownstream(xs, zs, jx, jz, ptx, ptz);
                }
                else
                {
                    xs[xs.Count - 1] = jx; zs[zs.Count - 1] = jz;
                }

                // Resample every kCreekStep (25 m).
                var px = new List<float> { xs[0] };
                var pz = new List<float> { zs[0] };
                float carry = 0f;
                for (int i = 0; i + 1 < xs.Count; i++)
                {
                    float len = Dist(xs[i], zs[i], xs[i + 1], zs[i + 1]);
                    float t = kCreekStep - carry;
                    while (t <= len)
                    {
                        px.Add(xs[i] + (xs[i + 1] - xs[i]) * t / len);
                        pz.Add(zs[i] + (zs[i + 1] - zs[i]) * t / len);
                        t += kCreekStep;
                    }
                    carry = len - (t - kCreekStep);
                }
                px.Add(xs[xs.Count - 1]);
                pz.Add(zs[zs.Count - 1]);

                // Exact arc-length along the resampled course to the lake rim vertex so curved deep bays never truncate sRim.
                float rimArcS = 0f, bestRimD2 = float.MaxValue, accS = 0f;
                for (int k = 0; k < px.Count; k++)
                {
                    if (k > 0) accS += Dist(px[k - 1], pz[k - 1], px[k], pz[k]);
                    float dxR = px[k] - rimX, dzR = pz[k] - rimZ;
                    float d2 = dxR * dxR + dzR * dzR;
                    if (d2 < bestRimD2)
                    {
                        bestRimD2 = d2;
                        rimArcS = accS;
                    }
                }

                var cellsMouthFirst = new List<int>(downCellsFinal);
                cellsMouthFirst.Reverse();

                Creek ck = FitCourse(px, pz, targetSurf, jx, jz, jw, cellsMouthFirst, half, 350f,
                    flowsIn: false, reqRelief: 0f, reqUpRise: 0f, up, terminus,
                    isMajorBranch: false, fromLake: true, lakeStartSurf: lk.Surf, minRimS: rimArcS);
                if (ck == null)
                {
                    rejected++;
                    continue;
                }
                ck.ParentX = jx; ck.ParentZ = jz;
                ck.ParentTx = ptx; ck.ParentTz = ptz;
                ck.ParentSurf = targetSurf; ck.ParentW = jw;
                ck.IsSideStream = false;
                ck.FlowsIn = false;
                ck.FromLake = true;
                ck.Terminus = terminus;
                ck.Cells = cellsMouthFirst;
                MarkCreekUsed(cellsMouthFirst, used);
                creeks.Add(ck);
                AddCreekToGrid(creeks.Count - 1);
                at.Add((mx, mz));
                placed++;
                string destName = terminus == WaterTerminus.Sea ? "sea" : terminus == WaterTerminus.Lake ? "lower lake" : "river";
                Log($"lake outflow ({creeks.Count}): {CreekLength(ck):F0} m from lake ({lk.Surf:F1} m) at ({ck.X[0]:F0},{ck.Z[0]:F0}) down to {destName} at ({ck.X[ck.N - 1]:F0},{ck.Z[ck.N - 1]:F0}), {targetSurf:F1} m; {2f * ck.W[0]:F0}-{2f * ck.W[ck.N - 1]:F0} m wide");
            }
            return placed;
        }

        /// <summary>
        /// Walks a ray from (mx, mz) along (dirX, dirZ) until >= 75 m consecutive submerged steps satisfy isWater.
        /// Only updates (jx, jz) on valid water steps and breaks immediately on exit once found so dry-land shoals
        /// or far shores can never become the creek mouth.
        /// </summary>
        private bool ExtendRayToWater(float mx, float mz, float dirX, float dirZ,
            Func<float, float, float, bool> isWater, float deepThresh, out float jx, out float jz)
        {
            jx = mx; jz = mz;
            float dirL = MathF.Sqrt(dirX * dirX + dirZ * dirZ);
            if (dirL < 1e-3f) return false;
            dirX /= dirL; dirZ /= dirL;
            bool found = false;
            float extra = 0f;
            for (float st = 25f; st <= 350f; st += 25f)
            {
                float tx = mx + dirX * st, tz = mz + dirZ * st;
                if (!InMap(tx, tz, 40f)) break;
                float gh = CreekGround(tx, tz);
                if (isWater(tx, tz, gh))
                {
                    jx = tx; jz = tz;
                    extra += 25f;
                    if (extra >= 75f)
                    {
                        found = true;
                        if (gh < deepThresh || extra >= 125f) break;
                    }
                }
                else
                {
                    if (found) break;
                    extra = 0f;
                }
            }
            return found;
        }

        /// <summary>
        /// Independent mountain-to-sea creeks draining directly into the ocean/fjords, obeying the exact same Real-Earth
        /// border-inflow or 450 m steep-valley-head origin law and >= 900 m minimum length.
        /// </summary>
        private int PlaceCoastalCreeks(float density, bool hasRiver, int[] lakeGrid, ref Rng rng, int[] up, bool[] used, List<Creek> creeks, ref int rejected)
        {
            if (m_TrIsSea == null)
            {
                return 0;
            }
            int n = kTraceRes;
            const int kPlayOff = 384;
            const int kPlayN = 256;
            int LakeIdAtTrace(int traceCell)
            {
                if (lakeGrid == null) return -1;
                int lx = (traceCell % n) - kPlayOff;
                int lz = (traceCell / n) - kPlayOff;
                if (lx < 0 || lz < 0 || lx >= kPlayN || lz >= kPlayN) return -1;
                return lakeGrid[lz * kPlayN + lx];
            }
            float half = GenRequest.kWorldHalf;
            bool many = density >= 1.5f;

            bool anySea = false;
            var mouths = new List<int>();
            for (int lz = 4; lz < kPlayN - 4; lz++)
            {
                int cz = kPlayOff + lz;
                for (int lx = 4; lx < kPlayN - 4; lx++)
                {
                    int cx = kPlayOff + lx;
                    int c = cz * n + cx;
                    if (m_TrIsSea[c])
                    {
                        anySea = true;
                        continue;
                    }
                    int p = m_TrParent[c];
                    if (p < 0 || !m_TrIsSea[p] || used[c] || m_TrAcc[c] < 14)
                    {
                        continue;
                    }
                    float mx = -half + (cx + 0.5f) * kTraceCell, mz = -half + (cz + 0.5f) * kTraceCell;
                    if (!InMap(mx, mz, 220f))
                    {
                        continue;
                    }
                    if (hasRiver)
                    {
                        RiverSample rv = SampleRiver(mx, mz);
                        if (rv.m_Has && rv.m_D < rv.m_W + 1100f)
                        {
                            continue;
                        }
                    }
                    mouths.Add(c);
                }
            }
            if (!anySea || mouths.Count == 0)
            {
                return 0;
            }

            int want;
            if (!hasRiver)
            {
                want = many ? 4 + rng.Next(2) : density >= 0.85f ? 2 + rng.Next(2) : 1 + rng.Next(2);
            }
            else
            {
                want = many ? 2 : density >= 0.85f ? 1 : 0;
            }
            if (want <= 0)
            {
                return 0;
            }

            mouths.Sort((a, b) => m_TrAcc[b].CompareTo(m_TrAcc[a]));
            float reqRelief = many ? 26f : 30f;
            float reqUpRise = many ? 17f : 20f;
            int minBorderAcc = 6;
            float apart = many ? 1100f : 1500f;
            float minLen = many ? 800f : 950f;
            int minAcc = 3;

            var at = new List<(float x, float z)>();
            foreach (Creek existing in creeks)
            {
                at.Add((existing.X[existing.N - 1], existing.Z[existing.N - 1]));
            }

            int placed = 0;
            foreach (int mouth in mouths)
            {
                if (placed >= want) break;
                if (used[mouth]) continue;
                float mx = -half + (mouth % n + 0.5f) * kTraceCell, mz = -half + (mouth / n + 0.5f) * kTraceCell;
                bool ok = true;
                for (int i = 0; i < at.Count && ok; i++)
                {
                    ok = Dist(mx, mz, at[i].x, at[i].z) > apart;
                }
                if (!ok) continue;

                var cells = new List<int>();
                int cur = mouth;
                int inMapCells = 0, outCells = 0;
                bool flowsIn = false;
                while (cur >= 0 && m_TrAcc[cur] >= minAcc && !used[cur] && !m_TrIsSea[cur] && LakeIdAtTrace(cur) < 0)
                {
                    float x = -half + (cur % n + 0.5f) * kTraceCell, z = -half + (cur / n + 0.5f) * kTraceCell;
                    bool inPlayable = InMap(x, z, 0f);
                    if (!flowsIn)
                    {
                        if (!inPlayable)
                        {
                            if (m_TrAcc[cur] < minBorderAcc) break;
                            flowsIn = true;
                            outCells = 1;
                            cells.Add(cur);
                            cur = up[cur];
                            continue;
                        }
                        if (Built(x, z)) break;
                        if (hasRiver)
                        {
                            RiverSample rv = SampleRiver(x, z);
                            if (rv.m_Has && rv.m_D < rv.m_W + 350f) break;
                        }
                        inMapCells++;
                    }
                    else
                    {
                        if (inPlayable || outCells >= 80) break;
                        outCells++;
                    }
                    cells.Add(cur);
                    cur = up[cur];
                }
                bool endedEarly = !flowsIn && cur >= 0 && m_TrAcc[cur] >= minAcc;
                if (cells.Count > 3 && endedEarly)
                {
                    cells.RemoveRange(cells.Count - 3, 3);
                    inMapCells = Math.Max(0, inMapCells - 3);
                }
                if (inMapCells * kTraceCell < minLen)
                {
                    rejected++;
                    m_CkWhy[kWhyShort]++;
                    continue;
                }

                float springRelief = 0f;
                if (!flowsIn)
                {
                    int sc = cells[cells.Count - 1];
                    int scDown = cells[Math.Max(0, cells.Count - 5)];
                    float sx = -half + (sc % n + 0.5f) * kTraceCell, sz = -half + (sc / n + 0.5f) * kTraceCell;
                    float dxDown = (-half + (scDown % n + 0.5f) * kTraceCell) - sx;
                    float dzDown = (-half + (scDown / n + 0.5f) * kTraceCell) - sz;
                    if (!CheckCreekSpring(sx, sz, dxDown, dzDown, up, half, reqRelief, reqUpRise, out springRelief))
                    {
                        rejected++;
                        m_CkWhy[kWhyLowSpring]++;
                        continue;
                    }
                }

                int seaCell = m_TrParent[mouth];
                float sxSea = -half + (seaCell % n + 0.5f) * kTraceCell, szSea = -half + (seaCell / n + 0.5f) * kTraceCell;
                if (!ExtendRayToWater(mx, mz, sxSea - mx, szSea - mz,
                    (tx, tz, gh) => gh < -0.8f && m_TrIsSea[TraceCell(tz, half) * n + TraceCell(tx, half)],
                    deepThresh: -2.5f, out float jx, out float jz))
                {
                    rejected++; m_CkWhy[kWhyFarFromLine]++; continue;
                }

                Creek ck = MakeIndependentCreek(cells, half, jx, jz, targetSurf: 0f, mouthW: 24f, minLen, flowsIn, reqRelief, reqUpRise, up, WaterTerminus.Sea);
                if (ck == null) { rejected++; continue; }
                if (!flowsIn && ck.SpringRelief <= 0f) ck.SpringRelief = springRelief;
                ck.Cells = cells;
                MarkCreekUsed(cells, used);
                creeks.Add(ck);
                AddCreekToGrid(creeks.Count - 1);
                at.Add((mx, mz));
                placed++;
                string origin = ck.FlowsIn
                    ? $"flowing in from outside ({ck.X[0]:F0},{ck.Z[0]:F0})"
                    : $"from canyon head ({ck.X[0]:F0},{ck.Z[0]:F0}) (450m relief {ck.SpringRelief:F0} m)";
                Log($"coastal creek ({creeks.Count}): {CreekLength(ck):F0} m {origin}, {ck.Surf[0]:F1} m down to sea at ({ck.X[ck.N - 1]:F0},{ck.Z[ck.N - 1]:F0}); {2f * ck.W[0]:F0}-{2f * ck.W[ck.N - 1]:F0} m wide");
            }
            return placed;
        }

        /// <summary>
        /// Independent mountain-to-lake inflow creeks draining highland canyons or off-map watersheds into natural lakes.
        /// </summary>
        private int PlaceLakeCreeks(float density, bool hasRiver, List<PrelimLake> lakes, int[] lakeGrid,
            ref Rng rng, int[] up, bool[] used, List<Creek> creeks, ref int rejected)
        {
            if (lakes == null || lakes.Count == 0 || lakeGrid == null || density < 0.4f)
            {
                return 0;
            }
            bool many = density >= 1.5f;
            int want;
            if (!hasRiver)
            {
                want = many ? 3 + rng.Next(2) : density >= 0.85f ? 2 + rng.Next(2) : 1;
            }
            else
            {
                want = many ? 2 : density >= 0.85f ? 1 : 0;
            }
            if (want <= 0) return 0;

            int n = kTraceRes;
            const int kPlayOff = 384;
            const int kPlayN = 256;
            float half = GenRequest.kWorldHalf;

            int LakeIdAtTrace(int traceCell)
            {
                int lx = (traceCell % n) - kPlayOff;
                int lz = (traceCell / n) - kPlayOff;
                if (lx < 0 || lz < 0 || lx >= kPlayN || lz >= kPlayN) return -1;
                return lakeGrid[lz * kPlayN + lx];
            }

            var mouths = new List<(int cell, int lakeIdx)>();
            for (int lz = 4; lz < kPlayN - 4; lz++)
            {
                int cz = kPlayOff + lz;
                for (int lx = 4; lx < kPlayN - 4; lx++)
                {
                    int cx = kPlayOff + lx;
                    int c = cz * n + cx;
                    if (lakeGrid[lz * kPlayN + lx] >= 0 || used[c] || (m_TrIsSea != null && m_TrIsSea[c]) || m_TrAcc[c] < 14) continue;
                    int p = m_TrParent[c];
                    if (p < 0) continue;
                    int lid = LakeIdAtTrace(p);
                    if (lid < 0) continue;
                    float mx = -half + (cx + 0.5f) * kTraceCell, mz = -half + (cz + 0.5f) * kTraceCell;
                    if (!InMap(mx, mz, 220f)) continue;
                    if (hasRiver)
                    {
                        RiverSample rv = SampleRiver(mx, mz);
                        if (rv.m_Has && rv.m_D < rv.m_W + 900f) continue;
                    }
                    mouths.Add((c, lid));
                }
            }
            if (mouths.Count == 0) return 0;

            mouths.Sort((a, b) => m_TrAcc[b.cell].CompareTo(m_TrAcc[a.cell]));
            float reqRelief = many ? 26f : 30f;
            float reqUpRise = many ? 17f : 20f;
            int minBorderAcc = 6;
            float apart = many ? 1000f : 1400f;
            float minLen = many ? 800f : 950f;
            int minAcc = 3;

            var at = new List<(float x, float z)>();
            foreach (Creek existing in creeks)
            {
                at.Add((existing.X[existing.N - 1], existing.Z[existing.N - 1]));
            }
            var perLake = new int[lakes.Count];
            int maxPerLake = many ? 2 : 1;

            int placed = 0;
            foreach (var cand in mouths)
            {
                if (placed >= want) break;
                if (perLake[cand.lakeIdx] >= maxPerLake || used[cand.cell]) continue;
                int mouth = cand.cell;
                PrelimLake lk = lakes[cand.lakeIdx];
                float mx = -half + (mouth % n + 0.5f) * kTraceCell, mz = -half + (mouth / n + 0.5f) * kTraceCell;
                bool ok = true;
                for (int i = 0; i < at.Count && ok; i++)
                {
                    ok = Dist(mx, mz, at[i].x, at[i].z) > apart;
                }
                if (!ok) continue;

                var cells = new List<int>();
                int cur = mouth;
                int inMapCells = 0, outCells = 0;
                bool flowsIn = false;
                while (cur >= 0 && m_TrAcc[cur] >= minAcc && !used[cur] && (m_TrIsSea == null || !m_TrIsSea[cur]) && LakeIdAtTrace(cur) < 0)
                {
                    float x = -half + (cur % n + 0.5f) * kTraceCell, z = -half + (cur / n + 0.5f) * kTraceCell;
                    bool inPlayable = InMap(x, z, 0f);
                    if (!flowsIn)
                    {
                        if (!inPlayable)
                        {
                            if (m_TrAcc[cur] < minBorderAcc) break;
                            flowsIn = true;
                            outCells = 1;
                            cells.Add(cur);
                            cur = up[cur];
                            continue;
                        }
                        if (Built(x, z)) break;
                        if (hasRiver)
                        {
                            RiverSample rv = SampleRiver(x, z);
                            if (rv.m_Has && rv.m_D < rv.m_W + 350f) break;
                        }
                        inMapCells++;
                    }
                    else
                    {
                        if (inPlayable || outCells >= 80) break;
                        outCells++;
                    }
                    cells.Add(cur);
                    cur = up[cur];
                }
                bool endedEarly = !flowsIn && cur >= 0 && m_TrAcc[cur] >= minAcc;
                if (cells.Count > 3 && endedEarly)
                {
                    cells.RemoveRange(cells.Count - 3, 3);
                    inMapCells = Math.Max(0, inMapCells - 3);
                }
                if (inMapCells * kTraceCell < minLen)
                {
                    rejected++;
                    m_CkWhy[kWhyShort]++;
                    continue;
                }

                float springRelief = 0f;
                if (!flowsIn)
                {
                    int sc = cells[cells.Count - 1];
                    int scDown = cells[Math.Max(0, cells.Count - 5)];
                    float sx = -half + (sc % n + 0.5f) * kTraceCell, sz = -half + (sc / n + 0.5f) * kTraceCell;
                    float dxDown = (-half + (scDown % n + 0.5f) * kTraceCell) - sx;
                    float dzDown = (-half + (scDown / n + 0.5f) * kTraceCell) - sz;
                    if (!CheckCreekSpring(sx, sz, dxDown, dzDown, up, half, reqRelief, reqUpRise, out springRelief))
                    {
                        rejected++;
                        m_CkWhy[kWhyLowSpring]++;
                        continue;
                    }
                }

                int lkCell = m_TrParent[mouth];
                float lx0 = -half + (lkCell % n + 0.5f) * kTraceCell, lz0 = -half + (lkCell / n + 0.5f) * kTraceCell;
                float dirX = (lk.DeepX - lx0) * 0.35f + (lx0 - mx) * 0.65f;
                float dirZ = (lk.DeepZ - lz0) * 0.35f + (lz0 - mz) * 0.65f;
                if (dirX * dirX + dirZ * dirZ < 1e-6f)
                {
                    dirX = lx0 - mx; dirZ = lz0 - mz;
                }
                bool IsTargetLake(float tx, float tz, float gh)
                {
                    int lx = Clamp((int)((tx + kHalf) / (2f * kHalf / kPlayN)), 0, kPlayN - 1);
                    int lz = Clamp((int)((tz + kHalf) / (2f * kHalf / kPlayN)), 0, kPlayN - 1);
                    return lakeGrid[lz * kPlayN + lx] == cand.lakeIdx && gh < lk.Surf - 1.5f;
                }
                if (!ExtendRayToWater(mx, mz, dirX, dirZ, IsTargetLake, lk.Surf - 2.5f, out float jx, out float jz))
                {
                    rejected++; m_CkWhy[kWhyFarFromLine]++; continue;
                }

                Creek ck = MakeIndependentCreek(cells, half, jx, jz, targetSurf: lk.Surf, mouthW: 20f, minLen, flowsIn, reqRelief, reqUpRise, up, WaterTerminus.Lake);
                if (ck == null) { rejected++; continue; }
                if (!flowsIn && ck.SpringRelief <= 0f) ck.SpringRelief = springRelief;
                ck.Cells = cells;
                MarkCreekUsed(cells, used);
                creeks.Add(ck);
                AddCreekToGrid(creeks.Count - 1);
                at.Add((mx, mz));
                perLake[cand.lakeIdx]++;
                placed++;
                string origin = ck.FlowsIn
                    ? $"flowing in from outside ({ck.X[0]:F0},{ck.Z[0]:F0})"
                    : $"from canyon head ({ck.X[0]:F0},{ck.Z[0]:F0}) (450m relief {ck.SpringRelief:F0} m)";
                Log($"lake inflow ({creeks.Count}): {CreekLength(ck):F0} m {origin}, {ck.Surf[0]:F1} m down to lake ({lk.Surf:F1} m) at ({ck.X[ck.N - 1]:F0},{ck.Z[ck.N - 1]:F0}); {2f * ck.W[0]:F0}-{2f * ck.W[ck.N - 1]:F0} m wide");
            }
            return placed;
        }

        /// <summary>
        /// Exact 1024×1024 (14 m, matching RunHydrology) priority flood on Stage-A eroded terrain to discover
        /// substantial natural lake basins (>= 20 ha, >= 4.0 m deep, >= 4.5 m above sea) for lake outflows and inflows,
        /// projected onto the 256×256 (56 m) trace-aligned lakeGrid.
        /// </summary>
        private List<PrelimLake> FindPreliminaryLakes(bool hasRiver, float[] cachedHy, float[] cachedFilled, bool[] cachedIsSea,
            out int[] lakeGrid, out bool[] lakeMask14)
        {
            const int kN = 256;
            const int kH = kCtrlRes; // 1024 (14 m)
            const float kHCell = kCtrlCell;
            const float kHCellArea = kHCell * kHCell;
            lakeMask14 = new bool[kH * kH];
            float[] hy, filled;
            bool[] isSea;
            var q = new Queue<int>();
            if (cachedHy != null && cachedFilled != null && cachedIsSea != null)
            {
                hy = cachedHy;
                filled = cachedFilled;
                isSea = cachedIsSea;
            }
            else
            {
                hy = new float[kH * kH];
                if (m_EroBaseG != null)
                {
                    int eN = kEroRes;
                    Parallel.For(0, kH, cz =>
                    {
                        int erow = (cz + kEroPad) * eN + kEroPad;
                        int prow = cz * kH;
                        for (int cx = 0; cx < kH; cx++)
                        {
                            int ei = erow + cx;
                            hy[prow + cx] = m_EroBaseG[ei]
                                + (m_Sediment != null ? m_Sediment[ei] : 0f)
                                - (m_Erosion != null ? m_Erosion[ei] : 0f);
                        }
                    });
                }
                else
                {
                    const float cCell = 2f * kHalf / kN;
                    Parallel.For(0, kN, iz =>
                    {
                        float z = -kHalf + (iz + 0.5f) * cCell;
                        for (int ix = 0; ix < kN; ix++)
                        {
                            float hv = NaturalCarvedHeight(-kHalf + (ix + 0.5f) * cCell, z);
                            for (int dz = 0; dz < 4; dz++)
                            {
                                int row = (iz * 4 + dz) * kH + ix * 4;
                                hy[row] = hy[row + 1] = hy[row + 2] = hy[row + 3] = hv;
                            }
                        }
                    });
                }

                filled = new float[kH * kH];
                var done = new bool[kH * kH];
                isSea = new bool[kH * kH];
                void TrySea(int x, int z)
                {
                    int i = z * kH + x;
                    if (!isSea[i] && hy[i] < 0f)
                    {
                        isSea[i] = true;
                        q.Enqueue(i);
                    }
                }
                for (int i = 0; i < kH; i++)
                {
                    TrySea(i, 0); TrySea(i, kH - 1); TrySea(0, i); TrySea(kH - 1, i);
                }
                while (q.Count > 0)
                {
                    int c = q.Dequeue();
                    int cx = c % kH, cz = c / kH;
                    if (cx > 0) TrySea(cx - 1, cz);
                    if (cx < kH - 1) TrySea(cx + 1, cz);
                    if (cz > 0) TrySea(cx, cz - 1);
                    if (cz < kH - 1) TrySea(cx, cz + 1);
                }
                for (int i = 0; i < kH * kH; i++)
                {
                    int x = i % kH, z = i / kH;
                    if (isSea[i])
                    {
                        filled[i] = 0f;
                        done[i] = true;
                    }
                    else if (x == 0 || z == 0 || x == kH - 1 || z == kH - 1)
                    {
                        filled[i] = hy[i];
                        done[i] = true;
                    }
                }
                FillFlood(hy, filled, done, kH, kH);
            }

            lakeGrid = new int[kN * kN];
            for (int i = 0; i < lakeGrid.Length; i++) lakeGrid[i] = -1;

            var seen = new bool[kH * kH];
            var candidates = new List<(PrelimLake lake, List<int> cells)>();
            float minArea = Math.Max(200_000f, m_P.m_MinLakeArea * 1.25f);
            float minDepth = Math.Max(4.0f, m_P.m_MinLakeDepth + 1.2f);
            float protectArea = Math.Max(40_000f, 0.75f * LakeRules.MinArea(LakeKind.Basin, m_P));
            float protectDepth = Math.Max(2.0f, m_P.m_MinLakeDepth - 0.5f);
            var subCounts = new Dictionary<int, int>();

            for (int start = 0; start < kH * kH; start++)
            {
                if (seen[start] || isSea[start] || filled[start] <= hy[start] + kWaterEps) continue;
                var cells14 = new List<int>(1024);
                float spill = float.MinValue, minH = float.MaxValue;
                int deepCell = start;
                bool touchesRiver = false;
                seen[start] = true;
                q.Enqueue(start);
                while (q.Count > 0)
                {
                    int c = q.Dequeue();
                    cells14.Add(c);
                    if (filled[c] > spill) spill = filled[c];
                    if (hy[c] < minH) { minH = hy[c]; deepCell = c; }
                    int cx = c % kH, cz = c / kH;
                    if (!touchesRiver && ((cx | cz) & 1) == 0)
                    {
                        float wx = -kHalf + (cx + 0.5f) * kHCell, wz = -kHalf + (cz + 0.5f) * kHCell;
                        if (hasRiver)
                        {
                            RiverSample rv = SampleRiver(wx, wz);
                            if (rv.m_Has && rv.m_D < rv.m_W + 110f) touchesRiver = true;
                        }
                        if (!touchesRiver && m_CkGrid != null && !float.IsNaN(CreekSurfaceAt(wx, wz, 85f)))
                        {
                            touchesRiver = true;
                        }
                    }
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + kDx[k], nz = cz + kDz[k];
                        if (nx < 0 || nz < 0 || nx >= kH || nz >= kH) continue;
                        int nb = nz * kH + nx;
                        if (!seen[nb] && !isSea[nb] && filled[nb] > hy[nb] + kWaterEps)
                        {
                            seen[nb] = true;
                            q.Enqueue(nb);
                        }
                    }
                }
                if (touchesRiver) continue;
                float surf = spill - kWaterEps;
                float depth = surf - minH;
                float area = cells14.Count * kHCellArea;
                if (surf >= 1.5f && area >= protectArea && depth >= protectDepth)
                {
                    foreach (int c in cells14)
                    {
                        if (hy[c] < surf + 0.1f)
                        {
                            lakeMask14[c] = true;
                        }
                    }
                }
                if (surf < 4.5f || area < minArea || depth < minDepth) continue;
                subCounts.Clear();
                foreach (int c in cells14)
                {
                    if (hy[c] < surf)
                    {
                        int cc = ((c / kH) >> 2) * kN + ((c % kH) >> 2);
                        subCounts[cc] = subCounts.TryGetValue(cc, out int prev) ? prev + 1 : 1;
                    }
                }
                var wetCells = new List<int>(subCounts.Count);
                foreach (var kv in subCounts)
                {
                    if (kv.Value >= 6) wetCells.Add(kv.Key);
                }
                if (wetCells.Count < 35) continue;
                candidates.Add((new PrelimLake
                {
                    Surf = surf,
                    MinH = minH,
                    Area = area,
                    DeepX = -kHalf + (deepCell % kH + 0.5f) * kHCell,
                    DeepZ = -kHalf + (deepCell / kH + 0.5f) * kHCell,
                    Cells = wetCells,
                }, wetCells));
            }

            candidates.Sort((a, b) => b.lake.Area.CompareTo(a.lake.Area));
            var result = new List<PrelimLake>();
            int cap = Math.Min(candidates.Count, Math.Max(1, m_P.m_MaxLakes));
            for (int i = 0; i < cap; i++)
            {
                PrelimLake lk = candidates[i].lake;
                lk.Id = i;
                result.Add(lk);
                foreach (int c in candidates[i].cells)
                {
                    lakeGrid[c] = i;
                }
            }
            return result;
        }

        /// <summary>
        /// Builds and profiles an independent mountain-to-sea or mountain-to-lake creek using the exact same smoothing,
        /// head-slope check, hydraulic widths, depth (2.2-4.0 m), and valley carving as river tributaries.
        /// </summary>
        private Creek MakeIndependentCreek(List<int> cells, float half, float jx, float jz, float targetSurf, float mouthW, float minLen,
            bool flowsIn, float reqRelief, float reqUpRise, int[] up, WaterTerminus terminus)
        {
            int n = kTraceRes;
            var xs = new List<float>(cells.Count + 1);
            var zs = new List<float>(cells.Count + 1);
            for (int k = cells.Count - 1; k >= 0; k--)
            {
                int c = cells[k];
                xs.Add(-half + (c % n + 0.5f) * kTraceCell);
                zs.Add(-half + (c / n + 0.5f) * kTraceCell);
            }
            xs.Add(jx);
            zs.Add(jz);

            Simplify(xs, zs, 35f);
            for (int pass = 0; pass < 3; pass++) Chaikin(xs, zs);
            SnapToValleyFloor(xs, zs);
            PruneChannelLoopsAndSpurs(xs, zs, 85f, 130f, 25f);
            LimitBends(xs, zs, 100f);
            xs[xs.Count - 1] = jx;
            zs[zs.Count - 1] = jz;

            var px = new List<float> { xs[0] };
            var pz = new List<float> { zs[0] };
            float carry = 0f;
            for (int i = 0; i + 1 < xs.Count; i++)
            {
                float len = Dist(xs[i], zs[i], xs[i + 1], zs[i + 1]);
                float t = kCreekStep - carry;
                while (t <= len)
                {
                    px.Add(xs[i] + (xs[i + 1] - xs[i]) * t / len);
                    pz.Add(zs[i] + (zs[i + 1] - zs[i]) * t / len);
                    t += kCreekStep;
                }
                carry = len - (t - kCreekStep);
            }
            px.Add(xs[xs.Count - 1]);
            pz.Add(zs[zs.Count - 1]);

            int preTrimPts = 0;
            if (!flowsIn)
            {
                int cnt = px.Count;
                var gg = new float[cnt];
                for (int k = 0; k < cnt; k++) gg[k] = CreekGround(px[k], pz[k]);
                int win = Math.Max(4, Math.Min(8, cnt / 2));
                int first = 0;
                int maxHeadTrim = Math.Min(24, (int)(cnt * 0.35f));
                const float headSlopeLim = 0.065f;
                while (first < maxHeadTrim && first + win + 2 < cnt && (gg[first] - gg[first + win]) > headSlopeLim * kCreekStep * win)
                {
                    first++;
                }
                if (first > 0 && first + win + 2 < cnt && (gg[first] - gg[first + win]) <= headSlopeLim * kCreekStep * win
                    && (cnt - first) * kCreekStep >= MinTrimmedLen(minLen))
                {
                    px.RemoveRange(0, first);
                    pz.RemoveRange(0, first);
                    preTrimPts = first;
                }
            }

            Creek ck = FitCourse(px, pz, targetSurf, jx, jz, mouthW, cells, half, minLen, flowsIn, reqRelief, reqUpRise, up, terminus, preTrimPts: preTrimPts);
            if (ck != null)
            {
                ck.ParentX = jx;
                ck.ParentZ = jz;
                ck.ParentTx = 0f;
                ck.ParentTz = 0f;
                ck.ParentSurf = targetSurf;
                ck.ParentW = mouthW;
                ck.IsSideStream = false;
                ck.FlowsIn = flowsIn;
                ck.Terminus = terminus;
            }
            return ck;
        }
    }
}
