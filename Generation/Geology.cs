using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>
        /// A rough rock map on the 256 grid for the resources: 1 = hard old rock (uplands, rugged ground: ore, no oil,
        /// thin soil, little groundwater), 0 = soft sediment (basins and plains: oil, deep soil, aquifers). Mostly from
        /// the relief, broken up by slow noise so a plain can have a rocky inlier and a range a sedimentary basin.
        /// Also the distance (m) of every cell to fresh water.
        /// </summary>
        private float[] BuildGeology(float[] alt, float[] slopes, float[] wets, float low, out float[] dFresh, bool useHardness = false)
        {
            const int cr = GenResult.kCellResolution;
            float cellSize = 2f * kHalf / cr;

            // Regional height (~1 km around) and ruggedness (~500 m around).
            float[] region = BoxBlur(BoxBlur(alt, cr, 4), cr, 4);
            float[] rough = BoxBlur(slopes, cr, 4);
            var dry = new List<float>();
            for (int i = 0; i < alt.Length; i++)
            {
                if (wets[i] < 0.5f && alt[i] > 0.5f)
                {
                    dry.Add(region[i]);
                }
            }
            dry.Sort();
            float hi = dry.Count > 0 ? dry[dry.Count * 17 / 20] : low + 200f;
            hi = Math.Max(hi, low + 120f);

            var fresh = new float[cr * cr];
            for (int i = 0; i < alt.Length; i++)
            {
                bool wet = wets[i] > 0.3f;
                fresh[i] = wet && alt[i] > 0.6f ? 0f : float.MaxValue;
            }
            Chamfer(fresh, cr, cellSize);
            dFresh = fresh;

            var hard = new float[cr * cr];
            if (useHardness)
            {
                Parallel.For(0, cr, z =>
                {
                    float wz = -kHalf + (z + 0.5f) * cellSize;
                    for (int x = 0; x < cr; x++)
                    {
                        int i = z * cr + x;
                        float wx = -kHalf + (x + 0.5f) * cellSize;
                        float hRock = HardnessAt(wx, wz);
                        float alluvCover = (1f - SmoothStep(low + 5f, low + 35f, alt[i])) * (1f - SmoothStep(120f, 800f, fresh[i]));
                        hard[i] = Clamp(hRock * (1f - 0.55f * alluvCover) + 0.12f * SmoothStep(low + 40f, hi, region[i]), 0f, 1f);
                    }
                });
            }
            else
            {
                var noise = new Noise(m_Req.m_Seed ^ 0x6E0106);
                float bias = m_Out.m_Biome?.m_Rock ?? 0f;
                Parallel.For(0, cr, z =>
                {
                    for (int x = 0; x < cr; x++)
                    {
                        int i = z * cr + x;
                        float px = (-kHalf + (x + 0.5f) * cellSize) / kHalf;
                        float pz = (-kHalf + (z + 0.5f) * cellSize) / kHalf;
                        float v = 0.5f * SmoothStep(low + 30f, hi, region[i]) + 0.4f * SmoothStep(0.04f, 0.22f, rough[i])
                                  + 0.45f * noise.Fbm(px * 1.6f + 41f, pz * 1.6f - 13f, 3) + bias;
                        hard[i] = SmoothStep(0.25f, 0.65f, v);
                    }
                });
            }

            int rock = 0, land = 0;
            for (int i = 0; i < hard.Length; i++)
            {
                if (wets[i] < 0.5f)
                {
                    land++;
                    if (hard[i] > 0.5f) rock++;
                }
            }
            Log(useHardness
                ? $"geology: hard rock under {rock / (float)Math.Max(1, land):P0} of the land (structural strike hardness, uplands > {hi:F0} m)"
                : $"geology: hard rock under {rock / (float)Math.Max(1, land):P0} of the land (uplands above {hi:F0} m count as hard)");
            return hard;
        }
    }
}
