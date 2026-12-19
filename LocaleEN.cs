using System;
using System.Collections.Generic;
using Colossal;
using RandomMap.Generation;

namespace RandomMap
{
    public class LocaleEN : IDictionarySource
    {
        private readonly RandomMapSetting m_Setting;

        public LocaleEN(RandomMapSetting setting)
        {
            m_Setting = setting;
        }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(
            IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            var entries = new Dictionary<string, string>
            {
                { m_Setting.GetOptionGroupLocaleID(RandomMapSetting.kGeneratorGroup), "Map generator" },
                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.Preset)), "Preset" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.Preset)),
                    "What the \"Random Map\" entry in the new-game map list makes. The same choices are in the map generator " +
                    "panel next to the map list. Custom uses the four parts below." },
                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.Sea)), "Coastline" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.Sea)), "Custom mix: inland (no sea), a coast, one island or an archipelago." },
                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.Land)), "Terrain" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.Land)), "Custom mix: how flat, hilly or mountainous the land is." },
                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.River)), "River" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.River)),
                    "No river, a river crossing the map, one starting in the hills, one flowing out of a lake, or one flowing into a terminal lake." },
                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.Lakes)), "Lakes" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.Lakes)), "Custom mix: how many lakes." },
                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.Region)), "Region" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.Region)), "The part of the world the map is modelled on: its climate (seasons, snow, rain), its trees and how they grow (tree line, riverside woods, dry sunny slopes), and the sea, land, river and lakes it tends to have when those are left on Random. \"Base map's own\" keeps the base map's climate and trees." },
            };
            foreach (MapStyle v in Enum.GetValues(typeof(MapStyle)))
            {
                entries[m_Setting.GetEnumValueLocaleID(v)] = RandomMapMenu.StyleName(v);
            }
            foreach (SeaChoice v in Enum.GetValues(typeof(SeaChoice))) entries[m_Setting.GetEnumValueLocaleID(v)] = v == SeaChoice.None ? "Inland" : v.ToString();
            foreach (LandChoice v in Enum.GetValues(typeof(LandChoice))) entries[m_Setting.GetEnumValueLocaleID(v)] = v == LandChoice.Mountainous ? "Mountains" : v.ToString();
            foreach (RiverChoice v in Enum.GetValues(typeof(RiverChoice)))
            {
                entries[m_Setting.GetEnumValueLocaleID(v)] = v == RiverChoice.None ? "No River" : v == RiverChoice.FlowingThrough ? "Crosses Map" : v == RiverChoice.FromTheHills ? "Starts in Hills" : v == RiverChoice.FromALake ? "Out of Lake" : v == RiverChoice.IntoALake ? "Into Lake" : v.ToString();
            }
            foreach (LakeChoice v in Enum.GetValues(typeof(LakeChoice))) entries[m_Setting.GetEnumValueLocaleID(v)] = v.ToString();
            foreach (RegionChoice v in Enum.GetValues(typeof(RegionChoice))) entries[m_Setting.GetEnumValueLocaleID(v)] = Biomes.DisplayName(v);
            foreach (StreamChoice v in Enum.GetValues(typeof(StreamChoice))) entries[m_Setting.GetEnumValueLocaleID(v)] = v.ToString();
            foreach (KeyValuePair<string, string> e in BaseEntries())
            {
                entries[e.Key] = e.Value;
            }
            return entries;
        }

        private Dictionary<string, string> BaseEntries()
        {
            return new Dictionary<string, string>
            {
                { m_Setting.GetSettingsLocaleID(), "Random Map" },
                { m_Setting.GetOptionTabLocaleID(RandomMapSetting.kSection), "Main" },

                { m_Setting.GetOptionGroupLocaleID(RandomMapSetting.kMapGroup), "Map" },
                { m_Setting.GetOptionGroupLocaleID(RandomMapSetting.kTerrainGroup), "Terrain" },
                { m_Setting.GetOptionGroupLocaleID(RandomMapSetting.kStatusGroup), "Status" },

                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.Seed)), "Seed" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.Seed)),
                    "Leave empty for a new map every time. Type a number to make the same map again: " +
                    "the seed of the last map is shown under Status. The same seed, style, base map and " +
                    "sliders always give the same map." },

                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.BaseMap)), "Base map" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.BaseMap)),
                    "The default map a random map is built on. Its climate (when Region is Base map), air connections, " +
                    "and resource budget are kept; terrain, water, starting tiles, and road/rail/ship/power connections " +
                    "are generated fresh for the new landscape. \"Any\" picks one at random (from the seed)." },
                { m_Setting.GetOptionLabelLocaleID("AnyBaseMap"), "Any (random)" },

                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.Streams)), "Streams" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.Streams)),
                    "How many streams join the river: tributaries, short head streams where it rises in the hills, and side streams of the longer tributaries. Normal is about one tributary per 3 km of river, at most five. Many is a land of streams, for a wetland or river country." },

                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.Hilliness)), "Hills and mountains" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.Hilliness)),
                    "How tall the hills and mountains are. 100% is the style's normal relief." },

                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.WaterAmount)), "Water" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.WaterAmount)),
                    "More sea, a smaller island, a wider river, more lakes. 100% is the style's normal." },

                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.ResourceAmount)), "Natural resources" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.ResourceAmount)),
                    "Fertile land, ore, oil and groundwater, compared with the base map's totals (which the " +
                    "new map matches at 100%). Fish follows the water." },

                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.ForestAmount)), "Forest" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.ForestAmount)),
                    "How much forest the new map gets. Its own woods are planted with the base map's tree " +
                    "species: 100% plants about as many trees as the base map had (80,000 to 250,000), " +
                    "0% leaves the map without trees." },

#if DEV_BUILD
                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.ExperimentalFlags)), "Experimental flags" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.ExperimentalFlags)),
                    "Development build only: names of generator flags (Generation/Flags.cs), " +
                    "separated by spaces or commas, switched on for every generated map. Unknown names are logged and ignored." },
#endif
                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.VerboseLogging)), "Detailed log" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.VerboseLogging)),
                    "Write every water source to Logs/RandomMap.log." },

                { m_Setting.GetOptionLabelLocaleID(nameof(RandomMapSetting.LastMap)), "Last random map" },
                { m_Setting.GetOptionDescLocaleID(nameof(RandomMapSetting.LastMap)),
                    "Style, seed and base map of the last random map started. Put the seed in the Seed box " +
                    "to make it again." },
            };
        }

        public void Unload()
        {
        }
    }
}
