using System;

namespace RandomMap.Generation
{
    /// <summary>
    /// Phase 7 (Structure in the relief): replaces isotropic round mountain blobs with directional range lines and
    /// foothill aprons (<see cref="Flags.NoReliefRanges"/>), intermontane and shield drainage basins
    /// (<see cref="Flags.NoReliefBasins"/>), and asymmetric fault-block escarpments (<see cref="Flags.NoReliefEscarpments"/>).
    /// All three default ON since 2026-12-15.
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        private const float kStructTwoPi = 6.2831853f;
        private const float kRangeStrikeJitter = 0.22f;
        private const float kRangeCoastJitter = 0.35f;
        private const float kRangeFreqMin = 0.72f, kRangeFreqMax = 1.08f;
        private const float kRangeBendAmp = 0.44f;
        private const float kRangeMaskBlend = 0.72f;
        private const float kRangeRidgeAlong = 0.80f, kRangeRidgeAcross = 1.24f;
        private const float kFoothillMaxAmp = 34f;
        private const float kBasinHillDamp = 0.48f;
        private const float kBasinAxialTilt = 16f;
        private const float kBasinStartAlong = 1.35f, kBasinStartAcross = 0.82f;
        private const float kEscarpFreqMin = 0.85f, kEscarpFreqMax = 1.25f;
        private const float kEscarpScarpFrac = 0.28f;
        private const float kEscarpMaxAmp = 42f;

        private bool m_FReliefRanges, m_FReliefBasins, m_FReliefEscarpments, m_FReliefStructure;
        private Noise m_NStructWarp, m_NStructPlunge, m_NStructEscarp;
        private float m_RangeCos = 1f, m_RangeSin;
        private float m_RangeFreq = 0.9f, m_RangePhase;
        private float m_RangeStrength, m_EscarpStrength;
        private float m_BasinTiltSign = 1f;
        private float m_EscarpFreq = 1.25f, m_EscarpDir = 1f, m_EscarpPhase;

        /// <summary>Mountain amplitude scaled by how much mountain the style really has (m_MtnBias fades it in over -0.18 .. 0.22).</summary>
        private float MtnActive() => m_P.m_MtnAmp * SmoothStep(-0.18f, 0.22f, m_P.m_MtnBias);

        /// <summary>Reads Phase 7 flags and initializes directional range/basin/escarpment parameters from isolated seeds.</summary>
        private void InitReliefStructure()
        {
            m_FReliefRanges = !m_Req.Flag(Flags.NoReliefRanges);
            m_FReliefBasins = !m_Req.Flag(Flags.NoReliefBasins);
            m_FReliefEscarpments = !m_Req.Flag(Flags.NoReliefEscarpments);
            m_FReliefStructure = m_FReliefRanges || m_FReliefBasins || m_FReliefEscarpments;
            if (!m_FReliefStructure)
            {
                return;
            }

            var srng = new Rng(m_Req.m_Seed ^ 0x7A100);
            // Align macro range spines (u) parallel to Phase 5 bedrock cuesta ridges (vKm, perpendicular to
            // m_StrikeCos/Sin) so Phase 5 strata and Phase 7 ranges reinforce one coherent geological grain.
            double ridgeAngle = Math.Atan2(m_StrikeCos, -m_StrikeSin);
            double angle = ridgeAngle + srng.Range(-kRangeStrikeJitter, kRangeStrikeJitter);
            if (!m_FHardnessErosion && m_P.m_Sea == SeaMode.Coast && srng.NextFloat() < 0.55f)
            {
                // Standalone coastal cordilleras commonly run sub-parallel to the continental margin.
                double coastTangent = Math.Atan2(m_P.m_SeaDirX, -m_P.m_SeaDirZ);
                angle = coastTangent + srng.Range(-kRangeCoastJitter, kRangeCoastJitter);
            }
            m_RangeCos = (float)Math.Cos(angle);
            m_RangeSin = (float)Math.Sin(angle);
            m_RangeFreq = srng.Range(kRangeFreqMin, kRangeFreqMax);

            // Centre a structural trough near the style's start core so cities and trunk valleys sit naturally in an
            // intermontane or piedmont basin rather than a circular hole punched through mountain blobs.
            float vStart = -m_P.m_StartX * m_RangeSin + m_P.m_StartZ * m_RangeCos;
            m_RangePhase = -vStart * m_RangeFreq + srng.Range(-0.16f, 0.16f);

            // Axial drainage tilt along strike: toward the ocean on Coast maps, random direction inland.
            if (m_P.m_Sea == SeaMode.Coast)
            {
                float dot = m_RangeCos * m_P.m_SeaDirX + m_RangeSin * m_P.m_SeaDirZ;
                m_BasinTiltSign = dot >= 0f ? -1f : 1f;
            }
            else
            {
                m_BasinTiltSign = srng.NextFloat() < 0.5f ? 1f : -1f;
            }

            m_EscarpFreq = srng.Range(kEscarpFreqMin, kEscarpFreqMax);
            m_EscarpDir = srng.NextFloat() < 0.5f ? 1f : -1f;
            m_EscarpPhase = srng.Range(0f, 1f);

            // Scale directional range & escarpment strength by *active* mountain relief (m_MtnBias-weighted) rather than
            // raw m_MtnAmp, so Coast / RiverValley / Hilly keep their natural relief band and dendritic character while
            // Mountains / Desert / Highlands / Fjords still get bold structural ranges and basins.
            float mtnActive = MtnActive();
            float uplandScore = m_P.m_HillAmp + 0.28f * mtnActive;
            float baseRange = SmoothStep(40f, 340f, uplandScore);
            float regionGrain = m_Out.m_Region == RegionChoice.Fjords || m_Out.m_Region == RegionChoice.Desert
                || m_Out.m_Region == RegionChoice.Highlands ? 1.15f
                : m_Out.m_Region == RegionChoice.Continental || m_Out.m_Region == RegionChoice.Mediterranean ? 0.92f : 0.78f;
            m_RangeStrength = Clamp(baseRange * regionGrain, 0f, 1f);
            if (m_P.m_Archipelago)
            {
                m_RangeStrength *= 0.35f;
            }
            float regBoost = m_Out.m_Region == RegionChoice.Desert || m_Out.m_Region == RegionChoice.Mediterranean
                || m_Out.m_Region == RegionChoice.Highlands ? 1.15f : 0.85f;
            m_EscarpStrength = Clamp(SmoothStep(45f, 320f, uplandScore) * regBoost, 0f, 1f);
            if (m_P.m_Archipelago)
            {
                m_EscarpStrength *= 0.30f;
            }

            m_NStructWarp = new Noise(m_Req.m_Seed ^ 0x7A101);
            m_NStructPlunge = new Noise(m_Req.m_Seed ^ 0x7A102);
            m_NStructEscarp = new Noise(m_Req.m_Seed ^ 0x7A103);
        }

