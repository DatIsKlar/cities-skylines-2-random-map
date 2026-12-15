using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using RandomMap.Generation;

/// <summary>
/// What to do with the request beyond style, seed and mix. <see cref="Sweep"/> is the request the sweep builds, so a
/// replay of a swept map is the same map; every other preset says what it changes. Differences are explicit fields.
/// </summary>
internal sealed class MapSpecOptions
{
    /// <summary>Own connections, choose-start, start tile count = start areas, vanilla constraints cleared.</summary>
    public bool Own = true;
    /// <summary>m_WorldResolution = 0 (no world map). false keeps the request's 4096 (dump and render write a world map).</summary>
    public bool FlatWorld = true;
    /// <summary>Replay what the game does (spec has base=): keep the world heightmap request and the game's tree target; false = sweep simplifications (flat world, tree target 0) even with base=.</summary>
    public bool GameFaithful = true;
    /// <summary>m_TreeTarget; -1 leaves the request's own value (0).</summary>
    public int TreeTarget = 0;
    /// <summary>Constraints (and start areas) from a mod-dumped request instead of the synthetic stand-in.</summary>
    public string ConstraintsFile;

    /// <summary>Exactly what Sweep.Run builds (without --constraints the synthetic request).</summary>
    public static MapSpecOptions Sweep(string constraintsFile = null) => new MapSpecOptions { ConstraintsFile = constraintsFile, GameFaithful = false };
}

/// <summary>
/// One map: <c>Style:seed[:mix]</c>, the sweep's --only syntax. The mix is key=value pairs separated by comma, '+' or
/// space (keys sea, land, river, lakes, region, streams, landshape, erosion, plus flag.<name>=1|0 and flags=a|b, Generation/Flags.cs). The MIX environment variable is still
/// read as a base (the spec's own pairs win), as the sweep always did. Unknown keys or values are errors.
/// </summary>
internal sealed class MapSpec
{
    private static readonly string[] KeyOrder = { "base", "sea", "land", "river", "lakes", "region", "streams", "landshape", "erosion" };

    public MapStyle Style { get; }
    public int Seed { get; }
    /// <summary>Effective mix (environment first, then the spec's own), one value per key, in KeyOrder.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Mix { get; }

