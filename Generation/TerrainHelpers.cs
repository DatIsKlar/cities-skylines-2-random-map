using System;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        // ------------------------------------------------------------------ helpers

        internal static float SmoothStep(float a, float b, float x)
        {
            // A zero-width ramp would divide by zero; treat it as a step at a.
            float d = b - a;
            float t = d > 1e-6f ? (x - a) / d : (x < a ? 0f : 1f);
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

        internal static float BilinearN(float[] grid, int n, float fx, float fz)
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

        /// <summary>
        /// Bilinear interpolation of <paramref name="grid"/> weighted only across corners where
        /// <paramref name="weight"/> is positive, so zero-weight sentinel cells never pollute edges.
        /// </summary>
        internal static float BilinearMasked(float[] grid, float[] weight, float fx, float fz)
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
            float w00 = (1f - tx) * (1f - tz);
            float w10 = tx * (1f - tz);
            float w01 = (1f - tx) * tz;
            float w11 = tx * tz;
            int i00 = z0 * n + x0, i10 = z0 * n + x1, i01 = z1 * n + x0, i11 = z1 * n + x1;
            float ws = 0f, vs = 0f;
            if (weight[i00] > 0f) { ws += w00; vs += w00 * grid[i00]; }
            if (weight[i10] > 0f) { ws += w10; vs += w10 * grid[i10]; }
            if (weight[i01] > 0f) { ws += w01; vs += w01 * grid[i01]; }
            if (weight[i11] > 0f) { ws += w11; vs += w11 * grid[i11]; }
            return ws > 0f ? vs / ws : 0f;
        }

        private static float SegmentDistance(in Constraint c, float x, float z, out float t) =>
            (float)Math.Sqrt(SegmentDistanceSq(c, x, z, 1e-4f, out t));

        /// <summary>Squared distance from a point to a constraint's segment; a segment shorter than sqrt(minLen2) counts as a point.</summary>
        private static float SegmentDistanceSq(in Constraint c, float x, float z, float minLen2, out float t)
        {
            float dx = c.m_X1 - c.m_X0;
            float dz = c.m_Z1 - c.m_Z0;
            float len2 = dx * dx + dz * dz;
            t = len2 > minLen2 ? ((x - c.m_X0) * dx + (z - c.m_Z0) * dz) / len2 : 0f;
            t = t < 0f ? 0f : (t > 1f ? 1f : t);
            float px = c.m_X0 + dx * t - x;
            float pz = c.m_Z0 + dz * t - z;
            return px * px + pz * pz;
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

        /// <summary>Shared two-pass chamfer distance core in place; callers pass their exact diagonal step.</summary>
        private static void ChamferCore(float[] d, int n, float a, float b)
        {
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
            ChamferCore(d, n, cell, cell * kDiag4);
            return d;
        }

        /// <summary>
        /// Uniform cubic B-spline sample of a delta grid (C2, avoiding bilinear creases at coarse cell nodes);
        /// fx/fz in cell units like BilinearN.
        /// </summary>
        private static float BSplineN(float[] g, int n, float fx, float fz)
        {
            int x0 = (int)fx, z0 = (int)fz;
            float tx = fx - x0, tz = fz - z0;
            Span<float> wx = stackalloc float[4];
            Span<float> wz = stackalloc float[4];
            BSplineW(tx, wx);
            BSplineW(tz, wz);
            float s = 0f;
            for (int j = 0; j < 4; j++)
            {
                int zz = Math.Min(Math.Max(z0 + j - 1, 0), n - 1);
                float row = 0f;
                for (int i = 0; i < 4; i++)
                {
                    int xx = Math.Min(Math.Max(x0 + i - 1, 0), n - 1);
                    row += wx[i] * g[zz * n + xx];
                }
                s += wz[j] * row;
            }
            return s;
        }

        private static void BSplineW(float t, Span<float> w)
        {
            float t2 = t * t, t3 = t2 * t;
            w[0] = (1f - t) * (1f - t) * (1f - t) / 6f;
            w[1] = (3f * t3 - 6f * t2 + 4f) / 6f;
            w[2] = (-3f * t3 + 3f * t2 + 3f * t + 1f) / 6f;
            w[3] = t3 / 6f;
        }
    }
}
