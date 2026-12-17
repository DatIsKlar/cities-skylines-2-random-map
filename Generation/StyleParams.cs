using System;
using System.Collections.Generic;
using System.Globalization;

namespace RandomMap.Generation
{
    /// <summary>
    /// The numbers behind one style, rolled from the seed. Positions in playable half-widths (the playable square is
    /// [-1, 1]), heights in metres.
    /// </summary>
    internal enum SeaMode
    {
        None,
        Coast,
        Island,
    }

    internal sealed class StyleParams
    {
        public MapStyle m_Style;

        /// <summary>Where the sea is; the styles set it, Surprise Me rolls it.</summary>
        public SeaMode m_Sea;

        /// <summary>Plain-language list of what went into the map, for the log and the options page.</summary>
        public string m_Recipe = string.Empty;

        public float m_WarpAmp = 0.3f;

        /// <summary>How far land above a nearby road is lowered towards it (0..1, see RoadTrend).</summary>
        public float m_TrendStrength = 0.7f;
        public float m_ContAmp = 0.45f;
        public float m_PlainsAmp = 30f;
        public float m_HillAmp = 70f;
        public float m_MtnAmp = 450f;
        public float m_MtnBias;
        public float m_MtnLo = 0.55f;
        public float m_MtnHi = 0.8f;

        /// <summary>
        /// Mountain ranges (MountainHeight): ground covered by range bodies (shifts the threshold; negative = more),
        /// where plateaus start (share of mountain height) and how common they are (plateau noise threshold; higher =
        /// rarer).
        /// </summary>
        public float m_MtnCover;
        public float m_PlateauLevel = 0.3f;
        public float m_PlateauRarity = 0.1f;

        public float m_StartX, m_StartZ, m_StartRadius;
        public float m_StartClearIn = 0.05f;
        public float m_StartClearOut = 0.3f;

        public float m_IslandX, m_IslandZ, m_IslandRadius;

        /// <summary>
        /// Archipelago: several islands instead of one (m_Sea stays Island: road by tunnel, no railway or power line).
        /// Per island: centre, radius (playable half-widths), aspect and rotation.
        /// </summary>
        public bool m_Archipelago;
        public float[] m_IsleX, m_IsleZ, m_IsleR, m_IsleAspect, m_IsleCos, m_IsleSin;
        public float m_AspectX = 1f, m_AspectZ = 1f, m_RotCos = 1f, m_RotSin;

        public float m_SeaDirX = 1f, m_SeaDirZ, m_CoastShift;

        /// <summary>The map has a river; where it runs is traced from the terrain (TerrainGenerator.TraceRiver).</summary>
        public bool m_River;
        /// <summary>Custom mix: 1 = the river rises on the map (from the hills), 0 = it flows through, -1 = the style decides.</summary>
        public int m_RiverSpring = -1;
        /// <summary>
        /// A river rising on the map: 1 = out of a lake (a hollow on its course, else one dug at its head), 0 = from a
        /// spring (a hollow just above still counts), -1 = by chance.
        /// </summary>
        public int m_RiverLakeHead = -1;
        /// <summary>A river flowing in ends in a big lake on the map: 1 = always, 0 = never, -1 = by chance (inland maps).</summary>
        public int m_RiverIntoLake = 0;
        public float m_RiverHalfWidth, m_ValleyWidth;

        public bool m_Bowls;
        public float m_BowlThreshold, m_BowlDepth;

        /// <summary>Basins become lakes only if this big (m^2) and deep (m); at most this many.</summary>
        public float m_MinLakeArea = 500000f;
        public float m_MinLakeDepth = 5f;
        public int m_MaxLakes = 8;