    private MapSpec(MapStyle style, int seed, Dictionary<string, string> mix)
    {
        Style = style;
        Seed = seed;
        Mix = KeyOrder.Where(mix.ContainsKey).Concat(mix.Keys.Where(k => k.StartsWith("flag.", StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal))
            .Select(k => new KeyValuePair<string, string>(k, mix[k])).ToList();
    }

    /// <summary>Parses Style:seed[:mix] (a trailing #comment is ignored). Throws ArgumentException with a clear message.</summary>
    public static MapSpec Parse(string text, bool useEnvMix = true)
    {
        string[] f = text.Split('#')[0].Trim().Split(':', 3);
        if (f.Length < 2)
        {
            throw new ArgumentException($"map spec '{text}': expected Style:seed[:key=value,...]");
        }
        return Create(f[0], f[1], f.Length > 2 ? f[2] : "", useEnvMix, text);
    }

    /// <summary>Style, seed and a mix string given separately (commands that take them as separate arguments).</summary>
    public static MapSpec Create(string style, string seed, string ownMix = "", bool useEnvMix = true, string what = null)
    {
        what ??= $"{style}:{seed}";
        if (!Enum.TryParse(style.Trim(), true, out MapStyle st) || !Enum.IsDefined(typeof(MapStyle), st) || char.IsDigit(style.Trim()[0]))
        {
            throw new ArgumentException($"map spec '{what}': unknown style '{style}' (known: {string.Join(", ", Enum.GetNames(typeof(MapStyle)))})");
        }
        if (!int.TryParse(seed.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sd))
        {
            throw new ArgumentException($"map spec '{what}': seed '{seed}' is not an integer");
        }
        var mix = new Dictionary<string, string>();
        if (useEnvMix)
        {
            Collect(mix, Environment.GetEnvironmentVariable("MIX") ?? "", "MIX environment variable");
        }
        Collect(mix, ownMix, $"map spec '{what}'");
        return new MapSpec(st, sd, mix);
    }

    private static void Collect(Dictionary<string, string> into, string text, string where)
    {
        foreach (string part in text.Split(new[] { ' ', ',', '+', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string[] kv = part.Split('=');
            if (kv.Length != 2 || kv[0].Length == 0 || kv[1].Length == 0)
            {
                throw new ArgumentException($"{where}: '{part}' is not key=value");
            }
            string key = kv[0].ToLowerInvariant();
            if (key == "flags")
            {
                // flags=a|b: several flags at once ('+' and ',' already separate mix parts)
                var known = new List<string>();
                var unknown = new List<string>();
                Flags.ParseList(kv[1], known, unknown, new[] { '|' });
                if (unknown.Count > 0)
                {
                    Flags.Validate(unknown[0], where);
                }
                foreach (string name in known)
                {
                    into["flag." + name] = "1";
                }
                continue;
            }
            if (key.StartsWith("flag.", StringComparison.Ordinal))
            {
                string fname = Flags.Validate(key.Substring(5), where);
                if (kv[1] == "1")
                {
                    into["flag." + fname] = "1";
                }
                else if (kv[1] == "0")
                {
                    into.Remove("flag." + fname);
                }
                else
                {
                    throw new ArgumentException($"{where}: flag value '{kv[1]}' for {fname} must be 1 or 0");
                }
                continue;
            }
            if (Array.IndexOf(KeyOrder, key) < 0)
            {
                throw new ArgumentException($"{where}: unknown mix key '{kv[0]}' (known: {string.Join(", ", KeyOrder)}, flag.<name>=1|0, flags=a|b; flags: {Flags.KnownList()})");
            }
            if (key == "base")
            {
                BaseFile(kv[1], where); // validates the name
            }
            else
            {
                Check(key, kv[1], where);
            }
            into[key] = kv[1];
        }
    }

    /// <summary>Default region of a replayed base-map run: the Region option the in-game matrix runs had (settings value, not the base map's).</summary>
    public const RegionChoice kBaseDefaultRegion = RegionChoice.Subarctic;

    /// <summary>The request tsv the mod dumped for a base map: name (spaces or underscores) in $RANDOMMAP_REQ_DIR, else Preview/bases.</summary>
    public static string BaseFile(string name, string where)
    {
        string file = "RandomMap-request-" + GenRequest.SanitizeBaseName(name) + ".tsv";
        string legacy = "RandomMap-request-" + name.Trim().Replace(' ', '_').Replace('-', '_') + ".tsv";
        var dirs = new List<string>();
        string env = Environment.GetEnvironmentVariable("RANDOMMAP_REQ_DIR");
        if (!string.IsNullOrEmpty(env)) dirs.Add(env);
        for (string d = AppContext.BaseDirectory; !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
        {
            dirs.Add(Path.Combine(d, "bases"));
            dirs.Add(Path.Combine(d, "Preview", "bases"));
        }
        foreach (string d in dirs)
        {
            string p = Path.Combine(d, file);
            if (File.Exists(p)) return p;
            if (legacy != file)
            {
                string lp = Path.Combine(d, legacy);
                if (File.Exists(lp)) return lp;
            }
        }
        throw new ArgumentException($"{where}: no request file {file} (looked in $RANDOMMAP_REQ_DIR and Preview/bases; the mod writes it to the game's Logs folder, copy it from there or point RANDOMMAP_REQ_DIR at that folder)");
    }

    private static T Choice<T>(string key, string value, string where) where T : struct, Enum
    {
        if (!Enum.TryParse(value, true, out T r) || !Enum.IsDefined(typeof(T), r) || char.IsDigit(value[0]))
        {
            throw new ArgumentException($"{where}: bad value '{value}' for {key} (known: {string.Join(", ", Enum.GetNames(typeof(T)))})");
        }
        return r;
    }

    private static float Number(string key, string value, string where)
    {
        if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float r) || float.IsNaN(r) || float.IsInfinity(r))
        {
            throw new ArgumentException($"{where}: bad value '{value}' for {key} (a number)");
        }
        return r;
    }

    private static void Check(string key, string value, string where) => Apply(null, key, value, where);

    private static void Apply(GenRequest req, string key, string value, string where)
    {
        switch (key)
        {
            case "sea": var sea = Choice<SeaChoice>(key, value, where); if (req != null) req.m_Sea = sea; break;
            case "land": var land = Choice<LandChoice>(key, value, where); if (req != null) req.m_Land = land; break;
            case "river": var river = Choice<RiverChoice>(key, value, where); if (req != null) req.m_River = river; break;
            case "lakes": var lakes = Choice<LakeChoice>(key, value, where); if (req != null) req.m_Lakes = lakes; break;
            case "region": var region = Choice<RegionChoice>(key, value, where); if (req != null) req.m_Region = region; break;
            case "streams": float s = Number(key, value, where); if (req != null) req.m_Streams = s; break;
            case "landshape": float l = Number(key, value, where); if (req != null) req.m_LandShape = l; break;
            case "erosion": float e = Number(key, value, where); if (req != null) req.m_Erosion = e; break;
        }
    }

    /// <summary>Canonical text, Style:seed[:k=v,k=v] with the effective mix; parses back to the same map (with MIX unset).</summary>
    public override string ToString() =>
        Mix.Count == 0 ? $"{Style}:{Seed}" : $"{Style}:{Seed}:{string.Join(",", Mix.Select(kv => kv.Key + "=" + kv.Value))}";

    /// <summary>A file-name stem: Style_seed, plus the mix when there is one, so two mixes on one seed stay apart.</summary>
    public string FileStem()
    {
        if (Mix.Count == 0)
        {
            return $"{Style}_{Seed}";
        }
        string stem = $"{Style}_{Seed}__" + string.Join("_", Mix.Select(kv => kv.Key + "-" + kv.Value));
        if (stem.Length <= 150)
        {
            return stem;
        }
        ulong h = FnvHash.kOffsetBasis;
        foreach (char ch in stem)
        {
            h = (h ^ ch) * FnvHash.kPrime;
        }
        return stem.Substring(0, 120) + "_" + ((uint)h).ToString("x8");
    }

    /// <summary>The game's m_TreeTarget is the base map's tree count clamped to 80000..250000 times the forest slider (not in the dump); the Delta runs logged a target of 112499 = 0.45 x 250000, so 249999 here ((int) of a float product).</summary>
    public const int kGameTreeTarget = 249999;
    /// <summary>The game's water backdrop texture is 1024 wide (m_BackdropWaterResolution), so the generator also builds the river outside the map.</summary>
    public const int kGameBackdropWater = 1024;

    public GenRequest BuildRequest(MapSpecOptions o = null)
    {
        o ??= new MapSpecOptions();
        string baseName = Mix.FirstOrDefault(kv => kv.Key == "base").Value;
        if (baseName != null)
        {
            o = new MapSpecOptions { Own = o.Own, FlatWorld = !o.GameFaithful && o.FlatWorld, TreeTarget = o.GameFaithful ? kGameTreeTarget : o.TreeTarget,
                                     GameFaithful = o.GameFaithful, ConstraintsFile = BaseFile(baseName, ToString()) };
        }
        GenRequest req = o.ConstraintsFile != null ? Program.LoadRequestPublic(o.ConstraintsFile) : Program.SyntheticRequestPublic();
        req.m_Style = Style;
        req.m_Seed = Seed;
        if (baseName != null)
        {
            req.m_Region = kBaseDefaultRegion;
            req.m_BackdropWaterResolution = o.GameFaithful ? kGameBackdropWater : 0;
        }
        foreach (var kv in Mix)
        {
            if (kv.Key == "base")
            {
                continue;
            }
            if (kv.Key.StartsWith("flag.", StringComparison.Ordinal))
            {
                req.SetFlag(kv.Key.Substring(5));
                continue;
            }
            Apply(req, kv.Key, kv.Value, ToString());
        }
        if (o.FlatWorld)
        {
            req.m_WorldResolution = 0;
        }
        if (o.Own)
        {
            req.m_OwnConnections = true;
            req.m_ChooseStart = true;
            req.m_StartTileCount = Math.Max(1, req.m_StartAreas.Count);
            req.m_Constraints.Clear();
        }
        if (o.TreeTarget >= 0)
        {
            req.m_TreeTarget = o.TreeTarget;
        }
        return req;
    }

    /// <summary>The line every command prints: the same hashes as the sweep's .maps.tsv heights_hash / water_hash columns.</summary>
    public string HashLine(GenResult res) =>
        $"map {this} heights_hash {Sweep.Hash(res.m_Heights):x16} water_hash {Sweep.Hash(res.m_WaterSurface):x16}";
}
