using System;

namespace RandomMap.Generation
{
    /// <summary>
    /// Phase 8 (Coast from land and rivers): river-mouth sandy beaches/estuaries (<see cref="Flags.NoCoastMouths"/>),
    /// geology-driven hard-rock headlands, recessed soft-rock bays, fractal shore detail and non-spiking cliffs
    /// (<see cref="Flags.NoCoastHeadlands"/>), drowned coastal valleys / rias outside Fjords (<see cref="Flags.NoCoastRias"/>),
    /// and fractured strike-aligned drowned-terrain archipelagos (<see cref="Flags.NoCoastArchipelago"/>).
    /// All four are opt-in and initialized from isolated seed streams so default maps stay bit-exact.
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        private const float kHeadlandPush = 0.26f;
        private const float kShoreDetailAmp = 0.24f;
        private const float kRiaRise = 0.35f / 680f;

        private bool m_FCoastMouths, m_FCoastHeadlands, m_FCoastRias, m_FCoastArchipelago;
        private bool m_FNeedHardLayer, m_FNeedCoastDetail;
        private Noise m_NCoastDetail, m_NCoastArch;
        private float m_ArchAniso = 2.0f, m_ArchThresh = 0.08f;
        private bool m_HasSeaMouth;
        private float m_MouthX, m_MouthZ;

        /// <summary>Reads Phase 8 flags and initializes isolated coastal detail/archipelago noise streams.</summary>
        private void InitCoastStructure()
        {
            m_FCoastMouths = !m_Req.Flag(Flags.NoCoastMouths);
            m_FCoastHeadlands = !m_Req.Flag(Flags.NoCoastHeadlands);
            m_FCoastRias = !m_Req.Flag(Flags.NoCoastRias);
            m_FCoastArchipelago = !m_Req.Flag(Flags.NoCoastArchipelago);
            m_FNeedCoastDetail = m_P.m_Sea != SeaMode.None && (m_FCoastHeadlands || (m_FCoastArchipelago && m_P.m_Archipelago));
            m_FNeedHardLayer = m_FHardnessErosion || m_FNeedCoastDetail;

            if (!m_FNeedCoastDetail && !m_FCoastMouths && !m_FCoastRias)
            {
                return;
            }
            var crng = new Rng(m_Req.m_Seed ^ 0x8C0A0);
            m_NCoastDetail = new Noise(m_Req.m_Seed ^ 0x8C0A1);
            m_NCoastArch = new Noise(m_Req.m_Seed ^ 0x8C0A2);

            // Strike elongation for drowned archipelagos: stronger in glaciated/folded regions (Maine/Dalmatia/Stockholm),
            // gentler in volcanic/oceanic regions (Aegean/San Juan).
            RegionChoice reg = m_Out.m_Region;
            bool strongStrike = reg == RegionChoice.Fjords || reg == RegionChoice.Boreal || reg == RegionChoice.Subarctic
                || reg == RegionChoice.Mediterranean || reg == RegionChoice.Highlands;
            m_ArchAniso = strongStrike ? crng.Range(1.85f, 2.55f) : crng.Range(1.30f, 1.85f);
            float water = Clamp(m_Req.m_WaterAmount * (m_Out.m_Biome?.m_WaterScale ?? 1f), 0.25f, 3f);
            // Higher water amount raises sea level (less land), targeting ~20% playable land across distinct separated islands.
            m_ArchThresh = crng.Range(0.15f, 0.24f) + 0.14f * ((float)Math.Sqrt(water) - 1f);
        }

