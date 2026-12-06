using System;
using System.Collections.Generic;
using System.Globalization;
using Colossal.IO.AssetDatabase;
using Colossal.UI.Binding;
using Game.Assets;
using Game.SceneFlow;
using Game.UI.Menu;
using HarmonyLib;
using RandomMap.Generation;

namespace RandomMap
{
    /// <summary>A random map the player has asked for, waiting for its base map to finish loading.</summary>
    public sealed class PendingMap
    {
        public MapStyle m_Style;
        public int m_Seed;
        public string m_TemplateName;
        /// <summary>Custom style only: the mix's parts, as set when the game was started.</summary>
        public SeaChoice m_Sea;
        public LandChoice m_Land;
        public RiverChoice m_River;
        public LakeChoice m_Lakes;
        /// <summary>Region (climate, trees, terrain tendencies) as set when the game was started; Random rolled by the generator.</summary>
        public RegionChoice m_Region;
        public StreamChoice m_Streams;
        /// <summary>Also the new city's map name, which is how the load system recognises it.</summary>
        public string m_DisplayName;
    }

    public static class RandomMapState
    {
        public static PendingMap Pending;

        /// <summary>Stage 2 test switch, set only by the dev-build self-test.</summary>
        public static bool ExperimentRebuildConnections;

        /// <summary>Stage 2: build the mod's own connections (self-test keyword "own" for now).</summary>
        public static bool OwnConnections;

        /// <summary>Points the self-test re-measures in game once the map is running.</summary>
        public static readonly List<CheckPoint> LastChecks = new List<CheckPoint>();

        /// <summary>Where the last random map's river enters the map or rises (x, z), or null.</summary>
        public static float[] LastRiverInflow;

        /// <summary>
        /// Deepest point of the last map's head or end lake and its level above sea (x, z, level), or null.
        /// </summary>
        public static float[] LastRiverLake;
        /// <summary>A point on the first tributary (x, z, water height), or null without one.</summary>
        public static float[] LastCreek;

        /// <summary>
        /// The last map's planned water for the self-test table: (kind 0 = lake/river source, 1 = river line point
        /// every 500 m; x; z; planned absolute surface).
        /// </summary>
        public static readonly List<float[]> LastWaterPlan = new List<float[]>();

        /// <summary>Where the last random map's railway crosses over the avenue (x, z), or null.</summary>
        public static float[] LastRailCrossing;

        /// <summary>Centre of the last random map's chosen starting tiles (x, z), or null when the base map's were kept.</summary>
        public static float[] LastStartCentre;
    }

    public enum CheckKind
    {
        Sea,
        Lake,
        Dry,
        Road,
        /// <summary>On the river channel between sources: should hold water.</summary>
        River,
        /// <summary>150 m beside the river: should stay dry (no flooding).</summary>
        Bank,
        /// <summary>On a tributary's channel: should hold some water.</summary>
        Creek,
        /// <summary>50 m beside a tributary: should stay dry.</summary>
        CreekBank,
    }

    public struct CheckPoint
    {
        public CheckKind m_Kind;
        public float m_X, m_Z;
        /// <summary>Road: the road's ground height; Sea/Lake: the expected water surface.</summary>
        public float m_Y;
    }

    /// <summary>
    /// Adds the random entry to the new-game map list (default maps tab). It is a copy of a default map's info, so
    /// starting it loads that map as the base; the load system then swaps the terrain before the city starts.
    /// </summary>
    public static class RandomMapMenu
    {
        public const string kIdPrefix = "RandomMap.";

        /// <summary>
        /// The one "Random Map" entry; what it makes is the generator panel's choice (RandomMapSetting.Preset and the
        /// custom parts).
        /// </summary>
        public const string kGeneratorId = kIdPrefix + "Generator";

        /// <summary>Set by the self-test's "own" keyword so the option cannot switch it off for that run.</summary>
        public static bool s_ForcedOwn;

        public static readonly MapStyle[] kStyles =
        {
            MapStyle.Surprise, MapStyle.Island, MapStyle.Archipelago, MapStyle.Coast, MapStyle.RiverValley, MapStyle.Mountains, MapStyle.Lakes,
            MapStyle.Custom,
        };

        private static readonly AccessTools.FieldRef<MenuUISystem, ValueBinding<List<MapInfo>>> s_MapsBinding =
            AccessTools.FieldRefAccess<MenuUISystem, ValueBinding<List<MapInfo>>>("m_MapsBinding");
        private static readonly AccessTools.FieldRef<MenuUISystem, ValueBinding<HashSet<int>>> s_AvailableFilters =
            AccessTools.FieldRefAccess<MenuUISystem, ValueBinding<HashSet<int>>>("m_AvailableMapFilters");
        private static readonly AccessTools.FieldRef<MenuUISystem, ValueBinding<int>> s_SelectedFilter =
            AccessTools.FieldRefAccess<MenuUISystem, ValueBinding<int>>("m_SelectedMapFilter");

