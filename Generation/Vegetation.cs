using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>Chamfer distances (m) on the control grid to fresh water and to the sea; a cell is water where the surface lies more than wetEps above the hydro level, the sea where that water is within 0.6 m of sea level.</summary>
        private void BuildFreshSeaDistances(float wetEps, float sea, out float[] dFresh, out float[] dSea)
        {
            int n = kCtrlRes;
            dFresh = new float[n * n];
            dSea = new float[n * n];
            for (int i = 0; i < n * n; i++)
            {
                bool wet = m_Surface[i] > m_Hydro[i] + wetEps;
                bool isSea = wet && m_Surface[i] <= sea + 0.6f;
                dFresh[i] = wet && !isSea ? 0f : float.MaxValue;
                dSea[i] = isSea ? 0f : float.MaxValue;
            }
            Chamfer(dFresh, n, kCtrlCell);
            Chamfer(dSea, n, kCtrlCell);
        }

        /// <summary>
        /// A region's forest on the control grid: woods from the forest noise (amount by the region's cover), kept to
        /// shaded slopes in dry regions, thinning out at the tree line; woods along rivers and lakes; scrub on flat wet
        /// ground by fresh water. Also the distances to fresh water and to the sea, for the species choice.
        /// </summary>
        private void BuildBiomeForest(Biome b, out float[] forest, out float[] wetland, out float[] dFresh, out float[] dSea)
        {
            int n = kCtrlRes;
            float sea = m_Req.m_SeaLevel;
            // Water at sea level is the sea (river mouths count as coast, which suits palms and pines too).
            BuildFreshSeaDistances(0.2f, sea, out float[] fresh, out float[] salt);
            dFresh = fresh;
            dSea = salt;

            var f = new float[n * n];
            var w = new float[n * n];
            bool borderFade = !m_Req.Flag(Flags.NoBorderForestFade);
            float t0 = 0.12f + (0.5f - b.m_Cover) * 0.7f;
            float ripW = b.m_RiparianWidth;
            float north = b.m_South ? -1f : 1f;
            Parallel.For(0, n, z =>
            {
                float wz = -kHalf + (z + 0.5f) * kCtrlCell;
                for (int x = 0; x < n; x++)
                {
                    if (!SampleForestCell(x, z, n, sea, out float a, out float slope, out float gz, out float noise))
                    {
                        continue;
                    }
                    int i = z * n + x;
                    // Woods up to the region's density, and a fringe of scattered trees fading out around them.
                    float woods = Math.Max(Math.Min(SmoothStep(t0, t0 + 0.26f, noise), b.m_WoodsMax),
                                           b.m_Fringe * SmoothStep(t0 - 0.35f, t0, noise));

                    // Slopes facing away from the sun (north here, south on the southern hemisphere) stay moist: in
                    // dry regions the woods keep to them and sunny slopes are open.
                    if (b.m_Shade > 0f && slope > 0.02f)
                    {
                        // Ground faces north where it falls towards +z.
                        float facing = -gz / slope * north;
                        float shade = 0.5f + 0.5f * facing * SmoothStep(0.03f, 0.25f, slope);
                        woods *= 1f - b.m_Shade + b.m_Shade * 2f * shade;
                    }

                    // Riverside woods, broken up a little so they are not a hedge.
                    float near = 1f - SmoothStep(0.35f * ripW, ripW, fresh[i]);
                    float rip = b.m_Riparian * near * (0.55f + 0.45f * SmoothStep(-0.3f, 0.3f, noise));

                    float line = 1f - SmoothStep(b.m_TreeLine, b.m_TreeLineEnd, a);
                    float steep = 1f - SmoothStep(0.55f, 0.95f, slope);
                    float dry = SmoothStep(0.5f, 2f, a);
                    float fv = Math.Min(1f, Math.Max(woods, rip)) * line * steep * dry;
                    // Scrub on flat ground beside fresh water (reeds and willow scrub stand-in).
                    float wv = b.m_Wetland * (1f - SmoothStep(50f, 160f, fresh[i])) * (1f - SmoothStep(0.02f, 0.06f, slope))
                               * SmoothStep(-0.2f, 0.4f, noise + 0.2f) * dry;
                    if (borderFade)
                    {
                        float wx = -kHalf + (x + 0.5f) * kCtrlCell;
                        float bf = BorderForestFadeFactor(wx, wz, noise);
                        fv *= bf;
                        wv *= bf;
                    }
                    f[i] = fv;
                    w[i] = wv;
                }
            });
            forest = f;
            wetland = w;
            int wooded = 0, land = 0;
            for (int i = 0; i < n * n; i++)
            {
                if (m_Surface[i] < m_Hydro[i] - 0.5f)
                {
                    land++;
                    if (f[i] > 0.3f) wooded++;
                }
            }
            Log($"vegetation: region {b.m_Name}, woods on {wooded / (float)Math.Max(1, land):P0} of the land, tree line {b.m_TreeLine:F0}-{b.m_TreeLineEnd:F0} m");
        }

        /// <summary>Two-pass chamfer distance (metres) in place: 0 at sources, float.MaxValue elsewhere.</summary>
        private static void Chamfer(float[] d, int n, float cell)
        {
            bool any = false;
            for (int i = 0; i < d.Length; i++)
            {
                if (d[i] == 0f) { any = true; break; }
            }
            if (!any) { return; }
            ChamferCore(d, n, cell, cell * kDiag);
        }

        /// <summary>
        /// Planting points for a region, as PlantTrees does for the base map's trees (jittered 9 m grid kept with
        /// density, clear of nets and water), plus the species: each palette entry is weighted by where the tree
        /// stands (low or near the tree line, in woods or out in the open, by fresh water, by the sea, in wet scrub)
        /// and by its own slow noise, so a wood is mostly a few kinds that change gradually.
        /// </summary>
        private void PlantBiomeTrees(Biome b, float[] forest, float[] wetland, float[] dFresh, float[] dSea, int target)
        {
            int n = kCtrlRes;
            float cellArea = kCtrlCell * kCtrlCell;
            float sea = m_Req.m_SeaLevel;
            double weight = 0;
            for (int i = 0; i < forest.Length; i++)
            {
                if (m_Surface[i] < m_Hydro[i] - 0.5f && m_Hydro[i] - sea > 1f)
                {
                    weight += Math.Max(Math.Max(forest[i], wetland[i]), b.m_Lone);
                }
            }
            if (weight <= 0 || target <= 0)
            {
                return;
            }
            float keepFactor = (float)Math.Min(1.0, target / (weight * cellArea / (kTreeSpacing * kTreeSpacing)));
            int steps = (int)(2f * kHalf / kTreeSpacing);
            var rng = new Rng(m_Req.m_Seed ^ kTreeRngSalt);
            var pick = new Rng(m_Req.m_Seed ^ kTreePickSalt);
            var clusters = new Noise(m_Req.m_Seed ^ kTreeSpeciesNoiseSalt);
            bool borderFade = !m_Req.Flag(Flags.NoBorderForestFade);
            Species[] pal = b.m_Palette;
            var w = new float[pal.Length];
            var counts = new int[pal.Length];
            float ripW = b.m_RiparianWidth;
            for (int gz = 0; gz < steps; gz++)
            {
                for (int gx = 0; gx < steps; gx++)
                {
                    float x = -kHalf + (gx + rng.NextFloat()) * kTreeSpacing;
                    float z = -kHalf + (gz + rng.NextFloat()) * kTreeSpacing;
                    float keepRoll = rng.NextFloat();
                    float age = rng.Range(kTreeAgeMin, kTreeAgeMax);
                    float rot = rng.Range(0f, kTwoPi);
                    int cx = Clamp((int)((x + kHalf) / kCtrlCell), 0, n - 1);
                    int cz = Clamp((int)((z + kHalf) / kCtrlCell), 0, n - 1);
                    int c = cz * n + cx;
                    if (IsTreeSiteBlocked(c) || (m_CkGrid != null && !float.IsNaN(CreekSurfaceAt(x, z, 6f))))
                    {
                        continue;
                    }
                    float a = m_Hydro[c] - sea;
                    float density = Math.Max(forest[c], wetland[c]);
                    if (density <= 0f)
                    {
                        density = a > 1f ? b.m_Lone : 0f;
                        if (borderFade && density > 0f)
                        {
                            float edge = kHalf - Math.Max(Math.Abs(x), Math.Abs(z));
                            if (edge < 260f)
                            {
                                density *= SmoothStep(10f, 260f, edge);
                            }
                        }
                    }
                    if (keepRoll >= density * keepFactor)
                    {
                        continue;
                    }

                    float high = SmoothStep(0.25f * b.m_TreeLine, b.m_TreeLineEnd, a);
                    float open = 1f - SmoothStep(0.02f, 0.25f, forest[c]);
                    float water = 1f - SmoothStep(0.35f * ripW, ripW, dFresh[c]);
                    float coast = 1f - SmoothStep(80f, 400f, dSea[c]);
                    float wet = wetland[c] > forest[c] ? Math.Min(1f, wetland[c] / Math.Max(0.05f, b.m_Wetland)) : 0f;
                    float sum = 0f;
                    int lastNonZero = 0;
                    for (int j = 0; j < pal.Length; j++)
                    {
                        Species s = pal[j];
                        float v = (s.m_Low + (s.m_High - s.m_Low) * high) * (1f - open) + s.m_Open * open
                                  + 2f * s.m_Water * water + 2f * s.m_Coast * coast + 3f * s.m_Wet * wet;
                        if (v > 0f)
                        {
                            float cl = Noise.Clamp01(0.5f + 0.9f * clusters.Fbm(x / kHalf * 2.2f + 17.3f * j, z / kHalf * 2.2f - 9.1f * j, 2));
                            v *= 0.3f + 1.4f * cl;
                            lastNonZero = j;
                        }
                        sum += v;
                        w[j] = sum;
                    }
                    if (sum <= 0f)
                    {
                        continue;
                    }
                    float roll = pick.NextFloat() * sum;
                    int k = 0;
                    while (k < lastNonZero && w[k] <= roll)
                    {
                        k++;
                    }
                    counts[k]++;
                    m_Out.m_TreeX.Add(x);
                    m_Out.m_TreeZ.Add(z);
                    m_Out.m_TreeSpecies.Add(0f);
                    m_Out.m_TreeKind.Add(k);
                    m_Out.m_TreeAge.Add(age);
                    m_Out.m_TreeRotation.Add(rot);
                }
            }
            var parts = new List<string>();
            for (int j = 0; j < pal.Length; j++)
            {
                if (counts[j] > 0)
                {
                    parts.Add($"{pal[j].m_Prefab} {counts[j] * 100f / m_Out.m_TreeX.Count:F0}%");
                }
            }
            Log($"trees: {m_Out.m_TreeX.Count} planting points for a target of {target} (woods thinned to {keepFactor:P0}); {string.Join(", ", parts)}");
        }
    }
}