        public static StyleParams Create(GenRequest req, ref Rng rng, Biome biome = null)
        {
            var p = new StyleParams();
            p.m_Style = req.m_Style;
            float water = TerrainGenerator.Clamp(req.m_WaterAmount * (biome?.m_WaterScale ?? 1f), 0.25f, 3f);
            const float kHalf = GenRequest.kPlayableHalf;

            // Core the terrain is shaped around: the base map's starting tiles, or a random spot in the middle 80 %
            // when the tiles are chosen after generation.
            if (req.m_ChooseStart)
            {
                var cr = new Rng(req.m_Seed ^ 0x57A27);
                p.m_StartX = cr.Range(-0.4f, 0.4f);
                p.m_StartZ = cr.Range(-0.4f, 0.4f);
                p.m_StartRadius = (float)Math.Round(Math.Sqrt(Math.Max(1, req.m_StartTileCount))) / (float)TerrainGenerator.kMapTiles;
            }
            else if (req.m_StartAreas.Count > 0)
            {
                float sx = 0f, sz = 0f;
                int count = 0;
                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                foreach (float[] poly in req.m_StartAreas)
                {
                    if ((poly.Length & 1) != 0) throw new ArgumentException("A start-area polygon needs an even number of values (x z pairs).");
                    for (int i = 0; i < poly.Length; i += 2)
                    {
                        sx += poly[i];
                        sz += poly[i + 1];
                        count++;
                        minX = Math.Min(minX, poly[i]);
                        maxX = Math.Max(maxX, poly[i]);
                        minZ = Math.Min(minZ, poly[i + 1]);
                        maxZ = Math.Max(maxZ, poly[i + 1]);
                    }
                }
                if (count > 0)
                {
                    p.m_StartX = sx / count / kHalf;
                    p.m_StartZ = sz / count / kHalf;
                    p.m_StartRadius = 0.5f * Math.Max(maxX - minX, maxZ - minZ) / kHalf;
                }
                else
                {
                    p.m_StartRadius = 0.13f;
                }
            }
            else
            {
                p.m_StartRadius = 0.13f;
            }

            // Dominant direction of the roads and tracks (doubled angles, so opposite directions add up).
            float dirC = 0f, dirS = 0f, wx = 0f, wz = 0f, wn = 0f;
            foreach (Constraint c in req.m_Constraints)
            {
                float dx = c.m_X1 - c.m_X0;
                float dz = c.m_Z1 - c.m_Z0;
                float len = (float)Math.Sqrt(dx * dx + dz * dz);
                if (c.m_Kind == ConstraintKind.Water)
                {
                    wx += (c.m_X0 + c.m_X1) * 0.5f * len;
                    wz += (c.m_Z0 + c.m_Z1) * 0.5f * len;
                    wn += len;
                }
                else if (len > 1f)
                {
                    double a = 2.0 * Math.Atan2(dz, dx);
                    dirC += (float)Math.Cos(a) * len;
                    dirS += (float)Math.Sin(a) * len;
                }
            }
            bool hasRoadDir = dirC * dirC + dirS * dirS > 1f;
            float roadAngle = hasRoadDir ? 0.5f * (float)Math.Atan2(dirS, dirC) : rng.Range(0f, (float)Math.PI);
            bool hasShipSide = wn > 1f;

            var ctx = new Context { m_Water = water, m_LakeWater = TerrainGenerator.Clamp(req.m_WaterAmount, 0.25f, 3f), m_RoadAngle = roadAngle, m_HasShipSide = hasShipSide, m_ShipX = wn > 0f ? wx / wn : 0f, m_ShipZ = wn > 0f ? wz / wn : 0f, m_ChooseStart = req.m_ChooseStart };
            switch (p.m_Style)
            {
                case MapStyle.Archipelago:
                    p.SetupArchipelago(ref rng, ctx);
                    p.m_Recipe = "archipelago";
                    p.ApplyPresetRiver(req.m_River, randomChance: 0f, narrowValley: false, ctx, req.m_Seed);
                    break;
                case MapStyle.Island:
                    p.SetupIsland(ref rng, ctx);
                    p.m_Recipe = "island";
                    p.ApplyPresetRiver(req.m_River, randomChance: 0.25f, narrowValley: false, ctx, req.m_Seed);
                    break;
                case MapStyle.Coast:
                    p.SetupCoast(ref rng, ctx);
                    p.m_Recipe = "coast";
                    p.ApplyPresetRiver(req.m_River, randomChance: 0.45f, narrowValley: false, ctx, req.m_Seed);
                    break;
                case MapStyle.RiverValley:
                    if (req.m_River != RiverChoice.None)
                    {
                        p.SetupRiver(ref rng, ctx);
                        p.ApplyRiverKinds(req.m_River);
                    }
                    p.m_PlainsAmp = 25f;
                    p.m_MtnAmp = rng.Range(300f, 700f);
                    p.m_MtnBias = 0.05f;
                    p.m_Recipe = req.m_River == RiverChoice.None ? "valley (no river)" : "river valley";
                    break;
                case MapStyle.Mountains:
                {
                    p.SetupHighMountains(ref rng, ctx);
                    p.m_Recipe = "mountains";
                    p.ApplyPresetRiver(req.m_River, randomChance: 0.5f, narrowValley: true, ctx, req.m_Seed);
                    break;
                }
                case MapStyle.Lakes:
                    p.SetupLakes(ref rng, ctx);
                    p.m_Recipe = "lakes";
                    p.ApplyPresetRiver(req.m_River, randomChance: 0.35f, narrowValley: false, ctx, req.m_Seed);
                    break;
                default:
                {
                    // Custom mix, or Surprise Me (all parts random, except explicit River choice is always honoured).
                    bool custom = req.m_Style == MapStyle.Custom;
                    SeaChoice sea = custom ? req.m_Sea : SeaChoice.Random;
                    LandChoice land = custom ? req.m_Land : LandChoice.Random;
                    RiverChoice river = req.m_River;
                    LakeChoice lakes = custom ? req.m_Lakes : LakeChoice.Random;
                    Biomes.BiasMix(biome, req.m_Seed, ref sea, ref land, ref river, ref lakes);
                    p.SetupMix(ref rng, ctx, sea, land, river, lakes, !req.Flag(Flags.NoMixOwnStreams), req.m_Seed);
                    break;
                }
            }

            p.m_WarpAmp = rng.Range(0.22f, 0.38f);

            // Fjords are mountainous coastal landscapes even when paired with Coast or Island (Archipelago already
            // gets rugged skerries + 56 m fjord cliffs; respect explicit Flat/Gentle Custom choices). Zero RNG draws.
            if (biome?.m_Region == RegionChoice.Fjords
                && p.m_Sea != SeaMode.None
                && !p.m_Archipelago
                && !(p.m_Style == MapStyle.Custom && (req.m_Land == LandChoice.Flat || req.m_Land == LandChoice.Gentle)))
            {
                p.m_HillAmp = Math.Max(p.m_HillAmp, 105f);
                p.m_MtnAmp = Math.Min(1050f, Math.Max(p.m_MtnAmp * 1.35f, 780f));
                p.m_MtnBias = Math.Max(p.m_MtnBias + 0.14f, 0.18f);
                p.m_MtnLo = Math.Min(p.m_MtnLo, 0.42f);
                p.m_MtnHi = Math.Min(p.m_MtnHi, 0.72f);
                p.m_MtnCover = Math.Min(p.m_MtnCover, -0.14f);
            }

            // The region's lakes: glacial land (boreal, subarctic, fjords) is full of them, deserts have few. Scales
            // every lake setting but None; no random draw, so nothing else on the map moves.
            float ls = biome?.m_LakeScale ?? 1f;
            if (ls != 1f && p.m_MaxLakes > 0)
            {
                p.m_MaxLakes = Math.Clamp((int)Math.Round(p.m_MaxLakes * ls), 1, Math.Max(60, p.m_MaxLakes));
                p.m_MinLakeArea /= ls;
                if (p.m_Bowls)
                {
                    p.m_BowlThreshold += TerrainGenerator.Clamp(0.08f * (1f - ls), -0.05f, 0.06f);
                }
            }
            return p;
        }

