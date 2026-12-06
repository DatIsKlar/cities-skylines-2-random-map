using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    /// <summary>
    /// Builds a playable and a world heightmap for one seed and style, fitted around the connections and starting
    /// tiles.
    ///
    /// Pipeline: style shape (noise, metres above sea) -> starting area made dry and gentle -> river channel -> fit to
    /// constraints -> hydrology (sea, lakes, filled pits) -> resources and forest. Every stage after the shape runs on
    /// a 1024 control grid (14 m cells) and is sampled bilinearly at the full 4096 resolution.
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        public const int kCtrlRes = 1024;
        private const float kHalf = GenRequest.kPlayableHalf;
        private const float kCtrlCell = 2f * kHalf / kCtrlRes;

        private readonly GenRequest m_Req;
        private readonly GenResult m_Out;
        private readonly StyleParams m_P;

        private readonly Noise m_NWarpX, m_NWarpZ, m_NCont, m_NPlains, m_NHills, m_NMask, m_NRidge,
            m_NMicro, m_NRiver, m_NBowl, m_NFert, m_NOre, m_NOil, m_NGround, m_NForest, m_NPlateau;

        // Control grid fields (kCtrlRes^2).
        private float[] m_StartMask;
        private float[] m_StartDist;
        private float[] m_GroundW, m_GroundT;
        private float[] m_ElevW, m_ElevCap;
        private float[] m_TunnelW, m_TunnelFloor;
        private float[] m_WaterW, m_WaterCap;
        private float[] m_RoadMask;
        /// <summary>
        /// Lowest level (above sea) of a net in a shallow cutting within 26 m, float.MaxValue elsewhere: no lake rises
        /// over it.
        /// </summary>
        private float[] m_CutFloor;

        private TerrainGenerator(GenRequest req)
        {
            m_Req = req;
            m_Out = new GenResult();
            var rng = new Rng(req.m_Seed);
            m_NWarpX = new Noise(rng.NextSeed());
            m_NWarpZ = new Noise(rng.NextSeed());
            m_NCont = new Noise(rng.NextSeed());
            m_NPlains = new Noise(rng.NextSeed());
            m_NHills = new Noise(rng.NextSeed());
            m_NMask = new Noise(rng.NextSeed());
            m_NRidge = new Noise(rng.NextSeed());
            m_NMicro = new Noise(rng.NextSeed());
            m_NRiver = new Noise(rng.NextSeed());
            m_NBowl = new Noise(rng.NextSeed());
            m_NFert = new Noise(rng.NextSeed());
            m_NOre = new Noise(rng.NextSeed());
            m_NOil = new Noise(rng.NextSeed());
            m_NGround = new Noise(rng.NextSeed());
            m_NForest = new Noise(rng.NextSeed());
            m_NPlateau = new Noise(req.m_Seed ^ 0x51A7E);
            m_Out.m_Region = Biomes.Resolve(req.m_Region, req.m_Seed);
            m_Out.m_Biome = Biomes.Get(m_Out.m_Region);
            m_P = StyleParams.Create(req, ref rng, m_Out.m_Biome);
            InitCoasts();
            InitLandforms();
            RegionChoice reg = m_Out.m_Region;
            if (reg == RegionChoice.Boreal || reg == RegionChoice.Subarctic || reg == RegionChoice.Fjords)
            {
                var irng = new Rng(req.m_Seed ^ 0x1CE);
                double flow = irng.Range(0f, (float)Math.PI);
                m_BowlStretch = 1.9f;
                m_BowlCos = (float)Math.Cos(flow);
                m_BowlSin = (float)Math.Sin(flow);
            }
            m_Out.m_Style = m_P.m_Style;
            m_Out.m_Recipe = m_P.m_Recipe;
        }

        public static GenResult Generate(GenRequest req)
        {
            var gen = new TerrainGenerator(req);
            gen.Run();
            return gen.m_Out;
        }

        /// <summary>Optional: every log line as written (Preview LIVE_LOG=1, to see where a map hangs).</summary>
        public static Action<string> LiveLog;

        private void Log(string line)
        {
            m_Out.m_Log.Add(line);
            LiveLog?.Invoke(line);
        }

        /// <summary>
        /// Log speed lines (self-test sets it; Preview PERF=1): CPUs and thread pool, a one-thread calibration of noise
        /// and of a playable pixel, and how parallel the two big passes run. Tells Mono slowness from thread
        /// starvation.
        /// </summary>
        public static bool Calibrate;

        /// <summary>Parallel.For over rows, logging wall time, the summed row work and how many threads took part.</summary>
        private void ParallelRows(string stage, int rows, Action<int> body)
        {
            long busy = 0;
            var threads = new System.Collections.Concurrent.ConcurrentDictionary<int, byte>();
            long t0 = Stopwatch.GetTimestamp();
            Parallel.For(0, rows, r =>
            {
                long a = Stopwatch.GetTimestamp();
                body(r);
                System.Threading.Interlocked.Add(ref busy, Stopwatch.GetTimestamp() - a);
                threads.TryAdd(System.Threading.Thread.CurrentThread.ManagedThreadId, 0);
            });
            double wall = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            double work = busy * 1000.0 / Stopwatch.Frequency;
            Log($"perf {stage}: {wall:F0} ms wall, {work:F0} ms of row work on {threads.Count} threads = {work / Math.Max(1.0, wall):F1}x parallel");
        }

        private void Run()
        {
            var sw = Stopwatch.StartNew();
            if (Calibrate)
            {
                System.Threading.ThreadPool.GetMinThreads(out int minW, out int minIo);
                System.Threading.ThreadPool.GetMaxThreads(out int maxW, out int maxIo);
                Log($"perf cpu: {Environment.ProcessorCount} logical processors; thread pool min {minW}/{minIo}, max {maxW}/{maxIo}; " +
                    $"runtime {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
            }
            Log($"style {m_P.m_Style} ({m_P.m_Recipe}), seed {m_Req.m_Seed}, sea level {m_Req.m_SeaLevel:F1}, " +
                $"height range {m_Req.m_MinHeight:F0}..{m_Req.m_MaxHeight:F0}, {m_Req.m_Constraints.Count} constraint segments, " +
                $"{m_Req.m_StartAreas.Count} start tiles");
            Log(m_P.Describe());

            BuildInlets();
            if (m_P.m_River)
            {
                TraceRiver();
                Log($"river traced {sw.ElapsedMilliseconds} ms");
            }
            UseCoreAsSite();
            if (m_Req.m_ChooseStart)
            {
                ChooseStartTiles();
                Log($"starting tiles chosen {sw.ElapsedMilliseconds} ms");
            }
            BuildTrendField();
            BuildStartFields();
            BuildConstraintFields();
            if (m_Req.m_OwnConnections)
            {
                // Routes are planned on the natural terrain, then the terrain is fitted to them.
                PlanConnections();
                BuildTrendField();
                BuildStartFields();
                BuildConstraintFields();
            }
            Log($"control fields {sw.ElapsedMilliseconds} ms");
            BuildErosion();
            Log($"erosion {sw.ElapsedMilliseconds} ms");
            if (m_P.m_River)
            {
                BuildTributaries();
                Log($"tributaries {sw.ElapsedMilliseconds} ms");
            }

            // The smooth noise layers on a node grid (LayerCache.cs), interpolated by the playable pass.
            float lcell = 2f * kHalf / kLNodes;
            BuildLayers(-kHalf, lcell, lod: false, skipInside: 0f);
            Log($"layer cache {sw.ElapsedMilliseconds} ms");
            if (Calibrate)
            {
                // One thread: cost of a noise sample and a whole playable pixel (.NET 8 offline: ~11 ns, ~500 ns).
                var cal = Stopwatch.StartNew();
                float sink = 0f;
                for (int i = 0; i < 2000000; i++)
                {
                    sink += m_NHills.Sample(i * 0.0137f, i * 0.0071f);
                }
                double nsSample = cal.Elapsed.TotalMilliseconds * 1e6 / 2000000;
                cal.Restart();
                for (int xi = 0; xi < 65536; xi++)
                {
                    sink += FinalHeight(-kHalf + ((xi % 4096) + 0.5f) * 3.5f, -kHalf + ((xi / 4096) * 256 + 0.5f) * 3.5f, false);
                }
                double nsExact = cal.Elapsed.TotalMilliseconds * 1e6 / 65536;
                cal.Restart();
                var cb = new LayerBuffers();
                for (int xi = 0; xi < 65536; xi++)
                {
                    float x = -kHalf + ((xi % 4096) + 0.5f) * 3.5f, z = -kHalf + ((xi / 4096) * 256 + 0.5f) * 3.5f;
                    if (xi % 4096 == 0)
                    {
                        LayerRow(-kHalf, lcell, z, cb.Row);
                    }
                    LayerPixel(cb.Row, -kHalf, lcell, x, cb.L);
                    sink += FinalHeight(x, z, false, cb.L);
                }
                Log($"perf calibration: Noise.Sample {nsSample:F1} ns, FinalHeight {nsExact:F0} ns/px, from the layer cache " +
                    $"{cal.Elapsed.TotalMilliseconds * 1e6 / 65536:F0} ns/px, on one thread (offline .NET 8 on this PC: 10.9 ns, 500 ns) [{sink:F0}]");
            }

            int res = m_Req.m_Resolution;
            var heights = new float[res * res];
            float sea = m_Req.m_SeaLevel;
            float lo = m_Req.m_MinHeight + 0.5f;
            float hi = m_Req.m_MaxHeight - 0.5f;
            float step = 2f * kHalf / res;

            using (var buffers = new System.Threading.ThreadLocal<LayerBuffers>(() => new LayerBuffers()))
            {
                ParallelRows("playable heights", res, zi =>
                {
                    LayerBuffers b = buffers.Value;
                    float z = -kHalf + (zi + 0.5f) * step;
                    LayerRow(-kHalf, lcell, z, b.Row);
                    int row = zi * res;
                    for (int xi = 0; xi < res; xi++)
                    {
                        float x = -kHalf + (xi + 0.5f) * step;
                        LayerPixel(b.Row, -kHalf, lcell, x, b.L);
                        float h = FinalHeight(x, z, lod: false, b.L);
                        h += sea;
                        heights[row + xi] = h < lo ? lo : (h > hi ? hi : h);
                    }
                });
            }
            Log($"playable heights {sw.ElapsedMilliseconds} ms");

            // Diagnostics: where the ground under a creek moved after the creek was fitted to it.
            if (DebugRiver && m_Creeks != null)
            {
                for (int t = 0; t < m_Creeks.Count; t++)
                {
                    Creek ck = m_Creeks[t];
                    float worst = 0f;
                    int wk = 0;
                    for (int k = 0; k < ck.N; k++)
                    {
                        float d = FinalHeight(ck.X[k], ck.Z[k], false) - ck.Bed[k];
                        if (d < worst) { worst = d; wk = k; }
                    }
                    float ecx = (ck.X[wk] + kHalf) / kCtrlCell - 0.5f, ecz = (ck.Z[wk] + kHalf) / kCtrlCell - 0.5f;
                    {
                        float X = ck.X[wk], Z = ck.Z[wk];
                        RiverSample rv = SampleRiver(X, Z);
                        float a = ShapeWith(X, Z, false, rv, true, null), b = TrendBesideRiver(X, Z, a, rv);
                        float c = b - (m_Erosion != null ? Bilinear(m_Erosion, ecx, ecz) : 0f);
                        float d = RiverCarve(c, rv), e = RavineCarve(X, Z, d), f = CreekCarve(X, Z, e);
                        Log($"DBG   stages: shape {a:F1}, trend {b:F1}, eroded {c:F1}, river carve {d:F1}, ravine {e:F1}, creek {f:F1}, final {FinalHeight(X, Z, false):F1}; river d {rv.m_D:F0}");
                    }
                    Log($"DBG creek {t + 1}: final ground lowest {-worst:F1} m under its bed at ({ck.X[wk]:F0},{ck.Z[wk]:F0}), fitted to {ck.G[wk]:F1}, bed {ck.Bed[wk]:F1}");
                }
            }

            // Diagnostics (Preview: DEBUG_RIVER=1 DBG_SEG="x0 z0 x1 z1"): the height pipeline's stages along a segment.
            if (DebugRiver && Environment.GetEnvironmentVariable("DBG_SEG") is string seg)
            {
                string[] q = seg.Split(' ');
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                float ax = float.Parse(q[0], ci), az = float.Parse(q[1], ci), bx = float.Parse(q[2], ci), bz = float.Parse(q[3], ci);
                for (int k = 0; k <= 16; k++)
                {
                    float x = ax + (bx - ax) * k / 16f, z = az + (bz - az) * k / 16f;
                    RiverSample rv = SampleRiver(x, z);
                    float shaped = ShapeWith(x, z, false, rv);
                    float trended = TrendBesideRiver(x, z, shaped, rv);
                    Log($"DBG seg {k}: natural {Shape(x, z, lod: false, river: false):F1}, with the river's valley {shaped:F1}, " +
                        $"with road trends {trended:F1}, river cut {RiverCarve(trended, rv):F2}, final {FinalHeight(x, z, false):F2}; " +
                        $"river d {rv.m_D:F1} w {rv.m_W:F1} surface {rv.m_Surface:F2} gorge {rv.m_Gorge:F2} head {rv.m_Head:F2}" +
                        (m_HlMask != null ? $", head lake mask {HeadLakeField(m_HlMask, x, z):F2} deep {HeadLakeField(m_HlDeep, x, z):F2}" : ""));
                }
            }
            RunHydrology(heights, res);
            Log($"hydrology {sw.ElapsedMilliseconds} ms: {m_Out.m_Lakes.Count} lake sources");

            m_Out.m_Resolution = res;
            m_Out.m_Heights = heights;

            LogCoasts();
            BuildResources(heights, res);
            Log($"resources {sw.ElapsedMilliseconds} ms");

            if (m_Req.m_WorldResolution > 0)
            {
                BuildWorld(heights, res);
                Log($"world map {sw.ElapsedMilliseconds} ms");
            }
            m_Layers = null;
        }

        // ------------------------------------------------------------------ height function

        /// <summary> The road trend (ApplyTrend), but never lowering the land beside a river below its floodplain (the
        /// water was set on the old land, so the river would stand over its banks). Full within 150 m of the channel,
        /// gone at 450 m. </summary>
        private float TrendBesideRiver(float x, float z, float h, in RiverSample river)
        {
            float t = ApplyTrend(x, z, h);
            if (t < h && m_BankW != null)
            {
                // From the smooth fields (BuildValleyField), not the nearest river piece, which jumped between levels
                // at bends.
                float fx = Clamp((x + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1);
                float fz = Clamp((z + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1);
                float w = BilinearN(m_BankW, kTraceRes, fx, fz);
                if (w > 1e-3f)
                {
                    float floor = Math.Min(h, BilinearN(m_BankWL, kTraceRes, fx, fz) / w);
                    if (t < floor)
                    {
                        t += (floor - t) * Math.Min(1f, w);
                    }
                }
            }
            return t;
        }

        /// <summary>L: the layer cache's values at this point (ShapeWith), or null.</summary>
        private float FinalHeight(float x, float z, bool lod, float[] L = null)
        {
            RiverSample river = SampleRiver(x, z);
            float h = TrendBesideRiver(x, z, ShapeWith(x, z, lod, river, true, L), river);
            float cx = (x + kHalf) / kCtrlCell - 0.5f;
            float cz = (z + kHalf) / kCtrlCell - 0.5f;
            if (m_Erosion != null && Math.Abs(x) < kHalf && Math.Abs(z) < kHalf)
            {
                h -= Bilinear(m_Erosion, cx, cz);
            }

            float s = Bilinear(m_StartMask, cx, cz);
            if (s > 0f)
            {
                h += (StartTarget(h) - h) * s;
            }

            h = CreekCarve(x, z, RavineCarve(x, z, RiverCarve(h, river)));
            float carved = h;

            float gw = Bilinear(m_GroundW, cx, cz);
            if (gw > 0f)
            {
                float t = Bilinear(m_GroundT, cx, cz);
                h += (t - h) * gw;
            }
            // Bridge clearance and tunnel cover give way only on an at-grade road's own footprint, not its whole blend
            // zone, or mountains stay above decks. Cover first, clearance last, so a viaduct leaving a tunnel mouth
            // stays clear.
            float onRoad = Bilinear(m_RoadMask, cx, cz);
            if (m_P.m_River && gw > 0f)
            {
                // A road's blend zone may not fill the river (an avenue beside it raised the channel and left it dry).
                // Only the road's own footprint (a crossing at grade) may dam it.
                float limit = RiverFillLimit(carved, river);
                if (h > limit)
                {
                    h += (limit - h) * (1f - onRoad);
                }
            }
            float tw = Bilinear(m_TunnelW, cx, cz) * (1f - onRoad);
            if (tw > 0f)
            {
                float floor = Bilinear(m_TunnelFloor, cx, cz);
                if (h < floor)
                {
                    h += (floor - h) * tw;
                    // Nor may the ground kept over a tunnel fill the river (tunnels never pass under rivers; the
                    // profile bridges them).
                    if (m_P.m_River)
                    {
                        h = Math.Min(h, Math.Max(RiverFillLimit(carved, river), carved));
                    }
                }
            }
            float ew = Bilinear(m_ElevW, cx, cz) * (1f - onRoad);
            if (ew > 0f)
            {
                float cap = Bilinear(m_ElevCap, cx, cz);
                if (h > cap)
                {
                    h += (cap - h) * ew;
                }
            }
            // Likewise the ship-lane channel stops at a road's footprint (bridge ends at the shore).
            float ww = Bilinear(m_WaterW, cx, cz) * (1f - onRoad);
            if (ww > 0f)
            {
                float cap = Bilinear(m_WaterCap, cx, cz);
                if (h > cap)
                {
                    h += (cap - h) * ww;
                }
            }
            // Low bank along a flowing river: the land beside it stays at least 0.8 m above the water for 60 m, then
            // may fall at 1 in 4. Road pull, fitting and ship lanes could lower it below the water, and it spilled
            // sideways. Not on a road's footprint, in a ship lane, or on the sea-level stretch. Up the bank, no higher
            // than the bank's own slope (a one-pixel wall drew as a sawtooth on diagonal banks).
            if (river.m_Has && river.m_Surface > 0.3f && river.m_D >= river.m_W && river.m_D < river.m_W + 260f)
            {
                float floor = Math.Min(river.m_Surface + 0.8f - 0.25f * Math.Max(0f, river.m_D - river.m_W - 60f),
                    RiverProfile(river.m_D, river.m_W, river.m_Surface, river.m_Head));
                if (h < floor)
                {
                    // Not round the spring (it made a rim round the channel's end), across a lake bowl the river
                    // crosses (m_Fill), or round the mouth of a river ending in a lake (a rim parted the lake from the
                    // river).
                    float tl = m_TlMask != null ? Math.Min(1f, 2f * TerminalField(m_TlMask, x, z)) : 0f;
                    h += (floor - h) * (1f - onRoad) * (1f - ww) * river.m_Valley * river.m_Head * (1f - SmoothStep(1f, 4f, river.m_Fill)) * (1f - tl);
                }
            }
            return h;
        }

        /// <summary>The style's natural terrain, metres above sea level, before any fitting.</summary>
        private float Shape(float x, float z, bool lod, bool river = true, bool bowls = true) =>
            ShapeWith(x, z, lod, river ? SampleRiver(x, z) : default, bowls);

        /// <summary>
        /// ShapeWith's smooth noise layers one by one: the warped point (WarpX/Z), and the noise at it or at the plain
        /// point. LayerCache evaluates them on a node grid; ShapeWith without a cache calls them here, so both share
        /// the formulas. Hills, ridge and bowl octaves: the coarse part only (HillsNoise, RidgeNoise, BowlNoise).
        /// </summary>
        private float Layer(int k, float px, float pz, float qx, float qz, bool lod)
        {
            switch (k)
            {
                case kLWarpX: return px + m_NWarpX.Fbm(px * 0.55f + 5.3f, pz * 0.55f - 2.1f, lod ? 3 : 4) * m_P.m_WarpAmp;
                case kLWarpZ: return pz + m_NWarpZ.Fbm(px * 0.55f - 7.7f, pz * 0.55f + 4.4f, lod ? 3 : 4) * m_P.m_WarpAmp;
                case kLCont: return m_NCont.Fbm(qx * 1.3f, qz * 1.3f, lod ? 4 : 5);
                case kLPlains: return m_NPlains.Fbm(px * 2.2f + 3.1f, pz * 2.2f - 1.3f, lod ? 3 : 4);
                case kLHills: return m_NHills.FbmSum(qx * 4f + 1.7f, qz * 4f + 8.2f, 0, HillsCached(lod));
                case kLMask: return m_NMask.Fbm(px * 0.9f + 9.1f, pz * 0.9f - 3.3f, 3);
                case kLBody: return m_NRidge.Fbm(qx * 1.15f + 4.4f, qz * 1.15f - 6.6f, 3);
                case kLPlateau: return m_NPlateau.Fbm(qx * 0.8f - 13f, qz * 0.8f + 5f, 3);
                case kLPlateauLevel: return m_NPlateau.Fbm(qx * 2.5f + 3f, qz * 2.5f - 8f, 2);
                case kLRidge0: return m_NRidge.RidgedRaw(qx * 1.7f + 17.3f, qz * 1.7f - 2.9f, 0, 2.0f);
                case kLRidge1: return m_NRidge.RidgedRaw(qx * 1.7f + 17.3f, qz * 1.7f - 2.9f, 1, 2.0f);
                case kLBowl:
                {
                    BowlCoords(qx, qz, out float bx, out float bz);
                    return m_NBowl.FbmSum(bx, bz, 0, BowlCached(lod));
                }
                case kLSeaMicro: return m_NMicro.Fbm(px * 6f, pz * 6f, 3);
                default: throw new ArgumentOutOfRangeException(nameof(k));
            }
        }

        /// <summary>The hills noise (6 octaves, 4 on the world map); with L its coarse octaves come from the cache.</summary>
        private float HillsNoise(float qx, float qz, bool lod, float[] L)
        {
            float hx = qx * 4f + 1.7f, hz = qz * 4f + 8.2f;
            if (L == null)
            {
                return m_NHills.Fbm(hx, hz, lod ? 4 : 6);
            }
            return (L[kLHills] + m_NHills.FbmSum(hx, hz, HillsCached(lod), lod ? 4 : 6)) / (lod ? kNorm4 : kNorm6);
        }

        /// <summary>
        /// Lake bowl noise (4 octaves); with L all of them (world map: the first two) from the cache.
        /// </summary>
        /// <summary>
        /// Where the bowl noise is read. Glacial regions (Boreal, Subarctic, Fjords): stretched 1.9x along the ice's
        /// direction of flow, so the lakes lie long and parallel, as in Finland or Ontario; elsewhere as before.
        /// </summary>
        private void BowlCoords(float qx, float qz, out float bx, out float bz)
        {
            if (m_BowlStretch == 1f)
            {
                bx = qx * 3.3f + 2.2f;
                bz = qz * 3.3f + 5.5f;
                return;
            }
            float u = qx * m_BowlCos + qz * m_BowlSin, v = -qx * m_BowlSin + qz * m_BowlCos;
            bx = u * 3.3f / m_BowlStretch + 2.2f;
            bz = v * 3.3f * m_BowlStretch + 5.5f;
        }

        private float m_BowlStretch = 1f, m_BowlCos = 1f, m_BowlSin;

        private float BowlNoise(float qx, float qz, bool lod, float[] L)
        {
            BowlCoords(qx, qz, out float bx, out float bz);
            if (L == null)
            {
                return m_NBowl.Fbm(bx, bz, 4);
            }
            return (L[kLBowl] + (BowlCached(lod) < 4 ? m_NBowl.FbmSum(bx, bz, BowlCached(lod), 4) : 0f)) / kNorm4;
        }

        /// <summary>
        /// Ridged noise of the ranges (5 octaves, 4 on the world map); with L the first two from the cache.
        /// </summary>
        private float RidgeNoise(float qx, float qz, bool lod, float[] L) =>
            m_NRidge.RidgedFrom(qx * 1.7f + 17.3f, qz * 1.7f - 2.9f, lod ? 4 : 5, 2.0f, 0.38f,
                L != null ? kRidgeCached : 0, L != null ? L[kLRidge0] : 0f, L != null ? L[kLRidge1] : 0f);

        /// <summary>
        /// Distance from the map centre (half-widths) on a rounded square (superellipse, power 3) through the
        /// domain-warped point: what island shores fade by near the map edge, so they curve and wander there.
        /// </summary>
        private static float RoundedFar(float px, float pz, float qx, float qz)
        {
            float ex = Math.Abs(px + (qx - px) * 0.6f), ez = Math.Abs(pz + (qz - pz) * 0.6f);
            return MathF.Cbrt(ex * ex * ex + ez * ez * ez);
        }

        /// <summary>
        /// bowls: false leaves out the lake bowls (the land a river crossing one is levelled from). L: the smooth
        /// layers here from the layer cache (the two big passes), or null to evaluate them.
        /// </summary>
        private float ShapeWith(float x, float z, bool lod, in RiverSample river, bool bowls = true, float[] L = null)
        {
            StyleParams p = m_P;
            float px = x / kHalf;
            float pz = z / kHalf;

            float qx = L != null ? L[kLWarpX] : Layer(kLWarpX, px, pz, 0f, 0f, lod);
            float qz = L != null ? L[kLWarpZ] : Layer(kLWarpZ, px, pz, 0f, 0f, lod);
            float c = L != null ? L[kLCont] : Layer(kLCont, px, pz, qx, qz, lod);

            float land;
            switch (p.m_Sea)
            {
                case SeaMode.Island when p.m_Archipelago:
                {
                    // Distance inside the nearest island's shore in quarter half-widths (1.8 km), the same for every
                    // island, so the sea between islands is as shallow as the gap is narrow. Only a third of the domain
                    // warp: the full warp pushed islands apart and widened channels.
                    float ax = px + (qx - px) * 0.35f, az = pz + (qz - pz) * 0.35f;
                    land = float.MinValue;
                    for (int i = 0; i < p.m_IsleX.Length; i++)
                    {
                        float dx = ax - p.m_IsleX[i];
                        float dz = az - p.m_IsleZ[i];
                        float rx = (dx * p.m_IsleCos[i] + dz * p.m_IsleSin[i]) / p.m_IsleAspect[i];
                        float rz = (-dx * p.m_IsleSin[i] + dz * p.m_IsleCos[i]) * p.m_IsleAspect[i];
                        land = Math.Max(land, (p.m_IsleR[i] - (float)Math.Sqrt(rx * rx + rz * rz)) / 0.25f);
                    }
                    land += p.m_ContAmp * c;
                    float far = Math.Max(Math.Abs(px), Math.Abs(pz));
                    land -= SmoothStep(1.6f, 3f, far) * 1.5f;
                    land -= SmoothStep(0.74f, 0.98f, RoundedFar(px, pz, qx, qz)) * 1.5f;
                    land -= SmoothStep(0.9f, 0.99f, far) * 1.5f;
                    break;
                }
                case SeaMode.Island:
                {
                    float dx = qx - p.m_IslandX;
                    float dz = qz - p.m_IslandZ;
                    float rx = (dx * p.m_RotCos + dz * p.m_RotSin) / p.m_AspectX;
                    float rz = (-dx * p.m_RotSin + dz * p.m_RotCos) / p.m_AspectZ;
                    float d = (float)Math.Sqrt(rx * rx + rz * rz);
                    land = 1f - d / p.m_IslandRadius + p.m_ContAmp * c;
                    float far = Math.Max(Math.Abs(px), Math.Abs(pz));
                    land -= SmoothStep(1.6f, 3f, far) * 1.5f;
                    // A real island: open sea all round inside the map, never land running off the edge. Faded by a
                    // rounded, warped distance so a big island keeps an irregular shore instead of the map's square.
                    land -= SmoothStep(0.74f, 0.98f, RoundedFar(px, pz, qx, qz)) * 1.5f;
                    land -= SmoothStep(0.9f, 0.99f, far) * 1.5f;
                    break;
                }
                case SeaMode.Coast:
                {
                    float s = qx * p.m_SeaDirX + qz * p.m_SeaDirZ;
                    land = (p.m_CoastShift - s) * 1.1f + p.m_ContAmp * c;
                    break;
                }
                default:
                    land = 0.8f + 0.2f * c;
                    break;
            }

            if (m_Inlets != null)
            {
                land = InletLand(x, z, land);
            }

            // The kind of shore near here (Coast.cs): cliffs rise straight from deep water, marsh stays a metre over the
            // sea for a few hundred metres behind wide shallows, beaches are the gentle ramp between.
            float cliff = 0f, marsh = 0f;
            // Beyond -0.65 and 0.6 every kind gives the same height, so the band ends without a step.
            if (p.m_Sea != SeaMode.None && land > -0.65f && land < 0.6f)
            {
                CoastKind(px, pz, out cliff, out marsh);
            }

            float h;
            if (land >= 0f)
            {
                float e = SmoothStep(0f, 0.35f, land);
                float rise = 1.5f * SmoothStep(0f, 0.02f, land);
                if (cliff > 0f)
                {
                    e += (SmoothStep(0f, 0.15f, land) - e) * cliff;
                    // The cliff's height sinks back over ~3 km inland (1 %), unseen behind the relief.
                    rise += cliff * m_CliffH * SmoothStep(0f, 0.008f, land) * (1f - SmoothStep(0.15f, 0.6f, land));
                }
                if (marsh > 0f)
                {
                    e += (SmoothStep(0.06f, 0.4f, land) - e) * marsh;
                    rise -= 0.5f * marsh * SmoothStep(0f, 0.02f, land);
                }
                float plains = (0.5f + 0.5f * (L != null ? L[kLPlains] : Layer(kLPlains, px, pz, qx, qz, lod))) * p.m_PlainsAmp;
                float hn = 0.5f + 0.5f * HillsNoise(qx, qz, lod, L);
                float hills = (float)Math.Pow(hn, 1.6) * p.m_HillAmp;

                float mm = 0.5f + 0.5f * (L != null ? L[kLMask] : Layer(kLMask, px, pz, qx, qz, lod)) + p.m_MtnBias;
                float mask = SmoothStep(p.m_MtnLo, p.m_MtnHi, mm);
                if (p.m_StartRadius > 0f)
                {
                    float sdx = px - p.m_StartX;
                    float sdz = pz - p.m_StartZ;
                    float ds = (float)Math.Sqrt(sdx * sdx + sdz * sdz) - p.m_StartRadius;
                    mask *= SmoothStep(p.m_StartClearIn, p.m_StartClearOut, ds);
                }
                float mtn = 0f;
                if (mask > 0.001f)
                {
                    mtn = MountainHeight(qx, qz, lod, L) * p.m_MtnAmp * mask;
                }
                h = rise + e * m_Req.m_Hilliness * (plains + hills + mtn);

                if (p.m_Bowls && bowls)
                {
                    float b = BowlNoise(qx, qz, lod, L);
                    if (b > p.m_BowlThreshold)
                    {
                        h -= (b - p.m_BowlThreshold) * p.m_BowlDepth * e;
                    }
                }
                if (!lod)
                {
                    h += m_NMicro.Fbm(px * 45f, pz * 45f, 3) * 1.6f * SmoothStep(0f, 4f, h);
                    if (m_Landform != 0)
                    {
                        // Dunes or drumlins on the open low land, fading out on hills and mountains and at the water.
                        h += Landform(x, z) * e * (1f - mask) * (1f - SmoothStep(0.45f, 0.75f, hn)) * SmoothStep(0f, 4f, h);
                    }
                }
            }
            else
            {
                float dl = -land;
                // Shallows 0.03 wide (200 m); 0.1 off a marsh (tidal flats), 0.01 under a cliff with deep water close in.
                float shelf = 0.03f + 0.07f * marsh - 0.02f * cliff;
                h = -2.5f * SmoothStep(0f, shelf, dl) - 68f * SmoothStep(shelf, 0.6f - 0.3f * cliff, dl);
                // Sea-floor bumps only past the shallows, so a marsh's tidal flats hold no enclosed pockets.
                h += 5f * (L != null ? L[kLSeaMicro] : Layer(kLSeaMicro, px, pz, qx, qz, lod)) * SmoothStep(shelf, shelf + 0.17f, dl);
            }

            if (m_ValleyF != null)
            {
                // The valley: relief flattens towards the river down to a floodplain a little above its water: flat out
                // to ~250 m beside the channel, then 10 % of the relief, rising to all of it at the valley's edge.
                // Towards a spring the valley narrows and fades over 900 m past it. From smooth fields
                // (BuildValleyField): h - f * (h - floor).
                float fx = Clamp((x + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1);
                float fz = Clamp((z + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1);
                float cut = BilinearN(m_ValleyF, kTraceRes, fx, fz) * h - BilinearN(m_ValleyG, kTraceRes, fx, fz);
                if (cut > 0f)
                {
                    h -= cut;
                }
                // An alluvial flat where the river crosses a hollow at the level of the rim below it (CapBreach).
                float rw = BilinearN(m_RaiseW, kTraceRes, fx, fz);
                if (rw > 1e-3f)
                {
                    float floor = BilinearN(m_RaiseWL, kTraceRes, fx, fz) / rw;
                    if (h < floor)
                    {
                        h += (floor - h) * Math.Min(1f, rw);
                    }
                }
            }
            if (bowls && m_HlMask != null)
            {
                // The head lake (TryHeadLake), last, or the alluvial flat above raises a lake found in a dip back up.
                h = HeadLake(x, z, h);
            }
            if (bowls && m_TlMask != null)
            {
                // The lake a river flowing in ends in, and the ridge that holds it (TryTerminalLake).
                h = TerminalLake(x, z, h);
            }
            return h;
        }

        /// <summary>
        /// Mountain height 0..1 at a warped position. Broad range bodies 5-7 km across (low ground between becomes
        /// valleys), ridges and peaks whose finer octaves add less slope than coarser ones, and in some ranges a
        /// plateau (heights above a level squeezed into a rolling table top). Plain ridged fBm packed the ranges with
        /// needles.
        /// </summary>
        private float MountainHeight(float qx, float qz, bool lod, float[] L)
        {
            StyleParams p = m_P;
            float body = SmoothStep(-0.35f + p.m_MtnCover, 0.55f + p.m_MtnCover, L != null ? L[kLBody] : Layer(kLBody, 0f, 0f, qx, qz, lod));
            if (body <= 0f)
            {
                return 0f;
            }
            float ridge = RidgeNoise(qx, qz, lod, L);
            float m = body * (0.3f + 0.7f * ridge);
            float plateau = SmoothStep(p.m_PlateauRarity, p.m_PlateauRarity + 0.3f, L != null ? L[kLPlateau] : Layer(kLPlateau, 0f, 0f, qx, qz, lod));
            if (plateau > 0f)
            {
                float level = p.m_PlateauLevel + 0.1f * (L != null ? L[kLPlateauLevel] : Layer(kLPlateauLevel, 0f, 0f, qx, qz, lod));
                if (m > level)
                {
                    float top = level + (m - level) * 0.12f;
                    m += (top - m) * plateau;
                }
            }
            return m;
        }

        /// <summary>The river's water surface at a point if it lies in the channel (within extra metres), else NaN.</summary>
        internal float RiverSurfaceAt(float x, float z, float extra)
        {
            RiverSample r = SampleRiver(x, z);
            return r.m_Has && r.m_D < r.m_W + extra ? r.m_Surface : float.NaN;
        }

        /// <summary>
        /// The river's channel. Below the mouth it sits under sea level, so the sea fills it from the map edge; above
        /// the mouth it follows the river's rising surface.
        /// </summary>
        private float RiverCarve(float x, float z, float h) => RiverCarve(h, SampleRiver(x, z));

        /// <summary>
        /// Channel and bank profile at a sample. Beyond 60-100 m of the channel, level, width and head factor come from
        /// the smooth fields (m_SurfW); the nearest piece's values stepped at bends and left cliffs. w and head: values
        /// used.
        /// </summary>
        private float BankProfile(in RiverSample river, out float w, out float head, out float gorge)
        {
            float d = river.m_D, surface = river.m_Surface;
            w = river.m_W;
            head = river.m_Head;
            gorge = river.m_Gorge;
            if (d > w + 10f)
            {
                // Within 100 m of the channel the fields hold exact values, so switching from the bank's top on is
                // seamless (the nearest piece switches across the inside of a bend).
                SmoothSurface(river, out float ss, out float sw, out float sh, out float sg);
                float blend = SmoothStep(10f, 30f, d - w);
                surface += (ss - surface) * blend;
                w += (sw - w) * blend;
                head += (sh - head) * blend;
                gorge += (sg - gorge) * blend;
            }
            float rough = gorge > 0f ? m_NMicro.Fbm(river.m_X / 380f + 7.7f, river.m_Z / 380f - 2.2f, 3) : 0f;
            return RiverProfile(d, w, surface, head, gorge, rough);
        }

        private float RiverCarve(float h, in RiverSample river)
        {
            float d = river.m_D;
            // (Margin: the fade below uses the smooth field's width, which may be wider than the nearest piece's.)
            if (!river.m_Has || d >= river.m_W + kBankReach + (m_RvHasGorge ? kGorgeReach : 0f) + 200f)
            {
                return h;
            }
            float profile = BankProfile(river, out float w, out float head, out float gorge);
            if (d < w)
            {
                return Math.Min(h, profile);
            }
            // The bank meets the valley floor in a soft curve; a plain min left a visible crease along both banks.
            float cut = h <= profile - kBankSoft ? h : SmoothMin(h, profile, kBankSoft);
            // Far out the cut fades away, or it leaves a wall where a mountainside stands above the bank profile. Below
            // a spring the bluffs come in over the first kilometre (m_Head), and none behind it, or they cut a
            // horseshoe into the hillside. The bank at the water stays. Uses the straight distance from the spring,
            // which has no seams.
            float fromSpring = m_RvSpring ? Dist(river.m_X, river.m_Z, m_RvX[0], m_RvZ[0]) : float.MaxValue;
            float bluff = 1f + (SmoothStep(0f, 1000f, fromSpring) - 1f) * SmoothStep(w + 10f, w + 60f, d);
            // A gorge's walls reach further up (a 300 m ridge is cut 400 m out from the floor).
            return h + (cut - h) * (1f - SmoothStep(w + kBankFade + 0.8f * kGorgeReach * gorge, w + kBankReach + kGorgeReach * gorge, d)) * bluff;
        }

        /// <summary>How much further a gorge's walls reach than the bank cut elsewhere.</summary>
        private const float kGorgeReach = 500f;

        /// <summary>
        /// Channel and bank height at distance d from the river's line, for a water surface (above sea) there. Flowing
        /// stretches are a few metres deep, easing into the deeper sea-level channel below the mouth; the bed is flat
        /// across most of the width so the water reaches the banks. The bank rises to BankTop at ~27 degrees, then 3 m
        /// per 90 m.
        /// </summary>
        private static float RiverProfile(float d, float w, float surface, float head = 1f, float gorge = 0f, float rough = 0f)
        {
            // Depth = width/8 (2.5-8 m; real width/depth is 10-20), 12 m on the sea-level stretch, shallower at a
            // spring, full depth 1 km below it (m_RvHead). At least 2 m (shallower ran dry in game).
            float flowDeep = Math.Max(2f, Clamp(2f * w / 8f, 2.5f, 8f) * (0.7f + 0.3f * head));
            float deep = 12f + (flowDeep - 12f) * SmoothStep(0f, 3f, surface);
            if (d < w)
            {
                float f = d / w;
                float f2 = f * f;
                return surface - (deep * 0.25f + deep * 0.75f * (1f - f2 * f2));
            }
            // The bank continues the channel side's slope and levels out at its top, over twice its height (~27 degrees
            // average). Further out the profile keeps rising (3 m per 90 m, then steeper), so it only cuts high ground
            // near the river, as a bluff instead of a step where the carve stops.
            float top = BankTop(w, head);
            float edge = surface - deep * 0.25f;
            float rise = top + deep * 0.25f;
            float run = Math.Max(kBankEase, 2f * rise);
            if (d < w + run)
            {
                // Hermite from the channel side's slope (3 deep / w) to level; at most 3 avoids overshoot. Start slope
                // at most 0.35 (19 degrees): steeper aliased into a sawtooth at the waterline. The steeper channel side
                // stays underwater.
                float u = (d - w) / run;
                float m0 = Math.Min(3f, Math.Min(3f * deep / w, 0.35f) * run / rise);
                return edge + rise * ((3f - 2f * u) * u * u + m0 * u * (1f - u) * (1f - u));
            }
            float o = d - w - run;
            float b = o / 150f;
            // At a spring the bank rises with the hillside (up to 25 % more), so the channel's end does not cut into
            // the slope.
            float bank = surface + top + 0.6f * SmoothStep(0f, 40f, o) + 3f * o / 90f + 40f * b * b * b + (1f - head) * 0.25f * o;
            if (gorge <= 0f)
            {
                return bank;
            }
            // A gorge (real water gaps have a floor a few channel widths across and 30-40 degree walls): a floor 1.5
            // widths out from each bank (40-150 m), then 37 degree walls with a soft foot. rough (-1..1, noise along
            // the gorge) moves the foot and tilts the walls (+-20 %), so they are not planes.
            float fw = Clamp(3f * w, 40f, 150f) * (1f + 0.4f * rough);
            float x = o - fw;
            // The soft foot is measured from its value where the bank ends (o = 0), or the bank steps up onto the wall.
            float foot = 0.5f * (x + (float)Math.Sqrt(x * x + 400f)) - 0.5f * (-fw + (float)Math.Sqrt(fw * fw + 400f));
            float wall = surface + top + 0.6f * SmoothStep(0f, 40f, o) + 0.75f * (1f + 0.2f * rough) * foot;
            return bank + (wall - bank) * gorge;
        }

        private const float kBankEase = 10f;

        /// <summary>
        /// Bank top over the water for half-width w: 1.6 m on a 20 m creek, 4 m from 80 m across; two thirds at a
        /// spring (head 0).
        /// </summary>
        private static float BankTop(float w, float head = 1f) => Clamp(0.8f + 0.08f * w, 1.4f, 4f) * (0.67f + 0.33f * head);

        /// <summary>Floodplain beside the river, metres above its water: a little over the bank top.</summary>
        private static float Floodplain(float w) => BankTop(w) + 0.4f;
        private const float kBankReach = 520f;
        private const float kBankFade = 260f;
        /// <summary>
        /// How softly the bank cut meets the land (SmoothMin, metres). Below ~4 m the crease aliased into rows of dots
        /// on steep valley sides.
        /// </summary>
        private const float kBankSoft = 4f;

        /// <summary>
        /// How high the road fitting may raise the ground near the river: no higher than the carved channel and its
        /// bank slope, or than the ground already was.
        /// </summary>
        private float RiverFillLimit(float carved, in RiverSample river)
        {
            if (!river.m_Has || river.m_D >= river.m_W + kBankReach + (m_RvHasGorge ? kGorgeReach : 0f) + 200f)
            {
                return float.MaxValue;
            }
            return Math.Max(carved, BankProfile(river, out _, out _, out _));
        }

        /// <summary>Polynomial smooth minimum: min(a, b) with the corner rounded over k.</summary>
        private static float SmoothMin(float a, float b, float k)
        {
            float h = Math.Max(k - Math.Abs(a - b), 0f) / k;
            return Math.Min(a, b) - h * h * k * 0.25f;
        }

        // ------------------------------------------------------------------ control fields

        private void BuildStartFields()
        {
            int n = kCtrlRes;
            var inside = new bool[n * n];
            foreach (float[] poly in m_Req.m_StartAreas)
            {
                float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
                for (int i = 0; i < poly.Length; i += 2)
                {
                    minX = Math.Min(minX, poly[i]);
                    maxX = Math.Max(maxX, poly[i]);
                    minZ = Math.Min(minZ, poly[i + 1]);
                    maxZ = Math.Max(maxZ, poly[i + 1]);
                }
                int x0 = Math.Max(0, (int)((minX + kHalf) / kCtrlCell) - 1);
                int x1 = Math.Min(n - 1, (int)((maxX + kHalf) / kCtrlCell) + 1);
                int z0 = Math.Max(0, (int)((minZ + kHalf) / kCtrlCell) - 1);
                int z1 = Math.Min(n - 1, (int)((maxZ + kHalf) / kCtrlCell) + 1);
                for (int zi = z0; zi <= z1; zi++)
                {
                    float z = -kHalf + (zi + 0.5f) * kCtrlCell;
                    for (int xi = x0; xi <= x1; xi++)
                    {
                        float x = -kHalf + (xi + 0.5f) * kCtrlCell;
                        if (PointInPolygon(poly, x, z))
                        {
                            inside[zi * n + xi] = true;
                        }
                    }
                }
            }

            m_StartDist = ChamferDistance(inside, n, kCtrlCell);
            m_StartMask = new float[n * n];
            for (int i = 0; i < m_StartMask.Length; i++)
            {
                m_StartMask[i] = 1f - SmoothStep(0f, 450f, m_StartDist[i]);
            }

            // The starting area keeps its natural altitude (not sunk into a bowl) with the relief flattened round it,
            // and always stays a few metres above the sea.
            double sum = 0;
            int count = 0;
            for (int i = 0; i < inside.Length; i += 3)
            {
                if (inside[i])
                {
                    float sx = -kHalf + (i % n + 0.5f) * kCtrlCell, sz = -kHalf + (i / n + 0.5f) * kCtrlCell;
                    sum += ApplyTrend(sx, sz, Shape(sx, sz, lod: true));
                    count++;
                }
            }
            m_StartLevel = Math.Max(6f, count > 0 ? (float)(sum / count) : 6f);
            Log($"starting area: {count * 3} control cells, level {m_StartLevel:F1} m above sea");
        }

        private float m_StartLevel = 6f;

        private float StartTarget(float h) => Math.Max(4f, m_StartLevel + (h - m_StartLevel) * 0.3f);

        private void BuildConstraintFields()
        {
            int n = kCtrlRes;
            m_GroundW = new float[n * n];
            m_GroundT = new float[n * n];
            m_ElevW = new float[n * n];
            m_ElevCap = new float[n * n];
            m_TunnelW = new float[n * n];
            m_TunnelFloor = new float[n * n];
            m_WaterW = new float[n * n];
            m_WaterCap = new float[n * n];
            m_RoadMask = new float[n * n];
            m_CutFloor = new float[n * n];
            for (int i = 0; i < m_CutFloor.Length; i++)
            {
                m_CutFloor[i] = float.MaxValue;
            }

            List<Constraint> segs = m_Req.m_Constraints;
            if (segs.Count == 0)
            {
                return;
            }

            const float kReach = 1100f;
            const int kBuckets = 64;
            float bucketSize = 2f * kHalf / kBuckets;
            var buckets = new List<int>[kBuckets * kBuckets];
            for (int s = 0; s < segs.Count; s++)
            {
                Constraint c = segs[s];
                int bx0 = Clamp((int)((Math.Min(c.m_X0, c.m_X1) - kReach + kHalf) / bucketSize), 0, kBuckets - 1);
                int bx1 = Clamp((int)((Math.Max(c.m_X0, c.m_X1) + kReach + kHalf) / bucketSize), 0, kBuckets - 1);
                int bz0 = Clamp((int)((Math.Min(c.m_Z0, c.m_Z1) - kReach + kHalf) / bucketSize), 0, kBuckets - 1);
                int bz1 = Clamp((int)((Math.Max(c.m_Z0, c.m_Z1) + kReach + kHalf) / bucketSize), 0, kBuckets - 1);
                for (int bz = bz0; bz <= bz1; bz++)
                {
                    for (int bx = bx0; bx <= bx1; bx++)
                    {
                        ref List<int> list = ref buckets[bz * kBuckets + bx];
                        (list ?? (list = new List<int>())).Add(s);
                    }
                }
            }

            bool island = m_P.m_Sea == SeaMode.Island;
            Parallel.For(0, n, zi =>
            {
                float z = -kHalf + (zi + 0.5f) * kCtrlCell;
                for (int xi = 0; xi < n; xi++)
                {
                    float x = -kHalf + (xi + 0.5f) * kCtrlCell;
                    List<int> list = buckets[Clamp((int)((z + kHalf) / bucketSize), 0, kBuckets - 1) * kBuckets +
                                             Clamp((int)((x + kHalf) / bucketSize), 0, kBuckets - 1)];
                    if (list == null)
                    {
                        continue;
                    }

                    float natural = float.NaN;
                    float gMax = 0f, gSumW = 0f, gSumWT = 0f, roadMask = 0f;
                    float eW = 0f, eCap = 0f, tW = 0f, tFloor = 0f, wW = 0f, cutFloor = float.MaxValue;
                    for (int k = 0; k < list.Count; k++)
                    {
                        Constraint c = segs[list[k]];
                        float d = SegmentDistance(c, x, z, out float t);
                        if (d > kReach)
                        {
                            continue;
                        }
                        float y = c.m_Y0 + (c.m_Y1 - c.m_Y0) * t;
                        switch (c.m_Kind)
                        {
                            case ConstraintKind.Ground:
                            {
                                if (d < c.m_HalfWidth + 30f)
                                {
                                    roadMask = 1f;
                                }
                                if (float.IsNaN(natural))
                                {
                                    natural = NaturalCtrlHeight(x, z) + m_Req.m_SeaLevel;
                                }
                                // Over open water (islands) the fill stays a narrow causeway.
                                bool causeway = island && natural < m_Req.m_SeaLevel;
                                float inner = c.m_HalfWidth + (causeway ? 6f : 15f);
                                float diff = Math.Abs(natural - y);
                                // A cut (land above the road) gets wider, gentler sides than a fill: steep cut walls
                                // render as bare rock.
                                float blend = causeway ? Clamp(diff * 1.0f, 40f, 150f)
                                    : natural > y ? Clamp(diff * 6f, 200f, 1000f)
                                    : Clamp(diff * 3.5f, 150f, 800f);
                                float w = 1f - SmoothStep(inner, inner + blend, d);
                                if (w > 0f)
                                {
                                    gMax = Math.Max(gMax, w);
                                    // Inverse-distance weighting: on a road its own height wins, even with another road
                                    // at a different height nearby.
                                    float dd = Math.Max(0f, d - c.m_HalfWidth) + 10f;
                                    float wi = w * w / (dd * dd);
                                    gSumW += wi;
                                    gSumWT += wi * y;
                                }
                                break;
                            }
                            case ConstraintKind.Elevated:
                            {
                                float w = 1f - SmoothStep(c.m_HalfWidth + 20f, c.m_HalfWidth + 170f, d);
                                float cap = y - 8f;
                                if (w > eW || (w == eW && cap < eCap))
                                {
                                    eW = w;
                                    eCap = cap;
                                }
                                break;
                            }
                            case ConstraintKind.Tunnel:
                            {
                                float w = 1f - SmoothStep(c.m_HalfWidth + 30f, c.m_HalfWidth + 230f, d);
                                float floor = y + (c.m_Cover > 0f ? c.m_Cover : 15f);
                                if (w > tW || (w == tW && floor > tFloor))
                                {
                                    tW = w;
                                    tFloor = floor;
                                }
                                break;
                            }
                            case ConstraintKind.Cut:
                            {
                                if (d < c.m_HalfWidth + 20f)
                                {
                                    cutFloor = Math.Min(cutFloor, y);
                                }
                                break;
                            }
                            case ConstraintKind.Water:
                            {
                                float w = 1f - SmoothStep(110f, 360f, d);
                                wW = Math.Max(wW, w);
                                break;
                            }
                        }
                    }

                    int idx = zi * n + xi;
                    if (gSumW > 0f)
                    {
                        m_GroundW[idx] = gMax;
                        m_GroundT[idx] = gSumWT / gSumW - m_Req.m_SeaLevel;
                    }
                    m_RoadMask[idx] = roadMask;
                    m_CutFloor[idx] = cutFloor < float.MaxValue ? cutFloor - m_Req.m_SeaLevel : float.MaxValue;
                    m_ElevW[idx] = eW;
                    m_ElevCap[idx] = eCap - m_Req.m_SeaLevel;
                    m_TunnelW[idx] = tW;
                    m_TunnelFloor[idx] = tFloor - m_Req.m_SeaLevel;
                    m_WaterW[idx] = wW;
                    m_WaterCap[idx] = -10f;
                }
            });
        }

        /// <summary>Shape plus start-area and river adjustments, without fitting; used to size blends.</summary>
        private float NaturalCtrlHeight(float x, float z)
        {
            RiverSample river = SampleRiver(x, z);
            float h = TrendBesideRiver(x, z, ShapeWith(x, z, true, river), river);
            float cx = (x + kHalf) / kCtrlCell - 0.5f;
            float cz = (z + kHalf) / kCtrlCell - 0.5f;
            float s = Bilinear(m_StartMask, cx, cz);
            if (s > 0f)
            {
                h += (StartTarget(h) - h) * s;
            }
            return RavineCarve(x, z, RiverCarve(h, river));
        }

        // ------------------------------------------------------------------ world map

        private void BuildWorld(float[] heights, int res)
        {
            int wres = m_Req.m_WorldResolution;
            var world = new float[wres * wres];
            float wstep = 2f * GenRequest.kWorldHalf / wres;
            float sea = m_Req.m_SeaLevel;
            float lo = m_Req.m_MinHeight + 0.5f;
            float hi = m_Req.m_MaxHeight - 0.5f;

            // World pixels inside the playable square copy the playable result, so both maps agree.
            float ratio = (float)res / (2f * kHalf);
            // The layer cache again, over the world at 56 m with the world map's octaves; nodes well inside the
            // playable square are skipped (they copy the playable heights).
            const float wcell = 2f * GenRequest.kWorldHalf / kLNodes;
            BuildLayers(-GenRequest.kWorldHalf, wcell, lod: true, skipInside: kHalf - 3f * wcell);
            using var buffers = new System.Threading.ThreadLocal<LayerBuffers>(() => new LayerBuffers());
            ParallelRows("world map", wres, zi =>
            {
                LayerBuffers b = buffers.Value;
                float z = -GenRequest.kWorldHalf + (zi + 0.5f) * wstep;
                LayerRow(-GenRequest.kWorldHalf, wcell, z, b.Row);
                for (int xi = 0; xi < wres; xi++)
                {
                    float x = -GenRequest.kWorldHalf + (xi + 0.5f) * wstep;
                    float h;
                    if (Math.Abs(x) < kHalf && Math.Abs(z) < kHalf)
                    {
                        h = AverageBlock(heights, res, (x - wstep * 0.5f + kHalf) * ratio, (z - wstep * 0.5f + kHalf) * ratio, wstep * ratio);
                    }
                    else
                    {
                        RiverSample river = SampleRiver(x, z);
                        LayerPixel(b.Row, -GenRequest.kWorldHalf, wcell, x, b.L);
                        h = RiverCarve(TrendBesideRiver(x, z, ShapeWith(x, z, true, river, true, b.L), river), river) + sea;
                        h = h < lo ? lo : (h > hi ? hi : h);
                    }
                    world[zi * wres + xi] = h;
                }
            });
            m_Out.m_WorldResolution = wres;
            m_Out.m_WorldHeights = world;
            if (m_Req.m_BackdropWaterResolution > 0)
            {
                BuildBackdropWater(m_Req.m_BackdropWaterResolution);
            }
        }

        /// <summary>
        /// The river beyond the map edge, for the game's coarse water layer outside the map: without it an inflowing
        /// river starts at the border in a dry bed. (Below the mouth the sea fills it anyway.)
        /// </summary>
        private void BuildBackdropWater(int bres)
        {
            var water = new float[bres * bres];
            float cell = 2f * GenRequest.kWorldHalf / bres;
            float sea = m_Req.m_SeaLevel;
            int wet = 0;
            for (int i = 0; i < water.Length; i++)
            {
                water[i] = float.MinValue;
            }
            if (m_P.m_River)
            {
                Parallel.For(0, bres, zi =>
                {
                    float z = -GenRequest.kWorldHalf + (zi + 0.5f) * cell;
                    for (int xi = 0; xi < bres; xi++)
                    {
                        float x = -GenRequest.kWorldHalf + (xi + 0.5f) * cell;
                        if (Math.Abs(x) < kHalf - cell && Math.Abs(z) < kHalf - cell)
                        {
                            continue;
                        }
                        // Half a cell wider than the channel, so even a narrow river is a line of cells.
                        float rs = RiverSurfaceAt(x, z, 0.5f * cell);
                        if (!float.IsNaN(rs) && rs > 0.3f)
                        {
                            water[zi * bres + xi] = sea + rs;
                        }
                    }
                });
                foreach (float w in water)
                {
                    if (w > float.MinValue)
                    {
                        wet++;
                    }
                }
            }
            m_Out.m_BackdropWaterResolution = bres;
            m_Out.m_BackdropWater = water;
            Log($"river outside the map: {wet} water cells of {cell:F0} m");
        }

        private static float AverageBlock(float[] heights, int res, float fx, float fz, float size)
        {
            int x0 = Clamp((int)fx, 0, res - 1);
            int z0 = Clamp((int)fz, 0, res - 1);
            int s = Math.Max(1, (int)size);
            float sum = 0f;
            int count = 0;
            for (int z = z0; z < Math.Min(res, z0 + s); z++)
            {
                for (int x = x0; x < Math.Min(res, x0 + s); x++)
                {
                    sum += heights[z * res + x];
                    count++;
                }
            }
            return count > 0 ? sum / count : heights[z0 * res + x0];
        }

        // ------------------------------------------------------------------ helpers

        internal static float SmoothStep(float a, float b, float x)
        {
            float t = (x - a) / (b - a);
            t = t < 0f ? 0f : (t > 1f ? 1f : t);
            return t * t * (3f - 2f * t);
        }

        internal static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

        internal static float Clamp(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);

        internal static float Bilinear(float[] grid, float fx, float fz)
        {
            int n = kCtrlRes;
            if (fx < 0f) fx = 0f;
            if (fz < 0f) fz = 0f;
            if (fx > n - 1) fx = n - 1;
            if (fz > n - 1) fz = n - 1;
            int x0 = (int)fx;
            int z0 = (int)fz;
            int x1 = x0 + 1 < n ? x0 + 1 : x0;
            int z1 = z0 + 1 < n ? z0 + 1 : z0;
            float tx = fx - x0;
            float tz = fz - z0;
            float a = grid[z0 * n + x0] + (grid[z0 * n + x1] - grid[z0 * n + x0]) * tx;
            float b = grid[z1 * n + x0] + (grid[z1 * n + x1] - grid[z1 * n + x0]) * tx;
            return a + (b - a) * tz;
        }

        private static float SegmentDistance(in Constraint c, float x, float z, out float t)
        {
            float dx = c.m_X1 - c.m_X0;
            float dz = c.m_Z1 - c.m_Z0;
            float len2 = dx * dx + dz * dz;
            t = len2 > 1e-4f ? ((x - c.m_X0) * dx + (z - c.m_Z0) * dz) / len2 : 0f;
            t = t < 0f ? 0f : (t > 1f ? 1f : t);
            float px = c.m_X0 + dx * t - x;
            float pz = c.m_Z0 + dz * t - z;
            return (float)Math.Sqrt(px * px + pz * pz);
        }

        private static bool PointInPolygon(float[] poly, float x, float z)
        {
            bool inside = false;
            int count = poly.Length / 2;
            for (int i = 0, j = count - 1; i < count; j = i++)
            {
                float xi = poly[2 * i], zi = poly[2 * i + 1];
                float xj = poly[2 * j], zj = poly[2 * j + 1];
                if ((zi > z) != (zj > z) && x < (xj - xi) * (z - zi) / (zj - zi) + xi)
                {
                    inside = !inside;
                }
            }
            return inside;
        }

        /// <summary>Two-pass 3-4 chamfer distance (metres) to the nearest true cell.</summary>
        internal static float[] ChamferDistance(bool[] inside, int n, float cell)
        {
            const float kBig = 1e9f;
            var d = new float[n * n];
            bool any = false;
            for (int i = 0; i < d.Length; i++)
            {
                d[i] = inside[i] ? 0f : kBig;
                any |= inside[i];
            }
            if (!any)
            {
                return d;
            }
            float a = cell, b = cell * 1.4142f;
            for (int z = 0; z < n; z++)
            {
                for (int x = 0; x < n; x++)
                {
                    int i = z * n + x;
                    float v = d[i];
                    if (x > 0) v = Math.Min(v, d[i - 1] + a);
                    if (z > 0)
                    {
                        v = Math.Min(v, d[i - n] + a);
                        if (x > 0) v = Math.Min(v, d[i - n - 1] + b);
                        if (x < n - 1) v = Math.Min(v, d[i - n + 1] + b);
                    }
                    d[i] = v;
                }
            }
            for (int z = n - 1; z >= 0; z--)
            {
                for (int x = n - 1; x >= 0; x--)
                {
                    int i = z * n + x;
                    float v = d[i];
                    if (x < n - 1) v = Math.Min(v, d[i + 1] + a);
                    if (z < n - 1)
                    {
                        v = Math.Min(v, d[i + n] + a);
                        if (x < n - 1) v = Math.Min(v, d[i + n + 1] + b);
                        if (x > 0) v = Math.Min(v, d[i + n - 1] + b);
                    }
                    d[i] = v;
                }
            }
            return d;
        }
    }
}