        /// <summary>Warped range coordinates: u along strike, vb bent sinuously across strike (playable half-widths).</summary>
        private void StructCoords(float qx, float qz, out float u, out float vb)
        {
            u = qx * m_RangeCos + qz * m_RangeSin;
            float v = -qx * m_RangeSin + qz * m_RangeCos;
            float bend = kRangeBendAmp * m_NStructWarp.Fbm(u * 0.55f + 3.1f, v * 0.55f - 4.7f, 2)
                       + 0.11f * m_NStructWarp.Fbm(u * 1.25f - 9.4f, v * 1.15f + 6.2f, 2);
            vb = v + bend;
        }

        /// <summary>Directional range-belt envelope 0..1 (0 = intermontane trough, 1 = range spine crest).</summary>
        private float RangeBeltAt(float qx, float qz)
        {
            StructCoords(qx, qz, out float u, out float vb);
            float wave = 0.5f - 0.5f * (float)Math.Cos(kStructTwoPi * (vb * m_RangeFreq + m_RangePhase));
            float plunge = 0.5f + 0.5f * m_NStructPlunge.Fbm(u * 0.85f - 6.3f, vb * 0.40f + 2.9f, 2);
            return Clamp(wave * (0.64f + 0.46f * plunge), 0f, 1f);
        }

        /// <summary>Directional mountain body signal replacing isotropic cellular kLBody when relief-ranges is on.</summary>
        private float RangeBodyLayer(float qx, float qz)
        {
            StructCoords(qx, qz, out float u, out float vb);
            float iso = m_NRidge.Fbm(qx * 1.15f + 4.4f, qz * 1.15f - 6.6f, 3);
            if (m_RangeStrength <= 0.001f)
            {
                return iso;
            }
            float aniso = m_NRidge.Fbm(u * 0.72f + 4.4f, vb * 1.55f - 6.6f, 3);
            float belt = RangeBeltAt(qx, qz);
            float shaped = 0.55f * aniso + 0.45f * (2f * belt - 1f);
            return iso + (shaped - iso) * (0.80f * m_RangeStrength);
        }

        /// <summary>Ridge noise coordinates: stretched along the range trend when relief-ranges is active.</summary>
        private void RidgeCoords(float qx, float qz, out float rx, out float rz)
        {
            if (!m_FReliefRanges || m_RangeStrength <= 0.001f)
            {
                rx = qx * 1.7f + 17.3f;
                rz = qz * 1.7f - 2.9f;
                return;
            }
            float u = qx * m_RangeCos + qz * m_RangeSin;
            float v = -qx * m_RangeSin + qz * m_RangeCos;
            float su = 1f + (kRangeRidgeAlong - 1f) * m_RangeStrength;
            float sv = 1f + (kRangeRidgeAcross - 1f) * m_RangeStrength;
            rx = u * 1.7f * su + 17.3f;
            rz = v * 1.7f * sv - 2.9f;
        }

