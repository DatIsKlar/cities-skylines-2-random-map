using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Colossal.UI.Binding;
using Game.UI;
using RandomMap.Generation;

namespace RandomMap.Systems
{
    /// <summary>
    /// The generator panel's link to the mod (the panel is UI/RandomMap.mjs, shown in the new-game screen when the
    /// "Random Map" entry is selected). "randomMap.panel" is the panel's state as JSON (settings plus choice lists);
    /// "randomMap.set"(key, value) changes one setting and saves. The same settings are on the options page.
    /// </summary>
    public partial class RandomMapUISystem : UISystemBase
    {
        private static readonly MapStyle[] kPresets =
        {
            MapStyle.Surprise, MapStyle.Island, MapStyle.Archipelago, MapStyle.Coast, MapStyle.RiverValley, MapStyle.Mountains,
            MapStyle.Lakes, MapStyle.Custom,
        };

        private static readonly string[] kPresetNames = Array.ConvertAll(kPresets, p => p.ToString());
        private static readonly string[] kSeaNames = Enum.GetNames(typeof(SeaChoice));
        private static readonly string[] kLandNames = Enum.GetNames(typeof(LandChoice));
        private static readonly string[] kRiverNames = Enum.GetNames(typeof(RiverChoice));
        private static readonly string[] kLakeNames = Enum.GetNames(typeof(LakeChoice));
        private static readonly string[] kStreamNames = Enum.GetNames(typeof(StreamChoice));
        private static readonly RegionChoice[] kRegions = (RegionChoice[])Enum.GetValues(typeof(RegionChoice));

        private List<string> m_BaseMaps;
        private string m_CachedKey;
        private string m_CachedState;

        protected override void OnCreate()
        {
            base.OnCreate();
            AddUpdateBinding(new GetterValueBinding<string>("randomMap", "panel", BuildState));
            AddBinding(new TriggerBinding<string, string>("randomMap", "set", OnSet));
#if DEV_BUILD
            AddBinding(m_Probe = new ValueBinding<string>("randomMap", "probe", string.Empty));
            AddBinding(new TriggerBinding<string>("randomMap", "probeReport", OnProbeReport));
#endif
        }

#if DEV_BUILD
        // Dev builds: the self-test drives the panel through UI/RandomMap.mjs's probe. A command is "<n>|<verb>[:args]"
        // (n makes each one a new value); the panel answers with "<n>|<json>" on probeReport.
        private ValueBinding<string> m_Probe;
        private int m_ProbeSeq;

        /// <summary>The last answer: its command number and JSON.</summary>
        public static int LastReportSeq = -1;
        public static string LastReport;

        /// <summary>Sends a probe command; returns its number, which the answer carries.</summary>
        public int SendProbe(string command)
        {
            m_ProbeSeq++;
            m_Probe.Update(m_ProbeSeq.ToString(CultureInfo.InvariantCulture) + "|" + command);
            return m_ProbeSeq;
        }

        private static void OnProbeReport(string report)
        {
            int bar = report.IndexOf('|');
            if (bar > 0 && int.TryParse(report.Substring(0, bar), NumberStyles.Integer, CultureInfo.InvariantCulture, out int seq))
            {
                LastReportSeq = seq;
                LastReport = report.Substring(bar + 1);
            }
            Mod.Log.Info("  ui probe: " + (report.Length > 1500 ? report.Substring(0, 1500) + "..." : report));
        }
#endif

        /// <summary>What each preset is made of, shown in the panel and copied into the parts when one is picked.</summary>
        private static void PresetParts(MapStyle preset, out SeaChoice sea, out LandChoice land, out RiverChoice river, out LakeChoice lakes)
        {
            sea = SeaChoice.Random;
            land = LandChoice.Random;
            river = RiverChoice.Random;
            lakes = LakeChoice.Random;
            switch (preset)
            {
                case MapStyle.Island: sea = SeaChoice.Island; land = LandChoice.Hilly; river = RiverChoice.None; break;
                case MapStyle.Archipelago: sea = SeaChoice.Archipelago; land = LandChoice.Hilly; river = RiverChoice.None; break;
                case MapStyle.Coast: sea = SeaChoice.Coast; land = LandChoice.Hilly; river = RiverChoice.None; break;
                case MapStyle.RiverValley: sea = SeaChoice.None; land = LandChoice.Hilly; river = RiverChoice.FlowingThrough; break;
                case MapStyle.Mountains: sea = SeaChoice.None; land = LandChoice.Mountainous; break;
                case MapStyle.Lakes: sea = SeaChoice.None; land = LandChoice.Gentle; river = RiverChoice.None; lakes = LakeChoice.Many; break;
            }
        }

