using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>One sea inlet: a centre line from out at sea to its head, half width per vertex (metres).</summary>
        private sealed class Inlet
        {
            public float[] m_X, m_Z, m_HW;
            public float m_MinX, m_MinZ, m_MaxX, m_MaxZ;
        }

        private List<Inlet> m_Inlets;
        private bool m_InletsAreRias;

        /// <summary>Land rises from the inlet's shore at this rate (land units per metre): full relief ~450 m back.</summary>
        private const float kInletRise = 0.35f / 450f;
        /// <summary>Same for a ria (flooded valley), a gentler wall: full relief ~680 m back.</summary>
        private const float kRiaRise = 0.35f / 680f;
        /// <summary>Distance from the shore past which the wall climbs away fast (fjord inlet, ria).</summary>
        private const float kInletWallSpan = 450f, kRiaWallSpan = 650f;
        /// <summary>An open coast's land gradient (Coast style: 1.1 land units per half-width).</summary>
        private const float kShoreRise = 1.1f / kHalf;

        /// <summary>
        /// Fjords region with sea: drowned glacial valleys. From points on the shore a line walks inland, 150 m a step,
        /// always into the lowest ground ahead (so it follows a valley), for 2-6 km; the sea then fills a trench 300-600 m
        /// wide along it, narrowing to the head (InletLand). Kept 1.2 km off the map edge, clear of roads, rail and the
        /// starting area, and 1.5 km apart. Laid out before the river, so the river may end at an inlet's head.
        /// </summary>
        private void BuildInlets()
        {
            m_Inlets = null;
            m_InletsAreRias = false;
            bool isFjord = m_P.m_Sea != SeaMode.None && m_Out.m_Region == RegionChoice.Fjords;
            bool isRia = !isFjord && m_FCoastRias && m_P.m_Sea != SeaMode.None && !m_P.m_Archipelago && m_P.m_HillAmp >= 50f;
            if (!isFjord && !isRia)
            {
                return;
            }
            m_InletsAreRias = isRia;
            var rng = new Rng(m_Req.m_Seed ^ (isRia ? 0x8C1A0 : 0xF10D));
            const int g = 128;
            float cell = 2f * kHalf / g;
            var h = new float[g * g];
            Parallel.For(0, g, z =>
            {
                for (int x = 0; x < g; x++)
                {
                    h[z * g + x] = Shape(-kHalf + (x + 0.5f) * cell, -kHalf + (z + 0.5f) * cell, true);
                }
            });

            var shore = new List<int>();
            for (int z = 1; z < g - 1; z++)
            {
                for (int x = 1; x < g - 1; x++)
                {
                    int i = z * g + x;
                    if (h[i] <= 0f || (h[i - 1] > 0f && h[i + 1] > 0f && h[i - g] > 0f && h[i + g] > 0f))
                    {
                        continue;
                    }
                    float wx = -kHalf + (x + 0.5f) * cell, wz = -kHalf + (z + 0.5f) * cell;
                    if (InletBlocked(wx, wz, 1500f, 900f))
                    {
                        continue;
                    }
                    shore.Add(i);
                }
            }
            float shoreKm = shore.Count * cell / 1000f;
            int maxWant = isRia ? 4 : 5;
            float kmPerInlet = isRia ? 8.5f : 6f;
            int want = Clamp((int)Math.Round(shoreKm / kmPerInlet * rng.Range(0.7f, 1.3f)), shore.Count > 0 ? 1 : 0, maxWant);
            var inlets = new List<Inlet>();
            int tries = 0, rejected = 0;
            while (inlets.Count < want && tries++ < 60 && shore.Count > 0)
            {
                int i = shore[rng.Next(shore.Count)];
                int sx = i % g, sz = i / g;
                float wx = -kHalf + (sx + 0.5f) * cell, wz = -kHalf + (sz + 0.5f) * cell;
                // Inland: up the coarse slope.
                float dx = h[i + 1] - h[i - 1], dz = h[i + g] - h[i - g];
                float dl = (float)Math.Sqrt(dx * dx + dz * dz);
                if (dl < 1e-3f)
                {
                    rejected++;
                    continue;
                }
                dx /= dl;
                dz /= dl;
                if (TooCloseToInlets(inlets, wx, wz, 1500f))
                {
                    rejected++;
                    continue;
                }
                Inlet inlet = WalkInlet(ref rng, inlets, wx, wz, dx, dz, inlets.Count + tries);
                if (inlet == null)
                {
                    rejected++;
                    continue;
                }
                inlets.Add(inlet);
            }
            if (inlets.Count == 0)
            {
                Log($"fjords: no inlet fits ({shoreKm:F0} km of shore, {rejected} tried)");
                return;
            }
            m_Inlets = inlets;
            var parts = new List<string>();
            foreach (Inlet a in inlets)
            {
                float len = 0f;
                for (int k = 1; k < a.m_X.Length; k++)
                {
                    len += Dist(a.m_X[k - 1], a.m_Z[k - 1], a.m_X[k], a.m_Z[k]);
                }
                parts.Add($"{len / 1000f:F1} km x {2f * a.m_HW[0]:F0} m at ({a.m_X[0]:F0},{a.m_Z[0]:F0})");
            }
            Log($"{(isRia ? "rias" : "fjords")}: {inlets.Count} inlets (wanted {want} for {shoreKm:F0} km of shore): {string.Join("; ", parts)}");
        }

        private Inlet WalkInlet(ref Rng rng, List<Inlet> others, float sx, float sz, float dx, float dz, int inletSeed)
        {
            float length = m_InletsAreRias ? rng.Range(1600f, 4400f) : rng.Range(2000f, 6000f);
            float hw0 = m_InletsAreRias ? rng.Range(130f, 270f) : rng.Range(150f, 300f);
            const float step = 150f;
            var xs = new List<float>();
            var zs = new List<float>();
            // From 600 m out at sea, so the inlet opens cleanly into deep water.
            for (float b = -600f; b < 0f; b += step)
            {
                xs.Add(sx + dx * b);
                zs.Add(sz + dz * b);
            }
            float x = sx, z = sz, cx = dx, cz = dz, along = 0f;
            xs.Add(x);
            zs.Add(z);
            while (along < length)
            {
                float bestH = float.MaxValue, bx = 0f, bz = 0f;
                for (int a = -4; a <= 4; a++)
                {
                    double ang = a * 10.0 * Math.PI / 180.0;
                    float ux = (float)(cx * Math.Cos(ang) - cz * Math.Sin(ang));
                    float uz = (float)(cx * Math.Sin(ang) + cz * Math.Cos(ang));
                    // Never turning back towards the sea it came from.
                    if (ux * dx + uz * dz < 0.6f)
                    {
                        continue;
                    }
                    float ah = Shape(x + ux * 400f, z + uz * 400f, true) + Math.Abs(a) * 4f + rng.Range(0f, 6f);
                    if (ah < bestH)
                    {
                        bestH = ah;
                        bx = ux;
                        bz = uz;
                    }
                }
                if (bestH == float.MaxValue)
                {
                    break;
                }
                float nx = x + bx * step, nz = z + bz * step;
                float hw = hw0 * (1f - 0.4f * along / length);
                // Inland on both sides too, so it never runs along the coast cutting off a strip of land.
                float sideX = -bz * (hw + 400f), sideZ = bx * (hw + 400f);
                if (InletBlocked(nx, nz, 1200f, hw + 700f) || TooCloseToInlets(others, nx, nz, 1500f) ||
                    (along > 600f && (Shape(nx, nz, true) < 0f || Shape(nx + sideX, nz + sideZ, true) < 0f ||
                                      Shape(nx - sideX, nz - sideZ, true) < 0f)))
                {
                    break;
                }
                x = nx;
                z = nz;
                cx = bx;
                cz = bz;
                along += step;
                xs.Add(x);
                zs.Add(z);
            }
            if (along < 1500f)
            {
                return null;
            }
            // Smoothed, so the shore bends instead of zig-zagging (ends kept).
            for (int pass = 0; pass < 3; pass++)
            {
                for (int k = 1; k + 1 < xs.Count; k++)
                {
                    xs[k] = 0.25f * xs[k - 1] + 0.5f * xs[k] + 0.25f * xs[k + 1];
                    zs[k] = 0.25f * zs[k - 1] + 0.5f * zs[k] + 0.25f * zs[k + 1];
                }
            }
            int sea = (int)(600f / step);
            var inlet = new Inlet { m_X = xs.ToArray(), m_Z = zs.ToArray(), m_HW = new float[xs.Count] };
            inlet.m_MinX = inlet.m_MinZ = float.MaxValue;
            inlet.m_MaxX = inlet.m_MaxZ = float.MinValue;
            for (int k = 0; k < xs.Count; k++)
            {
                float t = Math.Max(0, k - sea) * step / Math.Max(step, along);
                // Narrows to a tapered glacial valley head (avoiding blunt semicircular capsule end-caps), with wider
                // basins and narrower sills along the way.
                float headTaper = 1f - 0.58f * SmoothStep(0.68f, 1.0f, t);
                inlet.m_HW[k] = hw0 * (1f - 0.35f * t) * headTaper * (1f + 0.3f * m_NCoast.Fbm(k * step / 1800f + 91f, 17f * inletSeed, 2));
                inlet.m_MinX = Math.Min(inlet.m_MinX, xs[k]);
                inlet.m_MaxX = Math.Max(inlet.m_MaxX, xs[k]);
                inlet.m_MinZ = Math.Min(inlet.m_MinZ, zs[k]);
                inlet.m_MaxZ = Math.Max(inlet.m_MaxZ, zs[k]);
            }
            return inlet;
        }

        /// <summary>Near the map edge, the starting area or any road, rail or tunnel.</summary>
        private bool InletBlocked(float x, float z, float edge, float road)
        {
            if (kHalf - Math.Max(Math.Abs(x), Math.Abs(z)) < edge)
            {
                return true;
            }
            if (m_P.m_StartRadius > 0f)
            {
                float d = Dist(x, z, m_P.m_StartX * kHalf, m_P.m_StartZ * kHalf);
                if (d < m_P.m_StartRadius * kHalf + 1500f)
                {
                    return true;
                }
            }
            foreach (Constraint c in m_Req.m_Constraints)
            {
                float ex = c.m_X1 - c.m_X0, ez = c.m_Z1 - c.m_Z0;
                float l2 = ex * ex + ez * ez;
                float u = l2 > 0f ? Clamp(((x - c.m_X0) * ex + (z - c.m_Z0) * ez) / l2, 0f, 1f) : 0f;
                if (Dist(x, z, c.m_X0 + ex * u, c.m_Z0 + ez * u) < road + c.m_HalfWidth)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool TooCloseToInlets(List<Inlet> inlets, float x, float z, float gap)
        {
            foreach (Inlet a in inlets)
            {
                for (int k = 0; k < a.m_X.Length; k++)
                {
                    if (Dist(x, z, a.m_X[k], a.m_Z[k]) < gap)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// The style's land value with the inlets cut in: under each centre line it sinks below the shore (deep water,
        /// ~50 m under a cliff coast), rising steeply to the sides and round the head.
        /// </summary>
        private float InletLand(float x, float z, float land)
        {
            const float reach = 1500f;
            foreach (Inlet a in m_Inlets)
            {
                if (x < a.m_MinX - reach || x > a.m_MaxX + reach || z < a.m_MinZ - reach || z > a.m_MaxZ + reach)
                {
                    continue;
                }
                // Distance past the nearest shore: the minimum over the segments of (distance - half width), continuous
                // where the nearest segment changes (taking the nearest segment's width left a seam where it did).
                float best = float.MaxValue, bestHW = 1f;
                for (int k = 0; k + 1 < a.m_X.Length; k++)
                {
                    float ex = a.m_X[k + 1] - a.m_X[k], ez = a.m_Z[k + 1] - a.m_Z[k];
                    float l2 = ex * ex + ez * ez;
                    float u = l2 > 0f ? Clamp(((x - a.m_X[k]) * ex + (z - a.m_Z[k]) * ez) / l2, 0f, 1f) : 0f;
                    float hw = a.m_HW[k] + (a.m_HW[k + 1] - a.m_HW[k]) * u;
                    float d = Dist(x, z, a.m_X[k] + ex * u, a.m_Z[k] + ez * u) - hw;
                    if (d < best)
                    {
                        best = d;
                        bestHW = hw;
                    }
                }
                // Walls not ruled straight: the shore wanders in and out by up to ~a third of the half width (more pinched
                // a narrow sill shut and left a dry pocket under sea level behind it).
                float side = best + (m_InletsAreRias ? 0.42f : 0.35f) * bestHW * m_NCoast.Fbm(x / 700f + 13f, z / 700f - 7f, 2);
                // Past ~450 m (650 m for gentler rias) it climbs away fast: 10+ land units at the reach, leaving no step.
                float wallSpan = m_InletsAreRias ? kRiaWallSpan : kInletWallSpan;
                float riseRate = m_InletsAreRias ? kRiaRise : kInletRise;
                float far = Math.Max(0f, side - wallSpan) / 200f;
                // Deep in the middle (U-shaped glacial trough for fjords, shallower flooded valley for rias).
                float up = side <= 0f ? side * riseRate : side < 125f ? side * kShoreRise : 125f * kShoreRise + (side - 125f) * riseRate;
                float depthBias = m_InletsAreRias ? 0.16f : 0.25f;
                float target = up + far * far + depthBias * Math.Min(0f, side) / bestHW;
                if (target < land + 0.06f)
                {
                    land = SmoothMin(land, target, 0.06f);
                }
            }
            return land;
        }
    }
}
