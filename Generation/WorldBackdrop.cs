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
            BuildBackdropRiverSources();
            if (m_Req.m_BackdropWaterResolution > 0)
            {
                BuildBackdropWater(m_Req.m_BackdropWaterResolution);
            }
        }

        /// <summary>Evaluates full-octave world backdrop height (absolute Y) including blended two-tier world erosion.</summary>
        private float EvalWorldRaw(float x, float z, float[] L, float sea, float lo, float hi, float[] innerDelta, float[] outerDelta)
        {
            RiverSample river = SampleRiver(x, z);
            if (river.m_Has)
            {
                // CS2's backdrop water simulation runs on a 56 m grid; widen narrow channels outside the playable border
                // so the downscaled 56 m riverbed stays continuously below water surface instead of pinching shut.
                float outside = Math.Max(Math.Abs(x) - kHalf, Math.Abs(z) - kHalf);
                float widen = SmoothStep(120f, 450f, outside);
                if (widen > 0f && river.m_W < Cs2Contract.kMinBackdropHalfWidth)
                {
                    river.m_W += (Cs2Contract.kMinBackdropHalfWidth - river.m_W) * widen;
                }
            }
            float h = RiverCarve(ShapeWith(x, z, lod: false, bowls: true, L), river);
            if (m_Creeks != null)
            {
                h = CreekBackdropCarve(x, z, h);
            }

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
            float cell = 2f * halfSpan / n;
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
                        hardGrid[i] = HardnessAt(wx, wz);
                        keep[i] = 0f;
                    }
                    else
                    {
                        LayerPixel(b.Row, -GenRequest.kWorldHalf, wcell, wx, b.L);
                        RiverSample rv = SampleRiver(wx, wz);
                        float outside = Math.Max(Math.Abs(wx) - kHalf, Math.Abs(wz) - kHalf);
                        if (rv.m_Has)
                        {
                            float widen = SmoothStep(120f, 450f, outside);
                            if (widen > 0f && rv.m_W < Cs2Contract.kMinBackdropHalfWidth)
                            {
                                rv.m_W += (Cs2Contract.kMinBackdropHalfWidth - rv.m_W) * widen;
                            }
                        }
                        float h = RiverCarve(ShapeWith(wx, wz, lod: false, bowls: true, b.L), rv);
                        if (m_Creeks != null)
                        {
                            h = CreekBackdropCarve(wx, wz, h);
                        }
                        g[i] = h;
                        hardGrid[i] = Clamp(b.L[kLHard], 0f, 1f);

                        float k = SmoothStep(4f, 15f, h);
                        if (rv.m_Has)
                        {
                            k *= SmoothStep(rv.m_W + kBankFade, rv.m_W + kBankReach, rv.m_D);
                        }
                        if (m_Creeks != null && !float.IsNaN(CreekBackdropSurfaceAt(wx, wz, 140f)))
                        {
                            k *= float.IsNaN(CreekBackdropSurfaceAt(wx, wz, 35f)) ? 0.45f : 0f;
                        }
                        k *= SmoothStep(-cell, 140f, outside);
                        float outerEdge = halfSpan - Math.Max(Math.Abs(wx), Math.Abs(wz));
                        k *= SmoothStep(cell, 4f * cell, outerEdge);
                        keep[i] = k;
                    }
                }
            });

            RunErosionCore(g, hardGrid, keep, n, cell, strength, rounds: doClimate ? 2 : 1, minBreachAcc: 3,
                out float[] cut, out _, out int[] p0, out int[] acc0);

            // Build signed delta (negative = eroded valleys/troughs, positive = scree aprons).
            var hCur = new float[total];
            for (int i = 0; i < total; i++)
            {
                hCur[i] = g[i] - cut[i];
            }

            if (doClimate)
            {
                ApplyWorldGlacialTroughs(hCur, hardGrid, keep, p0, acc0, n, cell);
                ApplyWorldTalusScree(hCur, hardGrid, keep, n, cell);
            }

            var delta = new float[total];
            for (int i = 0; i < total; i++)
            {
                delta[i] = (hCur[i] - g[i]) * keep[i];
            }
            return delta;
        }

        /// <summary>
        /// Copies final Stage-B playable heights into the inner ±7168 m square of m_WorldHeights and decays any
        /// Stage-B outside-connection border delta out over kWorldDeltaBlend (380 m) so border exits never leave a step seam.
        /// </summary>
        private void SyncPlayableIntoWorld(float[] heights, int res)
        {
            float[] world = m_Out.m_WorldHeights;
            int wres = m_Out.m_WorldResolution;
            if (world == null || wres <= 0)
            {
                return;
            }
            float wstep = 2f * GenRequest.kWorldHalf / wres;
            float ratio = (float)res / (2f * kHalf);
            float lo = m_Req.m_MinHeight + 0.5f;
            float hi = m_Req.m_MaxHeight - 0.5f;
            int z0 = Math.Max(0, (int)((-kHalf + GenRequest.kWorldHalf) / wstep));
            int z1 = Math.Min(wres - 1, (int)((kHalf + GenRequest.kWorldHalf) / wstep));
            int x0 = z0, x1 = z1;

            // Record Stage-B height delta along the 4 playable sides before overwriting inner world cells.
            var dWest = new float[kBorderStripSamples];
            var dEast = new float[kBorderStripSamples];
            var dSouth = new float[kBorderStripSamples];
            var dNorth = new float[kBorderStripSamples];
            float inset = wstep * 0.5f;
            float xW = -kHalf + inset, xE = kHalf - inset;
            float zS = -kHalf + inset, zN = kHalf - inset;
            int xiW = Clamp((int)((xW + GenRequest.kWorldHalf) / wstep), 0, wres - 1);
            int xiE = Clamp((int)((xE + GenRequest.kWorldHalf) / wstep), 0, wres - 1);
            int ziS = Clamp((int)((zS + GenRequest.kWorldHalf) / wstep), 0, wres - 1);
            int ziN = Clamp((int)((zN + GenRequest.kWorldHalf) / wstep), 0, wres - 1);
            bool anyBorderDelta = false;
            for (int i = 0; i < kBorderStripSamples; i++)
            {
                float t = (i + 0.5f) / kBorderStripSamples;
                float coord = -kHalf + t * (2f * kHalf);
                float zc = Clamp(coord, zS, zN);
                float xc = Clamp(coord, xW, xE);
                int zi = Clamp((int)((zc + GenRequest.kWorldHalf) / wstep), 0, wres - 1);
                int xi = Clamp((int)((xc + GenRequest.kWorldHalf) / wstep), 0, wres - 1);

                float pW = AverageBlock(heights, res, (xW - inset + kHalf) * ratio, (zc - inset + kHalf) * ratio, wstep * ratio);
                float pE = AverageBlock(heights, res, (xE - inset + kHalf) * ratio, (zc - inset + kHalf) * ratio, wstep * ratio);
                float pS = AverageBlock(heights, res, (xc - inset + kHalf) * ratio, (zS - inset + kHalf) * ratio, wstep * ratio);
                float pN = AverageBlock(heights, res, (xc - inset + kHalf) * ratio, (zN - inset + kHalf) * ratio, wstep * ratio);

                dWest[i] = pW - world[zi * wres + xiW];
                dEast[i] = pE - world[zi * wres + xiE];
                dSouth[i] = pS - world[ziS * wres + xi];
                dNorth[i] = pN - world[ziN * wres + xi];
                if (Math.Abs(dWest[i]) > 0.01f || Math.Abs(dEast[i]) > 0.01f || Math.Abs(dSouth[i]) > 0.01f || Math.Abs(dNorth[i]) > 0.01f)
                {
                    anyBorderDelta = true;
                }
            }

            Parallel.For(z0, z1 + 1, zi =>
            {
                float z = -GenRequest.kWorldHalf + (zi + 0.5f) * wstep;
                if (Math.Abs(z) >= kHalf) return;
                int row = zi * wres;
                for (int xi = x0; xi <= x1; xi++)
                {
                    float x = -GenRequest.kWorldHalf + (xi + 0.5f) * wstep;
                    if (Math.Abs(x) >= kHalf) continue;
                    world[row + xi] = AverageBlock(heights, res, (x - wstep * 0.5f + kHalf) * ratio, (z - wstep * 0.5f + kHalf) * ratio, wstep * ratio);
                }
            });

            if (anyBorderDelta)
            {
                int pad = (int)Math.Ceiling(kWorldDeltaBlend / wstep) + 1;
                int bz0 = Math.Max(0, z0 - pad), bz1 = Math.Min(wres - 1, z1 + pad);
                int bx0 = Math.Max(0, x0 - pad), bx1 = Math.Min(wres - 1, x1 + pad);
                Parallel.For(bz0, bz1 + 1, zi =>
                {
                    float z = -GenRequest.kWorldHalf + (zi + 0.5f) * wstep;
                    int row = zi * wres;
                    for (int xi = bx0; xi <= bx1; xi++)
                    {
                        float x = -GenRequest.kWorldHalf + (xi + 0.5f) * wstep;
                        float outside = Math.Max(Math.Abs(x) - kHalf, Math.Abs(z) - kHalf);
                        if (outside <= 0f || outside >= kWorldDeltaBlend) continue;
                        float delta = SampleBorderDelta(x, z, dWest, dEast, dSouth, dNorth);
                        if (Math.Abs(delta) < 1e-3f) continue;
                        float h = world[row + xi] + delta * (1f - SmoothStep(0f, kWorldDeltaBlend, outside));
                        world[row + xi] = h < lo ? lo : (h > hi ? hi : h);
                    }
                });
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
            var iceAcc = AccumulateIceFlux(h, parent, total, snowLine, areaRatio, 0.97f);
            if (iceAcc == null)
            {
                return;
            }

            float maxR = 154f / cell; // ~154 m half-width in grid cells
            int minAcc = Math.Max(4, (int)(22f / areaRatio));
            if (!SeedGlacialAxes(iceAcc, acc, keep, h, total, minAcc, maxR, out float[] dist, out float[] axisH, out float[] axisW))
            {
                return;
            }
            ChamferGlacialAxes(dist, axisH, axisW, n, maxR);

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
