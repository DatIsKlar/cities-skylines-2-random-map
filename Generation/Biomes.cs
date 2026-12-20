using System.Collections.Generic;

namespace RandomMap.Generation
{
    /// <summary>
    /// Region of the world the map is modelled on: the game's climate, the tree species and how they grow, and which
    /// sea / land / river / lakes a region tends to have (only for parts left on Random). BaseMap keeps the base map's
    /// climate and trees, as before regions existed.
    /// </summary>
    public enum RegionChoice
    {
        BaseMap = 0,
        Random = 1,
        Boreal = 2,
        Subarctic = 3,
        Fjords = 4,
        Alpine = 5,
        Highlands = 6,
        Continental = 7,
        Mediterranean = 8,
        Subtropical = 9,
        Tropical = 10,
        Australian = 11,
        Desert = 12,
        Prairie = 13,
        DryHills = 14,
    }

    /// <summary>
    /// One species in a region's palette and where it grows. Weights are relative within the palette:
    /// Low/High = in woods on low ground / near the tree line (blended by height), Water = beside rivers and lakes,
    /// Coast = near the sea, Open = lone trees out in open land, Wet = scrub on flat ground by fresh water.
    /// </summary>
    public sealed class Species
    {
        public string m_Prefab;
        public float m_Low, m_High, m_Water, m_Coast, m_Open, m_Wet;

        public Species(string prefab, float low, float high, float water = 0f, float coast = 0f, float open = 0f, float wet = 0f)
        {
            m_Prefab = prefab;
            m_Low = low;
            m_High = high;
            m_Water = water;
            m_Coast = coast;
            m_Open = open;
            m_Wet = wet;
        }
    }

    /// <summary>A region's vegetation and climate. Heights are metres above sea level.</summary>
    public sealed class Biome
    {
        public RegionChoice m_Region;
        public string m_Name;
        /// <summary>The game's ClimatePrefab to switch to.</summary>
        public string m_Climate;
        /// <summary>The game's terrain texture set (grass, dirt, rock, rock colours) for the ground.</summary>
        public string m_Ground = "DefaultTerrainRenderSettings";
        /// <summary>Farmland and groundwater amounts against the base map's (cold and dry regions have less).</summary>
        public float m_Fertile = 1f, m_Aquifer = 1f;
        /// <summary>How much farmland and groundwater keep to river and lake plains (0 anywhere low, 1 only there).</summary>
        public float m_RiverFed = 0.25f;
        /// <summary>Added to the rock map: + old shield (boreal, fjords), - deep sediment (prairie).</summary>
        public float m_Rock;
        /// <summary>Share of the shore that is cliffs and marsh (-1: the default quarter and sixth).</summary>
        public float m_Cliffs = -1f, m_Marsh = -1f;
        /// <summary>Gully erosion against the default: sharper in dry land (badlands), softer under boreal cover.</summary>
        public float m_ErosionScale = 1f;
        /// <summary>Lakes against the default: how many, how small a lake still counts, how easily hollows form.</summary>
        public float m_LakeScale = 1f;
        /// <summary>Ore and oil against what the rock gives: shield country, desert and prairie basins.</summary>
        public float m_OreBias = 1f, m_OilBias = 1f;
        /// <summary>Southern hemisphere: shaded slopes face south, not north.</summary>
        public bool m_South;
        /// <summary>How much land is wooded, 0 (bare) .. 1 (nearly all); 0.5 is the old default.</summary>
        public float m_Cover;
        /// <summary>Woods thin out from TreeLine to TreeLineEnd above the sea.</summary>
        public float m_TreeLine, m_TreeLineEnd;
        /// <summary>Woods along rivers and lakes, 0..1 (where dry land is open, this is most of the trees).</summary>
        public float m_Riparian;
        /// <summary>Width of the riverside woods, metres from the water.</summary>
        public float m_RiparianWidth = 120f;
        /// <summary>0..1: how strongly woods keep to shaded slopes (dry climates) .</summary>
        public float m_Shade;
        /// <summary>Highest density inside a wood (1 = closed forest; dry regions have open woodland).</summary>
        public float m_WoodsMax = 1f;
        /// <summary>Scattered trees around each wood, fading out with the forest noise (a mosaic, not hard edges).</summary>
        public float m_Fringe = 0.05f;
        /// <summary>Density of lone trees in open land (old fixed value 0.004).</summary>
        public float m_Lone = 0.004f;
        /// <summary>Scrub on flat wet ground by fresh water, 0..1.</summary>
        public float m_Wetland = 0.3f;
        /// <summary>Tree count against the base map's (desert and prairie have far fewer trees).</summary>
        public float m_TreeScale = 1f;
        /// <summary>Multiplies the water slider (drier regions have fewer and smaller lakes).</summary>
        public float m_WaterScale = 1f;
        public Species[] m_Palette;

