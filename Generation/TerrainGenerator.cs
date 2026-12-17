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
        // Three distinct sqrt(2) approximations used by different subsystems — DO NOT unify; converging re-rolls maps.
        private const float kDiag3 = 1.414f;
        private const float kDiag4 = 1.4142f;
        private const float kDiag = 1.41421356f;

        private readonly GenRequest m_Req;
        private readonly GenResult m_Out;
        private readonly StyleParams m_P;

        private readonly Noise m_NWarpX, m_NWarpZ, m_NCont, m_NPlains, m_NHills, m_NMask, m_NRidge,
            m_NMicro, m_NRiver, m_NBowl, m_NFert, m_NOre, m_NOil, m_NGround, m_NForest, m_NPlateau;

        // Control grid fields (kCtrlRes^2).
        private float[] m_StartMask;
        private float[] m_GroundW, m_GroundT;
        private float[] m_ElevW, m_ElevCap;
        private float[] m_TunnelW, m_TunnelFloor;
        private float[] m_WaterW;
        private const float kWaterCap = -10f;
        private float[] m_RoadMask;
        private readonly bool m_FHardnessErosion;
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
            InitHardness();
            m_FHardnessErosion = !req.Flag(Flags.NoHardnessErosion);
            InitReliefStructure();
            InitCoastStructure();
            m_Out.m_Style = m_P.m_Style;
            m_Out.m_Recipe = m_P.m_Recipe;
        }

        public static GenResult Generate(GenRequest req)
        {
            // RunHydrology averages blocks of m_Resolution / kCtrlRes pixels into each control cell.
            if (req.m_Resolution <= 0 || req.m_Resolution % kCtrlRes != 0)
            {
                throw new ArgumentException($"GenRequest.m_Resolution must be a positive multiple of {kCtrlRes}, got {req.m_Resolution}.");
            }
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

        /// <summary>Per-stage timing (env RANDOMMAP_STAGETIME=1): "stagetime NAME ms" lines in the log; no effect on the output.</summary>
        private static readonly bool s_StageTime = Environment.GetEnvironmentVariable("RANDOMMAP_STAGETIME") == "1";
        /// <summary>Env RANDOMMAP_ROUTEDIAG=1: keep the planner's route grids in the result for Preview/RouteDiag.cs; no effect on the output.</summary>
        private static readonly bool s_RouteDiag = Environment.GetEnvironmentVariable("RANDOMMAP_ROUTEDIAG") == "1";
        private long m_LapAt;

        private void Lap(string name)
        {
            if (!s_StageTime)
            {
                return;
            }
            long now = Stopwatch.GetTimestamp();
            if (m_LapAt != 0)
            {
                Log($"stagetime {name} {(now - m_LapAt) * 1000.0 / Stopwatch.Frequency:F1}");
            }
            m_LapAt = Stopwatch.GetTimestamp();
        }

        private void Run()
        {
            var sw = Stopwatch.StartNew();
            if (Calibrate)
            {
                LogCalibrateCpu();
            }
            Log($"style {m_P.m_Style} ({m_P.m_Recipe}), seed {m_Req.m_Seed}, sea level {m_Req.m_SeaLevel:F1}, " +
                $"height range {m_Req.m_MinHeight:F0}..{m_Req.m_MaxHeight:F0}, {m_Req.m_Constraints.Count} constraint segments, " +
                $"{m_Req.m_StartAreas.Count} start tiles");
            Log(m_P.Describe());

            m_LapAt = 0;
            Lap("start");
            BuildInlets();
            m_InletsDone = true;
            Lap("inlets");
            BuildLandShape();
            Lap("landshape");
            if (m_P.m_River)
            {
                TraceRiver();
                RecordRiverSeaMouth();
                Lap("traceriver");
                Log($"river traced {sw.ElapsedMilliseconds} ms");
            }
            UseCoreAsSite();
            if (m_Req.m_ChooseStart)
            {
                ChooseStartTiles();
                Lap("choosestart");
                Log($"starting tiles chosen {sw.ElapsedMilliseconds} ms");
            }
            BuildTrendField();
            BuildStartFields();
            BuildConstraintFields();
            if (m_Req.m_OwnConnections)
            {
                // Routes are planned directly on the natural terrain (with the starting area already levelled).
                // Do NOT re-run BuildTrendField / BuildStartFields afterwards: lowering the surrounding hills and
                // starting area under already-frozen road heights left highways standing on +4..9 m earthen wedges.
                Lap("fields1");
                PlanConnections();
                if (s_RouteDiag)
                {
                    m_Out.m_RouteDiag = new RouteDiagData { m_N = kRouteRes, m_H = m_RouteH, m_Hs = m_RouteHs, m_River = m_RouteRiver, m_RiverNear = m_RouteRiverNear, m_Lake = m_RouteLake, m_Wet = m_RouteWet };
                }
                Lap("planconnections");
                BuildConstraintFields();
            }
            Lap("fields2");
            Log($"control fields {sw.ElapsedMilliseconds} ms");
            BuildErosion();
            Lap("erosion");
            Log($"erosion {sw.ElapsedMilliseconds} ms");
            BuildSlopesAndSediment();
            Lap("slopessediment");
            if (m_P.m_River)
            {
                BuildTributaries();
                Lap("tributaries");
                ProtectCreekCorridors();
                Lap("protectcreekcorridors");
                Log($"tributaries {sw.ElapsedMilliseconds} ms");
            }
            BakeSedimentIntoErosion();

            // The smooth noise layers on a node grid (LayerCache.cs), interpolated by the playable pass.
            float lcell = 2f * kHalf / kLNodes;
            BuildLayers(-kHalf, lcell, lod: false, skipInside: 0f);
            Lap("layers");
            Log($"layer cache {sw.ElapsedMilliseconds} ms");
            if (Calibrate)
            {
                RunCalibration(lcell);
            }

            int res = m_Req.m_Resolution;
            float[] heights = BuildPlayableHeights(res, lcell);
            Log($"playable heights {sw.ElapsedMilliseconds} ms");
            Lap("playableheights");

            if (DebugRiver)
            {
                LogRiverDiagnostics();
            }
            DeStepRiverBanks(heights, res);
            Lap("destep");
            RunHydrology(heights, res);
            if (!m_Req.Flag(Flags.NoDryBelowSeaRaise))
            {
                RaiseDryBelowSea(heights, res);
            }
            Lap("hydrology");
            Log($"hydrology {sw.ElapsedMilliseconds} ms: {m_Out.m_Lakes.Count} lake sources");

            m_Out.m_Resolution = res;
            m_Out.m_Heights = heights;

            LogCoasts();
            BuildResources();
            Lap("resources");
            Log($"resources {sw.ElapsedMilliseconds} ms");
            BuildSurfaceDetail();

            if (m_Req.m_WorldResolution > 0)
            {
                BuildWorld(heights, res);
                BuildWorldSurfaceSplat();
                Lap("world");
                Log($"world map {sw.ElapsedMilliseconds} ms");
            }
            m_Layers = null;
        }

        private void LogCalibrateCpu()
        {
            System.Threading.ThreadPool.GetMinThreads(out int minW, out int minIo);
            System.Threading.ThreadPool.GetMaxThreads(out int maxW, out int maxIo);
            Log($"perf cpu: {Environment.ProcessorCount} logical processors; thread pool min {minW}/{minIo}, max {maxW}/{maxIo}; " +
                $"runtime {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        }

        private void RunCalibration(float lcell)
        {
            // Single-thread timing of a noise sample vs full FinalHeight vs layer-cached pixel.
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
                sink += FinalHeight(-kHalf + ((xi % 4096) + 0.5f) * 3.5f, -kHalf + ((xi / 4096) * 256 + 0.5f) * 3.5f);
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
                sink += FinalHeight(x, z, cb.L);
            }
            Log($"perf calibration: Noise.Sample {nsSample:F1} ns, FinalHeight {nsExact:F0} ns/px, from the layer cache " +
                $"{cal.Elapsed.TotalMilliseconds * 1e6 / 65536:F0} ns/px, on one thread [{sink:F0}]");
        }

        private float[] BuildPlayableHeights(int res, float lcell)
        {
            var heights = new float[res * res];
            float sea = m_Req.m_SeaLevel;
            float lo = m_Req.m_MinHeight + 0.5f;
            float hi = m_Req.m_MaxHeight - 0.5f;
            float step = 2f * kHalf / res;

            using var buffers = new System.Threading.ThreadLocal<LayerBuffers>(() => new LayerBuffers());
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
                    float h = FinalHeight(x, z, b.L) + sea;
                    heights[row + xi] = h < lo ? lo : (h > hi ? hi : h);
                }
            });
            if (m_Req.m_CaptureDiscover)
            {
                int dRes = m_Req.m_DiscoverNaturalRes > 0 ? m_Req.m_DiscoverNaturalRes : 512;
                float dStep = 2f * kHalf / dRes;
                var nat = new float[dRes * dRes];
                ParallelRows("discover natural", dRes, zi =>
                {
                    LayerBuffers b = buffers.Value;
                    float z = -kHalf + (zi + 0.5f) * dStep;
                    LayerRow(-kHalf, lcell, z, b.Row);
                    int row = zi * dRes;
                    for (int xi = 0; xi < dRes; xi++)
                    {
                        float x = -kHalf + (xi + 0.5f) * dStep;
                        LayerPixel(b.Row, -kHalf, lcell, x, b.L);
                        float h = NaturalCarvedHeight(x, z, b.L) + sea;
                        nat[row + xi] = h < lo ? lo : (h > hi ? hi : h);
                    }
                });
                m_Out.m_NaturalResolution = dRes;
                m_Out.m_NaturalHeights512 = nat;
            }
            return heights;
        }

        private void LogRiverDiagnostics()
        {
            // Diagnostics: where the ground under a creek moved after the creek was fitted to it.
            if (m_Creeks != null)
            {
                for (int t = 0; t < m_Creeks.Count; t++)
                {
                    Creek ck = m_Creeks[t];
                    float worst = 0f;
                    int wk = 0;
                    for (int k = 0; k < ck.N; k++)
                    {
                        float d = FinalHeight(ck.X[k], ck.Z[k]) - ck.Bed[k];
                        if (d < worst) { worst = d; wk = k; }
                    }
                    float ecx = (ck.X[wk] + kHalf) / kCtrlCell - 0.5f, ecz = (ck.Z[wk] + kHalf) / kCtrlCell - 0.5f;
                    {
                        float X = ck.X[wk], Z = ck.Z[wk];
                        RiverSample rv = SampleRiver(X, Z);
                        float a = ShapeWith(X, Z, false, true, null), b = TrendBesideRiver(X, Z, a, rv);
                        float c = b - (m_Erosion != null ? ErosionAt(ecx, ecz) : 0f);
                        float d = RiverCarve(c, rv), e = RavineCarve(X, Z, d), f = CreekCarve(X, Z, e);
                        Log($"DBG   stages: shape {a:F1}, trend {b:F1}, eroded {c:F1}, river carve {d:F1}, ravine {e:F1}, creek {f:F1}, final {FinalHeight(X, Z):F1}; river d {rv.m_D:F0}");
                    }
                    Log($"DBG creek {t + 1}: final ground lowest {-worst:F1} m under its bed at ({ck.X[wk]:F0},{ck.Z[wk]:F0}), fitted to {ck.G[wk]:F1}, bed {ck.Bed[wk]:F1}");
                }
            }

            // Diagnostics (Preview: DEBUG_RIVER=1 DBG_SEG="x0 z0 x1 z1"): the height pipeline's stages along a segment.
            if (Environment.GetEnvironmentVariable("DBG_SEG") is string seg)
            {
                string[] q = seg.Split(' ');
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                if (q.Length < 4 || !float.TryParse(q[0], System.Globalization.NumberStyles.Float, ci, out float ax)
                    || !float.TryParse(q[1], System.Globalization.NumberStyles.Float, ci, out float az)
                    || !float.TryParse(q[2], System.Globalization.NumberStyles.Float, ci, out float bx)
                    || !float.TryParse(q[3], System.Globalization.NumberStyles.Float, ci, out float bz))
                {
                    Log($"DBG_SEG ignored: want 'x0 z0 x1 z1' numbers, got '{seg}'");
                }
                else
                {
                    for (int k = 0; k <= 16; k++)
                    {
                        float x = ax + (bx - ax) * k / 16f, z = az + (bz - az) * k / 16f;
                        RiverSample rv = SampleRiver(x, z);
                        float shaped = ShapeWith(x, z, false);
                        float trended = TrendBesideRiver(x, z, shaped, rv);
                        Log($"DBG seg {k}: with the river's valley {shaped:F1}, " +
                            $"with road trends {trended:F1}, river cut {RiverCarve(trended, rv):F2}, final {FinalHeight(x, z):F2}; " +
                            $"river d {rv.m_D:F1} w {rv.m_W:F1} surface {rv.m_Surface:F2} gorge {rv.m_Gorge:F2} head {rv.m_Head:F2}" +
                            (m_HlMask != null ? $", head lake mask {HeadLakeField(m_HlMask, x, z):F2} deep {HeadLakeField(m_HlDeep, x, z):F2}" : ""));
                    }
                }
            }
        }

        /// <summary>
        /// One-pixel steps at the waterline alias on a 3.5 m grid: where the bank crosses the carve's profile on a
        /// steep face (a cliff cut by the gorge), or where the nearest river segment changes under the profile (a
        /// seam between pieces), the ground jumps 2-6 m in a single pixel — the sweep's river-bank-wall finding.
        /// Spread each such step: the lower pixel rises by half the jump (the higher one is never lowered, so nothing
        /// can end up under water). Same band and rule as that detector, except pixels beside a net (those are
        /// net-cut-wall's) and the channel's own underwater walls. A step halved this way cannot fire the isolation
        /// rule again and neither can its neighbours, so one pass is enough.
        /// </summary>
        private void DeStepRiverBanks(float[] heights, int res)
        {
            if (m_RvCount < 2 || m_RvSurf == null)
            {
                return;
            }
            float px = 2f * kHalf / res;
            float sea = m_Req.m_SeaLevel;
            var seen = new bool[res * res];
            int spread = 0;
            NetBuckets nets = BuildNetBuckets();
            for (int i = 0; i < m_RvCount; i++)
            {
                float vx = m_RvX[i], vz = m_RvZ[i];
                if (Math.Abs(vx) > kHalf - 100f || Math.Abs(vz) > kHalf - 100f)
                {
                    continue;
                }
                float reach = m_RvW[i] + 60f;
                float waterTop = sea + m_RvSurf[i] + 0.3f;
                int cx = (int)((vx + kHalf) / px), cz = (int)((vz + kHalf) / px), rr = (int)(reach / px) + 1;
                for (int z = Math.Max(2, cz - rr); z <= Math.Min(res - 3, cz + rr); z++)
                {
                    for (int x = Math.Max(2, cx - rr); x <= Math.Min(res - 3, cx + rr); x++)
                    {
                        float qx = -kHalf + (x + 0.5f) * px, qz = -kHalf + (z + 0.5f) * px;
                        float di = (qx - vx) * (qx - vx) + (qz - vz) * (qz - vz);
                        float ex1 = qx - m_RvX[Math.Max(0, i - 1)], ez1 = qz - m_RvZ[Math.Max(0, i - 1)];
                        float ex2 = qx - m_RvX[Math.Min(m_RvCount - 1, i + 1)], ez2 = qz - m_RvZ[Math.Min(m_RvCount - 1, i + 1)];
                        if (i > 0 && ex1 * ex1 + ez1 * ez1 < di || i + 1 < m_RvCount && ex2 * ex2 + ez2 * ez2 < di)
                        {
                            continue;
                        }
                        int k = z * res + x;
                        if (seen[k])
                        {
                            continue;
                        }
                        seen[k] = true;
                        if (NearAnyNet(nets, qx, qz))
                        {
                            continue;
                        }
                        for (int axis = 0; axis < 2; axis++)
                        {
                            int s = axis == 0 ? 1 : res;
                            float a = heights[k], b = heights[k + s];
                            float d0 = Math.Abs(a - heights[k - s]), d1 = Math.Abs(b - a), d2 = Math.Abs(heights[k + 2 * s] - b);
                            if (d1 <= 1.5f || d1 <= 3f * Math.Max(d0, d2) || Math.Max(a, b) <= waterTop)
                            {
                                continue;
                            }
                            float mid = 0.5f * (a + b);
                            if (a < b)
                            {
                                heights[k] = mid;
                            }
                            else
                            {
                                heights[k + s] = mid;
                            }
                            spread++;
                        }
                    }
                }
            }
            if (spread > 0)
            {
                Log($"bank anti-alias: {spread} one-pixel step(s) at the waterline spread over two pixels");
            }
        }

        private const int kNetBuckets = 64;

        /// <summary>Constraint indices per coarse cell, each constraint in every cell its box (grown by its footprint
        /// radius HalfWidth + 40 m plus 1 m) touches; NearAnyNet then tests only the cell's list.</summary>
        private sealed class NetBuckets
        {
            public List<int>[] m_Cells;
            public float m_Size;
        }

        private sbyte m_RiverFlatCalm = -1;
        // Per-pixel flag lookups, read once on first use (a request's flags are fixed once its generator exists).
        private sbyte m_NoTunnelClampFix = -1, m_NoBluffFadeLong = -1;

        private bool CachedFlag(ref sbyte cache, string name)
        {
            sbyte cached = System.Threading.Volatile.Read(ref cache);
            if (cached < 0)
            {
                cached = (sbyte)(m_Req.Flag(name) ? 1 : 0);
                System.Threading.Volatile.Write(ref cache, cached);
            }
            return cached != 0;
        }

        /// <summary>
        /// Flag river-flat-calm (opt-in): share of the fine noise (micro noise, dunes) kept in the river band on low-gradient
        /// ground. The band is the smooth river field (m_SurfW, a few hundred m round the channel), the grade that of the river's
        /// water level (m_SurfWL / m_SurfW over +-1 trace cell). Full noise off the band and on grade above ~1.2 %; below 0.5 %
        /// fine noise is damped to zero inside full-weight cells. 1 when the flag is off or no river field exists yet.
        /// </summary>
        private float RiverFlatCalm(float x, float z)
        {
            float[] sw = m_SurfW;
            if (sw == null)
            {
                return 1f;
            }
            sbyte cached = System.Threading.Volatile.Read(ref m_RiverFlatCalm);
            if (cached < 0)
            {
                cached = (sbyte)(m_Req.Flag(Flags.RiverFlatCalm) ? 1 : 0);
                System.Threading.Volatile.Write(ref m_RiverFlatCalm, cached);
            }
            if (cached == 0)
            {
                return 1f;
            }
            float fx = Clamp((x + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1);
            float fz = Clamp((z + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1);
            float w = BilinearN(sw, kTraceRes, fx, fz);
            if (w < 1e-3f)
            {
                return 1f;
            }
            float[] lv = m_SurfWL;
            float ax = Clamp(fx - 1f, 0f, kTraceRes - 1), bx = Clamp(fx + 1f, 0f, kTraceRes - 1);
            float az = Clamp(fz - 1f, 0f, kTraceRes - 1), bz = Clamp(fz + 1f, 0f, kTraceRes - 1);
            float wxa = BilinearN(sw, kTraceRes, ax, fz), wxb = BilinearN(sw, kTraceRes, bx, fz);
            float wza = BilinearN(sw, kTraceRes, fx, az), wzb = BilinearN(sw, kTraceRes, fx, bz);
            if (wxa < 1e-3f || wxb < 1e-3f || wza < 1e-3f || wzb < 1e-3f)
            {
                return 1f;
            }
            float gx = (BilinearN(lv, kTraceRes, bx, fz) / wxb - BilinearN(lv, kTraceRes, ax, fz) / wxa) / ((bx - ax) * kTraceCell);
            float gz = (BilinearN(lv, kTraceRes, fx, bz) / wzb - BilinearN(lv, kTraceRes, fx, az) / wza) / ((bz - az) * kTraceCell);
            float grade = (float)Math.Sqrt(gx * gx + gz * gz);
            float calm = Math.Min(1f, w) * (1f - SmoothStep(0.005f, 0.012f, grade));
            return 1f - calm;
        }

        private List<int>[] BuildConstraintBuckets(int bucketsPerSide, Func<Constraint, float> reachFor, out float bucketSize)
        {
            bucketSize = 2f * kHalf / bucketsPerSide;
            var buckets = new List<int>[bucketsPerSide * bucketsPerSide];
            List<Constraint> segs = m_Req.m_Constraints;
            for (int s = 0; s < segs.Count; s++)
            {
                Constraint c = segs[s];
                float r = reachFor(c);
                int bx0 = Clamp((int)((Math.Min(c.m_X0, c.m_X1) - r + kHalf) / bucketSize), 0, bucketsPerSide - 1);
                int bx1 = Clamp((int)((Math.Max(c.m_X0, c.m_X1) + r + kHalf) / bucketSize), 0, bucketsPerSide - 1);
                int bz0 = Clamp((int)((Math.Min(c.m_Z0, c.m_Z1) - r + kHalf) / bucketSize), 0, bucketsPerSide - 1);
                int bz1 = Clamp((int)((Math.Max(c.m_Z0, c.m_Z1) + r + kHalf) / bucketSize), 0, bucketsPerSide - 1);
                for (int bz = bz0; bz <= bz1; bz++)
                {
                    for (int bx = bx0; bx <= bx1; bx++)
                    {
                        ref List<int> list = ref buckets[bz * bucketsPerSide + bx];
                        (list ?? (list = new List<int>())).Add(s);
                    }
                }
            }
            return buckets;
        }

        private NetBuckets BuildNetBuckets()
        {
            List<int>[] cells = BuildConstraintBuckets(kNetBuckets, c => c.m_HalfWidth + 40f + 1f, out float size);
            return new NetBuckets { m_Cells = cells, m_Size = size };
        }

        /// <summary>Whether a net's constraint runs within its footprint (mirrors the sweep's NearNet). Same boolean as
        /// scanning every constraint: a constraint within its radius of the point has the point inside its grown box.</summary>
        private bool NearAnyNet(NetBuckets nb, float x, float z)
        {
            List<int> list = nb.m_Cells[Clamp((int)((z + kHalf) / nb.m_Size), 0, kNetBuckets - 1) * kNetBuckets +
                                        Clamp((int)((x + kHalf) / nb.m_Size), 0, kNetBuckets - 1)];
            if (list == null)
            {
                return false;
            }
            List<Constraint> segs = m_Req.m_Constraints;
            for (int k = 0; k < list.Count; k++)
            {
                Constraint c = segs[list[k]];
                float d2 = SegmentDistanceSq(c, x, z, 1e-6f, out _);
                float r = c.m_HalfWidth + 40f;
                if (d2 < r * r)
                {
                    return true;
                }
            }
            return false;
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
        /// <summary>
        /// Natural landform + erosion + sediment + river/ravine/creek carve WITHOUT start-area flattening, road/rail
        /// fills/cuts/tunnels/bridges, riverbank levee lift, or hydrology pit-fill. Used by offline discovery audit.
        /// </summary>
        private float NaturalCarvedHeight(float x, float z, float[] L = null)
        {
            RiverSample river = SampleRiver(x, z);
            float h = ShapeWith(x, z, false, true, L);
            float cx = (x + kHalf) / kCtrlCell - 0.5f;
            float cz = (z + kHalf) / kCtrlCell - 0.5f;
            if (m_Erosion != null && Math.Abs(x) < kHalf && Math.Abs(z) < kHalf)
            {
                h -= ErosionAt(cx, cz);
            }
            if (m_Sediment != null && Math.Abs(x) < kHalf && Math.Abs(z) < kHalf)
            {
                h += BSplineN(m_Sediment, kCtrlRes, cx, cz);
            }
            return CreekCarve(x, z, RavineCarve(x, z, RiverCarve(h, river)));
        }

        private float FinalHeight(float x, float z, float[] L = null)
        {
            RiverSample river = SampleRiver(x, z);
            float h = TrendBesideRiver(x, z, ShapeWith(x, z, false, true, L), river);
            float cx = (x + kHalf) / kCtrlCell - 0.5f;
            float cz = (z + kHalf) / kCtrlCell - 0.5f;
            if (m_Erosion != null && Math.Abs(x) < kHalf && Math.Abs(z) < kHalf)
            {
                h -= ErosionAt(cx, cz);
            }
            if (m_Sediment != null && Math.Abs(x) < kHalf && Math.Abs(z) < kHalf)
            {
                h += BSplineN(m_Sediment, kCtrlRes, cx, cz);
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
                float t = BilinearMasked(m_GroundT, m_GroundW, cx, cz);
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
                float floor = BilinearMasked(m_TunnelFloor, m_TunnelW, cx, cz);
                if (h < floor)
                {
                    // For land mountain tunnels (smoothly above sea-level shore/undersea cover), monotonically
                    // soft-cap tunnel roof lift to <= 12 m above true post-erosion ground so steep cliffs/valleys
                    // never get +60 m earthen dikes extruded off them while keeping d(h)/dh in [0, 1] (no spikes).
                    float gap = floor - h;
                    float landFactor = SmoothStep(10f, 22f, floor);
                    float cappedGap = gap > 8f ? 8f + 4f * MathF.Tanh((gap - 8f) / 8f) : gap;
                    float lift = gap + (cappedGap - gap) * landFactor;
                    h += lift * tw;
                    // Nor may the ground kept over a tunnel fill the river (tunnels never pass under rivers; the
                    // profile bridges them).
                    if (m_P.m_River)
                    {
                        h += (Math.Min(h, RiverFillLimit(carved, river)) - h) * (CachedFlag(ref m_NoTunnelClampFix, Flags.NoTunnelClampFix) ? 1f : 1f - onRoad);
                    }
                }
            }
            float ew = Bilinear(m_ElevW, cx, cz) * (1f - onRoad);
            if (ew > 0f)
            {
                float cap = BilinearMasked(m_ElevCap, m_ElevW, cx, cz);
                if (h > cap)
                {
                    h += (cap - h) * ew;
                }
            }
            // Likewise the ship-lane channel stops at a road's footprint (bridge ends at the shore).
            float ww = Bilinear(m_WaterW, cx, cz) * (1f - onRoad);
            if (ww > 0f && h > kWaterCap)
            {
                h += (kWaterCap - h) * ww;
            }
            // Low bank along a flowing river: the land beside it stays at least 0.8 m above the water for 60 m, then
            // may fall at 1 in 4. Road pull, fitting and ship lanes could lower it below the water, and it spilled
            // sideways. Not on a road's footprint, in a ship lane, or on the sea-level stretch. Up the bank, no higher
            // than the bank's own slope (a one-pixel wall drew as a sawtooth on diagonal banks).
            if (river.m_Has && river.m_Surface > 0.3f && river.m_D >= river.m_W && river.m_D < river.m_W + kBankFade)
            {
                float floor = Math.Min(river.m_Surface + 0.8f - 0.25f * Math.Max(0f, river.m_D - river.m_W - 60f),
                    RiverProfile(river.m_D, river.m_W, river.m_Surface, river.m_Head));
                if (h < floor)
                {
                    // Not round the spring (it made a rim round the channel's end), across a lake bowl the river
                    // crosses (m_Fill), or round the mouth of a river ending in a lake (a rim parted the lake from the
                    // river).
                    float tl = m_TlMask != null ? Math.Min(1f, 2f * TerminalField(m_TlMask, x, z)) : 0f;
                    float ckGate = m_CkGrid != null ? CreekLeveeGate(x, z) : 1f;
                    h += (floor - h) * (1f - onRoad) * (1f - ww) * ckGate * river.m_Valley * river.m_Head * (1f - SmoothStep(1f, 4f, river.m_Fill)) * (1f - tl);
                }
            }
            return h;
        }

        /// <summary>The style's terrain, metres above sea level, before any fitting. Has the river's valley once BuildValleyField has run.</summary>
        private float Shape(float x, float z, bool lod, bool bowls = true) =>
            ShapeWith(x, z, lod, bowls);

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
                case kLBody: return m_FReliefRanges ? RangeBodyLayer(qx, qz) : m_NRidge.Fbm(qx * 1.15f + 4.4f, qz * 1.15f - 6.6f, 3);
                case kLPlateau: return m_NPlateau.Fbm(qx * 0.8f - 13f, qz * 0.8f + 5f, 3);
                case kLPlateauLevel: return m_NPlateau.Fbm(qx * 2.5f + 3f, qz * 2.5f - 8f, 2);
                case kLRidge0:
                {
                    RidgeCoords(qx, qz, out float rx, out float rz);
                    return m_NRidge.RidgedRaw(rx, rz, 0, 2.0f);
                }
                case kLRidge1:
                {
                    RidgeCoords(qx, qz, out float rx, out float rz);
                    return m_NRidge.RidgedRaw(rx, rz, 1, 2.0f);
                }
                case kLBowl:
                {
                    BowlCoords(qx, qz, out float bx, out float bz);
                    return m_NBowl.FbmSum(bx, bz, 0, BowlCached(lod));
                }
                case kLSeaMicro: return m_NMicro.Fbm(px * 6f, pz * 6f, 3);
                case kLHard: return m_FNeedHardLayer ? HardnessAt(px * kHalf, pz * kHalf) : 0f;
                case kLStructBelt: return m_FReliefStructure ? RangeBeltAt(qx, qz) : 0f;
                case kLStructEscarp: return m_FReliefEscarpments ? EscarpmentLayer(qx, qz) : 0f;
                case kLCoastDetail: return m_FNeedCoastDetail ? CoastDetailLayer(px, pz, qx, qz, lod) : 0f;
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

        /// <summary>
        /// Lake bowl noise (4 octaves); with L all of them (world map: the first two) from the cache.
        /// </summary>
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
        private float RidgeNoise(float qx, float qz, bool lod, float[] L)
        {
            RidgeCoords(qx, qz, out float rx, out float rz);
            return m_NRidge.RidgedFrom(rx, rz, lod ? 4 : 5, 2.0f, 0.38f,
                L != null ? kRidgeCached : 0, L != null ? L[kLRidge0] : 0f, L != null ? L[kLRidge1] : 0f);
        }

        /// <summary>
        /// Distance from the map centre (half-widths) on a rounded square (superellipse, power 3) through the
        /// domain-warped point: what island shores fade by near the map edge, so they curve and wander there.
        /// </summary>
        private static float RoundedFar(float px, float pz, float qx, float qz)
        {
            float ex = Math.Abs(px + (qx - px) * 0.6f), ez = Math.Abs(pz + (qz - pz) * 0.6f);
            return MathF.Cbrt(ex * ex * ex + ez * ez * ez);
        }

        // Rock-hardness relief shaping constants (opt-in hardness-erosion).
        private const float kHardSummitFadeLo = 520f, kHardSummitFadeHi = 880f, kHardSummitFadeScale = 0.80f;
        private const float kHardPivotLow = 0.46f, kHardPivotHigh = 0.62f;
        private const float kHardOutcropHill = 0.14f, kHardOutcropBody = 0.08f;
        private const float kHardResistBase = 0.84f, kHardResistSlope = 0.22f, kHardResistCrest = 0.06f;
        private const float kHardScourGlacial = 3.5f, kHardPlainsFloor = 0.65f;

        /// <summary>
        /// bowls: false leaves out the lake bowls (the land a river crossing one is levelled from). L: the smooth
        /// layers here from the layer cache (the two big passes), or null to evaluate them.
        /// </summary>
        private float ShapeWith(float x, float z, bool lod, bool bowls = true, float[] L = null)
        {
            StyleParams p = m_P;
            float px = x / kHalf;
            float pz = z / kHalf;

            float qx = L != null ? L[kLWarpX] : Layer(kLWarpX, px, pz, 0f, 0f, lod);
            float qz = L != null ? L[kLWarpZ] : Layer(kLWarpZ, px, pz, 0f, 0f, lod);
            float c = L != null ? L[kLCont] : Layer(kLCont, px, pz, qx, qz, lod);

            float coastRock = 0f, coastDetail = 0f;
            if (m_FNeedCoastDetail)
            {
                coastRock = Clamp(L != null ? L[kLHard] : Layer(kLHard, px, pz, qx, qz, lod), 0f, 1f);
                coastDetail = L != null ? L[kLCoastDetail] : Layer(kLCoastDetail, px, pz, qx, qz, lod);
            }
            float land = BaseLand(x, z, px, pz, qx, qz, c, coastRock, coastDetail);

            // The kind of shore near here (Coast.cs / CoastStructure.cs): cliffs rise from deep water, marsh stays a
            // metre over the sea behind wide shallows, beaches are the gentle ramp between.
            float cliff = 0f, marsh = 0f;
            // Beyond -0.65 and 0.6 every kind gives the same height, so the band ends without a step.
            if (p.m_Sea != SeaMode.None && land > -0.65f && land < 0.6f)
            {
                if (m_FCoastHeadlands)
                {
                    CoastKindFromGeology(x, z, coastRock, coastDetail, out cliff, out marsh);
                }
                else
                {
                    CoastKind(px, pz, out cliff, out marsh);
                    ApplyMouthSoftening(x, z, ref cliff, ref marsh);
                }
            }

            float h;
            if (land >= 0f)
            {
                float e = SmoothStep(0f, 0.35f, land);
                float rise = 1.5f * SmoothStep(0f, 0.02f, land);
                if (cliff > 0f)
                {
                    float cliffRamp = m_FCoastHeadlands ? 0.036f : 0.008f;
                    float cliffE = m_FCoastHeadlands ? 0.15f + 0.20f * SmoothStep(300f, 750f, p.m_MtnAmp) : 0.15f;
                    e += (SmoothStep(0f, cliffE, land) - e) * cliff;
                    // The cliff's height sinks back inland (between land 0.15 and 0.6), unseen behind the relief.
                    // Do not stretch the fade with m_CliffH (caused terrain spikes on flat coasts and islands).
                    rise += cliff * m_CliffH * SmoothStep(0f, cliffRamp, land) * (1f - SmoothStep(0.15f, 0.6f, land));
                }
                if (marsh > 0f)
                {
                    e += (SmoothStep(0.06f, 0.4f, land) - e) * marsh;
                    rise -= 0.5f * marsh * SmoothStep(0f, 0.02f, land);
                }
                float plains = (0.5f + 0.5f * (L != null ? L[kLPlains] : Layer(kLPlains, px, pz, qx, qz, lod))) * p.m_PlainsAmp;
                float hn = 0.5f + 0.5f * HillsNoise(qx, qz, lod, L);
                float hills;
                if (m_FHardnessErosion || m_FReliefStructure)
                {
                    // Broader rolling upland envelope (higher hypsometric mass like real dissected hills/valleys)
                    // that branching dendritic erosion carves downward into spurs and V-valleys instead of isolated mounds.
                    float up = SmoothStep(0.10f, 0.84f, hn);
                    hills = (0.30f * (float)Math.Pow(hn, 1.6) + 0.70f * up * (1.14f - 0.14f * up)) * p.m_HillAmp;
                }
                else
                {
                    hills = (float)Math.Pow(hn, 1.6) * p.m_HillAmp;
                }

                float maskNoise = L != null ? L[kLMask] : Layer(kLMask, px, pz, qx, qz, lod);
                float mm = 0.5f + 0.5f * maskNoise + p.m_MtnBias;
                float structBelt = 0f;
                if (m_FReliefStructure)
                {
                    structBelt = Clamp(L != null ? L[kLStructBelt] : Layer(kLStructBelt, px, pz, qx, qz, lod), 0f, 1f);
                    if (m_FReliefRanges && m_RangeStrength > 0.001f)
                    {
                        // Match default mm's mean/spread so Coast/RiverValley/Hilly don't inflate into extra alpine peaks.
                        float rangeMm = 0.24f + 0.50f * structBelt + 0.24f * maskNoise + p.m_MtnBias;
                        mm += (rangeMm - mm) * (kRangeMaskBlend * m_RangeStrength);
                    }
                }
                float mask = SmoothStep(p.m_MtnLo, p.m_MtnHi, mm);
                float startKeep = StartClearFactor(px, pz);
                mask *= startKeep;
                float mtn = 0f, mtnBody = 0f;
                if (mask > 0.001f)
                {
                    mtn = MountainHeight(qx, qz, lod, L, out mtnBody) * p.m_MtnAmp * mask;
                }
                float totalRelief;
                if (m_FReliefStructure)
                {
                    float escarpH = m_FReliefEscarpments ? Math.Max(0f, L != null ? L[kLStructEscarp] : Layer(kLStructEscarp, px, pz, qx, qz, lod)) : 0f;
                    totalRelief = ApplyReliefStructure(qx, qz, structBelt, escarpH, hn, startKeep, plains, hills, mtn);
                }
                else
                {
                    totalRelief = plains + hills + mtn;
                }
                if (m_FHardnessErosion)
                {
                    float rock = Clamp(L != null ? L[kLHard] : Layer(kLHard, px, pz, qx, qz, lod), 0f, 1f);
                    totalRelief = ApplyHardnessRelief(rock, plains, mtnBody, hn, mask, startKeep, totalRelief);
                }
                h = rise + e * Clamp(m_Req.m_Hilliness, 0.5f, 2f) * totalRelief;

                if (p.m_Bowls && bowls)
                {
                    float b = BowlNoise(qx, qz, lod, L);
                    if (b > p.m_BowlThreshold)
                    {
                        h -= (b - p.m_BowlThreshold) * p.m_BowlDepth * e;
                    }
                }
                if (m_LandShape != null)
                {
                    // Drainage-shaped land delta (StreamPower.cs), <= 0. Faded out over the first 0.05 of land (~330 m)
                    // at the shore so coastal cells drained to sea do not step against the sea branch.
                    h += SmoothStep(0f, 0.05f, land) * BSplineN(m_LandShape, kTraceRes,
                        Clamp((x + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1),
                        Clamp((z + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1));
                }
                if (!lod)
                {
                    // Finest octave 46 m across (was 39 m at *45).
                    float calmKeep = RiverFlatCalm(x, z);
                    h += m_NMicro.Fbm(px * 38f, pz * 38f, 3) * 1.6f * SmoothStep(0f, 4f, h) * calmKeep;
                    if (m_Landform != 0)
                    {
                        // Dunes or drumlins on the open low land, fading out on hills and mountains and at the water.
                        h += Landform(x, z) * e * (1f - mask) * (1f - SmoothStep(0.45f, 0.75f, hn)) * SmoothStep(0f, 4f, h) * calmKeep;
                    }
                }
            }
            else
            {
                h = SeaBedHeight(-land, cliff, marsh, px, pz, qx, qz, lod, L);
            }

            return ApplyRiverValleyAndLakes(x, z, h, bowls);
        }

        private float BaseLand(float x, float z, float px, float pz, float qx, float qz, float c, float coastRock = 0f, float coastDetail = 0f)
        {
            StyleParams p = m_P;
            float land;
            switch (p.m_Sea)
            {
                case SeaMode.Island when p.m_Archipelago:
                {
                    if (m_FCoastArchipelago)
                    {
                        land = ArchipelagoLand(px, pz, qx, qz, c, coastRock, coastDetail);
                        break;
                    }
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
                    land = FadeIslandEdges(land + p.m_ContAmp * c, px, pz, qx, qz);
                    break;
                }
                case SeaMode.Island:
                {
                    float dx = qx - p.m_IslandX;
                    float dz = qz - p.m_IslandZ;
                    float rx = (dx * p.m_RotCos + dz * p.m_RotSin) / p.m_AspectX;
                    float rz = (-dx * p.m_RotSin + dz * p.m_RotCos) / p.m_AspectZ;
                    float d = (float)Math.Sqrt(rx * rx + rz * rz);
                    // A real island: open sea all round inside the map, never land running off the edge. Faded by a
                    // rounded, warped distance so a big island keeps an irregular shore instead of the map's square.
                    float baseIsland = 1f - d / p.m_IslandRadius + p.m_ContAmp * c;
                    if (m_FCoastHeadlands)
                    {
                        baseIsland = ApplyCoastHeadlands(baseIsland, px, pz, coastRock, coastDetail);
                    }
                    land = FadeIslandEdges(baseIsland, px, pz, qx, qz);
                    break;
                }
                case SeaMode.Coast:
                {
                    float s = qx * p.m_SeaDirX + qz * p.m_SeaDirZ;
                    land = (p.m_CoastShift - s) * 1.1f + p.m_ContAmp * c;
                    if (m_FCoastHeadlands)
                    {
                        land = ApplyCoastHeadlands(land, px, pz, coastRock, coastDetail);
                    }
                    break;
                }
                default:
                    land = 0.8f + 0.2f * c;
                    break;
            }

            land = m_Inlets != null ? InletLand(x, z, land) : land;
            if (m_HasLagoons && m_InletsDone)
            {
                land = ApplyCoastLagoons(land, x, z, px, pz, coastRock);
            }
            return land;
        }

        private static float FadeIslandEdges(float land, float px, float pz, float qx, float qz)
        {
            float far = Math.Max(Math.Abs(px), Math.Abs(pz));
            land -= SmoothStep(1.6f, 3f, far) * 1.5f;
            land -= SmoothStep(0.74f, 0.98f, RoundedFar(px, pz, qx, qz)) * 1.5f;
            land -= SmoothStep(0.9f, 0.99f, far) * 1.5f;
            return land;
        }

        private float ApplyHardnessRelief(float rock, float plains, float mtnBody, float hn, float mask, float startKeep, float totalRelief)
        {
            // Operate on totalRelief - plains so Phase 7 structural relief (ranges, foothills, basins, escarpments) is preserved.
            float upland = Math.Max(0f, totalRelief - plains);
            float bodyEnv = mtnBody * m_P.m_MtnAmp * mask;
            float hillEnv = m_P.m_HillAmp * (0.28f + 0.72f * SmoothStep(0.16f, 0.68f, hn));
            // Taper upward crest boost on high summits so 900+ m peaks never clip against m_MaxHeight.
            float highDamp = 1f - kHardSummitFadeScale * SmoothStep(kHardSummitFadeLo, kHardSummitFadeHi, upland);
            float pivot = kHardPivotLow * highDamp + kHardPivotHigh * (1f - highDamp);
            float outcrop = (kHardOutcropHill * hillEnv + kHardOutcropBody * bodyEnv) * (rock - pivot);
            float resist = (kHardResistBase + kHardResistSlope * rock) + kHardResistCrest * rock * highDamp;
            float shapedUpland = Math.Max(0f, upland * resist + outcrop);
            // Gentle broad glacial scour only on glaciated shield lowlands; zero grooves on normal plains.
            float glacialScour = m_BowlStretch > 1f
                ? kHardScourGlacial * SmoothStep(5f, 22f, totalRelief) * (1f - rock) * (1f - SmoothStep(40f, 140f, upland))
                : 0f;
            float shapedTotal = Math.Max(kHardPlainsFloor * plains, plains - glacialScour + shapedUpland);
            return totalRelief + (shapedTotal - totalRelief) * startKeep;
        }

        private float SeaBedHeight(float dl, float cliff, float marsh, float px, float pz, float qx, float qz, bool lod, float[] L)
        {
            // Shallows 0.03 wide (200 m); 0.1 off a marsh (tidal flats), 0.01 under a cliff with deep water close in.
            float shelf = 0.03f + 0.07f * marsh - 0.02f * cliff;
            float h = -2.5f * SmoothStep(0f, shelf, dl) - 68f * SmoothStep(shelf, 0.6f - 0.3f * cliff, dl);
            // Sea-floor bumps only past the shallows, so a marsh's tidal flats hold no enclosed pockets.
            h += 5f * (L != null ? L[kLSeaMicro] : Layer(kLSeaMicro, px, pz, qx, qz, lod)) * SmoothStep(shelf, shelf + 0.17f, dl);
            return h;
        }

        private float ApplyRiverValleyAndLakes(float x, float z, float h, bool bowls)
        {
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
                h = ApplyTerminalLake(x, z, h);
            }
            return h;
        }

        /// <summary>
        /// Mountain height 0..1 at a warped position. Broad range bodies 5-7 km across (low ground between becomes
        /// valleys), ridges and peaks whose finer octaves add less slope than coarser ones, and in some ranges a
        /// plateau (heights above a level squeezed into a rolling table top). Plain ridged fBm packed the ranges with
        /// needles.
        /// </summary>
        private float MountainHeight(float qx, float qz, bool lod, float[] L, out float body)
        {
            StyleParams p = m_P;
            body = SmoothStep(-0.35f + p.m_MtnCover, 0.55f + p.m_MtnCover, L != null ? L[kLBody] : Layer(kLBody, 0f, 0f, qx, qz, lod));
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

        private const float kLongFadeFrom = 270f, kLongFadeTo = 340f;

        /// <summary>No river, or too far from its channel (past the banks, any gorge walls and a 200 m margin) for the carve to matter.</summary>
        private bool RiverBeyondReach(in RiverSample river) =>
            !river.m_Has || river.m_D >= river.m_W + kBankReach + (m_RvHasGorge ? kGorgeReach : 0f) + 200f;

        private float RiverCarve(float h, in RiverSample river)
        {
            float d = river.m_D;
            // (Margin: the fade below uses the smooth field's width, which may be wider than the nearest piece's.)
            if (RiverBeyondReach(river))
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
            float fromSpring = m_RvSpring && m_RvCount > 0 ? Dist(river.m_X, river.m_Z, m_RvX[0], m_RvZ[0]) : float.MaxValue;
            bool longFade = !CachedFlag(ref m_NoBluffFadeLong, Flags.NoBluffFadeLong);
            // Apply the long fade only beyond kLongFadeFrom..kLongFadeTo of the spring; near it keep the short fade (no head slot).
            float lf = longFade ? SmoothStep(kLongFadeFrom, kLongFadeTo, fromSpring) : 0f;
            float bluff = 1f + (SmoothStep(0f, 1000f, fromSpring) - 1f) * SmoothStep(w + 10f + 50f * lf, w + 60f + 100f * lf, d);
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
            if (RiverBeyondReach(river))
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
    }
}
