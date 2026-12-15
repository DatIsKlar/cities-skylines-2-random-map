using System;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>0 none, 1 dunes (Desert, Australian), 2 drumlins (Boreal, Subarctic).</summary>
        private int m_Landform;
        private Noise m_NLandform;
        private float m_WindCos = 1f, m_WindSin;

        /// <summary>
        /// Low landforms that give flat land of a region its texture, own random stream so nothing else changes. Dunes
        /// across the wind; drumlins along the ice flow that also stretched the lakes (BowlCoords).
        /// </summary>
        private void InitLandforms()
        {
            RegionChoice r = m_Out.m_Region;
            m_Landform = r == RegionChoice.Desert || r == RegionChoice.Australian ? 1
                : r == RegionChoice.Boreal || r == RegionChoice.Subarctic ? 2 : 0;
            if (m_Landform == 0)
            {
                return;
            }
            m_NLandform = new Noise(m_Req.m_Seed ^ 0xD0E5);
            if (m_Landform == 1)
            {
                var rng = new Rng(m_Req.m_Seed ^ 0xD0E6);
                double wind = rng.Range(0f, (float)Math.PI);
                m_WindCos = (float)Math.Cos(wind);
                m_WindSin = (float)Math.Sin(wind);
            }
        }

        /// <summary>Metres added at (x, z) (world metres) before the flat-land weighting in ShapeWith.</summary>
        private float Landform(float x, float z)
        {
            if (m_Landform == 1)
            {
                // Transverse dunes: crests ~350 m apart across the wind, bent by a slow noise, in fields (not
                // everywhere), up to ~7 m. Steepest about 8 %.
                float u = x * m_WindCos + z * m_WindSin, v = -x * m_WindSin + z * m_WindCos;
                float phase = u / 350f + 1.2f * m_NLandform.Fbm(u / 2200f + 3f, v / 2200f - 5f, 2);
                float s = 0.5f + 0.5f * (float)Math.Sin(2.0 * Math.PI * phase);
                float field = SmoothStep(-0.15f, 0.3f, m_NLandform.Fbm(x / 4000f - 11f, z / 4000f + 7f, 2));
                return 7f * (float)Math.Pow(s, 1.5) * field;
            }
            else
            {
                // Drumlins: streamlined hills ~1 km long, ~300 m wide, up to ~9 m, in swarms, along the ice flow.
                float u = x * m_BowlCos + z * m_BowlSin, v = -x * m_BowlSin + z * m_BowlCos;
                float d = m_NLandform.Fbm(u / 1300f + 7f, v / 380f - 3f, 2);
                float swarm = SmoothStep(-0.1f, 0.35f, m_NLandform.Fbm(x / 5000f + 2f, z / 5000f - 9f, 2));
                float bump = Math.Max(0f, d - 0.05f);
                return 25f * bump * bump * swarm;
            }
        }
    }
}