        private static string PresetInfo(MapStyle preset)
        {
            switch (preset)
            {
                case MapStyle.Surprise: return "Every part rolled at random: any sea, land, river and lakes.";
                case MapStyle.Island: return "One large island in open sea. The road arrives by tunnel; ships and planes.";
                case MapStyle.Archipelago: return "A main island and several smaller ones, with narrow shallow channels to bridge.";
                case MapStyle.Coast: return "Land along the sea, with a ship lane to the coast.";
                case MapStyle.RiverValley: return "A wide valley with a river running across the map.";
                case MapStyle.Mountains: return "High mountain ranges round a basin; half the maps get a river.";
                case MapStyle.Lakes: return "Gentle land full of lakes.";
                default: return "Your own mix: set each part, or leave it on Random.";
            }
        }

        private static string Label(string id)
        {
            if (Enum.TryParse(id, out MapStyle style))
            {
                return RandomMapMenu.StyleName(style);
            }
            switch (id)
            {
                case "FlowingThrough": return "Flowing through";
                case "FromTheHills": return "From the hills";
                case "FromALake": return "From a lake";
                case "IntoALake": return "Into a lake";
                default: return id;
            }
        }

        private List<string> BaseMaps()
        {
            // The map list is fixed for the session; asking the asset database every frame is not.
            if (m_BaseMaps == null || m_BaseMaps.Count == 0)
            {
                m_BaseMaps = new List<string>(RandomMapMenu.GetTemplateNames());
            }
            return m_BaseMaps;
        }

