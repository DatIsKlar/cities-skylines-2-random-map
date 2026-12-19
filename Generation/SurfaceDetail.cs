using System;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    /// <summary>
    /// In-Game Ground &amp; Nature Detail:
    /// - Procedural rocks (opt-out via <see cref="Flags.NoProceduralRocks"/>): scatters geology-driven boulders and
    ///   rock outcrops on hard-rock ridges, talus scree aprons, rocky headlands/coasts, and mountain riverbanks while
    ///   keeping starting tiles, roads, sandy beaches, and flat buildable plains clean.
    /// - Painted surfaces (opt-out via <see cref="Flags.NoPaintedSurfaces"/>): computes CS2's 4 Extra terrain surface
    ///   channels on 1024x1024 playable and 1024x1024 world grids:
    ///     Extra1 (R low nibble):  dry / alpine tundra / sunny upland grass
    ///     Extra2 (R high nibble): forest floor / lush arid &amp; mediterranean river oasis
    ///     Extra3 (G low nibble):  alpine gravel / talus scree / alluvial dirt &amp; desert washes
    ///     Extra4 (G high nibble): coastal &amp; river-mouth sand beaches / desert dunes &amp; playas
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        private const int kWorldSplatRes = 1024;
        private const int kMaxProceduralRocks = 14000;

        private void BuildSurfaceDetail()
        {
            bool doRocks = !m_Req.Flag(Flags.NoProceduralRocks);
            bool doPaint = !m_Req.Flag(Flags.NoPaintedSurfaces);
            if (!doRocks && !doPaint)
            {
                return;
            }
            int n = kCtrlRes;
            float sea = m_Req.m_SeaLevel;

            // Shared chamfer distances to fresh water and sea on the 1024 control grid (~10 ms).
            BuildFreshSeaDistances(0.15f, sea, out float[] dFresh, out float[] dSea);

            // Upsampled hardness grid (reuses fast 256-grid hardness evaluation).
            float[] hardGrid = BuildHardnessCtrlGrid(n);

            if (doRocks)
            {
                BuildProceduralRocks(dFresh, dSea, hardGrid, sea);
            }
            if (doPaint)
            {
                BuildPlayableSurfaceSplat(dFresh, dSea, hardGrid, sea);
            }
        }

        private void BuildProceduralRocks(float[] dFresh, float[] dSea, float[] hardGrid, float sea)
        {
            int n = kCtrlRes;
            RegionChoice reg = m_Out.m_Region;
            float biomeScale = reg == RegionChoice.Fjords || reg == RegionChoice.Alpine || reg == RegionChoice.Highlands ? 1.25f
                : reg == RegionChoice.Desert || reg == RegionChoice.Subarctic || reg == RegionChoice.Mediterranean ? 1.15f
                : reg == RegionChoice.Prairie ? 0.60f
                : 0.90f;

            var rockCluster = new Noise(m_Req.m_Seed ^ 0x520C5);
            var rng = new Rng(m_Req.m_Seed ^ 0x520C4);
            var prob = new float[n * n];
            var tierGrid = new byte[n * n];

            Parallel.For(0, n, z =>
            {
                float wz = -kHalf + (z + 0.5f) * kCtrlCell;
                int z0 = Math.Max(0, z - 1), z1 = Math.Min(n - 1, z + 1);
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    if (IsTreeSiteBlocked(i) || (m_StartMask != null && m_StartMask[i] > 0.05f))
                    {
                        continue;
                    }
                    float h = m_Hydro[i];
                    float a = h - sea;
                    if (a < 0.35f)
                    {
                        continue;
                    }
                    int x0 = Math.Max(0, x - 1), x1 = Math.Min(n - 1, x + 1);
                    float gx = (m_Hydro[row + x1] - m_Hydro[row + x0]) / ((x1 - x0) * kCtrlCell);
                    float gz = (m_Hydro[z1 * n + x] - m_Hydro[z0 * n + x]) / ((z1 - z0) * kCtrlCell);
                    float slope = (float)Math.Sqrt(gx * gx + gz * gz);

                    float wx = -kHalf + (x + 0.5f) * kCtrlCell;
                    if (m_CkGrid != null && !float.IsNaN(CreekSurfaceAt(wx, wz, 6f)))
                    {
                        continue;
                    }
                    float px = wx / kHalf, pz = wz / kHalf;
                    // Organic outcrop clustering: boulders group into realistic scree fans & crag bands, never uniform confetti.
                    float clBig = SmoothStep(-0.18f, 0.38f, rockCluster.Fbm(px * 9.5f + 4.1f, pz * 9.5f - 7.3f, 3));
                    float clSmall = SmoothStep(-0.10f, 0.45f, rockCluster.Fbm(px * 34f - 2.2f, pz * 34f + 5.6f, 2));
                    float cluster = 0.20f + 0.80f * clBig * (0.45f + 0.55f * clSmall);

                    float hard = hardGrid[i];
                    float ero = ErosionAtCtrl(x, z);
                    float screeDep = Math.Max(0f, -ero); // negative m_Erosion after BakeSedimentIntoErosion = scree/fans!

                    // 1. Hard-rock ridges & mountain crags (steep rocky ground, avoids flat plains).
                    float ridge = SmoothStep(0.28f, 0.68f, slope) * (1f - SmoothStep(0.95f, 1.35f, slope))
                                  * SmoothStep(0.32f, 0.72f, hard) * cluster;

                    // 2. Talus scree aprons & cliff bases (fallen boulders below steep faces).
                    float scree = SmoothStep(0.35f, 2.8f, screeDep) * SmoothStep(0.14f, 0.40f, slope) * cluster * 0.95f;

                    // 3. Rocky headlands, fjord cliffs & island coasts (only where shore is hard/steep — beaches stay clean!).
                    float rockyCoast = (1f - SmoothStep(10f, 65f, dSea[i]))
                                       * SmoothStep(0.35f, 2.2f, a) * (1f - SmoothStep(18f, 40f, a))
                                       * Math.Max(SmoothStep(0.45f, 0.75f, hard), SmoothStep(0.16f, 0.38f, slope))
                                       * cluster * 0.85f;

                    // 4. Mountain riverbanks & gorge rapids (small boulders along steeper rocky banks).
                    float riverBank = (1f - SmoothStep(6f, 30f, dFresh[i]))
                                      * SmoothStep(4f, 25f, a) * SmoothStep(0.10f, 0.30f, slope)
                                      * (0.4f + 0.6f * hard) * cluster * 0.65f;

                    float p = Math.Max(Math.Max(ridge, scree), Math.Max(rockyCoast, riverBank));
                    if (p <= 0.04f)
                    {
                        continue;
                    }
                    // Soft fade near playable border so rocks don't stop in a sharp square wall.
                    float edge = kHalf - Math.Max(Math.Abs(wx), Math.Abs(wz));
                    p *= SmoothStep(40f, 260f, edge) * biomeScale;
                    if (p <= 0.03f)
                    {
                        continue;
                    }
                    prob[i] = p;
                    // Pick rock size tier by habitat: large outcrops on steep hard crags/headlands, small boulders on scree/banks.
                    if ((ridge >= scree && ridge >= riverBank && slope > 0.42f && hard > 0.58f) || (rockyCoast > 0.55f && slope > 0.26f))
                    {
                        tierGrid[i] = 2; // large outcrop
                    }
                    else if (riverBank >= ridge && riverBank >= rockyCoast && riverBank >= scree)
                    {
                        tierGrid[i] = 0; // small river boulder
                    }
                    else
                    {
                        tierGrid[i] = 1; // medium rock / scree boulder
                    }
                }
            });

            // Normalize sampling rate so total rocks stay cleanly within ~4k..13k (lighter than vanilla's ~25k).
            double sumP = 0.0;
            for (int i = 0; i < prob.Length; i++)
            {
                sumP += prob[i];
            }
            if (sumP <= 1.0)
            {
                return;
            }
            const float kRockStep = 22f; // jittered 22 m grid
            float cellArea = kCtrlCell * kCtrlCell;
            // prob[] already includes biomeScale, so sumP * 0.16 scales linearly with biomeScale (matching the floor).
            // Leave ~6% headroom under kMaxProceduralRocks so RNG variance never truncates the north edge.
            float target = Clamp((float)(sumP * 0.16), 3500f * biomeScale, kMaxProceduralRocks * 0.94f);
            float expected = (float)(sumP * cellArea / (kRockStep * kRockStep));
            float keepFactor = expected > 1f ? Math.Min(1f, target / expected) : 1f;

            int steps = (int)(2f * kHalf / kRockStep);
            int[] tierCounts = new int[3];
            for (int gz = 0; gz < steps; gz++)
            {
                for (int gx = 0; gx < steps; gx++)
                {
                    float x = -kHalf + (gx + rng.NextFloat()) * kRockStep;
                    float z = -kHalf + (gz + rng.NextFloat()) * kRockStep;
                    float keepRoll = rng.NextFloat();
                    float rot = rng.Range(0f, kTwoPi);
                    float tierJitter = rng.NextFloat();
                    int cx = Clamp((int)((x + kHalf) / kCtrlCell), 0, n - 1);
                    int cz = Clamp((int)((z + kHalf) / kCtrlCell), 0, n - 1);
                    int c = cz * n + cx;
                    float p = prob[c];
                    if (p <= 0f || keepRoll >= p * keepFactor)
                    {
                        continue;
                    }
                    byte tier = tierGrid[c];
                    // Mix smaller boulders into medium/large rock zones so outcrops have natural debris around them.
                    if (tier == 2 && tierJitter < 0.45f) tier = 1;
                    else if (tier == 1 && tierJitter < 0.45f) tier = 0;
                    m_Out.m_RockX.Add(x);
                    m_Out.m_RockZ.Add(z);
                    m_Out.m_RockRot.Add(rot);
                    m_Out.m_RockTier.Add(tier);
                    tierCounts[tier]++;
                    if (m_Out.m_RockX.Count >= kMaxProceduralRocks)
                    {
                        goto doneRocks;
                    }
                }
            }
        doneRocks:
            Log($"procedural rocks: {m_Out.m_RockX.Count} placements (small {tierCounts[0]}, medium {tierCounts[1]}, large {tierCounts[2]})");
        }

        private static void ClassifyRegion(RegionChoice reg, out bool arid, out bool desert, out bool alpine, out bool med, out bool trop)
        {
            arid = reg == RegionChoice.Desert || reg == RegionChoice.DryHills || reg == RegionChoice.Australian;
            desert = reg == RegionChoice.Desert;
            alpine = reg == RegionChoice.Alpine || reg == RegionChoice.Fjords || reg == RegionChoice.Subarctic || reg == RegionChoice.Highlands;
            med = reg == RegionChoice.Mediterranean;
            trop = reg == RegionChoice.Tropical || reg == RegionChoice.Subtropical;
        }

        private void BuildPlayableSurfaceSplat(float[] dFresh, float[] dSea, float[] hardGrid, float sea)
        {
            int n = kCtrlRes;
            var splat = new byte[n * n * 4];
            RegionChoice reg = m_Out.m_Region;
            Biome b = m_Out.m_Biome;
            ClassifyRegion(reg, out bool arid, out bool desert, out bool alpine, out bool med, out bool trop);
            float treeLine = b != null ? b.m_TreeLine : 550f;
            float northSign = b != null && b.m_South ? -1f : 1f;
            float[] forest = m_Out.m_Forest;

            var surfNoise = new Noise(m_Req.m_Seed ^ 0x5F1A7);

            Parallel.For(0, n, z =>
            {
                float wz = -kHalf + (z + 0.5f) * kCtrlCell;
                int z0 = Math.Max(0, z - 1), z1 = Math.Min(n - 1, z + 1);
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    float wx = -kHalf + (x + 0.5f) * kCtrlCell;
                    int x0 = Math.Max(0, x - 1), x1 = Math.Min(n - 1, x + 1);
                    float h = m_Hydro[i];
                    float a = h - sea;
                    float gx = (m_Hydro[row + x1] - m_Hydro[row + x0]) / ((x1 - x0) * kCtrlCell);
                    float gz = (m_Hydro[z1 * n + x] - m_Hydro[z0 * n + x]) / ((z1 - z0) * kCtrlCell);
                    float slope = (float)Math.Sqrt(gx * gx + gz * gz);

                    float px = wx / kHalf, pz = wz / kHalf;
                    float nBig = surfNoise.Fbm(px * 4.2f + 1.9f, pz * 4.2f - 3.7f, 3);
                    float nFine = surfNoise.Fbm(px * 19f - 6.1f, pz * 19f + 2.8f, 2);
                    float mottle = 0.5f + 0.5f * (0.65f * nBig + 0.35f * nFine);
                    float hard = hardGrid[i];
                    float ero = ErosionAtCtrl(x, z);
                    float screeDep = Math.Max(0f, -ero);
                    float gullyCut = Math.Max(0f, ero);
                    float fv = forest != null ? forest[i] : 0f;

                    float e1 = 0f, e2 = 0f, e3 = 0f, e4 = 0f;

                    // ---- Extra4: SAND (beaches, river-mouth deltas, gentle lake/river shores, desert dunes & playas)
                    // Coastal beaches & coves: gentle non-cliff shores near sea level.
                    float seaReach = trop || med ? 135f : (alpine ? 70f : 105f);
                    float beachNear = 1f - SmoothStep(15f, seaReach, dSea[i]);
                    float beachAlt = SmoothStep(-4f, -0.3f, a) * (1f - SmoothStep(2.5f, trop || med ? 8.5f : 5.5f, a));
                    float beachGentle = 1f - SmoothStep(0.08f, 0.24f, slope);
                    float beachSoftRock = 1f - 0.65f * SmoothStep(0.52f, 0.80f, hard);
                    float beach = beachNear * beachAlt * beachGentle * beachSoftRock * (0.55f + 0.45f * mottle);
                    // River-mouth estuarine sandbars / bay-head beaches
                    if (m_HasSeaMouth)
                    {
                        float dm = Dist(wx, wz, m_MouthX, m_MouthZ);
                        float mouthW = (1f - SmoothStep(180f, 760f, dm)) * (1f - SmoothStep(0.06f, 0.20f, slope))
                                       * SmoothStep(-3f, 0f, a) * (1f - SmoothStep(3f, 9f, a));
                        beach = Math.Max(beach, mouthW * 0.90f);
                    }
                    // Gentle freshwater sandy bars along rivers & lakes (subtle, mottled — never a solid yellow outline).
                    float freshSand = (1f - SmoothStep(4f, 32f, dFresh[i])) * (1f - SmoothStep(0.05f, 0.16f, slope))
                                      * SmoothStep(0.3f, 0.8f, mottle) * (arid ? 0.55f : 0.42f);
                    e4 = Math.Max(beach, freshSand);

                    if (arid)
                    {
                        // Arid dunes & flat alkali playas -> Sand_arid
                        float flatFloor = (1f - SmoothStep(0.025f, 0.11f, slope)) * SmoothStep(2f, 18f, a);
                        float duneNoise = SmoothStep(0.32f, 0.78f, mottle);
                        float aridSand = flatFloor * duneNoise * (desert ? 0.82f : 0.42f);
                        e4 = Math.Max(e4, aridSand);
                    }

                    // ---- Extra3: GRAVEL / SCREE / ALLUVIAL DIRT
                    // Talus scree aprons & alluvial fans (Phase 6c/6d) + steep eroded mountain gullies
                    float screeW = SmoothStep(0.25f, 2.4f, screeDep) * (0.55f + 0.45f * mottle);
                    float gullyW = SmoothStep(1.6f, 9.0f, gullyCut) * SmoothStep(0.14f, 0.36f, slope) * (0.45f + 0.55f * mottle);
                    float steepApron = SmoothStep(0.24f, 0.48f, slope) * (1f - SmoothStep(0.62f, 0.90f, slope))
                                       * SmoothStep(alpine ? 120f : 220f, alpine ? 340f : 480f, a) * (0.40f + 0.60f * mottle);
                    e3 = Math.Max(Math.Max(screeW * (alpine ? 0.90f : 0.72f), gullyW * (alpine ? 0.75f : 0.58f)),
                                  steepApron * (alpine ? 0.80f : 0.48f));
                    if (arid)
                    {
                        // Piedmont bajadas & incised dry desert washes -> Dirt_arid
                        float washW = SmoothStep(0.6f, 4.5f, gullyCut) * (0.50f + 0.50f * mottle) * 0.82f;
                        float bajadaW = SmoothStep(0.05f, 0.22f, slope) * (1f - SmoothStep(0.28f, 0.48f, slope))
                                        * SmoothStep(0.35f, 0.75f, 1f - mottle) * (desert ? 0.65f : 0.45f);
                        e3 = Math.Max(e3, Math.Max(washW, bajadaW));
                    }
                    else
                    {
                        // Mountain gravel bars along faster rivers
                        float riverGravel = (1f - SmoothStep(6f, 38f, dFresh[i])) * SmoothStep(0.08f, 0.24f, slope)
                                            * SmoothStep(12f, 55f, a) * 0.55f;
                        e3 = Math.Max(e3, riverGravel);
                    }

                    // ---- Extra2: FOREST FLOOR / ARID & MED FERTILE RIVER OASIS
                    if (arid || med)
                    {
                        // Lush fertile river & lake floodplains (Grass_fertile_arid / Grass_fertile_mediterranean)
                        float oasis = (1f - SmoothStep(18f, arid ? 135f : 165f, dFresh[i]))
                                      * (1f - SmoothStep(0.06f, 0.20f, slope)) * SmoothStep(0.5f, 2.5f, a)
                                      * (0.55f + 0.45f * mottle) * (arid ? 0.82f : 0.68f);
                        float woodFloor = SmoothStep(0.30f, 0.80f, fv) * (med ? 0.62f : 0.35f);
                        e2 = Math.Max(oasis, woodFloor);
                    }
                    else
                    {
                        // Rich dark forest humus/needle floor underneath woods (Forest_temperate / Forest_tropic)
                        float woodFloor = SmoothStep(0.26f, 0.76f, fv) * (1f - SmoothStep(0.36f, 0.62f, slope))
                                          * (0.60f + 0.40f * mottle) * (trop ? 0.78f : 0.72f);
                        e2 = woodFloor;
                    }

                    // ---- Extra1: DRY / ALPINE TUNDRA / SUN-BAKED UPLAND GRASS
                    if (alpine)
                    {
                        // High alpine tundra & moorland near/above the tree line -> Grass_dry_alpine
                        float tundra = SmoothStep(treeLine * 0.58f, treeLine * 1.12f, a)
                                       * (1f - SmoothStep(0.34f, 0.58f, slope)) * (0.50f + 0.50f * mottle) * 0.78f;
                        e1 = tundra;
                    }
                    else if (arid)
                    {
                        // Sparse dry foothill grass -> Grass_arid (kept very subtle in pure Desert to avoid green tint)
                        float dryHill = SmoothStep(0.04f, 0.18f, slope) * (1f - SmoothStep(0.26f, 0.45f, slope))
                                        * SmoothStep(0.45f, 0.85f, mottle) * (desert ? 0.14f : 0.62f);
                        e1 = dryHill;
                    }
                    else
                    {
                        // Sun-facing dry upland slopes & natural meadow variation (breaks up uniform green lawn)
                        float sunFacing = slope > 0.02f ? Clamp((gz / slope) * northSign, -1f, 1f) : 0f;
                        float sunny = 0.5f + 0.5f * sunFacing * SmoothStep(0.03f, 0.22f, slope);
                        float dryGrass = SmoothStep(0.40f, 0.84f, mottle) * (0.35f + 0.65f * sunny)
                                         * (1f - SmoothStep(0.30f, 0.55f, slope)) * (1f - 0.80f * e2)
                                         * (med ? 0.72f : (reg == RegionChoice.Prairie ? 0.58f : 0.44f));
                        e1 = dryGrass;
                    }

                    // Keep underwater seabed and submerged river/lake beds clean except shallow shoreline ramps.
                    float waterDepth = m_Surface[i] > h + 0.15f ? m_Surface[i] - h : (a < -0.2f ? -a : 0f);
                    if (waterDepth > 0f)
                    {
                        float sub = 1f - SmoothStep(0.15f, 4.5f, waterDepth);
                        e1 = 0f; e2 = 0f; e3 *= sub * 0.4f; e4 *= sub;
                    }

                    // Suppress subtle extra layers where stronger sand/scree dominates so channels stay crisp and clean.
                    float sandMask = 1f - 0.85f * e4;
                    float screeMask = 1f - 0.70f * e3;
                    e1 *= sandMask * screeMask;
                    e2 *= sandMask * (1f - 0.55f * e3);

                    int o = i * 4;
                    splat[o] = ToByte255(e1);
                    splat[o + 1] = ToByte255(e2);
                    splat[o + 2] = ToByte255(e3);
                    splat[o + 3] = ToByte255(e4);
                }
            });

            m_Out.m_SurfaceSplatResolution = n;
            m_Out.m_SurfaceSplat = splat;
            Log($"painted surfaces: playable {n}x{n} splat computed (region {m_Out.m_Region})");
        }

        /// <summary>
        /// Builds the matching 1024x1024 R8G8_UNorm world backdrop splatmap (m_UserSplatmapWorld) so beaches, alpine
        /// tundra, scree gravel, and desert sand continue seamlessly past ±7168 m.
        /// </summary>
        private void BuildWorldSurfaceSplat()
        {
            if (m_Out.m_SurfaceSplat == null || m_Out.m_WorldHeights == null || m_Out.m_WorldResolution <= 0)
            {
                return;
            }
            const int wn = kWorldSplatRes;
            int wres = m_Out.m_WorldResolution;
            float[] wh = m_Out.m_WorldHeights;
            byte[] play = m_Out.m_SurfaceSplat;
            int pn = m_Out.m_SurfaceSplatResolution;
            float sea = m_Req.m_SeaLevel;
            float wCell = 2f * GenRequest.kWorldHalf / wn;

            RegionChoice reg = m_Out.m_Region;
            Biome b = m_Out.m_Biome;
            ClassifyRegion(reg, out bool arid, out bool desert, out bool alpine, out bool med, out bool trop);
            float treeLine = b != null ? b.m_TreeLine : 550f;
            bool hasSea = m_P.m_Sea != SeaMode.None;

            var surfNoise = new Noise(m_Req.m_Seed ^ 0x5F1A7);
            var packed = new byte[wn * wn * 2];

            // Playable ±7168 m occupies [384..640) inside 1024x1024 (±28672 m).
            Parallel.For(0, wn, z =>
            {
                float wz = -GenRequest.kWorldHalf + (z + 0.5f) * wCell;
                int hz = Clamp((int)((z + 0.5f) * wres / wn), 0, wres - 1);
                int hz0 = Math.Max(0, hz - 2), hz1 = Math.Min(wres - 1, hz + 2);
                int row = z * wn;
                for (int x = 0; x < wn; x++)
                {
                    float wx = -GenRequest.kWorldHalf + (x + 0.5f) * wCell;
                    float e1, e2, e3, e4;
                    if (Math.Abs(wx) < kHalf && Math.Abs(wz) < kHalf)
                    {
                        // One texel of the playable 1024 splat (exact agreement inside ±7168 m).
                        int px = Clamp((int)((wx + kHalf) / (2f * kHalf) * pn), 0, pn - 1);
                        int pz = Clamp((int)((wz + kHalf) / (2f * kHalf) * pn), 0, pn - 1);
                        int po = (pz * pn + px) * 4;
                        e1 = play[po] / 255f;
                        e2 = play[po + 1] / 255f;
                        e3 = play[po + 2] / 255f;
                        e4 = play[po + 3] / 255f;
                    }
                    else
                    {
                        int hx = Clamp((int)((x + 0.5f) * wres / wn), 0, wres - 1);
                        int hx0 = Math.Max(0, hx - 2), hx1 = Math.Min(wres - 1, hx + 2);
                        float h = wh[hz * wres + hx];
                        float a = h - sea;
                        float stepW = 2f * GenRequest.kWorldHalf / wres;
                        float gx = (wh[hz * wres + hx1] - wh[hz * wres + hx0]) / Math.Max(1f, (hx1 - hx0) * stepW);
                        float gz = (wh[hz1 * wres + hx] - wh[hz0 * wres + hx]) / Math.Max(1f, (hz1 - hz0) * stepW);
                        float slope = (float)Math.Sqrt(gx * gx + gz * gz);

                        float npx = wx / kHalf, npz = wz / kHalf;
                        float mottle = 0.5f + 0.5f * surfNoise.Fbm(npx * 4.2f + 1.9f, npz * 4.2f - 3.7f, 3);
                        e1 = e2 = e3 = e4 = 0f;

                        if (a >= -2f)
                        {
                            // Coastal sand band outside the playable edge (only on maps with sea, near actual sea water).
                            if (hasSea && a < (trop || med ? 8.5f : 5.5f))
                            {
                                int rad = Math.Max(2, wres / 256);
                                bool nearSea = a <= 0.3f
                                    || wh[hz * wres + Math.Max(0, hx - rad)] < sea + 0.3f
                                    || wh[hz * wres + Math.Min(wres - 1, hx + rad)] < sea + 0.3f
                                    || wh[Math.Max(0, hz - rad) * wres + hx] < sea + 0.3f
                                    || wh[Math.Min(wres - 1, hz + rad) * wres + hx] < sea + 0.3f;
                                if (nearSea)
                                {
                                    e4 = SmoothStep(-2.5f, 0f, a) * (1f - SmoothStep(2.5f, trop || med ? 8f : 5f, a))
                                         * (1f - SmoothStep(0.08f, 0.22f, slope)) * (0.55f + 0.45f * mottle);
                                }
                            }
                            if (arid)
                            {
                                e4 = Math.Max(e4, (1f - SmoothStep(0.025f, 0.11f, slope)) * SmoothStep(2f, 18f, a)
                                              * SmoothStep(0.32f, 0.78f, mottle) * (desert ? 0.80f : 0.40f));
                                e3 = SmoothStep(0.06f, 0.24f, slope) * (1f - SmoothStep(0.30f, 0.52f, slope))
                                     * SmoothStep(0.35f, 0.75f, 1f - mottle) * (desert ? 0.62f : 0.42f);
                                e1 = SmoothStep(0.04f, 0.18f, slope) * (1f - SmoothStep(0.26f, 0.45f, slope))
                                     * SmoothStep(0.45f, 0.85f, mottle) * (desert ? 0.14f : 0.55f);
                            }
                            else if (alpine)
                            {
                                e3 = SmoothStep(0.24f, 0.48f, slope) * (1f - SmoothStep(0.62f, 0.90f, slope))
                                     * SmoothStep(120f, 340f, a) * (0.40f + 0.60f * mottle) * 0.75f;
                                e1 = SmoothStep(treeLine * 0.58f, treeLine * 1.12f, a)
                                     * (1f - SmoothStep(0.34f, 0.58f, slope)) * (0.50f + 0.50f * mottle) * 0.72f;
                            }
                            else
                            {
                                e3 = SmoothStep(0.26f, 0.50f, slope) * (1f - SmoothStep(0.64f, 0.90f, slope))
                                     * SmoothStep(220f, 480f, a) * (0.40f + 0.60f * mottle) * 0.45f;
                                e1 = SmoothStep(0.42f, 0.85f, mottle) * (1f - SmoothStep(0.30f, 0.55f, slope)) * (med ? 0.62f : 0.38f);
                            }
                            float sandMask = 1f - 0.85f * e4;
                            float screeMask = 1f - 0.70f * e3;
                            e1 *= sandMask * screeMask;
                        }
                    }

                    // Exact CS2 PaintDither R8G8_UNorm bit packing: R = (e2 << 4) | e1, G = (e4 << 4) | e3.
                    float dither = ((x + z) & 1) != 0 ? 0.25f : 0.75f;
                    int q1 = Clamp((int)(e1 * 15f + dither), 0, 15);
                    int q2 = Clamp((int)(e2 * 15f + dither), 0, 15);
                    int q3 = Clamp((int)(e3 * 15f + dither), 0, 15);
                    int q4 = Clamp((int)(e4 * 15f + dither), 0, 15);
                    int o = (row + x) * 2;
                    packed[o] = (byte)((q2 << 4) | q1);
                    packed[o + 1] = (byte)((q4 << 4) | q3);
                }
            });

            m_Out.m_WorldSurfaceSplat = packed;
        }

        private static byte ToByte255(float v) => (byte)(v <= 0f ? 0 : (v >= 1f ? 255 : (int)(v * 255f + 0.5f)));
    }
}
