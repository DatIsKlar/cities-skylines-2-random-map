using System;
using System.Collections.Generic;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>The drainage of the natural terrain on the trace grid (EnsureWorldDrainage): next cell downstream, catchment, natural height, sea mask.</summary>
        private int[] m_TrParent, m_TrAcc;
        private float[] m_TrH;
        private bool[] m_TrIsSea;

        /// <summary>A water channel (tributary, coastal creek, or lake-feeding creek): points from its spring or off-map entry (0) down to its terminus.</summary>
        private sealed class Creek
        {
            public float[] X, Z, Bed, Surf, W;
            /// <summary>Phase 6b (valley-catchment): per-vertex valley reach and wall slope scaled by catchment &amp; rock softness (null when off).</summary>
            public float[] Reach, Side;
            /// <summary>The ground it was fitted to (diagnostics).</summary>
            public float[] G;
            public int N;
            /// <summary>creek-sea-drain / estuary / lake-mouth cutoff: points from here down are submerged/tidal/lake mouth (not probed as flowing freshwater).</summary>
            public int Wet = int.MaxValue;
            /// <summary>Confluence or terminus metadata for diagnostics and autotest.</summary>
            public float ParentX, ParentZ, ParentTx, ParentTz, ParentSurf, ParentW;
            public bool IsSideStream;
            /// <summary>True when the stream flows in across the playable border from the world backdrop (like an inflowing main river).</summary>
            public bool FlowsIn;
            /// <summary>True when the stream drains out of a natural lake into a river or the sea.</summary>
            public bool FromLake;
            /// <summary>True when built pre-erosion as a major branching river with its own carved valley and trunk widening.</summary>
            public bool IsMajorBranch;
            /// <summary>Trunk river vertex index where a major branch joins (-1 if not joining trunk).</summary>
            public int JoinRvIndex = -1;
            /// <summary>Local valley-head relief (m p90 within 450 m) above the spring for on-map highland springs.</summary>
            public float SpringRelief;
            public int RimIndex;
            public WaterTerminus Terminus = WaterTerminus.Channel;
            public float MinX, MaxX, MinZ, MaxZ;
            /// <summary>Its trace cells, mouth first.</summary>
            public List<int> Cells;
            private HashSet<int> m_Set;
            public bool CellSet(int c) => (m_Set ??= new HashSet<int>(Cells)).Contains(c);
        }

        private List<Creek> m_Creeks;
        private static int PackCreekSeg(int creek, int seg) => (creek << 16) | (seg & 0xFFFF);
        private static void UnpackCreekSeg(int entry, out int creek, out int seg) { creek = entry >> 16; seg = entry & 0xFFFF; }

        /// <summary>Segments near each 128 m cell of the ±kEroHalf erosion halo: packed by <see cref="PackCreekSeg"/>.</summary>
        private List<int>[] m_CkGrid;
        private const float kCkCell = 128f;
        private const int kCkRes = (int)(2f * kEroHalf / kCkCell) + 1;
        /// <summary>How far a creek's valley sides reach from its channel.</summary>
        private const float kCkReach = 160f;
        private const float kCkSide = 0.15f;

        /// <summary>
        /// River-tributary passes called by BuildWaterNetwork when a trunk river exists: main tributaries, head streams
        /// near a spring head, and side streams of the longer tributaries. All share the unified hydraulic &amp; origin rules.
        /// </summary>
        private void BuildRiverTributaries(float density, float streamScale, bool[] river, ref Rng rng, int[] up, bool[] used, List<Creek> creeks,
            ref int rejected, out int mains, out int heads, out int sides, out int fromMouths, out int headCand, out int want, out float onMap)
        {
            float half = GenRequest.kWorldHalf;

            // How many: about one per 3 km of river on the map (per 1.5 km when streams are many), give or take.
            onMap = 0f;
            for (int i = 0; i + 1 < m_RvCount; i++)
            {
                if (InMap(m_RvX[i], m_RvZ[i], 0f))
                {
                    onMap += Dist(m_RvX[i], m_RvZ[i], m_RvX[i + 1], m_RvZ[i + 1]);
                }
            }
            int baseCap = m_Req.m_Streams >= 1.5f ? 10 : m_Req.m_Streams >= 1f ? 5 : 2;
            int cap = Clamp((int)Math.Round(baseCap * streamScale), 1, 12);
            int minWant = density < 0.45f ? 0 : 1;
            want = m_Req.m_Tributaries > 0 ? m_Req.m_Tributaries
                : Clamp((int)Math.Round(onMap / 3000f * density * rng.Range(0.55f, 1.25f)), minWant, cap);

            mains = PlaceTributaries(want, density, river, up, used, creeks, half, ref rejected, out fromMouths);
            heads = PlaceHeadStreams(density, river, up, used, creeks, half, ref rejected, out headCand);
            sides = PlaceSideStreams(creeks.Count, density, ref rng, river, up, used, creeks, half, ref rejected);
        }

        private void ExportCreekInfos(List<Creek> creeks)
        {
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
                    m_FromLake = ck.FromLake,
                    m_IsMajorBranch = ck.IsMajorBranch,
                    m_SpringRelief = ck.SpringRelief,
                    m_Terminus = ck.Terminus,
                });
            }
        }

        private static void MarkCreekUsed(List<int> cells, bool[] used)
        {
            int n = kTraceRes;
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
        }

        /// <summary>
        /// Secondary river tributaries (Real-Earth River Yardstick grounded): only genuine long valley-head streams
        /// (>= 1.4 km with steep local valley walls within 450 m) or border-inflowing tributaries (>= 1.6 km).
        /// Short 500-700 m flat-meadow stubs are retired.
        /// </summary>
        private int PlaceTributaries(int want, float density, bool[] river, int[] up, bool[] used, List<Creek> creeks, float half,
            ref int rejected, out int fromMouths)
        {
            int n = kTraceRes;
            var mouths = new List<int>();
            for (int c = 0; c < n * n; c++)
            {
                int p = m_TrParent[c];
                if (!river[c] && !used[c] && p >= 0 && river[p] && m_TrAcc[c] >= (density >= 1.5f ? 26 : 45))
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
            int remaining = Math.Max(0, want - creeks.Count);
            if (remaining <= 0)
            {
                return 0;
            }
            return PlaceCreeks(mouths, remaining, many ? 850f : 1500f, many ? 1000f : 1200f, null, "tributary", river, up, used, creeks, half, ref rejected,
                minAcc: 3, reqRelief: many ? 26f : 30f, reqUpRise: many ? 17f : 20f, allowFlowsIn: true, minBorderAcc: 6);
        }

        /// <summary>
        /// BuildTributaries pass 2: a river rising at a steep mountain spring gathers canyon head streams in its first
        /// 1.5 km (requires strong immediate valley relief >= 40 m within 450 m, never flat meadow).
        /// </summary>
        private int PlaceHeadStreams(float density, bool[] river, int[] up, bool[] used, List<Creek> creeks, float half,
            ref int rejected, out int headCand)
        {
            int n = kTraceRes;
            int heads = 0;
            headCand = -1;
            if (m_RvSpring && !m_RvLakeHead && !m_RvHollowHead)
            {
                int headWant = density >= 1.5f ? 2 : density >= 1f ? 1 : 0;
                var hm = new List<int>();
                for (int c = 0; c < n * n; c++)
                {
                    int p = m_TrParent[c];
                    if (river[c] || used[c] || p < 0 || !river[p] || m_TrAcc[c] < 10)
                    {
                        continue;
                    }
                    float x = -half + (c % n + 0.5f) * kTraceCell, z = -half + (c / n + 0.5f) * kTraceCell;
                    if (InMap(x, z, 400f) && AlongRiver(x, z) - m_RvS[0] < 1500f)
                    {
                        hm.Add(c);
                    }
                }
                headCand = hm.Count;
                heads = PlaceCreeks(hm, headWant, 400f, 800f, null, "head stream", river, up, used, creeks, half, ref rejected,
                    minAcc: 5, reqRelief: 40f, reqUpRise: 26f, allowFlowsIn: false, minBorderAcc: 60);
            }
            return heads;
        }

        /// <summary>BuildTributaries pass 3: Order-3 side streams joining major branches and long tributaries (>= 2.4 km).</summary>
        private int PlaceSideStreams(int mains, float density, ref Rng rng, bool[] river, int[] up, bool[] used, List<Creek> creeks, float half,
            ref int rejected)
        {
            int n = kTraceRes;
            int sides = 0;
            bool many = density >= 1.5f;
            for (int t = 0; t < mains; t++)
            {
                Creek parent = creeks[t];
                if (parent.Cells == null || parent.Cells.Count < 8)
                {
                    continue;
                }
                float len = CreekLength(parent);
                int sw = parent.IsMajorBranch
                    ? (many ? (len >= 2200f ? 2 : 1) : (len >= 2600f ? 1 : 0))
                    : (many ? (len >= 2400f ? 1 : 0) : (len >= 3400f && rng.NextFloat() < 0.7f * density ? 1 : 0));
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
                    if (k * kTraceCell < 500f || (count - k) * kTraceCell < 400f)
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
                        if (!mine[c] && m_TrParent[c] == pc && m_TrAcc[c] >= (many ? 16 : 24) && !river[c])
                        {
                            bool otherCore = false;
                            for (int oi = 0; oi < creeks.Count; oi++)
                            {
                                if (oi != t && creeks[oi].Cells != null && creeks[oi].CellSet(c))
                                {
                                    otherCore = true;
                                    break;
                                }
                            }
                            if (!otherCore)
                            {
                                sm.Add(c);
                            }
                        }
                    }
                }
                sides += PlaceCreeks(sm, sw, 750f, many ? 950f : 1100f, parent, $"side stream of branch {t + 1}", mine, up, used, creeks, half, ref rejected,
                    minAcc: 3, reqRelief: many ? 26f : 30f, reqUpRise: many ? 17f : 20f, allowFlowsIn: true, minBorderAcc: 6);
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
                MarkCreekUsed(cells, used);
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
                float r = Math.Max(rk, 64f) + Math.Max(ck.W[k], ck.W[k + 1]);
                float minX = Math.Min(ck.X[k], ck.X[k + 1]) - r, maxX = Math.Max(ck.X[k], ck.X[k + 1]) + r;
                float minZ = Math.Min(ck.Z[k], ck.Z[k + 1]) - r, maxZ = Math.Max(ck.Z[k], ck.Z[k + 1]) + r;
                if (maxX < -kEroHalf || minX > kEroHalf || maxZ < -kEroHalf || minZ > kEroHalf)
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

        private const int kWhyShort = 0, kWhyBlocked = 1, kWhyFarFromLine = 2, kWhyBackwater = 3, kWhyLittleFall = 4, kWhyTooDeep = 5, kWhyPerched = 6, kWhyLowSpring = 7, kWhyCount = 8;
        private int[] m_CkWhy = new int[kWhyCount];

        /// <summary>
        /// Real-Earth Yardstick valley-head spring check (matched to 12 real-Earth 14.3 km windows where headwater
        /// local p90 relief within 400 m has p25 = 35 m, median = 70 m): requires immediate steep valley walls within
        /// 450 m (p90 - h0 >= reqRelief) AND rising headwall directly behind the spring within 550 m (>= reqUpRise).
        /// Eliminates flat-meadow springs that merely sit 1.4 km away from a distant hill.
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
            // Local 450 m disc p90 relief (immediate valley walls, not a distant hill 1.5 km across a flat plain).
            int rad450 = Math.Max(1, (int)Math.Ceiling(450f / kTraceCell));
            var ring = new List<float>(96);
            int x0 = Math.Max(0, scx - rad450), x1 = Math.Min(n - 1, scx + rad450);
            int z0 = Math.Max(0, scz - rad450), z1 = Math.Min(n - 1, scz + rad450);
            for (int cz = z0; cz <= z1; cz += 2)
            {
                float qz = -half + (cz + 0.5f) * kTraceCell;
                for (int cx = x0; cx <= x1; cx += 2)
                {
                    float qx = -half + (cx + 0.5f) * kTraceCell;
                    float rx = qx - sx, rz = qz - sz;
                    if (rx * rx + rz * rz <= 460f * 460f)
                    {
                        ring.Add(m_TrH[cz * n + cx]);
                    }
                }
            }
            if (ring.Count < 4)
            {
                return false;
            }
            ring.Sort();
            float p90 = ring[(int)(0.90f * (ring.Count - 1))];
            relief = p90 - h0;
            if (relief < reqRelief)
            {
                return false;
            }
            // Immediate headwall rise along the upstream drainage tree or directly behind the spring (within 550 m).
            float upRise = 0f;
            int cur = up != null ? up[sc] : -1;
            float walk = 0f;
            int prev = sc;
            while (cur >= 0 && walk < 550f)
            {
                walk += PathStep(prev, cur);
                float d = m_TrH[cur] - h0;
                if (d > upRise) upRise = d;
                prev = cur;
                cur = up[cur];
            }
            float dl = MathF.Sqrt(dxDown * dxDown + dzDown * dzDown);
            if (dl > 1f)
            {
                float ux = -dxDown / dl, uz = -dzDown / dl;
                int rad = Math.Max(1, (int)Math.Ceiling(550f / kTraceCell));
                int ux0 = Math.Max(0, scx - rad), ux1 = Math.Min(n - 1, scx + rad);
                int uz0 = Math.Max(0, scz - rad), uz1 = Math.Min(n - 1, scz + rad);
                for (int cz = uz0; cz <= uz1; cz += 2)
                {
                    float qz = -half + (cz + 0.5f) * kTraceCell;
                    for (int cx = ux0; cx <= ux1; cx += 2)
                    {
                        float qx = -half + (cx + 0.5f) * kTraceCell;
                        float rx = qx - sx, rz = qz - sz;
                        if (rx * rx + rz * rz <= 550f * 550f && rx * ux + rz * uz >= 0.25f * MathF.Sqrt(rx * rx + rz * rz))
                        {
                            float d = m_TrH[cz * n + cx] - h0;
                            if (d > upRise) upRise = d;
                        }
                    }
                }
            }
            return upRise >= reqUpRise;
        }

        /// <summary>
        /// Verifies an on-map settled spring on actual post-valley/post-erosion Stage-A ground (CreekGround), catching
        /// springs that looked hilly on pre-valley m_TrH but sit inside a wide carved RiverValley floor.
        /// </summary>
        private bool CheckCreekSpringGround(float sx, float sz, float surf0, out float localRelief)
        {
            float h0 = Math.Max(CreekGround(sx, sz), surf0);
            var local = new float[16];
            float max1500 = h0;
            for (int i = 0; i < 8; i++)
            {
                float ang = i * (MathF.PI * 0.25f);
                float ca = MathF.Cos(ang), sa = MathF.Sin(ang);
                float h350 = CreekGround(sx + ca * 350f, sz + sa * 350f);
                float h500 = CreekGround(sx + ca * 500f, sz + sa * 500f);
                float h1200 = CreekGround(sx + ca * 1200f, sz + sa * 1200f);
                local[i] = h350;
                local[8 + i] = h500;
                if (h350 > max1500) max1500 = h350;
                if (h500 > max1500) max1500 = h500;
                if (h1200 > max1500) max1500 = h1200;
            }
            Array.Sort(local);
            localRelief = local[14] - h0; // ~p90 of local 350-500 m valley walls
            return localRelief >= 22f && (max1500 - h0) >= 30f;
        }

        /// <summary>Ground height along a creek course: Stage-A natural carved height inside the erosion halo, world height outside it.</summary>
        private float CreekGround(float x, float z)
        {
            if (Math.Abs(x) < kEroHalf && Math.Abs(z) < kEroHalf)
            {
                return NaturalCarvedHeight(x, z);
            }
            RiverSample rv = SampleRiver(x, z);
            return RiverCarve(ShapeWith(x, z, lod: false, bowls: true), rv);
        }

        private static int TraceCell(float v, float half) => Clamp((int)((v + half) / kTraceCell), 0, kTraceRes - 1);

        private static int CkCell(float v) => Clamp((int)((v + kEroHalf) / kCkCell), 0, kCkRes - 1);

        /// <summary>Stage A: true only when a head-lake rim lies within ~60 m (zero road/rail/start coupling).</summary>
        private bool Built(float x, float z)
        {
            if (m_HlMask == null)
            {
                return false;
            }
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    float px = x + dx * 60f, pz = z + dz * 60f;
                    // lake-head-fix: a creek cut through the head lake's rim drains it (the lake is planned first).
                    if (HeadLakeField(m_HlMask, px, pz) > 0.01f)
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
            bool flowsIn, float reqRelief, float reqUpRise, int[] up, bool isMajorBranch = false)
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
            int joinRvIdx = -1;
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
                joinRvIdx = bj;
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
                    c.IsMajorBranch = isMajorBranch;
                    c.JoinRvIndex = joinRvIdx;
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
            PruneChannelLoopsAndSpurs(xs, zs, isMajorBranch ? 115f : 85f, isMajorBranch ? 160f : 130f, 25f);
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
            float[] gg = null;
            int preTrimPts = 0;
            if (!flowsIn)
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
                int maxHeadTrim = Math.Min(24, (int)(cnt * 0.35f));
                float headSlopeLim = 0.065f;
                while (first < maxHeadTrim && first + win + 2 < cnt && (gg[first] - gg[first + win]) > headSlopeLim * kCreekStep * win)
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
                    preTrimPts = first;
                }
            }
            int wetN = int.MaxValue;
            float wetX = 0f, wetZ = 0f;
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
                if (f >= 0)
                {
                    if (wetInMap * kCreekStep < MinWetLen(minLen))
                    {
                        m_CkSeaRefused++;
                        return null;
                    }
                    // creek-sea-drain: the course is NOT cut. Its lower stretch (from f) stays the normal channel down to the river
                    // (it drains what the wet part brings, so no closed pool and no pond); only the wet part is probed in game.
                    wetX = px[f];
                    wetZ = pz[f];
                    wetN = f;
                }
            }
            Creek full = FitCourse(px, pz, riverSurf, jx, jz, jw, cells, half, minLen, flowsIn, reqRelief, reqUpRise, up, WaterTerminus.Channel, isMajorBranch, preTrimPts: preTrimPts);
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
        private int m_CkSeaRefused, m_CkSeaDrained;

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
            bool flowsIn, float reqRelief, float reqUpRise, int[] up, WaterTerminus terminus = WaterTerminus.Channel,
            bool isMajorBranch = false, bool fromLake = false, float lakeStartSurf = float.NaN, int preTrimPts = 0, float minRimS = -1f)
        {
            // Where the course is perched near its head, the spring moves down below that stretch (only for on-map springs, never lake outflows).
            bool headStep = !flowsIn && !fromLake;
            float sx0 = px[0], sz0 = pz[0];
            int origPts = px.Count + preTrimPts;
            int maxTotalCut = Math.Max(0, Math.Min(24, (int)(origPts * 0.35f)) - preTrimPts);
            List<float> origX = headStep ? new List<float>(px) : null, origZ = headStep ? new List<float>(pz) : null;
            int stepMoves = 0;
            int totalCut = 0;
            float stepFirst = 0f;
            // The creek's own cells with their catchment (the same on every attempt).
            var cellAcc = new Dictionary<int, int>();
            foreach (int c in cells)
            {
                cellAcc[c] = m_TrAcc[c];
            }
            for (int attempt = 0; ; attempt++)
            {
                Creek ck = Profile(px, pz, riverSurf, jx, jz, jw, CatchmentAlong(px, pz, cellAcc, half), headStep, flowsIn, terminus, isMajorBranch, fromLake, lakeStartSurf, minRimS, out int perched);
                if (ck != null && perched < 0)
                {
                    // Re-verify the final settled spring still sits inside a real local valley head (450 m relief):
                    // sliding downhill must NEVER strand a spring out on a flat green meadow!
                    if (!flowsIn && !fromLake)
                    {
                        int kDown = Math.Min(4, ck.N - 1);
                        if (!CheckCreekSpring(ck.X[0], ck.Z[0], ck.X[kDown] - ck.X[0], ck.Z[kDown] - ck.Z[0], up, half, reqRelief, reqUpRise, out float settledRelief)
                            || !CheckCreekSpringGround(ck.X[0], ck.Z[0], ck.Surf[0], out float groundRelief))
                        {
                            m_CkWhy[kWhyLowSpring]++;
                            return null;
                        }
                        ck.SpringRelief = Math.Min(settledRelief, groundRelief);
                        int hk = Math.Min(4, ck.N - 1);
                        float maxHeadBedSlope = 0.085f;
                        if (ck.N * kCreekStep < 500f && (ck.Bed[0] - ck.Bed[hk]) > maxHeadBedSlope * Math.Max(25f, Dist(ck.X[0], ck.Z[0], ck.X[hk], ck.Z[hk])))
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
                if (flowsIn || fromLake)
                {
                    // An inflowing branch or lake outflow cannot detach from the border/lake into a mid-map spring.
                    m_CkWhy[kWhyPerched]++;
                    return null;
                }
                bool atStep = headStep && m_HeadStepCut;
                int cut = perched + 2;
                if (totalCut + cut > maxTotalCut || (px.Count - cut) * kCreekStep < MinWetLen(minLen) || attempt >= 6)
                {
                    if (atStep)
                    {
                        // Moving the spring (further) would leave too short a creek: the course as it came in is fitted by the old
                        // rules alone (exactly what it gets without the flag).
                        m_HeadStepKept++;
                        Log($"creek head step: spring ({sx0:F0},{sz0:F0}) kept, step {m_HeadStepPct:P1} over 50 m at {m_HeadStepAt:F0} m, moving it would leave {(px.Count - cut) * kCreekStep:F0} m (after {stepMoves} move(s))");
                        headStep = false;
                        stepMoves = 0;
                        totalCut = 0;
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
                totalCut += cut;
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
        private Creek Profile(List<float> px, List<float> pz, float riverSurf, float jx, float jz, float jw, float[] area,
            bool headStep, bool flowsIn, WaterTerminus terminus, bool isMajorBranch, bool fromLake, float lakeStartSurf, float minRimS, out int perched)
        {
            int m = px.Count;
            perched = -1;
            m_HeadStepCut = false;

            var ck = new Creek
            {
                N = m, X = px.ToArray(), Z = pz.ToArray(), Bed = new float[m], Surf = new float[m], W = new float[m],
                FlowsIn = flowsIn, FromLake = fromLake, IsMajorBranch = isMajorBranch, Terminus = terminus
            };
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
            // Width first (same hydraulic geometry as the main river: W1 * A^0.4; major branches scale like real
            // rivers 15..46 m half-width with wide carved river valleys 190..460 m).
            ck.Reach = new float[m];
            ck.Side = new float[m];
            float maxW = isMajorBranch ? Clamp(0.75f * jw, 16f, 46f)
                : terminus == WaterTerminus.Channel ? Clamp(0.75f * jw, 12f, 36f) : 34f;
            float minW = isMajorBranch ? Math.Min(flowsIn ? 15f : 13f, maxW)
                : fromLake ? Math.Min(11f, maxW)
                : flowsIn ? Math.Min(Cs2Contract.kMinInflowingHalfWidth, maxW) : Math.Min(Cs2Contract.kMinPlayableHalfWidth, maxW);
            float big = SmoothStep(500f, 2200f, s[m - 1] - s[inStart]);
            for (int k = 0; k < m; k++)
            {
                float grow = SmoothStep(s[inStart], Math.Max(s[inStart] + 1f, s[m - 1]), s[k]);
                float byLength = (isMajorBranch ? 14f : (flowsIn || fromLake) ? Cs2Contract.kMinInflowingHalfWidth : 8.5f)
                    + (isMajorBranch ? 5f : 3f) * big + ((isMajorBranch ? 6f : 3.5f) + 4.5f * big) * grow;
                float fullW = Clamp(Math.Max(byLength, W1() * (float)Math.Pow(area[k], 0.4)), minW, maxW);
                if (terminus == WaterTerminus.Sea)
                {
                    float estuary = SmoothStep(s[m - 1] - 320f, s[m - 1], s[k]);
                    fullW = Math.Min(40f, fullW * (1f + 0.40f * estuary));
                }
                else if (terminus == WaterTerminus.Lake)
                {
                    float delta = SmoothStep(s[m - 1] - 200f, s[m - 1], s[k]);
                    fullW = Math.Min(34f, fullW * (1f + 0.25f * delta));
                }
                if (flowsIn || fromLake)
                {
                    if (fromLake)
                    {
                        // Gentle funnel mouth where the outlet stream leaves the lake.
                        float exitFlare = 1f - SmoothStep(0f, 120f, s[k]);
                        fullW = Math.Min(32f, fullW * (1f + 0.25f * exitFlare));
                    }
                    ck.W[k] = fullW;
                }
                else
                {
                    float headTaper = SmoothStep(0f, 220f, s[k]);
                    float minTipW = Math.Min(fullW, isMajorBranch ? 9.5f : 7.5f);
                    ck.W[k] = minTipW + (fullW - minTipW) * headTaper;
                }
                if (ck.Reach != null)
                {
                    float a35 = MathF.Pow(Math.Max(0.5f, area[k]), 0.35f);
                    float soft = 1f - HardnessAt(px[k], pz[k]);
                    if (isMajorBranch)
                    {
                        ck.Reach[k] = Clamp((145f + 165f * soft) * a35, 190f, 450f);
                        ck.Side[k] = Clamp(0.20f - 0.11f * soft, 0.08f, 0.21f);
                    }
                    else
                    {
                        ck.Reach[k] = Clamp((75f + 85f * soft) * a35, 95f, 280f);
                        ck.Side[k] = Clamp(0.24f - 0.13f * soft, 0.10f, 0.25f);
                    }
                }
            }

            // Water surface profile: sits naturally below ground (or starts at lakeStartSurf across the spillway rim for a lake outflow),
            // never rising downstream, smoothly joining riverSurf at the terminus.
            float sRim = 0f;
            int rimIndex = 0;
            if (fromLake)
            {
                float maxScanS = Math.Max(380f, minRimS > 0f ? minRimS + 150f : 380f);
                bool leftLake = false;
                for (int k = 0; k < m && s[k] <= maxScanS; k++)
                {
                    if (g[k] >= lakeStartSurf - 0.15f)
                    {
                        leftLake = true;
                    }
                    if (!leftLake || g[k] > lakeStartSurf - 0.35f)
                    {
                        sRim = s[k];
                        rimIndex = k;
                    }
                    else
                    {
                        break;
                    }
                }
                if (minRimS > sRim)
                {
                    sRim = minRimS;
                    while (rimIndex + 1 < m - 2 && s[rimIndex] < sRim)
                    {
                        rimIndex++;
                    }
                }
                sRim = Math.Max(75f, Math.Min(sRim, s[m - 1] - 120f));
                ck.RimIndex = Clamp(rimIndex, 0, Math.Max(0, m - 3));
                if (ck.Reach != null)
                {
                    // Cone-bound valley reach below a lake spillway so a deep downstream segment's radial valley cut
                    // never reaches backwards through the source lake's containing dam ridge and drains the lake.
                    for (int k = 0; k < m; k++)
                    {
                        float maxLakeReach = 28f + 0.58f * Math.Max(0f, s[k] - sRim);
                        if (ck.Reach[k] > maxLakeReach)
                        {
                            ck.Reach[k] = maxLakeReach;
                        }
                    }
                }
            }
            float Incision(int k) => fromLake
                ? (0.25f + 1.95f * SmoothStep(sRim + 10f, sRim + 100f, s[k]))
                : (isMajorBranch || flowsIn) ? 2.6f : (1.2f + 1.0f * SmoothStep(0f, 500f, s[k]));
            var inCh = new bool[m];
            for (int k = 0; k < m; k++)
            {
                inCh[k] = InChannel(px[k], pz[k], 15f);
            }
            ck.Surf[0] = fromLake ? lakeStartSurf : (g[0] - Incision(0));
            float minGrade = (isMajorBranch || flowsIn || fromLake) ? 0.0010f : 0.002f;
            for (int k = 1; k < m; k++)
            {
                float maxNext = ck.Surf[k - 1] - minGrade * (s[k] - s[k - 1]);
                if (fromLake && s[k] <= sRim + 10f)
                {
                    // Inside the lake's submerged outlet neck & across the entire spillway sill (until ground drops
                    // below lakeStartSurf on the downstream side): hold lake surface level so RunHydrology never drains
                    // or splits the source lake.
                    ck.Surf[k] = lakeStartSurf - 0.0008f * s[k];
                }
                else
                {
                    ck.Surf[k] = Math.Min(maxNext, inCh[k] ? float.MaxValue : g[k] - Incision(k));
                }
            }
            float bankSpan = terminus == WaterTerminus.Sea ? 110f : terminus == WaterTerminus.Lake ? 70f : jw + 25f;
            if (terminus == WaterTerminus.Channel && ck.Surf[m - 1] < riverSurf - 0.5f)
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
            float rampReach = terminus == WaterTerminus.Channel ? 400f : 260f;
            int k400 = m - 1;
            float minRampS = fromLake ? sRim + 20f : 0f;
            while (k400 > 0 && s[k400 - 1] > minRampS && s[m - 1] - s[k400] < rampReach + bankSpan)
            {
                k400--;
            }
            float rampRun = Math.Max(100f, s[m - 1] - s[k400] - bankSpan);
            float maxDrop = terminus == WaterTerminus.Channel ? 0.10f : 0.14f;
            float drop = Clamp((g[k400] - Incision(k400) - riverSurf) / rampRun, 0.01f, maxDrop);
            for (int k = m - 1; k >= k400; k--)
            {
                float aboveBank = Math.Max(0f, s[m - 1] - s[k] - bankSpan);
                if (Dist(px[k], pz[k], jx, jz) <= bankSpan)
                {
                    aboveBank = 0f;
                }
                else if (terminus == WaterTerminus.Channel)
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
            if (terminus == WaterTerminus.Sea || terminus == WaterTerminus.Lake)
            {
                // Clamp surface >= terminus level so water never dips below sea or lake level.
                for (int k = 0; k < m; k++)
                {
                    if (ck.Surf[k] < riverSurf)
                    {
                        ck.Surf[k] = riverSurf;
                    }
                }
            }
            for (int k = 1; k < m; k++)
            {
                if (ck.Surf[k] > ck.Surf[k - 1])
                {
                    ck.Surf[k] = ck.Surf[k - 1];
                }
            }
            if (fromLake && ck.Surf[0] < lakeStartSurf - 0.6f)
            {
                m_CkWhy[kWhyPerched]++;
                return null;
            }
            // River-like channel depth (2.2-4.0 m, easing from 1.8 m at a mountain spring tip) so CS2 renders
            // deep, rich blue-green water instead of a shallow muddy brown ditch.
            for (int k = 0; k < m; k++)
            {
                float fullDeep = Clamp(2f * ck.W[k] / 7.5f, isMajorBranch ? 2.8f : 2.2f, isMajorBranch ? 4.8f : 4.0f);
                float headEase = (flowsIn || fromLake) ? 1f : SmoothStep(0f, 160f, s[k]);
                float deep = 1.8f + (fullDeep - 1.8f) * headEase;
                ck.Bed[k] = ck.Surf[k] - deep;
                if (fromLake && s[k] <= sRim + 40f)
                {
                    ck.Bed[k] = Math.Min(ck.Bed[k], ck.Surf[k] - Math.Max(2.6f, fullDeep));
                }
                if (Dist(px[k], pz[k], jx, jz) <= bankSpan || (terminus != WaterTerminus.Channel && ck.Surf[k] <= riverSurf + 0.35f))
                {
                    float mouthDeep = terminus == WaterTerminus.Sea ? Math.Max(3.0f, fullDeep) : Math.Max(2.4f, fullDeep);
                    ck.Bed[k] = Math.Min(ck.Bed[k], riverSurf - mouthDeep);
                }
                else if (terminus == WaterTerminus.Channel)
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
            if (terminus == WaterTerminus.Sea || terminus == WaterTerminus.Lake)
            {
                // Mark freshwater end where water meets sea/lake level so sources & probes stop cleanly above the mouth.
                // Require at least 500 m (20 * 25 m) of real freshwater run (350 m for lake outflows).
                int wetCut = m - 1;
                while (wetCut > 0 && ck.Surf[wetCut] <= riverSurf + 0.35f)
                {
                    wetCut--;
                }
                int minFreshPts = fromLake ? 14 : 20;
                if (wetCut - inStart < minFreshPts)
                {
                    m_CkWhy[kWhyShort]++;
                    return null;
                }
                ck.Wet = wetCut;
            }
            float minFall = (flowsIn || fromLake) ? 3.5f : 10f;
            if (ck.Surf[inStart] - ck.Surf[m - 1] < minFall)
            {
                m_CkWhy[kWhyLittleFall]++;
                return null;
            }
            // Not down a cliff: steeper than 15 % over 50 m inside the playable map the game's water runs off.
            int steep = -1;
            int profileEnd = terminus == WaterTerminus.Channel ? m : Math.Min(m, ck.Wet + 2);
            for (int k = inStart; k + 2 < profileEnd; k++)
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
                for (int k = 0; k + 2 < profileEnd && s[k] <= kHeadStepZone; k++)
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
            // Valley incision cap: major branching rivers carve wide real river valleys (up to 36 m through spurs,
            // like the main river), lake outflows & tributaries cut cleanly through minor spurs (up to 24 / 22 m).
            float maxCut = isMajorBranch ? 36f : fromLake ? 24f : 22f;
            for (int k = inStart; k < profileEnd; k++)
            {
                if (!inCh[k] && InMap(px[k], pz[k], 0f) && g[k] - Incision(k) - ck.Surf[k] > maxCut)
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
            // Skip the submerged lake neck on lake outflows (the lake itself lies on both sides!).
            for (int k = inStart; k < profileEnd; k++)
            {
                if (!InMap(px[k], pz[k], 40f) || InChannel(px[k], pz[k], 60f))
                {
                    continue;
                }
                if (fromLake && s[k] <= sRim + 135f)
                {
                    continue;
                }
                if (terminus != WaterTerminus.Channel && (ck.Surf[k] <= riverSurf + 0.5f || Dist(px[k], pz[k], jx, jz) <= bankSpan + 45f))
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
        /// Curves the final approach (last ~380-460 m on long branches, ~240 m on shorter creeks) smoothly into the
        /// parent channel at an acute downstream Y-angle (~35 deg) so confluences look like sweeping natural river
        /// merges even from full-map view, never hitting the parent at a near-90-degree T-junction.
        /// </summary>
        private static void CurveConfluenceDownstream(List<float> xs, List<float> zs, float jx, float jz, float ptx, float ptz)
        {
            int n = xs.Count;
            if (n < 4 || ptx * ptx + ptz * ptz < 0.25f)
            {
                return;
            }
            xs[n - 1] = jx;
            zs[n - 1] = jz;
            // Measure total polyline length so long branches sweep gracefully over ~420 m while short creeks curve over ~240 m.
            float totalLen = 0f;
            for (int i = 1; i < n; i++)
            {
                totalLen += Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }
            float wantArc = Clamp(0.28f * totalLen, 220f, 440f);
            float wantSpan = Clamp(0.75f * wantArc, 165f, 340f);
            float maxArc = wantArc + 220f;
            int k0 = n - 1, k120 = n - 1;
            float acc = 0f, acc120 = 0f;
            while (k0 > 2 && acc < maxArc && (acc < wantArc || Dist(xs[k0], zs[k0], jx, jz) < wantSpan))
            {
                acc += Dist(xs[k0], zs[k0], xs[k0 - 1], zs[k0 - 1]);
                k0--;
            }
            while (k120 > 0 && acc120 < 140f)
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
            float cosAng = (dx * ptx + dz * ptz) / span;
            float dx120 = jx - xs[k120], dz120 = jz - zs[k120];
            float span120 = MathF.Sqrt(dx120 * dx120 + dz120 * dz120);
            float cos120 = span120 > 10f ? (dx120 * ptx + dz120 * ptz) / span120 : cosAng;
            float dxl = jx - xs[n - 2], dzl = jz - zs[n - 2];
            float spanl = MathF.Sqrt(dxl * dxl + dzl * dzl);
            float cosLast = spanl > 5f ? (dxl * ptx + dzl * ptz) / spanl : cosAng;
            // Natural dendritic confluences vary freely across ~25-72 deg depending on local valley terrain.
            // Leave any natural acute arrival (<= 70 deg, cos >= 0.34) untouched so every junction keeps its own
            // terrain-driven angle; only gently curve truly perpendicular/barbed (> 70 deg) approaches.
            if (cosAng >= 0.34f && cos120 >= 0.34f && cosLast >= 0.28f)
            {
                return;
            }
            float nx = -ptz, nz = ptx;
            float side = (p0x - jx) * nx + (p0z - jz) * nz >= 0f ? 1f : -1f;
            float nsx = side * nx, nsz = side * nz;
            // Vary the target arrival angle naturally across ~38-64 deg based on the valley's own approach geometry
            // (closer to 60 deg for steeper cross-valleys, closer to 40 deg for oblique valleys) — never one fixed stamp.
            float approach = Clamp((cosAng + 0.5f) / 0.85f, 0f, 1f);
            float hashJitter = MathF.Abs(MathF.Sin(jx * 0.0037f + jz * 0.0053f)) * 10f - 5f;
            float targetDeg = Clamp(62f - 20f * approach + hashJitter, 36f, 66f);
            float rad = targetDeg * MathF.PI / 180f;
            float ct = MathF.Cos(rad), st = MathF.Sin(rad);
            float arm = Clamp(0.68f * span, 85f, 250f);
            float p1x = jx + arm * (-ct * ptx + st * nsx);
            float p1z = jz + arm * (-ct * ptz + st * nsz);
            xs.RemoveRange(k0 + 1, n - 1 - k0);
            zs.RemoveRange(k0 + 1, n - 1 - k0);
            const int kSteps = 12;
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
                if (d < w + 16f)
                {
                    float g = SmoothStep(w + 4f, w + 16f, d);
                    if (g < gate) gate = g;
                }
            }
            return gate;
        }

        /// <summary>Smooth 0..1 pitFill fade beside any creek channel (0 inside channel + 1 m, 1 past w + 16 m).</summary>
        private float CreekPitGate(float x, float z)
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
                if (d < w + 16f)
                {
                    float g = SmoothStep(w + 1f, w + 16f, d);
                    if (g < gate) gate = g;
                }
            }
            return gate;
        }

        /// <summary>Nearest creek channel within `reach` of the channel's edge: its level (sea-relative) there, else NaN.</summary>
        internal float CreekSurfaceAt(float x, float z, float reach) => CreekSurfaceAt(x, z, reach, out _);

        internal float CreekSurfaceAt(float x, float z, float reach, out bool lakeCoupled)
        {
            lakeCoupled = false;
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
                    lakeCoupled = (ck.FromLake && k <= ck.RimIndex + 2)
                        || (ck.Terminus == WaterTerminus.Lake && k >= ck.N - 8);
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
                if (!ck.FlowsIn || x < ck.MinX - 520f || x > ck.MaxX + 520f || z < ck.MinZ - 520f || z > ck.MaxZ + 520f)
                {
                    continue;
                }
                for (int k = 0; k + 1 < ck.N; k++)
                {
                    // Skip segments completely deep inside the playable square.
                    if (Math.Abs(ck.X[k]) < kHalf - 520f && Math.Abs(ck.Z[k]) < kHalf - 520f
                        && Math.Abs(ck.X[k + 1]) < kHalf - 520f && Math.Abs(ck.Z[k + 1]) < kHalf - 520f)
                    {
                        continue;
                    }
                    float d = SegDist(ck, k, x, z, out float u);
                    float w = ck.W[k] + (ck.W[k + 1] - ck.W[k]) * u;
                    if (widen > 0f && w < Cs2Contract.kMinBackdropHalfWidth)
                    {
                        w += (Cs2Contract.kMinBackdropHalfWidth - w) * widen;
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
                    if (widen > 0f && w < Cs2Contract.kMinBackdropHalfWidth)
                    {
                        w += (Cs2Contract.kMinBackdropHalfWidth - w) * widen;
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
            if (m_CkGrid == null || Math.Abs(x) > kEroHalf || Math.Abs(z) > kEroHalf)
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
            // Metric: the worst head step of any on-map spring creek (steepest bed fall over 50 m within 300 m of the spring).
            float worstStep = 0f;
            foreach (Creek ck in m_Creeks)
            {
                int kStart = ck.FromLake ? Math.Min(ck.RimIndex, Math.Max(0, ck.N - 3)) : 0;
                float sAcc = 0f;
                for (int k = kStart; k + 2 < ck.N && sAcc <= kHeadStepZone; k++)
                {
                    float d1 = Dist(ck.X[k], ck.Z[k], ck.X[k + 1], ck.Z[k + 1]);
                    if (InMap(ck.X[k], ck.Z[k], 0f) && InMap(ck.X[k + 2], ck.Z[k + 2], 0f))
                    {
                        float d50 = Math.Max(1f, d1 + Dist(ck.X[k + 1], ck.Z[k + 1], ck.X[k + 2], ck.Z[k + 2]));
                        worstStep = Math.Max(worstStep, (ck.Bed[k] - ck.Bed[k + 2]) / d50);
                    }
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
                if (ck.FromLake)
                {
                    // Lake outflow: place the driving flow source right at the lake spillway rim where water leaves the lake.
                    int rimK = Clamp(ck.RimIndex, Math.Min(2, ck.N - 3), Math.Max(0, ck.N - 3));
                    for (int k = rimK; k <= Math.Min(rimK + 6, ck.N - 3); k++)
                    {
                        if (ck.Surf[0] - ck.Surf[k] <= 0.45f)
                        {
                            rimK = k;
                        }
                    }
                    srcIdx = rimK;
                }
                else if (ck.FlowsIn)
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
                bool steepTorrent = !ck.FlowsIn && !ck.FromLake && avgSlope > 0.015f;
                float srcLevel = sea + ck.Surf[srcIdx] + (ck.FromLake ? 0.35f : (ck.IsMajorBranch || ck.FlowsIn) ? 0.65f : steepTorrent ? 0.75f : 0.55f);
                float wantR = (ck.IsMajorBranch || ck.FlowsIn) ? Math.Max(1.6f * ck.W[srcIdx], 32f)
                    : ck.FromLake ? Math.Max(1.3f * ck.W[srcIdx], 22f)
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
                // Sustain flow along long creeks (> 1.1-1.8 km) so deep blue-green water never thins out halfway down.
                float sustainStep = (ck.FromLake || ck.IsMajorBranch) ? 1100f : 1800f;
                float runSinceSrc = 0f;
                for (int k = srcIdx + 1; k < ck.N - 12 && k < ck.Wet - 6; k++)
                {
                    runSinceSrc += Dist(ck.X[k - 1], ck.Z[k - 1], ck.X[k], ck.Z[k]);
                    if (runSinceSrc < sustainStep || !InMap(ck.X[k], ck.Z[k], 250f))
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
