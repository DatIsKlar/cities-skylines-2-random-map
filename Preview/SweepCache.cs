using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Per-map result cache of the offline sweep (2026-12-08). A map's sweep output (maps-log row, findings, net statistics,
/// generation time) is a pure function of the code and the map's identity, so an unchanged map is not generated again.
///   key file  = sha256 of the sources that can change a per-map result: Generation/*.cs, Preview/Sweep.cs, MapSpec.cs,
///               SweepCache.cs, SweepShared.cs (the parts of Program the sweep runs per map), Preview.csproj, Preview/bases/*,
///               the runtime version, build symbols (RANDOMMAP_SIMD, DEBUG), RANDOMMAP_NOSIMD/SIMDMIN and the constraints
///               file (if any): one text file runs/cache/&lt;codehash&gt;.tsv. Edits to SelfTest.cs, NoiseTest.cs or the rest of
///               Program.cs (render, replay, ...) do not touch it. The assembly's MVID is NOT part of the key: it only
///               changes with those same sources (plus the compiler), and everything the sweep executes is hashed above.
///   map key   = sha256 of style, seed, the effective mix (MIX env + own mix + SWEEP_BASE) and the content of its base file;
///               plus a base key (the same without the flag.* entries) and the flags on / flags READ of the entry.
///   flag skip = GenRequest.Flag() is the only way the generator (and the sweep's HeadCut) learns a flag, and it records the
///               name. Two runs of one map that differ only in flags follow the same execution unless a differing flag is
///               read, so a request without an exact hit reuses a cached entry of the same base key whose differing
///               flags were never read by it (entries of format 1, without the set, are never used for this).
/// Format 3 adds the generator-log lines the big-sweep analysis reads (Entry.Summary, "S" records, ~1.3 KB per map): they are
/// stored for every generated map, and with SWEEP_GENSUMMARY set an entry without them counts as a miss.
/// Only small text rows are stored, never heightmaps. Nothing is written per map: new entries are collected in memory
/// and appended ONCE at the end of a completed sweep; a killed sweep writes nothing, and a torn trailing record (kill
/// during the append) is ignored by the loader. Hits (exact or by flag skip) write nothing (the file's modification time
/// is touched once, for the least-recently-used prune: the 20 newest code-hash files are kept). NO_CACHE=1 disables it;
/// CACHE_DIR=<dir> moves it (e.g. a tmpfs dir for a RAM-only cache). It is bypassed while an env var is set that needs a
/// real generation (SWEEP_DUMP, SWEEP_GENLOG, RANDOMMAP_STAGETIME, DEBUG_RIVER, PERF, LIVE_LOG, MEANDER_LOG, DBG_*).
/// </summary>
internal sealed class SweepCache
{
    private const string kFormat = "randommap-sweep-cache-3";
    private const int kKeepFiles = 20;
    private static readonly string[] kBypassVars = { "SWEEP_DUMP", "SWEEP_GENLOG", "RANDOMMAP_STAGETIME", "DEBUG_RIVER", "PERF", "LIVE_LOG", "MEANDER_LOG", "RANDOMMAP_ROUTEDIAG" };

    /// <summary>Everything the sweep outputs for one map.</summary>
    internal sealed class Entry
    {
        public string Row;                 // the maps-log row (with the original gen_ms)
        public long GenMs;
        public string Recipe;
        public List<(string kind, string detail)> Findings = new List<(string, string)>();
        public List<Sweep.NetStat> Nets = new List<Sweep.NetStat>();
        /// <summary>Flags that were on for this entry and the flags the generation (and HeadCut) asked about; null = an entry
        /// without the sets (never eligible for the flag skip).</summary>
        public string[] FlagsOn, FlagsRead;
        public string BaseKey;
        /// <summary>The generator-log lines tools/bigsweep_analyse.py reads (Sweep.SummaryLines), stored for SWEEP_GENSUMMARY;
        /// null = an entry without them (never used while SWEEP_GENSUMMARY is set).</summary>
        public List<string> Summary;
    }

    public bool Enabled { get; private set; }
    /// <summary>The key file's name (null while the cache is off).</summary>
    public string CodeHash => Enabled ? _codeHash : null;
    /// <summary>Why the cache is off (null when on).</summary>
    public string Note { get; private set; }

