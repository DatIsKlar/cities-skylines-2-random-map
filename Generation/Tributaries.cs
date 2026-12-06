using System;
using System.Collections.Generic;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>The drainage of the natural terrain on the trace grid (TraceRiver): next cell downstream, catchment.</summary>
        private int[] m_TrParent, m_TrAcc;

        /// <summary>A side stream: points from its spring (0) down to where it joins the river.</summary>
        private sealed class Creek
        {
            public float[] X, Z, Bed, Surf, W;
            /// <summary>The ground it was fitted to (diagnostics).</summary>
            public float[] G;
            public int N;
            /// <summary>Its trace cells, mouth first.</summary>
            public List<int> Cells;
            private HashSet<int> m_Set;
            public bool CellSet(int c) => (m_Set ??= new HashSet<int>(Cells)).Contains(c);
        }

        private List<Creek> m_Creeks;
        /// <summary>Segments near each 128 m cell of the playable map: creek index * 65536 + segment.</summary>
        private List<int>[] m_CkGrid;
        private const float kCkCell = 128f;
        private const int kCkRes = (int)(2f * kHalf / kCkCell) + 1;
        /// <summary>How far a creek's valley sides reach from its channel.</summary>
        private const float kCkReach = 160f;
        private const float kCkBank = 0.8f;
        private const float kCkSide = 0.15f;

        /// <summary>
        /// Side streams, from the terrain's own drainage, in three passes: tributaries of the river (the biggest streams
        /// reaching it inside the map, about one per 3 km of river, at most 5), short head streams joining a river that
        /// rises at a spring within its first kilometre, and side streams of the longer tributaries. Each is followed
        /// upstream to where it gathers too little water, only over stretches clear of roads, tracks, tunnels and the
        /// starting area, so a creek never needs a bridge. Each is cut as a small channel that only falls towards what
        /// it joins, fed by a source at its spring. m_Streams scales all of it (0 none, 2 a land of streams).
        /// </summary>
        private void BuildTributaries()
        {
            m_Creeks = null;
            m_CkGrid = null;
            float density = m_Req.m_Streams;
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
            int cap = density >= 1.5f ? 10 : density >= 1f ? 5 : 2;
            int want = m_Req.m_Tributaries > 0 ? m_Req.m_Tributaries
                : Clamp((int)Math.Round(onMap / 3000f * density * rng.Range(0.55f, 1.25f)), 1, cap);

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
            m_CkWhy = new int[7];
            int rejected = 0;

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
            int fromMouths = mouths.Count;
            int mains = Place(mouths, want, density >= 1.5f ? 700f : 1800f, density >= 1.5f ? 900f : 1000f, null, "tributary", river, up, used, creeks, half, ref rejected, minAcc: 9);
            // Nothing fitted (mountains: the side valleys are short and steep, and run out of catchment within a
            // kilometre): a second try for short torrents, 600 m and up, from smaller catchments; one or two.
            int torrents = 0;
            if (mains == 0 && want > 0)
            {
                var small = new List<int>();
                for (int c = 0; c < n * n; c++)
                {
                    int p = m_TrParent[c];
                    if (!river[c] && !used[c] && p >= 0 && river[p] && m_TrAcc[c] >= 20)
                    {
                        float x = -half + (c % n + 0.5f) * kTraceCell, z = -half + (c / n + 0.5f) * kTraceCell;
                        if (InMap(x, z, 700f))
                        {
                            small.Add(c);
                        }
                    }
                }
                torrents = Place(small, Math.Min(want, density >= 1.5f ? 3 : 2), 1200f, 600f, null, "torrent", river, up, used, creeks, half, ref rejected, minAcc: 5);
                mains = torrents;
            }

            // 2. Head streams: a river rising at a spring gathers two or three short streams in its first kilometre.
            int heads = 0, headCand = -1;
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
                heads = Place(hm, headWant, 250f, 350f, null, "head stream", river, up, used, creeks, half, ref rejected, minAcc: 5);
            }

            // 3. Side streams of the longer tributaries.
            int sides = 0;
            for (int t = 0; t < mains; t++)
            {
                Creek parent = creeks[t];
                float len = CreekLength(parent);
                int sw = density >= 1.5f ? (len >= 1500f ? 1 + rng.Next(2) : 0)
                    : len >= 2500f && rng.NextFloat() < 0.6f * density ? 1 : 0;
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
                sides += Place(sm, sw, 500f, 600f, parent, $"side stream of tributary {t + 1}", mine, up, used, creeks, half, ref rejected);
            }

            if (creeks.Count == 0)
            {
                m_Creeks = null;
                m_CkGrid = null;
                Log($"tributaries: none fit ({fromMouths} side streams reach the river; {rejected} rejected: {m_CkWhy[0]} short, " +
                    $"{m_CkWhy[1]} blocked by roads/edge/start, {m_CkWhy[2]} far from the line, {m_CkWhy[3]} backwater, {m_CkWhy[4]} too little fall, {m_CkWhy[5]} too deep a cut, {m_CkWhy[6]} perched on a hillside or too steep)");
                return;
            }
            Log($"streams: {mains} tributaries{(torrents > 0 ? " (short torrents)" : "")} (wanted {want} for {onMap / 1000f:F1} km of river), {heads} head streams{(headCand >= 0 ? $" (of {headCand} candidates)" : "")}, {sides} side streams " +
                $"(density {density:F1}; {rejected} candidates rejected)");
        }

        /// <summary>
        /// Up to `want` creeks from the mouth cells (sorted biggest first here), mouths `apart` m apart, each at least
        /// `minLen` long, joining `parent` (null: the river). `stop` marks what they join. Returns how many fitted.
        /// </summary>
        private int Place(List<int> mouths, int want, float apart, float minLen, Creek parent, string what, bool[] stop,
            int[] up, bool[] used, List<Creek> creeks, float half, ref int rejected, int minAcc = 12)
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
                // Upstream from the mouth while the stream is big enough, inside the map and clear of everything built.
                // The first two cells may touch the creek it joins (its cells and their neighbours are marked used).
                var cells = new List<int>();
                int cur = mouth;
                while (cur >= 0 && m_TrAcc[cur] >= minAcc && !stop[cur] && (!used[cur] || (parent != null && cells.Count < 2 && !parent.CellSet(cur))))
                {
                    float x = -half + (cur % n + 0.5f) * kTraceCell, z = -half + (cur / n + 0.5f) * kTraceCell;
                    if (!InMap(x, z, 400f) || Built(x, z))
                    {
                        break;
                    }
                    cells.Add(cur);
                    cur = up[cur];
                }
                // Stop 150 m short of whatever ended it, so the spring is not on a road's embankment.
                if (cells.Count > 3 && cur >= 0 && m_TrAcc[cur] >= minAcc)
                {
                    cells.RemoveRange(cells.Count - 3, 3);
                }
                if (DebugRiver && what != "side stream")
                {
                    string why = cur < 0 ? "no upstream" : m_TrAcc[cur] < minAcc ? $"catchment ran out ({m_TrAcc[cur]})" : stop[cur] ? "river" : used[cur] ? "used" : "built/edge";
                    Log($"DBG {what} mouth ({mx:F0},{mz:F0}) acc {m_TrAcc[mouth]}: {cells.Count * kTraceCell:F0} m, ended by {why}");
                }
                if (cells.Count * kTraceCell < minLen)
                {
                    rejected++;
                    m_CkWhy[cur >= 0 && m_TrAcc[cur] >= minAcc && !stop[cur] && !used[cur] ? 1 : 0]++;
                    continue;
                }
                Creek ck = MakeCreek(cells, half, parent, minLen);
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
                Log($"{what} ({creeks.Count}): {CreekLength(ck):F0} m from its spring at ({ck.X[0]:F0},{ck.Z[0]:F0}), {ck.Surf[0]:F1} m above sea, " +
                    $"down to ({ck.X[ck.N - 1]:F0},{ck.Z[ck.N - 1]:F0}), {ck.Surf[ck.N - 1]:F1} m; {2f * ck.W[0]:F0}-{2f * ck.W[ck.N - 1]:F0} m wide");
            }
            return placed;
        }

        private void AddCreekToGrid(int t)
        {
            Creek ck = m_Creeks[t];
            for (int k = 0; k + 1 < ck.N; k++)
            {
                float r = kCkReach + Math.Max(ck.W[k], ck.W[k + 1]);
                int x0 = CkCell(Math.Min(ck.X[k], ck.X[k + 1]) - r), x1 = CkCell(Math.Max(ck.X[k], ck.X[k + 1]) + r);
                int z0 = CkCell(Math.Min(ck.Z[k], ck.Z[k + 1]) - r), z1 = CkCell(Math.Max(ck.Z[k], ck.Z[k + 1]) + r);
                for (int cz = z0; cz <= z1; cz++)
                {
                    for (int cx = x0; cx <= x1; cx++)
                    {
                        (m_CkGrid[cz * kCkRes + cx] ??= new List<int>()).Add(t * 65536 + k);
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

        private int[] m_CkWhy = new int[7];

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
                    if (Mask(m_RoadMask, cx, cz) > 0.01f || Mask(m_GroundW, cx, cz) > 0.01f || Mask(m_TunnelW, cx, cz) > 0.01f
                        || Mask(m_ElevW, cx, cz) > 0.01f || Mask(m_StartMask, cx, cz) > 0.01f)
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
        private Creek MakeCreek(List<int> cells, float half, Creek parent, float minLen)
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
            float bestD = float.MaxValue, jx = 0f, jz = 0f, jw = 0f, riverSurf = 0f;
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
                jx = m_RvX[bi];
                jz = m_RvZ[bi];
                jw = m_RvW[bi];
                // Below the mouth the river's line runs under sea level; the water there is the sea's.
                riverSurf = Math.Max(m_RvSurf[bi], 0f);
            }
            else
            {
                for (int i = 0; i < parent.N; i++)
                {
                    float d = Dist(parent.X[i], parent.Z[i], ex, ez);
                    if (d < bestD)
                    {
                        bestD = d;
                        jx = parent.X[i];
                        jz = parent.Z[i];
                        jw = parent.W[i];
                        riverSurf = parent.Surf[i];
                    }
                }
            }
            if (bestD > 400f)
            {
                m_CkWhy[2]++;
                return null;
            }
            xs.Add(jx);
            zs.Add(jz);
            for (int pass = 0; pass < 3; pass++)
            {
                Chaikin(xs, zs);
            }
            // The trace grid's 56 m cells and the rounding cut across spurs: back onto the valley floor.
            SnapToValleyFloor(xs, zs);

            // Resample every 25 m.
            var px = new List<float> { xs[0] };
            var pz = new List<float> { zs[0] };
            float carry = 0f;
            for (int i = 0; i + 1 < xs.Count; i++)
            {
                float len = Dist(xs[i], zs[i], xs[i + 1], zs[i + 1]);
                float t = 25f - carry;
                while (t <= len)
                {
                    px.Add(xs[i] + (xs[i + 1] - xs[i]) * t / len);
                    pz.Add(zs[i] + (zs[i + 1] - zs[i]) * t / len);
                    t += 25f;
                }
                carry = len - (t - 25f);
            }
            px.Add(xs[xs.Count - 1]);
            pz.Add(zs[zs.Count - 1]);
            // Where the course is perched near its head, the spring moves down below that stretch.
            for (int attempt = 0; ; attempt++)
            {
                Creek ck = Profile(px, pz, riverSurf, jx, jz, jw, out int perched);
                if (ck == null || perched < 0)
                {
                    return ck;
                }
                int cut = perched + 2;
                if ((px.Count - cut) * 25f < Math.Max(300f, minLen - 200f) || attempt >= 6)
                {
                    m_CkWhy[6]++;
                    return null;
                }
                px.RemoveRange(0, cut);
                pz.RemoveRange(0, cut);
            }
        }

        /// <summary>Bed, level and width along the course px/pz (spring first); perched = last point whose water stands
        /// over the land beside it, else -1. Null when the creek does not work at all.</summary>
        private Creek Profile(List<float> px, List<float> pz, float riverSurf, float jx, float jz, float jw, out int perched)
        {
            int m = px.Count;
            perched = -1;

            var ck = new Creek { N = m, X = px.ToArray(), Z = pz.ToArray(), Bed = new float[m], Surf = new float[m], W = new float[m] };
            var s = new float[m];
            for (int k = 1; k < m; k++)
            {
                s[k] = s[k - 1] + Dist(px[k - 1], pz[k - 1], px[k], pz[k]);
            }
            // Ground without this creek (the ones before it are cut in already), relative to sea level.
            var g = new float[m];
            ck.G = g;
            for (int k = 0; k < m; k++)
            {
                g[k] = FinalHeight(px[k], pz[k], false);
            }
            // Down from the spring: 3 m under the ground, never rising, at least 0.2 % fall.
            // Inside the river's (or parent creek's) channel the ground is its bed: the creek's own fall carries on there.
            ck.Bed[0] = g[0] - 3f;
            var inCh = new bool[m];
            for (int k = 0; k < m; k++)
            {
                inCh[k] = InChannel(px[k], pz[k], 15f);
            }
            for (int k = 1; k < m; k++)
            {
                bool inRiver = inCh[k];
                ck.Bed[k] = Math.Min(ck.Bed[k - 1] - 0.002f * (s[k] - s[k - 1]), inRiver ? float.MaxValue : g[k] - 3f);
            }
            // Ends 0.6 m under the river's level; the last stretch drops to it at up to 4-12 % (below).
            float end = riverSurf - 0.6f;
            if (ck.Bed[m - 1] < end - 0.5f)
            {
                // The river stands higher than the creek's bed: it would back up the creek and flood the land
                // beside it if that is low too.
                for (int k = m - 1; k >= 0 && s[m - 1] - s[k] < 500f; k--)
                {
                    if (g[k] < riverSurf + 1.5f && Dist(px[k], pz[k], jx, jz) > jw + 20f)
                    {
                        m_CkWhy[3]++;
                        return null;
                    }
                }
            }
            // As steep as the land falls to the river over its last 400 m, 4-12 %: a mountain torrent drops into its
            // valley steeply (at 4 % flat it cut a canyon through the valley side and was refused).
            int k400 = m - 1;
            while (k400 > 0 && s[m - 1] - s[k400] < 400f)
            {
                k400--;
            }
            float drop = Clamp((g[k400] - 3f - end) / Math.Max(100f, s[m - 1] - s[k400]), 0.04f, 0.12f);
            // Only the last 400 m: applied all along, it held the whole bed within 4 % of the river and every stream in
            // steeper side valleys (all of them in mountains) cut a canyon and was refused.
            for (int k = m - 1; k >= k400; k--)
            {
                ck.Bed[k] = Math.Min(ck.Bed[k], end + drop * (s[m - 1] - s[k]));
            }
            if (ck.Bed[0] - ck.Bed[m - 1] < 4f)
            {
                m_CkWhy[4]++;
                return null;
            }
            // Not down a cliff: steeper than 15 % over 50 m the game's water runs off (dry probes, then a pool where it
            // lands) and the lower stretch's carve bites into the upper one. The spring moves to below the steepest
            // such stretch (handled like a perched head by the caller).
            int steep = -1;
            for (int k = 0; k + 2 < m; k++)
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
            // Not through a ridge: a cut more than 12 m deeper than the usual 3 m leaves a canyon wall.
            for (int k = 0; k < m; k++)
            {
                if (!inCh[k] && g[k] - 3f - ck.Bed[k] > 12f)
                {
                    if (DebugRiver)
                    {
                        Log($"DBG   too deep at {s[k]:F0} of {s[m - 1]:F0} m: ground {g[k]:F1}, bed {ck.Bed[k]:F1}, spring ground {g[0]:F1}, river {riverSurf:F1}, mouth drop {drop:P0}");
                    }
                    m_CkWhy[5]++;
                    return null;
                }
            }
            for (int k = 0; k < m; k++)
            {
                // Wider and deeper downstream: 16-30 m across, 0.9-1.4 m of water; a short stream stays 10-16 m.
                float grow = SmoothStep(0f, Math.Max(1f, s[m - 1]), s[k]);
                float big = SmoothStep(500f, 2000f, s[m - 1]);
                ck.W[k] = 5f + 3f * big + (3f + 4f * big) * grow;
                ck.Surf[k] = ck.Bed[k] + 0.9f + 0.5f * grow;
            }
            // Perched: where the land on either side lies under the creek's water (a course along a hillside), it
            // would spill down that side.
            for (int k = 0; k < m; k++)
            {
                if (InChannel(px[k], pz[k], 60f))
                {
                    continue;
                }
                int a = Math.Max(0, k - 1), b = Math.Min(m - 1, k + 1);
                float tx = px[b] - px[a], tz = pz[b] - pz[a];
                float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                float off = ck.W[k] + 25f;
                float left = FinalHeight(px[k] - tz / tl * off, pz[k] + tx / tl * off, false);
                float right = FinalHeight(px[k] + tz / tl * off, pz[k] - tx / tl * off, false);
                if (Math.Min(left, right) < ck.Surf[k] + 0.3f)
                {
                    perched = k;
                }
            }
            return ck;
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
                Creek ck = m_Creeks[e >> 16];
                int k = e & 0xFFFF;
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

        /// <summary>The creeks' channels and valley sides cut into the ground h (sea-relative).</summary>
        private float CreekCarve(float x, float z, float h)
        {
            List<int> list = CreekList(x, z);
            if (list == null)
            {
                return h;
            }
            foreach (int e in list)
            {
                Creek ck = m_Creeks[e >> 16];
                int k = e & 0xFFFF;
                float d = SegDist(ck, k, x, z, out float u);
                float w = ck.W[k] + (ck.W[k + 1] - ck.W[k]) * u;
                if (d > kCkReach + w)
                {
                    continue;
                }
                float bed = ck.Bed[k] + (ck.Bed[k + 1] - ck.Bed[k]) * u;
                float top = ck.Surf[k] + (ck.Surf[k + 1] - ck.Surf[k]) * u + kCkBank;
                float t = bed + (top - bed) * SmoothStep(0.55f * w, w + 6f, d) + Math.Max(0f, d - w - 6f) * kCkSide;
                if (t < h)
                {
                    // Fades out towards the edge of its reach, so a deeper cut never ends in a step.
                    h += (t - h) * (1f - SmoothStep(0.6f * kCkReach, kCkReach, d - w));
                }
            }
            return h;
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
            foreach (Creek ck in m_Creeks)
            {
                m_Out.m_Lakes.Add(new LakeSource
                {
                    m_X = ck.X[0],
                    m_Z = ck.Z[0],
                    m_Level = sea + ck.Surf[0] + 0.4f,
                    m_Radius = Math.Max(1.5f * ck.W[0], 20f),
                });
                // Every 250 m: on the channel (wet) and 50 m beside it on both sides (dry), away from the spring's pool
                // and the river.
                for (int k = 4; k < ck.N - 4; k += 10)
                {
                    m_Out.m_CreekProbes.Add(new[] { ck.X[k], ck.Z[k], ck.Surf[k] });
                    float tx = ck.X[k + 1] - ck.X[k - 1], tz = ck.Z[k + 1] - ck.Z[k - 1];
                    float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                    float off = ck.W[k] + 50f;
                    foreach (float side in new[] { -1f, 1f })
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
