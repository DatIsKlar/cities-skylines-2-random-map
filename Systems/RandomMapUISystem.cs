using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using Colossal.UI.Binding;
using Game.UI;
using RandomMap.Generation;

namespace RandomMap.Systems
{
    /// <summary>
    /// The generator panel's link to the mod (the panel is UI/RandomMap.mjs, shown in the new-game screen when the
    /// "Random Map" entry is selected). "randomMap.panel" is the panel's state as JSON (settings, choice lists,
    /// blurbs, shareable map code); "randomMap.preview" streams the async 2D shaded-relief map preview;
    /// "randomMap.set"(key, value) changes one setting and saves.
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
        private static readonly string[] kLakeNames = { nameof(LakeChoice.None), nameof(LakeChoice.Random), nameof(LakeChoice.Few), nameof(LakeChoice.Many) };
        private static readonly string[] kStreamNames = { nameof(StreamChoice.None), nameof(StreamChoice.Few), nameof(StreamChoice.Normal), nameof(StreamChoice.Many) };
        private static readonly RegionChoice[] kRegions =
        {
            RegionChoice.Random, RegionChoice.BaseMap, RegionChoice.Alpine, RegionChoice.Fjords, RegionChoice.Subarctic,
            RegionChoice.Boreal, RegionChoice.Highlands, RegionChoice.Continental, RegionChoice.Prairie, RegionChoice.Mediterranean,
            RegionChoice.Subtropical, RegionChoice.Tropical, RegionChoice.DryHills, RegionChoice.Desert, RegionChoice.Australian,
        };

        private List<string> m_BaseMaps;
        private string m_CachedKey;
        private string m_CachedState;
        private int m_CodeFeedbackSeq;
        private string m_CodeFeedback = string.Empty;

        // Async 2D preview state (one worker at a time; main thread only reads finished JSON in OnUpdate).
        private ValueBinding<string> m_PreviewBinding;
        private readonly object m_PreviewLock = new object();
        private bool m_PreviewRunning;
        private bool m_Disposed;
        private string m_LastPreviewKey;
        private string m_PendingPreviewKey;
        private PreviewSpec m_PendingPreviewSpec;
        private string m_CompletedPreviewJson;
        private static RandomMapUISystem s_Instance;

        private struct PreviewSpec
        {
            public string Key;
            public MapStyle Preset;
            public SeaChoice Sea;
            public LandChoice Land;
            public RiverChoice River;
            public LakeChoice Lakes;
            public RegionChoice Region;
            public StreamChoice Streams;
            public float Hilliness;
            public float WaterAmount;
            public int Seed;
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            s_Instance = this;
            AddUpdateBinding(new GetterValueBinding<string>("randomMap", "panel", BuildState));
            AddBinding(m_PreviewBinding = new ValueBinding<string>("randomMap", "preview", "{}"));
            AddBinding(new ValueBinding<string>("randomMap", "thumbnail", BuildThumbnailSafe()));
            AddBinding(new TriggerBinding<string, string>("randomMap", "set", OnSet));
            AddBinding(new TriggerBinding<string>("randomMap", "requestPreview", OnRequestPreview));
#if DEV_BUILD
            AddBinding(m_Probe = new ValueBinding<string>("randomMap", "probe", string.Empty));
            AddBinding(new TriggerBinding<string>("randomMap", "probeReport", OnProbeReport));
#endif
        }

        protected override void OnDestroy()
        {
            lock (m_PreviewLock)
            {
                m_Disposed = true;
                m_PendingPreviewKey = null;
                m_CompletedPreviewJson = null;
            }
            if (s_Instance == this)
            {
                s_Instance = null;
            }
            base.OnDestroy();
        }

        /// <summary>Drops any queued preview work when starting a new game so the preview worker does not compete with load.</summary>
        internal static void CancelPendingPreview()
        {
            RandomMapUISystem ui = s_Instance;
            if (ui == null)
            {
                return;
            }
            lock (ui.m_PreviewLock)
            {
                ui.m_PendingPreviewKey = null;
            }
        }

