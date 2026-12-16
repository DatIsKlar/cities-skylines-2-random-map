using System;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    /// <summary>
    /// Track 1a (<see cref="Flags.NoWorldBackdrop"/>): seamless high-detail world backdrop outside the playable
    /// ±7168 m square (default ON since 2026-12-15). Keeps full noise octaves, runs two-tier hardness-controlled
    /// drainage/gully/glacial/scree erosion across the surrounding mountains (28 m inner ring out to ±14.3 km +
    /// 112 m horizon ring out to ±28.7 km), and blends the border offset (C1-smooth delta) instead of clamping raw
    /// heights into a flat shelf. Never modifies playable heights, water, rivers, lakes, or routing.
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        private const float kWorldDeltaBlend = 380f;
        private const float kWorldInnerHalf = 2f * kHalf; // ±14336 m (7.17 km high-detail ring around every side)
        private const float kWorldInnerFadeLo = 11500f;
        private const float kWorldInnerFadeHi = 13900f;
        private const int kWorldInnerRes = 1024;          // 28 m/cell over ±14336 m
        private const int kWorldOuterRes = 512;           // 112 m/cell over ±28672 m
        private const int kBorderStripSamples = 2048;     // ~7 m spacing along each of the 4 playable sides

        private void BuildWorldUpgraded(float[] heights, int res)
        {
            int wres = m_Req.m_WorldResolution;
            var world = new float[wres * wres];
            float wstep = 2f * GenRequest.kWorldHalf / wres;
            float sea = m_Req.m_SeaLevel;
            float lo = m_Req.m_MinHeight + 0.5f;
            float hi = m_Req.m_MaxHeight - 0.5f;
            float ratio = (float)res / (2f * kHalf);

            // Full-octave layer cache across the world map (56 m nodes): keeps ridge positions, hill detail,
            // hardness, and coastal geology consistent across the ±7168 m boundary.
            const float wcell = 2f * GenRequest.kWorldHalf / kLNodes;
            BuildLayers(-GenRequest.kWorldHalf, wcell, lod: false, skipInside: kHalf - 4f * wcell);

            // Two-tier world backdrop erosion: high-detail 28 m inner ring (±14.3 km) + 112 m far horizon (±28.7 km).
            float[] innerDelta = BuildWorldErosionGrid(kWorldInnerRes, kWorldInnerHalf, heights, res, wcell, sea, doClimate: true);
            float[] outerDelta = BuildWorldErosionGrid(kWorldOuterRes, GenRequest.kWorldHalf, heights, res, wcell, sea, doClimate: false);

            // Precompute exact C0 perimeter height offset (playable edge - unblended world at edge) on all 4 sides
            // so we decay only the difference to 0 outside ±kHalf — preserving mountain slope across the border with
            // zero flat shelf or pinched crease.
            float[] deltaWest = new float[kBorderStripSamples];
            float[] deltaEast = new float[kBorderStripSamples];
            float[] deltaSouth = new float[kBorderStripSamples];
            float[] deltaNorth = new float[kBorderStripSamples];
            BuildBorderDeltaStrips(heights, res, ratio, wstep, wcell, sea, lo, hi, innerDelta, outerDelta,
                deltaWest, deltaEast, deltaSouth, deltaNorth);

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
                        LayerPixel(b.Row, -GenRequest.kWorldHalf, wcell, x, b.L);
                        h = EvalWorldRaw(x, z, b.L, sea, lo, hi, innerDelta, outerDelta);
                        float outside = Math.Max(Math.Abs(x) - kHalf, Math.Abs(z) - kHalf);
                        if (outside < kWorldDeltaBlend)
                        {
                            float delta = SampleBorderDelta(x, z, deltaWest, deltaEast, deltaSouth, deltaNorth);
                            h += delta * (1f - SmoothStep(0f, kWorldDeltaBlend, Math.Max(0f, outside)));
                            h = h < lo ? lo : (h > hi ? hi : h);
                        }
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

        /// <summary>Evaluates full-octave world backdrop height (absolute Y) including blended two-tier world erosion.</summary>
        private float EvalWorldRaw(float x, float z, float[] L, float sea, float lo, float hi, float[] innerDelta, float[] outerDelta)
        {
            RiverSample river = SampleRiver(x, z);
            float h = RiverCarve(TrendBesideRiver(x, z, ShapeWith(x, z, lod: false, bowls: true, L), river), river);

            float ed = SampleWorldDelta(x, z, innerDelta, outerDelta);
            h += ed;
            h += sea;
            return h < lo ? lo : (h > hi ? hi : h);
        }

        private static float SampleWorldDelta(float x, float z, float[] innerDelta, float[] outerDelta)
        {
            float dOut = 0f;
            if (outerDelta != null)
            {
                float oCell = 2f * GenRequest.kWorldHalf / kWorldOuterRes;
                float ox = Clamp((x + GenRequest.kWorldHalf) / oCell - 0.5f, 0f, kWorldOuterRes - 1);
                float oz = Clamp((z + GenRequest.kWorldHalf) / oCell - 0.5f, 0f, kWorldOuterRes - 1);
                dOut = BSplineN(outerDelta, kWorldOuterRes, ox, oz);
            }
            if (innerDelta == null)
            {
                return dOut;
            }
            float rMax = Math.Max(Math.Abs(x), Math.Abs(z));
            if (rMax >= kWorldInnerFadeHi)
            {
                return dOut;
            }
            float iCell = 2f * kWorldInnerHalf / kWorldInnerRes;
            float ix = Clamp((x + kWorldInnerHalf) / iCell - 0.5f, 0f, kWorldInnerRes - 1);
            float iz = Clamp((z + kWorldInnerHalf) / iCell - 0.5f, 0f, kWorldInnerRes - 1);
            float dIn = BSplineN(innerDelta, kWorldInnerRes, ix, iz);
            if (rMax <= kWorldInnerFadeLo)
            {
                return dIn;
            }
            float blend = SmoothStep(kWorldInnerFadeLo, kWorldInnerFadeHi, rMax);
            return dIn + (dOut - dIn) * blend;
        }

        private void BuildBorderDeltaStrips(float[] heights, int res, float ratio, float wstep, float wcell,
            float sea, float lo, float hi, float[] innerDelta, float[] outerDelta,
            float[] deltaWest, float[] deltaEast, float[] deltaSouth, float[] deltaNorth)
        {
            float inset = wstep * 0.5f;
            float xW = -kHalf + inset, xE = kHalf - inset;
            float zS = -kHalf + inset, zN = kHalf - inset;

            // West (x = -kHalf) and East (x = +kHalf), indexed by z in [-kHalf, +kHalf].
            using var buffers = new System.Threading.ThreadLocal<LayerBuffers>(() => new LayerBuffers());
            Parallel.For(0, kBorderStripSamples, i =>
            {
                LayerBuffers b = buffers.Value;
                float t = (i + 0.5f) / kBorderStripSamples;
                float z = -kHalf + t * (2f * kHalf);
                float zc = Clamp(z, zS, zN);
                LayerRow(-GenRequest.kWorldHalf, wcell, zc, b.Row);

                LayerPixel(b.Row, -GenRequest.kWorldHalf, wcell, xW, b.L);
                float playW = AverageBlock(heights, res, (xW - inset + kHalf) * ratio, (zc - inset + kHalf) * ratio, wstep * ratio);
                deltaWest[i] = playW - EvalWorldRaw(xW, zc, b.L, sea, lo, hi, innerDelta, outerDelta);

                LayerPixel(b.Row, -GenRequest.kWorldHalf, wcell, xE, b.L);
                float playE = AverageBlock(heights, res, (xE - inset + kHalf) * ratio, (zc - inset + kHalf) * ratio, wstep * ratio);
                deltaEast[i] = playE - EvalWorldRaw(xE, zc, b.L, sea, lo, hi, innerDelta, outerDelta);
            });

            // South (z = -kHalf) and North (z = +kHalf), indexed by x in [-kHalf, +kHalf].
            var rowS = new float[kLSide * kLayers];
            var rowN = new float[kLSide * kLayers];
            LayerRow(-GenRequest.kWorldHalf, wcell, zS, rowS);
            LayerRow(-GenRequest.kWorldHalf, wcell, zN, rowN);
            Parallel.For(0, kBorderStripSamples, i =>
            {
                LayerBuffers b = buffers.Value;
                float t = (i + 0.5f) / kBorderStripSamples;
                float x = -kHalf + t * (2f * kHalf);
                float xc = Clamp(x, xW, xE);

                LayerPixel(rowS, -GenRequest.kWorldHalf, wcell, xc, b.L);
                float playS = AverageBlock(heights, res, (xc - inset + kHalf) * ratio, (zS - inset + kHalf) * ratio, wstep * ratio);
                deltaSouth[i] = playS - EvalWorldRaw(xc, zS, b.L, sea, lo, hi, innerDelta, outerDelta);

                LayerPixel(rowN, -GenRequest.kWorldHalf, wcell, xc, b.L);
                float playN = AverageBlock(heights, res, (xc - inset + kHalf) * ratio, (zN - inset + kHalf) * ratio, wstep * ratio);
                deltaNorth[i] = playN - EvalWorldRaw(xc, zN, b.L, sea, lo, hi, innerDelta, outerDelta);
            });
        }

        private static float SampleStrip(float[] strip, float coord)
        {
            float f = (coord + kHalf) / (2f * kHalf) * kBorderStripSamples - 0.5f;
            int i0 = Clamp((int)Math.Floor(f), 0, kBorderStripSamples - 1);
            int i1 = Math.Min(kBorderStripSamples - 1, i0 + 1);
            float t = Clamp(f - i0, 0f, 1f);
            return strip[i0] + (strip[i1] - strip[i0]) * t;
        }

        private static float SampleBorderDelta(float x, float z, float[] deltaWest, float[] deltaEast, float[] deltaSouth, float[] deltaNorth)
        {
            float ox = Math.Abs(x) - kHalf;
            float oz = Math.Abs(z) - kHalf;
            if (ox >= oz)
            {
                return SampleStrip(x < 0f ? deltaWest : deltaEast, Clamp(z, -kHalf, kHalf));
            }
            return SampleStrip(z < 0f ? deltaSouth : deltaNorth, Clamp(x, -kHalf, kHalf));
        }

        /// <summary>
        /// Builds a world-backdrop erosion/sediment/climate height-delta grid (negative = carved valleys/gullies,
        /// positive = talus scree) covering [-halfSpan, +halfSpan] at n x n resolution. Inside ±kHalf, the grid is
        /// seeded with the finished playable terrain (keep = 0) so drainage flows continuously across the map border.
        /// </summary>
        private float[] BuildWorldErosionGrid(int n, float halfSpan, float[] playableHeights, int playableRes,
            float wcell, float sea, bool doClimate)
        {
            float strength = Math.Max(0f, m_Req.m_Erosion) * (m_Out.m_Biome?.m_ErosionScale ?? 1f);
            if (strength <= 0f)
            {
                return null;
            }
            bool hardEro = !m_Req.Flag(Flags.NoHardnessErosion);
            bool useBucket = !m_Req.Flag(Flags.NoBucketFlood);
            float cell = 2f * halfSpan / n;
            float cellArea = cell * cell;
            float playRatio = (float)playableRes / (2f * kHalf);
            int total = n * n;

            var g = new float[total];
            var hardGrid = new float[total];
            var keep = new float[total];

            using var buffers = new System.Threading.ThreadLocal<LayerBuffers>(() => new LayerBuffers());
            Parallel.For(0, n, z =>
            {
                LayerBuffers b = buffers.Value;
                float wz = -halfSpan + (z + 0.5f) * cell;
                bool zIn = Math.Abs(wz) < kHalf;
                LayerRow(-GenRequest.kWorldHalf, wcell, wz, b.Row);
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    float wx = -halfSpan + (x + 0.5f) * cell;
                    int i = row + x;
                    if (zIn && Math.Abs(wx) < kHalf)
                    {
                        g[i] = AverageBlock(playableHeights, playableRes, (wx - cell * 0.5f + kHalf) * playRatio,
                            (wz - cell * 0.5f + kHalf) * playRatio, cell * playRatio) - sea;
                        hardGrid[i] = hardEro ? HardnessAt(wx, wz) : 0.5f;
                        keep[i] = 0f;
                    }
                    else
                    {
                        LayerPixel(b.Row, -GenRequest.kWorldHalf, wcell, wx, b.L);
                        RiverSample rv = SampleRiver(wx, wz);
                        float h = RiverCarve(TrendBesideRiver(wx, wz, ShapeWith(wx, wz, lod: false, bowls: true, b.L), rv), rv);
                        g[i] = h;
                        hardGrid[i] = m_FNeedHardLayer ? Clamp(b.L[kLHard], 0f, 1f) : (hardEro ? HardnessAt(wx, wz) : 0.5f);

                        float k = SmoothStep(4f, 15f, h);
                        if (rv.m_Has)
                        {
                            k *= SmoothStep(rv.m_W + kBankFade, rv.m_W + kBankReach, rv.m_D);
                        }
                        float outside = Math.Max(Math.Abs(wx) - kHalf, Math.Abs(wz) - kHalf);
                        k *= SmoothStep(-cell, 140f, outside);
                        float outerEdge = halfSpan - Math.Max(Math.Abs(wx), Math.Abs(wz));
                        k *= SmoothStep(cell, 4f * cell, outerEdge);
                        keep[i] = k;
                    }
                }
            });

            var cut = new float[total];
            DrainGrid(g, n, useBucket, out int[] p0, out int[] acc0, out int[] ord0, out int cnt0);

            if (hardEro)
            {
                // Saddle-breach V-notches on closed hollows outside the playable border.
                var targetH = (float[])g.Clone();
                for (int k = cnt0 - 1; k >= 0; k--)
                {
                    int u = ord0[k];
                    int p = p0[u];
                    if (p < 0 || acc0[u] < 3 || keep[p] <= 0.15f || targetH[u] <= 0.4f)
                    {
                        continue;
                    }
                    float step = (p % n == u % n || p / n == u / n) ? cell : cell * kDiag;
                    float wantP = targetH[u] - 0.0025f * step;
                    if (wantP < targetH[p])
                    {
                        float maxRimCut = (14f + 22f * (1f - hardGrid[p])) * strength * keep[p];
                        float newP = Math.Max(g[p] - maxRimCut, Math.Max(0.4f, wantP));
                        if (newP < targetH[p])
                        {
                            targetH[p] = newP;
                        }
                    }
                }
                var breach = new float[total];
                for (int i = 0; i < total; i++)
                {
                    breach[i] = Math.Max(0f, g[i] - targetH[i]);
                }
                FlareChamferVNotchScaled(breach, n, 0.34f, cell);
                for (int i = 0; i < total; i++)
                {
                    breach[i] = g[i] > 0.4f ? Math.Min(breach[i] * keep[i], g[i] - 0.4f) : 0f;
                }
                float[] breachSm = BoxBlur(breach, n, 1);
                var eroBase = new float[total];
                for (int i = 0; i < total; i++)
                {
                    float c = Math.Max(breachSm[i], 0.85f * breach[i]) * keep[i];
                    cut[i] = c;
                    eroBase[i] = c;
                }
                RunWorldHardnessGullyRound(g, cut, hardGrid, keep, eroBase, p0, acc0, ord0, cnt0, n, strength, cell, cellArea);

                // Second drainage + gully round on the high-detail inner backdrop so ridges & spurs match playable sharpness.
                if (doClimate)
                {
                    var h1 = new float[total];
                    for (int i = 0; i < total; i++)
                    {
                        h1[i] = g[i] - cut[i];
                    }
                    DrainGrid(h1, n, useBucket, out int[] p1, out int[] acc1, out int[] ord1, out int cnt1);
                    RunWorldHardnessGullyRound(h1, cut, hardGrid, keep, eroBase, p1, acc1, ord1, cnt1, n, strength, cell, cellArea);
                    p0 = p1;
                    acc0 = acc1;
                }
            }
            else
            {
                var e = new float[total];
                Parallel.For(0, n, z =>
                {
                    for (int x = 0; x < n; x++)
                    {
                        int i = z * n + x;
                        int p = p0[i];
                        if (p < 0 || keep[i] <= 0f)
                        {
                            continue;
                        }
                        float d = (p % n == x || p / n == z) ? cell : cell * kDiag;
                        float slope = Math.Max(0f, (g[i] - g[p]) / d);
                        float a = (float)Math.Sqrt(acc0[i] * cellArea / 10000f);
                        e[i] = Math.Min(20f, 7f * strength * a * Math.Min(slope, 1.2f)) * keep[i];
                    }
                });
                e = BoxBlur(e, n, 1);
                for (int i = 0; i < total; i++)
                {
                    cut[i] = Math.Min(e[i], 30f * strength);
                }
            }

            // Build signed delta (negative = eroded valleys/troughs, positive = scree aprons).
            var hCur = new float[total];
            for (int i = 0; i < total; i++)
            {
                hCur[i] = g[i] - cut[i];
            }

            if (doClimate)
            {
                if (!m_Req.Flag(Flags.NoClimateGlacial))
                {
                    ApplyWorldGlacialTroughs(hCur, hardGrid, keep, p0, acc0, n, cell);
                }
                if (!m_Req.Flag(Flags.NoTalusScree))
                {
                    ApplyWorldTalusScree(hCur, hardGrid, keep, n, cell);
                }
            }

            var delta = new float[total];
            for (int i = 0; i < total; i++)
            {
                delta[i] = (hCur[i] - g[i]) * keep[i];
            }
            return delta;
        }

        private static void FlareChamferVNotchScaled(float[] breach, int n, float sideSlope, float cell)
        {
            float sCard = sideSlope * cell, sDiag = sCard * kDiag;
            for (int z = 0; z < n; z++)
            {
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    float v = breach[i];
                    if (x > 0) v = Math.Max(v, breach[i - 1] - sCard);
                    if (z > 0)
                    {
                        v = Math.Max(v, breach[i - n] - sCard);
                        if (x > 0) v = Math.Max(v, breach[i - n - 1] - sDiag);
                        if (x + 1 < n) v = Math.Max(v, breach[i - n + 1] - sDiag);
                    }
                    breach[i] = v;
                }
            }
            for (int z = n - 1; z >= 0; z--)
            {
                int row = z * n;
                for (int x = n - 1; x >= 0; x--)
                {
                    int i = row + x;
                    float v = breach[i];
                    if (x + 1 < n) v = Math.Max(v, breach[i + 1] - sCard);
                    if (z + 1 < n)
                    {
                        v = Math.Max(v, breach[i + n] - sCard);
                        if (x + 1 < n) v = Math.Max(v, breach[i + n + 1] - sDiag);
                        if (x > 0) v = Math.Max(v, breach[i + n - 1] - sDiag);
                    }
                    breach[i] = v;
                }
            }
        }

        private static void FlareHardnessVNotchScaled(float[] e, float[] hardGrid, int n, float cell)
        {
            for (int z = 0; z < n; z++)
            {
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    float slope = 0.18f + 0.28f * hardGrid[i];
                    float sCard = slope * cell, sDiag = sCard * kDiag;
                    float v = e[i];
                    if (x > 0) v = Math.Max(v, e[i - 1] - sCard);
                    if (z > 0)
                    {
                        v = Math.Max(v, e[i - n] - sCard);
                        if (x > 0) v = Math.Max(v, e[i - n - 1] - sDiag);
                        if (x + 1 < n) v = Math.Max(v, e[i - n + 1] - sDiag);
                    }
                    e[i] = v;
                }
            }
            for (int z = n - 1; z >= 0; z--)
            {
                int row = z * n;
                for (int x = n - 1; x >= 0; x--)
                {
                    int i = row + x;
                    float slope = 0.18f + 0.28f * hardGrid[i];
                    float sCard = slope * cell, sDiag = sCard * kDiag;
                    float v = e[i];
                    if (x + 1 < n) v = Math.Max(v, e[i + 1] - sCard);
                    if (z + 1 < n)
                    {
                        v = Math.Max(v, e[i + n] - sCard);
                        if (x + 1 < n) v = Math.Max(v, e[i + n + 1] - sDiag);
                        if (x > 0) v = Math.Max(v, e[i + n - 1] - sDiag);
                    }
                    e[i] = v;
                }
            }
        }

        private static void RunWorldHardnessGullyRound(float[] h, float[] cut, float[] hardGrid, float[] keep, float[] eroBase,
            int[] parent, int[] acc, int[] order, int count, int n, float strength, float cell, float cellArea)
        {
            var e = new float[n * n];
            Parallel.For(0, n, z =>
            {
                for (int x = 0; x < n; x++)
                {
                    int i = z * n + x;
                    int p = parent[i];
                    if (p < 0 || keep[i] <= 0f || h[i] <= 0.4f)
                    {
                        continue;
                    }
                    float d = (p % n == x || p / n == z) ? cell : cell * kDiag;
                    float slope = Math.Max(0f, (h[i] - h[p]) / d);
                    if (slope <= 0.004f)
                    {
                        continue;
                    }
                    float a = (float)Math.Sqrt(acc[i] * cellArea / 10000f);
                    float soft = 1f - hardGrid[i];
                    float flatTaper = SmoothStep(0.012f, 0.045f, slope);
                    float sClamped = Math.Min(slope, 1.2f);
                    float sPow = MathF.Sqrt(sClamped * MathF.Sqrt(sClamped)) * flatTaper;
                    float erod = 0.28f + 1.65f * soft * (0.35f + 0.65f * soft);
                    e[i] = Math.Min(18f + 26f * soft, 6.8f * strength * erod * a * sPow) * keep[i];
                }
            });
            FlareHardnessVNotchScaled(e, hardGrid, n, cell);
            for (int i = 0; i < e.Length; i++)
            {
                e[i] = h[i] > 0.4f ? Math.Min(e[i] * keep[i], h[i] - 0.4f) : 0f;
            }
            float[] eSm = BoxBlur(e, n, 1);
            for (int i = 0; i < e.Length; i++)
            {
                float cap = Math.Max(eroBase[i], (24f + 40f * (1f - hardGrid[i])) * strength);
                float maxAdd = Math.Max(0f, cap - cut[i]);
                e[i] = Math.Min((0.55f * e[i] + 0.45f * eSm[i]) * keep[i], maxAdd);
            }
            ClampGullyMonotonic(h, parent, order, count, e);
            for (int i = 0; i < cut.Length; i++)
            {
                cut[i] += e[i];
            }
        }

        /// <summary>Scale-aware glacial U-trough widening for the 28 m inner world backdrop (mirrors ClimateWater.cs).</summary>
        private void ApplyWorldGlacialTroughs(float[] h, float[] hardGrid, float[] keep, int[] parent, int[] acc, int n, float cell)
        {
            float snowLine = GlacialSnowLine();
            if (snowLine > 1e5f)
            {
                return;
            }
            int total = n * n;
            float areaRatio = (cell / kCtrlCell) * (cell / kCtrlCell);
            var iceAcc = new float[total];
            bool anySnow = false;
            for (int i = 0; i < total; i++)
            {
                float s = SmoothStep(snowLine - 60f, snowLine + 120f, h[i]);
                if (s > 0.01f)
                {
                    iceAcc[i] = s * areaRatio;
                    anySnow = true;
                }
            }
            if (!anySnow)
            {
                return;
            }
            int qt = BuildDrainOrder(parent, out int[] ord);
            for (int k = 0; k < qt; k++)
            {
                int u = ord[k];
                float ice = iceAcc[u];
                if (ice <= 0f)
                {
                    continue;
                }
                int p = parent[u];
                if (p >= 0)
                {
                    float ablate = h[p] < snowLine - 180f ? 0.97f : 1.0f;
                    iceAcc[p] += ice * ablate;
                }
            }

            float maxR = 154f / cell; // ~154 m half-width in grid cells
            int minAcc = Math.Max(4, (int)(22f / areaRatio));
            var dist = new float[total];
            var axisH = new float[total];
            var axisW = new float[total];
            bool anyAxis = false;
            for (int i = 0; i < total; i++)
            {
                if (iceAcc[i] >= 18f && acc[i] >= minAcc && keep[i] > 0.18f && h[i] > 3f)
                {
                    dist[i] = 0f;
                    axisH[i] = h[i];
                    axisW[i] = SmoothStep(15f, 180f, iceAcc[i]);
                    anyAxis = true;
                }
                else
                {
                    dist[i] = maxR + 2f;
                }
            }
            if (!anyAxis)
            {
                return;
            }

            const float aStep = 1f, bStep = 1.4142f;
            for (int z = 0; z < n; z++)
            {
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    float bd = dist[i];
                    int src = -1;
                    if (x > 0 && dist[i - 1] + aStep < bd) { bd = dist[i - 1] + aStep; src = i - 1; }
                    if (z > 0)
                    {
                        if (dist[i - n] + aStep < bd) { bd = dist[i - n] + aStep; src = i - n; }
                        if (x > 0 && dist[i - n - 1] + bStep < bd) { bd = dist[i - n - 1] + bStep; src = i - n - 1; }
                        if (x < n - 1 && dist[i - n + 1] + bStep < bd) { bd = dist[i - n + 1] + bStep; src = i - n + 1; }
                    }
                    if (src >= 0 && bd <= maxR)
                    {
                        dist[i] = bd;
                        axisH[i] = axisH[src];
                        axisW[i] = axisW[src];
                    }
                }
            }
            for (int z = n - 1; z >= 0; z--)
            {
                int row = z * n;
                for (int x = n - 1; x >= 0; x--)
                {
                    int i = row + x;
                    float bd = dist[i];
                    int src = -1;
                    if (x < n - 1 && dist[i + 1] + aStep < bd) { bd = dist[i + 1] + aStep; src = i + 1; }
                    if (z < n - 1)
                    {
                        if (dist[i + n] + aStep < bd) { bd = dist[i + n] + aStep; src = i + n; }
                        if (x < n - 1 && dist[i + n + 1] + bStep < bd) { bd = dist[i + n + 1] + bStep; src = i + n + 1; }
                        if (x > 0 && dist[i + n - 1] + bStep < bd) { bd = dist[i + n - 1] + bStep; src = i + n - 1; }
                    }
                    if (src >= 0 && bd <= maxR)
                    {
                        dist[i] = bd;
                        axisH[i] = axisH[src];
                        axisW[i] = axisW[src];
                    }
                }
            }

            var gCut = new float[total];
            Parallel.For(1, n - 1, z =>
            {
                int row = z * n;
                for (int x = 1; x < n - 1; x++)
                {
                    int i = row + x;
                    if (keep[i] <= 0.10f)
                    {
                        continue;
                    }
                    float d = dist[i];
                    if (d <= 0.01f || d >= maxR || axisW[i] <= 0.04f)
                    {
                        continue;
                    }
                    float r = maxR * (0.5f + 0.5f * axisW[i]);
                    if (d >= r)
                    {
                        continue;
                    }
                    float f = d / r;
                    float wallH = 38f + 32f * hardGrid[i];
                    float uTarget = axisH[i] + wallH * f * f;
                    if (uTarget < h[i])
                    {
                        float edgeFade = 1f - SmoothStep(0.50f, 1.0f, f);
                        float rockEase = 1f - 0.25f * hardGrid[i];
                        gCut[i] = Clamp((h[i] - uTarget) * (0.55f + 0.30f * axisW[i]) * rockEase, 0f, 22f) * edgeFade * keep[i];
                    }
                }
            });

            gCut = BoxBlur(gCut, n, 1);
            for (int i = 0; i < total; i++)
            {
                float c = gCut[i] * keep[i];
                if (c > 0.05f && h[i] - c > 1.0f)
                {
                    h[i] -= c;
                }
            }
        }

        /// <summary>One-pass cliff-foot talus scree relaxation for the inner world backdrop.</summary>
        private static void ApplyWorldTalusScree(float[] h, float[] hardGrid, float[] keep, int n, float cell)
        {
            int total = n * n;
            var add = new float[total];
            Parallel.For(1, n - 1, z =>
            {
                int row = z * n;
                for (int x = 1; x < n - 1; x++)
                {
                    int i = row + x;
                    if (keep[i] <= 0.15f || h[i] <= 2f)
                    {
                        continue;
                    }
                    float hiNb = Math.Max(Math.Max(h[i - 1], h[i + 1]), Math.Max(h[i - n], h[i + n]));
                    float drop = hiNb - h[i];
                    float maxStep = (0.48f + 0.22f * hardGrid[i]) * cell;
                    if (drop > maxStep)
                    {
                        add[i] = Math.Min(6.5f, (drop - maxStep) * 0.32f) * keep[i];
                    }
                }
            });
            add = BoxBlur(add, n, 1);
            for (int i = 0; i < total; i++)
            {
                h[i] += add[i] * keep[i];
            }
        }
    }
}