        /// <summary>Terrain tendencies for parts left on Random: weights per choice (index = enum value; 0 = Random unused).</summary>
        public float[] m_Sea, m_Land, m_River, m_Lakes;
    }

    public static class Biomes
    {
        // Climate prefabs of the base game (logged from the game, 1.7.0f1).
        private static readonly Dictionary<RegionChoice, Biome> s_All = Build();

        public static readonly RegionChoice[] kRolled =
        {
            RegionChoice.Boreal, RegionChoice.Subarctic, RegionChoice.Fjords, RegionChoice.Alpine, RegionChoice.Highlands,
            RegionChoice.Continental, RegionChoice.Mediterranean, RegionChoice.Subtropical, RegionChoice.Tropical,
            RegionChoice.Australian, RegionChoice.Desert, RegionChoice.Prairie, RegionChoice.DryHills,
        };

        /// <summary>The region's biome, null for BaseMap (Random must be resolved first).</summary>
        public static Biome Get(RegionChoice r) => s_All.TryGetValue(r, out Biome b) ? b : null;

        /// <summary>Random -> one region per seed (own stream, so the rest of the map is unchanged by it).</summary>
        public static RegionChoice Resolve(RegionChoice r, int seed)
        {
            if (r != RegionChoice.Random)
            {
                return r;
            }
            var rng = new Rng(seed ^ 0x2E610);
            return kRolled[rng.Next(kRolled.Length)];
        }

        public static string DisplayName(RegionChoice r)
        {
            switch (r)
            {
                case RegionChoice.BaseMap: return "Base map's own";
                case RegionChoice.Random: return "Random region";
                default: return Get(r)?.m_Name ?? r.ToString();
            }
        }

        /// <summary>
        /// Parts left on Random are chosen by the region's tendencies (own stream from the seed). Parts the player set
        /// stay. Without a region nothing changes.
        /// </summary>
        public static void BiasMix(Biome b, int seed, ref SeaChoice sea, ref LandChoice land, ref RiverChoice river, ref LakeChoice lakes)
        {
            if (b == null)
            {
                return;
            }
            var rng = new Rng(seed ^ 0x61A5);
            float r0 = rng.NextFloat(), r1 = rng.NextFloat(), r2 = rng.NextFloat(), r3 = rng.NextFloat();
            if (sea == SeaChoice.Random && b.m_Sea != null) sea = (SeaChoice)Pick(b.m_Sea, r0);
            if (land == LandChoice.Random && b.m_Land != null) land = (LandChoice)Pick(b.m_Land, r1);
            if (river == RiverChoice.Random && b.m_River != null) river = (RiverChoice)Pick(b.m_River, r2);
            if (lakes == LakeChoice.Random && b.m_Lakes != null) lakes = (LakeChoice)Pick(b.m_Lakes, r3);
        }

        private static int Pick(float[] w, float roll)
        {
            float sum = 0f;
            foreach (float v in w) sum += v;
            if (sum <= 0f)
            {
                return 0;
            }
            float t = roll * sum, acc = 0f;
            int lastNonZero = 0;
            for (int i = 0; i < w.Length; i++)
            {
                if (w[i] > 0f)
                {
                    lastNonZero = i;
                }
                acc += w[i];
                if (t < acc && w[i] > 0f)
                {
                    return i;
                }
            }
            return lastNonZero;
        }