        private struct Context
        {
            public float m_Water;
            /// <summary>The water amount without the region's water scale: the lake settings get the region's LakeScale
            /// afterwards, so scaling them by the water scale as well counted a dry region's dryness twice.</summary>
            public float m_LakeWater;
            public float m_RoadAngle;
            public bool m_HasShipSide;
            public float m_ShipX, m_ShipZ;
            /// <summary>The starting tiles are chosen after generation (the core is free to move).</summary>
            public bool m_ChooseStart;
        }

        /// <summary>
        /// A group of islands: a main island round the core, big enough for the starting tiles, and 4-6 smaller ones
        /// next to it or each other. Shore gaps of ~130-500 m (plus coastline noise), so the channels are shallow and
        /// can be bridged. Open sea all round inside the map edge, deep enough for ships.
        /// </summary>
        private void SetupArchipelago(ref Rng rng, Context ctx)
        {
            m_Sea = SeaMode.Island;
            m_Archipelago = true;
            m_ContAmp = 0.2f;
            float scale = 1f / (float)Math.Sqrt(ctx.m_Water);
            var x = new List<float>();
            var z = new List<float>();
            var r = new List<float>();
            var asp = new List<float>();
            var rot = new List<float>();
            // Near the middle, unless the base map's starting tiles are kept: then on them.
            float lim = ctx.m_ChooseStart ? 0.2f : 0.6f;
            float mainX = Math.Max(-lim, Math.Min(lim, m_StartX));
            float mainZ = Math.Max(-lim, Math.Min(lim, m_StartZ));
            x.Add(mainX);
            z.Add(mainZ);
            r.Add(rng.Range(0.34f, 0.42f) * scale);
            asp.Add(rng.Range(0.75f, 1.3f));
            rot.Add(rng.Range(0f, (float)Math.PI));
            m_StartX = mainX;
            m_StartZ = mainZ;
            m_IslandX = mainX;
            m_IslandZ = mainZ;
            m_IslandRadius = r[0];
            int want = 1 + 4 + rng.Next(3);
            for (int tries = 0; tries < 400 && x.Count < want; tries++)
            {
                int parent = rng.NextFloat() < 0.5f ? 0 : rng.Next(x.Count);
                float ang = rng.Range(0f, 2f * (float)Math.PI);
                float ri = rng.Range(0.13f, 0.25f) * scale;
                float ai = rng.Range(0.75f, 1.3f);
                float roti = rng.Range(0f, (float)Math.PI);
                // 130-500 m between shores before the coastline noise (about +-180 m) is added.
                float gap = rng.Range(0.018f, 0.07f);
                // Islands are ellipses: measure the gap between their real shores along the line joining them (the mean
                // radius left wide channels off an oval's narrow side).
                float d = ShoreRadius(r[parent], asp[parent], rot[parent], ang) + ShoreRadius(ri, ai, roti, ang + (float)Math.PI) + gap;
                float cx = x[parent] + (float)Math.Cos(ang) * d, cz = z[parent] + (float)Math.Sin(ang) * d;
                if (Math.Max(Math.Abs(cx), Math.Abs(cz)) + ri * Math.Max(ai, 1f / ai) > 0.76f)
                {
                    // Island edge past 76 % of the half-width: too close to the map border, try again.
                    continue;
                }
                bool clear = true;
                for (int j = 0; j < x.Count && clear; j++)
                {
                    if (j == parent)
                    {
                        continue;
                    }
                    float dx = cx - x[j], dz = cz - z[j];
                    float aj = (float)Math.Atan2(dz, dx);
                    // 0.03 = about 210 m of open water kept between neighbouring shores.
                    clear = (float)Math.Sqrt(dx * dx + dz * dz) >= ShoreRadius(ri, ai, roti, aj + (float)Math.PI) + ShoreRadius(r[j], asp[j], rot[j], aj) + 0.03f;
                }
                if (!clear)
                {
                    continue;
                }
                x.Add(cx);
                z.Add(cz);
                r.Add(ri);
                asp.Add(ai);
                rot.Add(roti);
            }
            int n = x.Count;
            m_IsleX = x.ToArray();
            m_IsleZ = z.ToArray();
            m_IsleR = r.ToArray();
            m_IsleAspect = asp.ToArray();
            m_IsleCos = new float[n];
            m_IsleSin = new float[n];
            for (int i = 0; i < n; i++)
            {
                m_IsleCos[i] = (float)Math.Cos(rot[i]);
                m_IsleSin[i] = (float)Math.Sin(rot[i]);
            }
            m_MtnAmp = rng.Range(200f, 500f);
            m_MtnBias = rng.Range(-0.1f, 0.1f);
            m_MtnLo = 0.5f;
            m_MtnHi = 0.85f;
            m_MaxLakes = 3;
        }

