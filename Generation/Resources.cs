using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        // Shared tree-planting grid & exclusion thresholds (used by both PlantTrees and PlantBiomeTrees).
        private const float kTreeSpacing = 9f;
        private const float kTreeAgeMin = 0.15f, kTreeAgeMax = 0.9f, kTwoPi = 6.2831853f;
        private const float kTreeDryMargin = 0.5f, kTreeRoadMaskMax = 0.2f, kTreeGroundWMax = 0.7f, kTreeWaterWMax = 0.3f;
        private const int kTreeRngSalt = 0x7EE5, kTreeSpeciesNoiseSalt = 0x5BEC, kTreePickSalt = 0x51EC;

        // Deposit generation tuning constants.
        private const float kDepositFillRatio = 0.9f, kDepositGoalRatio = 0.96f, kDepositTol = 0.015f;
        private const float kDepositMinRad = 400f, kDepositMaxRad = 2600f, kDepositEdgeMargin = 400f;
        // Typical deposit radius (metres) used to size how many deposits a total area needs.
        private const double kDepositRefRadius = 2400.0;
        private const float kDepositSepScale = 1.25f, kDepositInitGap = 600f, kDepositRimFade = 0.82f;
        private const float kDepositScaleMin = 0.6f, kDepositScaleMax = 1.6f;
        private const int kDepositMaxIters = 8;

        /// <summary>
        /// Resource fields on the game's 256 x 256 grid (56 m cells), each 0..1. The game scales the totals to the base
        /// map's, so only the pattern matters. Ore: 4-6 deposits on high or hilly dry ground. Oil: 2-4 fields below the
        /// high mountains, offshore too. Fertile land: ~4 km regions on low, gentle, dry land. Groundwater: ~5 km
        /// regions under the lowlands. Forest density is on the 1024 grid.
        /// </summary>
        private void BuildResources()
        {
            const int cr = GenResult.kCellResolution;
            float sea = m_Req.m_SeaLevel;
            float cellSize = 2f * kHalf / cr;

            ComputeResourceGrid(cr, sea, cellSize, out float[] alt, out float[] slopes, out float[] wets, out float low, out int gentle);

            // Little gentle low land (mountains) means less farmland in total, not the full amount packed into valleys.
            // A region scales it too: thin cold soils, deserts farmed only where water reaches.
            Biome biome = m_Out.m_Biome;
            float riverFed = biome?.m_RiverFed ?? 0.25f;
            m_Out.m_FertilityScale = Clamp(gentle / (float)alt.Length / 0.25f, 0.35f, 1f) * Clamp(biome?.m_Fertile ?? 1f, 0.2f, 1f);
            m_Out.m_GroundWaterScale = Clamp(biome?.m_Aquifer ?? 1f, 0.3f, 1f);

            bool debugHardness = m_Req.Flag(Flags.RockHardness);
            bool resHardness = !m_Req.Flag(Flags.NoHardnessResources);
            float[] hard = BuildGeology(alt, slopes, wets, low, out float[] cFresh, resHardness);
            m_Out.m_Geology = debugHardness && !resHardness ? BuildHardnessGrid256() : hard;

            BuildFertilityAndGroundwater(cr, cellSize, alt, slopes, wets, hard, cFresh, low, riverFed,
                out float[] fert, out int fertCount, out float[] ground, out int groundCount);
            BuildOreAndOil(alt, slopes, wets, hard, biome, resHardness,
                out float[] ore, out int oreCount, out float oreScale, out float[] oil, out int oilCount, out float oilScale, out float hardShare);

            Log($"resources: {oreCount} ore deposits (x{oreScale:F2}, hard rock {hardShare:P0}), {oilCount} oil fields (x{oilScale:F2}), {fertCount} fertile regions, {groundCount} groundwater regions; fertile land on {Coverage(fert):P0} of the map " +
                $"(x{m_Out.m_FertilityScale:F2} of the base map's amount), " +
                $"groundwater under {Coverage(ground):P0}");

            float[] forest;
            if (biome != null)
            {
                BuildBiomeForest(biome, out forest, out float[] wetland, out float[] dFresh, out float[] dSea);
                if (m_Req.m_TreeTarget > 0)
                {
                    PlantBiomeTrees(biome, forest, wetland, dFresh, dSea, (int)(m_Req.m_TreeTarget * biome.m_TreeScale));
                }
            }
            else
            {
                forest = BuildDefaultForest(sea);
                if (m_Req.m_TreeTarget > 0)
                {
                    PlantTrees(forest, m_Req.m_TreeTarget);
                }
            }

            m_Out.m_Fertility = fert;
            m_Out.m_Ore = ore;
            m_Out.m_Oil = oil;
            m_Out.m_GroundWater = ground;
            m_Out.m_Forest = forest;
        }

        private void ComputeResourceGrid(int cr, float sea, float cellSize, out float[] alt, out float[] slopes, out float[] wets, out float low, out int gentle)
        {
            int n = kCtrlRes;
            int f = n / cr;
            alt = new float[cr * cr];
            slopes = new float[cr * cr];
            wets = new float[cr * cr];
            float[] altArr = alt, slopeArr = slopes, wetArr = wets;
            Parallel.For(0, cr, cz =>
            {
                for (int cx = 0; cx < cr; cx++)
                {
                    float sum = 0f, minH = float.MaxValue, maxH = float.MinValue;
                    int wet = 0;
                    for (int dz = 0; dz < f; dz++)
                    {
                        for (int dx = 0; dx < f; dx++)
                        {
                            int i = (cz * f + dz) * n + cx * f + dx;
                            float h = m_Hydro[i];
                            sum += h;
                            minH = Math.Min(minH, h);
                            maxH = Math.Max(maxH, h);
                            if (m_Surface[i] > h + 0.2f)
                            {
                                wet++;
                            }
                        }
                    }
                    int idx = cz * cr + cx;
                    altArr[idx] = sum / (f * f) - sea;
                    wetArr[idx] = wet / (float)(f * f);
                    slopeArr[idx] = (maxH - minH) / cellSize;
                }
            });

            // "Low" is measured from the lowest quarter of the dry land, so mountain maps with high valleys still get
            // farms.
            var dryAlt = new List<float>();
            for (int i = 0; i < alt.Length; i++)
            {
                if (wets[i] < 0.5f && alt[i] > 0.5f)
                {
                    dryAlt.Add(alt[i]);
                }
            }
            dryAlt.Sort();
            low = dryAlt.Count > 0 ? dryAlt[dryAlt.Count / 4] : 0f;

            gentle = 0;
            for (int i = 0; i < alt.Length; i++)
            {
                if (wets[i] < 0.5f && slopes[i] < 0.1f && alt[i] < low + 90f)
                {
                    gentle++;
                }
            }
        }

        private void BuildFertilityAndGroundwater(int cr, float cellSize, float[] alt, float[] slopes, float[] wets, float[] hard, float[] cFresh, float low, float riverFed,
            out float[] fert, out int fertCount, out float[] ground, out int groundCount)
        {
            // Fertility and groundwater suitability (0..1), smoothed over ~170 m (the slope term is speckled). Deep soil
            // and aquifers lie in sediment, most of all on river and lake plains (alluvium); dry regions keep them there.
            var fertSuit = new float[cr * cr];
            var groundSuit = new float[cr * cr];
            Parallel.For(0, cr, cz =>
            {
                for (int cx = 0; cx < cr; cx++)
                {
                    int idx = cz * cr + cx;
                    float a = alt[idx], slope = slopes[idx], wetFrac = wets[idx];
                    float plain = 1f - SmoothStep(150f, 1800f, cFresh[idx]);
                    float soil = (1f - 0.45f * hard[idx]) * (1f - riverFed + riverFed * plain) * (0.85f + 0.15f * plain);
                    fertSuit[idx] = (1f - SmoothStep(low + 20f, low + 160f, a)) * (1f - SmoothStep(0.06f, 0.2f, slope)) * (1f - wetFrac) * soil;
                    float aquifer = (1f - 0.6f * hard[idx]) * (1f - 0.8f * riverFed + 0.8f * riverFed * (1f - SmoothStep(200f, 2500f, cFresh[idx])));
                    groundSuit[idx] = (1f - SmoothStep(low + 10f, low + 220f, a)) * (1f - wetFrac) * aquifer;
                }
            });
            fertSuit = BoxBlur(fertSuit, cr, 1);
            groundSuit = BoxBlur(groundSuit, cr, 1);

            // A few large regions, like ore and oil. A region covers the suitable land inside an irregular blob, with a
            // soft edge (a sharp cut stair-stepped on slopes). Where flat land is scarce the blobs grow until they hold
            // the amount.
            var frng = new Rng(m_Req.m_Seed ^ 0x0FE271);
            fert = Deposits(ref frng, 3, 5, m_Req.m_FertileCells * m_Out.m_FertilityScale, m_NFert,
                i => fertSuit[i], i => SmoothStep(0.3f, 0.5f, fertSuit[i]) * (1f - SmoothStep(0.3f, 0.6f, wets[i])), out fertCount);
            if (FertileSum(fert) < 50f && !m_Req.Flag(Flags.NoFertileFallback))
            {
                // Every region fell on land under the suitability mask (desert and steep country), so the field is
                // empty. One region on the flattest low dry land instead (its own Rng: the other deposits keep their draws).
                var fbRng = new Rng(m_Req.m_Seed ^ 0x0FE2F1);
                int fbBest = -1;
                float lim = kHalf - 3200f;
                var cand = new List<(float score, int i)>();
                for (int i = 0; i < alt.Length; i++)
                {
                    float x = -kHalf + (i % cr + 0.5f) * cellSize, z = -kHalf + (i / cr + 0.5f) * cellSize;
                    if (wets[i] < 0.2f && alt[i] > 0.5f && Math.Abs(x) < lim && Math.Abs(z) < lim)
                    {
                        cand.Add((slopes[i] + 0.002f * Math.Max(0f, alt[i] - low), i));
                    }
                }
                cand.Sort((a, b) => a.score != b.score ? a.score.CompareTo(b.score) : a.i.CompareTo(b.i));
                if (cand.Count > 0)
                {
                    fbBest = cand[0].i;
                }
                if (fbBest >= 0)
                {
                    fert = Deposits(ref fbRng, 1, 1, m_Req.m_FertileCells * m_Out.m_FertilityScale, m_NFert,
                        i => 1f, i => wets[i] < 0.5f && alt[i] > 0.5f ? 1f : 0f, out fertCount, fbBest);
                    Log($"resources: no fertile land met the suitability mask; one region on the flattest low land (slope {slopes[fbBest]:F3}, {alt[fbBest]:F0} m), now on {Coverage(fert):P0} of the map (fertile-fallback)");
                }
            }
            ground = Deposits(ref frng, 2, 4, m_Req.m_GroundWaterCells * m_Out.m_GroundWaterScale, m_NGround,
                i => groundSuit[i], i => SmoothStep(0.25f, 0.45f, groundSuit[i]) * (1f - SmoothStep(0.3f, 0.6f, wets[i])), out groundCount);
        }

        private void BuildOreAndOil(float[] alt, float[] slopes, float[] wets, float[] hard, Biome biome, bool resHardness,
            out float[] ore, out int oreCount, out float oreScale, out float[] oil, out int oilCount, out float oilScale, out float hardShare)
        {
            // How much ore and oil: the base map's amount, more where the land is old hard rock (ore) or a sediment
            // basin (oil), and by region (shield country rich in ore, desert and prairie basins in oil); 0.5-1.6x, so a
            // map is never starved or flooded with them.
            hardShare = 0f;
            int dryCells = 0;
            for (int i = 0; i < hard.Length; i++)
            {
                if (wets[i] < 0.5f)
                {
                    hardShare += hard[i];
                    dryCells++;
                }
            }
            hardShare /= Math.Max(1, dryCells);
            oreScale = Clamp((0.65f + 1.5f * hardShare) * (biome?.m_OreBias ?? 1f), 0.5f, 1.6f);
            oilScale = Clamp((1.25f - 0.9f * hardShare) * (biome?.m_OilBias ?? 1f), 0.5f, 1.6f);
            int oreMin = Math.Max(2, (int)Math.Round(4 * oreScale)), oreMax = Math.Max(oreMin, (int)Math.Round(6 * oreScale));
            int oilMin = Math.Max(1, (int)Math.Round(2 * oilScale)), oilMax = Math.Max(oilMin, (int)Math.Round(4 * oilScale));

            var rng = new Rng(m_Req.m_Seed ^ 0x0DE905);
            // Ore in hard rock, on dry ground only (hard edge). Oil in sedimentary basins: plains, below the mountains,
            // and the shallow sea shelf, rarely under hard uplands or deep water.
            ore = resHardness
                ? Deposits(ref rng, oreMin, oreMax, m_Req.m_OreCells * oreScale, m_NOre,
                    i => (1f - wets[i]) * (0.04f + 0.96f * hard[i] * hard[i]) * (0.25f + 0.75f * SmoothStep(15f, 220f, alt[i])),
                    i => wets[i] < 0.5f ? 0.15f + 0.85f * SmoothStep(0.32f, 0.68f, hard[i]) : 0f, out oreCount)
                : Deposits(ref rng, oreMin, oreMax, m_Req.m_OreCells * oreScale, m_NOre,
                    i => (1f - wets[i]) * (0.1f + 0.9f * hard[i]) * (0.3f + 0.7f * SmoothStep(30f, 260f, alt[i]) * (0.4f + 0.6f * SmoothStep(0.05f, 0.3f, slopes[i]))),
                    i => wets[i] < 0.5f ? 1f : 0f, out oreCount);
            oil = resHardness
                ? Deposits(ref rng, oilMin, oilMax, m_Req.m_OilCells * oilScale, m_NOil,
                    i => (0.04f + 0.96f * (1f - hard[i]) * (1f - hard[i])) * (1f - SmoothStep(280f, 650f, alt[i]))
                         * (wets[i] > 0.5f && alt[i] < 0f ? 0.7f * (1f - SmoothStep(40f, 120f, -alt[i])) : 1f - 0.5f * wets[i]),
                    i => 0.15f + 0.85f * SmoothStep(0.28f, 0.68f, 1f - hard[i]), out oilCount)
                : Deposits(ref rng, oilMin, oilMax, m_Req.m_OilCells * oilScale, m_NOil,
                    i => (0.08f + 0.92f * (1f - hard[i])) * (1f - SmoothStep(300f, 700f, alt[i]))
                         * (wets[i] > 0.5f && alt[i] < 0f ? 0.7f * (1f - SmoothStep(40f, 120f, -alt[i])) : 1f - 0.5f * wets[i]),
                    i => 1f, out oilCount);
        }

        private bool SampleForestCell(int x, int z, int n, float sea, out float a, out float slope, out float gz, out float noise)
        {
            int i = z * n + x;
            float h = m_Hydro[i];
            if (m_Surface[i] > h - kTreeDryMargin)
            {
                a = slope = gz = noise = 0f;
                return false;
            }
            int x0 = Math.Max(0, x - 1), x1 = Math.Min(n - 1, x + 1);
            int z0 = Math.Max(0, z - 1), z1 = Math.Min(n - 1, z + 1);
            float gx = (m_Hydro[z * n + x1] - m_Hydro[z * n + x0]) / ((x1 - x0) * kCtrlCell);
            gz = (m_Hydro[z1 * n + x] - m_Hydro[z0 * n + x]) / ((z1 - z0) * kCtrlCell);
            slope = (float)Math.Sqrt(gx * gx + gz * gz);
            a = h - sea;
            float px = (-kHalf + (x + 0.5f) * kCtrlCell) / kHalf;
            float pz = (-kHalf + (z + 0.5f) * kCtrlCell) / kHalf;
            noise = m_NForest.Fbm(px * 3.7f + 300f, pz * 3.7f - 80f, 5);
            return true;
        }

        private bool IsTreeSiteBlocked(int c) =>
            m_Surface[c] > m_Hydro[c] - kTreeDryMargin || m_RoadMask[c] > kTreeRoadMaskMax
            || m_GroundW[c] > kTreeGroundWMax || m_WaterW[c] > kTreeWaterWMax;

        private static float BorderForestFadeFactor(float wx, float wz, float noise)
        {
            float edge = kHalf - Math.Max(Math.Abs(wx), Math.Abs(wz));
            return SmoothStep(20f, 340f, edge + 140f * noise);
        }

        private float[] BuildDefaultForest(float sea)
        {
            int n = kCtrlRes;
            bool borderFade = !m_Req.Flag(Flags.NoBorderForestFade);
            var forest = new float[n * n];
            Parallel.For(0, n, z =>
            {
                float wz = -kHalf + (z + 0.5f) * kCtrlCell;
                for (int x = 0; x < n; x++)
                {
                    if (!SampleForestCell(x, z, n, sea, out float a, out float slope, out _, out float noise))
                    {
                        continue;
                    }
                    float v = SmoothStep(0.12f, 0.38f, noise) * (1f - SmoothStep(750f, 1150f, a)) * (1f - SmoothStep(0.55f, 0.95f, slope))
                              * SmoothStep(0.5f, 2f, a);
                    if (borderFade)
                    {
                        float wx = -kHalf + (x + 0.5f) * kCtrlCell;
                        v *= BorderForestFadeFactor(wx, wz, noise);
                    }
                    forest[z * n + x] = v;
                }
            });
            return forest;
        }
        private static float FertileSum(float[] f)
        {
            float sum = 0f;
            foreach (float v in f)
            {
                sum += v;
            }
            return sum;
        }

        private static float[] BoxBlur(float[] f, int n, int r)
        {
            var tmp = new float[f.Length];
            var outp = new float[f.Length];
            for (int z = 0; z < n; z++)
            {
                for (int x = 0; x < n; x++)
                {
                    float sum = 0f;
                    int c = 0;
                    for (int d = -r; d <= r; d++)
                    {
                        int xx = x + d;
                        if (xx >= 0 && xx < n) { sum += f[z * n + xx]; c++; }
                    }
                    tmp[z * n + x] = sum / c;
                }
            }
            for (int z = 0; z < n; z++)
            {
                for (int x = 0; x < n; x++)
                {
                    float sum = 0f;
                    int c = 0;
                    for (int d = -r; d <= r; d++)
                    {
                        int zz = z + d;
                        if (zz >= 0 && zz < n) { sum += tmp[zz * n + x]; c++; }
                    }
                    outp[z * n + x] = sum / c;
                }
            }
            return outp;
        }

        private static float Coverage(float[] field)
        {
            int c = 0;
            foreach (float v in field)
            {
                if (v > 0.2f)
                {
                    c++;
                }
            }
            return c / (float)field.Length;
        }

        /// <summary>
        /// A few large deposits holding `cells` full-strength cells in total: full strength with a short fade at the
        /// rim. Centres drawn with probability suit(cell), well apart; each an irregular blob (+-30 % edge noise) cut
        /// by mask(cell). Radii are scaled to hold the amount, so the game's scaling leaves them at full strength.
        /// </summary>
        private float[] Deposits(ref Rng rng, int minCount, int maxCount, float cells, Noise shape, Func<int, float> suit, Func<int, float> mask, out int placed, int forceCell = -1)
        {
            const int cr = GenResult.kCellResolution;
            if (cells <= 0f)
            {
                placed = 0;
                return new float[cr * cr];
            }
            float cellSize = 2f * kHalf / cr;
            float area = cells * cellSize * cellSize / kDepositFillRatio;
            int want = minCount + rng.Next(maxCount - minCount + 1);
            want = Math.Max(want, (int)Math.Ceiling(area / (float)(Math.PI * kDepositRefRadius * kDepositRefRadius)));
            var weights = new float[want];
            float wsum = 0f;
            for (int k = 0; k < want; k++)
            {
                weights[k] = rng.Range(0.6f, 1.4f);
                wsum += weights[k];
            }
            var cx = new List<float>();
            var cz = new List<float>();
            var rad = new List<float>();
            for (int tries = 0; tries < 6000 && cx.Count < want; tries++)
            {
                if (forceCell >= 0)
                {
                    cx.Add(-kHalf + (forceCell % cr + 0.5f) * cellSize);
                    cz.Add(-kHalf + (forceCell / cr + 0.5f) * cellSize);
                    rad.Add(Clamp((float)Math.Sqrt(area / Math.PI), kDepositMinRad, kDepositMaxRad));
                    break;
                }
                int c = rng.Next(cr * cr);
                float r = Clamp((float)Math.Sqrt(area * weights[cx.Count] / wsum / Math.PI), kDepositMinRad, kDepositMaxRad);
                float x = -kHalf + (c % cr + 0.5f) * cellSize, z = -kHalf + (c / cr + 0.5f) * cellSize;
                if (Math.Abs(x) > kHalf - r - kDepositEdgeMargin || Math.Abs(z) > kHalf - r - kDepositEdgeMargin || rng.NextFloat() > suit(c))
                {
                    continue;
                }
                bool clear = true;
                float gap = tries < 3000 ? kDepositInitGap : 0f;
                for (int k = 0; k < cx.Count && clear; k++)
                {
                    clear = Dist(x, z, cx[k], cz[k]) > kDepositSepScale * (r + rad[k]) + gap;
                }
                if (!clear)
                {
                    continue;
                }
                cx.Add(x);
                cz.Add(z);
                rad.Add(r);
            }
            placed = cx.Count;

            // Iteratively scale blob radii until the masked field holds the target cell count.
            var field = new float[cr * cr];
            float scale = 1f;
            for (int iter = 0; iter < kDepositMaxIters; iter++)
            {
                Array.Clear(field, 0, field.Length);
                for (int k = 0; k < cx.Count; k++)
                {
                    float r = rad[k] * scale, reach = r * 1.35f;
                    int x0 = Clamp((int)((cx[k] - reach + kHalf) / cellSize), 0, cr - 1), x1 = Clamp((int)((cx[k] + reach + kHalf) / cellSize), 0, cr - 1);
                    int z0 = Clamp((int)((cz[k] - reach + kHalf) / cellSize), 0, cr - 1), z1 = Clamp((int)((cz[k] + reach + kHalf) / cellSize), 0, cr - 1);
                    for (int z = z0; z <= z1; z++)
                    {
                        for (int x = x0; x <= x1; x++)
                        {
                            float wx = -kHalf + (x + 0.5f) * cellSize, wz = -kHalf + (z + 0.5f) * cellSize;
                            float wob = 1f + 0.3f * shape.Fbm(wx / 1400f + 7.1f * k, wz / 1400f - 3.3f * k, 3);
                            float d = Dist(wx, wz, cx[k], cz[k]) / (r * wob);
                            if (d >= 1f)
                            {
                                continue;
                            }
                            int i = z * cr + x;
                            float v = (1f - SmoothStep(kDepositRimFade, 1f, d)) * mask(i);
                            field[i] = Math.Max(field[i], v);
                        }
                    }
                }
                float capacity = FertileSum(field);
                // A touch under the amount, so the game's scaling saturates the cores at full strength.
                float goal = kDepositGoalRatio * cells;
                if (capacity <= 0f || Math.Abs(capacity / goal - 1f) < kDepositTol)
                {
                    break;
                }
                scale *= Clamp((float)Math.Sqrt(goal / capacity), kDepositScaleMin, kDepositScaleMax);
            }
            return field;
        }

        /// <summary>
        /// Planting points for the forest field: a jittered grid kept with the forest density (a little on all dry
        /// gentle land, so meadows get the odd tree). Clear of roads, tracks and water. Species from slow noise, so
        /// a wood is mostly one species.
        /// </summary>
        private void PlantTrees(float[] forest, int target)
        {
            int n = kCtrlRes;
            float cellArea = kCtrlCell * kCtrlCell;
            const float kMeadow = 0.004f;
            double weight = 0;
            for (int i = 0; i < forest.Length; i++)
            {
                if (m_Surface[i] < m_Hydro[i] - kTreeDryMargin)
                {
                    weight += Math.Max(forest[i], kMeadow);
                }
            }
            if (weight <= 0)
            {
                return;
            }
            // Woods are dense (one tree per ~80 m^2, like vanilla). Over the target, every wood is thinned evenly.
            float keepFactor = (float)Math.Min(1.0, target / (weight * cellArea / (kTreeSpacing * kTreeSpacing)));
            int steps = (int)(2f * kHalf / kTreeSpacing);
            var rng = new Rng(m_Req.m_Seed ^ kTreeRngSalt);
            var species = new Noise(m_Req.m_Seed ^ kTreeSpeciesNoiseSalt);
            bool borderFade = !m_Req.Flag(Flags.NoBorderForestFade);
            for (int gz = 0; gz < steps; gz++)
            {
                for (int gx = 0; gx < steps; gx++)
                {
                    float x = -kHalf + (gx + rng.NextFloat()) * kTreeSpacing;
                    float z = -kHalf + (gz + rng.NextFloat()) * kTreeSpacing;
                    float keepRoll = rng.NextFloat();
                    float age = rng.Range(kTreeAgeMin, kTreeAgeMax);
                    float rot = rng.Range(0f, kTwoPi);
                    int cx = Clamp((int)((x + kHalf) / kCtrlCell), 0, n - 1);
                    int cz = Clamp((int)((z + kHalf) / kCtrlCell), 0, n - 1);
                    int c = cz * n + cx;
                    if (IsTreeSiteBlocked(c) || (m_CkGrid != null && !float.IsNaN(CreekSurfaceAt(x, z, 6f))))
                    {
                        continue;
                    }
                    float f = forest[c] > 0f ? forest[c] : (m_Hydro[c] - m_Req.m_SeaLevel > 1f ? kMeadow : 0f);
                    if (borderFade && f > 0f)
                    {
                        float edge = kHalf - Math.Max(Math.Abs(x), Math.Abs(z));
                        if (edge < 260f)
                        {
                            f *= SmoothStep(10f, 260f, edge);
                        }
                    }
                    if (keepRoll >= f * keepFactor)
                    {
                        continue;
                    }
                    m_Out.m_TreeX.Add(x);
                    m_Out.m_TreeZ.Add(z);
                    m_Out.m_TreeSpecies.Add(Noise.Clamp01(0.5f + 0.9f * species.Fbm(x / kHalf * 2.2f, z / kHalf * 2.2f, 2)));
                    m_Out.m_TreeAge.Add(age);
                    m_Out.m_TreeRotation.Add(rot);
                }
            }
            Log($"trees: {m_Out.m_TreeX.Count} planting points for a target of {target} (woods thinned to {keepFactor:P0})");
        }
    }
}