        private static string BuildThumbnailSafe()
        {
            try
            {
                return PreviewImage.GetCardThumbnailDataUrl();
            }
            catch (Exception e)
            {
                Mod.Log.Warn(e, "Building custom Random Map card thumbnail failed.");
                return string.Empty;
            }
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();
            string ready = null;
            lock (m_PreviewLock)
            {
                if (m_CompletedPreviewJson != null)
                {
                    ready = m_CompletedPreviewJson;
                    m_CompletedPreviewJson = null;
                }
            }
            if (ready != null && m_PreviewBinding != null)
            {
                m_PreviewBinding.Update(ready);
            }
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
        private static void PresetParts(MapStyle preset, out SeaChoice sea, out LandChoice land, out LakeChoice lakes)
        {
            sea = SeaChoice.Random;
            land = LandChoice.Random;
            lakes = LakeChoice.Random;
            switch (preset)
            {
                case MapStyle.Island: sea = SeaChoice.Island; land = LandChoice.Hilly; break;
                case MapStyle.Archipelago: sea = SeaChoice.Archipelago; land = LandChoice.Hilly; break;
                case MapStyle.Coast: sea = SeaChoice.Coast; land = LandChoice.Hilly; break;
                case MapStyle.RiverValley: sea = SeaChoice.None; land = LandChoice.Hilly; break;
                case MapStyle.Mountains: sea = SeaChoice.None; land = LandChoice.Mountainous; break;
                case MapStyle.Lakes: sea = SeaChoice.None; land = LandChoice.Gentle; lakes = LakeChoice.Many; break;
            }
        }

        private static string PresetInfo(MapStyle preset)
        {
            switch (preset)
            {
                case MapStyle.Surprise: return "Every part rolled at random: any sea, land, river and lakes.";
                case MapStyle.Island: return "One large island in open sea. The road arrives by tunnel; ships and planes.";
                case MapStyle.Archipelago: return "Fractured rocky islands with sheltered sounds and narrow channels to bridge.";
                case MapStyle.Coast: return "Land along the sea, with headlands, bays, and a ship lane to the coast.";
                case MapStyle.RiverValley: return "A wide alluvial valley with a meandering river running across the map.";
                case MapStyle.Mountains: return "Directional mountain ranges round a basin; half the maps get a river.";
                case MapStyle.Lakes: return "Gentle lakeland full of basins and interconnected ponds.";
                default: return "Your own mix: set Sea, Land, River and Lakes below, or leave any on Random.";
            }
        }

        private static string RegionInfo(RegionChoice region)
        {
            switch (region)
            {
                case RegionChoice.BaseMap: return "Keeps the chosen base map's climate, ground textures, and tree species.";
                case RegionChoice.Random: return "Picks one of the 13 world regions from the seed.";
                case RegionChoice.Boreal: return "Cool northern spruce, pine and birch forests, glacial lakes and shield ore.";
                case RegionChoice.Subarctic: return "Low tree line, open tundra scrub, ice-scoured lakes and polar seasons.";
                case RegionChoice.Fjords: return "Steep coastal mountains, deep glacial inlets, spruce and cool polar climate.";
                case RegionChoice.Alpine: return "High mountain valleys, glacial U-troughs, spruce slopes and snowy winters.";
                case RegionChoice.Highlands: return "Wind-swept moors, rugged uplands, sparse pine/birch and cool wet weather.";
                case RegionChoice.Continental: return "Four distinct seasons, mixed oak/maple/pine woods and fertile river plains.";
                case RegionChoice.Mediterranean: return "Warm dry summers, sunny coastal hills, cypress, olive and pine groves.";
                case RegionChoice.Subtropical: return "Warm humid hills, dense streams and lush broad-leaf and bamboo-like woods.";
                case RegionChoice.Tropical: return "Hot year-round, palms along beaches, heavy rain and dense stream networks.";
                case RegionChoice.Australian: return "Red-earth bushland, open eucalyptus/dry woodland and sparse seasonal washes.";
                case RegionChoice.Desert: return "Red rock canyons, dry arroyos, flat salt-pan playas, cactus and river oases.";
                case RegionChoice.Prairie: return "Wide open plains, rich farmland, sedimentary oil basins and riverside trees.";
                case RegionChoice.DryHills: return "Arid ranchland, ochre slopes, shaded-side woods and dry piedmont washes.";
                default: return string.Empty;
            }
        }

        private static string SeaLabel(string id) => id == nameof(SeaChoice.None) ? "Inland" : id;

        private static string LandLabel(string id) => id == nameof(LandChoice.Mountainous) ? "Mountains" : id;

        private static string RiverLabel(string id)
        {
            switch (id)
            {
                case nameof(RiverChoice.None): return "No River";
                case nameof(RiverChoice.FlowingThrough): return "Crosses Map";
                case nameof(RiverChoice.FromTheHills): return "Starts in Hills";
                case nameof(RiverChoice.FromALake): return "Out of Lake";
                case nameof(RiverChoice.IntoALake): return "Into Lake";
                default: return id;
            }
        }

        private static string RiverInfo(string id)
        {
            switch (id)
            {
                case nameof(RiverChoice.Random): return "Picks a river type from the seed (rarer on islands).";
                case nameof(RiverChoice.None): return "No main river; only optional streams and lakes.";
                case nameof(RiverChoice.FlowingThrough): return "A main river enters one map edge and flows out another.";
                case nameof(RiverChoice.FromTheHills): return "A river rises from a highland spring and flows to the sea or edge.";
                case nameof(RiverChoice.FromALake): return "A river drains out of an inland lake.";
                case nameof(RiverChoice.IntoALake): return "A river flows down into a terminal lake on the map.";
                default: return string.Empty;
            }
        }

        private static string Label(string id)
        {
            if (Enum.TryParse(id, out MapStyle style))
            {
                return RandomMapMenu.StyleName(style);
            }
            return id;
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

        /// <summary>A 0..1 slider value as the whole percent shown in the panel.</summary>
        private static int Pct(float value) => (int)Math.Round(value * 100f);

        private static string MakePreviewKey(RandomMapSetting s, int seed)
        {
            int hills = Pct(s.Hilliness);
            int water = Pct(s.WaterAmount);
            return $"{(int)s.Preset}|{(int)s.Sea}|{(int)s.Land}|{(int)s.River}|{(int)s.Lakes}|{(int)s.Region}|{(int)s.Streams}|{hills}|{water}|{seed}";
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
            int hills = Pct(s.Hilliness);
            int water = Pct(s.WaterAmount);
            int resources = Pct(s.ResourceAmount);
            int forest = Pct(s.ForestAmount);
            string previewKey = MakePreviewKey(s, seed);
            string key = $"{previewKey}|{resources}|{forest}|{fixedSeed}|{s.LastSeed}|{s.BaseMap}|{baseMaps.Count}|{m_CodeFeedbackSeq}";
            if (key == m_CachedKey && m_CachedState != null)
            {
                return m_CachedState;
            }
            string mapCode = MapCode.Encode(new MapCode.Data
            {
                Preset = s.Preset,
                Sea = s.Sea,
                Land = s.Land,
                River = s.River,
                Lakes = s.Lakes,
                Region = s.Region,
                Streams = s.Streams,
                Hilliness = s.Hilliness,
                WaterAmount = s.WaterAmount,
                ResourceAmount = s.ResourceAmount,
                ForestAmount = s.ForestAmount,
                Seed = seed,
                BaseMap = s.BaseMap,
            });

            var sb = new StringBuilder(2560);
            sb.Append('{');
            Prop(sb, "preset", s.Preset.ToString());
            Prop(sb, "presetInfo", PresetInfo(s.Preset));
            SeaChoice sea = s.Sea;
            LandChoice land = s.Land;
            LakeChoice lakes = s.Lakes;
            if (s.Preset != MapStyle.Custom)
            {
                PresetParts(s.Preset, out sea, out land, out lakes);
            }
            Prop(sb, "sea", sea.ToString());
            Prop(sb, "land", land.ToString());
            Prop(sb, "river", s.River.ToString());
            Prop(sb, "lakes", lakes.ToString());
            Options(sb, "presets", kPresetNames);
            Options(sb, "seas", kSeaNames, SeaLabel);
            Options(sb, "lands", kLandNames, LandLabel);
            OptionsWithInfo(sb, "rivers", kRiverNames, RiverLabel, RiverInfo);
            Options(sb, "lakeOptions", kLakeNames);
            Prop(sb, "region", s.Region.ToString());
            Prop(sb, "regionInfo", RegionInfo(s.Region));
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
                sb.Append(",\"info\":");
                Str(sb, RegionInfo(kRegions[i]));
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
            Prop(sb, "mapCode", mapCode);
            Prop(sb, "codeFeedback", m_CodeFeedback);
            Num(sb, "codeFeedbackSeq", m_CodeFeedbackSeq);
            Prop(sb, "previewKey", previewKey);
            Prop(sb, "baseMap", s.BaseMap);
            var maps = new List<string>(baseMaps.Count + 2) { RandomMapSetting.kAnyBaseMap };
            maps.AddRange(baseMaps);
            if (s.BaseMap != RandomMapSetting.kAnyBaseMap && !maps.Contains(s.BaseMap))
            {
                maps.Add(s.BaseMap);
            }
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

        private void OnRequestPreview(string forceFlag)
        {
            RandomMapSetting s = Mod.Settings;
            if (s == null)
            {
                return;
            }
            int seed = s.UpcomingSeed();
            string key = MakePreviewKey(s, seed);
            bool force = forceFlag == "force";
            var spec = new PreviewSpec
            {
                Key = key,
                Preset = s.Preset,
                Sea = s.Sea,
                Land = s.Land,
                River = s.River,
                Lakes = s.Lakes,
                Region = s.Region,
                Streams = s.Streams,
                Hilliness = s.Hilliness,
                WaterAmount = s.WaterAmount,
                Seed = seed,
            };

            bool startNow = false;
            lock (m_PreviewLock)
            {
                if (m_Disposed)
                {
                    return;
                }
                if (!force && !m_PreviewRunning && key == m_LastPreviewKey)
                {
                    return;
                }
                m_PendingPreviewKey = key;
                m_PendingPreviewSpec = spec;
                if (!m_PreviewRunning)
                {
                    m_PreviewRunning = true;
                    startNow = true;
                }
            }
            if (startNow)
            {
                Task.Run(PreviewWorkerLoop);
            }
        }

        private void PreviewWorkerLoop()
        {
            while (true)
            {
                PreviewSpec spec;
                lock (m_PreviewLock)
                {
                    if (m_Disposed || m_PendingPreviewKey == null)
                    {
                        m_PreviewRunning = false;
                        return;
                    }
                    spec = m_PendingPreviewSpec;
                    m_PendingPreviewKey = null;
                }
                string json = BuildPreviewJson(spec, out bool ok);
                lock (m_PreviewLock)
                {
                    if (m_Disposed)
                    {
                        m_PreviewRunning = false;
                        return;
                    }
                    // Only publish if no newer request has superseded this one; never cache failed keys so retry works.
                    if (m_PendingPreviewKey == null)
                    {
                        if (ok)
                        {
                            m_LastPreviewKey = spec.Key;
                        }
                        m_CompletedPreviewJson = json;
                        m_PreviewRunning = false;
                        return;
                    }
                }
            }
        }

        private static string BuildPreviewJson(PreviewSpec spec, out bool ok)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                const float sea = RandomMapLoadSystem.kDefaultSeaAboveMin;
                var req = new GenRequest
                {
                    m_Seed = spec.Seed,
                    m_Style = spec.Preset,
                    m_Sea = spec.Sea,
                    m_Land = spec.Land,
                    m_River = spec.River,
                    m_Lakes = spec.Lakes,
                    m_Region = spec.Region,
                    m_Streams = GenRequest.StreamDensity(spec.Streams),
                    m_SeaLevel = sea,
                    m_MinHeight = 0f,
                    m_MaxHeight = 4096f,
                    m_Hilliness = spec.Hilliness,
                    m_WaterAmount = spec.WaterAmount,
                    m_Resolution = 1024,
                    m_WorldResolution = 0,
                    m_TreeTarget = 0,
                    m_ChooseStart = true,
                    m_StartTileCount = 9,
                };
                req.SetFlag(Flags.NoProceduralRocks);
                req.SetFlag(Flags.NoPaintedSurfaces);
                GenResult res = TerrainGenerator.Generate(req);
                string dataUrl = PreviewImage.RenderResultDataUrl(res, sea, 256);
                sw.Stop();

                var parts = new List<string>(4)
                {
                    string.Format(CultureInfo.InvariantCulture, "Land {0:P0}", res.m_LandFraction),
                };
                if (res.m_Lakes != null && res.m_Lakes.Count > 0)
                {
                    parts.Add(res.m_Lakes.Count == 1 ? "1 lake" : $"{res.m_Lakes.Count} lakes");
                }
                if (res.m_RiverLineX != null && res.m_RiverLineX.Length > 1)
                {
                    parts.Add("River");
                }
                if (res.m_Biome != null)
                {
                    parts.Add(res.m_Biome.m_Name);
                }
                string summary = string.Join(" · ", parts);
                string recipe = string.IsNullOrEmpty(res.m_Recipe) ? RandomMapMenu.StyleName(res.m_Style) : res.m_Recipe;

                int landPct = (int)Math.Round(res.m_LandFraction * 100f);
                int lakeCount = res.m_Lakes != null ? res.m_Lakes.Count : 0;
                bool hasRiver = res.m_RiverLineX != null && res.m_RiverLineX.Length > 1;
                string biomeName = res.m_Biome != null ? res.m_Biome.m_Name : string.Empty;

                var sb = new StringBuilder(dataUrl.Length + 320);
                sb.Append('{');
                Prop(sb, "key", spec.Key);
                Prop(sb, "status", "ok");
                Prop(sb, "image", dataUrl);
                Prop(sb, "summary", summary);
                Prop(sb, "recipe", recipe);
                Num(sb, "landPct", landPct);
                Num(sb, "lakeCount", lakeCount);
                sb.Append("\"hasRiver\":").Append(hasRiver ? "true" : "false").Append(',');
                Prop(sb, "biomeName", biomeName);
                Num(sb, "ms", (int)sw.ElapsedMilliseconds);
                sb.Append("\"seed\":").Append(spec.Seed.ToString(CultureInfo.InvariantCulture)).Append('}');
                ok = true;
                return sb.ToString();
            }
            catch (Exception e)
            {
                Mod.Log.Warn(e, "map generator preview failed");
                var sb = new StringBuilder(128);
                sb.Append('{');
                Prop(sb, "key", spec.Key);
                Prop(sb, "status", "error");
                sb.Append("\"image\":\"\"}");
                ok = false;
                return sb.ToString();
            }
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
        private static void Options(StringBuilder sb, string key, string[] ids, Func<string, string> labelFn = null)
        {
            Str(sb, key);
            sb.Append(":[");
            for (int i = 0; i < ids.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":");
                Str(sb, ids[i]);
                sb.Append(",\"name\":");
                Str(sb, labelFn != null ? labelFn(ids[i]) : Label(ids[i]));
                sb.Append('}');
            }
            sb.Append("],");
        }

        private static void OptionsWithInfo(StringBuilder sb, string key, string[] ids, Func<string, string> labelFn, Func<string, string> infoFn)
        {
            Str(sb, key);
            sb.Append(":[");
            for (int i = 0; i < ids.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":");
                Str(sb, ids[i]);
                sb.Append(",\"name\":");
                Str(sb, labelFn(ids[i]));
                sb.Append(",\"info\":");
                Str(sb, infoFn(ids[i]));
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
                            if (preset == MapStyle.RiverValley && s.River == RiverChoice.None)
                            {
                                s.River = RiverChoice.Random;
                            }
                            s.Preset = preset;
                        }
                        break;
                    case "river":
                        if (Enum.TryParse(value, out RiverChoice rc)) s.River = rc;
                        break;
                    case "sea":
                    case "land":
                    case "lakes":
                        if (s.Preset != MapStyle.Custom)
                        {
                            CopyPresetToCustom(s);
                        }
                        if (key == "sea" && Enum.TryParse(value, out SeaChoice sc)) s.Sea = sc;
                        if (key == "land" && Enum.TryParse(value, out LandChoice lc)) s.Land = lc;
                        if (key == "lakes" && Enum.TryParse(value, out LakeChoice kc)) s.Lakes = kc;
                        // All parts on Random matches Surprise Me identically and keeps the map code compact.
                        s.Preset = (s.Sea == SeaChoice.Random && s.Land == LandChoice.Random && s.Lakes == LakeChoice.Random)
                            ? MapStyle.Surprise
                            : MapStyle.Custom;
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
                    case "code":
                        if (MapCode.TryDecode(value, out MapCode.Data d))
                        {
                            s.Preset = d.Preset;
                            if (d.Preset == MapStyle.Custom)
                            {
                                s.Sea = d.Sea;
                                s.Land = d.Land;
                                s.Lakes = d.Lakes;
                            }
                            s.River = d.River;
                            s.Region = d.Region;
                            s.Streams = d.Streams;
                            s.Hilliness = d.Hilliness;
                            s.WaterAmount = d.WaterAmount;
                            s.ResourceAmount = d.ResourceAmount;
                            s.ForestAmount = d.ForestAmount;
                            s.BaseMap = string.IsNullOrEmpty(d.BaseMap) ? RandomMapSetting.kAnyBaseMap : d.BaseMap;
                            s.Seed = d.Seed.ToString(ci);
                            m_CodeFeedback = "Applied";
                            m_CodeFeedbackSeq++;
                        }
                        else
                        {
                            m_CodeFeedback = "Invalid code";
                            m_CodeFeedbackSeq++;
                            return;
                        }
                        break;
                    case "reset":
                    {
                        int lastSeed = s.LastSeed;
                        string lastRecord = s.LastMapRecord;
                        s.SetDefaults();
                        s.LastSeed = lastSeed;
                        s.LastMapRecord = lastRecord;
                        s.NextSeed = RandomMapSetting.RollSeed();
                        m_CodeFeedback = "Defaults restored";
                        m_CodeFeedbackSeq++;
                        break;
                    }
                    case "baseMap":
                        s.BaseMap = value;
                        break;
                    case "region":
                        if (Enum.TryParse(value, out RegionChoice region)) s.Region = region;
                        break;
                    case "streams":
                        if (Enum.TryParse(value, out StreamChoice streams)) s.Streams = streams;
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
            PresetParts(s.Preset, out SeaChoice sea, out LandChoice land, out LakeChoice lakes);
            s.Sea = sea;
            s.Land = land;
            s.Lakes = lakes;
        }
    }
}