        public static string StyleName(MapStyle style)
        {
            switch (style)
            {
                case MapStyle.RiverValley: return "River Valley";
                case MapStyle.Surprise: return "Surprise Me";
                case MapStyle.Custom: return "Custom Mix";
                default: return style.ToString();
            }
        }

        /// <summary>Default (shipped) maps whose content is installed, by display name.</summary>
        public static List<MapInfo> GetTemplates()
        {
            var list = new List<MapInfo>();
            try
            {
                foreach (Metadata<MapInfo> asset in AssetDatabase.global.GetAssets(default(SearchFilter<Metadata<MapInfo>>)))
                {
                    if (!(asset.database is AssetDatabase<Colossal.IO.AssetDatabase.Game>))
                    {
                        continue;
                    }
                    if (!GameManager.instance.ArePrerequisitesMet(asset))
                    {
                        continue;
                    }
                    MapInfo info = asset.target;
                    if (info?.mapData == null || string.IsNullOrEmpty(info.displayName) || info.id?.StartsWith(kIdPrefix) == true)
                    {
                        continue;
                    }
                    if (!list.Exists(m => m.displayName == info.displayName))
                    {
                        list.Add(info);
                    }
                }
            }
            catch (Exception e)
            {
                Mod.Log.Warn(e, "Listing the default maps failed.");
            }
            list.Sort((a, b) => string.Compare(a.displayName, b.displayName, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        public static IEnumerable<string> GetTemplateNames()
        {
            foreach (MapInfo info in GetTemplates())
            {
                yield return info.displayName;
            }
        }

        /// <summary>Postfix of MenuUISystem.UpdateMaps(): append the random entries to the default tab.</summary>
        public static void AppendEntries(MenuUISystem menu)
        {
            ValueBinding<List<MapInfo>> binding = s_MapsBinding(menu);
            if (binding?.value == null)
            {
                return;
            }
            HashSet<int> filters = s_AvailableFilters(menu)?.value;
            int selected = s_SelectedFilter(menu)?.value ?? 0;
            if (filters != null && filters.Count > 1 && selected == 1)
            {
                return;
            }

            List<MapInfo> templates = GetTemplates();
            if (templates.Count == 0)
            {
                Mod.Log.Warn("No default maps found, so no random map entries were added.");
                return;
            }
            MapInfo shown = PickTemplate(templates, seed: 0, forDisplay: true);

            List<MapInfo> maps = binding.value;
            maps.RemoveAll(m => m.id != null && m.id.StartsWith(kIdPrefix, StringComparison.Ordinal));
            maps.Insert(0, MakeEntry(kGeneratorId, "Random Map", shown));
            binding.TriggerUpdate();
        }

        private static MapInfo PickTemplate(List<MapInfo> templates, int seed, bool forDisplay)
        {
            string wanted = Mod.Settings?.BaseMap ?? RandomMapSetting.kAnyBaseMap;
            if (wanted != RandomMapSetting.kAnyBaseMap)
            {
                MapInfo named = templates.Find(m => m.displayName == wanted);
                if (named != null)
                {
                    return named;
                }
            }
            if (forDisplay)
            {
                return templates[0];
            }
            var rng = new Rng(seed ^ 0x5EED);
            return templates[rng.Next(templates.Count)];
        }

        private static MapInfo MakeEntry(string id, string displayName, MapInfo t)
        {
            // MapInfo.Copy() throws on maps without content prerequisites (null array), so copy by hand.
            return new MapInfo
            {
                id = id,
                displayName = displayName,
                thumbnail = MenuHelpers.defaultThumbnail,
                preview = MenuHelpers.defaultPreview,
                theme = t.theme,
                temperatureRange = t.temperatureRange,
                cloudiness = t.cloudiness,
                precipitation = t.precipitation,
                latitude = t.latitude,
                longitude = t.longitude,
                buildableLand = t.buildableLand,
                area = t.area,
                surfaceWaterAvailability = t.surfaceWaterAvailability,
                groundWaterAvailability = t.groundWaterAvailability,
                resources = t.resources,
                connections = t.connections,
                contentPrerequisites = t.contentPrerequisites,
                nameAsCityName = false,
                startingYear = t.startingYear,
                mapData = t.mapData,
                metaData = t.metaData,
                sessionGuid = t.sessionGuid,
                localeAssets = t.localeAssets,
                prefabReferences = t.prefabReferences,
                isPlayable = true,
                isReadonly = true,
                locked = t.locked,
            };
        }

        /// <summary>
        /// Prefix of MenuUISystem.SafeNewGame: if the random entry was picked, roll the seed and base map now and point
        /// the entry at that base map before the game's own NewGame task reads it.
        /// </summary>
        public static void OnNewGame(MenuUISystem menu, MenuUISystem.NewGameArgs args)
        {
            RandomMapState.Pending = null;
            if (args.mapId == null || !args.mapId.StartsWith(kIdPrefix, StringComparison.Ordinal))
            {
                return;
            }
            MapStyle style;
            if (args.mapId == kGeneratorId)
            {
                style = Mod.Settings?.Preset ?? MapStyle.Surprise;
            }
            else if (!Enum.TryParse(args.mapId.Substring(kIdPrefix.Length), out style))
            {
                return;
            }
            List<MapInfo> maps = s_MapsBinding(menu)?.value;
            MapInfo entry = maps?.Find(m => m.id == args.mapId);
            if (entry == null)
            {
                Mod.Log.Warn($"Random entry {args.mapId} vanished from the map list; starting nothing special.");
                return;
            }

            int seed;
            if (Mod.Settings == null)
            {
                seed = RandomMapSetting.RollSeed();
            }
            else if (!Mod.Settings.TryGetFixedSeed(out seed))
            {
                // The seed the generator panel showed; the next map gets a new one.
                seed = Mod.Settings.UpcomingSeed();
                Mod.Settings.NextSeed = RandomMapSetting.RollSeed();
                Mod.Settings.ApplyAndSave();
            }

            List<MapInfo> templates = GetTemplates();
            if (templates.Count == 0)
            {
                Mod.Log.Warn("No default maps available as a base; starting the listed map unchanged.");
                return;
            }
            MapInfo t = PickTemplate(templates, seed, forDisplay: false);
            MapInfo chosen = MakeEntry(args.mapId, entry.displayName, t);

            // NewGame looks the entry up again by id and uses its metaData, display name and year.
            entry.metaData = chosen.metaData;
            entry.mapData = chosen.mapData;
            entry.prefabReferences = chosen.prefabReferences;
            entry.contentPrerequisites = chosen.contentPrerequisites;
            entry.startingYear = chosen.startingYear;
            RegionChoice region = Biomes.Resolve(Mod.Settings?.Region ?? RegionChoice.BaseMap, seed);
            entry.displayName = string.Format(CultureInfo.InvariantCulture, "Random {0} #{1}", StyleName(style), seed)
                                + (region != RegionChoice.BaseMap ? " (" + Biomes.DisplayName(region) + ")" : "");

            // The option decides, unless the self-test forced it on for its run.
            RandomMapState.OwnConnections = s_ForcedOwn || (Mod.Settings?.OwnConnections ?? true);
            RandomMapState.Pending = new PendingMap
            {
                m_Style = style,
                m_Seed = seed,
                m_TemplateName = t.displayName,
                m_DisplayName = entry.displayName,
                m_Sea = Mod.Settings?.Sea ?? SeaChoice.Random,
                m_Land = Mod.Settings?.Land ?? LandChoice.Random,
                m_River = Mod.Settings?.River ?? RiverChoice.Random,
                m_Lakes = Mod.Settings?.Lakes ?? LakeChoice.Random,
                m_Region = Mod.Settings?.Region ?? RegionChoice.BaseMap,
                m_Streams = Mod.Settings?.Streams ?? StreamChoice.Normal,
            };
            string mix = style == MapStyle.Custom
                ? $" (sea {Mod.Settings?.Sea}, land {Mod.Settings?.Land}, river {Mod.Settings?.River}, lakes {Mod.Settings?.Lakes})"
                : string.Empty;
            Mod.Log.Info($"New game on a random map: style {style}{mix}, region {Mod.Settings?.Region ?? RegionChoice.BaseMap}, seed {seed}, base map '{t.displayName}', map name '{entry.displayName}'.");
        }
    }

    [HarmonyPatch(typeof(MenuUISystem), "UpdateMaps", new Type[0])]
    internal static class UpdateMapsPatch
    {
        private static void Postfix(MenuUISystem __instance)
        {
            try
            {
                RandomMapMenu.AppendEntries(__instance);
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "Adding the random map entries failed.");
            }
        }
    }

    [HarmonyPatch(typeof(MenuUISystem), "SafeNewGame")]
    internal static class SafeNewGamePatch
    {
        private static void Prefix(MenuUISystem __instance, MenuUISystem.NewGameArgs args)
        {
            try
            {
                RandomMapMenu.OnNewGame(__instance, args);
            }
            catch (Exception e)
            {
                RandomMapState.Pending = null;
                Mod.Log.Error(e, "Preparing the random map failed; the base map starts unchanged.");
            }
        }
    }
}