        /// <summary>
        /// Distance from an island's centre to its shore in direction ang, for the ellipse Shape draws (radius r,
        /// stretched by aspect along its rotated x axis, squeezed along z).
        /// </summary>
        private static float ShoreRadius(float r, float aspect, float rotation, float ang)
        {
            float t = ang - rotation;
            float c = (float)Math.Cos(t) / aspect, s = (float)Math.Sin(t) * aspect;
            return r / (float)Math.Sqrt(c * c + s * s);
        }

        private void SetupIsland(ref Rng rng, Context ctx)
        {
            m_Sea = SeaMode.Island;
            m_ContAmp = 0.4f;
            m_IslandRadius = rng.Range(0.62f, 0.88f) / (float)Math.Sqrt(ctx.m_Water);
            m_IslandRadius = Math.Max(m_IslandRadius, m_StartRadius + 0.3f);
            m_IslandX = m_StartX + rng.Range(-0.12f, 0.12f);
            m_IslandZ = m_StartZ + rng.Range(-0.12f, 0.12f);
            m_AspectX = rng.Range(0.8f, 1.25f);
            m_AspectZ = 1f / m_AspectX;
            float rot = rng.Range(0f, (float)Math.PI);
            m_RotCos = (float)Math.Cos(rot);
            m_RotSin = (float)Math.Sin(rot);
            m_HillAmp = 80f;
            m_MtnAmp = rng.Range(250f, 650f);
            m_MtnBias = rng.Range(-0.1f, 0.1f);
            m_MtnLo = 0.5f;
            m_MtnHi = 0.85f;
            m_MaxLakes = 5;
        }