        private string BuildState()
        {
            RandomMapSetting s = Mod.Settings;
            if (s == null)
            {
                return string.Empty;
            }
            List<string> baseMaps = BaseMaps();
            int seed = s.UpcomingSeed();
            bool fixedSeed = s.TryGetFixedSeed(out _);
            int hills = (int)Math.Round(s.Hilliness * 100f);
            int water = (int)Math.Round(s.WaterAmount * 100f);
            int resources = (int)Math.Round(s.ResourceAmount * 100f);
            int forest = (int)Math.Round(s.ForestAmount * 100f);
            string key = $"{(int)s.Preset}|{(int)s.Sea}|{(int)s.Land}|{(int)s.River}|{(int)s.Lakes}|{(int)s.Region}|{(int)s.Streams}|{hills}|{water}|{resources}|{forest}|{seed}|{fixedSeed}|{s.LastSeed}|{s.BaseMap}|{s.OwnConnections}|{baseMaps.Count}";
            if (key == m_CachedKey && m_CachedState != null)
            {
                return m_CachedState;
            }
            var sb = new StringBuilder(2048);
            sb.Append('{');
            Prop(sb, "preset", s.Preset.ToString());
            Prop(sb, "presetInfo", PresetInfo(s.Preset));
            SeaChoice sea = s.Sea;
            LandChoice land = s.Land;
            RiverChoice river = s.River;
            LakeChoice lakes = s.Lakes;
            if (s.Preset != MapStyle.Custom)
            {
                PresetParts(s.Preset, out sea, out land, out river, out lakes);
            }
            Prop(sb, "sea", sea.ToString());
            Prop(sb, "land", land.ToString());
            Prop(sb, "river", river.ToString());
            Prop(sb, "lakes", lakes.ToString());
            Options(sb, "presets", kPresetNames);
            Options(sb, "seas", kSeaNames);
            Options(sb, "lands", kLandNames);
            Options(sb, "rivers", kRiverNames);
            Options(sb, "lakeOptions", kLakeNames);
            Prop(sb, "region", s.Region.ToString());
            Prop(sb, "streams", s.Streams.ToString());
            Options(sb, "streamOptions", kStreamNames);
            sb.Append("\"regions\":[");
            for (int i = 0; i < kRegions.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":");
                Str(sb, kRegions[i].ToString());
                sb.Append(",\"name\":");
                Str(sb, Biomes.DisplayName(kRegions[i]));
                sb.Append('}');
            }
            sb.Append("],");
            Num(sb, "hills", hills);
            Num(sb, "water", water);
            Num(sb, "resources", resources);
            Num(sb, "forest", forest);
            Num(sb, "seed", seed);
            sb.Append("\"fixedSeed\":").Append(fixedSeed ? "true" : "false").Append(',');
            Num(sb, "lastSeed", s.LastSeed);
            Prop(sb, "baseMap", s.BaseMap);
            var maps = new List<string>(baseMaps.Count + 1) { RandomMapSetting.kAnyBaseMap };
            maps.AddRange(baseMaps);
            sb.Append("\"baseMaps\":[");
            for (int i = 0; i < maps.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":");
                Str(sb, maps[i]);
                sb.Append(",\"name\":");
                Str(sb, maps[i] == RandomMapSetting.kAnyBaseMap ? "Any (random)" : maps[i]);
                sb.Append('}');
            }
            sb.Append("],");
            sb.Append("\"own\":").Append(s.OwnConnections ? "true" : "false").Append(',');
#if DEV_BUILD
            sb.Append("\"devBuild\":true");
#else
            sb.Append("\"devBuild\":false");
#endif
            sb.Append('}');
            m_CachedKey = key;
            m_CachedState = sb.ToString();
            return m_CachedState;
        }

        private static void Prop(StringBuilder sb, string key, string value)
        {
            Str(sb, key);
            sb.Append(':');
            Str(sb, value);
            sb.Append(',');
        }

        private static void Num(StringBuilder sb, string key, int value)
        {
            Str(sb, key);
            sb.Append(':').Append(value.ToString(CultureInfo.InvariantCulture)).Append(',');
        }

        /// <summary>A list of {id, name} for a choice row.</summary>
        private static void Options(StringBuilder sb, string key, string[] ids)
        {
            Str(sb, key);
            sb.Append(":[");
            for (int i = 0; i < ids.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":");
                Str(sb, ids[i]);
                sb.Append(",\"name\":");
                Str(sb, Label(ids[i]));
                sb.Append('}');
            }
            sb.Append("],");
        }

        private static void Str(StringBuilder sb, string value)
        {
            sb.Append('"');
            foreach (char c in value ?? string.Empty)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': break;
                    default:
                        if (c < ' ') sb.Append(' '); else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        private void OnSet(string key, string value)
        {
            RandomMapSetting s = Mod.Settings;
            if (s == null)
            {
                return;
            }
            try
            {
                var ci = CultureInfo.InvariantCulture;
                switch (key)
                {
                    case "preset":
                        if (Enum.TryParse(value, out MapStyle preset))
                        {
                            if (preset == MapStyle.Custom && s.Preset != MapStyle.Custom)
                            {
                                CopyPresetToCustom(s);
                            }
                            s.Preset = preset;
                        }
                        break;
                    case "sea":
                    case "land":
                    case "river":
                    case "lakes":
                        if (s.Preset != MapStyle.Custom)
                        {
                            CopyPresetToCustom(s);
                            s.Preset = MapStyle.Custom;
                        }
                        if (key == "sea" && Enum.TryParse(value, out SeaChoice sc)) s.Sea = sc;
                        if (key == "land" && Enum.TryParse(value, out LandChoice lc)) s.Land = lc;
                        if (key == "river" && Enum.TryParse(value, out RiverChoice rc)) s.River = rc;
                        if (key == "lakes" && Enum.TryParse(value, out LakeChoice kc)) s.Lakes = kc;
                        break;
                    case "hills":
                        s.Hilliness = int.Parse(value, ci) / 100f;
                        break;
                    case "water":
                        s.WaterAmount = int.Parse(value, ci) / 100f;
                        break;
                    case "resources":
                        s.ResourceAmount = int.Parse(value, ci) / 100f;
                        break;
                    case "forest":
                        s.ForestAmount = int.Parse(value, ci) / 100f;
                        break;
                    case "seed":
                        // A typed seed (kept for every map until changed), "last" for the last map's seed.
                        if (value == "last")
                        {
                            if (s.LastSeed > 0) s.Seed = s.LastSeed.ToString(ci);
                        }
                        else if (int.TryParse(value.Trim(), NumberStyles.Integer, ci, out int typed) && typed > 0)
                        {
                            s.Seed = typed.ToString(ci);
                        }
                        break;
                    case "dice":
                        // A new random seed, shown now and used for the next map; a new one after each map.
                        s.Seed = string.Empty;
                        s.NextSeed = RandomMapSetting.RollSeed();
                        break;
                    case "seedMode":
                        // "same": keep the shown seed for every map; "new": a new seed after each map.
                        int shown = s.UpcomingSeed();
                        if (value == "same")
                        {
                            s.Seed = shown.ToString(ci);
                        }
                        else
                        {
                            s.Seed = string.Empty;
                            s.NextSeed = shown;
                        }
                        break;
                    case "baseMap":
                        s.BaseMap = value;
                        break;
                    case "region":
                        if (Enum.TryParse(value, out RegionChoice region)) s.Region = region;
                        break;
                    case "streams":
                        if (Enum.TryParse(value, out StreamChoice streams)) s.Streams = streams;
                        break;
                    case "own":
                        s.OwnConnections = value == "true";
                        break;
                    default:
                        Mod.Log.Warn($"map generator panel: unknown setting '{key}'");
                        return;
                }
                s.ApplyAndSave();
            }
            catch (Exception e)
            {
                Mod.Log.Warn(e, $"map generator panel: setting {key} = '{value}' failed");
            }
        }

        private static void CopyPresetToCustom(RandomMapSetting s)
        {
            PresetParts(s.Preset, out SeaChoice sea, out LandChoice land, out RiverChoice river, out LakeChoice lakes);
            s.Sea = sea;
            s.Land = land;
            s.River = river;
            s.Lakes = lakes;
        }
    }
}
