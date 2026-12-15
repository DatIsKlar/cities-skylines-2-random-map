using System.Collections.Generic;
using System.Globalization;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;
using Game.UI;
using Game.UI.Localization;
using Game.UI.Widgets;
using RandomMap.Generation;
using UnityEngine;

namespace RandomMap
{
    [FileLocation("ModsSettings/RandomMap/RandomMap")]
    [SettingsUIGroupOrder(kGeneratorGroup, kMapGroup, kTerrainGroup, kStatusGroup)]
    [SettingsUIShowGroupName(kGeneratorGroup, kMapGroup, kTerrainGroup, kStatusGroup)]
    public class RandomMapSetting : ModSetting
    {
        public const string kSection = "Main";
        public const string kGeneratorGroup = "Generator";
        public const string kMapGroup = "Map";
        public const string kTerrainGroup = "Terrain";
        public const string kStatusGroup = "Status";

        /// <summary>Dropdown value meaning "pick a different base map every time".</summary>
        public const string kAnyBaseMap = "*";

        private string m_Seed = string.Empty;
        private string m_BaseMap = kAnyBaseMap;
        private float m_Hilliness = 1f;
        private float m_WaterAmount = 1f;
        private float m_ResourceAmount = 1f;
        private float m_ForestAmount = 1f;
        private bool m_VerboseLogging;
        private bool m_OwnConnections = true;
        private MapStyle m_Preset = MapStyle.Surprise;

        public RandomMapSetting(IMod mod) : base(mod)
        {
        }

        /// <summary>
        /// What the "Random Map" entry makes: one of the styles, or Custom (the parts below). The generator panel in
        /// the new-game screen sets these; they are here too in case the panel cannot load.
        /// </summary>
        [SettingsUISection(kSection, kGeneratorGroup)]
        public MapStyle Preset
        {
            get => m_Preset;
            set => m_Preset = value;
        }

        [SettingsUISection(kSection, kGeneratorGroup)]
        [SettingsUIDisableByCondition(typeof(RandomMapSetting), nameof(IsNotCustom))]
        public SeaChoice Sea { get; set; } = SeaChoice.Random;

        [SettingsUISection(kSection, kGeneratorGroup)]
        [SettingsUIDisableByCondition(typeof(RandomMapSetting), nameof(IsNotCustom))]
        public LandChoice Land { get; set; } = LandChoice.Random;

        [SettingsUISection(kSection, kGeneratorGroup)]
        [SettingsUIDisableByCondition(typeof(RandomMapSetting), nameof(IsNotCustom))]
        public RiverChoice River { get; set; } = RiverChoice.Random;

        [SettingsUISection(kSection, kGeneratorGroup)]
        [SettingsUIDisableByCondition(typeof(RandomMapSetting), nameof(IsNotCustom))]
        public LakeChoice Lakes { get; set; } = LakeChoice.Random;

        /// <summary>Region the map is modelled on: climate, trees, and the tendencies of the parts left on Random.</summary>
        [SettingsUISection(kSection, kGeneratorGroup)]
        public RegionChoice Region { get; set; } = RegionChoice.BaseMap;

        /// <summary>How many streams join the river; Many for a land of streams and wetland.</summary>
        [SettingsUISection(kSection, kGeneratorGroup)]
        public StreamChoice Streams { get; set; } = StreamChoice.Normal;

        public bool IsNotCustom() => m_Preset != MapStyle.Custom;

        /// <summary>Seed of the last random map made (0 = none yet), for "repeat last map".</summary>
        [SettingsUIHidden]
        public int LastSeed { get; set; }

        /// <summary>
        /// With no fixed seed, the seed the next map will use, rolled ahead so the panel can show it (0 = not yet).
        /// A new one is rolled after each map.
        /// </summary>
        [SettingsUIHidden]
        public int NextSeed { get; set; }

        public static int RollSeed() => new System.Random(System.Guid.NewGuid().GetHashCode()).Next(1, 1000000000);

        /// <summary>The seed the next random map will use: the fixed one, or the rolled-ahead one.</summary>
        public int UpcomingSeed()
        {
            if (TryGetFixedSeed(out int fixedSeed))
            {
                return fixedSeed;
            }
            if (NextSeed <= 0)
            {
                NextSeed = RollSeed();
            }
            return NextSeed;
        }

        /// <summary>Empty for a new map every time; a number to replay one.</summary>
        [SettingsUISection(kSection, kMapGroup)]
        [SettingsUITextInput]
        public string Seed
        {
            get => m_Seed;
            set => m_Seed = (value ?? string.Empty).Trim();
        }

        /// <summary>The default map whose climate, roads, railways and ship lanes are kept.</summary>
        [SettingsUISection(kSection, kMapGroup)]
        [SettingsUIDropdown(typeof(RandomMapSetting), nameof(GetBaseMapItems))]
        public string BaseMap
        {
            get => m_BaseMap;
            set => m_BaseMap = string.IsNullOrEmpty(value) ? kAnyBaseMap : value;
        }

