using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>Reach of the road trend (m): land this close to an at-grade road is drawn towards its height.</summary>
        private const float kTrendReach = 2500f;
        private const float kTrendExtent = GenRequest.kPlayableHalf + kTrendReach;
        private const int kTrendRes = 320;
        private const float kTrendCell = 2f * kTrendExtent / kTrendRes;

        private float[] m_TrendT;
        private float[] m_TrendW;

        /// <summary>
        /// Real roads run through valleys and plains. The base map's roads keep their heights, so new land standing
        /// high above one would get a deep trench cut to it. This field holds, within kTrendReach of an at-grade road,
        /// the nearby roads' height (inverse-distance weighted) and a fading weight; <see cref="ApplyTrend"/> lowers
        /// land above that height towards it. Only lowers, so sea floors and causeways are untouched. Reaches past the
        /// map edge so the world map joins up.
        /// </summary>
        private void BuildTrendField()
        {
            var px = new List<float>();
            var pz = new List<float>();
            var py = new List<float>();
            int k = 0;
            foreach (Constraint c in m_Req.m_Constraints)
            {
                if (c.m_Kind != ConstraintKind.Ground || (k++ & 1) == 1)
                {
                    continue;
                }
                px.Add(0.5f * (c.m_X0 + c.m_X1));
                pz.Add(0.5f * (c.m_Z0 + c.m_Z1));
                py.Add(0.5f * (c.m_Y0 + c.m_Y1) - m_Req.m_SeaLevel);
            }

            if (px.Count == 0)
            {
                m_TrendT = null;
                m_TrendW = null;
                return;
            }
            int n = kTrendRes;
            m_TrendT = new float[n * n];
            m_TrendW = new float[n * n];
            float[] ax = px.ToArray(), az = pz.ToArray(), ay = py.ToArray();
            const float reach2 = kTrendReach * kTrendReach;
            Parallel.For(0, n, zi =>
            {
                float z = -kTrendExtent + (zi + 0.5f) * kTrendCell;
                for (int xi = 0; xi < n; xi++)
                {
                    float x = -kTrendExtent + (xi + 0.5f) * kTrendCell;
                    float sumW = 0f, sumWY = 0f, best2 = float.MaxValue;
                    for (int i = 0; i < ax.Length; i++)
                    {
                        float dx = ax[i] - x, dz = az[i] - z;
                        float d2 = dx * dx + dz * dz;
                        if (d2 > reach2)
                        {
                            continue;
                        }
                        if (d2 < best2)
                        {
                            best2 = d2;
                        }
                        float d = (float)Math.Sqrt(d2) + 150f;
                        float w = 1f / (d * d);
                        sumW += w;
                        sumWY += w * ay[i];
                    }
                    int idx = zi * n + xi;
                    if (sumW > 0f)
                    {
                        m_TrendT[idx] = sumWY / sumW;
                        m_TrendW[idx] = 1f - SmoothStep(200f, kTrendReach, (float)Math.Sqrt(best2));
                    }
                }
            });
        }

        /// <summary>Lowers land that stands above the nearby roads towards their height (see BuildTrendField).</summary>
        private float ApplyTrend(float x, float z, float h)
        {
            if (m_TrendW == null)
            {
                return h;
            }
            float fx = (x + kTrendExtent) / kTrendCell - 0.5f;
            float fz = (z + kTrendExtent) / kTrendCell - 0.5f;
            if (fx < 0f || fz < 0f || fx > kTrendRes - 1 || fz > kTrendRes - 1)
            {
                return h;
            }
            float w = BilinearN(m_TrendW, kTrendRes, fx, fz);
            if (w <= 0f)
            {
                return h;
            }
            float t = BilinearN(m_TrendT, kTrendRes, fx, fz);
            if (h <= t)
            {
                return h;
            }
            return t + (h - t) * (1f - m_P.m_TrendStrength * w);
        }

        private static float BilinearN(float[] grid, int n, float fx, float fz)
        {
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
    }
}
