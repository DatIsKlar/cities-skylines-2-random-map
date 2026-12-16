using System;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        private const float kBeltKmMin = 3.2f, kBeltKmMax = 5.2f, kBeltAlongRatio = 0.36f;
        private const float kWarpFreq = 0.12f, kWarpAmpU = 2.4f, kWarpAmpV = 1.8f;
        private const float kMassifFreqU = 0.14f, kMassifFreqV = 0.11f;
        private const float kStrikeIceJitter = 0.32f, kReliefMtnWeight = 0.35f;
        private const float kBeltWeightBase = 0.42f, kBeltWeightRange = 0.36f, kBeltWeightGlacialMin = 0.66f;
        private const float kHardBiasScale = 0.25f, kHardBiasApply = 0.35f;

        private Noise m_NHardWarp, m_NHardBand, m_NHardBlock;
        // All five are always set by InitHardness (called from the constructor), so they need no defaults.
        private float m_StrikeCos, m_StrikeSin;
        private float m_InvBeltKm, m_BandWeight, m_HardBias;

        /// <summary>
        /// Structural rock hardness parameters from an isolated seed stream so initialization never perturbs default
        /// maps and stays immutable across river retries. Strike aligns near ice flow in glaciated regions and blends
        /// toward broad lithological basins on flat plains.
        /// </summary>
        private void InitHardness()
        {
            var hrng = new Rng(m_Req.m_Seed ^ 0x4A2D0);
            double angle = hrng.Range(0f, (float)Math.PI);
            if (m_BowlStretch > 1f)
            {
                // Glaciated shield/fjord regions: align bedrock strike within +-18 deg of ice flow so scour and lithology reinforce one regional grain.
                double ice = Math.Atan2(m_BowlSin, m_BowlCos);
                angle = ice + hrng.Range(-kStrikeIceJitter, kStrikeIceJitter);
            }
            m_StrikeCos = (float)Math.Cos(angle);
            m_StrikeSin = (float)Math.Sin(angle);
            float beltKm = hrng.Range(kBeltKmMin, kBeltKmMax);
            m_InvBeltKm = 1f / beltKm;
            m_NHardWarp = new Noise(m_Req.m_Seed ^ 0x4A2D1);
            m_NHardBand = new Noise(m_Req.m_Seed ^ 0x4A2D2);
            m_NHardBlock = new Noise(m_Req.m_Seed ^ 0x4A2D3);
            // Broader patchy basins on flat plains, stronger curved geological belts in hills/mountains/fjords.
            float reliefScore = (m_P.m_HillAmp + kReliefMtnWeight * m_P.m_MtnAmp) * Clamp(m_Req.m_Hilliness, 0.5f, 2f);
            m_BandWeight = kBeltWeightBase + kBeltWeightRange * SmoothStep(25f, 175f, reliefScore);
            if (m_BowlStretch > 1f)
            {
                m_BandWeight = Math.Max(m_BandWeight, kBeltWeightGlacialMin);
            }
            m_HardBias = kHardBiasScale * (m_Out.m_Biome?.m_Rock ?? 0f);
        }

        /// <summary>
        /// Continuous rock hardness 0..1 at world (x, z) metres: 1 = resistant igneous/quartzite massif, 0 = soft
        /// sedimentary basin. Built from strongly 2D-warped non-periodic formations (zero periodic stripes or grids).
        /// </summary>
        private float HardnessAt(float x, float z)
        {
            float uKm = (x * m_StrikeCos + z * m_StrikeSin) * 0.001f;
            float vKm = (-x * m_StrikeSin + z * m_StrikeCos) * 0.001f;
            float warpU = m_NHardWarp.Sample(uKm * kWarpFreq + 3.7f, vKm * kWarpFreq - 5.1f);
            float warpV = m_NHardWarp.Sample(uKm * kWarpFreq - 8.4f, vKm * kWarpFreq + 6.3f);
            float uw = uKm + kWarpAmpU * warpU;
            float vw = vKm + kWarpAmpV * warpV;

            // Broad curved non-periodic lithological belts (~3-5 km scale, 3 rotated fractal octaves).
            float belts = m_NHardBand.Fbm(uw * m_InvBeltKm + 11.3f, vw * (m_InvBeltKm * kBeltAlongRatio) - 4.2f, 3);
            // Broad irregular plutons / sedimentary basins (~5-8 km scale).
            float massif = m_NHardBlock.Fbm(uw * kMassifFreqU - 7.1f, vw * kMassifFreqV + 2.9f, 2);
            float raw = m_BandWeight * belts + (1f - m_BandWeight) * massif + kHardBiasApply * m_HardBias;
            return SmoothStep(-0.56f, 0.56f, raw);
        }

        private float[] BuildHardnessGrid256()
        {
            const int cr = GenResult.kCellResolution;
            float cellSize = 2f * kHalf / cr;
            var hard = new float[cr * cr];
            System.Threading.Tasks.Parallel.For(0, cr, z =>
            {
                float wz = -kHalf + (z + 0.5f) * cellSize;
                for (int x = 0; x < cr; x++)
                {
                    hard[z * cr + x] = HardnessAt(-kHalf + (x + 0.5f) * cellSize, wz);
                }
            });
            return hard;
        }
    }
}
