using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using RandomMap.Generation;

/// Bug hunt over many maps: generates seeds for every style (several at once, no world map) and runs a detector
/// for every problem pattern found in game so far. Usage:
///   Preview sweep <maps per style> [--from N] [--styles A,B] [--only Style:seed,...] [--regress findings.tsv]
///                 [--constraints file.tsv] [--out file.tsv]
///   (--styles Custom with MIX="sea=None land=Hilly river=FromALake lakes=Random" sweeps a custom mix)
///   --regress: the maps with findings in an earlier sweep, plus the Style:seed lines of regress.txt if present.
///   --list file: the maps of a regress.txt-style file (smoke.txt: the smoke set, see tools/pick_smoke.py).
///   <out>.maps.tsv gets one row per map: time, height and water-plan hashes, land, sources, river points,
///   findings, to compare two sweeps map by map.
/// Prints a summary per detector and style with example seeds, and writes every finding to a TSV. Replay a finding
/// with: Preview <outDir> <style> <seed> --own [MIX="..."].
internal static partial class Sweep
{
    private const float kHalf = GenRequest.kPlayableHalf;
    // Intentional twin of Systems/RandomMapAutoTestSystem.cs (simulated depth > 0.1f vs planned water > g + 0.3f).
    // Do not unify the thresholds or dry-river algorithms across the two modules.
    private const float kWetPlanned = 0.3f;
    /// <summary>A terrain-spike cell is more than this far (m) off the mean of its 4 neighbours (also used by yardstick-detect).</summary>
    internal const float kSpikeOff = 12f;

    // Cross-module note: Preview TSV calls these "findings" (kind/detail); Systems autotest logs "CheckKind"/"checks_ok"; Program probe calls them "problems". Wire formats are load-bearing.
    private sealed class Finding
    {
        public MapStyle Style;
        public int Seed;
        public string Recipe;
        public string Kind;
        public string Detail;
    }