        /// <summary>Records the river's sea outlet (if any) right after TraceRiver so coast-mouths can soften coastal cliffs.</summary>
        private void RecordRiverSeaMouth()
        {
            m_HasSeaMouth = false;
            if (!m_FCoastMouths || m_P.m_Sea == SeaMode.None || m_RvCount < 2)
            {
                return;
            }
            // Find the last vertex where the river approaches sea level (<= 0.35 m).
            for (int i = m_RvCount - 1; i >= 0; i--)
            {
                if (m_RvSurf[i] > 0.35f)
                {
                    int mi = Math.Min(m_RvCount - 1, i + 1);
                    m_MouthX = m_RvX[mi];
                    m_MouthZ = m_RvZ[mi];
                    m_HasSeaMouth = true;
                    return;
                }
            }
            // Entire river at sea level (tidal estuary): use its final vertex.
            m_MouthX = m_RvX[m_RvCount - 1];
            m_MouthZ = m_RvZ[m_RvCount - 1];
            m_HasSeaMouth = true;
        }

        /// <summary>
        /// Cached multi-scale coastal fractal & archipelago drowning signal (evaluated on LayerCache 1024 grid).
        /// For archipelagos: strike-aligned fractured ridges + skerries; for coasts/islands: multi-scale coves & headlands.
        /// </summary>
        private float CoastDetailLayer(float px, float pz, float qx, float qz, bool lod)
        {
            if (m_NCoastDetail == null)
            {
                return 0f;
            }
            if (m_FCoastArchipelago && m_P.m_Archipelago)
            {
                // Clean drowned bedrock topography: elongated main island ridges aligned with strike (no marble-cake
                // double-warp) + isotropic rocky coastline crags and offshore skerries.
                float u = qx * m_StrikeCos + qz * m_StrikeSin;
                float v = -qx * m_StrikeSin + qz * m_StrikeCos;
                float ua = u * m_ArchAniso;
                float va = v / m_ArchAniso;
                // Broad drowned ridges forming distinct islands & sounds (~2-5 km scale).
                float major = m_NCoastArch.Fbm(ua * 1.65f + 13.7f, va * 1.65f - 9.4f, 3);
                // Isotropic medium/fine rocky coves, points & satellite skerries (~350 m - 1.5 km, never spaghetti or cliff spikes).
                float crags = m_NCoastDetail.Fbm(px * 4.8f - 3.3f, pz * 4.8f + 11.1f, lod ? 3 : 4);
                return 0.72f * major + 0.34f * crags;
            }

            // Coast & single Island: irregular headlands, coves & pocket bays (~450 m - 2.5 km scale, capped at 3 octaves
            // so d(land)/dx never creates vertical sea-wall spikes when multiplied by 1000 m mountainous relief).
            float wx = 0.12f * m_NCoastArch.Sample(qx * 2.0f + 5.1f, qz * 2.0f - 3.7f);
            float wz = 0.12f * m_NCoastArch.Sample(qx * 2.0f - 7.3f, qz * 2.0f + 6.9f);
            return m_NCoastDetail.Fbm((qx + wx) * 3.4f + 11.2f, (qz + wz) * 3.4f - 8.6f, 3);
        }