        /// <summary>
        /// Asymmetric fault-block escarpment and tilted dip-slope height (metres, >= 0) cached in kLStructEscarp.
        /// Steep scarp front over kEscarpScarpFrac of wavelength (~1-1.5 km), broad gentle dip-slope behind it.
        /// </summary>
        private float EscarpmentLayer(float qx, float qz)
        {
            if (!m_FReliefEscarpments || m_EscarpStrength <= 0.001f)
            {
                return 0f;
            }
            StructCoords(qx, qz, out float u, out float vb);
            float eBend = 0.18f * m_NStructEscarp.Fbm(u * 0.90f - 2.4f, vb * 0.85f + 5.7f, 2);
            float p = (vb + eBend) * m_EscarpFreq * m_EscarpDir + m_EscarpPhase;
            float f = p - (float)Math.Floor(p);
            float ramp;
            if (f < kEscarpScarpFrac)
            {
                // Crisp C1-smoothed scarp face (never steep enough to trigger 73 deg terrain-spike).
                ramp = SmoothStep(0f, kEscarpScarpFrac, f);
            }
            else
            {
                // Long, gently convex dip-slope holding broad upland mass (raises hypsometric integral).
                float back = (f - kEscarpScarpFrac) / (1f - kEscarpScarpFrac);
                ramp = 1f - SmoothStep(0f, 1f, back * back * (2f - back));
            }
            // Segmented fault blocks ~8-14 km along strike so scarps terminate naturally instead of banding forever.
            float patch = SmoothStep(-0.10f, 0.38f, m_NStructEscarp.Fbm(u * 0.65f + 5.1f, vb * 0.45f - 8.2f, 2));
            float mtnActive = MtnActive();
            float amp = Math.Min(kEscarpMaxAmp, (0.05f * mtnActive + 0.24f * m_P.m_HillAmp) * m_EscarpStrength);
            return amp * ramp * patch;
        }

        /// <summary>
        /// Strike-elongated start-area clearance factor when relief-basins is on, so the starting valley aligns with
        /// the flanking ranges instead of forming a circular cutout.
        /// </summary>
        private float StartClearFactor(float px, float pz)
        {
            StyleParams p = m_P;
            if (p.m_StartRadius <= 0f)
            {
                return 1f;
            }
            float sdx = px - p.m_StartX;
            float sdz = pz - p.m_StartZ;
            float dist;
            if (m_FReliefBasins && m_RangeStrength > 0.001f)
            {
                float su = sdx * m_RangeCos + sdz * m_RangeSin;
                float sv = -sdx * m_RangeSin + sdz * m_RangeCos;
                float aAlong = 1f + (kBasinStartAlong - 1f) * m_RangeStrength;
                float aAcross = 1f + (kBasinStartAcross - 1f) * m_RangeStrength;
                dist = (float)Math.Sqrt((su / aAlong) * (su / aAlong) + (sv / aAcross) * (sv / aAcross));
            }
            else
            {
                dist = (float)Math.Sqrt(sdx * sdx + sdz * sdz);
            }
            return SmoothStep(p.m_StartClearIn, p.m_StartClearOut, dist - p.m_StartRadius);
        }

        /// <summary>
        /// Applies Phase 7 foothills (7a), intermontane/shield basins (7b), and escarpments (7c) to ShapeWith relief.
        /// </summary>
        private float ApplyReliefStructure(float qx, float qz, float belt, float escarpH, float hn, float startKeep,
            float plains, float hills, float mtn)
        {
            float adjHills = hills;
            float extra = 0f;

            if (m_FReliefBasins)
            {
                float trough = 1f - SmoothStep(0.06f, 0.44f, belt);
                if (m_RangeStrength > 0.001f)
                {
                    // Intermontane trough floor: calm random hill bumps inside structural basins.
                    adjHills *= 1f - kBasinHillDamp * trough * m_RangeStrength;
                }
                // Gentle regional drainage slope (~16 m across 14 km = ~0.11% grade) so plains, hills, and valleys
                // drain coherently toward the sea or regional outlet without trapping closed noise hollows.
                if (m_P.m_Sea != SeaMode.Island && m_P.m_Style != MapStyle.Lakes)
                {
                    float u = Clamp(qx * m_RangeCos + qz * m_RangeSin, -1.5f, 1.5f);
                    float axial = (0.5f + 0.5f * Clamp(u * m_BasinTiltSign, -1f, 1f)) * kBasinAxialTilt;
                    float troughBlend = 0.65f + 0.35f * trough * m_RangeStrength;
                    extra += axial * troughBlend;
                }
            }

            if (m_FReliefRanges && m_RangeStrength > 0.001f)
            {
                // Stepped foothill apron flanking the directional range spines (proportional to active mountain relief).
                float mtnActive = MtnActive();
                float footAmp = Math.Min(kFoothillMaxAmp, (0.045f * mtnActive + 0.16f * m_P.m_HillAmp) * m_RangeStrength);
                float apron = SmoothStep(0.14f, 0.68f, belt) * (0.45f + 0.55f * hn);
                extra += footAmp * apron * (0.20f + 0.80f * startKeep);
            }

            if (m_FReliefEscarpments && escarpH > 0f)
            {
                extra += escarpH * (0.15f + 0.85f * startKeep);
            }

            return plains + adjHills + mtn + extra;
        }
    }
}
