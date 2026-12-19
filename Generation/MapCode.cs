using System;
using System.Globalization;

namespace RandomMap.Generation
{
    /// <summary>
    /// Compact, human-readable shareable map code (RM1-...) encoding every generator setting so players can share
    /// or replay an exact map in one string.
    /// Format: RM1-&lt;preset&gt;-&lt;region&gt;-&lt;streams&gt;-&lt;H&gt;.&lt;W&gt;.&lt;R&gt;.&lt;F&gt;-&lt;own&gt;-&lt;seed&gt;[@&lt;baseMap&gt;]
    /// </summary>
    public static class MapCode
    {
        public struct Data
        {
            public MapStyle Preset;
            public SeaChoice Sea;
            public LandChoice Land;
            public RiverChoice River;
            public LakeChoice Lakes;
            public RegionChoice Region;
            public StreamChoice Streams;
            public float Hilliness;
            public float WaterAmount;
            public float ResourceAmount;
            public float ForestAmount;
            public bool OwnConnections;
            public int Seed;
            /// <summary>Null or "*" means Any (random) base map.</summary>
            public string BaseMap;
        }

        private const string kPrefix = "RM1";

        public static string Encode(in Data d)
        {
            var ci = CultureInfo.InvariantCulture;
            string preset = d.Preset == MapStyle.Custom
                ? $"CU.{SeaCode(d.Sea)}.{LandCode(d.Land)}.{RiverCode(d.River)}.{LakeCode(d.Lakes)}"
                : d.River != RiverChoice.Random
                    ? $"{PresetCode(d.Preset)}.{RiverCode(d.River)}"
                    : PresetCode(d.Preset);
            int h = ClampInt((int)Math.Round(d.Hilliness * 10f), 5, 20);
            int w = ClampInt((int)Math.Round(d.WaterAmount * 10f), 5, 20);
            int r = ClampInt((int)Math.Round(d.ResourceAmount * 10f), 5, 20);
            int f = ClampInt((int)Math.Round(d.ForestAmount * 10f), 0, 15);
            string own = "1";
            string core = string.Format(ci, "{0}-{1}-{2}-{3}-{4}.{5}.{6}.{7}-{8}-{9}",
                kPrefix, preset, RegionCode(d.Region), StreamCode(d.Streams), h, w, r, f, own, Math.Max(1, d.Seed));
            string bm = (d.BaseMap ?? string.Empty).Trim();
            if (bm.Length > 0 && bm != "*")
            {
                return core + "@" + bm;
            }
            return core;
        }