        private void SetupCoast(ref Rng rng, Context ctx)
        {
            m_Sea = SeaMode.Coast;
            float ang;
            if (ctx.m_HasShipSide)
            {
                ang = (float)Math.Atan2(ctx.m_ShipZ, ctx.m_ShipX) + rng.Range(-0.3f, 0.3f);
            }
            else
            {
                ang = rng.Range(0f, 2f * (float)Math.PI);
            }
            m_SeaDirX = (float)Math.Cos(ang);
            m_SeaDirZ = (float)Math.Sin(ang);
            float startS = m_StartX * m_SeaDirX + m_StartZ * m_SeaDirZ;
            float shift = rng.Range(0f, 0.45f) - (ctx.m_Water - 1f) * 0.3f;
            m_CoastShift = Math.Max(Math.Min(shift, 0.9f), startS + m_StartRadius + 0.15f);
            m_MtnAmp = rng.Range(300f, 800f);
            m_MtnBias = rng.Range(-0.05f, 0.1f);
        }

        /// <summary>The river only: callers set the relief around it.</summary>
        private void SetupRiver(ref Rng rng, Context ctx)
        {
            m_River = true;
            // Draws that used to place the river's axis, kept so the rest of a seed stays the same.
            rng.Range(-0.2f, 0.2f);
            rng.NextFloat();
            rng.Range(0.6f, 1.1f);
            m_RiverHalfWidth = rng.Range(55f, 110f) * (float)Math.Sqrt(ctx.m_Water);
            m_ValleyWidth = rng.Range(0.25f, 0.45f);
            rng.Range(0.06f, 0.14f);
        }

        private void ApplyRiverKinds(RiverChoice riverChoice)
        {
            m_RiverSpring = riverChoice == RiverChoice.FromTheHills || riverChoice == RiverChoice.FromALake ? 1
                : riverChoice == RiverChoice.FlowingThrough || riverChoice == RiverChoice.IntoALake ? 0 : -1;
            m_RiverLakeHead = riverChoice == RiverChoice.FromALake ? 1 : riverChoice == RiverChoice.FromTheHills ? 0 : -1;
            m_RiverIntoLake = riverChoice == RiverChoice.IntoALake ? 1 : riverChoice == RiverChoice.Random && m_Sea == SeaMode.None ? -1 : 0;
        }

