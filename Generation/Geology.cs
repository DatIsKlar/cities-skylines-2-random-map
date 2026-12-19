using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>
        /// A rock hardness map on the 256 grid for resources: 1 = hard old rock (uplands, ridges: ore, no oil, thin
        /// soil, little groundwater), 0 = soft sediment (basins and plains: oil, deep soil, aquifers). Also computes
        /// the distance (m) of every cell to fresh water.
        /// </summary>
        private float[] BuildGeology(float[] alt, float[] wets, bool[] freshWet, float low, out float[] dFresh)
        {
            const int cr = GenResult.kCellResolution;
            float cellSize = 2f * kHalf / cr;

            // Regional height (~1 km around).
            float[] region = BoxBlur(BoxBlur(alt, cr, 4), cr, 4);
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
                fresh[i] = freshWet[i] ? 0f : float.MaxValue;
            }
            Chamfer(fresh, cr, cellSize);
            dFresh = fresh;

            var hard = new float[cr * cr];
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

            int rock = 0, land = 0;
            for (int i = 0; i < hard.Length; i++)
            {
                if (wets[i] < 0.5f)
                {
                    land++;
                    if (hard[i] > 0.5f) rock++;
                }
            }
            Log($"geology: hard rock under {rock / (float)Math.Max(1, land):P0} of the land (structural strike hardness, uplands > {hi:F0} m)");
            return hard;
        }
    }
}