    private string _dir, _file, _codeHash, _constraintsHash = "";
    private readonly Dictionary<string, Entry> _loaded = new Dictionary<string, Entry>();
    private readonly ConcurrentDictionary<string, Entry> _fresh = new ConcurrentDictionary<string, Entry>();
    private readonly ConcurrentDictionary<string, string> _baseHashes = new ConcurrentDictionary<string, string>();
    // Entries that carry their flag sets, by base key (key without flag.*), in key order.
    private readonly Dictionary<string, List<KeyValuePair<string, Entry>>> _byBase = new Dictionary<string, List<KeyValuePair<string, Entry>>>();
    private int _hits, _flagHits;

    public int Hits => _hits;
    /// <summary>Of <see cref="Hits"/>: found by flag skip.</summary>
    public int FlagHits => _flagHits;

    // Compile-time switches that change what Generation/*.cs compiles to (the csproj's DefineConstants is hashed too, but a
    // -p:DefineConstants on the command line would not be).
    private const string BuildSymbols =
#if RANDOMMAP_SIMD
        "simd " +
#endif
#if DEBUG
        "debug " +
#endif
        "symbols";

    public static SweepCache Open(string constraints)
    {
        var c = new SweepCache();
        if (Environment.GetEnvironmentVariable("NO_CACHE") == "1") { c.Note = "off (NO_CACHE=1)"; return c; }
        foreach (string v in kBypassVars)
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v))) { c.Note = $"off ({v} is set and needs a real generation)"; return c; }
        }
        string dbg = Environment.GetEnvironmentVariables().Keys.Cast<string>().FirstOrDefault(k => k.StartsWith("DBG_", StringComparison.Ordinal));
        if (dbg != null) { c.Note = $"off ({dbg} is set and needs a real generation)"; return c; }
        // SWEEP_CODEHASH=<hash> (+ CACHE_DIR): the second PC has no sources to hash; it runs the shipped binary under the code hash of
        // this PC (tools/split-sweep.sh), so its entries can be appended to this PC's cache file. Nothing else is read from the sources.
        if (Environment.GetEnvironmentVariable("SWEEP_CODEHASH") is string forced && forced.Length > 0)
        {
            c._codeHash = forced;
            c._dir = Environment.GetEnvironmentVariable("CACHE_DIR");
            if (string.IsNullOrEmpty(c._dir)) { c.Note = "off (SWEEP_CODEHASH needs CACHE_DIR)"; return c; }
            c._file = Path.Combine(c._dir, c._codeHash + ".tsv");
            if (File.Exists(c._file)) { c.Load(); }
            c.Enabled = true;
            return c;
        }
        try
        {
            // Same convention as regress.txt: bin/Release/net8.0 -> Preview.
            string preview = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
            string gen = Path.GetFullPath(Path.Combine(preview, "..", "Generation"));
            if (!File.Exists(Path.Combine(preview, "Preview.csproj")) || !Directory.Exists(gen)) { c.Note = "off (source folders not found)"; return c; }
            // Only what runs per map (see the class comment). SelfTest.cs / NoiseTest.cs / Program.cs are not in the list on purpose.
            string[] previewSources = { "Sweep.cs", "MapSpec.cs", "SweepCache.cs", "SweepShared.cs", "RealismMetrics.cs" };
            var files = Directory.GetFiles(gen, "*.cs").Concat(previewSources.Select(n => Path.Combine(preview, n))).Concat(new[] { Path.Combine(preview, "Preview.csproj") });
            string bases = Path.Combine(preview, "bases");
            if (Directory.Exists(bases)) files = files.Concat(Directory.GetFiles(bases));
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(string s) => h.AppendData(Encoding.UTF8.GetBytes(s + "\n"));
            Add(kFormat);
            Add(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
            Add(BuildSymbols);
            Add("nosimd=" + Environment.GetEnvironmentVariable("RANDOMMAP_NOSIMD") + " simdmin=" + Environment.GetEnvironmentVariable("RANDOMMAP_SIMDMIN"));
            string repoRoot = Path.GetDirectoryName(preview) ?? preview;
            foreach (string f in files.OrderBy(f => f, StringComparer.Ordinal))
            {
                Add(Path.GetRelativePath(repoRoot, f).Replace('\\', '/') + " " + new FileInfo(f).Length);
                h.AppendData(File.ReadAllBytes(f));
            }
            if (constraints != null)
            {
                c._constraintsHash = Hex(SHA256.HashData(File.ReadAllBytes(constraints)));
            }
            Add("constraints " + c._constraintsHash);
            c._codeHash = Hex(h.GetHashAndReset()).Substring(0, 24);
            c._dir = Environment.GetEnvironmentVariable("CACHE_DIR") is string d && d.Length > 0 ? d : Path.Combine(preview, "runs", "cache");
            c._file = Path.Combine(c._dir, c._codeHash + ".tsv");
            if (File.Exists(c._file)) { c.Load(); }
            c.Enabled = true;
        }
        catch (Exception e)
        {
            c.Enabled = false;
            c.Note = "off (" + e.GetType().Name + ": " + e.Message + ")";
        }
        return c;
    }

    /// <summary>Identity of one map: style, seed, effective mix and the content of the request file its base= names.
    /// <paramref name="baseKey"/> is the same without the flag.* entries; <paramref name="flagsOn"/> the flags that are on, sorted.</summary>
    public string Key(MapSpec spec, out string baseKey, out string[] flagsOn)
    {
        var sb = new StringBuilder();
        var fl = new List<string>();
        sb.Append(spec.Style).Append('|').Append(spec.Seed.ToString(CultureInfo.InvariantCulture));
        string noFlags = null;
        foreach (var kv in spec.Mix)
        {
            if (kv.Key.StartsWith("flag.", StringComparison.Ordinal))
            {
                noFlags ??= sb.ToString();
                if (kv.Value == "1") { fl.Add(kv.Key.Substring(5)); }
            }
            sb.Append('|').Append(kv.Key).Append('=').Append(kv.Value);
            if (kv.Key == "base")
            {
                sb.Append('#').Append(_baseHashes.GetOrAdd(kv.Value, v => Hex(SHA256.HashData(File.ReadAllBytes(MapSpec.BaseFile(v, "cache"))))));
            }
        }
        flagsOn = fl.OrderBy(f => f, StringComparer.Ordinal).ToArray();
        baseKey = Hex(SHA256.HashData(Encoding.UTF8.GetBytes(noFlags ?? sb.ToString()))).Substring(0, 24);
        return Hex(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).Substring(0, 24);
    }

    /// <summary>Exact hit, else a cached run of the same map (same base key) whose differing flags it never read.</summary>
    public Entry TryGet(string key, string baseKey, string[] flagsOn, bool needSummary = false)
    {
        if (_loaded.TryGetValue(key, out Entry e) && (!needSummary || e.Summary != null)) { System.Threading.Interlocked.Increment(ref _hits); return e; }
        if (_byBase.TryGetValue(baseKey, out var cands))
        {
            foreach (var c in cands)
            {
                Entry ce = c.Value;
                if (needSummary && ce.Summary == null) { continue; }
                // Flags that differ between the cached run and the request (symmetric difference).
                bool usable = true;
                foreach (string f in ce.FlagsOn.Except(flagsOn).Concat(flagsOn.Except(ce.FlagsOn)))
                {
                    if (Array.IndexOf(ce.FlagsRead, f) >= 0) { usable = false; break; }
                }
                if (usable)
                {
                    System.Threading.Interlocked.Increment(ref _hits);
                    System.Threading.Interlocked.Increment(ref _flagHits);
                    return ce;
                }
            }
        }
        return null;
    }

    public void Add(string key, Entry e) => _fresh[key] = e;

    /// <summary>End of a completed sweep: one append of the new entries (in key order), a touch for the LRU, the prune.</summary>
    public void Finish()
    {
        if (!Enabled) { return; }
        try
        {
            Directory.CreateDirectory(_dir);
            if (!_fresh.IsEmpty)
            {
                var sb = new StringBuilder();
                if (!File.Exists(_file)) { sb.Append("# ").Append(kFormat).Append(' ').Append(_codeHash).Append('\n'); }
                else
                {
                    // A torn last line (killed mid-append) must not swallow the first new record.
                    using var fs = new FileStream(_file, FileMode.Open, FileAccess.Read);
                    if (fs.Length > 0) { fs.Seek(-1, SeekOrigin.End); if (fs.ReadByte() != '\n') sb.Append('\n'); }
                }
                foreach (var kv in _fresh.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    Entry e = kv.Value;
                    sb.Append("@\t").Append(kv.Key).Append('\t').Append(e.BaseKey).Append('\t').Append(string.Join(",", e.FlagsOn)).Append('\t')
                      .Append(string.Join(",", e.FlagsRead)).Append('\n');
                    sb.Append("M\t").Append(e.Row).Append('\n');
                    if (e.Summary != null) { foreach (string l in e.Summary) { sb.Append("S\t").Append(Esc(l)).Append('\n'); } }
                    sb.Append("G\t").Append(e.GenMs.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(Esc(e.Recipe)).Append('\n');
                    foreach (var f in e.Findings) { sb.Append("F\t").Append(Esc(f.kind)).Append('\t').Append(Esc(f.detail)).Append('\n'); }
                    foreach (var n in e.Nets)
                    {
                        sb.Append("N\t").Append(n.Kind).Append('\t').Append(R(n.Length)).Append('\t').Append(R(n.Bridge)).Append('\t')
                          .Append(R(n.Tunnel)).Append('\t').Append(R(n.MaxBridge)).Append('\n');
                    }
                    sb.Append("E\n");
                }
                File.AppendAllText(_file, sb.ToString()); // the one write of the run (also refreshes the mtime)
            }
            else if (_hits > 0 && File.Exists(_file))
            {
                File.SetLastWriteTimeUtc(_file, DateTime.UtcNow); // recently used, for the prune
            }
            var all = new DirectoryInfo(_dir).GetFiles("*.tsv").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            foreach (FileInfo old in all.Skip(kKeepFiles))
            {
                try { old.Delete(); } catch (IOException) { }
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("cache: not written (" + e.GetType().Name + ": " + e.Message + ")");
        }
    }

    private void Load()
    {
        Entry cur = null; string key = null; bool ok = false;
        foreach (string line in File.ReadLines(_file))
        {
            if (line.Length == 0 || line[0] == '#') { continue; }
            string[] f = line.Split('\t');
            switch (f[0])
            {
                case "@":
                    cur = new Entry(); key = f.Length > 1 ? f[1] : null; ok = key != null;
                    if (ok && f.Length > 4)
                    {
                        cur.BaseKey = f[2];
                        cur.FlagsOn = f[3].Length == 0 ? new string[0] : f[3].Split(',');
                        cur.FlagsRead = f[4].Length == 0 ? new string[0] : f[4].Split(',');
                    }
                    break;
                case "M": if (cur != null && line.Length >= 2) cur.Row = line.Substring(2); else ok = false; break;
                case "S": if (cur != null && f.Length > 1) { (cur.Summary ??= new List<string>()).Add(Unesc(f[1])); } else ok = false; break;
                case "G":
                    if (cur != null && f.Length > 2 && long.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long gms))
                    {
                        cur.GenMs = gms;
                        cur.Recipe = Unesc(f[2]);
                    }
                    else ok = false;
                    break;
                case "F": if (cur != null && f.Length > 2) cur.Findings.Add((Unesc(f[1]), Unesc(f[2]))); else ok = false; break;
                case "N":
                    if (cur != null && f.Length > 5
                        && TryP(f[2], out float nl) && TryP(f[3], out float nb) && TryP(f[4], out float nt) && TryP(f[5], out float nmb))
                    {
                        cur.Nets.Add(new Sweep.NetStat { Kind = f[1], Length = nl, Bridge = nb, Tunnel = nt, MaxBridge = nmb });
                    }
                    else ok = false;
                    break;
                case "E":
                    if (cur != null && ok && cur.Row != null && cur.Recipe != null)
                    {
                        _loaded[key] = cur;
                    }
                    cur = null; ok = false;
                    break;
                default: ok = false; break; // unknown line: this record is not trusted
            }
        }
        // Build _byBase from deduplicated _loaded entries so newer records never race stale ones on equal keys.
        foreach (KeyValuePair<string, Entry> kv in _loaded)
        {
            if (kv.Value.BaseKey != null)
            {
                if (!_byBase.TryGetValue(kv.Value.BaseKey, out var list)) { _byBase[kv.Value.BaseKey] = list = new List<KeyValuePair<string, Entry>>(); }
                list.Add(kv);
            }
        }
        foreach (var list in _byBase.Values) { list.Sort((x, y) => string.CompareOrdinal(x.Key, y.Key)); } // deterministic pick
        // A record without its E line (torn append) is dropped here, as are records starting a new '@' too early.
    }

    private static bool TryP(string s, out float v) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
    private static string R(float v) => v.ToString("R", CultureInfo.InvariantCulture);
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
    private static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r");
    private static string Unesc(string s)
    {
        if (s.IndexOf('\\') < 0) { return s; }
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char c = s[++i];
                sb.Append(c == 't' ? '\t' : c == 'n' ? '\n' : c == 'r' ? '\r' : c);
            }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }
}