        /// <summary>
        /// Honours an explicit River dropdown choice on non-Custom presets (Coast, Island, Lakes, Mountains, Archipelago),
        /// or rolls a river at randomChance on its own RNG stream (leaving the base land identical per seed).
        /// </summary>
        private void ApplyPresetRiver(RiverChoice riverChoice, float randomChance, bool narrowValley, Context ctx, int seed)
        {
            if (riverChoice == RiverChoice.None)
            {
                return;
            }
            var rr = new Rng(seed ^ 0x2A11E5);
            bool want = riverChoice != RiverChoice.Random || rr.NextFloat() < randomChance;
            if (!want)
            {
                return;
            }
            SetupRiver(ref rr, ctx);
            if (narrowValley)
            {
                m_ValleyWidth = rr.Range(0.08f, 0.13f);
            }
            ApplyRiverKinds(riverChoice);
            string tag = riverChoice == RiverChoice.FromALake ? "river from a lake"
                : riverChoice == RiverChoice.IntoALake ? "river into a lake"
                : riverChoice == RiverChoice.FromTheHills ? "river from the hills"
                : riverChoice == RiverChoice.FlowingThrough ? "river flowing through"
                : "river";
            m_Recipe = m_Recipe + " + " + tag;
        }

        private void SetupHighMountains(ref Rng rng, Context ctx)
        {
            m_PlainsAmp = 40f;
            m_HillAmp = 110f;
            m_MtnAmp = rng.Range(800f, 1250f);
            m_MtnBias = rng.Range(0.15f, 0.3f);
            // A mountain map is mostly mountains: ranges cover more ground, plateaus are rarer and higher, and the
            // basin round the core is smaller.
            m_MtnLo = 0.4f;
            m_MtnHi = 0.7f;
            m_MtnCover = -0.18f;
            m_PlateauLevel = 0.5f;
            m_PlateauRarity = 0.25f;
            // Keep the peaks: roads still get valleys, mountains stay tall further out.
            m_TrendStrength = 0.55f;
            m_MinLakeArea = 250000f;
            m_MinLakeDepth = 6f;
            m_MaxLakes = (int)(12 * ctx.m_LakeWater);
        }

        private void SetupLakes(ref Rng rng, Context ctx)
        {
            SetManyLakeBowls(ref rng, ctx);
            m_HillAmp = 55f;
            m_MtnAmp = rng.Range(100f, 300f);
            m_MtnBias = -0.15f;
        }

        /// <summary>The bowl and lake-size settings shared by the Lakes style and the mix's "many lakes" (jitter, then depth).</summary>
        private void SetManyLakeBowls(ref Rng rng, Context ctx)
        {
            m_Bowls = true;
            m_BowlThreshold = 0.32f - (ctx.m_LakeWater - 1f) * 0.12f + rng.Range(-0.04f, 0.04f);
            m_BowlDepth = rng.Range(90f, 140f);
            m_MinLakeArea = 100000f;
            m_MinLakeDepth = 2.5f;
            m_MaxLakes = 50;
        }

