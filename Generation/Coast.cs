using System;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>Slow noise along the shore choosing its kind: high = cliffs, low = marsh, between = beach.</summary>
        private Noise m_NCoast;
        private float m_CliffT, m_MarshT, m_CliffH;

        /// <summary>
        /// The mix of shore kinds: from the region (fjords are mostly cliffs, prairies marshy) or a default of about a
        /// quarter cliffs and a sixth marsh. Own random streams, so nothing else on the map changes with it.
        /// </summary>
        private void InitCoasts()
        {
            m_NCoast = new Noise(m_Req.m_Seed ^ 0xC0A57);
            var rng = new Rng(m_Req.m_Seed ^ 0xC0A58);
            Biome b = m_Out.m_Biome;
            float cliffs = b != null && b.m_Cliffs >= 0f ? b.m_Cliffs : 0.25f;
            float marsh = b != null && b.m_Marsh >= 0f ? b.m_Marsh : 0.15f;
            // The noise (2 octaves) is roughly normal with spread ~0.3: thresholds for the wanted shares.
            m_CliffT = 0.3f * InvNormal(1f - cliffs);
            m_MarshT = -0.3f * InvNormal(1f - marsh);
            m_CliffH = rng.Range(12f, 35f) * (b != null && b.m_Region == RegionChoice.Fjords ? 1.6f : 1f);
        }

        /// <summary>Rough inverse of the standard normal CDF (enough for picking shares).</summary>
        private static float InvNormal(float q)
        {
            q = Clamp(q, 0.001f, 0.999f);
            // Logistic approximation: within a few percent over the range used.
            return (float)(Math.Log(q / (1.0 - q)) / 1.702);
        }

        /// <summary>Shares of the shoreline (land cells beside the sea) that came out as cliffs, beach and marsh.</summary>
        private void LogCoasts()
        {
            if (m_P.m_Sea == SeaMode.None || m_Surface == null)
            {
                return;
            }
            int n = kCtrlRes;
            float sea = m_Req.m_SeaLevel;
            int shore = 0;
            float cl = 0f, ma = 0f;
            for (int z = 1; z < n - 1; z++)
            {
                for (int x = 1; x < n - 1; x++)
                {
                    int i = z * n + x;
                    if (m_Surface[i] > m_Hydro[i] + 0.2f)
                    {
                        continue;
                    }
                    bool bySea = false;
                    for (int k = 0; k < 4 && !bySea; k++)
                    {
                        int j = i + kDx[k] + kDz[k] * n;
                        bySea = m_Surface[j] > m_Hydro[j] + 0.2f && m_Surface[j] < sea + 0.3f;
                    }
                    if (!bySea)
                    {
                        continue;
                    }
                    shore++;
                    float wx = -kHalf + (x + 0.5f) * kCtrlCell, wz = -kHalf + (z + 0.5f) * kCtrlCell;
                    float px = wx / kHalf, pz = wz / kHalf;
                    float qx = Layer(kLWarpX, px, pz, 0f, 0f, false);
                    float qz = Layer(kLWarpZ, px, pz, 0f, 0f, false);
                    float rock = Clamp(HardnessAt(wx, wz), 0f, 1f);
                    float detail = CoastDetailLayer(px, pz, qx, qz, false);
                    CoastKindFromGeology(wx, wz, rock, detail, out float c, out float m);
                    cl += c;
                    ma += m;
                }
            }
            if (shore > 0)
            {
                Log($"coast: {shore * kCtrlCell / 1000f:F0} km of shore, cliffs {cl / shore:P0} ({m_CliffH:F0} m), marsh {ma / shore:P0}, " +
                    $"beach {1f - (cl + ma) / shore:P0}");
            }
        }
    }
}