        /// <summary>
        /// Replaces smooth elliptical archipelago blobs with strike-aligned drowned fractured bedrock topography,
        /// keeping the starting island core dry and buildable while creating winding channels, coves, and skerries.
        /// </summary>
        private float ArchipelagoLand(float px, float pz, float qx, float qz, float c, float rock, float coastDetail)
        {
            StyleParams p = m_P;
            float ax = px + (qx - px) * 0.40f, az = pz + (qz - pz) * 0.40f;

            // Soft archipelago footprint envelope from the seeded island layout (preserves open sea channels & border).
            float env = -1.5f;
            for (int i = 0; i < p.m_IsleX.Length; i++)
            {
                float dx = ax - p.m_IsleX[i];
                float dz = az - p.m_IsleZ[i];
                float rx = (dx * p.m_IsleCos[i] + dz * p.m_IsleSin[i]) / (p.m_IsleAspect[i] * 1.20f);
                float rz = (-dx * p.m_IsleSin[i] + dz * p.m_IsleCos[i]) * (p.m_IsleAspect[i] / 1.20f);
                float d = (float)Math.Sqrt(rx * rx + rz * rz);
                env = Math.Max(env, 1f - d / Math.Max(0.16f, p.m_IsleR[i] * 1.25f));
            }
            // Outer skerry field allows scattered rocky islands across the sound while keeping open water dominant.
            float far = RoundedFar(px, pz, qx, qz);
            float outerEnv = 0.08f - 0.45f * SmoothStep(0.48f, 0.86f, far);
            float softEnv = Math.Max(env * 0.44f, outerEnv);

            // Guarantee a dry, buildable starting island core around (m_StartX, m_StartZ) without fusing the whole map.
            float sdx = px - p.m_StartX, sdz = pz - p.m_StartZ;
            float sDist = (float)Math.Sqrt(sdx * sdx + sdz * sdz);
            float startR = Math.Max(0.11f, p.m_StartRadius + 0.03f);
            float startBoost = (1f - SmoothStep(startR, startR + 0.14f, sDist)) * 0.56f;

            // Combine drowned bedrock ridges + rock hardness (hard rock = islands, soft rock = open channels/sounds).
            float rockBias = 0.28f * (rock - 0.50f);
            float raw = softEnv + 0.92f * coastDetail + rockBias + 0.14f * c + startBoost - m_ArchThresh;
            // Scale cleanly into land units (~1.75x) so shorelines have natural coastal relief without cliff spikes.
            return FadeIslandEdges(raw * 1.75f, px, pz, qx, qz);
        }

        /// <summary>
        /// Modulates Coast and single-Island shorelines with hard-rock headlands, recessed soft-rock bays, and
        /// multi-scale fractal coastal detail while protecting the starting area from drowning.
        /// </summary>
        private float ApplyCoastHeadlands(float land, float px, float pz, float rock, float coastDetail)
        {
            // Act smoothly across the coastal band (|land| < 0.95); leave deep inland & deep ocean untouched.
            float shoreEnv = 1f - SmoothStep(0.32f, 0.95f, Math.Abs(land));
            if (shoreEnv <= 0.001f)
            {
                return land;
            }
            float headland = kHeadlandPush * (rock - 0.46f);
            // Taper fine shoreline wiggle gently on high-relief mountainous coasts/islands so e * totalRelief stays below cliff-spike limits.
            float mtnDamp = 1f - 0.45f * SmoothStep(350f, 950f, m_P.m_MtnAmp);
            float detail = kShoreDetailAmp * mtnDamp * coastDetail;
            float shift = (headland + detail) * shoreEnv;
            if (shift < 0f)
            {
                // Never erode the starting area into the sea.
                shift *= StartClearFactor(px, pz);
            }
            return land + shift;
        }

        /// <summary>
        /// Geology- and relief-driven shore kind (cliffs on resistant upland headlands, beaches/marshes in soft
        /// embayments and gentle plains, with cliffs suppressed at river mouths).
        /// </summary>
        private void CoastKindFromGeology(float x, float z, float rock, float coastDetail, out float cliff, out float marsh)
        {
            float relief = SmoothStep(28f, 115f, m_P.m_HillAmp + 0.22f * m_P.m_MtnAmp * SmoothStep(-0.15f, 0.20f, m_P.m_MtnBias));
            float hardScore = rock + 0.22f * coastDetail;
            cliff = SmoothStep(0.46f, 0.78f, hardScore) * relief;
            marsh = (1f - SmoothStep(0.14f, 0.40f, hardScore)) * (1f - 0.55f * relief);

            if (m_FCoastMouths && m_HasSeaMouth)
            {
                // River mouth: replace cliffs with a gentle bay-head beach / estuarine apron.
                float dm = Dist(x, z, m_MouthX, m_MouthZ);
                float mouthKeep = SmoothStep(320f, 950f, dm);
                cliff *= mouthKeep;
                float apron = 1f - SmoothStep(180f, 720f, dm);
                marsh = Math.Max(marsh, 0.65f * apron);
            }
        }
    }
}
