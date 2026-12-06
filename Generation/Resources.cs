using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>
        /// Resource fields on the game's 256 x 256 grid (56 m cells), each 0..1. The game scales the totals to the base
        /// map's, so only the pattern matters. Ore: 4-6 deposits on high or hilly dry ground. Oil: 2-4 fields below the
        /// high mountains, offshore too. Fertile land: ~4 km regions on low, gentle, dry land. Groundwater: ~5 km
        /// regions under the lowlands. Forest density is on the 1024 grid.
        /// </summary>
        private void BuildResources(float[] heights, int res)
        {
            const int cr = GenResult.kCellResolution;
            int n = kCtrlRes;
            int f = n / cr;
            float sea = m_Req.m_SeaLevel;
            float cellSize = 2f * kHalf / cr;

            var alt = new float[cr * cr];
            var slopes = new float[cr * cr];
            var wets = new float[cr * cr];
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
                    alt[idx] = sum / (f * f) - sea;
                    wets[idx] = wet / (float)(f * f);
                    slopes[idx] = (maxH - minH) / cellSize;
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
            float low = dryAlt.Count > 0 ? dryAlt[dryAlt.Count / 4] : 0f;

            int gentle = 0;
            for (int i = 0; i < alt.Length; i++)
            {
                if (wets[i] < 0.5f && slopes[i] < 0.1f && alt[i] < low + 90f)
                {
                    gentle++;
                }
            }
            // Little gentle low land (mountains) means less farmland in total, not the full amount packed into valleys.
            // A region scales it too: thin cold soils, deserts farmed only where water reaches.
            Biome biome = m_Out.m_Biome;
            float riverFed = biome?.m_RiverFed ?? 0.25f;
            m_Out.m_FertilityScale = Clamp(gentle / (float)alt.Length / 0.25f, 0.35f, 1f) * Clamp(biome?.m_Fertile ?? 1f, 0.2f, 1f);
            m_Out.m_GroundWaterScale = Clamp(biome?.m_Aquifer ?? 1f, 0.3f, 1f);

            float[] hard = BuildGeology(alt, slopes, wets, low, out float[] cFresh, out float[] cSea);
            m_Out.m_Geology = hard;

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
            float[] fert = Deposits(ref frng, 3, 5, m_Req.m_FertileCells * m_Out.m_FertilityScale, m_NFert,
                i => fertSuit[i], i => SmoothStep(0.3f, 0.5f, fertSuit[i]) * (1f - SmoothStep(0.3f, 0.6f, wets[i])), out int fertCount);
            float[] ground = Deposits(ref frng, 2, 4, m_Req.m_GroundWaterCells * m_Out.m_GroundWaterScale, m_NGround,
                i => groundSuit[i], i => SmoothStep(0.25f, 0.45f, groundSuit[i]) * (1f - SmoothStep(0.3f, 0.6f, wets[i])), out int groundCount);

            // How much ore and oil: the base map's amount, more where the land is old hard rock (ore) or a sediment
            // basin (oil), and by region (shield country rich in ore, desert and prairie basins in oil); 0.5-1.6x, so a
            // map is never starved or flooded with them.
            float hardShare = 0f;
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
            float oreScale = Clamp((0.65f + 1.5f * hardShare) * (biome?.m_OreBias ?? 1f), 0.5f, 1.6f);
            float oilScale = Clamp((1.25f - 0.9f * hardShare) * (biome?.m_OilBias ?? 1f), 0.5f, 1.6f);
            int oreMin = Math.Max(2, (int)Math.Round(4 * oreScale)), oreMax = Math.Max(oreMin, (int)Math.Round(6 * oreScale));
            int oilMin = Math.Max(1, (int)Math.Round(2 * oilScale)), oilMax = Math.Max(oilMin, (int)Math.Round(4 * oilScale));

            var rng = new Rng(m_Req.m_Seed ^ 0x0DE905);
            // Ore in hard rock, on dry ground only (hard edge). Oil in sedimentary basins: plains, below the mountains,
            // and the shallow sea shelf, rarely under hard uplands or deep water.
            float[] ore = Deposits(ref rng, oreMin, oreMax, m_Req.m_OreCells * oreScale, m_NOre,
                i => (1f - wets[i]) * (0.1f + 0.9f * hard[i]) * (0.3f + 0.7f * SmoothStep(30f, 260f, alt[i]) * (0.4f + 0.6f * SmoothStep(0.05f, 0.3f, slopes[i]))),
                i => wets[i] < 0.5f ? 1f : 0f, out int oreCount);
            float[] oil = Deposits(ref rng, oilMin, oilMax, m_Req.m_OilCells * oilScale, m_NOil,
                i => (0.08f + 0.92f * (1f - hard[i])) * (1f - SmoothStep(300f, 700f, alt[i]))
                     * (wets[i] > 0.5f && alt[i] < 0f ? 0.7f * (1f - SmoothStep(40f, 120f, -alt[i])) : 1f - 0.5f * wets[i]),
                i => 1f, out int oilCount);
            Log($"resources: {oreCount} ore deposits (x{oreScale:F2}, hard rock {hardShare:P0}), {oilCount} oil fields (x{oilScale:F2}), {fertCount} fertile regions, {groundCount} groundwater regions; fertile land on {Coverage(fert):P0} of the map " +
                $"(x{m_Out.m_FertilityScale:F2} of the base map's amount), " +
                $"groundwater under {Coverage(ground):P0}");

            if (biome != null)
            {
                BuildBiomeForest(biome, out float[] bForest, out float[] wetland, out float[] dFresh, out float[] dSea);
                if (m_Req.m_TreeTarget > 0)
                {
                    PlantBiomeTrees(biome, bForest, wetland, dFresh, dSea, (int)(m_Req.m_TreeTarget * biome.m_TreeScale));
                }
                m_Out.m_Fertility = fert;
                m_Out.m_Ore = ore;
                m_Out.m_Oil = oil;
                m_Out.m_GroundWater = ground;
                m_Out.m_Forest = bForest;
                return;
            }

            var forest = new float[n * n];
            Parallel.For(0, n, z =>
            {
                for (int x = 0; x < n; x++)
                {
                    int i = z * n + x;
                    float h = m_Hydro[i];
                    if (m_Surface[i] > h - 0.5f)
                    {
                        continue;
                    }
                    int x0 = Math.Max(0, x - 1), x1 = Math.Min(n - 1, x + 1);
                    int z0 = Math.Max(0, z - 1), z1 = Math.Min(n - 1, z + 1);
                    float gx = (m_Hydro[z * n + x1] - m_Hydro[z * n + x0]) / ((x1 - x0) * kCtrlCell);
                    float gz = (m_Hydro[z1 * n + x] - m_Hydro[z0 * n + x]) / ((z1 - z0) * kCtrlCell);
                    float slope = (float)Math.Sqrt(gx * gx + gz * gz);
                    float a = h - sea;
                    float px = (-kHalf + (x + 0.5f) * kCtrlCell) / kHalf;
                    float pz = (-kHalf + (z + 0.5f) * kCtrlCell) / kHalf;
                    float noise = m_NForest.Fbm(px * 3.7f + 300f, pz * 3.7f - 80f, 5);
                    forest[i] = SmoothStep(0.12f, 0.38f, noise) * (1f - SmoothStep(750f, 1150f, a)) * (1f - SmoothStep(0.55f, 0.95f, slope))
                                * SmoothStep(0.5f, 2f, a);
                }
            });

            if (m_Req.m_TreeTarget > 0)
            {
                PlantTrees(forest, m_Req.m_TreeTarget);
            }

            m_Out.m_Fertility = fert;
            m_Out.m_Ore = ore;
            m_Out.m_Oil = oil;
            m_Out.m_GroundWater = ground;
            m_Out.m_Forest = forest;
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
        private float[] Deposits(ref Rng rng, int minCount, int maxCount, float cells, Noise shape, Func<int, float> suit, Func<int, float> mask, out int placed)
        {
            const int cr = GenResult.kCellResolution;
            float cellSize = 2f * kHalf / cr;
            float area = cells * cellSize * cellSize / 0.9f;
            int want = minCount + rng.Next(maxCount - minCount + 1);
            want = Math.Max(want, (int)Math.Ceiling(area / (float)(Math.PI * 2400.0 * 2400.0)));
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
                int c = rng.Next(cr * cr);
                float r = Clamp((float)Math.Sqrt(area * weights[cx.Count] / wsum / Math.PI), 400f, 2600f);
                float x = -kHalf + (c % cr + 0.5f) * cellSize, z = -kHalf + (c / cr + 0.5f) * cellSize;
                if (Math.Abs(x) > kHalf - r - 400f || Math.Abs(z) > kHalf - r - 400f || rng.NextFloat() > suit(c))
                {
                    continue;
                }
                bool clear = true;
                float gap = tries < 3000 ? 600f : 0f;
                for (int k = 0; k < cx.Count && clear; k++)
                {
                    clear = Dist(x, z, cx[k], cz[k]) > 1.25f * (r + rad[k]) + gap;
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

            // The wobble does not depend on size, so compute it once.
            var field = new float[cr * cr];
            float scale = 1f;
            for (int iter = 0; iter < 8; iter++)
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
                            float v = (1f - SmoothStep(0.82f, 1f, d)) * mask(i);
                            field[i] = Math.Max(field[i], v);
                        }
                    }
                }
                float capacity = 0f;
                foreach (float v in field)
                {
                    capacity += v;
                }
                // A touch under the amount, so the game's scaling saturates the cores at full strength.
                float goal = 0.96f * cells;
                if (capacity <= 0f || Math.Abs(capacity / goal - 1f) < 0.015f)
                {
                    break;
                }
                scale *= Clamp((float)Math.Sqrt(goal / capacity), 0.6f, 1.6f);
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
                if (m_Surface[i] < m_Hydro[i] - 0.5f)
                {
                    weight += Math.Max(forest[i], kMeadow);
                }
            }
            if (weight <= 0)
            {
                return;
            }
            // Woods are dense (one tree per ~80 m^2, like vanilla). Over the target, every wood is thinned evenly.
            const float spacing = 9f;
            float keepFactor = (float)Math.Min(1.0, target / (weight * cellArea / (spacing * spacing)));
            int steps = (int)(2f * kHalf / spacing);
            var rng = new Rng(m_Req.m_Seed ^ 0x7EE5);
            var species = new Noise(m_Req.m_Seed ^ 0x5BEC);
            for (int gz = 0; gz < steps; gz++)
            {
                for (int gx = 0; gx < steps; gx++)
                {
                    float x = -kHalf + (gx + rng.NextFloat()) * spacing;
                    float z = -kHalf + (gz + rng.NextFloat()) * spacing;
                    float keepRoll = rng.NextFloat();
                    float age = rng.Range(0.15f, 0.9f);
                    float rot = rng.Range(0f, 6.2831853f);
                    int cx = Clamp((int)((x + kHalf) / kCtrlCell), 0, n - 1);
                    int cz = Clamp((int)((z + kHalf) / kCtrlCell), 0, n - 1);
                    int c = cz * n + cx;
                    if (m_Surface[c] > m_Hydro[c] - 0.5f || m_RoadMask[c] > 0.2f || m_GroundW[c] > 0.7f || m_WaterW[c] > 0.3f)
                    {
                        continue;
                    }
                    float f = forest[c] > 0f ? forest[c] : (m_Hydro[c] - m_Req.m_SeaLevel > 1f ? kMeadow : 0f);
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