        // Weights by enum value. SeaChoice: Random, None, Coast, Island, Archipelago.
        private static float[] Sea(float none, float coast, float island, float archipelago) => new[] { 0f, none, coast, island, archipelago };
        // LandChoice: Random, Flat, Gentle, Hilly, Mountainous.
        private static float[] Land(float flat, float gentle, float hilly, float mountainous) => new[] { 0f, flat, gentle, hilly, mountainous };
        // RiverChoice: Random (leave to the style's own roll), None, FlowingThrough, FromTheHills, FromALake, IntoALake.
        private static float[] River(float random, float none, float through, float hills, float lake, float intoLake) => new[] { random, none, through, hills, lake, intoLake };
        // LakeChoice: Random (style's own roll), None, Few, Many.
        private static float[] Lakes(float random, float none, float few, float many) => new[] { random, none, few, many };

        private static Dictionary<RegionChoice, Biome> Build()
        {
            var d = new Dictionary<RegionChoice, Biome>();
            void Add(Biome b) => d[b.m_Region] = b;

            // Bushes the game has as wild "trees" (no wood): green scrub and flowering scrub.
            const string Bush1 = "GreenBushWild01", Bush2 = "GreenBushWild02", Flower1 = "FlowerBushWild01", Flower2 = "FlowerBushWild02";

            Add(new Biome
            {
                m_Region = RegionChoice.Boreal, m_OreBias = 1.25f, m_OilBias = 0.85f, m_LakeScale = 1.8f, m_ErosionScale = 0.75f, m_Cliffs = 0.35f, m_Marsh = 0.1f, m_Rock = 0.35f, m_Fertile = 0.6f, m_Aquifer = 1.0f, m_RiverFed = 0.25f, m_Name = "Boreal forest", m_Fringe = 0.1f, m_Climate = "ContinentalTampereClimate",
                m_Cover = 0.75f, m_TreeLine = 450f, m_TreeLineEnd = 650f, m_Riparian = 0.5f, m_Shade = 0f, m_Lone = 0.006f,
                m_Wetland = 0.6f, m_TreeScale = 1.2f,
                m_Palette = new[]
                {
                    new Species("SpruceTree01", 0.35f, 0.6f),
                    new Species("EuropeanSpruce01", 0.2f, 0.45f),
                    new Species("PineTree01", 0.35f, 0.3f, open: 0.5f),
                    new Species("BirchTree01", 0.3f, 0.15f, water: 0.6f, open: 0.5f),
                    new Species("EU_AlderTree01", 0.05f, 0f, water: 1f, wet: 0.4f),
                    new Species(Bush1, 0f, 0f, open: 0.1f, wet: 1f),
                    new Species(Flower2, 0f, 0f, wet: 0.4f),
                },
                m_Sea = Sea(0.5f, 0.4f, 0f, 0.1f), m_Land = Land(0.1f, 0.5f, 0.4f, 0f),
                m_River = River(0.6f, 0f, 0f, 0f, 0.4f, 0f), m_Lakes = Lakes(0.15f, 0f, 0.55f, 0.30f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.Subarctic, m_OreBias = 1.3f, m_OilBias = 0.85f, m_LakeScale = 1.7f, m_ErosionScale = 0.85f, m_Cliffs = 0.45f, m_Marsh = 0.1f, m_Rock = 0.3f, m_Fertile = 0.4f, m_Aquifer = 0.9f, m_RiverFed = 0.3f, m_Ground = "DefaultAlpineTerrainRenderSettings", m_Name = "Subarctic", m_WoodsMax = 0.6f, m_Fringe = 0.06f, m_Climate = "PolarTwinMountainClimate",
                m_Cover = 0.3f, m_TreeLine = 180f, m_TreeLineEnd = 320f, m_Riparian = 0.6f, m_Lone = 0.006f, m_Wetland = 0.8f,
                m_TreeScale = 0.45f, m_WaterScale = 1.1f,
                m_Palette = new[]
                {
                    new Species("BirchTree01", 1f, 0.8f, water: 0.6f, open: 1f),
                    new Species("SpruceTree01", 0.35f, 0.2f),
                    new Species("PineTree01", 0.25f, 0.15f, open: 0.2f),
                    new Species("EU_AlderTree01", 0f, 0f, water: 0.4f),
                    new Species(Bush1, 0.2f, 0.4f, open: 0.6f, wet: 1f),
                    new Species(Flower1, 0f, 0.2f, open: 0.4f, wet: 0.5f),
                },
                m_Sea = Sea(0.5f, 0.35f, 0.15f, 0f), m_Land = Land(0f, 0.4f, 0.4f, 0.2f),
                m_River = River(0.5f, 0f, 0f, 0.2f, 0.3f, 0f), m_Lakes = Lakes(0.20f, 0f, 0.55f, 0.25f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.Fjords, m_OreBias = 1.1f, m_OilBias = 1.1f, m_LakeScale = 1.5f, m_Cliffs = 0.8f, m_Marsh = 0.0f, m_Rock = 0.35f, m_Fertile = 0.45f, m_Aquifer = 0.8f, m_RiverFed = 0.35f, m_Ground = "DefaultAlpineTerrainRenderSettings", m_Name = "Fjords", m_Climate = "PolarWindyFjordsClimate", m_South = true,
                m_Cover = 0.5f, m_TreeLine = 260f, m_TreeLineEnd = 420f, m_Riparian = 0.4f, m_Lone = 0.004f, m_Wetland = 0.4f,
                m_TreeScale = 0.8f,
                m_Palette = new[]
                {
                    new Species("SpruceTree01", 0.5f, 0.5f),
                    new Species("EuropeanSpruce01", 0.3f, 0.5f),
                    new Species("BirchTree01", 0.4f, 0.3f, water: 0.5f, coast: 0.3f, open: 0.6f),
                    new Species("PineTree01", 0.3f, 0.3f, coast: 0.3f, open: 0.3f),
                    new Species("EU_AlderTree01", 0f, 0f, water: 0.8f),
                    new Species(Bush1, 0f, 0.2f, open: 0.3f, wet: 1f),
                },
                m_Sea = Sea(0f, 0.85f, 0f, 0.15f), m_Land = Land(0f, 0f, 0.15f, 0.85f),
                m_River = River(0.4f, 0f, 0f, 0.4f, 0.2f, 0f), m_Lakes = Lakes(0.30f, 0.20f, 0.40f, 0.10f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.Alpine, m_LakeScale = 1.3f, m_Cliffs = 0.5f, m_Marsh = 0.05f, m_Rock = 0.1f, m_Fertile = 0.55f, m_Aquifer = 0.9f, m_RiverFed = 0.35f, m_Ground = "DefaultAlpineTerrainRenderSettings", m_Name = "Alpine", m_Climate = "ContinentalMountainVillageClimate",
                m_Cover = 0.6f, m_TreeLine = 800f, m_TreeLineEnd = 1050f, m_Riparian = 0.4f, m_Shade = 0.2f, m_Lone = 0.005f,
                m_Palette = new[]
                {
                    new Species("EuropeanSpruce01", 0.3f, 1f),
                    new Species("SpruceTree01", 0.2f, 0.6f),
                    new Species("PineTree01", 0.1f, 0.4f, open: 0.3f),
                    new Species("OakTree01", 0.4f, 0f, open: 0.3f),
                    new Species("SycamoreMaple01", 0.4f, 0.1f),
                    new Species("EU_ChestnutTree01", 0.2f, 0f),
                    new Species("BirchTree01", 0.2f, 0.1f, water: 0.4f),
                    new Species("EU_AlderTree01", 0f, 0f, water: 0.8f),
                    new Species("EU_PoplarTree01", 0f, 0f, water: 0.3f),
                    new Species("AppleTree01", 0f, 0f, open: 0.4f),
                    new Species(Bush1, 0f, 0.1f, wet: 1f),
                },
                m_Sea = Sea(0.9f, 0.1f, 0f, 0f), m_Land = Land(0f, 0f, 0.2f, 0.8f),
                m_River = River(0.2f, 0f, 0.1f, 0.4f, 0.3f, 0f), m_Lakes = Lakes(0.30f, 0.20f, 0.40f, 0.10f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.Highlands, m_LakeScale = 1.3f, m_Cliffs = 0.55f, m_Marsh = 0.1f, m_Rock = 0.25f, m_Fertile = 0.6f, m_Aquifer = 1.0f, m_RiverFed = 0.3f, m_Name = "Highlands and moors", m_WoodsMax = 0.8f, m_Fringe = 0.02f, m_Climate = "ContinentalGreatHighlandsClimate",
                m_Cover = 0.22f, m_TreeLine = 200f, m_TreeLineEnd = 330f, m_Riparian = 0.5f, m_Lone = 0.002f, m_Wetland = 0.6f,
                m_TreeScale = 0.45f,
                m_Palette = new[]
                {
                    new Species("PineTree01", 0.5f, 0.6f, open: 0.3f),
                    new Species("BirchTree01", 0.5f, 0.3f, water: 0.5f, open: 0.4f),
                    new Species("OakTree01", 0.4f, 0f),
                    new Species("SycamoreMaple01", 0.15f, 0f),
                    new Species("EU_AlderTree01", 0f, 0f, water: 1f),
                    new Species(Bush2, 0f, 0.2f, open: 0.6f),
                    new Species(Flower1, 0f, 0.3f, open: 0.8f, wet: 0.6f),
                    new Species(Bush1, 0f, 0f, wet: 0.6f),
                },
                m_Sea = Sea(0.3f, 0.5f, 0.2f, 0f), m_Land = Land(0f, 0f, 0.5f, 0.5f),
                m_River = River(0.5f, 0f, 0f, 0.3f, 0.2f, 0f), m_Lakes = Lakes(0.30f, 0.20f, 0.40f, 0.10f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.Continental, m_Cliffs = 0.2f, m_Marsh = 0.2f, m_Name = "Continental", m_Climate = "ContinentalLakelandClimate",
                m_Cover = 0.5f, m_TreeLine = 1000f, m_TreeLineEnd = 1300f, m_Riparian = 0.5f, m_Shade = 0.1f, m_Lone = 0.005f,
                m_Palette = new[]
                {
                    new Species("NA_HickoryTree01", 0.5f, 0.2f),
                    new Species("OakTree01", 0.5f, 0.3f, open: 0.5f),
                    new Species("SycamoreMaple01", 0.4f, 0.3f),
                    new Species("NA_LindenTree01", 0.3f, 0.1f),
                    new Species("NA_LondonPlaneTree01", 0.2f, 0f, water: 0.5f),
                    new Species("PineTree01", 0.1f, 0.6f),
                    new Species("SpruceTree01", 0f, 0.4f),
                    new Species("BirchTree01", 0.1f, 0.2f, water: 0.3f),
                    new Species("EU_PoplarTree01", 0f, 0f, water: 0.5f, open: 0.3f),
                    new Species("AppleTree01", 0f, 0f, open: 0.2f),
                    new Species(Bush1, 0f, 0f, wet: 1f),
                },
                m_Sea = Sea(0.6f, 0.4f, 0f, 0f), m_Land = Land(0.3f, 0.5f, 0.2f, 0f),
                m_River = River(0.2f, 0f, 0.6f, 0f, 0f, 0.2f), m_Lakes = Lakes(0.35f, 0.30f, 0.30f, 0.05f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.Mediterranean, m_OreBias = 0.95f, m_OilBias = 0.9f, m_LakeScale = 0.7f, m_ErosionScale = 1.15f, m_Cliffs = 0.5f, m_Marsh = 0.05f, m_Fertile = 0.8f, m_Aquifer = 0.7f, m_RiverFed = 0.45f, m_Ground = "DefaultMediterraneanTerrainRenderSettings", m_Name = "Mediterranean", m_WoodsMax = 0.45f, m_Fringe = 0.08f, m_Climate = "TemperateArchipelagoHavenClimate",
                m_Cover = 0.3f, m_TreeLine = 1000f, m_TreeLineEnd = 1300f, m_Riparian = 0.6f, m_Shade = 0.5f, m_Lone = 0.025f,
                m_Wetland = 0.2f, m_TreeScale = 0.7f, m_WaterScale = 0.8f,
                m_Palette = new[]
                {
                    new Species("OliveTree01", 0.6f, 0f, open: 1f),
                    new Species("StonePine01", 0.4f, 0.2f, coast: 0.8f, open: 0.3f),
                    new Species("Cypress01", 0.3f, 0.1f, open: 0.5f),
                    new Species("PineTree01", 0.3f, 0.6f),
                    new Species("EU_ChestnutTree01", 0f, 0.4f),
                    new Species("OakTree01", 0.3f, 0.3f),
                    new Species("FigTree01", 0.1f, 0f, water: 0.3f, open: 0.2f),
                    new Species("EU_PoplarTree01", 0f, 0f, water: 0.8f),
                    new Species(Bush1, 0.5f, 0.4f, open: 0.8f, wet: 0.5f),
                    new Species(Flower1, 0.1f, 0.1f, open: 0.4f),
                },
                m_Sea = Sea(0f, 0.6f, 0.2f, 0.2f), m_Land = Land(0f, 0.1f, 0.7f, 0.2f),
                m_River = River(0.4f, 0.4f, 0.2f, 0f, 0f, 0f), m_Lakes = Lakes(0.20f, 0.55f, 0.25f, 0f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.Subtropical, m_LakeScale = 0.85f, m_Cliffs = 0.2f, m_Marsh = 0.25f, m_Rock = -0.1f, m_Ground = "DefaultMediterraneanTerrainRenderSettings", m_Name = "Subtropical (East Asia)", m_Climate = "TemperateRiverDeltaClimate",
                m_Cover = 0.5f, m_TreeLine = 1100f, m_TreeLineEnd = 1400f, m_Riparian = 0.5f, m_Lone = 0.006f, m_Wetland = 0.5f,
                m_Palette = new[]
                {
                    new Species("Bamboo01", 0.5f, 0.2f, water: 0.4f),
                    new Species("CherryBlossom01", 0.2f, 0.1f, open: 0.3f),
                    new Species("CherryBlossom02", 0.2f, 0.1f, open: 0.3f),
                    new Species("NA_LondonPlaneTree01", 0.3f, 0f, water: 0.4f),
                    new Species("PineTree01", 0.2f, 0.7f, coast: 0.3f),
                    new Species("FigTree01", 0.2f, 0f),
                    new Species("OakTree01", 0.2f, 0.3f),
                    new Species("SycamoreMaple01", 0.1f, 0.3f),
                    new Species("EU_PoplarTree01", 0f, 0f, water: 0.5f),
                    new Species(Bush1, 0f, 0f, wet: 1f),
                },
                m_Sea = Sea(0.4f, 0.6f, 0f, 0f), m_Land = Land(0.5f, 0.3f, 0.2f, 0f),
                m_River = River(0.2f, 0f, 0.7f, 0f, 0f, 0.1f), m_Lakes = Lakes(0.30f, 0.30f, 0.35f, 0.05f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.Tropical, m_OreBias = 0.9f, m_OilBias = 1.15f, m_LakeScale = 0.85f, m_Cliffs = 0.1f, m_Marsh = 0.25f, m_Rock = -0.1f, m_Fertile = 1.0f, m_Aquifer = 1.1f, m_RiverFed = 0.25f, m_Ground = "DefaultTropicTerrainRenderSettings", m_Name = "Tropical", m_Climate = "TemperateSunshinePeninsulaClimate",
                m_Cover = 0.7f, m_TreeLine = 1200f, m_TreeLineEnd = 1500f, m_Riparian = 0.4f, m_Lone = 0.008f, m_Wetland = 0.6f,
                m_TreeScale = 1.15f,
                m_Palette = new[]
                {
                    new Species("CoconutPalmTree01", 0.15f, 0f, coast: 2f),
                    new Species("RoyalPalmTree01", 0.5f, 0.1f, open: 0.6f),
                    new Species("FloridaPalmTree01", 0.3f, 0f, coast: 0.5f, open: 0.4f),
                    new Species("SylvesterPalmTree01", 0.3f, 0f, open: 0.3f),
                    new Species("FigTree01", 0.5f, 0.5f),
                    new Species("CabbageTree01", 0.2f, 0.3f),
                    new Species("Bamboo01", 0.2f, 0.2f, water: 0.8f),
                    new Species("GumTree01", 0f, 0.3f),
                    new Species(Bush2, 0.4f, 0.3f, wet: 0.8f),
                    new Species(Flower2, 0.3f, 0.1f, open: 0.2f),
                },
                m_Sea = Sea(0f, 0.3f, 0.4f, 0.3f), m_Land = Land(0f, 0.2f, 0.5f, 0.3f),
                m_River = River(0.6f, 0.2f, 0.2f, 0f, 0f, 0f), m_Lakes = Lakes(0.20f, 0.55f, 0.25f, 0f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.Australian, m_OreBias = 1.35f, m_OilBias = 0.9f, m_LakeScale = 0.45f, m_ErosionScale = 1.2f, m_Cliffs = 0.3f, m_Marsh = 0.1f, m_Fertile = 0.6f, m_Aquifer = 0.6f, m_RiverFed = 0.6f, m_Ground = "DefaultAridTerrainRenderSettings", m_Name = "Australian bush", m_WoodsMax = 0.55f, m_Fringe = 0.1f, m_Climate = "TemperateBarrierIslandClimate", m_South = true,
                m_Cover = 0.35f, m_TreeLine = 1300f, m_TreeLineEnd = 1600f, m_Riparian = 0.6f, m_Shade = 0.3f, m_Lone = 0.015f,
                m_Wetland = 0.3f, m_TreeScale = 0.75f, m_WaterScale = 0.8f,
                m_Palette = new[]
                {
                    new Species("GumTree01", 1f, 1f, water: 0.8f, open: 1f),
                    new Species("CabbageTree01", 0.2f, 0f, open: 0.2f),
                    new Species("FloridaPalmTree01", 0f, 0f, coast: 0.6f),
                    new Species("CoconutPalmTree01", 0f, 0f, coast: 0.3f),
                    new Species("YuccaTree01", 0f, 0f, open: 0.15f),
                    new Species(Bush1, 0.3f, 0.2f, open: 0.5f, wet: 0.6f),
                    new Species(Flower1, 0f, 0f, open: 0.3f),
                },
                m_Sea = Sea(0.3f, 0.7f, 0f, 0f), m_Land = Land(0.2f, 0.5f, 0.3f, 0f),
                m_River = River(0.5f, 0.3f, 0.2f, 0f, 0f, 0f), m_Lakes = Lakes(0.15f, 0.65f, 0.20f, 0f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.Desert, m_OreBias = 0.9f, m_OilBias = 1.4f, m_LakeScale = 0.25f, m_ErosionScale = 1.4f, m_Cliffs = 0.35f, m_Marsh = 0.1f, m_Fertile = 0.35f, m_Aquifer = 0.5f, m_RiverFed = 0.9f, m_Ground = "DefaultAridTerrainRenderSettings", m_Name = "Desert", m_WoodsMax = 0.12f, m_Fringe = 0.03f, m_Climate = "TemperateWaterwayPassClimate",
                m_Cover = 0.03f, m_TreeLine = 1200f, m_TreeLineEnd = 1500f, m_Riparian = 0.9f, m_RiparianWidth = 90f, m_Shade = 0.6f,
                m_Lone = 0.02f, m_Wetland = 0.3f, m_TreeScale = 0.25f, m_WaterScale = 0.5f,
                m_Palette = new[]
                {
                    new Species("EU_PoplarTree01", 0f, 0f, water: 1f),
                    new Species("SycamoreMaple01", 0f, 0f, water: 0.3f),
                    new Species("PineTree01", 0f, 1f),
                    new Species("Cypress01", 0f, 0.3f, open: 0.1f),
                    new Species("SaguaroCactus01", 0.3f, 0f, open: 1f),
                    new Species("BarrelCactus01", 0f, 0f, open: 0.6f),
                    new Species("PricklyPear01", 0f, 0f, open: 0.8f),
                    new Species("Agave01", 0f, 0f, open: 0.6f),
                    new Species("Agave02", 0f, 0f, open: 0.5f),
                    new Species("YuccaTree01", 0.2f, 0.5f, open: 0.7f),
                    new Species(Bush1, 0f, 0f, open: 0.5f, wet: 0.6f),
                },
                m_Sea = Sea(0.7f, 0.3f, 0f, 0f), m_Land = Land(0.3f, 0f, 0.3f, 0.4f),
                m_River = River(0f, 0.5f, 0.5f, 0f, 0f, 0f), m_Lakes = Lakes(0.05f, 0.85f, 0.10f, 0f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.Prairie, m_OreBias = 0.85f, m_OilBias = 1.3f, m_LakeScale = 0.7f, m_ErosionScale = 0.8f, m_Cliffs = 0.05f, m_Marsh = 0.4f, m_Rock = -0.3f, m_Name = "Prairie", m_WoodsMax = 0.5f, m_Fringe = 0.02f, m_Climate = "PolarSweepingPlainsClimate", m_South = true,
                m_Cover = 0.08f, m_TreeLine = 900f, m_TreeLineEnd = 1200f, m_Riparian = 0.9f, m_Shade = 0.3f, m_Lone = 0.004f,
                m_Wetland = 0.5f, m_TreeScale = 0.3f, m_WaterScale = 0.8f,
                m_Palette = new[]
                {
                    new Species("EU_PoplarTree01", 0.2f, 0f, water: 1f, open: 0.5f),
                    new Species("OakTree01", 0.6f, 0.2f, open: 0.6f),
                    new Species("NA_HickoryTree01", 0.3f, 0.1f),
                    new Species("EU_AlderTree01", 0f, 0f, water: 0.5f),
                    new Species("BirchTree01", 0f, 0f, water: 0.2f),
                    new Species("PineTree01", 0f, 0.8f),
                    new Species(Bush1, 0f, 0f, open: 0.4f, wet: 0.8f),
                    new Species(Flower1, 0f, 0f, open: 0.3f),
                },
                m_Sea = Sea(0.85f, 0.15f, 0f, 0f), m_Land = Land(0.6f, 0.4f, 0f, 0f),
                m_River = River(0.2f, 0.2f, 0.6f, 0f, 0f, 0f), m_Lakes = Lakes(0.20f, 0.55f, 0.25f, 0f),
            });
            Add(new Biome
            {
                m_Region = RegionChoice.DryHills, m_OreBias = 1.15f, m_OilBias = 1.0f, m_LakeScale = 0.5f, m_ErosionScale = 1.3f, m_Cliffs = 0.4f, m_Marsh = 0.05f, m_Fertile = 0.6f, m_Aquifer = 0.6f, m_RiverFed = 0.6f, m_Ground = "DefaultAridTerrainRenderSettings", m_Name = "Dry hills (ranch)", m_WoodsMax = 0.35f, m_Fringe = 0.08f, m_Climate = "ContinentalCorralRichesClimate",
                m_Cover = 0.18f, m_TreeLine = 1100f, m_TreeLineEnd = 1400f, m_Riparian = 0.7f, m_Shade = 0.7f, m_Lone = 0.012f,
                m_Wetland = 0.2f, m_TreeScale = 0.45f, m_WaterScale = 0.7f,
                m_Palette = new[]
                {
                    new Species("OakTree01", 1f, 0.2f, open: 1f),
                    new Species("PineTree01", 0.1f, 1f, open: 0.2f),
                    new Species("YuccaTree01", 0f, 0f, open: 0.3f),
                    new Species("Agave01", 0f, 0f, open: 0.2f),
                    new Species("PricklyPear01", 0f, 0f, open: 0.2f),
                    new Species("EU_PoplarTree01", 0f, 0f, water: 1f),
                    new Species("SycamoreMaple01", 0f, 0f, water: 0.4f),
                    new Species(Bush1, 0.3f, 0.3f, open: 0.6f, wet: 0.5f),
                },
                m_Sea = Sea(0.7f, 0.3f, 0f, 0f), m_Land = Land(0f, 0.3f, 0.5f, 0.2f),
                m_River = River(0.4f, 0.3f, 0.3f, 0f, 0f, 0f), m_Lakes = Lakes(0.15f, 0.65f, 0.20f, 0f),
            });
            return d;
        }
    }
}