        /// <summary>
        /// Surprise Me and the generator panel's custom mix: sea, land, river and lakes, each chosen or rolled
        /// (Random). Each part has its own random stream (ownStreams), so a part left random rolls the same numbers for
        /// a seed whatever the others are (what a roll means can still depend on another part: a river is rarer on an
        /// island). With flag no-mix-own-streams all parts share the map's stream and use different counts of numbers,
        /// so changing one part re-rolls those after it.
        /// </summary>
        private void SetupMix(ref Rng rng, Context ctx, SeaChoice seaChoice, LandChoice landChoice, RiverChoice riverChoice, LakeChoice lakeChoice,
            bool ownStreams, int seed)
        {
            var seaOwn = new Rng(seed ^ 0x5EA5A17);
            var landOwn = new Rng(seed ^ 0x1A4D5A1);
            var riverOwn = new Rng(seed ^ 0x21BE55A);
            var lakeOwn = new Rng(seed ^ 0x3A8E5A7);
            ref Rng seaRng = ref (ownStreams ? ref seaOwn : ref rng);
            ref Rng landRng = ref (ownStreams ? ref landOwn : ref rng);
            ref Rng riverRng = ref (ownStreams ? ref riverOwn : ref rng);
            ref Rng lakeRng = ref (ownStreams ? ref lakeOwn : ref rng);
            var parts = new List<string>();
            float seaRoll = seaRng.NextFloat();
            SeaChoice sea = seaChoice != SeaChoice.Random ? seaChoice
                : seaRoll < 0.4f ? SeaChoice.Coast : seaRoll < 0.52f ? SeaChoice.Island : seaRoll < 0.6f ? SeaChoice.Archipelago : SeaChoice.None;
            switch (sea)
            {
                case SeaChoice.Coast:
                    SetupCoast(ref seaRng, ctx);
                    parts.Add("coast");
                    break;
                case SeaChoice.Island:
                    SetupIsland(ref seaRng, ctx);
                    parts.Add("island");
                    break;
                case SeaChoice.Archipelago:
                    SetupArchipelago(ref seaRng, ctx);
                    parts.Add("archipelago");
                    break;
                default:
                    m_Sea = SeaMode.None;
                    parts.Add("inland");
                    break;
            }

            // Relief: flat or low rolling land, hills, or high mountains.
            float reliefRoll = landRng.NextFloat();
            // A river from the hills needs hills: with the land left to chance it is hilly or mountainous.
            LandChoice land = landChoice != LandChoice.Random ? landChoice
                : riverChoice == RiverChoice.FromTheHills ? (reliefRoll < 0.6f ? LandChoice.Hilly : LandChoice.Mountainous)
                : reliefRoll < 0.3f ? LandChoice.Gentle : reliefRoll < 0.7f ? LandChoice.Hilly : LandChoice.Mountainous;
            switch (land)
            {
                case LandChoice.Flat:
                    m_PlainsAmp = landRng.Range(6f, 14f);
                    m_HillAmp = landRng.Range(10f, 25f);
                    m_MtnAmp = landRng.Range(30f, 80f);
                    m_MtnBias = -0.3f;
                    parts.Add("flat");
                    break;
                case LandChoice.Gentle:
                    m_PlainsAmp = landRng.Range(15f, 35f);
                    m_HillAmp = landRng.Range(35f, 70f);
                    m_MtnAmp = landRng.Range(80f, 250f);
                    m_MtnBias = landRng.Range(-0.2f, -0.05f);
                    parts.Add("gentle");
                    break;
                case LandChoice.Hilly:
                    m_PlainsAmp = landRng.Range(20f, 40f);
                    m_HillAmp = landRng.Range(60f, 110f);
                    m_MtnAmp = landRng.Range(300f, 750f);
                    m_MtnBias = landRng.Range(-0.05f, 0.12f);
                    parts.Add("hilly");
                    break;
                default:
                {
                    // High mountains replace the land style's lake settings (fewer, deeper lakes). Islands keep
                    // theirs entirely: a small island needs its lakes, whatever the relief.
                    int keepLakes = m_MaxLakes;
                    float keepMinArea = m_MinLakeArea, keepMinDepth = m_MinLakeDepth;
                    SetupHighMountains(ref landRng, ctx);
                    if (m_Sea == SeaMode.Island)
                    {
                        m_MaxLakes = keepLakes;
                        m_MinLakeArea = keepMinArea;
                        m_MinLakeDepth = keepMinDepth;
                    }
                    parts.Add("mountainous");
                    break;
                }
            }

            float riverRoll = riverRng.NextFloat();
            bool river = riverChoice == RiverChoice.FlowingThrough || riverChoice == RiverChoice.FromTheHills || riverChoice == RiverChoice.FromALake
                || riverChoice == RiverChoice.IntoALake
                || riverChoice == RiverChoice.Random && riverRoll < (m_Archipelago ? 0f : m_Sea == SeaMode.Island ? 0.2f : 0.4f);
            if (river)
            {
                SetupRiver(ref riverRng, ctx);
                if (land == LandChoice.Mountainous)
                {
                    // A valley through the ranges, as on the Mountains style.
                    m_ValleyWidth = riverRng.Range(0.08f, 0.13f);
                }
                m_RiverSpring = riverChoice == RiverChoice.FromTheHills || riverChoice == RiverChoice.FromALake ? 1
                    : riverChoice == RiverChoice.FlowingThrough || riverChoice == RiverChoice.IntoALake ? 0 : -1;
                m_RiverLakeHead = riverChoice == RiverChoice.FromALake ? 1 : riverChoice == RiverChoice.FromTheHills ? 0 : -1;
                // Into a lake: when asked for (always), or on a third of inland maps whose river kind is left to
                // chance (-1 rolls later, seeded). Explicit kinds stay deterministic: a river "flowing through"
                // must not stop in a lake, and a spring river cannot (it has no inflow end).
                m_RiverIntoLake = riverChoice == RiverChoice.IntoALake ? 1 : riverChoice == RiverChoice.Random && m_Sea == SeaMode.None ? -1 : 0;
                parts.Add(riverChoice == RiverChoice.FromALake ? "river from a lake" : riverChoice == RiverChoice.IntoALake ? "river into a lake"
                    : m_RiverSpring == 1 ? "river from the hills" : m_RiverSpring == 0 ? "river flowing through" : "river");
            }

            float lakeRoll = lakeRng.NextFloat();
            // Left to chance: 35 % designed bowls (Few, a little drier than the Lakes style), 15 % Many, the rest
            // keep the land style's own natural lakes (Random: no bowls, hollow lakes as normal). Many is rolled only
            // on maps without a river: bowls touching a river become river-fed lakes at any size (by design), and
            // with Many that crowds the channel (river-spills) and displaces an into-a-lake plan — the known
            // flat-coast spill pattern. An explicit "many lakes" choice is still honoured with a river.
            LakeChoice lakes = lakeChoice != LakeChoice.Random ? lakeChoice
                : lakeRoll < 0.35f ? LakeChoice.Few
                : lakeRoll < 0.50f && !river ? LakeChoice.Many : LakeChoice.Random;
            if (lakes == LakeChoice.Few)
            {
                m_Bowls = true;
                // A little drier than the Lakes style, so lakes add to the map rather than make it.
                m_BowlThreshold = 0.38f - (ctx.m_LakeWater - 1f) * 0.12f + lakeRng.Range(-0.04f, 0.04f);
                m_BowlDepth = lakeRng.Range(80f, 130f);
                m_MinLakeArea = 150000f;
                m_MinLakeDepth = 3f;
                m_MaxLakes = 35;
                parts.Add("lakes");
            }
            else if (lakes == LakeChoice.Many)
            {
                SetManyLakeBowls(ref lakeRng, ctx);
                parts.Add("many lakes");
            }
            else if (lakes == LakeChoice.None)
            {
                m_MaxLakes = 0;
                parts.Add("no lakes");
            }
            m_Recipe = string.Join(" + ", parts);
        }