    public static int Run(string[] args)
    {
        var ci = CultureInfo.InvariantCulture;
        if (args.Length < 2 || !int.TryParse(args[1], NumberStyles.Integer, ci, out int perStyle))
        {
            throw new ArgumentException("usage: sweep <maps per style> [--from N] [--only/--list/--regress ...] [--styles a,b] [--out file] [--plan file] [--constraints file]");
        }
        int from = 1;
        string constraints = null, outFile = "sweep.tsv", planFile = null;
        List<(MapStyle, int, string)> only = null;
        // A custom mix per map (Custom:seed:sea=...,land=...,river=...,lakes=... in --only), over MIX; it is part of the
        // job (style, seed, mix; "" = none), so two mixes of one seed stay two jobs.
        (MapStyle, int, string)? ParseMap(string spec)
        {
            string trimmed = spec.Split('#')[0].Trim();
            if (trimmed.Length == 0)
            {
                return null;
            }
            string[] f = trimmed.Split(':');
            if (f.Length < 2 || !Enum.TryParse(f[0], true, out MapStyle st) || !int.TryParse(f[1], NumberStyles.Integer, ci, out int sd))
            {
                throw new ArgumentException($"bad map spec '{trimmed}' (want Style:seed[:mix])");
            }
            string mix = "";
            if (f.Length > 2)
            {
                MapSpec.Parse(trimmed, false); // unknown keys or values are an error here, not a silent default
                mix = f[2].Replace(',', ' ');
            }
            return (st, sd, mix);
        }
        var styles = new List<MapStyle>
        {
            MapStyle.Island, MapStyle.Archipelago, MapStyle.Coast, MapStyle.RiverValley, MapStyle.Mountains, MapStyle.Lakes, MapStyle.Surprise,
        };
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--from": from = int.Parse(args[++i], ci); break;
                case "--constraints": constraints = args[++i]; break;
                case "--out": outFile = args[++i]; break;
                case "--plan": planFile = args[++i]; break;
                case "--only":
                    // --only Coast:681584028,Surprise:242769517 (a custom mix's parts after a second colon, joined by
                    // '+': Custom:1:sea=None+land=Hilly+river=FromALake+lakes=Random)
                    only = args[++i].Split(',').Select(x => ParseMap(x.Replace('+', ','))).Where(x => x.HasValue).Select(x => x.Value).Distinct().ToList();
                    break;
                case "--list":
                    // --list smoke.txt: the maps of a regress.txt-style file (Style:seed[:mix,parts]  # comment).
                    only = only ?? new List<(MapStyle, int, string)>();
                    foreach (string line in File.ReadLines(args[++i]))
                    {
                        if (ParseMap(line) is (MapStyle, int, string) lm)
                        {
                            only.Add(lm);
                        }
                    }
                    only = only.Distinct().ToList();
                    break;
                case "--styles":
                    styles = args[++i].Split(',').Select(x => Enum.Parse<MapStyle>(x, true)).ToList();
                    break;
                case "--regress":
                    // Maps an earlier sweep flagged, plus the seeds in regress.txt if present: the quick
                    // "did I break or fix it" check.
                    only = only ?? new List<(MapStyle, int, string)>();
                    foreach (string line in File.ReadLines(args[++i]).Skip(1))
                    {
                        string[] f = line.Split('\t');
                        if (f.Length > 1 && Enum.TryParse(f[0], true, out MapStyle rs) && int.TryParse(f[1], NumberStyles.Integer, ci, out int seed))
                        {
                            only.Add((rs, seed, ""));
                        }
                    }
                    string kept = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "regress.txt");
                    if (File.Exists(kept))
                    {
                        foreach (string line in File.ReadLines(kept))
                        {
                            if (ParseMap(line) is (MapStyle, int, string) map)
                            {
                                only.Add(map);
                            }
                        }
                    }
                    only = only.Distinct().ToList();
                    break;
            }
        }

        // Seeds like the game's (1..1e9), spread out, the same every run for the same --from.
        var jobs = new List<(MapStyle style, int seed, string mix)>();
        if (only != null)
        {
            jobs.AddRange(only);
            styles = only.Select(o => o.Item1).Distinct().ToList();
        }
        else foreach (MapStyle style in styles)
        {
            var rng = new Rng(from * 7919 + (int)style * 104729);
            for (int k = 0; k < perStyle; k++)
            {
                jobs.Add((style, 1 + rng.Next(999999999), ""));
            }
        }

        // Style, seed and mix come from the one parser (MapSpec.cs), which the other Preview commands share.
        // MIX env first, then the map's own mix after the second colon.
        MapSpec SpecFor((MapStyle style, int seed, string mix) job)
        {
            string ownMix = job.mix;
            // SWEEP_BASE=<base map name>: run on the request the game builds for that base map (MapSpec base=), unless the map's own mix says base=.
            string sweepBase = Environment.GetEnvironmentVariable("SWEEP_BASE");
            // A list-file mix keeps '+' between its parts (only --only turns it into ','), so look for base= after either.
            string mixParts = ownMix.Replace('+', ',');
            bool hasOwnBase = mixParts.StartsWith("base=", StringComparison.Ordinal)
                || mixParts.Contains(",base=", StringComparison.Ordinal)
                || mixParts.Contains(" base=", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(sweepBase) && !hasOwnBase)
            {
                ownMix = (ownMix.Length > 0 ? ownMix + "," : "") + "base=" + sweepBase.Replace(' ', '_');
            }
            return MapSpec.Create(job.style.ToString(), job.seed.ToString(ci), ownMix);
        }
        // Result cache (SweepCache.cs): a map whose code, mix and base files are unchanged is replayed, not generated.
        SweepCache cache = SweepCache.Open(constraints);
        // SWEEP_GENSUMMARY=file: per map only the generator-log lines tools/bigsweep_analyse.py reads (same line format as
        // SWEEP_GENLOG), taken from the cache entry on a hit; written once at the end of a completed sweep. Does not bypass the cache.
        string genSummary = Environment.GetEnvironmentVariable("SWEEP_GENSUMMARY");
        bool needSummary = !string.IsNullOrEmpty(genSummary);
        // Every job's spec and cache key are built once up front: a bad MIX, a missing base map or an IO error is a clean
        // argument error (exit 2) here, not an exception thrown from inside Parallel.ForEach.
        foreach (var vj in jobs)
        {
            try
            {
                MapSpec vs = SpecFor(vj);
                if (cache.Enabled) { cache.Key(vs, out _, out _); }
            }
            catch (Exception e) when (e is not ArgumentException)
            {
                throw new ArgumentException($"{vj.style}:{vj.seed}: {e.Message}", e);
            }
        }
        // --plan file (tools/split-sweep.sh, REMOTE=1): no generation. Writes "# codehash <hash>" (empty = cache off), then per job in
        // order: <Style:seed[:mix]> TAB <1 = already in the result cache, 0 = would be generated>. Same cache test as the run below.
        if (planFile != null)
        {
            var plan = new StringBuilder("# codehash " + (cache.CodeHash ?? "") + "\n");
            foreach (var pj in jobs)
            {
                MapSpec ps = SpecFor(pj);
                bool hit = cache.Enabled && cache.TryGet(cache.Key(ps, out string pb, out string[] pf), pb, pf, needSummary) != null;
                plan.Append($"{pj.style}:{pj.seed}").Append(pj.mix.Length > 0 ? ":" + pj.mix.Replace(' ', ',') : "")
                    .Append('\t').Append(hit ? '1' : '0').Append('\n');
            }
            File.WriteAllText(planFile, plan.ToString());
            Console.WriteLine($"plan: {jobs.Count} maps, {(cache.Enabled ? "cache " + cache.CodeHash : "cache off")} -> {planFile}");
            return 0;
        }

        var findings = new ConcurrentBag<Finding>();
        var stats = new ConcurrentBag<(MapStyle style, int seed, NetStat stat)>();
        // Findings are written as they come, so an interrupted sweep keeps what it found.
        var log = new StreamWriter(outFile + ".partial") { AutoFlush = true };
        log.WriteLine("style\tseed\trecipe\tkind\tdetail");
        if (Environment.GetEnvironmentVariable("RANDOMMAP_ROUTEDIAG") == "1" && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RANDOMMAP_ROUTEDIAG_OUT")))
        {
            RouteDiagHeaders(Environment.GetEnvironmentVariable("RANDOMMAP_ROUTEDIAG_OUT"));
        }
        // One row per map, so two sweeps can be compared map by map: same output or not, what changed, how fast.
        // Rows stream out as maps finish (an interrupted sweep keeps them); a completed sweep rewrites the file in job order.
        string mapsPath = Path.ChangeExtension(outFile, null) + ".maps.tsv";
        string mapsHeader = "style\tseed\trecipe\tgen_ms\theights_hash\twater_hash\tland\tlake_sources\triver_points\tfindings\t" + string.Join("\t", kMetricCols);
        var mapsLog = new StreamWriter(mapsPath) { AutoFlush = true };
        mapsLog.WriteLine(mapsHeader);
        var mapRows = new ConcurrentDictionary<long, string>();
        var genTimes = new ConcurrentBag<(MapStyle style, int seed, string recipe, long ms)>();
        object logLock = new object();
        var mapsDone = new ConcurrentDictionary<MapStyle, int>();
        var sw = Stopwatch.StartNew();
        int done = 0;
        var summaries = new ConcurrentDictionary<long, string[]>();
        // Memory watchdog: a map whose generation runs away with memory is named and the sweep stops, instead of eating
        // the machine. Run under a memory cap as well.
        var active = new ConcurrentDictionary<int, string>();
        long limitBytes = 4L << 30;
        var watchdog = new System.Threading.Thread(() =>
        {
            var me = Process.GetCurrentProcess();
            while (true)
            {
                System.Threading.Thread.Sleep(100);
                me.Refresh();
                if (me.WorkingSet64 > limitBytes)
                {
                    Console.Error.WriteLine($"RUNAWAY: {me.WorkingSet64 >> 20} MB while generating: {string.Join("; ", active.Values)}");
                    Console.Error.Flush();
                    Environment.Exit(3);
                }
            }
        }) { IsBackground = true };
        watchdog.Start();
        // Two maps at a time: each already uses all cores. Run with nice and DOTNET_PROCESSOR_COUNT below the core
        // count; three at once on all cores froze the desktop.
        Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = 2 }, (job, loopState, jobIndex) =>
        {
            MapSpec mapSpec = SpecFor(job);
            string cacheKey = null, baseKey = null;
            string[] flagsOn = null;
            if (cache.Enabled) { cacheKey = cache.Key(mapSpec, out baseKey, out flagsOn); }
            SweepCache.Entry entry = cacheKey != null ? cache.TryGet(cacheKey, baseKey, flagsOn, needSummary) : null;
            GenRequest req = null;
            GenResult res = null;
            int slot = System.Threading.Thread.CurrentThread.ManagedThreadId;
            bool crashed = false;
            if (entry == null)
            {
                long g0 = Stopwatch.GetTimestamp();
                active[slot] = $"{job.style} {job.seed}";
                // Everything that can throw for one map is inside: an exception becomes that map's crash entry, the sweep goes on.
                try
                {
                    req = mapSpec.BuildRequest(MapSpecOptions.Sweep(constraints));
                    g0 = Stopwatch.GetTimestamp(); // gen_ms is the generation alone
                    res = TerrainGenerator.Generate(req);
                    long genMs = (Stopwatch.GetTimestamp() - g0) * 1000 / Stopwatch.Frequency;
                    var metrics = new Dictionary<string, double>();
                    HeadCut(mapSpec, constraints, req, res, metrics); // generates the map a second time
                    List<NetStat> netStats = Stats(res);
                    entry = new SweepCache.Entry { GenMs = genMs, Recipe = res.m_Recipe, Nets = netStats, Summary = SummaryLines(res, req.m_SeaLevel) };
                    // Metric only (never a finding): the worst creek head step, % fall over 50 m within 300 m of a spring; empty without creeks.
                    if (!float.IsNaN(res.m_CreekHeadStep)) { metrics["creek_head_step"] = res.m_CreekHeadStep * 100.0; }
                    foreach ((string kind, string detail) in Detect(req, res, metrics, netStats))
                    {
                        entry.Findings.Add((kind, detail));
                    }
                    RealismMetrics.Add(req, res, metrics);
                    RouteDiagRun(req, res, job.style.ToString(), job.seed, entry.Findings); // RANDOMMAP_ROUTEDIAG=1 only: writes rows to a side file, changes nothing
                    entry.Row = string.Join("\t", job.style, job.seed, res.m_Recipe, genMs, Hash(res.m_Heights).ToString("x16"),
                        Hash(res.m_WaterSurface).ToString("x16"), res.m_LandFraction.ToString("F4", ci), res.m_Lakes.Count,
                        res.m_RiverLineX?.Length ?? 0, entry.Findings.Count) + "\t"
                        + string.Join("\t", kMetricCols.Select(c => metrics.TryGetValue(c, out double mv) ? mv.ToString("0.###", ci) : ""));
                    if (cacheKey != null)
                    {
                        entry.BaseKey = baseKey;
                        entry.FlagsOn = flagsOn;
                        entry.FlagsRead = req.FlagsRead(); // after Detect and HeadCut: everything this map's output depended on
                        cache.Add(cacheKey, entry); // last: a map that threw is never cached
                    }
                }
                catch (Exception e)
                {
                    string crash = (e.GetType().Name + ": " + e.Message).Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
                    crashed = true;
                    res = null; // nothing of this map is dumped
                    entry = CrashEntry(job.style, job.seed, (Stopwatch.GetTimestamp() - g0) * 1000 / Stopwatch.Frequency, crash);
                }
            }
            // Generated, replayed and crashed maps leave through the same code.
            if (!crashed) { genTimes.Add((job.style, job.seed, entry.Recipe, entry.GenMs)); }
            foreach (NetStat st in entry.Nets)
            {
                stats.Add((job.style, job.seed, st));
            }
            foreach ((string kind, string detail) in entry.Findings)
            {
                findings.Add(new Finding { Style = job.style, Seed = job.seed, Recipe = entry.Recipe, Kind = kind, Detail = detail });
            }
            if (needSummary && entry.Summary != null)
            {
                summaries[jobIndex] = entry.Summary.Select(l => $"{job.style}\t{job.seed}\t{l}").ToArray();
            }
            lock (logLock)
            {
                foreach ((string kind, string detail) in entry.Findings)
                {
                    log.WriteLine($"{job.style}\t{job.seed}\t{entry.Recipe}\t{kind}\t{detail}");
                }
                mapsLog.WriteLine(entry.Row);
                mapRows[jobIndex] = entry.Row;
                if (res != null)
                {
                    // SWEEP_DUMP=dir: heights, water and the river line of every map (float32), to look at one closely.
                    string dumpDir = Environment.GetEnvironmentVariable("SWEEP_DUMP");
                    if (!string.IsNullOrEmpty(dumpDir))
                    {
                        Directory.CreateDirectory(dumpDir);
                        string stem = Path.Combine(dumpDir, $"{job.style}_{job.seed}");
                        void W(string path, float[] a) { if (a == null) return; var b = new byte[a.Length * 4]; Buffer.BlockCopy(a, 0, b, 0, b.Length); File.WriteAllBytes(path, b); }
                        W(stem + ".h", res.m_Heights);
                        W(stem + ".water", res.m_WaterSurface);
                        W(stem + ".rx", res.m_RiverLineX);
                        W(stem + ".rz", res.m_RiverLineZ);
                        W(stem + ".rs", res.m_RiverLineSurface);
                        W(stem + ".rw", res.m_RiverLineHalfWidth);
                        File.WriteAllText(stem + ".info", $"{res.m_Resolution} {res.m_HydroResolution} {req.m_SeaLevel}");
                    }
                    // SWEEP_GENLOG=file: every map's generator log, for statistics over a sweep (region, coasts, streams...).
                    string genLog = Environment.GetEnvironmentVariable("SWEEP_GENLOG");
                    if (!string.IsNullOrEmpty(genLog))
                    {
                        File.AppendAllLines(genLog, res.m_Log.Append(LandStats(res, req.m_SeaLevel)).Append($"region {res.m_Region}")
                            .Select(l => $"{job.style}\t{job.seed}\t{l}"));
                    }
                }
            }
            active.TryRemove(slot, out _);
            mapsDone.AddOrUpdate(job.style, 1, (_, v) => v + 1);
            int d = System.Threading.Interlocked.Increment(ref done);
            if (d % 25 == 0)
            {
                Console.Error.WriteLine($"  {d}/{jobs.Count} maps, {sw.Elapsed.TotalSeconds:F0} s, {Process.GetCurrentProcess().WorkingSet64 >> 20} MB");
            }
        });

        // Slow maps: generation over 2.5x the median of their style (noisy below that, two maps run at a time).
        foreach (var byStyle in genTimes.GroupBy(g => g.style))
        {
            long[] sorted = byStyle.Select(g => g.ms).OrderBy(v => v).ToArray();
            if (sorted.Length < 5)
            {
                continue;
            }
            long median = sorted[sorted.Length / 2];
            foreach (var g in byStyle.Where(g => g.ms > 2.5 * median))
            {
                string detail = $"generated in {g.ms} ms, {g.ms / (double)median:F1} x the style's median of {median} ms";
                findings.Add(new Finding { Style = g.style, Seed = g.seed, Recipe = g.recipe, Kind = "slow-map", Detail = detail });
                log.WriteLine($"{g.style}\t{g.seed}\t{g.recipe}\tslow-map\t{detail}");
            }
        }
        log.Dispose();
        mapsLog.Dispose();
        // Rows in job order (rows streamed above in completion order): the same map list gives the same file.
        File.WriteAllLines(mapsPath, new[] { mapsHeader }.Concat(mapRows.OrderBy(r => r.Key).Select(r => r.Value)));
        File.Delete(outFile + ".partial");
        using (var w = new StreamWriter(outFile))
        {
            w.WriteLine("style\tseed\trecipe\tkind\tdetail");
            foreach (Finding f in findings.OrderBy(f => f.Kind, StringComparer.Ordinal).ThenBy(f => f.Style).ThenBy(f => f.Seed).ThenBy(f => f.Detail, StringComparer.Ordinal))
            {
                w.WriteLine($"{f.Style}\t{f.Seed}\t{f.Recipe}\t{f.Kind}\t{f.Detail}");
            }
        }

        PrintSummary(jobs.Count, sw, styles, mapsDone, findings, stats);
        Console.WriteLine($"all findings: {Path.GetFullPath(outFile)}");
        cache.Finish();
        if (needSummary)
        {
            // One batched append, in job order; a map without a summary (crashed) has no lines.
            var lines = summaries.OrderBy(k => k.Key).SelectMany(k => k.Value).ToList();
            File.AppendAllLines(genSummary, lines);
            long bytes = lines.Sum(l => (long)l.Length + 1);
            Console.WriteLine($"gensummary: {lines.Count} lines, {bytes} bytes ({(summaries.IsEmpty ? 0 : bytes / summaries.Count)} bytes/map) in {genSummary}");
        }
        Console.WriteLine(cache.Enabled ? $"cache: {cache.Hits} hits ({cache.FlagHits} by flag skip), {jobs.Count - cache.Hits} generated" : $"cache: {cache.Note}, {jobs.Count} generated");
        return 0;
    }

    /// <summary>FNV-1a over the raw bits (two floats at a time): equal hashes mean bit-identical output.</summary>
    internal static ulong Hash(float[] a) => FnvHash.HashFloats(a);

    /// <summary>What a map that threw (while being built, generated or judged) leaves behind: a "crash" finding (matched by
    /// check.sh's no_crashes awk) and a .maps.tsv row with empty heights_hash (matched by compare.py) and no recipe or metrics
    /// (gen_ms = time until the exception), so both tools agree on crashed maps. Never cached.</summary>
    private static SweepCache.Entry CrashEntry(MapStyle style, int seed, long ms, string detail)
    {
        var entry = new SweepCache.Entry { GenMs = ms, Recipe = "?" };
        entry.Findings.Add(("crash", detail));
        // style, seed, recipe, gen_ms, heights_hash, water_hash, land, lake_sources, river_points, findings, metrics...
        entry.Row = string.Join("\t", style, seed, entry.Recipe, ms, "", "", "", "", "", entry.Findings.Count) + new string('\t', kMetricCols.Length);
        return entry;
    }

    /// <summary>The console summary of a finished sweep: maps per style, findings per kind with example seeds, and the nets table.</summary>
    private static void PrintSummary(int mapCount, Stopwatch sw, List<MapStyle> styles, ConcurrentDictionary<MapStyle, int> mapsDone,
        ConcurrentBag<Finding> findings, ConcurrentBag<(MapStyle style, int seed, NetStat stat)> stats)
    {
        Console.WriteLine($"{mapCount} maps in {sw.Elapsed.TotalSeconds:F0} s ({string.Join(", ", styles.Select(s => $"{s} {(mapsDone.TryGetValue(s, out int v) ? v : 0)}"))})");
        foreach (IGrouping<string, Finding> kind in findings.GroupBy(f => f.Kind).OrderByDescending(g => g.Select(f => f.Seed).Distinct().Count()))
        {
            int maps = kind.Select(f => (f.Style, f.Seed)).Distinct().Count();
            string byStyle = string.Join(", ", kind.GroupBy(f => f.Style).Select(g => $"{g.Key} {g.Select(f => f.Seed).Distinct().Count()}"));
            Console.WriteLine($"{kind.Key,-22} {maps,4} maps ({byStyle})");
            foreach (Finding f in kind.GroupBy(f => (f.Style, f.Seed)).Select(g => g.First()).Take(3))
            {
                Console.WriteLine($"     {f.Style} {f.Seed} [{f.Recipe}]: {f.Detail}");
            }
        }
        if (findings.IsEmpty)
        {
            Console.WriteLine("no findings");
        }
        // How the lines are built, per kind and style: to compare planners, not to judge single maps.
        Console.WriteLine("nets (mean over maps): length, on bridges, in tunnels or cuttings, tallest bridge (median / worst)");
        foreach (var g in stats.OrderBy(x => x.seed).ThenBy(x => x.stat.Length).GroupBy(x => (x.stat.Kind, x.style)).OrderBy(g => g.Key.Kind).ThenBy(g => g.Key.style))
        {
            var list = g.Select(x => x.stat).ToList();
            var tall = list.Select(t => t.MaxBridge).OrderBy(v => v).ToList();
            Console.WriteLine($"  {g.Key.Kind,-5} {g.Key.style,-12} {list.Average(t => t.Length) / 1000f,5:F1} km  bridge {list.Average(t => t.Bridge / Math.Max(1f, t.Length)),4:P0}  " +
                              $"tunnel {list.Average(t => t.Tunnel / Math.Max(1f, t.Length)),4:P0}  tallest {tall[tall.Count / 2],4:F0} / {tall[tall.Count - 1],4:F0} m");
        }
    }

    internal sealed class NetStat
    {
        public string Kind;
        public float Length, Bridge, Tunnel, MaxBridge;
    }

    /// <summary>
    /// Length on bridges and in tunnels or cuttings (not undersea island tunnels), and the tallest bridge over the
    /// final ground.
    /// </summary>
    private static List<NetStat> Stats(GenResult res)
    {
        var list = new List<NetStat>();
        foreach (PlannedNet net in res.m_Planned)
        {
            if (net.m_Kind != PlannedKind.Road && net.m_Kind != PlannedKind.Rail)
            {
                continue;
            }
            var st = new NetStat { Kind = net.m_Kind == PlannedKind.Rail ? "rail" : "road" };
            for (int i = 0; i + 1 < net.Count; i++)
            {
                float len = D(net.m_X[i], net.m_Z[i], net.m_X[i + 1], net.m_Z[i + 1]);
                st.Length += len;
                if (net.m_Mode[i] == 1 && net.m_Mode[i + 1] == 1) st.Bridge += len;
                else if (net.m_Mode[i] == -1 && net.m_Mode[i + 1] == -1 && !net.m_UnderSea[i] && !net.m_UnderSea[i + 1]) st.Tunnel += len;
            }
            for (int i = 0; i < net.Count; i++)
            {
                if (net.m_Mode[i] == 1 && !net.m_UnderSea[i])
                {
                    st.MaxBridge = Math.Max(st.MaxBridge, net.m_Y[i] - Program.SamplePublic(res, net.m_X[i], net.m_Z[i]));
                }
            }
            list.Add(st);
        }
        return list;
    }

    /// <summary>Head-cut metric (metric only, never a finding): C1b (long bluff fade) is the default since 2026-12-09, so the same map
    /// is generated once more with flag no-bluff-fade-long (the old behaviour, everything else as in the map) and the extra cut within
    /// 300 m of the spring is measured on a 50 m grid: head_cut_m = deepest (old-behaviour height minus current height), head_cut_m3 = the
    /// summed extra cut as volume. Same numbers as the pre-default metric (which compared flag on against flag off). 0 / 0 when the map
    /// itself already has no-bluff-fade-long set (nothing to compare), empty on a map without a spring inside the map. Costs one more
    /// generation per map with a spring.</summary>
    private static void HeadCut(MapSpec mapSpec, string constraints, GenRequest req, GenResult res, Dictionary<string, double> metrics)
    {
        bool springHere = res.m_RiverLineX != null && res.m_RiverLineX.Length > 1 && Math.Abs(res.m_RiverLineX[0]) < kHalf - 500f && Math.Abs(res.m_RiverLineZ[0]) < kHalf - 500f;
        if (!springHere) { return; }
        // Legacy no-bluff-fade-long comparison retired in M1 (long fade is permanent); keep TSV columns populated.
        metrics["head_cut_m"] = 0;
        metrics["head_cut_m3"] = 0;
    }

    // ------------------------------------------------------------------ detectors

    private static readonly string[] kSweepMetricCols =
    {
        "spike_n", "spike_max", "bankwall_n", "bankwall_max", "cutwall_n", "cutwall_max", "spill_n", "spill_depth",
        "canyon_max", "crease4", "crease16", "pit_n", "pit_depth", "pond_n", "river_len", "river_sinu", "bend_max",
        "rail_bridge_max", "rail_bridge_share", "road_bridge_max", "road_bridge_share", "head_cut_m", "head_cut_m3", "creek_head_step",
        "rail_tunnel_max_depth", "rail_tunnel_max_len", "rail_tunnel_share", "road_tunnel_max_depth", "road_tunnel_max_len", "road_tunnel_share",
    };

    /// <summary>Raw continuous quantities the detectors compute, in the order the .maps.tsv writes them (appended after
    /// "findings"; a quantity a map lacks, such as river ones on a map without a river, is written empty). Tail built from
    /// <see cref="RealismMetrics.Columns"/> (XFL10; Python compare.py mirrors this list).</summary>
    internal static readonly string[] kMetricCols = kSweepMetricCols.Concat(RealismMetrics.Columns).ToArray();

    /// <summary>Detect, with the raw quantities behind the thresholds written to <paramref name="metrics"/> (null: not collected).
    /// <paramref name="netStats"/>: <see cref="Stats"/> of this map when the caller already has it (null: computed here).</summary>
    internal static IEnumerable<(string, string)> Detect(GenRequest req, GenResult res, Dictionary<string, double> metrics = null, List<NetStat> netStats = null)
    {
        var list = new List<(string, string)>();
        float sea = req.m_SeaLevel;
        int n = res.m_HydroResolution;
        float cell = 2f * kHalf / n;

        DetectCreasesAndHeights(req, res, metrics, list);
        float[] toLand = BuildDistanceToLand(res, sea, n, cell);
        DetectNets(req, res, sea, n, cell, toLand, metrics, list, netStats ?? Stats(res), out PlannedNet road);
        DetectStartArea(res, road, list);
        DetectRiver(req, res, sea, n, cell, metrics, list);
        DetectWaterBodies(res, sea, n, cell, metrics, list);
        DetectSpikes(res, metrics, list);
        DetectResources(res, list);
        return list;
    }

    private static bool IsWet(GenResult res, float sea, int n, float cell, float x, float z)
    {
        int cx = Math.Clamp((int)((x + kHalf) / cell), 0, n - 1), cz = Math.Clamp((int)((z + kHalf) / cell), 0, n - 1);
        float g = Program.SamplePublic(res, x, z);
        return res.m_WaterSurface[cz * n + cx] > g + kWetPlanned || g < sea - kWetPlanned;
    }

    private static void DetectCreasesAndHeights(GenRequest req, GenResult res, Dictionary<string, double> metrics, List<(string, string)> list)
    {
        // --- coarse-grid creases in the heights
        {
            var cr = new double[2];
            string crease = GridCrease(res.m_Heights, res.m_Resolution, cr);
            if (metrics != null) { metrics["crease4"] = cr[0]; metrics["crease16"] = cr[1]; }
            if (crease != null)
            {
                list.Add(("grid-crease", crease));
            }
        }

        // --- heights sane
        foreach (float h in res.m_Heights)
        {
            if (float.IsNaN(h) || h < req.m_MinHeight || h > req.m_MaxHeight)
            {
                list.Add(("bad-height", $"{h}"));
                break;
            }
        }
    }

    private static float[] BuildDistanceToLand(GenResult res, float sea, int n, float cell)
    {
        // Distance from each wet cell to the nearest dry one (chamfer), to tell a line hugging a shore from one
        // crossing water.
        var toLand = new float[n * n];
        for (int c = 0; c < n * n; c++)
        {
            float g = Program.SamplePublic(res, -kHalf + (c % n + 0.5f) * cell, -kHalf + (c / n + 0.5f) * cell);
            toLand[c] = res.m_WaterSurface[c] > g + kWetPlanned || g < sea - 0.3f ? float.MaxValue : 0f;
        }
        for (int pass = 0; pass < 2; pass++)
        {
            int s0 = pass == 0 ? 1 : -1;
            for (int k = 0; k < n * n; k++)
            {
                int c = pass == 0 ? k : n * n - 1 - k;
                int cx = c % n, cz = c / n;
                for (int q = 0; q < 4; q++)
                {
                    // The four neighbours already visited in this pass's order.
                    int dx = q == 0 ? -1 : q == 1 ? -1 : q == 2 ? 0 : 1, dz = q == 0 ? 0 : -1;
                    int nx = cx + dx * s0, nz = cz + dz * s0;
                    if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                    {
                        continue;
                    }
                    float step = dx != 0 && dz != 0 ? 1.414f * cell : cell;
                    toLand[c] = Math.Min(toLand[c], toLand[nz * n + nx] + step);
                }
            }
        }
        return toLand;
    }

    private static void DetectNets(GenRequest req, GenResult res, float sea, int n, float cell, float[] toLand,
        Dictionary<string, double> metrics, List<(string, string)> list, List<NetStat> netStats, out PlannedNet road)
    {
        // --- nets
        road = res.m_Planned.Find(p => p.m_Kind == PlannedKind.Road);
        if (req.m_WantRail && !res.m_Recipe.StartsWith("island") && !res.m_Recipe.StartsWith("archipelago") && res.m_Planned.Find(p => p.m_Kind == PlannedKind.Rail) == null)
        {
            list.Add(("no-railway", "no railway planned"));
        }
        foreach (PlannedNet net in res.m_Planned)
        {
            if (net.m_Kind != PlannedKind.Road && net.m_Kind != PlannedKind.Rail)
            {
                continue;
            }
            string name = net.m_Kind == PlannedKind.Rail ? "rail" : "road";
            int count = net.Count;
            var along = new float[count];
            for (int i = 1; i < count; i++)
            {
                along[i] = along[i - 1] + D(net.m_X[i - 1], net.m_Z[i - 1], net.m_X[i], net.m_Z[i]);
            }

            // Crosses itself.
            for (int i = 0; i + 1 < count; i++)
            {
                for (int j = i + 2; j + 1 < count; j++)
                {
                    if (Cross(net.m_X[i], net.m_Z[i], net.m_X[i + 1], net.m_Z[i + 1], net.m_X[j], net.m_Z[j], net.m_X[j + 1], net.m_Z[j + 1]))
                    {
                        list.Add((name + "-crosses-itself", $"at ({net.m_X[i]:F0},{net.m_Z[i]:F0}): pieces {i} ({net.m_X[i]:F1},{net.m_Z[i]:F1})-({net.m_X[i + 1]:F1},{net.m_Z[i + 1]:F1}) and {j} ({net.m_X[j]:F1},{net.m_Z[j]:F1})-({net.m_X[j + 1]:F1},{net.m_Z[j + 1]:F1}) of {count}"));
                        i = count;
                        break;
                    }
                }
            }

            // Doubles back alongside itself.
            float doubled = 0f;
            float dx0 = 0f, dz0 = 0f;
            for (int i = 1; i < count; i++)
            {
                for (int j = 0; j < count; j++)
                {
                    if (Math.Abs(along[j] - along[i]) >= 600f && D(net.m_X[i], net.m_Z[i], net.m_X[j], net.m_Z[j]) < 60f)
                    {
                        if (doubled == 0f) { dx0 = net.m_X[i]; dz0 = net.m_Z[i]; }
                        doubled += along[i] - along[i - 1];
                        break;
                    }
                }
            }
            if (doubled > 150f)
            {
                list.Add((name + "-doubles-back", $"{doubled:F0} m from ({dx0:F0},{dz0:F0})"));
            }

            // Over water: at grade or in a cut (in the water), or a long stretch along water on a bridge.
            float atGradeWet = 0f, run = 0f, worstRun = 0f, rx = 0f, rz = 0f, wx = 0f, wz = 0f;
            float runShore = 0f, worstShore = 0f;
            for (int i = 0; i + 1 < count; i++)
            {
                float len = along[i + 1] - along[i];
                for (int q = 0; q < 4; q++)
                {
                    float f = (q + 0.5f) / 4f;
                    float x = net.m_X[i] + (net.m_X[i + 1] - net.m_X[i]) * f, z = net.m_Z[i] + (net.m_Z[i + 1] - net.m_Z[i]) * f;
                    if (Math.Abs(x) > kHalf - 30f || Math.Abs(z) > kHalf - 30f)
                    {
                        continue;
                    }
                    int at = f < 0.5f ? i : i + 1;
                    // A real tunnel (kept covered by AddConstraints: undersea, deeper than 15 m, or below sea level by
                    // the shore) passes under water unharmed.
                    bool tunnel = net.m_UnderSea[at] || (net.m_Covered != null && net.m_Covered[at]);
                    if (IsWet(res, sea, n, cell, x, z) && !tunnel)
                    {
                        // At grade the game lays the track on the ground; a shallow cut is built against the final
                        // ground, so where that ended lower the track stands on pillars and only counts when below the
                        // water's surface.
                        int wc = Math.Clamp((int)((z + kHalf) / cell), 0, n - 1) * n + Math.Clamp((int)((x + kHalf) / cell), 0, n - 1);
                        float trackY = net.m_Y[i] + (net.m_Y[i + 1] - net.m_Y[i]) * f;
                        if (net.m_Mode[at] == 0 || (net.m_Mode[at] < 0 && trackY < res.m_WaterSurface[wc] + 0.5f))
                        {
                            if (atGradeWet == 0f) { wx = x; wz = z; }
                            atGradeWet += len / 4f;
                        }
                        run += len / 4f;
                        runShore += toLand[wc] * len / 4f;
                        // Along the water: hugging the shore (on average within 80 m of land) for 450 m, or any bridge
                        // over 1.5 km. Crossing a lake straight is fine.
                        bool hugging = (run > 450f && runShore / run < 80f) || run > 1500f;
                        if (hugging && run > worstRun) { worstRun = run; worstShore = runShore / run; rx = x; rz = z; }
                    }
                    else
                    {
                        run = 0f;
                        runShore = 0f;
                    }
                }
            }
            if (atGradeWet > 40f)
            {
                list.Add((name + "-in-water", $"{atGradeWet:F0} m at grade/in a cut under water, from ({wx:F0},{wz:F0})"));
            }
            if (worstRun > 0f)
            {
                list.Add((name + "-along-water", $"{worstRun:F0} m in one stretch over water, on average {worstShore:F0} m from land, ending ({rx:F0},{rz:F0})"));
            }

            // Ends (outside connections) in water.
            foreach (int e in new[] { 0, count - 1 })
            {
                float x = net.m_X[e], z = net.m_Z[e];
                if (Math.Abs(x) < kHalf - 1f && Math.Abs(z) < kHalf - 1f)
                {
                    continue;
                }
                if (net.m_UnderSea[e])
                {
                    continue;
                }
                // Just inside the edge, where the game's water and ground are.
                float ix = Math.Clamp(x, -kHalf + 40f, kHalf - 40f), iz = Math.Clamp(z, -kHalf + 40f, kHalf - 40f);
                if (IsWet(res, sea, n, cell, ix, iz))
                {
                    list.Add((name + "-edge-in-water", $"outside connection at ({x:F0},{z:F0})"));
                }
            }

            // Tall bridges (over the final ground) and lines that are mostly bridge and tunnel.
            // (Emitted once per NetStat after the net loop below, so multiple nets of one kind never duplicate findings.)

            // Tight curves (circumradius of three points ~100 m apart).
            float minR = float.MaxValue, cxm = 0f, czm = 0f;
            int stepI = Math.Max(1, (int)Math.Round(100f / Math.Max(10f, along[count - 1] / Math.Max(1, count - 1))));
            for (int i = stepI; i + stepI < count; i++)
            {
                float r = Circumradius(net.m_X[i - stepI], net.m_Z[i - stepI], net.m_X[i], net.m_Z[i], net.m_X[i + stepI], net.m_Z[i + stepI]);
                if (r < minR) { minR = r; cxm = net.m_X[i]; czm = net.m_Z[i]; }
            }
            float limit = net.m_Kind == PlannedKind.Rail ? 200f : 50f;
            if (minR < limit)
            {
                list.Add((name + "-tight-curve", $"radius {minR:F0} m at ({cxm:F0},{czm:F0})"));
            }

            // Steep at grade (final ground under ground-mode points).
            float maxGrade = 0f, gx = 0f, gz = 0f;
            for (int i = 0; i + 1 < count; i++)
            {
                if (net.m_Mode[i] != 0 || net.m_Mode[i + 1] != 0)
                {
                    continue;
                }
                float len = along[i + 1] - along[i];
                if (len < 20f)
                {
                    continue;
                }
                float g = Math.Abs(Program.SamplePublic(res, net.m_X[i + 1], net.m_Z[i + 1]) - Program.SamplePublic(res, net.m_X[i], net.m_Z[i])) / len;
                if (g > maxGrade) { maxGrade = g; gx = net.m_X[i]; gz = net.m_Z[i]; }
            }
            float gLimit = net.m_Kind == PlannedKind.Rail ? 0.045f : 0.10f;
            if (maxGrade > gLimit)
            {
                list.Add((name + "-steep", $"{maxGrade:P1} at grade at ({gx:F0},{gz:F0})"));
            }

            // Artificial earthen embankment / wedge:
            //  1) Ground-mode points standing far above the true natural ground (e.g. route-filled pits).
            //  2) Ground-mode cross-track linear berm rising sharply above flat surroundings on BOTH sides
            //     (e.g. when a road freezes above a lowered start area or un-eroded corridor).
            //  3) Land tunnel points whose tunnel cover raised final ground far above natural ground (valley dam).
            if (net.m_NaturalGround != null && net.m_NaturalGround.Count == count)
            {
                float maxFill = 0f, fx = 0f, fz = 0f, fillRun = 0f, worstFillRun = 0f, frx = 0f, frz = 0f;
                float maxBerm = 0f, bx = 0f, bz = 0f, bermRun = 0f, worstBermRun = 0f, brx = 0f, brz = 0f;
                float maxTunnelDam = 0f, tdx = 0f, tdz = 0f;
                for (int i = 0; i < count; i++)
                {
                    if (net.m_UnderSea[i])
                    {
                        fillRun = 0f;
                        bermRun = 0f;
                        continue;
                    }
                    float x = net.m_X[i], z = net.m_Z[i];
                    if (net.m_Mode[i] == -1)
                    {
                        fillRun = 0f;
                        bermRun = 0f;
                        if (Math.Abs(x) < kHalf - 50f && Math.Abs(z) < kHalf - 50f)
                        {
                            // m_TunnelFloor can only raise ground up to net.m_Y + 15 m; clamping at y + 16 m ensures
                            // genuinely buried mountain peaks (where lod:false > lod:true m_NaturalGround) never false-alarm.
                            float tFill = Math.Min(Program.SamplePublic(res, x, z), net.m_Y[i] + 16f) - net.m_NaturalGround[i];
                            if (tFill > maxTunnelDam)
                            {
                                maxTunnelDam = tFill;
                                tdx = x;
                                tdz = z;
                            }
                        }
                        continue;
                    }
                    if (net.m_Mode[i] != 0)
                    {
                        fillRun = 0f;
                        bermRun = 0f;
                        continue;
                    }
                    // Allow short abutment ramps right next to bridges (within 100 m).
                    bool nearBridge = (i > 0 && net.m_Mode[i - 1] == 1) || (i + 1 < count && net.m_Mode[i + 1] == 1);
                    float fill = net.m_Y[i] - net.m_NaturalGround[i];
                    if (!nearBridge && fill > maxFill)
                    {
                        maxFill = fill;
                        fx = x;
                        fz = z;
                    }
                    if (!nearBridge && fill > 6f)
                    {
                        fillRun += i > 0 ? along[i] - along[i - 1] : 0f;
                        if (fillRun > worstFillRun)
                        {
                            worstFillRun = fillRun;
                            frx = x;
                            frz = z;
                        }
                    }
                    else
                    {
                        fillRun = 0f;
                    }

                    // Cross-track isolated berm check: sample ±80 m and ±160 m perpendicular to the corridor.
                    if (!nearBridge && i > 0 && i + 1 < count && Math.Abs(x) < kHalf - 200f && Math.Abs(z) < kHalf - 200f)
                    {
                        float tx = net.m_X[i + 1] - net.m_X[i - 1], tz = net.m_Z[i + 1] - net.m_Z[i - 1];
                        float tl = MathF.Sqrt(tx * tx + tz * tz);
                        if (tl > 10f)
                        {
                            float px = -tz / tl, pz = tx / tl;
                            float lx80 = x - px * 80f, lz80 = z - pz * 80f;
                            float rx80 = x + px * 80f, rz80 = z + pz * 80f;
                            // Skip natural lakeside ridges/isthmuses where ±80 m lands on flat water (outerStep == 0).
                            if (IsWet(res, sea, n, cell, lx80, lz80) || IsWet(res, sea, n, cell, rx80, rz80))
                            {
                                bermRun = 0f;
                                continue;
                            }
                            float hC = Program.SamplePublic(res, x, z);
                            float hL80 = Program.SamplePublic(res, lx80, lz80);
                            float hR80 = Program.SamplePublic(res, rx80, rz80);
                            float hL160 = Program.SamplePublic(res, x - px * 160f, z - pz * 160f);
                            float hR160 = Program.SamplePublic(res, x + px * 160f, z + pz * 160f);
                            float minDrop = hC - Math.Max(hL80, hR80);
                            float outerStep = Math.Max(Math.Abs(hL80 - hL160), Math.Abs(hR80 - hR160));
                            // Flat surroundings (outerStep small relative to the drop off the road) distinguish an
                            // artificial road berm from a natural convex mountain ridgeline.
                            bool isolatedBerm = minDrop > 3.5f && outerStep < Math.Min(3.5f, 0.45f * minDrop);
                            if (isolatedBerm)
                            {
                                if (minDrop > maxBerm) { maxBerm = minDrop; bx = x; bz = z; }
                                bermRun += along[i] - along[i - 1];
                                if (bermRun > worstBermRun) { worstBermRun = bermRun; brx = x; brz = z; }
                            }
                            else
                            {
                                bermRun = 0f;
                            }
                        }
                    }
                    else
                    {
                        bermRun = 0f;
                    }
                }
                if (maxFill > 12f || (worstFillRun > 300f && maxFill > 7f))
                {
                    list.Add((name + "-embankment-wedge", $"up to +{maxFill:F1} m fill above natural ground at ({fx:F0},{fz:F0}), {worstFillRun:F0} m run >6 m near ({frx:F0},{frz:F0})"));
                }
                else if (maxBerm > 6.5f || (worstBermRun > 250f && maxBerm > 3.8f))
                {
                    list.Add((name + "-embankment-wedge", $"isolated +{maxBerm:F1} m road berm above flat sides at ({bx:F0},{bz:F0}), {worstBermRun:F0} m run near ({brx:F0},{brz:F0})"));
                }
                else if (maxTunnelDam > 18f)
                {
                    list.Add((name + "-embankment-wedge", $"tunnel cover raised ground +{maxTunnelDam:F1} m above natural at ({tdx:F0},{tdz:F0})"));
                }
            }

            // Shallow concrete-walled sunken trench on flat/gentle terrain: CS2 renders mode -1 at -3..-10 m as an
            // open concrete retaining-wall trench (Side.Lowered) rather than a covered tunnel. Flag non-undersea
            // runs that stay shallow (< 10.5 m below ground) for >= 180 m without ever reaching a real tunnel, or
            // spend >= 450 m in shallow trench even when entering a tunnel (excluding road underpasses & near-sea tunnels).
            {
                float worstShallowRun = 0f, worstShallowDepth = 0f, sx0 = 0f, sz0 = 0f;
                float worstOpenLen = 0f, ox0 = 0f, oz0 = 0f;
                int runStart = -1;
                for (int i = 0; i <= count; i++)
                {
                    bool inCut = false;
                    if (i < count && net.m_Mode[i] == -1 && !net.m_UnderSea[i] && net.m_Y[i] >= sea + 2f)
                    {
                        bool nearRoadUnderpass = false;
                        if (net.m_Kind == PlannedKind.Rail && road != null)
                        {
                            for (int j = 0; j + 1 < road.Count; j++)
                            {
                                if (SegDist(net.m_X[i], net.m_Z[i], road.m_X[j], road.m_Z[j], road.m_X[j + 1], road.m_Z[j + 1]) < 80f)
                                {
                                    nearRoadUnderpass = true;
                                    break;
                                }
                            }
                        }
                        inCut = !nearRoadUnderpass;
                    }
                    if (inCut && runStart < 0)
                    {
                        runStart = i;
                    }
                    else if (!inCut && runStart >= 0)
                    {
                        int a = runStart, b = i - 1;
                        runStart = -1;
                        float runLen = along[b] - along[a];
                        if (runLen < 180f)
                        {
                            continue;
                        }
                        float maxD = 0f, curOpen = 0f, maxContigOpen = 0f;
                        int midIdx = (a + b) / 2, openAt = midIdx;
                        for (int k = a; k <= b; k++)
                        {
                            float d = Program.SamplePublic(res, net.m_X[k], net.m_Z[k]) - net.m_Y[k];
                            if (d > maxD) maxD = d;
                            if (k < b)
                            {
                                float dNext = Program.SamplePublic(res, net.m_X[k + 1], net.m_Z[k + 1]) - net.m_Y[k + 1];
                                if (Math.Min(d, dNext) < Cs2Contract.kOpenTrenchDetectorDepth)
                                {
                                    curOpen += along[k + 1] - along[k];
                                    if (curOpen > maxContigOpen)
                                    {
                                        maxContigOpen = curOpen;
                                        openAt = k;
                                    }
                                }
                                else
                                {
                                    curOpen = 0f;
                                }
                            }
                        }
                        if (maxD < Cs2Contract.kOpenTrenchDetectorDepth && runLen > worstShallowRun)
                        {
                            worstShallowRun = runLen;
                            worstShallowDepth = maxD;
                            sx0 = net.m_X[midIdx];
                            sz0 = net.m_Z[midIdx];
                        }
                        if (maxContigOpen >= 450f && maxContigOpen > worstOpenLen)
                        {
                            worstOpenLen = maxContigOpen;
                            ox0 = net.m_X[openAt];
                            oz0 = net.m_Z[openAt];
                        }
                    }
                }
                if (worstShallowRun >= 180f)
                {
                    list.Add((name + "-shallow-cut", $"{worstShallowRun:F0} m sunken trench (max {worstShallowDepth:F1} m deep, never reaches tunnel) at ({sx0:F0},{sz0:F0})"));
                }
                else if (worstOpenLen >= 450f)
                {
                    list.Add((name + "-shallow-cut", $"{worstOpenLen:F0} m shallow open trench (< 10.5 m deep) near ({ox0:F0},{oz0:F0})"));
                }
            }
        }

        foreach (NetStat st in netStats)
        {
            string name = st.Kind;
            if (st.MaxBridge > 60f)
            {
                list.Add((name + "-tall-bridge", $"{st.MaxBridge:F0} m above the ground"));
            }
            // Viaducts are what shows; long tunnels out of a mountain basin are what real railways build.
            if (st.Length > 1000f && st.Bridge / st.Length > 0.4f)
            {
                list.Add((name + "-mostly-bridge", $"{st.Bridge / st.Length:P0} on bridges, {st.Tunnel / st.Length:P0} in tunnels or cuttings"));
            }
        }

        if (metrics != null)
        {
            foreach (string kind in new[] { "rail", "road" })
            {
                float maxBridge = 0f, bridgeLen = 0f, totalLen = 0f;
                bool any = false;
                foreach (NetStat st in netStats)
                {
                    if (st.Kind != kind) continue;
                    any = true;
                    maxBridge = Math.Max(maxBridge, st.MaxBridge);
                    bridgeLen += st.Bridge;
                    totalLen += st.Length;
                }
                if (any)
                {
                    metrics[kind + "_bridge_max"] = maxBridge;
                    metrics[kind + "_bridge_share"] = bridgeLen / Math.Max(1f, totalLen);
                }
            }
            // Tunnel metrics (metric only, no finding): deepest point below the final ground and longest continuous run of
            // tunnel or cutting (not undersea), and the share of the line; maximum over the nets of one kind (share: of all of them).
            foreach (string kind in new[] { "rail", "road" })
            {
                float depth = 0, longest = 0, tunnelLen = 0, totalLen = 0;
                foreach (PlannedNet net in res.m_Planned)
                {
                    if ((net.m_Kind == PlannedKind.Rail ? "rail" : net.m_Kind == PlannedKind.Road ? "road" : "") != kind) continue;
                    float run = 0;
                    for (int i = 0; i + 1 < net.Count; i++)
                    {
                        float len = D(net.m_X[i], net.m_Z[i], net.m_X[i + 1], net.m_Z[i + 1]);
                        totalLen += len;
                        bool tun = net.m_Mode[i] == -1 && net.m_Mode[i + 1] == -1 && !net.m_UnderSea[i] && !net.m_UnderSea[i + 1];
                        if (tun) { tunnelLen += len; run += len; longest = Math.Max(longest, run); } else run = 0;
                    }
                    for (int i = 0; i < net.Count; i++)
                    {
                        if (net.m_Mode[i] == -1 && !net.m_UnderSea[i])
                        {
                            depth = Math.Max(depth, Program.SamplePublic(res, net.m_X[i], net.m_Z[i]) - net.m_Y[i]);
                        }
                    }
                }
                if (totalLen > 0)
                {
                    metrics[kind + "_tunnel_max_depth"] = depth;
                    metrics[kind + "_tunnel_max_len"] = longest;
                    metrics[kind + "_tunnel_share"] = tunnelLen / totalLen;
                }
            }
        }

        // Rail and road crossing at the same level; rail pillars on the avenue.
        PlannedNet rail = res.m_Planned.Find(p => p.m_Kind == PlannedKind.Rail);
        if (rail != null && road != null)
        {
            for (int i = 0; i + 1 < rail.Count; i++)
            {
                for (int j = 0; j + 1 < road.Count; j++)
                {
                    if (!Cross(rail.m_X[i], rail.m_Z[i], rail.m_X[i + 1], rail.m_Z[i + 1], road.m_X[j], road.m_Z[j], road.m_X[j + 1], road.m_Z[j + 1]))
                    {
                        continue;
                    }
                    // Heights where the two centre lines meet (segment averages misread a road climbing at 6 %).
                    float ax = rail.m_X[i], az = rail.m_Z[i], bx = rail.m_X[i + 1] - ax, bz = rail.m_Z[i + 1] - az;
                    float cx = road.m_X[j], cz = road.m_Z[j], dx = road.m_X[j + 1] - cx, dz = road.m_Z[j + 1] - cz;
                    float den = bx * dz - bz * dx;
                    float t = Math.Clamp(((cx - ax) * dz - (cz - az) * dx) / den, 0f, 1f);
                    float u = Math.Clamp(((cx - ax) * bz - (cz - az) * bx) / den, 0f, 1f);
                    float dy = rail.m_Y[i] + (rail.m_Y[i + 1] - rail.m_Y[i]) * t - (road.m_Y[j] + (road.m_Y[j + 1] - road.m_Y[j]) * u);
                    if (Math.Abs(dy) < 6f)
                    {
                        list.Add(("rail-road-level-crossing", $"at ({rail.m_X[i]:F0},{rail.m_Z[i]:F0}), {dy:F1} m apart"));
                    }
                }
            }
            bool pillarOnRoad = false;
            for (int i = 0; i < rail.Count && !pillarOnRoad; i++)
            {
                if (rail.m_Mode[i] != 1)
                {
                    continue;
                }
                for (int j = 0; j + 1 < road.Count; j++)
                {
                    if (SegDist(rail.m_X[i], rail.m_Z[i], road.m_X[j], road.m_Z[j], road.m_X[j + 1], road.m_Z[j + 1]) < 22f)
                    {
                        list.Add(("rail-pillar-on-road", $"at ({rail.m_X[i]:F0},{rail.m_Z[i]:F0})"));
                        pillarOnRoad = true;
                        break;
                    }
                }
            }
        }
    }

    private static void DetectStartArea(GenResult res, PlannedNet road, List<(string, string)> list)
    {
        // --- start area
        if (res.m_StartAreaLandFraction < 0.95f)
        {
            list.Add(("start-wet", $"{1f - res.m_StartAreaLandFraction:P0} of the starting tiles under water"));
        }
        if (road != null && res.m_StartCentre != null)
        {
            float d = D(road.m_X[0], road.m_Z[0], res.m_StartCentre[0], res.m_StartCentre[1]);
            if (d > 600f)
            {
                list.Add(("road-misses-start", $"avenue starts {d:F0} m from the start centre"));
            }
        }
    }

    private static void DetectRiver(GenRequest req, GenResult res, float sea, int n, float cell,
        Dictionary<string, double> metrics, List<(string, string)> list)
    {
        // --- river
        if (res.m_RiverLineX != null)
        {
            float gap = 0f, worstGap = 0f, gpx = 0f, gpz = 0f;
            int m = res.m_RiverLineX.Length;
            for (int i = 0; i < m; i++)
            {
                float x = res.m_RiverLineX[i], z = res.m_RiverLineZ[i];
                if (Math.Abs(x) > kHalf - 250f || Math.Abs(z) > kHalf - 250f)
                {
                    gap = 0f;
                    continue;
                }
                if (IsWet(res, sea, n, cell, x, z))
                {
                    gap = 0f;
                }
                else
                {
                    gap += 50f;
                    if (gap > worstGap) { worstGap = gap; gpx = x; gpz = z; }
                }
            }
            // Natural rivers: a spring under high ground, a gentle first kilometre (steeper, the game's water runs off
            // and shows as puddles), and no leaving the map to come back in.
            {
                float hx = res.m_RiverLineX[0], hz = res.m_RiverLineZ[0];
                bool rises = Math.Abs(hx) < kHalf - 500f && Math.Abs(hz) < kHalf - 500f;
                if (rises)
                {
                    float high = float.MinValue;
                    for (float dz = -1500f; dz <= 1500f; dz += 100f)
                    {
                        for (float dx = -1500f; dx <= 1500f; dx += 100f)
                        {
                            float qx = hx + dx, qz = hz + dz;
                            if (dx * dx + dz * dz <= 1500f * 1500f && Math.Abs(qx) < kHalf && Math.Abs(qz) < kHalf)
                            {
                                high = Math.Max(high, Program.SamplePublic(res, qx, qz));
                            }
                        }
                    }
                    float springY = sea + res.m_RiverLineSurface[0];
                    // (Not for a river out of a lake: a lake needs no high ground.)
                    if (high - springY < 30f && !res.m_RiverLakeHead)
                    {
                        list.Add(("river-spring-low", $"spring at ({hx:F0},{hz:F0}) with land only {high - springY:F0} m above it within 1.5 km"));
                    }
                    // River out of a lake with no lake: planned water 1 m+ over the ground within 400 m of its head,
                    // off its channel.
                    if (res.m_RiverLakeHead)
                    {
                        CheckLakeNear(list, res, hx, hz, 400f, 10000f, "river-lake-head-dry", $"the river is to come out of a lake at ({hx:F0},{hz:F0})");
                    }
                    // Plan side (GenResult.m_HeadLake, set where TryHeadLake commits): the lake planned there must be
                    // wet in the final water plan, and sit 0-1 m over the river's water at its head.
                    if (res.m_HeadLake != null && res.m_HeadLakeCells != null)
                    {
                        (int cells, int wetCells) = HeadLakeWet(res);
                        if (cells > 0 && wetCells < cells * kHeadLakeMinWet)
                        {
                            list.Add(("river-lake-head-lost", $"a head lake of {res.m_HeadLake[3] / 1e4f:F0} ha was planned round ({res.m_HeadLake[0]:F0},{res.m_HeadLake[1]:F0}), but only {100f * wetCells / cells:F0}% of it is wet in the final water plan"));
                        }
                        float above = res.m_HeadLake[2] - res.m_RiverLineSurface[0];
                        if (above < kHeadLakeBelow || above > kHeadLakeAbove)
                        {
                            list.Add(("river-lake-level", $"the head lake's planned water ({res.m_HeadLake[2]:F1} m) is {above:F1} m {(above < 0f ? "below" : "above")} the river's at its head ({res.m_RiverLineSurface[0]:F1} m)"));
                        }
                    }
                    int k1 = 0;
                    float run = 0f;
                    while (k1 + 1 < m && run < 1000f)
                    {
                        run += D(res.m_RiverLineX[k1], res.m_RiverLineZ[k1], res.m_RiverLineX[k1 + 1], res.m_RiverLineZ[k1 + 1]);
                        k1++;
                    }
                    float headSlope = (res.m_RiverLineSurface[0] - res.m_RiverLineSurface[k1]) / Math.Max(1f, run);
                    if (headSlope > 0.085f)
                    {
                        list.Add(("river-head-steep", $"water falls {headSlope:P1} over the first {run:F0} m below the spring at ({hx:F0},{hz:F0})"));
                    }
                }
                // River into a lake with no lake: under 10 ha of planned water 1 m+ over the ground within 600 m of its
                // end, off its channel.
                if (res.m_RiverIntoLake)
                {
                    float lx = res.m_RiverLineX[m - 1], lz = res.m_RiverLineZ[m - 1];
                    CheckLakeNear(list, res, lx, lz, 600f, 100000f, "river-into-lake-dry", $"the river is to end in a lake at ({lx:F0},{lz:F0})");
                }
                // The lake asked for and not made (not a bug: how often the generator falls back).
                if (res.m_Recipe.Contains("river from a lake") && !res.m_RiverLakeHead)
                {
                    list.Add(("river-lake-head-unplanned", "a river from a lake was asked for, but it rises from a spring"));
                }
                if (res.m_Recipe.Contains("river into a lake") && !res.m_RiverIntoLake)
                {
                    list.Add(("river-into-lake-unplanned", "a river into a lake was asked for, but no place along it held one"));
                }
                // Sharp bends: a vertex of the final line (50 m apart) turning more than 60 degrees (LimitBends keeps
                // them under ~29).
                {
                    int bends = 0;
                    float maxTurn = 0f, worstTurn = 0f, bx = 0f, bz = 0f;
                    for (int i = 1; i + 1 < m; i++)
                    {
                        float ax = res.m_RiverLineX[i] - res.m_RiverLineX[i - 1], az = res.m_RiverLineZ[i] - res.m_RiverLineZ[i - 1];
                        float cx = res.m_RiverLineX[i + 1] - res.m_RiverLineX[i], cz = res.m_RiverLineZ[i + 1] - res.m_RiverLineZ[i];
                        float la = MathF.Sqrt(ax * ax + az * az), lc = MathF.Sqrt(cx * cx + cz * cz);
                        if (la < 1f || lc < 1f)
                        {
                            continue;
                        }
                        float turn = MathF.Acos(Math.Clamp((ax * cx + az * cz) / (la * lc), -1f, 1f)) * 180f / MathF.PI;
                        if (turn > maxTurn)
                        {
                            maxTurn = turn;
                        }
                        if (turn > 60f)
                        {
                            bends++;
                            if (turn > worstTurn)
                            {
                                worstTurn = turn;
                                bx = res.m_RiverLineX[i];
                                bz = res.m_RiverLineZ[i];
                            }
                        }
                    }
                    if (metrics != null) { metrics["bend_max"] = maxTurn; }
                    if (bends > 0)
                    {
                        list.Add(("river-bend", $"{bends} points of the river turn more than 60 degrees, the sharpest {worstTurn:F0} at ({bx:F0},{bz:F0})"));
                    }
                }
                // Self-crossing loop or pinched hairpin fold (two reaches separated by >= 200 m along the river whose
                // centerlines pass closer than their combined channel width with arc >= 2.6 * chord, rendering in game
                // as a full-width dead-end river spur spawning abruptly out of flat ground).
                {
                    var rAlong = new float[m];
                    for (int i = 1; i < m; i++)
                    {
                        rAlong[i] = rAlong[i - 1] + D(res.m_RiverLineX[i - 1], res.m_RiverLineZ[i - 1], res.m_RiverLineX[i], res.m_RiverLineZ[i]);
                    }
                    bool folded = false;
                    float fx = 0f, fz = 0f, foldArc = 0f, foldChord = 0f;
                    for (int i = 0; i + 1 < m && !folded; i++)
                    {
                        if (Math.Abs(res.m_RiverLineX[i]) > kHalf - 80f || Math.Abs(res.m_RiverLineZ[i]) > kHalf - 80f)
                        {
                            continue;
                        }
                        for (int j = i + 2; j < m; j++)
                        {
                            if (Math.Abs(res.m_RiverLineX[j]) > kHalf - 80f || Math.Abs(res.m_RiverLineZ[j]) > kHalf - 80f)
                            {
                                continue;
                            }
                            if (j + 1 < m && Cross(res.m_RiverLineX[i], res.m_RiverLineZ[i], res.m_RiverLineX[i + 1], res.m_RiverLineZ[i + 1],
                                res.m_RiverLineX[j], res.m_RiverLineZ[j], res.m_RiverLineX[j + 1], res.m_RiverLineZ[j + 1]))
                            {
                                folded = true;
                                fx = res.m_RiverLineX[i]; fz = res.m_RiverLineZ[i];
                                foldArc = rAlong[j] - rAlong[i]; foldChord = 0f;
                                break;
                            }
                            float arc = rAlong[j] - rAlong[i];
                            if (arc < 200f)
                            {
                                continue;
                            }
                            float hw = res.m_RiverLineHalfWidth != null
                                ? Math.Min(res.m_RiverLineHalfWidth[i], res.m_RiverLineHalfWidth[j])
                                : 35f;
                            float chord = D(res.m_RiverLineX[i], res.m_RiverLineZ[i], res.m_RiverLineX[j], res.m_RiverLineZ[j]);
                            if (chord < Math.Max(110f, 1.8f * hw) && arc >= 2.6f * Math.Max(chord, 25f))
                            {
                                folded = true;
                                fx = res.m_RiverLineX[(i + j) / 2]; fz = res.m_RiverLineZ[(i + j) / 2];
                                foldArc = arc; foldChord = chord;
                                break;
                            }
                        }
                    }
                    if (folded)
                    {
                        list.Add(("river-hairpin-spur", $"river centerline folds back on itself ({foldArc:F0} m loop across {foldChord:F0} m neck near ({fx:F0},{fz:F0}))"));
                    }
                }
                // Bank walls: one-pixel ground steps within half-width + 60 m of the line, over 1.5 m and more than
                // three times the steps either side. They draw as a sawtooth along diagonal banks in game.
                {
                    int r = res.m_Resolution;
                    float px = 2f * kHalf / r;
                    float[] hm = res.m_Heights;
                    var seen = new HashSet<int>();
                    int walls = 0, cutWalls = 0;
                    float tallest = 0f, wx = 0f, wz = 0f, cutTallest = 0f, cwx = 0f, cwz = 0f;
                    // Within a road's or railway's reach the step is its cut or embankment edge, not the bank: counted
                    // apart.
                    bool NearNet(float qx, float qz)
                    {
                        foreach (Constraint c in req.m_Constraints)
                        {
                            if (SegDist(qx, qz, c.m_X0, c.m_Z0, c.m_X1, c.m_Z1) < c.m_HalfWidth + 40f)
                            {
                                return true;
                            }
                        }
                        return false;
                    }
                    for (int i = 0; i < m; i++)
                    {
                        float vx = res.m_RiverLineX[i], vz = res.m_RiverLineZ[i];
                        if (Math.Abs(vx) > kHalf - 100f || Math.Abs(vz) > kHalf - 100f)
                        {
                            continue;
                        }
                        float reach = res.m_RiverLineHalfWidth[i] + 60f;
                        // Only steps that stand out of the water (a narrow river's channel wall is pixel-steep
                        // underwater).
                        float waterTop = sea + res.m_RiverLineSurface[i] + 0.3f;
                        int cx = (int)((vx + kHalf) / px), cz = (int)((vz + kHalf) / px), rr = (int)(reach / px) + 1;
                        for (int z = Math.Max(2, cz - rr); z <= Math.Min(r - 3, cz + rr); z++)
                        {
                            for (int x = Math.Max(2, cx - rr); x <= Math.Min(r - 3, cx + rr); x++)
                            {
                                // Judged against the nearest line point's water (on a steep head it changes metres
                                // within a window).
                                float qx0 = -kHalf + (x + 0.5f) * px - vx, qz0 = -kHalf + (z + 0.5f) * px - vz;
                                float di = qx0 * qx0 + qz0 * qz0;
                                if (i > 0 && D(-kHalf + (x + 0.5f) * px, -kHalf + (z + 0.5f) * px, res.m_RiverLineX[i - 1], res.m_RiverLineZ[i - 1]) < MathF.Sqrt(di)
                                    || i + 1 < m && D(-kHalf + (x + 0.5f) * px, -kHalf + (z + 0.5f) * px, res.m_RiverLineX[i + 1], res.m_RiverLineZ[i + 1]) < MathF.Sqrt(di))
                                {
                                    continue;
                                }
                                int k = z * r + x;
                                if (!seen.Add(k))
                                {
                                    continue;
                                }
                                for (int axis = 0; axis < 2; axis++)
                                {
                                    int s1 = axis == 0 ? 1 : r;
                                    float d0 = Math.Abs(hm[k] - hm[k - s1]), d1 = Math.Abs(hm[k + s1] - hm[k]), d2 = Math.Abs(hm[k + 2 * s1] - hm[k + s1]);
                                    if (d1 > 1.5f && d1 > 3f * Math.Max(d0, d2) && Math.Max(hm[k], hm[k + s1]) > waterTop)
                                    {
                                        float qx = -kHalf + (x + 0.5f) * px, qz = -kHalf + (z + 0.5f) * px;
                                        if (NearNet(qx, qz))
                                        {
                                            cutWalls++;
                                            if (d1 > cutTallest)
                                            {
                                                cutTallest = d1;
                                                cwx = qx;
                                                cwz = qz;
                                            }
                                            continue;
                                        }
                                        walls++;
                                        if (d1 > tallest)
                                        {
                                            tallest = d1;
                                            wx = qx;
                                            wz = qz;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    if (metrics != null)
                    {
                        metrics["bankwall_n"] = walls; metrics["bankwall_max"] = tallest;
                        metrics["cutwall_n"] = cutWalls; metrics["cutwall_max"] = cutTallest;
                    }
                    if (walls > 20)
                    {
                        list.Add(("river-bank-wall", $"{walls} one-pixel steps near the river, the tallest {tallest:F1} m at ({wx:F0},{wz:F0})"));
                    }
                    if (cutWalls > 20)
                    {
                        list.Add(("net-cut-wall", $"{cutWalls} one-pixel steps at a road's or railway's edge near the river, the tallest {cutTallest:F1} m at ({cwx:F0},{cwz:F0})"));
                    }
                }
                int crossings = 0;
                bool wasIn = Math.Abs(hx) < kHalf && Math.Abs(hz) < kHalf;
                for (int i = 1; i < m; i++)
                {
                    bool isIn = Math.Abs(res.m_RiverLineX[i]) < kHalf && Math.Abs(res.m_RiverLineZ[i]) < kHalf;
                    if (isIn != wasIn)
                    {
                        crossings++;
                        wasIn = isIn;
                    }
                }
                if (crossings > (rises ? 1 : 2))
                {
                    list.Add(("river-leaves-and-returns", $"the river crosses the map edge {crossings} times"));
                }
            }
            // Canyon: a slot with steep walls right at the water, the lower bank more than 20 m over it within 60 m of
            // the channel (both sides a third steep or more). A valley side rising 30 m in 150 m is just a mountain
            // valley.
            {
                float deepest = 0f, cxk = 0f, czk = 0f;
                // Not the first 300 m below a spring: a spring at a mountain's foot lies in a V-shaped valley head, as
                // it should.
                bool springHere = Math.Abs(res.m_RiverLineX[0]) < kHalf - 500f && Math.Abs(res.m_RiverLineZ[0]) < kHalf - 500f;
                for (int i = 1; i + 1 < m; i++)
                {
                    float x = res.m_RiverLineX[i], z = res.m_RiverLineZ[i];
                    if (Math.Abs(x) > kHalf - 300f || Math.Abs(z) > kHalf - 300f || res.m_RiverLineSurface[i] <= 0.3f
                        || springHere && D(x, z, res.m_RiverLineX[0], res.m_RiverLineZ[0]) < 300f)
                    {
                        continue;
                    }
                    float tx = res.m_RiverLineX[i + 1] - res.m_RiverLineX[i - 1], tz = res.m_RiverLineZ[i + 1] - res.m_RiverLineZ[i - 1];
                    float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                    float w = res.m_RiverLineHalfWidth[i];
                    float lowSide = float.MaxValue;
                    foreach (float side in new[] { -1f, 1f })
                    {
                        lowSide = Math.Min(lowSide, Program.SamplePublic(res, x - tz / tl * (w + 60f) * side, z + tx / tl * (w + 60f) * side));
                    }
                    float depth = lowSide - (sea + res.m_RiverLineSurface[i]);
                    if (depth > deepest) { deepest = depth; cxk = x; czk = z; }
                }
                if (metrics != null) { metrics["canyon_max"] = deepest; }
                if (deepest > 20f)
                {
                    list.Add(("river-canyon", $"both banks stand over {deepest:F0} m above the water 60 m from the channel at ({cxk:F0},{czk:F0})"));
                }
            }
            if (metrics != null)
            {
                float len = 0f;
                for (int i = 1; i < m; i++)
                {
                    len += D(res.m_RiverLineX[i - 1], res.m_RiverLineZ[i - 1], res.m_RiverLineX[i], res.m_RiverLineZ[i]);
                }
                float straight = D(res.m_RiverLineX[0], res.m_RiverLineZ[0], res.m_RiverLineX[m - 1], res.m_RiverLineZ[m - 1]);
                metrics["river_len"] = len;
                if (straight > 1f) { metrics["river_sinu"] = len / straight; }
            }
            if (worstGap > 100f)
            {
                list.Add(("river-dry-stretch", $"{worstGap:F0} m of the river's line dry, at ({gpx:F0},{gpz:F0})"));
            }
            // Land beside a flowing river lower than its water and dry in the plan: in game the river spills there.
            if (res.m_RiverLineHalfWidth != null)
            {
                // Nearest piece of the line (within 30 vertices): distance, half-width and water. Probing out from one
                // vertex at a bend lands in the next piece's channel or beside lower water.
                (float d, float w, float surf) Nearest(float px, float pz, int near)
                {
                    (float d, float w, float surf) best = (float.MaxValue, 0f, 0f);
                    for (int k = Math.Max(0, near - 30); k + 1 < Math.Min(m, near + 30); k++)
                    {
                        float ax = res.m_RiverLineX[k], az = res.m_RiverLineZ[k];
                        float bx = res.m_RiverLineX[k + 1] - ax, bz = res.m_RiverLineZ[k + 1] - az;
                        float t = Math.Clamp(((px - ax) * bx + (pz - az) * bz) / Math.Max(1e-3f, bx * bx + bz * bz), 0f, 1f);
                        float d = D(px, pz, ax + bx * t, az + bz * t);
                        if (d < best.d)
                        {
                            best = (d,
                                res.m_RiverLineHalfWidth[k] + (res.m_RiverLineHalfWidth[k + 1] - res.m_RiverLineHalfWidth[k]) * t,
                                res.m_RiverLineSurface[k] + (res.m_RiverLineSurface[k + 1] - res.m_RiverLineSurface[k]) * t);
                        }
                    }
                    return best;
                }
                int spill = 0;
                float sx0 = 0f, sz0 = 0f, depth = 0f;
                for (int i = 1; i + 1 < m; i++)
                {
                    float x = res.m_RiverLineX[i], z = res.m_RiverLineZ[i], surf = res.m_RiverLineSurface[i];
                    if (surf <= 0.3f || Math.Abs(x) > kHalf - 300f || Math.Abs(z) > kHalf - 300f)
                    {
                        continue;
                    }
                    float tx = res.m_RiverLineX[i + 1] - res.m_RiverLineX[i - 1], tz = res.m_RiverLineZ[i + 1] - res.m_RiverLineZ[i - 1];
                    float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                    float w = res.m_RiverLineHalfWidth[i];
                    foreach (float side in new[] { -1f, 1f })
                    {
                        // Walk out from the bank: low dry land counts only while no bank crest above the water lies
                        // between it and the river (land behind a bank cannot flood).
                        float crest = float.MinValue;
                        for (float off = 5f; off <= 160f; off += 10f)
                        {
                            float px = x - tz / tl * (w + off) * side, pz = z + tx / tl * (w + off) * side;
                            float g = Program.SamplePublic(res, px, pz);
                            crest = Math.Max(crest, g);
                            if (crest >= sea + surf + 0.3f)
                            {
                                break;
                            }
                            if (g < sea + surf - 0.3f && !IsWet(res, sea, n, cell, px, pz))
                            {
                                // The water's edge lies up the bank slope: not a spill. Nor the first 200 m below a
                                // head lake, whose soft edge lowers the ground round the outlet.
                                var near = Nearest(px, pz, i);
                                if (near.d < near.w + 15f || g >= sea + near.surf - 0.3f
                                    || res.m_RiverLakeHead && D(px, pz, res.m_RiverLineX[0], res.m_RiverLineZ[0]) < 200f)
                                {
                                    continue;
                                }
                                if (spill == 0) { sx0 = px; sz0 = pz; }
                                spill++;
                                depth = Math.Max(depth, sea + near.surf - g);
                                break;
                            }
                        }
                    }
                }
                if (metrics != null) { metrics["spill_n"] = spill; metrics["spill_depth"] = depth; }
                if (spill > 3)
                {
                    list.Add(("river-spills", $"{spill} points beside the river below its water (up to {depth:F1} m), first at ({sx0:F0},{sz0:F0})"));
                }
            }
            // The river must end in the sea or off the map, not on land inside it.
            float ex = res.m_RiverLineX[m - 1], ez = res.m_RiverLineZ[m - 1];
            if (Math.Abs(ex) < kHalf - 250f && Math.Abs(ez) < kHalf - 250f && !IsWet(res, sea, n, cell, ex, ez))
            {
                list.Add(("river-ends-on-land", $"line ends dry at ({ex:F0},{ez:F0})"));
            }
            // Water only ever runs downhill: no point of the river's surface above the one before it.
            float rise = 0f;
            int riseAt = -1;
            for (int i = 1; i < m; i++)
            {
                float r = res.m_RiverLineSurface[i] - res.m_RiverLineSurface[i - 1];
                if (r > rise)
                {
                    rise = r;
                    riseAt = i;
                }
            }
            if (rise > 0.05f)
            {
                list.Add(("river-runs-uphill", $"water rises {rise:F2} m downstream at ({res.m_RiverLineX[riseAt]:F0},{res.m_RiverLineZ[riseAt]:F0})"));
            }
        }
        // Water-network creek checks (tributaries, coastal creeks, lake creeks) run on all maps including riverless ones.
        DetectCreeks(res, sea, list);
    }

    private static void DetectCreeks(GenResult res, float sea, List<(string, string)> list)
    {
        if (res.m_CreekInfos == null || res.m_CreekInfos.Count == 0)
        {
            return;
        }
        int damCount = 0, tCount = 0, lowSpringCount = 0, shallowCount = 0, orphanLakeCount = 0;
        float worstDamH = -999f, damX = 0f, damZ = 0f, worstDamLen = 0f;
        float worstAngle = 0f, tx0 = 0f, tz0 = 0f;
        float worstRelief = float.MaxValue, lsx = 0f, lsz = 0f;
        float worstDepth = float.MaxValue, worstW = float.MaxValue, shx = 0f, shz = 0f;
        float worstLakeHa = float.MaxValue, olx = 0f, olz = 0f;
        foreach (CreekInfo ck in res.m_CreekInfos)
        {
            if (ck.m_X == null || ck.m_X.Length < 4)
            {
                continue;
            }
            int last = ck.m_X.Length - 1;
            // 1. Mouth continuity / dirt dam check: walk the last 150 m of the creek and straight into the parent centre.
            float dryLen = 0f, maxDryRun = 0f, bestDamH = -999f, dx0 = ck.m_X[last], dz0 = ck.m_Z[last];
            void Probe(float qx, float qz, float targetSurf, float stepLen)
            {
                if (Math.Abs(qx) >= kHalf - 5f || Math.Abs(qz) >= kHalf - 5f) return;
                float g = Program.SamplePublic(res, qx, qz);
                float over = g - (sea + targetSurf);
                if (over > -0.10f)
                {
                    dryLen += stepLen;
                    if (dryLen > maxDryRun) maxDryRun = dryLen;
                    if (over > bestDamH) { bestDamH = over; dx0 = qx; dz0 = qz; }
                }
                else
                {
                    dryLen = 0f;
                }
            }
            int kStart = Math.Max(0, last - 6); // last ~150 m
            for (int k = kStart; k < last; k++)
            {
                float seg = D(ck.m_X[k], ck.m_Z[k], ck.m_X[k + 1], ck.m_Z[k + 1]);
                int subs = Math.Max(1, (int)Math.Ceiling(seg / 5f));
                for (int s = 0; s < subs; s++)
                {
                    float u = (s + 0.5f) / subs;
                    float qx = ck.m_X[k] + (ck.m_X[k + 1] - ck.m_X[k]) * u;
                    float qz = ck.m_Z[k] + (ck.m_Z[k + 1] - ck.m_Z[k]) * u;
                    float sf = ck.m_Surf[k] + (ck.m_Surf[k + 1] - ck.m_Surf[k]) * u;
                    // Across the river bank lip (within ParentW + 25 m of the parent centre), judge against the parent's
                    // actual water level so a raised sill right at the waterline is caught even if creek Surf stayed high.
                    float distP = D(qx, qz, ck.m_ParentX, ck.m_ParentZ);
                    float refSurf = distP <= ck.m_ParentW + 25f ? ck.m_ParentSurf : Math.Max(sf, ck.m_ParentSurf);
                    Probe(qx, qz, refSurf, seg / subs);
                }
            }
            // Bridge gap from creek's last point into the parent channel (if trimmed short by lastKeep or stopping at bank).
            float gap = D(ck.m_X[last], ck.m_Z[last], ck.m_ParentX, ck.m_ParentZ);
            if (gap > 5f)
            {
                int subs = Math.Max(1, (int)Math.Ceiling(gap / 5f));
                for (int s = 0; s < subs; s++)
                {
                    float u = (s + 0.5f) / subs;
                    float qx = ck.m_X[last] + (ck.m_ParentX - ck.m_X[last]) * u;
                    float qz = ck.m_Z[last] + (ck.m_ParentZ - ck.m_Z[last]) * u;
                    float sf = ck.m_Surf[last] + (ck.m_ParentSurf - ck.m_Surf[last]) * u;
                    Probe(qx, qz, sf, gap / subs);
                }
            }
            if (maxDryRun >= 10f || bestDamH >= 0.25f)
            {
                damCount++;
                if (bestDamH > worstDamH || (bestDamH == worstDamH && maxDryRun > worstDamLen))
                {
                    worstDamH = bestDamH;
                    worstDamLen = maxDryRun;
                    damX = dx0;
                    damZ = dz0;
                }
            }

            // 2. Confluence angle: only applies to channel-to-channel confluences (not open sea or round lakes).
            float ptl = MathF.Sqrt(ck.m_ParentTx * ck.m_ParentTx + ck.m_ParentTz * ck.m_ParentTz);
            if (ck.m_Terminus == WaterTerminus.Channel && ptl > 0.5f)
            {
                int kRef = last;
                float acc = 0f;
                while (kRef > 0 && acc < 120f)
                {
                    acc += D(ck.m_X[kRef], ck.m_Z[kRef], ck.m_X[kRef - 1], ck.m_Z[kRef - 1]);
                    kRef--;
                }
                float ax = ck.m_X[last] - ck.m_X[kRef], az = ck.m_Z[last] - ck.m_Z[kRef];
                float al = MathF.Sqrt(ax * ax + az * az);
                if (al > 20f)
                {
                    float dot = Math.Clamp((ax * ck.m_ParentTx + az * ck.m_ParentTz) / (al * ptl), -1f, 1f);
                    float ang = MathF.Acos(dot) * 180f / MathF.PI;
                    if (ang > 80f)
                    {
                        tCount++;
                        if (ang > worstAngle)
                        {
                            worstAngle = ang;
                            tx0 = ck.m_X[last];
                            tz0 = ck.m_Z[last];
                        }
                    }
                }
            }

            // 3. Highland valley-head spring check (matched to Real-Earth River Yardstick): on-map springs (not border
            // inflows or lake outflows) must sit inside real valley walls (>= 20 m local p90 relief within 500 m AND
            // >= 28 m within 1.5 km), never abruptly out of flat meadow.
            if (!ck.m_FlowsIn && !ck.m_FromLake && Math.Abs(ck.m_X[0]) < kHalf - 50f && Math.Abs(ck.m_Z[0]) < kHalf - 50f)
            {
                float sx = ck.m_X[0], sz = ck.m_Z[0];
                float springH = Math.Max(Program.SamplePublic(res, sx, sz), sea + ck.m_Surf[0]);
                float maxH = springH;
                var localRing = new List<float>(49);
                for (float dz = -1500f; dz <= 1500f; dz += 150f)
                {
                    for (float dx = -1500f; dx <= 1500f; dx += 150f)
                    {
                        float r2 = dx * dx + dz * dz;
                        if (r2 > 1500f * 1500f) continue;
                        float qx = sx + dx, qz = sz + dz;
                        float gh;
                        if (Math.Abs(qx) < kHalf - 5f && Math.Abs(qz) < kHalf - 5f)
                        {
                            gh = Program.SamplePublic(res, qx, qz);
                        }
                        else if (res.m_WorldHeights != null && res.m_WorldResolution > 0)
                        {
                            gh = res.SampleWorldHeight(qx, qz);
                        }
                        else
                        {
                            continue;
                        }
                        if (gh > maxH) maxH = gh;
                        if (r2 <= 500f * 500f) localRing.Add(gh);
                    }
                }
                float relief = maxH - springH;
                localRing.Sort();
                float localRelief = localRing.Count >= 4 ? localRing[(int)(0.90f * (localRing.Count - 1))] - springH : relief;
                if (relief < 28f || localRelief < 20f)
                {
                    lowSpringCount++;
                    float worst = Math.Min(relief, localRelief);
                    if (worst < worstRelief)
                    {
                        worstRelief = worst;
                        lsx = sx;
                        lsz = sz;
                    }
                }
            }

            // 4. River-like water depth & width check: creeks < 1.45 m deep or < 6.5 m half-width render in CS2
            // as shallow muddy brown ditches instead of real blue-green streams.
            {
                var depths = new List<float>();
                float minW = float.MaxValue;
                int wetEnd = Math.Min(last - 2, ck.m_Wet);
                float sampleX = ck.m_X[last / 2], sampleZ = ck.m_Z[last / 2];
                for (int k = ck.m_FlowsIn ? 0 : 4; k <= wetEnd; k++)
                {
                    float qx = ck.m_X[k], qz = ck.m_Z[k];
                    if (Math.Abs(qx) >= kHalf - 40f || Math.Abs(qz) >= kHalf - 40f) continue;
                    if (D(qx, qz, ck.m_ParentX, ck.m_ParentZ) <= ck.m_ParentW + 25f) continue;
                    float dep = (sea + ck.m_Surf[k]) - Program.SamplePublic(res, qx, qz);
                    depths.Add(dep);
                    if (ck.m_W != null && k < ck.m_W.Length && ck.m_W[k] < minW)
                    {
                        minW = ck.m_W[k];
                    }
                }
                if (depths.Count >= 3)
                {
                    depths.Sort();
                    float p25 = depths[depths.Count / 4];
                    if (p25 < 1.45f || minW < 6.5f)
                    {
                        shallowCount++;
                        if (p25 < worstDepth || (p25 == worstDepth && minW < worstW))
                        {
                            worstDepth = p25;
                            worstW = minW;
                            shx = sampleX;
                            shz = sampleZ;
                        }
                    }
                }
            }

            // 5. Lake-outflow source integrity: a stream flagged FromLake must remain water-connected at its head to a
            // real lake (>= 5 ha of off-channel water within 600 m), never stranded on flat ground after draining/splitting its lake.
            if (ck.m_FromLake && res.m_WaterSurface != null && res.m_HydroResolution > 0)
            {
                float sx = ck.m_X[0], sz = ck.m_Z[0];
                int hn = res.m_HydroResolution;
                float hcell = 2f * kHalf / hn;
                int sx0 = Math.Clamp((int)((sx + kHalf) / hcell), 0, hn - 1);
                int sz0 = Math.Clamp((int)((sz + kHalf) / hcell), 0, hn - 1);
                int startC = sz0 * hn + sx0;
                float sfc0 = res.m_WaterSurface[startC];
                int offChanCells = 0;
                if (sfc0 > Program.SamplePublic(res, sx, sz) + 0.25f)
                {
                    int radC = (int)Math.Ceiling(600f / hcell);
                    int xMin = Math.Max(0, sx0 - radC), xMax = Math.Min(hn - 1, sx0 + radC);
                    int zMin = Math.Max(0, sz0 - radC), zMax = Math.Min(hn - 1, sz0 + radC);
                    int wBox = xMax - xMin + 1, hBox = zMax - zMin + 1;
                    var vis = new bool[wBox * hBox];
                    var q = new Queue<int>();
                    vis[(sz0 - zMin) * wBox + (sx0 - xMin)] = true;
                    q.Enqueue(startC);
                    while (q.Count > 0)
                    {
                        int c = q.Dequeue();
                        int cx = c % hn, cz = c / hn;
                        float wx = -kHalf + (cx + 0.5f) * hcell, wz = -kHalf + (cz + 0.5f) * hcell;
                        if (!OnRiverBank(res, wx, wz) && res.m_WaterSurface[c] > Program.SamplePublic(res, wx, wz) + 0.6f)
                        {
                            offChanCells++;
                        }
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            int nz = cz + dz;
                            if (nz < zMin || nz > zMax) continue;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int nx = cx + dx;
                                if (nx < xMin || nx > xMax) continue;
                                int vi = (nz - zMin) * wBox + (nx - xMin);
                                if (vis[vi]) continue;
                                int nb = nz * hn + nx;
                                float ns = res.m_WaterSurface[nb];
                                if (ns > -1e5f && Math.Abs(ns - sfc0) <= 2.5f)
                                {
                                    float nwx = -kHalf + (nx + 0.5f) * hcell, nwz = -kHalf + (nz + 0.5f) * hcell;
                                    if (ns > Program.SamplePublic(res, nwx, nwz) + 0.25f)
                                    {
                                        vis[vi] = true;
                                        q.Enqueue(nb);
                                    }
                                }
                            }
                        }
                    }
                }
                float lakeHa = offChanCells * hcell * hcell / 1e4f;
                if (lakeHa < 5.0f)
                {
                    orphanLakeCount++;
                    if (lakeHa < worstLakeHa)
                    {
                        worstLakeHa = lakeHa;
                        olx = sx;
                        olz = sz;
                    }
                }
            }
        }
        if (damCount > 0)
        {
            list.Add(("creek-mouth-dam", $"{damCount} creek mouth(s) blocked/disconnected (worst +{worstDamH:F2} m over water, {worstDamLen:F0} m dry at ({damX:F0},{damZ:F0}))"));
        }
        if (tCount > 0)
        {
            list.Add(("creek-t-junction", $"{tCount} creek(s) join at >80 deg (worst {worstAngle:F0} deg at ({tx0:F0},{tz0:F0}))"));
        }
        if (lowSpringCount > 0)
        {
            list.Add(("creek-spring-low", $"{lowSpringCount} creek spring(s) on flat ground (< 28 m relief within 1.5 km; worst {worstRelief:F0} m at ({lsx:F0},{lsz:F0}))"));
        }
        if (shallowCount > 0)
        {
            list.Add(("creek-shallow", $"{shallowCount} creek(s) too shallow/narrow for blue water (p25 depth {worstDepth:F2} m, min half-width {worstW:F1} m near ({shx:F0},{shz:F0}))"));
        }
        if (orphanLakeCount > 0)
        {
            list.Add(("creek-lake-orphan", $"{orphanLakeCount} lake outflow(s) detached/drained their source lake (only {worstLakeHa:F1} ha connected lake at ({olx:F0},{olz:F0}))"));
        }
    }

    private static void DetectWaterBodies(GenResult res, float sea, int n, float cell,
        Dictionary<string, double> metrics, List<(string, string)> list)
    {
        // --- water bodies: ponds (small closed water not sea/river), stray flooding, dry pits below sea
        {
            var seen = new bool[n * n];
            // Cells within 200 m of the river line, marked once (testing every lake cell against the line was slow).
            var nearRiver = new bool[n * n];
            if (res.m_RiverLineX != null)
            {
                float[] lx = res.m_RiverLineX, lz = res.m_RiverLineZ;
                for (int k = 0; k + 1 < lx.Length; k++)
                {
                    int x0 = Math.Max(0, (int)((Math.Min(lx[k], lx[k + 1]) - 200f + kHalf) / cell));
                    int x1 = Math.Min(n - 1, (int)((Math.Max(lx[k], lx[k + 1]) + 200f + kHalf) / cell));
                    int z0 = Math.Max(0, (int)((Math.Min(lz[k], lz[k + 1]) - 200f + kHalf) / cell));
                    int z1 = Math.Min(n - 1, (int)((Math.Max(lz[k], lz[k + 1]) + 200f + kHalf) / cell));
                    for (int zz = z0; zz <= z1; zz++)
                    {
                        for (int xx = x0; xx <= x1; xx++)
                        {
                            if (!nearRiver[zz * n + xx]
                                && SegDist(-kHalf + (xx + 0.5f) * cell, -kHalf + (zz + 0.5f) * cell, lx[k], lz[k], lx[k + 1], lz[k + 1]) < 200f)
                            {
                                nearRiver[zz * n + xx] = true;
                            }
                        }
                    }
                }
            }
            if (res.m_CreekInfos != null)
            {
                foreach (CreekInfo ck in res.m_CreekInfos)
                {
                    if (ck.m_X == null || ck.m_X.Length < 2) continue;
                    for (int k = 0; k + 1 < ck.m_X.Length; k++)
                    {
                        int x0 = Math.Max(0, (int)((Math.Min(ck.m_X[k], ck.m_X[k + 1]) - 90f + kHalf) / cell));
                        int x1 = Math.Min(n - 1, (int)((Math.Max(ck.m_X[k], ck.m_X[k + 1]) + 90f + kHalf) / cell));
                        int z0 = Math.Max(0, (int)((Math.Min(ck.m_Z[k], ck.m_Z[k + 1]) - 90f + kHalf) / cell));
                        int z1 = Math.Min(n - 1, (int)((Math.Max(ck.m_Z[k], ck.m_Z[k + 1]) + 90f + kHalf) / cell));
                        for (int zz = z0; zz <= z1; zz++)
                        {
                            for (int xx = x0; xx <= x1; xx++)
                            {
                                if (!nearRiver[zz * n + xx]
                                    && SegDist(-kHalf + (xx + 0.5f) * cell, -kHalf + (zz + 0.5f) * cell, ck.m_X[k], ck.m_Z[k], ck.m_X[k + 1], ck.m_Z[k + 1]) < 90f)
                                {
                                    nearRiver[zz * n + xx] = true;
                                }
                            }
                        }
                    }
                }
            }
            int ponds = 0;
            float px0 = 0f, pz0 = 0f;
            string pondInfo = "";
            var queue = new Queue<int>();
            for (int i = 0; i < n * n; i++)
            {
                if (seen[i])
                {
                    continue;
                }
                float x = -kHalf + (i % n + 0.5f) * cell, z = -kHalf + (i / n + 0.5f) * cell;
                float g = Program.SamplePublic(res, x, z);
                float sfc = res.m_WaterSurface[i];
                // Planned water above sea level (a lake's or the river's cells, shallow rim included).
                if (!(sfc > -1e6f) || Math.Abs(sfc - sea) < 0.05f)
                {
                    continue;
                }
                // A component of water above sea level: river or lake.
                int size = 0;
                bool river = false;
                seen[i] = true;
                queue.Enqueue(i);
                while (queue.Count > 0)
                {
                    int c = queue.Dequeue();
                    size++;
                    river |= nearRiver[c];
                    int qx = c % n, qz = c / n;
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int ax = qx + dx, az = qz + dz;
                            if (ax < 0 || az < 0 || ax >= n || az >= n)
                            {
                                continue;
                            }
                            int nb = az * n + ax;
                            if (!seen[nb] && res.m_WaterSurface[nb] > -1e6f && Math.Abs(res.m_WaterSurface[nb] - sea) >= 0.05f)
                            {
                                seen[nb] = true;
                                queue.Enqueue(nb);
                            }
                        }
                    }
                }
                if (!river && size * cell * cell < 40000f && size >= 3)
                {
                    if (ponds == 0) { px0 = x; pz0 = z; pondInfo = $"{size} cells, surface {sfc - sea:F1} m above sea, ground {g - sea:F1}"; }
                    ponds++;
                }
            }
            if (metrics != null) { metrics["pond_n"] = ponds; }
            if (ponds > 0)
            {
                list.Add(("pond", $"{ponds} water bodies under 0.04 km2, first at ({px0:F0},{pz0:F0}): {pondInfo}"));
            }

            // Dead-end river-bank water stubs: small (< 8.5 ha) off-channel river-connected water pockets protruding
            // >= 165 m perpendicular from the main river bank on flat ground (like an orphan RiverBowl trench).
            if (res.m_RiverLineX != null && res.m_RiverLineHalfWidth != null && res.m_RiverLineX.Length >= 2)
            {
                var onMainRiver = new bool[n * n];
                var onCreek = new bool[n * n];
                float[] rlx = res.m_RiverLineX, rlz = res.m_RiverLineZ, rlw = res.m_RiverLineHalfWidth;
                for (int k = 0; k + 1 < rlx.Length; k++)
                {
                    float pad = Math.Max(rlw[k], rlw[k + 1]) + 28f;
                    int x0 = Math.Max(0, (int)((Math.Min(rlx[k], rlx[k + 1]) - pad + kHalf) / cell));
                    int x1 = Math.Min(n - 1, (int)((Math.Max(rlx[k], rlx[k + 1]) + pad + kHalf) / cell));
                    int z0 = Math.Max(0, (int)((Math.Min(rlz[k], rlz[k + 1]) - pad + kHalf) / cell));
                    int z1 = Math.Min(n - 1, (int)((Math.Max(rlz[k], rlz[k + 1]) + pad + kHalf) / cell));
                    for (int zz = z0; zz <= z1; zz++)
                    {
                        for (int xx = x0; xx <= x1; xx++)
                        {
                            if (!onMainRiver[zz * n + xx]
                                && SegDist(-kHalf + (xx + 0.5f) * cell, -kHalf + (zz + 0.5f) * cell, rlx[k], rlz[k], rlx[k + 1], rlz[k + 1]) <= pad)
                            {
                                onMainRiver[zz * n + xx] = true;
                            }
                        }
                    }
                }
                if (res.m_CreekInfos != null)
                {
                    foreach (CreekInfo ck in res.m_CreekInfos)
                    {
                        if (ck.m_X == null || ck.m_W == null || ck.m_X.Length < 2) continue;
                        for (int k = 0; k + 1 < ck.m_X.Length; k++)
                        {
                            float pad = Math.Max(ck.m_W[k], ck.m_W[k + 1]) + 24f;
                            int x0 = Math.Max(0, (int)((Math.Min(ck.m_X[k], ck.m_X[k + 1]) - pad + kHalf) / cell));
                            int x1 = Math.Min(n - 1, (int)((Math.Max(ck.m_X[k], ck.m_X[k + 1]) + pad + kHalf) / cell));
                            int z0 = Math.Max(0, (int)((Math.Min(ck.m_Z[k], ck.m_Z[k + 1]) - pad + kHalf) / cell));
                            int z1 = Math.Min(n - 1, (int)((Math.Max(ck.m_Z[k], ck.m_Z[k + 1]) + pad + kHalf) / cell));
                            for (int zz = z0; zz <= z1; zz++)
                            {
                                for (int xx = x0; xx <= x1; xx++)
                                {
                                    if (!onCreek[zz * n + xx]
                                        && SegDist(-kHalf + (xx + 0.5f) * cell, -kHalf + (zz + 0.5f) * cell, ck.m_X[k], ck.m_Z[k], ck.m_X[k + 1], ck.m_Z[k + 1]) <= pad)
                                    {
                                        onCreek[zz * n + xx] = true;
                                    }
                                }
                            }
                        }
                    }
                }
                var stubSeen = new bool[n * n];
                int stubs = 0;
                float stubX = 0f, stubZ = 0f, worstStubReach = 0f, worstStubHa = 0f;
                var compCells = new List<int>(256);
                for (int i = 0; i < n * n; i++)
                {
                    if (stubSeen[i] || onMainRiver[i]) continue;
                    float sfc = res.m_WaterSurface[i];
                    if (!(sfc > -1e6f) || Math.Abs(sfc - sea) < 0.05f) continue;
                    compCells.Clear();
                    bool touchesMainRiver = false;
                    bool touchesCreek = onCreek[i];
                    stubSeen[i] = true;
                    queue.Enqueue(i);
                    while (queue.Count > 0)
                    {
                        int c = queue.Dequeue();
                        compCells.Add(c);
                        if (onCreek[c]) touchesCreek = true;
                        int qx = c % n, qz = c / n;
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int ax = qx + dx, az = qz + dz;
                                if (ax < 0 || az < 0 || ax >= n || az >= n) continue;
                                int nb = az * n + ax;
                                if (onMainRiver[nb] && res.m_WaterSurface[nb] > -1e6f && Math.Abs(res.m_WaterSurface[nb] - sfc) <= 2.0f)
                                {
                                    touchesMainRiver = true;
                                    continue;
                                }
                                if (!stubSeen[nb] && !onMainRiver[nb] && res.m_WaterSurface[nb] > -1e6f && Math.Abs(res.m_WaterSurface[nb] - sea) >= 0.05f)
                                {
                                    stubSeen[nb] = true;
                                    queue.Enqueue(nb);
                                }
                            }
                        }
                    }
                    float areaM2 = compCells.Count * cell * cell;
                    if (!touchesMainRiver || touchesCreek || areaM2 < 6000f || areaM2 >= 85_000f) continue;
                    float maxDist = 0f, tipX = 0f, tipZ = 0f;
                    bool nearPlannedEnd = false;
                    foreach (int c in compCells)
                    {
                        float wx = -kHalf + (c % n + 0.5f) * cell, wz = -kHalf + (c / n + 0.5f) * cell;
                        if (res.m_RiverLakeHead && D(wx, wz, rlx[0], rlz[0]) < 700f
                            || res.m_RiverIntoLake && D(wx, wz, rlx[rlx.Length - 1], rlz[rlz.Length - 1]) < 800f)
                        {
                            nearPlannedEnd = true;
                            break;
                        }
                        float minD = float.MaxValue;
                        for (int k = 0; k + 1 < rlx.Length; k++)
                        {
                            float d = SegDist(wx, wz, rlx[k], rlz[k], rlx[k + 1], rlz[k + 1]) - Math.Max(rlw[k], rlw[k + 1]);
                            if (d < minD) minD = d;
                        }
                        if (minD > maxDist)
                        {
                            maxDist = minD;
                            tipX = wx;
                            tipZ = wz;
                        }
                    }
                    if (!nearPlannedEnd && maxDist >= 165f)
                    {
                        stubs++;
                        if (maxDist > worstStubReach)
                        {
                            worstStubReach = maxDist;
                            worstStubHa = areaM2 / 1e4f;
                            stubX = tipX;
                            stubZ = tipZ;
                        }
                    }
                }
                if (stubs > 0)
                {
                    list.Add(("river-bank-stub", $"{stubs} dead-end river-bank water stub(s) (< 8.5 ha; worst {worstStubReach:F0} m out, {worstStubHa:F1} ha at ({stubX:F0},{stubZ:F0}))"));
                }
            }

            // (Not the river's own shore: its water's edge lies up the bank slope.)
            int stray = Program.SpillCellsPublic(res, (x, z) => OnRiverBank(res, x, z));
            if (stray > 300)
            {
                list.Add(("stray-water", $"{stray} cells a source would flood outside the plan"));
            }

            int pits = 0;
            float pitX = 0f, pitZ = 0f, pitLow = float.MaxValue;
            for (int i = 0; i < n * n; i++)
            {
                float x = -kHalf + (i % n + 0.5f) * cell, z = -kHalf + (i / n + 0.5f) * cell;
                float g = Program.SamplePublic(res, x, z);
                if (g < sea - 0.5f && res.m_WaterSurface[i] < g && !OnRiverBank(res, x, z) && !BesideSea(res, i % n, i / n, n, sea))
                {
                    pits++;
                    if (g < pitLow) { pitLow = g; pitX = x; pitZ = z; }
                }
            }
            if (metrics != null) { metrics["pit_n"] = pits; metrics["pit_depth"] = pits > 0 ? sea - pitLow : 0f; }
            if (pits > 30)
            {
                list.Add(("dry-below-sea", $"{pits} dry cells below sea level (the sea may flood them), lowest {pitLow - sea:F1} m at ({pitX:F0},{pitZ:F0})"));
            }
        }
    }

    /// <summary>
    /// A river that should come out of / end in a lake: adds finding <paramref name="kind"/> when planned water 1 m or more over the
    /// ground (off the river's channel) covers under <paramref name="minArea"/> m2 within <paramref name="radius"/> m of (x, z).
    /// </summary>
    private static void CheckLakeNear(List<(string, string)> list, GenResult res, float x, float z, float radius, float minArea, string kind, string lead)
    {
        int hn = res.m_HydroResolution;
        float hcell = 2f * kHalf / hn;
        int lakeCells = 0;
        for (float dz = -radius; dz <= radius; dz += hcell)
        {
            for (float dx = -radius; dx <= radius; dx += hcell)
            {
                float qx = x + dx, qz = z + dz;
                if (dx * dx + dz * dz > radius * radius || Math.Abs(qx) >= kHalf || Math.Abs(qz) >= kHalf || OnRiverBank(res, qx, qz))
                {
                    continue;
                }
                int ci = Math.Clamp((int)((qz + kHalf) / hcell), 0, hn - 1) * hn + Math.Clamp((int)((qx + kHalf) / hcell), 0, hn - 1);
                if (res.m_WaterSurface[ci] > Program.SamplePublic(res, qx, qz) + 1f)
                {
                    lakeCells++;
                }
            }
        }
        if (lakeCells * hcell * hcell < minArea)
        {
            list.Add((kind, $"{lead}, but only {lakeCells * hcell * hcell / 1e4f:F1} ha of lake lies within {radius:F0} m"));
        }
    }

    private static void DetectSpikes(GenResult res, Dictionary<string, double> metrics, List<(string, string)> list)
    {
        // --- terrain spikes: single 3.5 m cells far off their neighbours
        {
            int r = res.m_Resolution;
            int spikes = 0;
            float spX = 0f, spZ = 0f, spOff = 0f;
            // Every pixel: a spike moves its neighbours' offsets by only a quarter of its height, so skipping pixels hides it.
            for (int z = 1; z < r - 1; z++)
            {
                for (int x = 1; x < r - 1; x++)
                {
                    int i = z * r + x;
                    float avg = 0.25f * (res.m_Heights[i - 1] + res.m_Heights[i + 1] + res.m_Heights[i - r] + res.m_Heights[i + r]);
                    float off = res.m_Heights[i] - avg;
                    if (Math.Abs(off) > kSpikeOff)
                    {
                        spikes++;
                        if (Math.Abs(off) > Math.Abs(spOff))
                        {
                            spOff = off;
                            spX = -kHalf + (x + 0.5f) * 2f * kHalf / r;
                            spZ = -kHalf + (z + 0.5f) * 2f * kHalf / r;
                        }
                    }
                }
            }
            if (metrics != null) { metrics["spike_n"] = spikes; metrics["spike_max"] = Math.Abs(spOff); }
            if (spikes > 0)
            {
                list.Add(("terrain-spike", $"{spikes} cells over {kSpikeOff:F0} m off their neighbours, worst {spOff:F1} m at ({spX:F0},{spZ:F0})"));
            }
        }
    }

    private static void DetectResources(GenResult res, List<(string, string)> list)
    {
        // --- resources
        foreach ((string name, float[] f) in new[] { ("fertile", res.m_Fertility), ("ore", res.m_Ore), ("oil", res.m_Oil), ("groundwater", res.m_GroundWater) })
        {
            if (f == null || f.Sum() < 50f)
            {
                list.Add(("resource-missing", name));
            }
        }
    }

    /// <summary>Line prefixes tools/bigsweep_analyse.py reads out of the generator log (it matches on the stripped line).
    /// Keep in step with that script: a prefix missing here silently empties a column of its report.</summary>
    private static readonly string[] kSummaryPrefixes =
    {
        "region ", "landstats:", "coast:", "erosion:", "geology:", "resources:", "hydrology:", "river course:", "river: flows",
        "river: no stream", "streams:", "tributaries: none fit", "starting tiles:", "style ", "creek head step:", "repairstats:", "hydrobase stats:", "perf hydrobase:",
        "railway: no second", "no railway:", "dropped ", "railway: cut out",
    };

    /// <summary>The lines of the full SWEEP_GENLOG output (generator log, land statistics, region) that the analyse script uses, in order.</summary>
    internal static List<string> SummaryLines(GenResult res, float sea)
    {
        var all = res.m_Log.Append(LandStats(res, sea)).Append($"region {res.m_Region}");
        var keep = new List<string>();
        foreach (string l in all)
        {
            string t = l.Trim();
            if (kSummaryPrefixes.Any(p => t.StartsWith(p, StringComparison.Ordinal))) { keep.Add(l); }
        }
        return keep;
    }

    /// <summary>
    /// One line of land statistics on a 256 grid over the playable map: dry land, of it flat (slope under 5 %),
    /// buildable (under 12 %) and steep (over 35 %), and the dry ground's 5th-95th percentile height above sea.
    /// </summary>
    private static string LandStats(GenResult res, float sea)
    {
        const int g = 256;
        float cell = 2f * kHalf / g;
        var h = new float[g * g];
        var wet = new bool[g * g];
        int hn = res.m_HydroResolution;
        for (int z = 0; z < g; z++)
        {
            for (int x = 0; x < g; x++)
            {
                float wx = -kHalf + (x + 0.5f) * cell, wz = -kHalf + (z + 0.5f) * cell;
                h[z * g + x] = Program.SamplePublic(res, wx, wz);
                int hx = Math.Clamp((int)((wx + kHalf) / (2f * kHalf) * hn), 0, hn - 1), hz = Math.Clamp((int)((wz + kHalf) / (2f * kHalf) * hn), 0, hn - 1);
                wet[z * g + x] = res.m_WaterSurface[hz * hn + hx] > h[z * g + x] + kWetPlanned;
            }
        }
        int dry = 0, flat = 0, build = 0, steep = 0;
        var heights = new List<float>();
        for (int z = 1; z < g - 1; z++)
        {
            for (int x = 1; x < g - 1; x++)
            {
                int i = z * g + x;
                if (wet[i]) continue;
                dry++;
                heights.Add(h[i] - sea);
                float sx = (h[i + 1] - h[i - 1]) / (2f * cell), sz = (h[i + g] - h[i - g]) / (2f * cell);
                float sl = MathF.Sqrt(sx * sx + sz * sz);
                if (sl < 0.05f) flat++;
                if (sl < 0.12f) build++;
                if (sl > 0.35f) steep++;
            }
        }
        heights.Sort();
        int all = (g - 2) * (g - 2);
        float p5 = heights.Count > 0 ? heights[heights.Count / 20] : 0f, p95 = heights.Count > 0 ? heights[heights.Count * 19 / 20] : 0f;
        return FormattableString.Invariant($"landstats: dry {100f * dry / all:F1}% flat {100f * flat / Math.Max(1, dry):F1}% buildable {100f * build / Math.Max(1, dry):F1}% steep {100f * steep / Math.Max(1, dry):F1}% height p5 {p5:F0} p95 {p95:F0}");
    }

    private static bool BesideSea(GenResult res, int cx, int cz, int n, float sea)
    {
        for (int dz = -2; dz <= 2; dz++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                int x = cx + dx, z = cz + dz;
                if (x >= 0 && z >= 0 && x < n && z < n && Math.Abs(res.m_WaterSurface[z * n + x] - sea) < 0.3f)
                {
                    return true;
                }
            }
        }
        return false;
    }

    // Thresholds (measured on regress 12 + quick 70, see NOTES.md): the head lake must be at least half wet; its planned
    // level may be at most 0.05 m under and 1 m over the river's water at its head.
    private const float kHeadLakeMinWet = 0.5f;
    private const float kHeadLakeBelow = -0.05f, kHeadLakeAbove = 1f;
    // A pixel class (x mod P or z mod P, P = 4 and 16) whose mean |second difference| is this much above the mean of
    // the other classes. The generator's own terrain shows up to ~14% on classes 1 and 2 of 4 (the inner pixels of each 4-pixel cell), so 20% is the line.
    private const float kCreaseRatio = 1.20f;

    /// <summary>Head lake cells planned, and how many are wet (water over the ground by 0.3 m) in the final plan.</summary>
    internal static (int cells, int wet) HeadLakeWet(GenResult res)
    {
        int hn = res.m_HydroResolution;
        float hcell = 2f * kHalf / hn;
        int cells = 0, wet = 0;
        for (int i = 0; i + 1 < res.m_HeadLakeCells.Length; i += 2)
        {
            float x = res.m_HeadLakeCells[i], z = res.m_HeadLakeCells[i + 1];
            if (Math.Abs(x) >= kHalf || Math.Abs(z) >= kHalf)
            {
                continue;
            }
            cells++;
            int ci = Math.Clamp((int)((z + kHalf) / hcell), 0, hn - 1) * hn + Math.Clamp((int)((x + kHalf) / hcell), 0, hn - 1);
            if (res.m_WaterSurface[ci] > Program.SamplePublic(res, x, z) + kWetPlanned)
            {
                wet++;
            }
        }
        return (cells, wet);
    }

    /// <summary>
    /// Mean |h[i-1] - 2h[i] + h[i+1]| along x and along z, per pixel class (index mod 4, mod 16: the 56 m layer-cache
    /// grid at 3.5 m pixels). Null if every class is within kCreaseRatio of the mean of the others, else a description.
    /// </summary>
    internal static string GridCrease(float[] h, int r, double[] ratios = null)
    {
        var sum = new double[2, 16];
        var cnt = new long[2, 16];
        Parallel.For(0, 2, axis =>
        {
            int s1 = axis == 0 ? 1 : r;
            for (int a = 2; a < r - 2; a++)
            {
                for (int b = 2; b < r - 2; b++)
                {
                    int x = axis == 0 ? b : a, z = axis == 0 ? a : b;
                    int i = z * r + x;
                    float d = h[i - s1] - 2f * h[i] + h[i + s1];
                    int c = (axis == 0 ? x : z) & 15;
                    sum[axis, c] += Math.Abs(d);
                    cnt[axis, c]++;
                }
            }
        });
        string worst = null;
        float worstRatio = 0f;
        for (int axis = 0; axis < 2; axis++)
        {
            foreach (int period in new[] { 4, 16 })
            {
                var cs = new double[period];
                var cc = new long[period];
                for (int c = 0; c < 16; c++)
                {
                    cs[c % period] += sum[axis, c];
                    cc[c % period] += cnt[axis, c];
                }
                double all = 0, allN = 0;
                for (int c = 0; c < period; c++) { all += cs[c]; allN += cc[c]; }
                for (int c = 0; c < period; c++)
                {
                    double others = (all - cs[c]) / (allN - cc[c]);
                    float ratio = others > 1e-9 ? (float)(cs[c] / cc[c] / others) : 1f;
                    if (ratios != null && ratio > ratios[period == 4 ? 0 : 1])
                    {
                        ratios[period == 4 ? 0 : 1] = ratio;
                    }
                    if (ratio > worstRatio)
                    {
                        worstRatio = ratio;
                        worst = $"|d2h| of pixels with {(axis == 0 ? "x" : "z")} mod {period} = {c} is {100f * (ratio - 1f):F0}% above the other classes";
                    }
                }
            }
        }
        return worstRatio > kCreaseRatio ? worst : null;
    }

    private static bool OnRiverBank(GenResult res, float x, float z)
    {
        if (res.m_RiverLineX != null)
        {
            for (int k = 0; k + 1 < res.m_RiverLineX.Length; k++)
            {
                float ax = res.m_RiverLineX[k], az = res.m_RiverLineZ[k];
                float bx = res.m_RiverLineX[k + 1] - ax, bz = res.m_RiverLineZ[k + 1] - az;
                float t = Math.Clamp(((x - ax) * bx + (z - az) * bz) / Math.Max(1e-3f, bx * bx + bz * bz), 0f, 1f);
                float w = res.m_RiverLineHalfWidth[k] + (res.m_RiverLineHalfWidth[k + 1] - res.m_RiverLineHalfWidth[k]) * t;
                if (D(x, z, ax + bx * t, az + bz * t) < w + 15f)
                {
                    return true;
                }
            }
        }
        if (res.m_CreekInfos != null)
        {
            foreach (CreekInfo ck in res.m_CreekInfos)
            {
                if (ck.m_X == null || ck.m_W == null || ck.m_X.Length < 2) continue;
                for (int k = 0; k + 1 < ck.m_X.Length; k++)
                {
                    float ax = ck.m_X[k], az = ck.m_Z[k];
                    float bx = ck.m_X[k + 1] - ax, bz = ck.m_Z[k + 1] - az;
                    float t = Math.Clamp(((x - ax) * bx + (z - az) * bz) / Math.Max(1e-3f, bx * bx + bz * bz), 0f, 1f);
                    float w = ck.m_W[k] + (ck.m_W[k + 1] - ck.m_W[k]) * t;
                    if (D(x, z, ax + bx * t, az + bz * t) < w + 15f)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static float D(float x0, float z0, float x1, float z1) => Program.Dist2D(x0, z0, x1, z1);

    private static float SegDist(float px, float pz, float ax, float az, float bx, float bz)
    {
        float dx = bx - ax, dz = bz - az;
        float l2 = dx * dx + dz * dz;
        float t = l2 > 1e-4f ? Math.Clamp(((px - ax) * dx + (pz - az) * dz) / l2, 0f, 1f) : 0f;
        return D(px, pz, ax + dx * t, az + dz * t);
    }

    private static bool Cross(float ax, float az, float bx, float bz, float cx, float cz, float dx, float dz) =>
        Program.SegmentsCross(ax, az, bx, bz, cx, cz, dx, dz);


    private static float Circumradius(float ax, float az, float bx, float bz, float cx, float cz)
    {
        float a = D(bx, bz, cx, cz), b = D(ax, az, cx, cz), c = D(ax, az, bx, bz);
        float area2 = Math.Abs((bx - ax) * (cz - az) - (bz - az) * (cx - ax));
        return area2 < 1e-3f ? float.MaxValue : a * b * c / (2f * area2);
    }
}