        public static bool TryDecode(string input, out Data data)
        {
            data = default;
            if (string.IsNullOrWhiteSpace(input))
            {
                return false;
            }
            string raw = input.Trim();
            string baseMap = "*";
            int at = raw.IndexOf('@');
            if (at >= 0)
            {
                baseMap = raw.Substring(at + 1).Trim();
                if (baseMap.Length == 0)
                {
                    baseMap = "*";
                }
                raw = raw.Substring(0, at).Trim();
            }
            string[] parts = raw.Split('-');
            if (parts.Length != 7 || !string.Equals(parts[0], kPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!ParsePreset(parts[1], out MapStyle preset, out SeaChoice sea, out LandChoice land, out RiverChoice river, out LakeChoice lakes))
            {
                return false;
            }
            if (!ParseRegion(parts[2], out RegionChoice region))
            {
                return false;
            }
            if (!ParseStreams(parts[3], out StreamChoice streams))
            {
                return false;
            }
            string[] sliders = parts[4].Split('.');
            var ci = CultureInfo.InvariantCulture;
            if (sliders.Length != 4
                || !int.TryParse(sliders[0], NumberStyles.Integer, ci, out int h) || h < 5 || h > 20
                || !int.TryParse(sliders[1], NumberStyles.Integer, ci, out int w) || w < 5 || w > 20
                || !int.TryParse(sliders[2], NumberStyles.Integer, ci, out int r) || r < 5 || r > 20
                || !int.TryParse(sliders[3], NumberStyles.Integer, ci, out int f) || f < 0 || f > 15)
            {
                return false;
            }
            if (parts[5] != "0" && parts[5] != "1")
            {
                return false;
            }
            if (!int.TryParse(parts[6], NumberStyles.Integer, ci, out int seed) || seed <= 0)
            {
                return false;
            }

            data = new Data
            {
                Preset = preset,
                Sea = sea,
                Land = land,
                River = river,
                Lakes = lakes,
                Region = region,
                Streams = streams,
                Hilliness = h / 10f,
                WaterAmount = w / 10f,
                ResourceAmount = r / 10f,
                ForestAmount = f / 10f,
                // Legacy slot 5 ("0" or "1") accepted for backwards compatibility; RandomMap always routes its own connections.
                OwnConnections = true,
                Seed = seed,
                BaseMap = baseMap,
            };
            return true;
        }

        private static int ClampInt(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

        private static string PresetCode(MapStyle p)
        {
            switch (p)
            {
                case MapStyle.Surprise: return "SU";
                case MapStyle.Island: return "IS";
                case MapStyle.Archipelago: return "AR";
                case MapStyle.Coast: return "CO";
                case MapStyle.RiverValley: return "RV";
                case MapStyle.Mountains: return "MO";
                case MapStyle.Lakes: return "LA";
                case MapStyle.Custom: return "CU";
                default: throw new ArgumentOutOfRangeException(nameof(p), p, "no map-code letters for this style");
            }
        }

        private static bool ParsePreset(string s, out MapStyle preset, out SeaChoice sea, out LandChoice land, out RiverChoice river, out LakeChoice lakes)
        {
            preset = MapStyle.Surprise;
            sea = SeaChoice.Random;
            land = LandChoice.Random;
            river = RiverChoice.Random;
            lakes = LakeChoice.Random;
            string u = s.ToUpperInvariant();
            if (u.StartsWith("CU.", StringComparison.Ordinal))
            {
                string[] sub = u.Split('.');
                if (sub.Length != 5)
                {
                    return false;
                }
                preset = MapStyle.Custom;
                return ParseSea(sub[1], out sea) && ParseLand(sub[2], out land)
                    && ParseRiver(sub[3], out river) && ParseLakes(sub[4], out lakes);
            }
            string[] parts = u.Split('.');
            if (parts.Length > 2)
            {
                return false;
            }
            if (parts.Length == 2 && !ParseRiver(parts[1], out river))
            {
                return false;
            }
            switch (parts[0])
            {
                case "SU": preset = MapStyle.Surprise; return true;
                case "IS": preset = MapStyle.Island; return true;
                case "AR": preset = MapStyle.Archipelago; return true;
                case "CO": preset = MapStyle.Coast; return true;
                case "RV": preset = MapStyle.RiverValley; return true;
                case "MO": preset = MapStyle.Mountains; return true;
                case "LA": preset = MapStyle.Lakes; return true;
                default: return false;
            }
        }

        private static string SeaCode(SeaChoice c) => c == SeaChoice.None ? "N" : c == SeaChoice.Coast ? "C" : c == SeaChoice.Island ? "I" : c == SeaChoice.Archipelago ? "A" : "R";
        private static bool ParseSea(string s, out SeaChoice c)
        {
            switch (s)
            {
                case "R": c = SeaChoice.Random; return true;
                case "N": c = SeaChoice.None; return true;
                case "C": c = SeaChoice.Coast; return true;
                case "I": c = SeaChoice.Island; return true;
                case "A": c = SeaChoice.Archipelago; return true;
                default: c = SeaChoice.Random; return false;
            }
        }

        private static string LandCode(LandChoice c) => c == LandChoice.Flat ? "F" : c == LandChoice.Gentle ? "G" : c == LandChoice.Hilly ? "H" : c == LandChoice.Mountainous ? "M" : "R";
        private static bool ParseLand(string s, out LandChoice c)
        {
            switch (s)
            {
                case "R": c = LandChoice.Random; return true;
                case "F": c = LandChoice.Flat; return true;
                case "G": c = LandChoice.Gentle; return true;
                case "H": c = LandChoice.Hilly; return true;
                case "M": c = LandChoice.Mountainous; return true;
                default: c = LandChoice.Random; return false;
            }
        }

        private static string RiverCode(RiverChoice c) => c == RiverChoice.None ? "N" : c == RiverChoice.FlowingThrough ? "T" : c == RiverChoice.FromTheHills ? "H" : c == RiverChoice.FromALake ? "L" : c == RiverChoice.IntoALake ? "E" : "R";
        private static bool ParseRiver(string s, out RiverChoice c)
        {
            switch (s)
            {
                case "R": c = RiverChoice.Random; return true;
                case "N": c = RiverChoice.None; return true;
                case "T": c = RiverChoice.FlowingThrough; return true;
                case "H": c = RiverChoice.FromTheHills; return true;
                case "L": c = RiverChoice.FromALake; return true;
                case "E": c = RiverChoice.IntoALake; return true;
                default: c = RiverChoice.Random; return false;
            }
        }

        private static string LakeCode(LakeChoice c) => c == LakeChoice.None ? "N" : c == LakeChoice.Few ? "F" : c == LakeChoice.Many ? "M" : "R";
        private static bool ParseLakes(string s, out LakeChoice c)
        {
            switch (s)
            {
                case "R": c = LakeChoice.Random; return true;
                case "N": c = LakeChoice.None; return true;
                case "F": c = LakeChoice.Few; return true;
                case "M": c = LakeChoice.Many; return true;
                default: c = LakeChoice.Random; return false;
            }
        }

        private static string StreamCode(StreamChoice c) => c == StreamChoice.None ? "0" : c == StreamChoice.Few ? "F" : c == StreamChoice.Many ? "M" : "N";
        private static bool ParseStreams(string s, out StreamChoice c)
        {
            switch (s.ToUpperInvariant())
            {
                case "N": c = StreamChoice.Normal; return true;
                case "0": c = StreamChoice.None; return true;
                case "F": c = StreamChoice.Few; return true;
                case "M": c = StreamChoice.Many; return true;
                default: c = StreamChoice.Normal; return false;
            }
        }

        private static string RegionCode(RegionChoice r)
        {
            switch (r)
            {
                case RegionChoice.BaseMap: return "BM";
                case RegionChoice.Random: return "RN";
                case RegionChoice.Boreal: return "BO";
                case RegionChoice.Subarctic: return "SA";
                case RegionChoice.Fjords: return "FJ";
                case RegionChoice.Alpine: return "AL";
                case RegionChoice.Highlands: return "HI";
                case RegionChoice.Continental: return "CN";
                case RegionChoice.Mediterranean: return "ME";
                case RegionChoice.Subtropical: return "ST";
                case RegionChoice.Tropical: return "TR";
                case RegionChoice.Australian: return "AU";
                case RegionChoice.Desert: return "DE";
                case RegionChoice.Prairie: return "PR";
                case RegionChoice.DryHills: return "DH";
                default: return "BM";
            }
        }

        private static bool ParseRegion(string s, out RegionChoice r)
        {
            switch (s.ToUpperInvariant())
            {
                case "BM": r = RegionChoice.BaseMap; return true;
                case "RN": r = RegionChoice.Random; return true;
                case "BO": r = RegionChoice.Boreal; return true;
                case "SA": r = RegionChoice.Subarctic; return true;
                case "FJ": r = RegionChoice.Fjords; return true;
                case "AL": r = RegionChoice.Alpine; return true;
                case "HI": r = RegionChoice.Highlands; return true;
                case "CN": r = RegionChoice.Continental; return true;
                case "ME": r = RegionChoice.Mediterranean; return true;
                case "ST": r = RegionChoice.Subtropical; return true;
                case "TR": r = RegionChoice.Tropical; return true;
                case "AU": r = RegionChoice.Australian; return true;
                case "DE": r = RegionChoice.Desert; return true;
                case "PR": r = RegionChoice.Prairie; return true;
                case "DH": r = RegionChoice.DryHills; return true;
                default: r = RegionChoice.BaseMap; return false;
            }
        }
    }
}