        public string Describe()
        {
            var ci = CultureInfo.InvariantCulture;
            string s = string.Format(ci, "start ({0:F2},{1:F2}) r {2:F2}; relief plains {3:F0} hills {4:F0} mountains {5:F0} bias {6:F2}",
                m_StartX, m_StartZ, m_StartRadius, m_PlainsAmp, m_HillAmp, m_MtnAmp, m_MtnBias);
            s = m_Recipe + "; " + s;
            if (m_Archipelago)
            {
                s += string.Format(ci, "; {0} islands, main at ({1:F2},{2:F2}) radius {3:F2}", m_IsleX.Length, m_IslandX, m_IslandZ, m_IslandRadius);
            }
            else if (m_Sea == SeaMode.Island)
            {
                s += string.Format(ci, "; island at ({0:F2},{1:F2}) radius {2:F2}", m_IslandX, m_IslandZ, m_IslandRadius);
            }
            else if (m_Sea == SeaMode.Coast)
            {
                s += string.Format(ci, "; sea towards ({0:F2},{1:F2}) shift {2:F2}", m_SeaDirX, m_SeaDirZ, m_CoastShift);
            }
            if (m_River)
            {
                s += string.Format(ci, "; river up to {0:F0} m half-width, valley {1:F2}", m_RiverHalfWidth, m_ValleyWidth);
            }
            if (m_Bowls)
            {
                s += string.Format(ci, "; lake bowls above {0:F2}, depth {1:F0}", m_BowlThreshold, m_BowlDepth);
            }
            return s;
        }
    }
}
