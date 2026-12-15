using System;
using System.Collections.Generic;
using System.Linq;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        // The ravine above a spring: streams begin as a steep dry ravine, with flowing water lower down. A V-shaped
        // notch (23 degree sides) along the course above the spring, its floor falling all the way to a small pool.
        private float[] m_RavX, m_RavZ, m_RavAlong;
        private float m_RavLen;
        private float[] m_RavDepthAt, m_RavSideAt;
        private int m_RavCount;
        private float m_RavMinX, m_RavMaxX, m_RavMinZ, m_RavMaxZ, m_RavReach;
        private List<float> m_LineAboveX, m_LineAboveZ;
        /// <summary>A ravine starts where drainage area x slope^2 reaches this (m^2; 2,000-16,000 in nature).</summary>
        private const float kRavineAS2 = 4000f;
        private const float kRavineMaxLen = 2000f;
        /// <summary>
        /// Steepest ravine side: 0.42 (23 degrees) stays grassed; steeper bare walls look like a dry river bed.
        /// </summary>
        private const float kRavineSide = 0.42f;

        private void BuildRavine(List<int> above, int[] acc, float[] h)
        {
            m_RavCount = 0;
            if (!m_RvSpring || above == null || above.Count < 3)
            {
                return;
            }
            // From the spring up: while the stream stays on the map, within kRavineMaxLen, up to the first point (from
            // the top) with enough water on a steep enough slope to cut a channel.
            int top = above.Count - 1;
            float up = 0f;
            while (top > 0)
            {
                int c = above[top - 1];
                up += Dist(TraceX(c), TraceZ(c), TraceX(above[top]), TraceZ(above[top]));
                if (up > kRavineMaxLen || !InMap(TraceX(c), TraceZ(c), 200f))
                {
                    break;
                }
                top--;
            }
            int head = top;
            for (; head < above.Count - 2; head++)
            {
                int a = above[head], b = above[Math.Min(above.Count - 1, head + 2)];
                float slope = Math.Max(0f, h[a] - h[b]) / Math.Max(1f, Dist(TraceX(a), TraceZ(a), TraceX(b), TraceZ(b)));
                if (acc[a] * kTraceCell * kTraceCell * slope * slope >= kRavineAS2)
                {
                    break;
                }
            }
            var xs = new List<float>();
            var zs = new List<float>();
            for (int k = head; k < above.Count; k++)
            {
                xs.Add(TraceX(above[k]));
                zs.Add(TraceZ(above[k]));
            }
            if (m_LineAboveX != null)
            {
                xs.AddRange(m_LineAboveX);
                zs.AddRange(m_LineAboveZ);
            }
            xs.Add(m_RvX[0]);
            zs.Add(m_RvZ[0]);
            if (xs.Count < 3)
            {
                return;
            }
            Chaikin(xs, zs);
            Chaikin(xs, zs);
            Resample(xs, zs, 25f);
            // The end on the spring exactly.
            xs[xs.Count - 1] = m_RvX[0];
            zs[zs.Count - 1] = m_RvZ[0];
            // Wander a little (~15 m either way over 150-300 m); a straight grid line reads as a cut.
            {
                int c = xs.Count;
                var al = new float[c];
                for (int i = 1; i < c; i++)
                {
                    al[i] = al[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
                }
                float tot = al[c - 1];
                var ox = new float[c];
                var oz = new float[c];
                for (int i = 1; i < c - 1; i++)
                {
                    float tx = xs[i + 1] - xs[i - 1], tz = zs[i + 1] - zs[i - 1];
                    float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                    float o = 15f * m_NMicro.Fbm(al[i] / 220f + 3.7f, 11.3f, 2) * SmoothStep(0f, 100f, al[i]) * (1f - SmoothStep(tot - 150f, tot, al[i]));
                    ox[i] = -tz / tl * o;
                    oz[i] = tx / tl * o;
                }
                for (int i = 1; i < c - 1; i++)
                {
                    xs[i] += ox[i];
                    zs[i] += oz[i];
                }
            }
            int m = xs.Count;
            var along = new float[m];
            for (int i = 1; i < m; i++)
            {
                along[i] = along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }
            float len = along[m - 1];
            if (len < 150f)
            {
                return;
            }
            // Depth and sides follow the slope (V-shaped on a mountainside, a shallow swale on gentler ground) with
            // +-25 % noise. 2-6 m deep; deeper with bare walls it looked like a dry river bed.
            float dMax = Clamp(len / 250f, 2f, 6f);
            var depthAt = new float[m];
            var sideAt = new float[m];
            for (int i = 0; i < m; i++)
            {
                int a = Math.Max(0, i - 2), b = Math.Min(m - 1, i + 2);
                float slope = Math.Max(0f, TraceHeight(h, xs[a], zs[a]) - TraceHeight(h, xs[b], zs[b])) / Math.Max(1f, along[b] - along[a]);
                float steep = SmoothStep(0.04f, 0.3f, slope);
                depthAt[i] = (1f + (dMax - 1f) * steep) * (1f + 0.25f * m_NMicro.Fbm(along[i] / 260f - 5.1f, 2.9f, 2));
                sideAt[i] = 0.2f + (kRavineSide - 0.2f) * steep;
            }
            // A notch in the final ground (road trends and fitting change the land later): deepest mid-slope, shallow
            // at the head. Over its last 300 m the floor grades down at most 25 % to 0.4 m above the spring's water, so
            // it opens onto the pool instead of ending in a step.
            m_RavX = xs.ToArray();
            m_RavZ = zs.ToArray();
            m_RavAlong = along;
            m_RavLen = len;
            m_RavDepthAt = depthAt;
            m_RavSideAt = sideAt;
            m_RavCount = m;
            // How far out from its course the ravine (and its grading to the pool) cuts.
            float reach = 1.3f * dMax / 0.2f + 40f;
            m_RavReach = reach;
            m_RavMinX = m_RavX.Min() - reach;
            m_RavMaxX = m_RavX.Max() + reach;
            m_RavMinZ = m_RavZ.Min() - reach;
            m_RavMaxZ = m_RavZ.Max() + reach;
            Log($"river: ravine above the spring, {len:F0} m long, up to {dMax:F0} m deep");
        }

        /// <summary>The ravine above a spring and the spring's pool, cut into the land h at (x, z).</summary>
        private float RavineCarve(float x, float z, float h)
        {
            if (!m_RvSpring || m_RvCount < 2)
            {
                return h;
            }
            // The pool: a round basin 1.6 m deep, three channel widths across, with a 1-in-2 rim fading out over 60 m
            // (without the rim, a pool under a steep slope got an 8 m wall).
            float pr = Math.Max(3f * m_RvW[0], 14f);
            float r = Dist(x, z, m_RvX[0], m_RvZ[0]);
            if (r < pr)
            {
                float q = r / pr;
                h = Math.Min(h, m_RvSurf[0] - 1.6f * (1f - q * q));
            }
            else if (r < pr + 60f)
            {
                float rim = m_RvSurf[0] + 0.5f * (r - pr);
                if (h > rim)
                {
                    h -= (h - rim) * (1f - SmoothStep(pr, pr + 60f, r));
                }
            }
            if (m_RavCount < 2 || x < m_RavMinX || x > m_RavMaxX || z < m_RavMinZ || z > m_RavMaxZ)
            {
                return h;
            }
            // Deepest cut over all pieces, not the nearest piece's (the nearest jumps where the course comes back near
            // itself).
            float notch = 0f, mouthCut = 0f;
            for (int i = 0; i + 1 < m_RavCount; i++)
            {
                float ax = m_RavX[i], az = m_RavZ[i];
                float dx = m_RavX[i + 1] - ax, dz = m_RavZ[i + 1] - az;
                float l2 = Math.Max(1e-4f, dx * dx + dz * dz);
                float t = Clamp(((x - ax) * dx + (z - az) * dz) / l2, 0f, 1f);
                float px = ax + dx * t - x, pz = az + dz * t - z;
                float d2 = px * px + pz * pz;
                if (d2 > m_RavReach * m_RavReach)
                {
                    continue;
                }
                float at = m_RavAlong[i] + (m_RavAlong[i + 1] - m_RavAlong[i]) * t;
                float dep = m_RavDepthAt[i] + (m_RavDepthAt[i + 1] - m_RavDepthAt[i]) * t;
                float sd = m_RavSideAt[i] + (m_RavSideAt[i + 1] - m_RavSideAt[i]) * t;
                // V-shaped with a rounded floor 3 m across.
                float side = sd * ((float)Math.Sqrt(d2 + 9f) - 3f);
                float u = at / m_RavLen;
                float depth = dep * SmoothStep(0f, 0.35f, u) * (1f - 0.7f * SmoothStep(0.75f, 1f, u));
                notch = Math.Max(notch, depth - side);
                float toEnd = m_RavLen - at;
                if (toEnd < 300f)
                {
                    // Grading down to the pool, at most 8 m more.
                    float mouth = m_RvSurf[0] + 0.4f + 0.25f * toEnd + side;
                    // Fade out towards the edge of the ravine's box, or it ends in straight walls.
                    float extra = Math.Min(8f, h - SmoothMin(h, mouth, kBankSoft));
                    float fade = 1f - SmoothStep(0.5f * m_RavReach, m_RavReach, (float)Math.Sqrt(d2));
                    mouthCut = Math.Max(mouthCut, extra * (1f - SmoothStep(200f, 300f, toEnd)) * fade);
                }
            }
            // Eased in over its last metre and a half, so the rim is not a crease.
            notch *= SmoothStep(0f, 1.5f, notch);
            return h - Math.Max(notch, mouthCut);
        }
    }
}
