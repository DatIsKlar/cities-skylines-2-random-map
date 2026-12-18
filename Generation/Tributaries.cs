using System;
using System.Collections.Generic;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>The drainage of the natural terrain on the trace grid (TraceRiver): next cell downstream, catchment, natural height.</summary>
        private int[] m_TrParent, m_TrAcc;
        private float[] m_TrH;

        /// <summary>A side stream: points from its spring or off-map entry (0) down to where it joins the river.</summary>
        private sealed class Creek
        {
            public float[] X, Z, Bed, Surf, W;
            /// <summary>Phase 6b (valley-catchment): per-vertex valley reach and wall slope scaled by catchment &amp; rock softness (null when off).</summary>
            public float[] Reach, Side;
            /// <summary>The ground it was fitted to (diagnostics).</summary>
            public float[] G;
            public int N;
            /// <summary>creek-sea-drain: points from here down are a dry drain (the game's water sim resets them near the sea): not probed in game.</summary>
            public int Wet = int.MaxValue;
            /// <summary>Confluence metadata for diagnostics and autotest (parent channel join point &amp; downstream tangent).</summary>
            public float ParentX, ParentZ, ParentTx, ParentTz, ParentSurf, ParentW;
            public bool IsSideStream;
            /// <summary>True when the tributary flows in across the playable border from the world backdrop (like an inflowing main river).</summary>
            public bool FlowsIn;
            /// <summary>Local relief (m within 1.5 km) above the spring for on-map highland springs (0 for off-map inflows).</summary>
            public float SpringRelief;
            public float MinX, MaxX, MinZ, MaxZ;
            /// <summary>Its trace cells, mouth first.</summary>
            public List<int> Cells;
            private HashSet<int> m_Set;
            public bool CellSet(int c) => (m_Set ??= new HashSet<int>(Cells)).Contains(c);
        }

        private List<Creek> m_Creeks;
        private static int PackCreekSeg(int creek, int seg) => (creek << 16) | (seg & 0xFFFF);
        private static void UnpackCreekSeg(int entry, out int creek, out int seg) { creek = entry >> 16; seg = entry & 0xFFFF; }

        /// <summary>Segments near each 128 m cell of the playable map: packed by <see cref="PackCreekSeg"/>.</summary>
        private List<int>[] m_CkGrid;
        private const float kCkCell = 128f;
        private const int kCkRes = (int)(2f * kHalf / kCkCell) + 1;
        /// <summary>How far a creek's valley sides reach from its channel.</summary>
        private const float kCkReach = 160f;
        private const float kCkBank = 0.8f;
        private const float kCkSide = 0.15f;

        /// <summary>
        /// Side streams, from the terrain's own drainage, in three passes: tributaries of the river (the biggest streams
        /// reaching it inside the map, about one per 3 km of river, at most 2, 5 or 10 by m_Streams), short head streams joining a river that
        /// rises at a spring within its first kilometre, and side streams of the longer tributaries. Each is followed
        /// upstream to where it gathers too little water, only over stretches clear of roads, tracks, tunnels and the
        /// starting area, so a creek never needs a bridge. Each is cut as a small channel that only falls towards what
        /// it joins, fed by a source at its spring. m_Streams scales all of it (0 none, 2 a land of streams).
        /// </summary>
        private void BuildTributaries()
        {
            m_Creeks = null;
            m_CkGrid = null;
            bool climateStreams = !m_Req.Flag(Flags.NoClimateStreams);
            float streamScale = climateStreams ? ClimateStreamScale() : 1f;
            float density = m_Req.m_Streams * streamScale;
            if (m_TrParent == null || m_RvCount < 2 || m_Req.m_Tributaries == 0 || density <= 0f)
            {
                return;
            }
            var rng = new Rng(m_Req.m_Seed ^ 0x7B1B07);
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;

            // How many: about one per 3 km of river on the map (per 1.5 km when streams are many), give or take.
            float onMap = 0f;
            for (int i = 0; i + 1 < m_RvCount; i++)
            {
                if (InMap(m_RvX[i], m_RvZ[i], 0f))
                {
                    onMap += Dist(m_RvX[i], m_RvZ[i], m_RvX[i + 1], m_RvZ[i + 1]);
                }
            }
            int baseCap = m_Req.m_Streams >= 1.5f ? 10 : m_Req.m_Streams >= 1f ? 5 : 2;
            int cap = climateStreams ? Clamp((int)Math.Round(baseCap * streamScale), 1, 12) : baseCap;
            int minWant = climateStreams && density < 0.45f ? 0 : 1;
            int want = m_Req.m_Tributaries > 0 ? m_Req.m_Tributaries
                : Clamp((int)Math.Round(onMap / 3000f * density * rng.Range(0.55f, 1.25f)), minWant, cap);

            // The river's cells on the trace grid, with a margin.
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

            // Biggest upstream neighbour of every cell, to walk streams upstream.
            var up = new int[n * n];
            for (int i = 0; i < up.Length; i++)
            {
                up[i] = -1;
            }
            for (int c = 0; c < n * n; c++)
            {
                int p = m_TrParent[c];
                if (p >= 0 && (up[p] < 0 || m_TrAcc[c] > m_TrAcc[up[p]]))
                {
                    up[p] = c;
                }
            }

            var used = new bool[n * n];
            var creeks = new List<Creek>();
            // Live while building: each accepted creek is carved into the ground the next ones are fitted to.
            m_Creeks = creeks;
            m_CkGrid = new List<int>[kCkRes * kCkRes];
            m_CkWhy = new int[kWhyCount];
            m_CkSeaCut = 0;
            m_CkSeaRefused = 0;
            m_CkSeaDrained = 0;
            m_HeadStepMoved = 0;
            m_HeadStepKept = 0;
            int rejected = 0;

            // Gates per pass (cells of the 56 m trace grid; "many" = density >= 1.5). mouthAcc: catchment a mouth cell needs to be a
            // candidate; minAcc: catchment the creek is followed upstream down to; apart / minLen: metres between mouths / least length.
            //   1 tributary   mouthAcc 60 (many 28)                 minAcc 9   apart 1800 (many 700)  minLen 1000 (many 900)  at most `want`
            //   1 torrent     mouthAcc 16 (12 if no tributary fit)  minAcc 6 (4 if none)  apart 900  minLen 600 (450 if none)  at most 2 (many 4)
            //   2 head stream mouthAcc 8, within 1200 m of the spring minAcc 5   apart 250   minLen 350   headWant 0-3 by density
            //   3 side stream mouthAcc 20 (many 14)                 minAcc 12 (PlaceCreeks default)  apart 500  minLen 600  0-2 per tributary (long ones only)
            // Caps on the tributary count (`want`): baseCap 10 / 5 / 2 for streams >= 1.5 / >= 1 / less, then scaled by climate.
            int mains = PlaceTributaries(want, density, river, up, used, creeks, half, ref rejected, out int fromMouths, out int torrents);
            int heads = PlaceHeadStreams(density, ref rng, river, up, used, creeks, half, ref rejected, out int headCand);
            int sides = PlaceSideStreams(mains, density, ref rng, river, up, used, creeks, half, ref rejected);

            if (creeks.Count == 0)
            {
                m_Creeks = null;
                m_CkGrid = null;
                Log($"tributaries: none fit ({fromMouths} side streams reach the river; {rejected} rejected: {m_CkWhy[kWhyShort]} short, " +
                    $"{m_CkWhy[kWhyBlocked]} blocked by roads/edge/start, {m_CkWhy[kWhyFarFromLine]} far from the line, {m_CkWhy[kWhyBackwater]} backwater, " +
                    $"{m_CkWhy[kWhyLittleFall]} too little fall, {m_CkWhy[kWhyTooDeep]} too deep a cut, {m_CkWhy[kWhyPerched]} perched on a hillside or too steep, {m_CkWhy[kWhyLowSpring]} no high ground above spring)");
                return;
            }
            m_Out.m_CreekInfos.Clear();
            foreach (Creek ck in creeks)
            {
                m_Out.m_CreekInfos.Add(new CreekInfo
                {
                    m_X = ck.X, m_Z = ck.Z, m_Surf = ck.Surf, m_W = ck.W, m_Wet = ck.Wet,
                    m_ParentX = ck.ParentX, m_ParentZ = ck.ParentZ,
                    m_ParentTx = ck.ParentTx, m_ParentTz = ck.ParentTz,
                    m_ParentSurf = ck.ParentSurf, m_ParentW = ck.ParentW,
                    m_IsSideStream = ck.IsSideStream,
                    m_FlowsIn = ck.FlowsIn,
                    m_SpringRelief = ck.SpringRelief,
                });
            }
            Log($"streams: {mains} tributaries{(torrents > 0 ? " (short torrents)" : "")} (wanted {want} for {onMap / 1000f:F1} km of river), {heads} head streams{(headCand >= 0 ? $" (of {headCand} candidates)" : "")}, {sides} side streams " +
                $"(density {density:F1}; {rejected} candidates rejected)");
            if (m_HeadStepMoved + m_HeadStepKept > 0)
            {
                Log($"creek head step: {m_HeadStepMoved} springs moved below a step, {m_HeadStepKept} kept (too short to move)");
            }
            if (m_CkSeaCut + m_CkSeaRefused + m_CkSeaDrained > 0)
            {
                Log($"creek sea avoidance: {m_CkSeaCut} creeks cut above the sea, {m_CkSeaRefused} refused" + (m_CkSeaDrained > 0 ? $", {m_CkSeaDrained} drained (dry lower stretch kept)" : ""));
            }
        }

        /// <summary>
        /// BuildTributaries pass 1: tributaries of the river, then (when fewer fitted than wanted) short torrents. Returns how many fitted.
        /// </summary>
        private int PlaceTributaries(int want, float density, bool[] river, int[] up, bool[] used, List<Creek> creeks, float half,
            ref int rejected, out int fromMouths, out int torrents)
        {
            int n = kTraceRes;
            // 1. Tributaries of the river: cells off the river draining into it, inside the map, biggest first.
            var mouths = new List<int>();
            for (int c = 0; c < n * n; c++)
            {
                int p = m_TrParent[c];
                if (!river[c] && p >= 0 && river[p] && m_TrAcc[c] >= (density >= 1.5f ? 28 : 60))
                {
                    float x = -half + (c % n + 0.5f) * kTraceCell, z = -half + (c / n + 0.5f) * kTraceCell;
                    if (InMap(x, z, 700f))
                    {
                        mouths.Add(c);
                    }
                }
            }
            fromMouths = mouths.Count;
            bool many = density >= 1.5f;
            int mains = PlaceCreeks(mouths, want, many ? 650f : 1800f, many ? 800f : 1000f, null, "tributary", river, up, used, creeks, half, ref rejected,
                minAcc: 9, reqRelief: many ? 32f : 38f, reqUpRise: many ? 20f : 25f, allowFlowsIn: true, minBorderAcc: many ? 35 : 60);
            // Fewer fitted than wanted (mountains: the side valleys are short and steep, and run out of catchment within a
            // kilometre): a second try for short mountain torrents from smaller catchments (must still rise under real high ground).
            torrents = 0;
            if (mains < want && (mains == 0 || !m_Req.Flag(Flags.NoTorrentTopup)))
            {
                var small = new List<int>();
                for (int c = 0; c < n * n; c++)
                {
                    int p = m_TrParent[c];
                    if (!river[c] && !used[c] && p >= 0 && river[p] && m_TrAcc[c] >= (mains == 0 ? 12 : 16))
                    {
                        float x = -half + (c % n + 0.5f) * kTraceCell, z = -half + (c / n + 0.5f) * kTraceCell;
                        if (InMap(x, z, 700f))
                        {
                            small.Add(c);
                        }
                    }
                }
                torrents = PlaceCreeks(small, Math.Min(want - mains, many ? 5 : 2), many ? 600f : 900f, mains == 0 ? 550f : (many ? 600f : 700f), null, "torrent", river, up, used, creeks, half, ref rejected,
                    minAcc: mains == 0 ? 4 : 6, reqRelief: many ? 34f : 42f, reqUpRise: many ? 22f : 28f, allowFlowsIn: true, minBorderAcc: many ? 35 : 60);
                mains += torrents;
            }
            return mains;
        }

        /// <summary>
        /// BuildTributaries pass 2: a river rising at a spring gathers short head streams in its first kilometre. Returns how many fitted;
        /// headCand is the candidate count (-1: no spring head, so none looked for).
        /// </summary>
        private int PlaceHeadStreams(float density, ref Rng rng, bool[] river, int[] up, bool[] used, List<Creek> creeks, float half,
            ref int rejected, out int headCand)
        {
            int n = kTraceRes;
            // 2. Head streams: a river rising at a spring gathers two or three short streams in its first kilometre.
            int heads = 0;
            headCand = -1;
            if (m_RvSpring && !m_RvLakeHead && !m_RvHollowHead)
            {
                int headWant = density >= 1.5f ? 2 + rng.Next(2) : density >= 1f ? 1 + rng.Next(2) : rng.NextFloat() < 0.5f ? 1 : 0;
                var hm = new List<int>();
                for (int c = 0; c < n * n; c++)
                {
                    int p = m_TrParent[c];
                    if (river[c] || p < 0 || !river[p] || m_TrAcc[c] < 8)
                    {
                        continue;
                    }
                    float x = -half + (c % n + 0.5f) * kTraceCell, z = -half + (c / n + 0.5f) * kTraceCell;
                    if (InMap(x, z, 400f) && AlongRiver(x, z) - m_RvS[0] < 1200f)
                    {
                        hm.Add(c);
                    }
                }
                headCand = hm.Count;
                heads = PlaceCreeks(hm, headWant, 250f, 450f, null, "head stream", river, up, used, creeks, half, ref rejected,
                    minAcc: 5, reqRelief: 30f, reqUpRise: 18f, allowFlowsIn: false, minBorderAcc: 60);
            }
            return heads;
        }

        /// <summary>BuildTributaries pass 3: side streams of the longer tributaries (creeks[0..mains)). Returns how many fitted.</summary>
        private int PlaceSideStreams(int mains, float density, ref Rng rng, bool[] river, int[] up, bool[] used, List<Creek> creeks, float half,
            ref int rejected)
        {
            int n = kTraceRes;
            // 3. Side streams of the longer tributaries.
            int sides = 0;
            for (int t = 0; t < mains; t++)
            {
                Creek parent = creeks[t];
                float len = CreekLength(parent);
                int sw = density >= 1.5f ? (len >= 1100f ? 1 + rng.Next(2) : 0)
                    : len >= 2200f && rng.NextFloat() < 0.6f * density ? 1 : 0;
                if (sw == 0)
                {
                    continue;
                }
                var mine = new bool[n * n];
                foreach (int c in parent.Cells)
                {
                    mine[c] = true;
                }
                int count = parent.Cells.Count;
                var sm = new List<int>();
                for (int k = 0; k < count; k++)
                {
                    // Not near its mouth (the river) nor its spring: cells run mouth (0) to spring.
                    if (k * kTraceCell < 400f || (count - k) * kTraceCell < 300f)
                    {
                        continue;
                    }
                    int pc = parent.Cells[k];
                    for (int j = 0; j < 8; j++)
                    {
                        int cx = pc % n + kDx[j], cz = pc / n + kDz[j];
                        if (cx < 0 || cz < 0 || cx >= n || cz >= n)
                        {
                            continue;
                        }
                        int c = cz * n + cx;
                        if (!mine[c] && m_TrParent[c] == pc && m_TrAcc[c] >= (density >= 1.5f ? 14 : 20) && !river[c])
                        {
                            sm.Add(c);
                        }
                    }
                }
                sides += PlaceCreeks(sm, sw, 450f, density >= 1.5f ? 550f : 700f, parent, $"side stream of tributary {t + 1}", mine, up, used, creeks, half, ref rejected,
                    minAcc: 12, reqRelief: density >= 1.5f ? 32f : 35f, reqUpRise: density >= 1.5f ? 20f : 22f, allowFlowsIn: true, minBorderAcc: density >= 1.5f ? 35 : 60);
            }
            return sides;
        }

        /// <summary>
        /// Up to `want` creeks from the mouth cells (sorted biggest first here), mouths `apart` m apart, each at least
        /// `minLen` long, joining `parent` (null: the river). `stop` marks what they join. Returns how many fitted.
        /// </summary>
        private int PlaceCreeks(List<int> mouths, int want, float apart, float minLen, Creek parent, string what, bool[] stop,
            int[] up, bool[] used, List<Creek> creeks, float half, ref int rejected, int minAcc = 12,
            float reqRelief = 38f, float reqUpRise = 25f, bool allowFlowsIn = true, int minBorderAcc = 60)
        {
            int n = kTraceRes;
            mouths.Sort((a, b) => m_TrAcc[b].CompareTo(m_TrAcc[a]));
            var at = new List<(float x, float z)>();
            int placed = 0;
            foreach (int mouth in mouths)
            {
                if (placed >= want)
                {
                    break;
                }
                float mx = -half + (mouth % n + 0.5f) * kTraceCell, mz = -half + (mouth / n + 0.5f) * kTraceCell;
                bool ok = true;
                foreach (var m in at)
                {
                    ok &= Dist(mx, mz, m.x, m.z) > apart;
                }
                if (!ok)
                {
                    continue;
                }
                // Walk upstream from the mouth: clear of roads/rail/start while inside the playable map, and allowed
                // to cross the map border cleanly into the world backdrop (just like an inflowing main river) instead
                // of chopping off 400 m inside the border into a flat-meadow stub.
                var cells = new List<int>();
                int cur = mouth;
                int inMapCells = 0, outCells = 0, borderAcc = 0;
                bool flowsIn = false, blockedByBuilt = false;
                while (cur >= 0 && m_TrAcc[cur] >= minAcc && !stop[cur] && (!used[cur] || (parent != null && cells.Count < 2 && !parent.CellSet(cur))))
                {
                    float x = -half + (cur % n + 0.5f) * kTraceCell, z = -half + (cur / n + 0.5f) * kTraceCell;
                    bool inPlayable = InMap(x, z, 0f);
                    if (!flowsIn)
                    {
                        if (!inPlayable)
                        {
                            if (!allowFlowsIn || m_TrAcc[cur] < minBorderAcc)
                            {
                                break;
                            }
                            flowsIn = true;
                            borderAcc = m_TrAcc[cur];
                            outCells = 1;
                            cells.Add(cur);
                            cur = up[cur];
                            continue;
                        }
                        if (Built(x, z))
                        {
                            blockedByBuilt = true;
                            break;
                        }
                        inMapCells++;
                    }
                    else
                    {
                        // Stay outside the playable map once crossed (no leaving and re-entering), up to ~4.5 km out.
                        if (inPlayable || outCells >= 80)
                        {
                            break;
                        }
                        outCells++;
                    }
                    cells.Add(cur);
                    cur = up[cur];
                }
                // Ended inside the map with catchment to spare (blocked by road/rail/start/river/used), not by running out of catchment.
                bool endedEarly = !flowsIn && cur >= 0 && m_TrAcc[cur] >= minAcc;
                if (cells.Count > 3 && endedEarly)
                {
                    cells.RemoveRange(cells.Count - 3, 3);
                    inMapCells = Math.Max(0, inMapCells - 3);
                }
                if (DebugRiver)
                {
                    string why = flowsIn ? $"flows in (border acc {borderAcc}, {outCells} out)" : cur < 0 ? "no upstream" : m_TrAcc[cur] < minAcc ? $"catchment ran out ({m_TrAcc[cur]})" : stop[cur] ? "river" : used[cur] ? "used" : blockedByBuilt ? "built" : "edge";
                    Log($"DBG {what} mouth ({mx:F0},{mz:F0}) acc {m_TrAcc[mouth]}: {inMapCells * kTraceCell:F0} m in-map, {why}");
                }
                if (inMapCells * kTraceCell < minLen)
                {
                    rejected++;
                    m_CkWhy[blockedByBuilt ? kWhyBlocked : kWhyShort]++;
                    continue;
                }
                // Same origin rule as the main river: a tributary must either flow in across the border from the
                // outside watershed OR rise under real high ground (hills/mountains rising behind its spring),
                // never abruptly out of flat meadow.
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
                Creek ck = MakeCreek(cells, half, parent, minLen, flowsIn, reqRelief, reqUpRise, up);
                if (ck == null)
                {
                    rejected++;
                    continue;
                }
                ck.Cells = cells;
                foreach (int c in cells)
                {
                    used[c] = true;
                    int cx = c % n, cz = c / n;
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + kDx[k], nz = cz + kDz[k];
                        if (nx >= 0 && nz >= 0 && nx < n && nz < n)
                        {
                            used[nz * n + nx] = true;
                        }
                    }
                }
                creeks.Add(ck);
                AddCreekToGrid(creeks.Count - 1);
                at.Add((mx, mz));
                placed++;
                string origin = ck.FlowsIn
                    ? $"flowing in from outside ({ck.X[0]:F0},{ck.Z[0]:F0})"
                    : $"from its highland spring at ({ck.X[0]:F0},{ck.Z[0]:F0}) (relief {ck.SpringRelief:F0} m)";
                Log($"{what} ({creeks.Count}): {CreekLength(ck):F0} m {origin}, {ck.Surf[0]:F1} m above sea, " +
                    $"down to ({ck.X[ck.N - 1]:F0},{ck.Z[ck.N - 1]:F0}), {ck.Surf[ck.N - 1]:F1} m; {2f * ck.W[0]:F0}-{2f * ck.W[ck.N - 1]:F0} m wide");
            }
            return placed;
        }

        private void AddCreekToGrid(int t)
        {
            Creek ck = m_Creeks[t];
            for (int k = 0; k + 1 < ck.N; k++)
            {
                float rk = ck.Reach != null ? Math.Max(ck.Reach[k], ck.Reach[k + 1]) : kCkReach;
                float r = rk + Math.Max(ck.W[k], ck.W[k + 1]);
                float minX = Math.Min(ck.X[k], ck.X[k + 1]) - r, maxX = Math.Max(ck.X[k], ck.X[k + 1]) + r;
                float minZ = Math.Min(ck.Z[k], ck.Z[k + 1]) - r, maxZ = Math.Max(ck.Z[k], ck.Z[k + 1]) + r;
                if (maxX < -kHalf || minX > kHalf || maxZ < -kHalf || minZ > kHalf)
                {
                    continue;
                }
                int x0 = CkCell(minX), x1 = CkCell(maxX);
                int z0 = CkCell(minZ), z1 = CkCell(maxZ);
                for (int cz = z0; cz <= z1; cz++)
                {
                    for (int cx = x0; cx <= x1; cx++)
                    {
                        (m_CkGrid[cz * kCkRes + cx] ??= new List<int>()).Add(PackCreekSeg(t, k));
                    }
                }
            }
        }

        private static float CreekLength(Creek ck)
        {
            float length = 0f;
            for (int k = 0; k + 1 < ck.N; k++)
            {
                length += Dist(ck.X[k], ck.Z[k], ck.X[k + 1], ck.Z[k + 1]);
            }
            return length;
        }

        /// <summary>Distance along the river (m_RvS) of its point nearest to (x, z).</summary>
        private float AlongRiver(float x, float z)
        {
            float best = float.MaxValue, s = 0f;
            for (int i = 0; i < m_RvCount; i++)
            {
                float d = Dist(m_RvX[i], m_RvZ[i], x, z);
                if (d < best)
                {
                    best = d;
                    s = m_RvS[i];
                }
            }
            return s;
        }

        /// <summary>In the river's or an existing creek's channel (within `margin` of its edge).</summary>
        private bool InChannel(float x, float z, float margin)
        {
            RiverSample rv = SampleRiver(x, z);
            return (rv.m_Has && rv.m_D < rv.m_W + margin) || !float.IsNaN(CreekSurfaceAt(x, z, margin));
        }

        private static float Mask(float[] f, float cx, float cz) => f == null ? 0f : Bilinear(f, cx, cz);

        private const int kWhyShort = 0, kWhyBlocked = 1, kWhyFarFromLine = 2, kWhyBackwater = 3, kWhyLittleFall = 4, kWhyTooDeep = 5, kWhyPerched = 6, kWhyLowSpring = 7, kWhyCount = 8;
        private int[] m_CkWhy = new int[kWhyCount];

        /// <summary>
        /// Same highland-spring rule as the main river (RiverSpring.cs): an on-map creek spring must sit under real
        /// hills/mountains (at least reqRelief m higher within 1.5 km AND the valley/headwall upstream behind it rising
        /// at least reqUpRise m), never abruptly out of flat meadow.
        /// </summary>
        private bool CheckCreekSpring(float sx, float sz, float dxDown, float dzDown, int[] up, float half,
            float reqRelief, float reqUpRise, out float relief)
        {
            relief = 0f;
            if (m_TrH == null)
            {
                return false;
            }
            int n = kTraceRes;
            int scx = TraceCell(sx, half), scz = TraceCell(sz, half);
            int sc = scz * n + scx;
            float h0 = m_TrH[sc];
            float high15 = LocalMaxHeight(m_TrH, n, scx, scz, (int)(1500f / kTraceCell));
            relief = high15 - h0;
            if (relief < reqRelief)
            {
                return false;
            }
            // Upstream valley rise along the drainage tree above the spring (up to 1.2 km).
            float upRise = 0f;
            int cur = up != null ? up[sc] : -1;
            float walk = 0f;
            int prev = sc;
            while (cur >= 0 && walk < 1200f)
            {
                walk += PathStep(prev, cur);
                float d = m_TrH[cur] - h0;
                if (d > upRise) upRise = d;
                prev = cur;
                cur = up[cur];
            }
            // Also check the headwall directly behind the spring (within 900 m in the upstream half-plane) so a spring
            // tucked under a steep mountain saddle where the trace tree terminates still passes.
            float dl = MathF.Sqrt(dxDown * dxDown + dzDown * dzDown);
            if (dl > 1f)
            {
                float ux = -dxDown / dl, uz = -dzDown / dl;
                int rad = (int)(900f / kTraceCell);
                int x0 = Math.Max(0, scx - rad), x1 = Math.Min(n - 1, scx + rad);
                int z0 = Math.Max(0, scz - rad), z1 = Math.Min(n - 1, scz + rad);
                for (int cz = z0; cz <= z1; cz += 2)
                {
                    float qz = -half + (cz + 0.5f) * kTraceCell;
                    for (int cx = x0; cx <= x1; cx += 2)
                    {
                        float qx = -half + (cx + 0.5f) * kTraceCell;
                        float rx = qx - sx, rz = qz - sz;
                        if (rx * rx + rz * rz <= 900f * 900f && rx * ux + rz * uz >= 0f)
                        {
                            float d = m_TrH[cz * n + cx] - h0;
                            if (d > upRise) upRise = d;
                        }
                    }
                }
            }
            return upRise >= reqUpRise;
        }

        /// <summary>Ground height along a creek course: FinalHeight inside the playable square, natural world height outside it.</summary>
        private float CreekGround(float x, float z)
        {
            if (InMap(x, z, 0f))
            {
                return FinalHeight(x, z);
            }
            RiverSample rv = SampleRiver(x, z);
            return RiverCarve(TrendBesideRiver(x, z, ShapeWith(x, z, lod: false, bowls: true), rv), rv);
        }

        private static int TraceCell(float v, float half) => Clamp((int)((v + half) / kTraceCell), 0, kTraceRes - 1);

        private static int CkCell(float v) => Clamp((int)((v + kHalf) / kCkCell), 0, kCkRes - 1);

        /// <summary>A road, track, tunnel, cut or the starting area within ~60 m.</summary>
        private bool Built(float x, float z)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    float px = x + dx * 60f, pz = z + dz * 60f;
                    float cx = (px + kHalf) / kCtrlCell - 0.5f, cz = (pz + kHalf) / kCtrlCell - 0.5f;
                    if (Mask(m_RoadMask, cx, cz) > 0.01f || Mask(m_GroundW, cx, cz) > 0.35f || Mask(m_TunnelW, cx, cz) > 0.01f
                        || Mask(m_ElevW, cx, cz) > 0.01f || Mask(m_StartMask, cx, cz) > 0.01f)
                    {
                        return true;
                    }
                    // lake-head-fix: a creek cut through the head lake's rim drains it (the lake is planned first).
                    if (m_HlMask != null && !m_Req.Flag(Flags.NoLakeHeadFix) && HeadLakeField(m_HlMask, px, pz) > 0.01f)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// The creek's course (trace cells from mouth to spring), smoothed and resampled every 25 m from the spring
        /// down, with a bed 3 m under the ground that never rises downstream, and ends a little under the river's
        /// level. Null when the river at the mouth stands higher than the land beside it.
        /// </summary>
        private Creek MakeCreek(List<int> cells, float half, Creek parent, float minLen,
            bool flowsIn, float reqRelief, float reqUpRise, int[] up)
        {
            int n = kTraceRes;
            var xs = new List<float>();
            var zs = new List<float>();
            for (int k = cells.Count - 1; k >= 0; k--)
            {
                xs.Add(-half + (cells[k] % n + 0.5f) * kTraceCell);
                zs.Add(-half + (cells[k] / n + 0.5f) * kTraceCell);
            }
            // Into the river or the parent creek: the nearest point of its line.
            float ex = xs[xs.Count - 1], ez = zs[zs.Count - 1];
            // Approach anchor ~180 m upstream of the mouth so barbed creeks (whose upstream course lies downstream of
            // `bi`) advance their join point far enough downstream to enter at a natural acute Y-angle (< 55 deg).
            int kApp = xs.Count - 1;
            float appAcc = 0f;
            while (kApp > 0 && appAcc < 180f)
            {
                appAcc += Dist(xs[kApp], zs[kApp], xs[kApp - 1], zs[kApp - 1]);
                kApp--;
            }
            float appX = xs[kApp], appZ = zs[kApp];
            float bestD = float.MaxValue, jx = 0f, jz = 0f, jw = 0f, riverSurf = 0f, ptx = 0f, ptz = 0f;
            if (parent == null)
            {
                RiverSample rv0 = SampleRiver(ex, ez);
                int bi = 0;
                for (int i = 0; i < m_RvCount; i++)
                {
                    float d = Dist(m_RvX[i], m_RvZ[i], ex, ez);
                    if (d < bestD)
                    {
                        bestD = d;
                        bi = i;
                    }
                }
                if (!rv0.m_Has)
                {
                    bestD = float.MaxValue;
                }
                // Advance the join point downstream so the tributary enters at a natural acute Y-angle instead of 90 deg,
                // continuing modestly further (up to 320 m) only when the upstream approach is truly barbed (> 75 deg).
                float shift = Clamp(0.85f * bestD + 1.1f * m_RvW[bi], 80f, 220f);
                float baseS = m_RvS[bi];
                int bj = bi;
                while (bj + 1 < m_RvCount && m_RvS[bj + 1] - baseS < shift
                    && InMap(m_RvX[bj + 1], m_RvZ[bj + 1], 180f))
                {
                    bj++;
                }
                while (bj + 1 < m_RvCount && m_RvS[bj + 1] - baseS < 320f
                    && InMap(m_RvX[bj + 1], m_RvZ[bj + 1], 180f))
                {
                    int ti0 = Math.Max(0, bj - 2), ti1 = Math.Min(m_RvCount - 1, bj + 2);
                    float tx = m_RvX[ti1] - m_RvX[ti0], tz = m_RvZ[ti1] - m_RvZ[ti0];
                    float tl = MathF.Sqrt(tx * tx + tz * tz);
                    float dx = m_RvX[bj] - appX, dz = m_RvZ[bj] - appZ;
                    float dl = MathF.Sqrt(dx * dx + dz * dz);
                    if (tl > 1e-3f && dl > 20f && (dx * tx + dz * tz) / (dl * tl) >= 0.45f)
                    {
                        break;
                    }
                    bj++;
                }
                jx = m_RvX[bj];
                jz = m_RvZ[bj];
                jw = m_RvW[bj];
                // Below the mouth the river's line runs under sea level; the water there is the sea's.
                riverSurf = Math.Max(m_RvSurf[bj], 0f);
                int i0 = Math.Max(0, bj - 2), i1 = Math.Min(m_RvCount - 1, bj + 2);
                ptx = m_RvX[i1] - m_RvX[i0];
                ptz = m_RvZ[i1] - m_RvZ[i0];
            }
            else
            {
                int bi = 0;
                for (int i = 0; i < parent.N; i++)
                {
                    float d = Dist(parent.X[i], parent.Z[i], ex, ez);
                    if (d < bestD)
                    {
                        bestD = d;
                        bi = i;
                    }
                }
                float shift = Clamp(0.85f * bestD + 1.1f * parent.W[bi], 75f, 180f);
                int bj = bi;
                float moved = 0f;
                while (bj + 1 < parent.N - 1 && moved < shift)
                {
                    moved += Dist(parent.X[bj], parent.Z[bj], parent.X[bj + 1], parent.Z[bj + 1]);
                    bj++;
                }
                while (bj + 1 < parent.N - 1 && moved < 260f)
                {
                    int ti0 = Math.Max(0, bj - 2), ti1 = Math.Min(parent.N - 1, bj + 2);
                    float tx = parent.X[ti1] - parent.X[ti0], tz = parent.Z[ti1] - parent.Z[ti0];
                    float tl = MathF.Sqrt(tx * tx + tz * tz);
                    float dx = parent.X[bj] - appX, dz = parent.Z[bj] - appZ;
                    float dl = MathF.Sqrt(dx * dx + dz * dz);
                    if (tl > 1e-3f && dl > 20f && (dx * tx + dz * tz) / (dl * tl) >= 0.30f)
                    {
                        break;
                    }
                    moved += Dist(parent.X[bj], parent.Z[bj], parent.X[bj + 1], parent.Z[bj + 1]);
                    bj++;
                }
                jx = parent.X[bj];
                jz = parent.Z[bj];
                jw = parent.W[bj];
                riverSurf = parent.Surf[bj];
                int i0 = Math.Max(0, bj - 2), i1 = Math.Min(parent.N - 1, bj + 2);
                ptx = parent.X[i1] - parent.X[i0];
                ptz = parent.Z[i1] - parent.Z[i0];
            }
            float ptl = MathF.Sqrt(ptx * ptx + ptz * ptz);
            if (ptl > 1e-3f) { ptx /= ptl; ptz /= ptl; }
            if (bestD > 400f)
            {
                m_CkWhy[kWhyFarFromLine]++;
                return null;
            }
            Creek TagParent(Creek c)
            {
                if (c != null)
                {
                    c.ParentX = jx; c.ParentZ = jz; c.ParentTx = ptx; c.ParentTz = ptz;
                    c.ParentSurf = riverSurf; c.ParentW = jw; c.IsSideStream = parent != null;
                    c.FlowsIn = flowsIn;
                }
                return c;
            }
            xs.Add(jx);
            zs.Add(jz);
            // Smooth with the same pipeline as the main river (Simplify -> Chaikin -> SnapToValleyFloor -> LimitBends)
            // so tributaries sweep smoothly down valleys instead of squiggling along 56 m D8 grid staircases.
            Simplify(xs, zs, 35f);
            for (int pass = 0; pass < 3; pass++)
            {
                Chaikin(xs, zs);
            }
            // The trace grid's 56 m cells and the rounding cut across spurs: back onto the valley floor.
            SnapToValleyFloor(xs, zs);
            LimitBends(xs, zs, 100f);
            // Smoothly sweep the last ~180 m into a downstream acute Y-confluence (~35-55 deg) so creeks never slam
            // into a river or parent creek at a perpendicular 90-degree T-junction or point upstream.
            CurveConfluenceDownstream(xs, zs, jx, jz, ptx, ptz);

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
            // Head: a wider, deeper mountain stream holds water up to ~6.5 % over the first 200 m (like the main
            // river's 9 % head limit); only trim truly cliff-steep heads, and never push a spring off its hill.
            int lastKeep = -1;
            float endSurf = riverSurf;
            float[] gg = null;
            if (!flowsIn && !m_Req.Flag(Flags.NoCreekFit))
            {
                int cnt = px.Count;
                gg = new float[cnt];
                for (int k = 0; k < cnt; k++)
                {
                    gg[k] = CreekGround(px[k], pz[k]);
                }
                // Window: the first 200 m (shorter on a short creek, but 100 m at least).
                int win = Math.Max(4, Math.Min(8, cnt / 2));
                int first = 0;
                float headSlopeLim = 0.065f;
                while (first < 40 && first + win + 2 < cnt && (gg[first] - gg[first + win]) > headSlopeLim * kCreekStep * win)
                {
                    first++;
                }
                if (first > 0 && first + win + 2 < cnt && (gg[first] - gg[first + win]) <= headSlopeLim * kCreekStep * win
                    && (cnt - first) * kCreekStep >= MinTrimmedLen(minLen))
                {
                    px.RemoveRange(0, first);
                    pz.RemoveRange(0, first);
                    var trimmed = new float[gg.Length - first];
                    Array.Copy(gg, first, trimmed, 0, trimmed.Length);
                    gg = trimmed;
                    cnt -= first;
                }
            }
            bool seaCut = false;
            int wetN = int.MaxValue;
            float wetX = 0f, wetZ = 0f;
            bool avoid = !m_Req.Flag(Flags.NoCreekSeaAvoid);                       // default since 2026-12-10
            bool drain = avoid && !m_Req.Flag(Flags.NoCreekSeaDrain);              // no-creek-sea-avoid disables both
            if (avoid)
            {
                // Near the sea the game's water resets a creek bed only a few metres above sea level to just under it
                // (a dry creek in game): the course ends above the first in-map point whose bed is under
                // sea + kCreekSeaMargin with sea-connected water within kCreekSeaReach, or there is no creek.
                int cnt = px.Count;
                if (gg == null || gg.Length != cnt)
                {
                    gg = new float[cnt];
                    for (int k = 0; k < cnt; k++)
                    {
                        gg[k] = float.NaN;
                    }
                }
                int f = -1, wetInMap = 0;
                for (int k = 0; k < cnt && f < 0; k++)
                {
                    if (!InMap(px[k], pz[k], 0f))
                    {
                        continue;
                    }
                    if (float.IsNaN(gg[k]))
                    {
                        gg[k] = CreekGround(px[k], pz[k]);
                    }
                    if (gg[k] - 3.5f < kCreekSeaMargin && SeaNear(px[k], pz[k], kCreekSeaReach))
                    {
                        f = k;
                    }
                    else
                    {
                        wetInMap++;
                    }
                }
                if (f >= 0 && (lastKeep < 0 || lastKeep >= f))
                {
                    if (wetInMap * kCreekStep < MinWetLen(minLen))
                    {
                        m_CkSeaRefused++;
                        return null;
                    }
                    if (drain)
                    {
                        // creek-sea-drain: the course is NOT cut. Its lower stretch (from f) stays the normal channel down to the river
                        // (it drains what the wet part brings, so no closed pool and no pond); only the wet part is probed in game.
                        wetX = px[f];
                        wetZ = pz[f];
                        wetN = f;
                    }
                    else
                    {
                        m_CkSeaCut++;
                        lastKeep = f - 1;
                        endSurf = Math.Max(riverSurf, gg[lastKeep] - 2.4f);
                        seaCut = true;
                    }
                }
            }
            if (lastKeep >= 0)
            {
                // Mouth ends above the canyon wall; if the shorter course does not work, the full one is tried.
                int[] why = (int[])m_CkWhy.Clone();
                var tx = px.GetRange(0, lastKeep + 1);
                var tz = pz.GetRange(0, lastKeep + 1);
                Creek short1 = FitCourse(tx, tz, endSurf, jx, jz, jw, cells, half, minLen, flowsIn, reqRelief, reqUpRise, up);
                if (short1 != null)
                {
                    return TagParent(wetN != int.MaxValue ? SeaDrain(short1, wetX, wetZ, minLen) : short1);
                }
                m_CkWhy = why;
                if (seaCut)
                {
                    // Never the full course down to the sea.
                    m_CkSeaCut--;
                    m_CkSeaRefused++;
                    return null;
                }
            }
            Creek full = FitCourse(px, pz, riverSurf, jx, jz, jw, cells, half, minLen, flowsIn, reqRelief, reqUpRise, up);
            return TagParent(full != null && wetN != int.MaxValue ? SeaDrain(full, wetX, wetZ, minLen) : full);
        }

        /// <summary>creek-sea-drain: marks where the fitted creek enters the near-sea zone (the course point (wx,wz); the fit only ever removes
        /// points at the spring end). Nothing wet left above it (or less than the creek minimum): no creek.</summary>
        private Creek SeaDrain(Creek ck, float wx, float wz, float minLen)
        {
            int idx = -1;
            for (int k = 0; k < ck.N && idx < 0; k++)
            {
                if (ck.X[k] == wx && ck.Z[k] == wz)
                {
                    idx = k;
                }
            }
            if (idx < 0 || idx * kCreekStep < MinWetLen(minLen))
            {
                m_CkSeaRefused++;
                return null;
            }
            ck.Wet = idx;
            m_CkSeaDrained++;
            return ck;
        }

        /// <summary>Creek sea-level avoidance: a creek stretch whose bed is under sea + this is not built near the sea.</summary>
        private const float kCreekSeaMargin = 3f;
        /// <summary>... when sea-connected water (sea cells, the river's reach at sea level) is within this many metres.
        /// Note: requiring cut creeks to end within 180 m of the river was tried and dropped (cut flat-coast streams 22 -> 2).</summary>
        private const float kCreekSeaReach = 300f;
        private int m_CkSeaCut, m_CkSeaRefused, m_CkSeaDrained;

        /// <summary>Sea-connected water within `reach` m: a river point at (about) sea level, or ground under sea level on 8 rays.</summary>
        private bool SeaNear(float x, float z, float reach)
        {
            for (int i = 0; i < m_RvCount; i++)
            {
                if (m_RvSurf[i] <= 1f && Dist(m_RvX[i], m_RvZ[i], x, z) < reach)
                {
                    return true;
                }
            }
            for (int r = 50; r <= (int)reach; r += 50)
            {
                for (int a = 0; a < 8; a++)
                {
                    double ang = a * Math.PI / 4.0;
                    float qx = x + (float)Math.Cos(ang) * r, qz = z + (float)Math.Sin(ang) * r;
                    if (Math.Abs(qx) < kHalf && Math.Abs(qz) < kHalf && FinalHeight(qx, qz) < 0f)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>The spacing of a creek course's points (m): MakeCreek resamples to it, and the length gates below count points of it.</summary>
        private const float kCreekStep = 25f;
        /// <summary>The least wet length (m) a creek needs to be kept: 300 m, or 200 m under its asked-for length if that is more.
        /// The same gate for the sea cut, the sea drain, the head-step spring move and the mouth trim.</summary>
        private static float MinWetLen(float minLen) => Math.Max(300f, minLen - 200f);
        /// <summary>The least length (m) left after the spring is moved below a steep head: like MinWetLen but 150 m (intentionally looser).</summary>
        private static float MinTrimmedLen(float minLen) => Math.Max(150f, minLen - 200f);

        private Creek FitCourse(List<float> px, List<float> pz, float riverSurf, float jx, float jz, float jw, List<int> cells, float half, float minLen,
            bool flowsIn, float reqRelief, float reqUpRise, int[] up)
        {
            // Where the course is perched near its head, the spring moves down below that stretch (only for on-map springs).
            bool headStep = !flowsIn && !m_Req.Flag(Flags.NoTorrentHeadStep);
            float sx0 = px[0], sz0 = pz[0];
            List<float> origX = headStep ? new List<float>(px) : null, origZ = headStep ? new List<float>(pz) : null;
            int stepMoves = 0;
            float stepFirst = 0f;
            // The creek's own cells with their catchment (the same on every attempt).
            var cellAcc = new Dictionary<int, int>();
            foreach (int c in cells)
            {
                cellAcc[c] = m_TrAcc[c];
            }
            for (int attempt = 0; ; attempt++)
            {
                Creek ck = Profile(px, pz, riverSurf, jx, jz, jw, CatchmentAlong(px, pz, cellAcc, half), headStep, flowsIn, out int perched);
                if (ck != null && perched < 0)
                {
                    // Re-verify the final settled spring still sits under real high ground (moving a spring downhill
                    // below a step must NEVER leave it stranded in a flat meadow!).
                    if (!flowsIn)
                    {
                        int kDown = Math.Min(4, ck.N - 1);
                        if (!CheckCreekSpring(ck.X[0], ck.Z[0], ck.X[kDown] - ck.X[0], ck.Z[kDown] - ck.Z[0], up, half, reqRelief, reqUpRise, out float settledRelief))
                        {
                            m_CkWhy[kWhyLowSpring]++;
                            return null;
                        }
                        ck.SpringRelief = settledRelief;
                        int hk = Math.Min(4, ck.N - 1);
                        float maxHeadBedSlope = 0.085f;
                        if (!m_Req.Flag(Flags.NoCreekFit) && ck.N * kCreekStep < 500f && (ck.Bed[0] - ck.Bed[hk]) > maxHeadBedSlope * Math.Max(25f, Dist(ck.X[0], ck.Z[0], ck.X[hk], ck.Z[hk])))
                        {
                            m_CkWhy[kWhyPerched]++;
                            return null;
                        }
                    }
                }
                if (ck == null || perched < 0)
                {
                    if (stepMoves > 0 && ck != null)
                    {
                        m_HeadStepMoved++;
                        Log($"creek head step: spring ({sx0:F0},{sz0:F0}) moved {Dist(sx0, sz0, ck.X[0], ck.Z[0]):F0} m down to ({ck.X[0]:F0},{ck.Z[0]:F0}) in {stepMoves} move(s), first step {stepFirst:P1} over 50 m");
                    }
                    return ck;
                }
                if (flowsIn)
                {
                    // An inflowing stream cannot shorten its head off-map into a mid-map spring; reject if perched.
                    m_CkWhy[kWhyPerched]++;
                    return null;
                }
                bool atStep = headStep && m_HeadStepCut;
                int cut = perched + 2;
                if ((px.Count - cut) * kCreekStep < MinWetLen(minLen) || attempt >= 6)
                {
                    if (atStep)
                    {
                        // Moving the spring (further) would leave too short a creek: the course as it came in is fitted by the old
                        // rules alone (exactly what it gets without the flag).
                        m_HeadStepKept++;
                        Log($"creek head step: spring ({sx0:F0},{sz0:F0}) kept, step {m_HeadStepPct:P1} over 50 m at {m_HeadStepAt:F0} m, moving it would leave {(px.Count - cut) * kCreekStep:F0} m (after {stepMoves} move(s))");
                        headStep = false;
                        stepMoves = 0;
                        px.Clear();
                        pz.Clear();
                        px.AddRange(origX);
                        pz.AddRange(origZ);
                        attempt = -1;
                        continue;
                    }
                    m_CkWhy[kWhyPerched]++;
                    return null;
                }
                if (atStep)
                {
                    if (stepMoves == 0)
                    {
                        stepFirst = m_HeadStepPct;
                    }
                    stepMoves++;
                }
                px.RemoveRange(0, cut);
                pz.RemoveRange(0, cut);
            }
        }

        // torrent-head-step: the state Profile leaves for FitCourse (the last head step found), and counters for the generator log.
        private bool m_HeadStepCut;
        private float m_HeadStepAt, m_HeadStepPct;
        private int m_HeadStepMoved, m_HeadStepKept;
        /// <summary>A creek bed's fall over 50 m that a spring source cannot hold water on (matched to river headwater capacity).</summary>
        private const float kHeadStep = 0.085f;
        private const float kHeadStepZone = 300f;

        /// <summary>Catchment (km2) at each point of the course (spring first), from the trace grid's drainage of the
        /// creek's own cells, never shrinking downstream.</summary>
        private float[] CatchmentAlong(List<float> px, List<float> pz, Dictionary<int, int> acc, float half)
        {
            int n = kTraceRes;
            float cellKm2 = kTraceCell * kTraceCell / 1e6f;
            var area = new float[px.Count];
            float run = 1f;
            for (int k = 0; k < px.Count; k++)
            {
                int cx = (int)Math.Floor((px[k] + half) / kTraceCell), cz = (int)Math.Floor((pz[k] + half) / kTraceCell);
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (acc.TryGetValue((cz + dz) * n + cx + dx, out int a))
                        {
                            run = Math.Max(run, a);
                        }
                    }
                }
                area[k] = run * cellKm2;
            }
            return area;
        }

        /// <summary>Bed, level and width along the course px/pz (head first); perched = last point whose water stands
        /// over the land beside it, else -1. Null when the creek does not work at all.</summary>
        private Creek Profile(List<float> px, List<float> pz, float riverSurf, float jx, float jz, float jw, float[] area, bool headStep, bool flowsIn, out int perched)
        {
            int m = px.Count;
            perched = -1;
            m_HeadStepCut = false;

            var ck = new Creek { N = m, X = px.ToArray(), Z = pz.ToArray(), Bed = new float[m], Surf = new float[m], W = new float[m], FlowsIn = flowsIn };
            var s = new float[m];
            for (int k = 1; k < m; k++)
            {
                s[k] = s[k - 1] + Dist(px[k - 1], pz[k - 1], px[k], pz[k]);
            }
            // Ground without this creek (the ones before it are cut in already), relative to sea level.
            var g = new float[m];
            ck.G = g;
            int inStart = 0;
            bool foundIn = false;
            for (int k = 0; k < m; k++)
            {
                g[k] = CreekGround(px[k], pz[k]);
                if (!foundIn && InMap(px[k], pz[k], 0f))
                {
                    inStart = k;
                    foundIn = true;
                }
            }
            // Width first (same hydraulic geometry as the main river: W1 * A^0.4, wide enough for deep blue-green
            // water on CS2's 7 m / 14 m simulation grid, capped below 0.75 * parent width).
            bool valleyCatch = !m_Req.Flag(Flags.NoValleyCatchment);
            if (valleyCatch)
            {
                ck.Reach = new float[m];
                ck.Side = new float[m];
            }
            float maxW = Clamp(0.75f * jw, 12f, 36f);
            float minW = flowsIn ? Math.Min(11f, maxW) : Math.Min(9f, maxW);
            float big = SmoothStep(500f, 2200f, s[m - 1] - s[inStart]);
            for (int k = 0; k < m; k++)
            {
                float grow = SmoothStep(s[inStart], Math.Max(s[inStart] + 1f, s[m - 1]), s[k]);
                float byLength = (flowsIn ? 11f : 8.5f) + 3f * big + (3.5f + 4.5f * big) * grow;
                float fullW = Clamp(Math.Max(byLength, W1() * (float)Math.Pow(area[k], 0.4)), minW, maxW);
                if (flowsIn)
                {
                    ck.W[k] = fullW;
                }
                else
                {
                    float headTaper = SmoothStep(0f, 140f, s[k]);
                    float minTipW = Math.Min(fullW, 7.5f);
                    ck.W[k] = minTipW + (fullW - minTipW) * (0.35f + 0.65f * headTaper);
                }
                if (valleyCatch)
                {
                    float a35 = MathF.Pow(Math.Max(0.5f, area[k]), 0.35f);
                    float soft = 1f - HardnessAt(px[k], pz[k]);
                    ck.Reach[k] = Clamp((75f + 85f * soft) * a35, 95f, 280f);
                    ck.Side[k] = Clamp(0.24f - 0.13f * soft, 0.10f, 0.25f);
                }
            }

            // Water surface profile: sits naturally 1.2..2.2 m below ground (like RiverLine's spring-to-valley
            // incision), never rising downstream, smoothly joining riverSurf at the confluence.
            float Incision(int k) => flowsIn ? 2.4f : (1.2f + 1.0f * SmoothStep(0f, 500f, s[k]));
            var inCh = new bool[m];
            for (int k = 0; k < m; k++)
            {
                inCh[k] = InChannel(px[k], pz[k], 15f);
            }
            ck.Surf[0] = g[0] - Incision(0);
            float minGrade = flowsIn ? 0.0012f : 0.002f;
            for (int k = 1; k < m; k++)
            {
                ck.Surf[k] = Math.Min(ck.Surf[k - 1] - minGrade * (s[k] - s[k - 1]), inCh[k] ? float.MaxValue : g[k] - Incision(k));
            }
            float bankSpan = jw + 25f;
            if (ck.Surf[m - 1] < riverSurf - 0.5f)
            {
                // The river stands higher than the creek's water: it would back up the creek and flood low land beside it.
                for (int k = m - 1; k >= 0 && s[m - 1] - s[k] < 500f; k--)
                {
                    if (g[k] < riverSurf + 1.5f && Dist(px[k], pz[k], jx, jz) > jw + 20f)
                    {
                        m_CkWhy[kWhyBackwater]++;
                        return null;
                    }
                }
            }
            int k400 = m - 1;
            while (k400 > 0 && s[m - 1] - s[k400] < 400f + bankSpan)
            {
                k400--;
            }
            float rampRun = Math.Max(100f, s[m - 1] - s[k400] - bankSpan);
            float drop = Clamp((g[k400] - Incision(k400) - riverSurf) / rampRun, 0.01f, 0.10f);
            for (int k = m - 1; k >= k400; k--)
            {
                float aboveBank = Math.Max(0f, s[m - 1] - s[k] - bankSpan);
                if (Dist(px[k], pz[k], jx, jz) <= bankSpan)
                {
                    aboveBank = 0f;
                }
                else
                {
                    RiverSample rv = SampleRiver(px[k], pz[k]);
                    if (rv.m_Has && rv.m_D <= rv.m_W + 25f)
                    {
                        ck.Surf[k] = Math.Min(ck.Surf[k], Math.Max(rv.m_Surface, 0f));
                        continue;
                    }
                }
                ck.Surf[k] = Math.Min(ck.Surf[k], riverSurf + drop * aboveBank);
            }
            for (int k = 1; k < m; k++)
            {
                if (ck.Surf[k] > ck.Surf[k - 1])
                {
                    ck.Surf[k] = ck.Surf[k - 1];
                }
            }
            // River-like channel depth (2.2-4.0 m, easing from 1.8 m at a mountain spring tip) so CS2 renders
            // deep, rich blue-green water instead of a shallow muddy brown ditch.
            for (int k = 0; k < m; k++)
            {
                float fullDeep = Clamp(2f * ck.W[k] / 7.5f, 2.2f, 4.0f);
                float headEase = flowsIn ? 1f : SmoothStep(0f, 160f, s[k]);
                float deep = 1.8f + (fullDeep - 1.8f) * headEase;
                ck.Bed[k] = ck.Surf[k] - deep;
                if (Dist(px[k], pz[k], jx, jz) <= bankSpan)
                {
                    ck.Bed[k] = Math.Min(ck.Bed[k], riverSurf - Math.Max(2.2f, fullDeep));
                }
                else
                {
                    RiverSample rv = SampleRiver(px[k], pz[k]);
                    if (rv.m_Has && rv.m_D <= rv.m_W + 25f)
                    {
                        ck.Bed[k] = Math.Min(ck.Bed[k], Math.Max(rv.m_Surface, 0f) - Math.Max(2.2f, fullDeep));
                    }
                }
            }
            for (int k = 1; k < m; k++)
            {
                if (ck.Bed[k] > ck.Bed[k - 1])
                {
                    ck.Bed[k] = ck.Bed[k - 1];
                }
            }
            float minFall = flowsIn ? 3.5f : 10f;
            if (ck.Surf[inStart] - ck.Surf[m - 1] < minFall)
            {
                m_CkWhy[kWhyLittleFall]++;
                return null;
            }
            // Not down a cliff: steeper than 15 % over 50 m inside the playable map the game's water runs off.
            int steep = -1;
            for (int k = inStart; k + 2 < m; k++)
            {
                if (ck.Bed[k] - ck.Bed[k + 2] > 0.15f * Math.Max(1f, s[k + 2] - s[k]))
                {
                    steep = k + 1;
                }
            }
            if (steep >= 0)
            {
                perched = steep;
                return ck;
            }
            // torrent-head-step: for on-map springs, avoid a >8.5 % drop in the first 300 m.
            if (headStep)
            {
                int hs = -1;
                for (int k = 0; k + 2 < m && s[k] <= kHeadStepZone; k++)
                {
                    if (ck.Bed[k] - ck.Bed[k + 2] > kHeadStep * Math.Max(1f, s[k + 2] - s[k]))
                    {
                        hs = k + 1;
                    }
                }
                if (hs >= 0)
                {
                    perched = hs;
                    m_HeadStepCut = true;
                    m_HeadStepAt = s[hs];
                    m_HeadStepPct = (ck.Bed[hs - 1] - ck.Bed[hs + 1]) / Math.Max(1f, s[hs + 1] - s[hs - 1]);
                    return ck;
                }
            }
            // Not through a ridge: a surface cut more than 12 m deeper than normal leaves a canyon wall.
            for (int k = inStart; k < m; k++)
            {
                if (!inCh[k] && InMap(px[k], pz[k], 0f) && g[k] - Incision(k) - ck.Surf[k] > 12f)
                {
                    if (DebugRiver)
                    {
                        Log($"DBG   too deep at {s[k]:F0} of {s[m - 1]:F0} m: ground {g[k]:F1}, surf {ck.Surf[k]:F1}, head ground {g[inStart]:F1}, river {riverSurf:F1}, mouth drop {drop:P0}");
                    }
                    m_CkWhy[kWhyTooDeep]++;
                    return null;
                }
            }
            // Perched: where the playable land on either side lies under the creek's water, it would spill sideways.
            for (int k = inStart; k < m; k++)
            {
                if (!InMap(px[k], pz[k], 40f) || InChannel(px[k], pz[k], 60f))
                {
                    continue;
                }
                int a = Math.Max(0, k - 1), b = Math.Min(m - 1, k + 1);
                float tx = px[b] - px[a], tz = pz[b] - pz[a];
                float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                float off = ck.W[k] + 25f;
                float left = FinalHeight(px[k] - tz / tl * off, pz[k] + tx / tl * off);
                float right = FinalHeight(px[k] + tz / tl * off, pz[k] - tx / tl * off);
                if (Math.Min(left, right) < ck.Surf[k] + 0.4f)
                {
                    perched = k;
                }
            }
            // Bounding box for O(1) backdrop checks.
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            for (int k = 0; k < m; k++)
            {
                if (ck.X[k] < minX) minX = ck.X[k];
                if (ck.X[k] > maxX) maxX = ck.X[k];
                if (ck.Z[k] < minZ) minZ = ck.Z[k];
                if (ck.Z[k] > maxZ) maxZ = ck.Z[k];
            }
            ck.MinX = minX; ck.MaxX = maxX; ck.MinZ = minZ; ck.MaxZ = maxZ;
            return ck;
        }

        /// <summary>
        /// Curves the last ~180 m of a creek polyline smoothly into the parent channel at an acute downstream angle
        /// (~40 deg) when the raw approach is near-perpendicular (> 58 deg) or upstream. Prevents 90-degree T-junctions.
        /// </summary>
        private static void CurveConfluenceDownstream(List<float> xs, List<float> zs, float jx, float jz, float ptx, float ptz)
        {
            int n = xs.Count;
            if (n < 4 || ptx * ptx + ptz * ptz < 0.25f)
            {
                return;
            }
            // Pin the very last point to the downstream-shifted parent join point.
            xs[n - 1] = jx;
            zs[n - 1] = jz;
            // Walk back from the mouth to find curve start P0: require BOTH >= 220 m arc length AND >= 165 m
            // Euclidean distance from J (up to 450 m arc cap) so hairpin loops near J (from SnapToValleyFloor)
            // are skipped cleanly and the Bezier arc comfortably spans the last 120 m confluence approach.
            int k0 = n - 1, k120 = n - 1;
            float acc = 0f, acc120 = 0f;
            while (k0 > 2 && acc < 450f && (acc < 220f || Dist(xs[k0], zs[k0], jx, jz) < 165f))
            {
                acc += Dist(xs[k0], zs[k0], xs[k0 - 1], zs[k0 - 1]);
                k0--;
            }
            while (k120 > 0 && acc120 < 120f)
            {
                acc120 += Dist(xs[k120], zs[k120], xs[k120 - 1], zs[k120 - 1]);
                k120--;
            }
            float p0x = xs[k0], p0z = zs[k0];
            float dx = jx - p0x, dz = jz - p0z;
            float span = MathF.Sqrt(dx * dx + dz * dz);
            if (span < 45f)
            {
                return;
            }
            // Check 220 m chord, 120 m chord, AND last segment so any sideways loop or SnapToValleyFloor overshoot
            // right before the mouth gets smoothly straightened into a clean acute Y-confluence.
            float cosAng = (dx * ptx + dz * ptz) / span;
            float dx120 = jx - xs[k120], dz120 = jz - zs[k120];
            float span120 = MathF.Sqrt(dx120 * dx120 + dz120 * dz120);
            float cos120 = span120 > 10f ? (dx120 * ptx + dz120 * ptz) / span120 : cosAng;
            float dxl = jx - xs[n - 2], dzl = jz - zs[n - 2];
            float spanl = MathF.Sqrt(dxl * dxl + dzl * dzl);
            float cosLast = spanl > 5f ? (dxl * ptx + dzl * ptz) / spanl : cosAng;
            if (cosAng > 0.60f && cos120 > 0.57f && cosLast > 0.45f)
            {
                return;
            }
            // Determine which side of the parent line P0 lies on (normal pointing from parent toward P0).
            float nx = -ptz, nz = ptx;
            float side = (p0x - jx) * nx + (p0z - jz) * nz >= 0f ? 1f : -1f;
            float nsx = side * nx, nsz = side * nz;
            // Quadratic Bezier P0 -> P1 -> P2 where arrival tangent (P2 - P1) points ~35 deg downstream (cos 35 = 0.82, sin 35 = 0.57).
            float arm = Clamp(0.70f * span, 85f, 175f);
            float p1x = jx + arm * (-0.82f * ptx + 0.57f * nsx);
            float p1z = jz + arm * (-0.82f * ptz + 0.57f * nsz);
            xs.RemoveRange(k0 + 1, n - 1 - k0);
            zs.RemoveRange(k0 + 1, n - 1 - k0);
            const int kSteps = 8;
            for (int s = 1; s <= kSteps; s++)
            {
                float t = s / (float)kSteps;
                float u = 1f - t;
                xs.Add(u * u * p0x + 2f * u * t * p1x + t * t * jx);
                zs.Add(u * u * p0z + 2f * u * t * p1z + t * t * jz);
            }
        }

        /// <summary>
        /// 0 inside a tributary channel (so FinalHeight's riverbank levee never builds a dry dirt dam across a creek
        /// mouth), smoothly rising to 1 outside the creek's banks.
        /// </summary>
        private float CreekLeveeGate(float x, float z)
        {
            List<int> list = CreekList(x, z);
            if (list == null)
            {
                return 1f;
            }
            float gate = 1f;
            foreach (int e in list)
            {
                UnpackCreekSeg(e, out int ci, out int k);
                Creek ck = m_Creeks[ci];
                float d = SegDist(ck, k, x, z, out float u);
                float w = ck.W[k] + (ck.W[k + 1] - ck.W[k]) * u;
                if (d < w + 24f)
                {
                    float g = SmoothStep(w + 6f, w + 24f, d);
                    if (g < gate) gate = g;
                }
            }
            return gate;
        }

        /// <summary>Nearest creek channel within `reach` of the channel's edge: its level (sea-relative) there, else NaN.</summary>
        internal float CreekSurfaceAt(float x, float z, float reach)
        {
            List<int> list = CreekList(x, z);
            if (list == null)
            {
                return float.NaN;
            }
            float best = float.MaxValue, surf = float.NaN;
            foreach (int e in list)
            {
                UnpackCreekSeg(e, out int ci, out int k);
                Creek ck = m_Creeks[ci];
                float d = SegDist(ck, k, x, z, out float u);
                float w = ck.W[k] + (ck.W[k + 1] - ck.W[k]) * u;
                if (d < w + reach && d - w < best)
                {
                    best = d - w;
                    surf = ck.Surf[k] + (ck.Surf[k + 1] - ck.Surf[k]) * u;
                }
            }
            return surf;
        }

        /// <summary>River-like cross-section for a creek: flat-bottomed quartic U-bed + gentle Hermite grassy bank (&lt;= 17 deg) + valley side.</summary>
        private static float CreekProfileAt(float d, float w, float surf, float deep, float side)
        {
            if (d < w)
            {
                float f = d / w;
                float f2 = f * f;
                return surf - (deep * 0.25f + deep * 0.75f * (1f - f2 * f2));
            }
            float bankTop = Clamp(0.75f + 0.06f * w, 1.1f, 2.4f);
            float edge = surf - deep * 0.25f;
            float rise = bankTop + deep * 0.25f;
            float run = Math.Max(10f, 2.5f * rise);
            if (d < w + run)
            {
                float bu = (d - w) / run;
                float m0 = Math.Min(3f, Math.Min(3f * deep / w, 0.30f) * run / rise);
                return edge + rise * ((3f - 2f * bu) * bu * bu + m0 * bu * (1f - bu) * (1f - bu));
            }
            float o = d - w - run;
            return surf + bankTop + o * side;
        }

        /// <summary>The creeks' channels and valley sides cut into the ground h (sea-relative), using the same smooth U-bed and Hermite banks as the main river.</summary>
        private float CreekCarve(float x, float z, float h)
        {
            List<int> list = CreekList(x, z);
            if (list == null)
            {
                return h;
            }
            foreach (int e in list)
            {
                UnpackCreekSeg(e, out int ci, out int k);
                Creek ck = m_Creeks[ci];
                float d = SegDist(ck, k, x, z, out float u);
                float w = ck.W[k] + (ck.W[k + 1] - ck.W[k]) * u;
                float reach = ck.Reach != null ? ck.Reach[k] + (ck.Reach[k + 1] - ck.Reach[k]) * u : kCkReach;
                if (d > reach + w)
                {
                    continue;
                }
                float side = ck.Side != null ? ck.Side[k] + (ck.Side[k + 1] - ck.Side[k]) * u : kCkSide;
                float surf = ck.Surf[k] + (ck.Surf[k + 1] - ck.Surf[k]) * u;
                float bed = ck.Bed[k] + (ck.Bed[k + 1] - ck.Bed[k]) * u;
                float deep = Math.Max(1.5f, surf - bed);
                float profile = CreekProfileAt(d, w, surf, deep, side);
                if (d < w)
                {
                    if (profile < h) h = profile;
                }
                else
                {
                    float cut = h <= profile - 3f ? h : SmoothMin(h, profile, 3f);
                    if (cut < h)
                    {
                        h += (cut - h) * (1f - SmoothStep(0.55f * reach, reach, d - w));
                    }
                }
            }
            return h;
        }

        /// <summary>Carves inflowing tributaries outside the playable border in the world backdrop (widened for CS2's 56 m backdrop water grid).</summary>
        private float CreekBackdropCarve(float x, float z, float h)
        {
            if (m_Creeks == null)
            {
                return h;
            }
            float outside = Math.Max(Math.Abs(x) - kHalf, Math.Abs(z) - kHalf);
            float widen = SmoothStep(120f, 450f, outside);
            for (int ci = 0; ci < m_Creeks.Count; ci++)
            {
                Creek ck = m_Creeks[ci];
                if (!ck.FlowsIn || x < ck.MinX - 350f || x > ck.MaxX + 350f || z < ck.MinZ - 350f || z > ck.MaxZ + 350f)
                {
                    continue;
                }
                for (int k = 0; k + 1 < ck.N; k++)
                {
                    // Skip segments completely deep inside the playable square.
                    if (Math.Abs(ck.X[k]) < kHalf - 350f && Math.Abs(ck.Z[k]) < kHalf - 350f
                        && Math.Abs(ck.X[k + 1]) < kHalf - 350f && Math.Abs(ck.Z[k + 1]) < kHalf - 350f)
                    {
                        continue;
                    }
                    float d = SegDist(ck, k, x, z, out float u);
                    float w = ck.W[k] + (ck.W[k + 1] - ck.W[k]) * u;
                    if (widen > 0f && w < 48f)
                    {
                        w += (48f - w) * widen;
                    }
                    float reach = ck.Reach != null ? ck.Reach[k] + (ck.Reach[k + 1] - ck.Reach[k]) * u : kCkReach;
                    if (d > reach + w)
                    {
                        continue;
                    }
                    float side = ck.Side != null ? ck.Side[k] + (ck.Side[k + 1] - ck.Side[k]) * u : kCkSide;
                    float surf = ck.Surf[k] + (ck.Surf[k + 1] - ck.Surf[k]) * u;
                    float bed = ck.Bed[k] + (ck.Bed[k + 1] - ck.Bed[k]) * u;
                    float deep = Math.Max(2.2f, surf - bed);
                    float profile = CreekProfileAt(d, w, surf, deep, side);
                    if (d < w)
                    {
                        if (profile < h) h = profile;
                    }
                    else
                    {
                        float cut = h <= profile - 3f ? h : SmoothMin(h, profile, 3f);
                        if (cut < h)
                        {
                            h += (cut - h) * (1f - SmoothStep(0.55f * reach, reach, d - w));
                        }
                    }
                }
            }
            return h;
        }

        /// <summary>Water surface (sea-relative) of any inflowing tributary outside the playable square, or NaN.</summary>
        private float CreekBackdropSurfaceAt(float x, float z, float reach)
        {
            if (m_Creeks == null)
            {
                return float.NaN;
            }
            float outside = Math.Max(Math.Abs(x) - kHalf, Math.Abs(z) - kHalf);
            float widen = SmoothStep(120f, 450f, outside);
            float best = float.MaxValue, surf = float.NaN;
            for (int ci = 0; ci < m_Creeks.Count; ci++)
            {
                Creek ck = m_Creeks[ci];
                if (!ck.FlowsIn || x < ck.MinX - 120f || x > ck.MaxX + 120f || z < ck.MinZ - 120f || z > ck.MaxZ + 120f)
                {
                    continue;
                }
                for (int k = 0; k + 1 < ck.N; k++)
                {
                    float d = SegDist(ck, k, x, z, out float u);
                    float w = ck.W[k] + (ck.W[k + 1] - ck.W[k]) * u;
                    if (widen > 0f && w < 48f)
                    {
                        w += (48f - w) * widen;
                    }
                    if (d < w + reach && d - w < best)
                    {
                        best = d - w;
                        surf = ck.Surf[k] + (ck.Surf[k + 1] - ck.Surf[k]) * u;
                    }
                }
            }
            return surf;
        }

        /// <summary>Places backdrop water sources along inflowing tributaries outside ±kHalf so CS2's backdrop water stays full.</summary>
        private void AddBackdropCreekSources(float marginOut, float outerLimit, float stepDist)
        {
            if (m_Creeks == null)
            {
                return;
            }
            float sea = m_Req.m_SeaLevel;
            foreach (Creek ck in m_Creeks)
            {
                if (!ck.FlowsIn)
                {
                    continue;
                }
                float run = stepDist;
                for (int k = 0; k < ck.N; k++)
                {
                    if (k > 0)
                    {
                        run += Dist(ck.X[k - 1], ck.Z[k - 1], ck.X[k], ck.Z[k]);
                    }
                    float x = ck.X[k], z = ck.Z[k];
                    float ax = Math.Abs(x), az = Math.Abs(z);
                    bool outsidePlayable = ax > kHalf + marginOut || az > kHalf + marginOut;
                    bool insideWorld = ax < outerLimit && az < outerLimit;
                    if (!outsidePlayable || !insideWorld || ck.Surf[k] <= 0.3f)
                    {
                        if (!outsidePlayable) run = stepDist;
                        continue;
                    }
                    if (run < stepDist)
                    {
                        continue;
                    }
                    run = 0f;
                    m_Out.m_BackdropSources.Add(new LakeSource
                    {
                        m_X = x,
                        m_Z = z,
                        m_Level = sea + ck.Surf[k] + 0.5f,
                        m_Radius = Clamp(Math.Max(ck.W[k] * 1.15f, 75f), 75f, 150f),
                    });
                }
            }
        }

        private List<int> CreekList(float x, float z)
        {
            if (m_CkGrid == null || Math.Abs(x) > kHalf || Math.Abs(z) > kHalf)
            {
                return null;
            }
            return m_CkGrid[CkCell(z) * kCkRes + CkCell(x)];
        }

        private static float SegDist(Creek ck, int k, float x, float z, out float u)
        {
            float ax = ck.X[k], az = ck.Z[k];
            float dx = ck.X[k + 1] - ax, dz = ck.Z[k + 1] - az;
            float l2 = Math.Max(1e-4f, dx * dx + dz * dz);
            u = Clamp(((x - ax) * dx + (z - az) * dz) / l2, 0f, 1f);
            float ex = x - ax - dx * u, ez = z - az - dz * u;
            return (float)Math.Sqrt(ex * ex + ez * ez);
        }

        /// <summary>A source at each spring, a little over the creek's level so it flows; self-test probes on the way.</summary>
        private void PlaceCreekSources(float[] hy, float[] planned)
        {
            if (m_Creeks == null)
            {
                return;
            }
            float sea = m_Req.m_SeaLevel;
            // Metric: the worst head step of any creek (steepest bed fall over 50 m within 300 m of the spring).
            float worstStep = 0f;
            foreach (Creek ck in m_Creeks)
            {
                float sAcc = 0f;
                for (int k = 0; k + 2 < ck.N && sAcc <= kHeadStepZone; k++)
                {
                    float d1 = Dist(ck.X[k], ck.Z[k], ck.X[k + 1], ck.Z[k + 1]);
                    float d50 = Math.Max(1f, d1 + Dist(ck.X[k + 1], ck.Z[k + 1], ck.X[k + 2], ck.Z[k + 2]));
                    worstStep = Math.Max(worstStep, (ck.Bed[k] - ck.Bed[k + 2]) / d50);
                    sAcc += d1;
                }
            }
            m_Out.m_CreekHeadStep = worstStep;
            if (DebugRiver)
            {
                foreach (Creek ck in m_Creeks)
                {
                    var hb = new System.Text.StringBuilder();
                    for (int k = 0; k < Math.Min(ck.N, 13); k++)
                    {
                        hb.Append(' ').Append((ck.Bed[k] - ck.Bed[0]).ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    Log($"DBG creek head ({ck.X[0]:F0},{ck.Z[0]:F0}) n={ck.N} bed rel. spring every 25 m:{hb}");
                }
            }
            foreach (Creek ck in m_Creeks)
            {
                int srcIdx = 0;
                if (ck.FlowsIn)
                {
                    // Place the playable inflow source ~120 m inside the border (like PlaceRiverSources).
                    srcIdx = -1;
                    for (int k = 0; k < ck.N; k++)
                    {
                        if (InMap(ck.X[k], ck.Z[k], 120f))
                        {
                            srcIdx = k;
                            break;
                        }
                    }
                    if (srcIdx < 0)
                    {
                        for (int k = 0; k < ck.N; k++)
                        {
                            if (InMap(ck.X[k], ck.Z[k], 0f))
                            {
                                srcIdx = k;
                                break;
                            }
                        }
                    }
                    if (srcIdx < 0 || srcIdx >= ck.N - 2)
                    {
                        continue;
                    }
                }
                float ckLen = Math.Max(1f, CreekLength(ck));
                float avgSlope = (ck.Bed[srcIdx] - ck.Bed[ck.N - 1]) / ckLen;
                bool steepTorrent = !ck.FlowsIn && avgSlope > 0.015f;
                float srcLevel = sea + ck.Surf[srcIdx] + (ck.FlowsIn ? 0.65f : steepTorrent ? 0.75f : 0.55f);
                float wantR = ck.FlowsIn ? Math.Max(1.5f * ck.W[srcIdx], 28f)
                    : Math.Max((steepTorrent ? 2.0f : 1.6f) * ck.W[srcIdx], 26f);
                int scx = Clamp((int)((ck.X[srcIdx] + kHalf) / kCtrlCell), 0, kCtrlRes - 1);
                int scz = Clamp((int)((ck.Z[srcIdx] + kHalf) / kCtrlCell), 0, kCtrlRes - 1);
                float safeR = DryBelowRadius(scx, scz, sea + ck.Surf[srcIdx] - 0.3f, wantR, hy, planned) - 10f;
                float srcR = Math.Max(Math.Min(wantR, 20f), Math.Min(wantR, safeR));
                m_Out.m_Lakes.Add(new LakeSource
                {
                    m_X = ck.X[srcIdx],
                    m_Z = ck.Z[srcIdx],
                    m_Level = srcLevel,
                    m_Radius = srcR,
                });
                // Sustain flow along long creeks (> 1.8 km) so deep blue-green water never thins out halfway down.
                float runSinceSrc = 0f;
                for (int k = srcIdx + 1; k < ck.N - 12 && k < ck.Wet - 6; k++)
                {
                    runSinceSrc += Dist(ck.X[k - 1], ck.Z[k - 1], ck.X[k], ck.Z[k]);
                    if (runSinceSrc < 1800f || !InMap(ck.X[k], ck.Z[k], 250f))
                    {
                        continue;
                    }
                    RiverSample rvNear = SampleRiver(ck.X[k], ck.Z[k]);
                    if (rvNear.m_Has && rvNear.m_D < rvNear.m_W + 250f)
                    {
                        continue;
                    }
                    int bcx = Clamp((int)((ck.X[k] + kHalf) / kCtrlCell), 0, kCtrlRes - 1);
                    int bcz = Clamp((int)((ck.Z[k] + kHalf) / kCtrlCell), 0, kCtrlRes - 1);
                    float bWant = Math.Max(1.2f * ck.W[k], 20f);
                    float bSafe = DryBelowRadius(bcx, bcz, sea + ck.Surf[k] - 0.3f, bWant, hy, planned) - 10f;
                    if (bSafe >= 16f)
                    {
                        m_Out.m_Lakes.Add(new LakeSource
                        {
                            m_X = ck.X[k],
                            m_Z = ck.Z[k],
                            m_Level = sea + ck.Surf[k] + 0.35f,
                            m_Radius = Math.Min(bWant, bSafe),
                        });
                        runSinceSrc = 0f;
                    }
                }
                // Every 250 m: on the channel (wet) and 50 m beside it on both sides (dry), away from the inflow/spring
                // and the river.
                for (int k = srcIdx + 4; k < ck.N - 4 && k < ck.Wet; k += 10)
                {
                    if (!InMap(ck.X[k], ck.Z[k], 250f))
                    {
                        continue;
                    }
                    m_Out.m_CreekProbes.Add(new[] { ck.X[k], ck.Z[k], ck.Surf[k] });
                    float tx = ck.X[k + 1] - ck.X[k - 1], tz = ck.Z[k + 1] - ck.Z[k - 1];
                    float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                    float off = ck.W[k] + 50f;
                    foreach (float side in kSides)
                    {
                        float bx = ck.X[k] - tz / tl * off * side, bz = ck.Z[k] + tx / tl * off * side;
                        RiverSample rv = SampleRiver(bx, bz);
                        int c = Clamp((int)((bz + kHalf) / kCtrlCell), 0, kCtrlRes - 1) * kCtrlRes + Clamp((int)((bx + kHalf) / kCtrlCell), 0, kCtrlRes - 1);
                        bool water = planned[c] > hy[c] + 0.2f;
                        if (!water && !(rv.m_Has && rv.m_D < rv.m_W + 80f) && float.IsNaN(CreekSurfaceAt(bx, bz, 30f)))
                        {
                            m_Out.m_CreekBankProbes.Add(new[] { bx, bz });
                        }
                    }
                }
            }
        }
    }
}
