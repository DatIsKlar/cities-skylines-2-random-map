using System;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    /// <summary>
    /// Layer cache: ShapeWith's smooth noise layers on a 1024 x 1024 node grid, Catmull-Rom interpolated per pixel
    /// for the playable heights (14 m nodes) and the world map (56 m). Cuts a land pixel from ~35 noise samples to 9.
    /// Everything else calls ShapeWith directly, so the plan is bit-identical; heights move by mm.
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        private const int kLWarpX = 0, kLWarpZ = 1, kLCont = 2, kLPlains = 3, kLHills = 4, kLMask = 5, kLBody = 6,
            kLPlateau = 7, kLPlateauLevel = 8, kLRidge0 = 9, kLRidge1 = 10, kLBowl = 11, kLSeaMicro = 12, kLHard = 13,
            kLStructBelt = 14, kLStructEscarp = 15, kLCoastDetail = 16, kLayers = 17;
        private const int kLNodes = 1024;
        // One node more before the square and two after, for the cubic: node i sits at origin + (i - 1) * cell.
        private const int kLSide = kLNodes + 3;
        // Octaves taken from the cache: ridges 2 of 5 (4 on the world map), hills 3 of 6 (2 of 4), bowls 4 of 4
        // (2 of 4: the finest bowl octave is too small for 56 m nodes).
        private const int kRidgeCached = 2;
        private static int HillsCached(bool lod) => lod ? 2 : 3;
        private static int BowlCached(bool lod) => lod ? 2 : 4;
        private static readonly float kNorm4 = Noise.FbmNorm(4), kNorm6 = Noise.FbmNorm(6);

        // One ~67 MB array (1027 x 1027 x 16 floats), filled for the playable pass, again for the world map, then dropped.
        private float[] m_Layers;

        private sealed class LayerBuffers
        {
            public readonly float[] Row = new float[kLSide * kLayers];
            public readonly float[] L = new float[kLayers];
        }

        /// <summary>
        /// Fill the cache from origin, cell apart. Nodes deeper than skipInside into the playable square are skipped
        /// (the world map copies the playable heights there).
        /// </summary>
        private void BuildLayers(float origin, float cell, bool lod, float skipInside)
        {
            if (m_Layers == null)
            {
                m_Layers = new float[kLSide * kLSide * kLayers];
            }
            float[] cache = m_Layers;
            Parallel.For(0, kLSide, iz =>
            {
                float z = origin + (iz - 1) * cell;
                for (int ix = 0; ix < kLSide; ix++)
                {
                    float x = origin + (ix - 1) * cell;
                    if (Math.Abs(x) < skipInside && Math.Abs(z) < skipInside)
                    {
                        continue;
                    }
                    float px = x / kHalf, pz = z / kHalf;
                    int o = (iz * kLSide + ix) * kLayers;
                    float qx = Layer(kLWarpX, px, pz, 0f, 0f, lod);
                    float qz = Layer(kLWarpZ, px, pz, 0f, 0f, lod);
                    cache[o + kLWarpX] = qx;
                    cache[o + kLWarpZ] = qz;
                    for (int k = kLCont; k < kLayers; k++)
                    {
                        cache[o + k] = (k == kLBowl && !m_P.m_Bowls)
                            || (k == kLHard && !m_FNeedHardLayer)
                            || (k == kLStructBelt && !m_FReliefStructure)
                            || (k == kLStructEscarp && !m_FReliefEscarpments)
                            || (k == kLCoastDetail && !m_FNeedCoastDetail)
                            ? 0f : Layer(k, px, pz, qx, qz, lod);
                    }
                }
            });
        }

        /// <summary>Catmull-Rom weights at t in [0, 1) between the second and third of four nodes.</summary>
        private static void CubicWeights(float t, out float w0, out float w1, out float w2, out float w3)
        {
            w0 = ((-t + 2f) * t - 1f) * t * 0.5f;
            w1 = ((3f * t - 5f) * t * t + 2f) * 0.5f;
            w2 = ((-3f * t + 4f) * t + 1f) * t * 0.5f;
            w3 = (t - 1f) * t * t * 0.5f;
        }

        /// <summary>A pixel row's layers: every node column interpolated to z (the vertical half, once per row).</summary>
        private void LayerRow(float origin, float cell, float z, float[] row)
        {
            float[] c = m_Layers;
            float fz = (z - origin) / cell + 1f;
            int iz = (int)fz;
            CubicWeights(fz - iz, out float w0, out float w1, out float w2, out float w3);
            const int stride = kLSide * kLayers;
            int r1 = iz * stride, r0 = r1 - stride, r2 = r1 + stride, r3 = r2 + stride;
            for (int k = 0; k < stride; k++)
            {
                row[k] = w0 * c[r0 + k] + w1 * c[r1 + k] + w2 * c[r2 + k] + w3 * c[r3 + k];
            }
        }

        /// <summary>A pixel's layers from its row (the horizontal half).</summary>
        private static void LayerPixel(float[] row, float origin, float cell, float x, float[] L)
        {
            float fx = (x - origin) / cell + 1f;
            int ix = (int)fx;
            CubicWeights(fx - ix, out float w0, out float w1, out float w2, out float w3);
            int c1 = ix * kLayers, c0 = c1 - kLayers, c2 = c1 + kLayers, c3 = c2 + kLayers;
            for (int k = 0; k < kLayers; k++)
            {
                L[k] = w0 * row[c0 + k] + w1 * row[c1 + k] + w2 * row[c2 + k] + w3 * row[c3 + k];
            }
        }
    }
}
