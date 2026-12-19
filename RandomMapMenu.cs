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
    /// <summary>
    /// Adds the random entry to the new-game map list (default maps tab). It is a copy of a default map's info, so
    /// starting it loads that map as the base; the load system then swaps the terrain before the city starts.
    /// </summary>
    public static class RandomMapMenu
    {
        public const string kIdPrefix = "RandomMap.";

        /// <summary>
        /// The one "Random Map" entry; what it makes is the generator panel's choice (RandomMapSetting.Preset — synonym
        /// for MapStyle in settings/UI/locale, kept as "Preset" for .coc and UI binding compatibility — and the custom parts).
        /// </summary>
        public const string kGeneratorId = kIdPrefix + "Generator";

        private static bool s_FieldsResolved;
        private static AccessTools.FieldRef<MenuUISystem, ValueBinding<List<MapInfo>>> s_MapsBinding;
        private static AccessTools.FieldRef<MenuUISystem, ValueBinding<HashSet<int>>> s_AvailableFilters;
        private static AccessTools.FieldRef<MenuUISystem, ValueBinding<int>> s_SelectedFilter;

        private static void EnsureMenuFields()
        {
            if (s_FieldsResolved)
            {
                return;
            }
            s_FieldsResolved = true;
            try { s_MapsBinding = AccessTools.FieldRefAccess<MenuUISystem, ValueBinding<List<MapInfo>>>("m_MapsBinding"); }
            catch (Exception e) { Mod.Log.Warn(e, "MenuUISystem.m_MapsBinding not found; random map entry disabled."); }
            try { s_AvailableFilters = AccessTools.FieldRefAccess<MenuUISystem, ValueBinding<HashSet<int>>>("m_AvailableMapFilters"); }
            catch (Exception e) { Mod.Log.Warn(e, "MenuUISystem.m_AvailableMapFilters not found."); }
            try { s_SelectedFilter = AccessTools.FieldRefAccess<MenuUISystem, ValueBinding<int>>("m_SelectedMapFilter"); }
            catch (Exception e) { Mod.Log.Warn(e, "MenuUISystem.m_SelectedMapFilter not found."); }
        }

        public static string StyleName(MapStyle style)
        {
            switch (style)
            {
                case MapStyle.RiverValley: return "River Valley";
                case MapStyle.Surprise: return "Surprise Me";
                case MapStyle.Custom: return "Custom";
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

        private const int kMinFiltersForTabs = 1;
        private const int kNonDefaultMapFilter = 1;

        /// <summary>Postfix of MenuUISystem.UpdateMaps(): append the random entries to the default tab.</summary>
        public static void AppendEntries(MenuUISystem menu)
        {
            EnsureMenuFields();
            ValueBinding<List<MapInfo>> binding = s_MapsBinding?.Invoke(menu);
            if (binding?.value == null)
            {
                return;
            }
            HashSet<int> filters = s_AvailableFilters?.Invoke(menu)?.value;
            int selected = s_SelectedFilter?.Invoke(menu)?.value ?? 0;
            // The vanilla map list has filter tabs when more than one is available; filter 1 is not the default tab
            // (the one the entries belong on), so nothing is added while it is selected.
            if (filters != null && filters.Count > kMinFiltersForTabs && selected == kNonDefaultMapFilter)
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
            if (args.mapId != kGeneratorId)
            {
                return;
            }
            EnsureMenuFields();
            Systems.RandomMapUISystem.CancelPendingPreview();
            MapStyle style = Mod.Settings?.Preset ?? MapStyle.Surprise;
            List<MapInfo> maps = s_MapsBinding?.Invoke(menu)?.value;
            MapInfo entry = maps?.Find(m => m.id == args.mapId);
            if (entry == null)
            {
                Mod.Log.Warn($"Random entry {args.mapId} vanished from the map list; starting nothing special.");
                return;
            }

            List<MapInfo> templates = GetTemplates();
            if (templates.Count == 0)
            {
                Mod.Log.Warn("No default maps available as a base; starting the listed map unchanged.");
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
            MapInfo t = PickTemplate(templates, seed, forDisplay: false);
            MapInfo chosen = MakeEntry(args.mapId, entry.displayName, t);

            // NewGame looks the entry up again by id and uses its metaData, display name and year.
            entry.metaData = chosen.metaData;
            entry.mapData = chosen.mapData;
            entry.prefabReferences = chosen.prefabReferences;
            entry.contentPrerequisites = chosen.contentPrerequisites;
            entry.startingYear = chosen.startingYear;
            entry.sessionGuid = chosen.sessionGuid;
            entry.localeAssets = chosen.localeAssets;
            entry.theme = chosen.theme;
            RegionChoice region = Biomes.Resolve(Mod.Settings?.Region ?? RegionChoice.BaseMap, seed);
            entry.displayName = string.Format(CultureInfo.InvariantCulture, "Random {0} #{1}", StyleName(style), seed)
                                + (region != RegionChoice.BaseMap ? " (" + Biomes.DisplayName(region) + ")" : "");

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