        /// <summary>
        /// Build the mod's own avenue, railway, ship lane and power line (off = keep the base map's).
        /// </summary>
        [SettingsUISection(kSection, kMapGroup)]
        public bool OwnConnections
        {
            get => m_OwnConnections;
            set => m_OwnConnections = value;
        }

        [SettingsUISection(kSection, kTerrainGroup)]
        [SettingsUISlider(min = 50f, max = 200f, step = 10f, unit = Unit.kPercentage, scalarMultiplier = 100f, updateOnDragEnd = true)]
        public float Hilliness
        {
            get => m_Hilliness;
            set => m_Hilliness = Mathf.Clamp(value, 0.5f, 2f);
        }

        [SettingsUISection(kSection, kTerrainGroup)]
        [SettingsUISlider(min = 50f, max = 200f, step = 10f, unit = Unit.kPercentage, scalarMultiplier = 100f, updateOnDragEnd = true)]
        public float WaterAmount
        {
            get => m_WaterAmount;
            set => m_WaterAmount = Mathf.Clamp(value, 0.5f, 2f);
        }

        [SettingsUISection(kSection, kTerrainGroup)]
        [SettingsUISlider(min = 50f, max = 200f, step = 10f, unit = Unit.kPercentage, scalarMultiplier = 100f, updateOnDragEnd = true)]
        public float ResourceAmount
        {
            get => m_ResourceAmount;
            set => m_ResourceAmount = Mathf.Clamp(value, 0.5f, 2f);
        }

        /// <summary>Share of the base map's trees kept where the new map wants forest; 0 removes all.</summary>
        [SettingsUISection(kSection, kTerrainGroup)]
        [SettingsUISlider(min = 0f, max = 150f, step = 10f, unit = Unit.kPercentage, scalarMultiplier = 100f, updateOnDragEnd = true)]
        public float ForestAmount
        {
            get => m_ForestAmount;
            set => m_ForestAmount = Mathf.Clamp(value, 0f, 1.5f);
        }

#if DEV_BUILD
        private string m_ExperimentalFlags = string.Empty;

        /// <summary>Dev builds only: names from Generation/Flags.cs (spaces or commas) switched on for every generated map.</summary>
        [SettingsUISection(kSection, kStatusGroup)]
        [SettingsUITextInput]
        public string ExperimentalFlags
        {
            get => m_ExperimentalFlags;
            set => m_ExperimentalFlags = (value ?? string.Empty).Trim();
        }
#endif

        [SettingsUISection(kSection, kStatusGroup)]
        public bool VerboseLogging
        {
            get => m_VerboseLogging;
            set => m_VerboseLogging = value;
        }

        /// <summary>
        /// The last random map made, so a good one can be replayed. Plain get-only string: the options UI only shows
        /// those.
        /// </summary>
        [SettingsUISection(kSection, kStatusGroup)]
        public string LastMap => string.IsNullOrEmpty(LastMapRecord) ? "-" : LastMapRecord;

        /// <summary>Backing store for <see cref="LastMap"/>, kept in the .coc so it survives a restart.</summary>
        [SettingsUIHidden]
        public string LastMapRecord { get; set; } = string.Empty;

        public bool TryGetFixedSeed(out int seed)
        {
            return int.TryParse(m_Seed, NumberStyles.Integer, CultureInfo.InvariantCulture, out seed) && seed > 0;
        }

        public DropdownItem<string>[] GetBaseMapItems()
        {
            var items = new List<DropdownItem<string>>
            {
                new DropdownItem<string> { value = kAnyBaseMap, displayName = LocalizedString.Id(GetOptionLabelLocaleID("AnyBaseMap")) },
            };
            foreach (string name in RandomMapMenu.GetTemplateNames())
            {
                items.Add(new DropdownItem<string> { value = name, displayName = LocalizedString.Value(name) });
            }
            if (m_BaseMap != kAnyBaseMap && !items.Exists(i => i.value == m_BaseMap))
            {
                items.Add(new DropdownItem<string> { value = m_BaseMap, displayName = LocalizedString.Value(m_BaseMap) });
            }
            return items.ToArray();
        }

        public override void SetDefaults()
        {
            m_Seed = string.Empty;
            m_BaseMap = kAnyBaseMap;
            m_Hilliness = 1f;
            m_WaterAmount = 1f;
            m_ResourceAmount = 1f;
            m_ForestAmount = 1f;
            m_VerboseLogging = false;
#if DEV_BUILD
            m_ExperimentalFlags = string.Empty;
#endif
            m_OwnConnections = true;
            m_Preset = MapStyle.Surprise;
            Sea = SeaChoice.Random;
            Land = LandChoice.Random;
            River = RiverChoice.Random;
            Lakes = LakeChoice.Random;
            Region = RegionChoice.BaseMap;
            Streams = StreamChoice.Normal;
            LastMapRecord = string.Empty;
            LastSeed = 0;
            NextSeed = 0;
        }
    }
}
