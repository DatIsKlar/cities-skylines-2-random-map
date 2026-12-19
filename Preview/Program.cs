using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using RandomMap.Generation;

// Usage: Preview <outDir> [style|all] [seed ...] [--constraints file.tsv]
// Renders the playable map (shaded relief, water, start area, constraints, lake sources), the world map and the
// four resource fields side by side.
internal static partial class Program
{
    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine("error: " + e.Message);
            return 2;
        }
    }

    /// <summary>A map from the arguments at i: either one Style:seed[:mix] spec or Style and seed as two arguments (the old form).</summary>
    private static MapSpec SpecAt(string[] a, int i, out int used)
    {
        if (a[i].Contains(':'))
        {
            used = 1;
            return MapSpec.Parse(a[i]);
        }
        used = 2;
        if (i + 1 >= a.Length) throw new ArgumentException($"expected a seed after '{a[i]}' (or a Style:seed[:mix] spec)");
        return MapSpec.Create(a[i], a[i + 1]);
    }

    static partial void TryRunYardstickCommand(string cmd, string[] args, ref int? exitCode);

    private static int Run(string[] args)
    {
        TerrainGenerator.DebugRiver = Environment.GetEnvironmentVariable("DEBUG_RIVER") == "1";
        TerrainGenerator.Calibrate = Environment.GetEnvironmentVariable("PERF") == "1";
        if (args.Length < 1)
        {
            Console.Error.WriteLine("usage: Preview <outDir> [style|all] [seed ...] [--constraints file.tsv]");
            return 1;
        }
        if (Environment.GetEnvironmentVariable("LIVE_LOG") == "1")
        {
            TerrainGenerator.LiveLog = line => Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {line}");
        }
        switch (args[0])
        {
            case "replay":           return CmdReplay(args);
            case "dump":             return CmdDump(args);
            case "yardstick":        return RealismMetrics.RunCli(args.Skip(1).ToArray());
            case "yardstick-detect":
            case "yardstick-render":
            case "yardstick-discover":
            case "yardstick-crop":
            case "yardstick-routes":
            {
                int? yrc = null;
                TryRunYardstickCommand(args[0], args.Skip(1).ToArray(), ref yrc);
                if (yrc.HasValue) return yrc.Value;
                Console.Error.WriteLine($"error: '{args[0]}' is not available in this build");
                return 2;
            }
            case "riverdiag":        return CmdRiverDiag(args);
            case "riverhead":        return CmdRiverHead(args);
            case "probe":            return CmdProbe(args);
            case "slopes":           return CmdSlopes(args);
            case "resources":        return CmdResources(args);
            case "channels":         return CmdChannels(args);
            case "flags":
                foreach (string line in Flags.Lines()) Console.WriteLine(line);
                return 0;
            case "noisetest":        return NoiseTest.Run();
            case "floodbench":       return FloodBench.Run(args);
            case "routebench":       return RouteBench.Run(args);
            case "noisebench":       return NoiseTest.Bench();
            case "selftest":         return SelfTest.Run();
            case "sweep":            return Sweep.Run(args);
            default:                 return CmdRender(args);
        }
    }

    private static int CmdReplay(string[] args)
    {
        // replay <Style:seed[:mix with base=Name]>: builds the spec's request (the game's when base= is given), prints every
        // request field, the hashes and the generator's 'gen:' log, to diff against RandomMap.log of an in-game run.
        MapSpec rspec0 = SpecAt(args, 1, out _);
        GenRequest rq = rspec0.BuildRequest(new MapSpecOptions { Own = true, FlatWorld = false, GameFaithful = true });
        // REPLAY_SET="m_TreeTarget=112499,m_WorldResolution=0": override request fields (debugging the gap to the game).
        foreach (string kvs in (Environment.GetEnvironmentVariable("REPLAY_SET") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] kv2 = kvs.Split('=');
            var fi = typeof(GenRequest).GetField(kv2[0]);
            fi.SetValue(rq, Convert.ChangeType(kv2[1], fi.FieldType, CultureInfo.InvariantCulture));
        }
        foreach (var fld in typeof(GenRequest).GetFields())
        {
            object v = fld.GetValue(rq);
            string txt = v is System.Collections.ICollection coll ? "count " + coll.Count : v is IFormattable fm ? fm.ToString(null, CultureInfo.InvariantCulture) : v?.ToString();
            Console.WriteLine($"req {fld.Name} = {txt}");
        }
        GenResult rr = TerrainGenerator.Generate(rq);
        foreach (string line in rr.m_Log) Console.WriteLine("  gen: " + line);
        string hdump = Environment.GetEnvironmentVariable("REPLAY_HEIGHTS");
        if (!string.IsNullOrEmpty(hdump))
        {
            // REPLAY_HEIGHTS=file: playable heights as float32, row-major, z rows (for hdiff.py / water.tsv comparison)
            var hb = new byte[rr.m_Heights.Length * 4];
            Buffer.BlockCopy(rr.m_Heights, 0, hb, 0, hb.Length);
            File.WriteAllBytes(hdump, hb);
        }
        Console.WriteLine(rspec0.HashLine(rr));
        return 0;
    }

    private static int CmdDump(string[] args)
    {
        // dump <prefix> <style> <seed>: like a render with --own; writes <prefix>.h (playable heights, float32), .w
        // (world map), .water (planned water) and .log, to compare two code versions height by height.
        // MIX="..." as for renders.
        // Differs from the sweep on purpose: world map kept (FlatWorld false, .w is written) and TreeTarget 200000.
        MapSpec dspec = SpecAt(args, 2, out _);
        GenRequest q = dspec.BuildRequest(new MapSpecOptions { FlatWorld = false, TreeTarget = 200000 });
        var dsw = Stopwatch.StartNew();
        GenResult r = TerrainGenerator.Generate(q);
        long ms = dsw.ElapsedMilliseconds;
        Console.WriteLine(dspec.HashLine(r));
        void W(string path, float[] a) { var b = new byte[a.Length * 4]; Buffer.BlockCopy(a, 0, b, 0, b.Length); File.WriteAllBytes(path, b); }
        W(args[1] + ".h", r.m_Heights);
        if (r.m_WorldHeights != null) W(args[1] + ".w", r.m_WorldHeights);
        W(args[1] + ".water", r.m_WaterSurface);
        File.WriteAllLines(args[1] + ".log", new[] { $"generate {ms} ms",
            $"res {r.m_Resolution} world {r.m_WorldResolution} hydro {r.m_HydroResolution} sea {q.m_SeaLevel}",
            $"lakes {r.m_Lakes.Count} land {r.m_LandFraction} recipe {r.m_Recipe}" }.Concat(r.m_Log));
        Console.WriteLine($"{dspec}: {ms} ms");
        return 0;
    }

    private static int CmdRiverDiag(string[] args)
    {
        // riverdiag <outPrefix> <style> <seed> [constraints.tsv]: <prefix>.csv (river line: along, x, z, in map,
        // land, water, final ground, lower bank 30-150 m out, half-width), <prefix>.trace.csv (traced grid course)
        // and <prefix>.heights (512 x 512 float32). MIX="..." as for renders.
        var cid = CultureInfo.InvariantCulture;
        // Same request as the sweep builds (MapSpecOptions.Sweep); an optional constraints file only supplies start areas.
        MapSpec dspec = SpecAt(args, 2, out int dused);
        GenRequest dreq = dspec.BuildRequest(MapSpecOptions.Sweep(args.Length > 2 + dused ? args[2 + dused] : null));
        GenResult dres = TerrainGenerator.Generate(dreq);
        Console.WriteLine(dspec.HashLine(dres));
        float dsea = dreq.m_SeaLevel;
        using (var w = new StreamWriter(args[1] + ".csv"))
        {
            w.WriteLine("along,x,z,inmap,land,water,final,banklow,halfwidth");
            if (dres.m_RiverLineX != null)
            {
                float al = 0f;
                int m = dres.m_RiverLineX.Length;
                for (int i = 0; i < m; i++)
                {
                    float x = dres.m_RiverLineX[i], z = dres.m_RiverLineZ[i];
                    if (i > 0) al += (float)Math.Sqrt((x - dres.m_RiverLineX[i - 1]) * (x - dres.m_RiverLineX[i - 1]) + (z - dres.m_RiverLineZ[i - 1]) * (z - dres.m_RiverLineZ[i - 1]));
                    bool inmap = Math.Abs(x) < kPlayableHalf && Math.Abs(z) < kPlayableHalf;
                    float fin = inmap ? Sample(dres, x, z) - dsea : float.NaN, bank = float.NaN;
                    if (inmap && i > 0 && i + 1 < m)
                    {
                        float tx = dres.m_RiverLineX[i + 1] - dres.m_RiverLineX[i - 1], tz = dres.m_RiverLineZ[i + 1] - dres.m_RiverLineZ[i - 1];
                        float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                        float hw = dres.m_RiverLineHalfWidth[i];
                        bank = float.MaxValue;
                        foreach (float side in new[] { -1f, 1f })
                        {
                            float top = float.MinValue;
                            for (float off = 30f; off <= 150f; off += 30f)
                            {
                                float qx = Math.Clamp(x - tz / tl * (hw + off) * side, -kClampInset, kClampInset), qz = Math.Clamp(z + tx / tl * (hw + off) * side, -kClampInset, kClampInset);
                                top = Math.Max(top, Sample(dres, qx, qz) - dsea);
                            }
                            bank = Math.Min(bank, top);
                        }
                    }
                    float land = dres.m_RiverLineLand != null && i < dres.m_RiverLineLand.Length ? dres.m_RiverLineLand[i] : float.NaN;
                    w.WriteLine(string.Join(",", new[] { al, x, z, inmap ? 1f : 0f, land, dres.m_RiverLineSurface[i], fin, bank, dres.m_RiverLineHalfWidth[i] }.Select(v => v.ToString("F2", cid))));
                }
            }
        }
        using (var w = new StreamWriter(args[1] + ".trace.csv"))
        {
            w.WriteLine("x,z,h");
            if (dres.m_RiverTrace != null)
            {
                for (int k = 0; k + 2 < dres.m_RiverTrace.Length; k += 3)
                {
                    w.WriteLine($"{dres.m_RiverTrace[k].ToString("F1", cid)},{dres.m_RiverTrace[k + 1].ToString("F1", cid)},{dres.m_RiverTrace[k + 2].ToString("F1", cid)}");
                }
            }
        }
        using (var fs = new FileStream(args[1] + ".heights", FileMode.Create))
        using (var bw = new BinaryWriter(fs))
        {
            for (int zi = 0; zi < 512; zi++)
            {
                for (int xi = 0; xi < 512; xi++)
                {
                    bw.Write(Sample(dres, -kPlayableHalf + (xi + 0.5f) * 28f, -kPlayableHalf + (zi + 0.5f) * 28f) - dsea);
                }
            }
        }
        // A full-res window round the spring (or the river's first point on the map): <prefix>.crop, 600 x 600
        // float32; centre and spacing in <prefix>.crop.txt.
        if (dres.m_RiverLineX != null && dres.m_RiverLineX.Length > 0)
        {
            int k0 = 0;
            while (k0 < dres.m_RiverLineX.Length - 1 && (Math.Abs(dres.m_RiverLineX[k0]) > 7000f || Math.Abs(dres.m_RiverLineZ[k0]) > 7000f)) k0++;
            float cx = dres.m_RiverLineX[k0], cz = dres.m_RiverLineZ[k0];
            string[] env = (Environment.GetEnvironmentVariable("CROP") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (env.Length == 2) { cx = float.Parse(env[0], cid); cz = float.Parse(env[1], cid); }
            float step = kPlayableSize / dres.m_Resolution;
            using (var fs = new FileStream(args[1] + ".crop", FileMode.Create))
            using (var bw = new BinaryWriter(fs))
            {
                for (int zi = 0; zi < 600; zi++)
                    for (int xi = 0; xi < 600; xi++)
                        bw.Write(Sample(dres, cx + (xi - 300 + 0.5f) * step, cz + (zi - 300 + 0.5f) * step) - dsea);
            }
            File.WriteAllText(args[1] + ".crop.txt", $"{cx.ToString(cid)} {cz.ToString(cid)} {step.ToString(cid)}");
        }
        // LOG=all prints every generator line (default: those about the river).
        bool all = Environment.GetEnvironmentVariable("LOG") == "all";
        foreach (string line in dres.m_Log)
        {
            if (all || line.Contains("river")) Console.WriteLine(line);
        }
        return 0;
    }

    private static int CmdRiverHead(string[] args)
    {
        // riverhead <style> <seed> [points [every [constraints.tsv]]]: the river's points from its head: the line's
        // water, the ground, the planned water and the nearest water source. MIX="..." as for renders.
        var cih = CultureInfo.InvariantCulture;
        // riverhead <style> <seed> [points [every [constraints]]] or riverhead <Style:seed[:mix]> [points [every [constraints]]].
        MapSpec hspec = SpecAt(args, 1, out int hused);
        int hb = 1 + hused;
        GenRequest hreq = hspec.BuildRequest(MapSpecOptions.Sweep(args.Length > hb + 2 ? args[hb + 2] : null));
        GenResult hres = TerrainGenerator.Generate(hreq);
        Console.WriteLine(hspec.HashLine(hres));
        if (hres.m_RiverLineX == null)
        {
            Console.WriteLine("no river");
            return 0;
        }
        int hn = hres.m_HydroResolution;
        float hcell = kPlayableSize / hn;
        int points = args.Length > hb ? int.Parse(args[hb], cih) : 12;
        int every = args.Length > hb + 1 ? int.Parse(args[hb + 1], cih) : 1;
        for (int i = 0; i < Math.Min(points, hres.m_RiverLineX.Length); i += every)
        {
            float x = hres.m_RiverLineX[i], z = hres.m_RiverLineZ[i];
            int c = Math.Clamp((int)((z + kPlayableHalf) / hcell), 0, hn - 1) * hn + Math.Clamp((int)((x + kPlayableHalf) / hcell), 0, hn - 1);
            float g = Sample(hres, x, z) - hreq.m_SeaLevel;
            float w = hres.m_WaterSurface[c] > -1e6f ? hres.m_WaterSurface[c] - hreq.m_SeaLevel : float.NaN;
            float near = float.MaxValue;
            LakeSource ns = default;
            foreach (LakeSource src in hres.m_Lakes)
            {
                float d = (float)Math.Sqrt((src.m_X - x) * (src.m_X - x) + (src.m_Z - z) * (src.m_Z - z));
                if (d < near) { near = d; ns = src; }
            }
            Console.WriteLine($"  {i,3} ({x,6:F0},{z,6:F0}) line water {hres.m_RiverLineSurface[i],6:F1} half-width {hres.m_RiverLineHalfWidth[i],4:F0}" +
                              $"  ground {g,6:F1}  planned water {(float.IsNaN(w) ? "  none" : w.ToString("F1", cih)),6}" +
                              $"  nearest source {near,5:F0} m (level {ns.m_Level - hreq.m_SeaLevel:F1}, radius {ns.m_Radius:F0})");
        }
        foreach (string line in hres.m_Log)
        {
            if (line.Contains("river") || line.Contains("spring") || line.Contains("source") || line.Contains("creek head")) Console.WriteLine("   " + line);
        }
        return 0;
    }

    private static int CmdProbe(string[] args)
    {
        // probe <constraints.tsv> <style> <seed> <x> <z>: heights on a 1.6 km cross through (x, z), and the nets near it.
        var ci2 = CultureInfo.InvariantCulture;
        // probe <constraints.tsv|synthetic> <style> <seed> <x> <z> [--own] or probe <constraints|synthetic> <Style:seed[:mix]> <x> <z> [--own].
        // Without --own the vanilla constraints stay and the map is NOT the sweep's (hash differs); with --own it is.
        MapSpec pspec = SpecAt(args, 2, out int pused);
        bool pown = Array.IndexOf(args, "--own") >= 0;
        GenRequest preq = pspec.BuildRequest(new MapSpecOptions
        {
            Own = pown, FlatWorld = pown, TreeTarget = pown ? 0 : -1,
            ConstraintsFile = args[1] == "synthetic" ? null : args[1],
        });
        int pa = 2 + pused;
        float px = float.Parse(args[pa], ci2), pz = float.Parse(args[pa + 1], ci2);
        GenResult pres = TerrainGenerator.Generate(preq);
        Console.WriteLine(pspec.HashLine(pres) + (pown ? "" : " (no --own: vanilla constraints kept, not the sweep's map)"));
        Console.WriteLine($"sea {preq.m_SeaLevel:F1}");
        foreach (Constraint c in preq.m_Constraints)
        {
            float mx = 0.5f * (c.m_X0 + c.m_X1), mz = 0.5f * (c.m_Z0 + c.m_Z1);
            if (Math.Abs(mx - px) < 300f && Math.Abs(mz - pz) < 300f)
                Console.WriteLine($"  net {c.m_Kind,-8} ({mx:F0},{mz:F0}) y {0.5f * (c.m_Y0 + c.m_Y1) - preq.m_SeaLevel:F1} half-width {c.m_HalfWidth:F0} ground here {Sample(pres, mx, mz) - preq.m_SeaLevel:F1}");
        }
        if (pres.m_RiverLineX != null)
        {
            for (int ri = 0; ri < pres.m_RiverLineX.Length; ri++)
            {
                float rdx = pres.m_RiverLineX[ri] - px, rdz = pres.m_RiverLineZ[ri] - pz;
                if (rdx * rdx + rdz * rdz < 150f * 150f)
                    Console.WriteLine($"  river pt ({pres.m_RiverLineX[ri]:F0},{pres.m_RiverLineZ[ri]:F0}) half-width {pres.m_RiverLineHalfWidth[ri]:F0} surface {pres.m_RiverLineSurface[ri]:F1} above sea");
            }
        }
        for (int axis = 0; axis < 2; axis++)
        {
            Console.WriteLine(axis == 0 ? "west-east cross section:" : "south-north cross section:");
            float pstep = float.Parse(Environment.GetEnvironmentVariable("PROBE_STEP") ?? "50", ci2);
            float pspan = 16f * pstep;
            for (float d = -pspan; d <= pspan; d += pstep)
            {
                float x = axis == 0 ? px + d : px, z = axis == 0 ? pz : pz + d;
                float h = Sample(pres, x, z);
                Console.WriteLine($"  {d,6:F0} m  ground {h:F1}  ({h - preq.m_SeaLevel:F1} above sea)  {new string('#', Math.Max(0, (int)((h - preq.m_SeaLevel) / 2f)))}");
            }
        }
        return 0;
    }

    private static int CmdSlopes(string[] args)
    {
        // slopes <style> <seed...> [--own]: how steep the land is (slope over 14 m), how much is flat.
        var ci3 = CultureInfo.InvariantCulture;
        MapStyle st = Enum.Parse<MapStyle>(args[1], true);
        bool ownS = Array.IndexOf(args, "--own") >= 0;
        for (int a = 2; a < args.Length; a++)
        {
            if (!char.IsDigit(args[a][0])) continue;
            // Without --own the vanilla constraints stay (not the sweep's map); with --own it is the sweep's request.
            MapSpec sspec = MapSpec.Create(st.ToString(), args[a]);
            GenRequest sreq = sspec.BuildRequest(new MapSpecOptions { Own = ownS, TreeTarget = ownS ? 0 : -1 });
            GenResult sres = TerrainGenerator.Generate(sreq);
            Console.WriteLine(sspec.HashLine(sres) + (ownS ? "" : " (no --own: not the sweep's map)"));
            int n = sres.m_Resolution;
            float[] h = sres.m_Heights;
            long land = 0, flat = 0, s50 = 0, s100 = 0, s150 = 0, up150 = 0, up400 = 0;
            float top = float.MinValue;
            for (int z = 2; z < n - 2; z += 2)
                for (int x = 2; x < n - 2; x += 2)
                {
                    float c = h[z * n + x];
                    if (c < sreq.m_SeaLevel + 0.5f) continue;
                    land++;
                    float gx = (h[z * n + x + 2] - h[z * n + x - 2]) / 14f;
                    float gz = (h[(z + 2) * n + x] - h[(z - 2) * n + x]) / 14f;
                    float sl = (float)Math.Sqrt(gx * gx + gz * gz);
                    if (sl < 0.1f) flat++;
                    if (sl > 0.5f) s50++;
                    if (sl > 1.0f) s100++;
                    if (sl > 1.5f) s150++;
                    top = Math.Max(top, c - sreq.m_SeaLevel);
                    if (c - sreq.m_SeaLevel > 150f) up150++;
                    if (c - sreq.m_SeaLevel > 400f) up400++;
                }
            if (land == 0)
            {
                Console.WriteLine($"{st} {sreq.m_Seed} ({sres.m_Recipe}): no land");
                continue;
            }
            Console.WriteLine($"{st} {sreq.m_Seed} ({sres.m_Recipe}): flat (<10%) {100.0 * flat / land:F0}% | steeper than 50% {100.0 * s50 / land:F1}%, 100% {100.0 * s100 / land:F1}%, 150% {100.0 * s150 / land:F1}% | above 150 m {100.0 * up150 / land:F0}%, above 400 m {100.0 * up400 / land:F0}% | highest {top:F0} m");
        }
        return 0;
    }

    /// <summary>A seed argument; anything else is an argument error (exit 2), not an uncaught FormatException.</summary>
    private static int ParseSeedArg(string text)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed))
        {
            throw new ArgumentException($"bad seed '{text}'");
        }
        return seed;
    }

    private static int CmdResources(string[] args)
    {
        // resources <style> <seed...>: deposits at the richest base maps' amounts (oil 7.55e7, ore 6.73e7) and a
        // poor one; how much of the target the game's scaling reaches.
        if (args.Length < 2) throw new ArgumentException("usage: resources <style> <seed...>");
        MapStyle rst = Enum.Parse<MapStyle>(args[1], true);
        foreach (float cells in new[] { 7550f, 1400f })
        {
            for (int a = 2; a < args.Length; a++)
            {
                GenRequest rreq = SyntheticRequest();
                rreq.m_Style = rst;
                rreq.m_Seed = ParseSeedArg(args[a]);
                rreq.m_WorldResolution = 0;
                rreq.m_OwnConnections = true; rreq.m_ChooseStart = true; rreq.m_StartTileCount = Math.Max(1, rreq.m_StartAreas.Count); rreq.m_Constraints.Clear();
                rreq.m_OreCells = cells;
                rreq.m_OilCells = cells;
                rreq.m_FertileCells = cells;
                rreq.m_GroundWaterCells = cells;
                GenResult rres = TerrainGenerator.Generate(rreq);
                string line = $"{rst} {rreq.m_Seed} at {cells:F0} cells: ";
                foreach (var (name, field) in new[] { ("ore", rres.m_Ore), ("oil", rres.m_Oil), ("fertile", rres.m_Fertility), ("ground", rres.m_GroundWater) })
                {
                    double lo = 0, hi = 1e7, target = cells * 10000.0 * (name == "fertile" ? rres.m_FertilityScale : name == "ground" ? rres.m_GroundWaterScale : 1f);
                    for (int it = 0; it < 40; it++)
                    {
                        double k = 0.5 * (lo + hi), tot = 0;
                        foreach (float v in field) tot += Math.Min(10000.0, v * k);
                        if (tot < target) lo = k; else hi = k;
                    }
                    double got = 0; int full = 0, any = 0;
                    foreach (float v in field)
                    {
                        double c = Math.Min(10000.0, v * lo);
                        got += c;
                        if (c >= 9999) full++;
                        if (c > 1000) any++;
                    }
                    line += $"{name} {got / target:P0}, {any * 0.003136:F1} km2, {100.0 * full / Math.Max(1, any):F0}% full | ";
                }
                Console.WriteLine(line + (rres.m_Log.Find(l => l.StartsWith("resources:")) ?? ""));
            }
        }
        return 0;
    }

    private static int CmdChannels(string[] args)
    {
        // channels <seed...>: per archipelago, the narrowest gap from each island to the rest and its deepest
        // point.
        foreach (string sd in args.Skip(1))
        {
            GenRequest creq = SyntheticRequest();
            creq.m_Style = MapStyle.Archipelago;
            creq.m_Seed = ParseSeedArg(sd);
            creq.m_WorldResolution = 0;
            creq.m_OwnConnections = true; creq.m_ChooseStart = true; creq.m_StartTileCount = 9; creq.m_Constraints.Clear();
            GenResult cres = TerrainGenerator.Generate(creq);
            int n = cres.m_HydroResolution;
            float cell = kPlayableSize / n;
            // Label islands (dry cells above sea, 4-connected).
            var label = new int[n * n];
            int islands = 0;
            var sizes = new List<int> { 0 };
            for (int i = 0; i < n * n; i++)
            {
                float g0 = Sample(cres, -kPlayableHalf + (i % n + 0.5f) * cell, -kPlayableHalf + (i / n + 0.5f) * cell);
                if (label[i] != 0 || g0 < creq.m_SeaLevel || (cres.m_WaterSurface[i] > -1e6f && cres.m_WaterSurface[i] > g0)) continue;
                islands++;
                int size = 0;
                var q = new Queue<int>();
                q.Enqueue(i);
                label[i] = islands;
                while (q.Count > 0)
                {
                    int c = q.Dequeue();
                    int cx = c % n, cz = c / n;
                    size++;
                    for (int dir = 0; dir < 4; dir++)
                    {
                        int nx = cx + (dir == 0 ? -1 : dir == 1 ? 1 : 0);
                        int nz = cz + (dir == 2 ? -1 : dir == 3 ? 1 : 0);
                        if (nx < 0 || nx >= n || nz < 0 || nz >= n) continue;
                        int nb = nz * n + nx;
                        if (label[nb] != 0) continue;
                        float g = Sample(cres, -kPlayableHalf + (nx + 0.5f) * cell, -kPlayableHalf + (nz + 0.5f) * cell);
                        if (g < creq.m_SeaLevel || (cres.m_WaterSurface[nb] > -1e6f && cres.m_WaterSurface[nb] > g)) continue;
                        label[nb] = islands;
                        q.Enqueue(nb);
                    }
                }
                sizes.Add(size);
            }
            // Big islands only (>= 0.5 km2); for each, the shortest straight crossing to another big island.
            var big = new List<int>();
            for (int k = 1; k <= islands; k++) if (sizes[k] * cell * cell >= 500000f) big.Add(k);
            Console.WriteLine($"Archipelago {sd}: {big.Count} islands >= 0.5 km2 ({islands} pieces of land)");
            foreach (int a in big)
            {
                float best = float.MaxValue, bestDepth = 0f;
                // Every third cell only: a gap narrower than the sampling can be missed, so the widths are approximate.
                for (int i = 0; i < n * n; i += 3)
                {
                    if (label[i] != a) continue;
                    int ix = i % n, iz = i / n;
                    for (int dir = 0; dir < 16; dir++)
                    {
                        double th = dir * Math.PI / 8;
                        float deepest = 0f;
                        for (int st = 1; st < 120; st++)
                        {
                            int x = ix + (int)Math.Round(Math.Cos(th) * st), z = iz + (int)Math.Round(Math.Sin(th) * st);
                            if (x < 0 || z < 0 || x >= n || z >= n) break;
                            int c = z * n + x;
                            if (label[c] == a) { deepest = 0f; continue; }
                            float g = Sample(cres, -kPlayableHalf + (x + 0.5f) * cell, -kPlayableHalf + (z + 0.5f) * cell);
                            if (label[c] != 0 && big.Contains(label[c]))
                            {
                                float len = st * cell;
                                if (len < best) { best = len; bestDepth = deepest; }
                                break;
                            }
                            deepest = Math.Max(deepest, creq.m_SeaLevel - g);
                        }
                    }
                }
                Console.WriteLine($"   island {a}: {sizes[a] * cell * cell / 1e6f:F1} km2, shortest crossing {(best < 1e8f ? $"{best:F0} m, deepest {bestDepth:F1} m" : "none")}");
            }
        }
        return 0;
    }

    private static int CmdRender(string[] args)
    {
        string outDir = args[0];
        Directory.CreateDirectory(outDir);
        var styles = new List<MapStyle>();
        var seeds = new List<int>();
        string constraintFile = null;
        bool own = false;
        var seedMix = new Dictionary<(MapStyle, int), string>();
        var specJobs = new List<(MapStyle, int)>();
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i].Contains(':'))
            {
                // Style:seed[:mix] renders exactly that map (own mix; MIX env still the base).
                string[] sf = args[i].Split(':', 3);
                MapSpec given = MapSpec.Parse(args[i], false);
                specJobs.Add((given.Style, given.Seed));
                seedMix[(given.Style, given.Seed)] = sf.Length > 2 ? sf[2] : "";
            }
            else if (args[i] == "--own")
            {
                own = true;
            }
            else if (args[i] == "--constraints")
            {
                if (i + 1 >= args.Length) throw new ArgumentException("--constraints needs a file name");
                constraintFile = args[++i];
            }
            else if (args[i] == "all")
            {
                styles.AddRange(new[] { MapStyle.Island, MapStyle.Archipelago, MapStyle.Coast, MapStyle.RiverValley, MapStyle.Mountains, MapStyle.Lakes });
            }
            else if (args[i].Length > 0 && !char.IsDigit(args[i][0]) && Enum.TryParse(args[i], true, out MapStyle s))
            {
                styles.Add(s);
            }
            else
            {
                seeds.Add(ParseSeedArg(args[i]));
            }
        }
        if (styles.Count == 0 && specJobs.Count == 0) styles.Add(MapStyle.Island);
        if (seeds.Count == 0 && specJobs.Count == 0) seeds.Add(12345);
        var renderJobs = styles.SelectMany(st => seeds.Select(sd => (st, sd))).Concat(specJobs).ToList();

        foreach ((MapStyle style, int seed) in renderJobs)
        {
            // MIX="sea=Island ..." as before, or Style:seed[:mix] specs as arguments. Without --own the vanilla constraints
            // stay (not the sweep's map); with --own it is the sweep's request except the world map (kept) and TreeTarget 200000.
            MapSpec rspec = seedMix.TryGetValue((style, seed), out string rmix) ? MapSpec.Create(style.ToString(), seed.ToString(CultureInfo.InvariantCulture), rmix) : MapSpec.Create(style.ToString(), seed.ToString(CultureInfo.InvariantCulture));
            GenRequest req = rspec.BuildRequest(new MapSpecOptions { Own = own, FlatWorld = false, TreeTarget = own ? 200000 : -1, ConstraintsFile = constraintFile });
            var sw = Stopwatch.StartNew();
            GenResult res = TerrainGenerator.Generate(req);
            Console.WriteLine($"== {style} seed {seed}: {sw.ElapsedMilliseconds} ms");
            Console.WriteLine(rspec.HashLine(res) + (own ? "" : " (no --own: not the sweep's map)"));
            string dumpNet = Environment.GetEnvironmentVariable("DUMP_NET");
            if (dumpNet != null)
            {
                foreach (PlannedNet net in res.m_Planned)
                {
                    if (net.m_Kind.ToString() != dumpNet) continue;
                    for (int k = 0; k < net.Count; k++)
                        Console.WriteLine($"   pt {k,3} ({net.m_X[k],6:F0},{net.m_Z[k],6:F0}) y {net.m_Y[k] - req.m_SeaLevel,7:F1} ground {net.m_Y[k] - net.m_Elevation[k] - req.m_SeaLevel,7:F1} e {net.m_Elevation[k],6:F1} mode {net.m_Mode[k]}");
                }
            }
            foreach (string line in res.m_Log) Console.WriteLine("   " + line);
            if (Environment.GetEnvironmentVariable("DUMP_PONDS") == "1") DumpPonds(res, req.m_SeaLevel);
            string path = Path.Combine(outDir, rspec.FileStem() + ".png");
            Render(req, res, path);
            Console.WriteLine("   -> " + path);
        }
        return 0;
    }

    /// <summary>Clusters of stray water cells (see SpillCells) and the source that floods each.</summary>
    private static void DumpPonds(GenResult res, float seaLevel)
    {
        int n = res.m_HydroResolution;
        float cell = kPlayableSize / n;
        Dictionary<int, int> owner = SpillCellOwners(res);
        // Dry ground below sea level (the game's sea fill may flood it even unconnected), and small sources (which fill
        // only their radius at first).
        foreach (LakeSource l in res.m_Lakes)
            if (l.m_Radius < 150f) Console.WriteLine($"   small source at ({l.m_X:F0},{l.m_Z:F0}) level {l.m_Level:F1} radius {l.m_Radius:F0}");
        int belowSea = 0;
        for (int z = 0; z < n; z++)
            for (int x = 0; x < n; x++)
            {
                int c = z * n + x;
                float g = Sample(res, -kPlayableHalf + (x + 0.5f) * cell, -kPlayableHalf + (z + 0.5f) * cell);
                if (g < seaLevel - 0.2f && res.m_WaterSurface[c] < g) belowSea++;
            }
        Console.WriteLine($"   dry cells below sea level: {belowSea}");
        var seen = new HashSet<int>();
        foreach (int start in owner.Keys)
        {
            if (!seen.Add(start)) continue;
            var q = new Queue<int>();
            q.Enqueue(start);
            int count = 0;
            float sx = 0, sz = 0;
            while (q.Count > 0)
            {
                int c = q.Dequeue();
                int cx = c % n, cz = c / n;
                count++;
                sx += cx; sz += cz;
                if (cx > 0 && owner.ContainsKey(c - 1) && seen.Add(c - 1)) q.Enqueue(c - 1);
                if (cx + 1 < n && owner.ContainsKey(c + 1) && seen.Add(c + 1)) q.Enqueue(c + 1);
                if (cz > 0 && owner.ContainsKey(c - n) && seen.Add(c - n)) q.Enqueue(c - n);
                if (cz + 1 < n && owner.ContainsKey(c + n) && seen.Add(c + n)) q.Enqueue(c + n);
            }
            if (count < 4) continue;
            LakeSource l = res.m_Lakes[owner[start]];
            Console.WriteLine($"   pond {count * cell * cell / 1e6f:F3} km2 at ({-kPlayableHalf + (sx / count + 0.5f) * cell:F0},{-kPlayableHalf + (sz / count + 0.5f) * cell:F0}) from source #{owner[start]} at ({l.m_X:F0},{l.m_Z:F0}) level {l.m_Level:F1} radius {l.m_Radius:F0}");
        }
    }

    // ------------------------------------------------------------------ rendering

    /// <summary>Every (resolution / P)-th height in both directions: the P x P grid the renders shade.</summary>
    private static float[] DownsampleHeights(GenResult res, int P)
    {
        int f = res.m_Resolution / P;
        var h = new float[P * P];
        for (int z = 0; z < P; z++)
        {
            for (int x = 0; x < P; x++)
            {
                h[z * P + x] = res.m_Heights[(z * f) * res.m_Resolution + x * f];
            }
        }
        return h;
    }

    private static void Render(GenRequest req, GenResult res, string path)
    {
        const int P = 1024;
        const int W = P + 512;
        var img = new byte[W * P * 3];
        float[] h = DownsampleHeights(res, P);

        float sea = req.m_SeaLevel;
        float cell = kPlayableSize / P;
        for (int z = 0; z < P; z++)
        {
            for (int x = 0; x < P; x++)
            {
                int i = z * P + x;
                int hi = (z * res.m_HydroResolution / P) * res.m_HydroResolution + x * res.m_HydroResolution / P;
                float surface = res.m_WaterSurface[hi];
                float shade = Shade(h, P, x, z, cell);
                (float r, float g, float b) c;
                if (surface > h[i])
                {
                    float depth = surface - h[i];
                    float t = Math.Min(1f, depth / 40f);
                    c = Lerp((0.45f, 0.7f, 0.85f), (0.08f, 0.2f, 0.45f), t);
                    c = Mul(c, 0.85f + 0.15f * shade);
                }
                else
                {
                    c = Hypso(h[i] - sea);
                    float forest = res.m_Forest[hi];
                    if (forest > 0.5f && ((x + z) & 1) == 0) c = Mul(c, 0.72f);
                    c = Mul(c, 0.35f + 0.75f * shade);
                }
                // Image row 0 is north (+z), so flip.
                Put(img, W, x, P - 1 - z, c);
            }
        }

        // Constraints.
        foreach (Constraint c in req.m_Constraints)
        {
            var col = c.m_Kind switch
            {
                ConstraintKind.Ground => (0.05f, 0.05f, 0.05f),
                ConstraintKind.Elevated => (1f, 0.55f, 0f),
                ConstraintKind.Tunnel => (0.6f, 0.2f, 0.8f),
                _ => (0f, 0.9f, 0.9f),
            };
            Line(img, W, P, ToPx(c.m_X0), ToPx(c.m_Z0), ToPx(c.m_X1), ToPx(c.m_Z1), col);
        }
        // Own connections (stage 2): road white, rail magenta, ship cyan, power yellow; tunnel dark, bridge orange.
        foreach (PlannedNet net in res.m_Planned)
        {
            var col = net.m_Kind switch
            {
                PlannedKind.Road => (1f, 1f, 1f),
                PlannedKind.Rail => (0.9f, 0.2f, 0.9f),
                PlannedKind.Ship => (0.2f, 1f, 1f),
                _ => (1f, 0.9f, 0.1f),
            };
            for (int i = 0; i + 1 < net.Count; i++)
            {
                float e = 0.5f * (net.m_Elevation[i] + net.m_Elevation[i + 1]);
                var c2 = net.m_Kind == PlannedKind.Ship || net.m_Kind == PlannedKind.Power ? col : e > 4f ? (1f, 0.55f, 0f) : e < -15f ? (0.1f, 0.1f, 0.35f) : col;
                for (int w = -1; w <= 1; w++)
                    Line(img, W, P, ToPx(net.m_X[i]) + w, ToPx(net.m_Z[i]), ToPx(net.m_X[i + 1]) + w, ToPx(net.m_Z[i + 1]), c2);
            }
        }
        // Start tiles.
        foreach (float[] poly in req.m_StartAreas)
        {
            for (int i = 0, j = poly.Length / 2 - 1; i < poly.Length / 2; j = i++)
                Line(img, W, P, ToPx(poly[2 * j]), ToPx(poly[2 * j + 1]), ToPx(poly[2 * i]), ToPx(poly[2 * i + 1]), (0.9f, 0.1f, 0.1f));
        }
        // Lake sources.
        foreach (LakeSource l in res.m_Lakes)
        {
            Circle(img, W, P, ToPx(l.m_X), ToPx(l.m_Z), Math.Max(2f, l.m_Radius / cell), (1f, 0.9f, 0f));
        }

        // World map (512) top right.
        if (res.m_WorldHeights != null)
        {
            int wf = res.m_WorldResolution / 512;
            var wh = new float[512 * 512];
            for (int z = 0; z < 512; z++)
                for (int x = 0; x < 512; x++)
                    wh[z * 512 + x] = res.m_WorldHeights[(z * wf) * res.m_WorldResolution + x * wf];
            float wcell = 57344f / 512;
            for (int z = 0; z < 512; z++)
            {
                for (int x = 0; x < 512; x++)
                {
                    float hh = wh[z * 512 + x];
                    float shade = Shade(wh, 512, x, z, wcell);
                    var c = hh < sea ? Lerp((0.45f, 0.7f, 0.85f), (0.08f, 0.2f, 0.45f), Math.Min(1f, (sea - hh) / 40f)) : Mul(Hypso(hh - sea), 0.35f + 0.75f * shade);
                    bool border = (x == 192 || x == 320) && z >= 192 && z <= 320 || (z == 192 || z == 320) && x >= 192 && x <= 320;
                    if (border) c = (1f, 1f, 1f);
                    Put(img, W, P + x, 511 - z, c);
                }
            }
        }

        // Resources (2 x 2 of 256) bottom right.
        DrawField(img, W, P, 512, res.m_Fertility, (0.2f, 0.75f, 0.1f));
        DrawField(img, W, P + 256, 512, res.m_Ore, (0.85f, 0.25f, 0.15f));
        DrawField(img, W, P, 768, res.m_Oil, (0.1f, 0.1f, 0.1f));
        DrawField(img, W, P + 256, 768, res.m_GroundWater, (0.15f, 0.4f, 0.95f));

        WritePng(path, W, P, img);
        if (Environment.GetEnvironmentVariable("TREES") == "1")
        {
            RenderTrees(req, res, Path.ChangeExtension(path, null) + "_trees.png");
        }
        if (Environment.GetEnvironmentVariable("RES") == "1")
        {
            RenderResources(req, res, Path.ChangeExtension(path, null) + "_res.png");
        }
    }

    /// <summary>
    /// RES=1: 2 x 2 panels of 512 px on relief: geology (brown hard rock, sand-coloured sediment) with rivers and
    /// lakes, fertile land (green), ore (red) and oil (black), groundwater (blue).
    /// </summary>
    private static void RenderResources(GenRequest req, GenResult res, string path)
    {
        const int P = 512, W = 2 * P;
        var img = new byte[W * W * 3];
        float[] h = DownsampleHeights(res, P);
        int hn = res.m_HydroResolution;
        float cell = kPlayableSize / P;
        int cr = GenResult.kCellResolution;
        for (int panel = 0; panel < 4; panel++)
        {
            int ox = panel % 2 * P, oy = panel / 2 * P;
            for (int y = 0; y < P; y++)
            {
                for (int x = 0; x < P; x++)
                {
                    int z = P - 1 - y;
                    bool wet = res.m_WaterSurface[(z * hn / P) * hn + x * hn / P] > h[z * P + x];
                    float shade = Shade(h, P, x, z, cell);
                    var c = wet ? (0.2f, 0.4f, 0.75f) : Mul((0.78f, 0.78f, 0.76f), 0.45f + 0.65f * shade);
                    int ci = z * cr / P * cr + x * cr / P;
                    if (!wet)
                    {
                        if (panel == 0 && res.m_Geology != null)
                        {
                            float g = res.m_Geology[ci];
                            c = Mul(Lerp((0.9f, 0.82f, 0.55f), (0.45f, 0.3f, 0.22f), g), 0.45f + 0.65f * shade);
                        }
                        if (panel == 1) c = Lerp(c, (0.2f, 0.75f, 0.1f), 0.85f * Math.Min(1f, res.m_Fertility[ci]));
                        if (panel == 2)
                        {
                            c = Lerp(c, (0.9f, 0.2f, 0.12f), 0.85f * Math.Min(1f, res.m_Ore[ci]));
                        }
                        if (panel == 3) c = Lerp(c, (0.15f, 0.4f, 0.95f), 0.85f * Math.Min(1f, res.m_GroundWater[ci]));
                    }
                    if (panel == 2) c = Lerp(c, (0.05f, 0.05f, 0.05f), 0.75f * Math.Min(1f, res.m_Oil[ci]));
                    Put(img, W, ox + x, oy + y, c);
                }
            }
        }
        WritePng(path, W, W, img);
    }

    /// <summary>
    /// TREES=1: a 2048 px map of the planted trees on grey relief, one dot per tree coloured by species (palette
    /// index with a region, else the 0..1 species pick); the legend goes to the console.
    /// </summary>
    private static void RenderTrees(GenRequest req, GenResult res, string path)
    {
        const int P = 2048;
        var img = new byte[P * P * 3];
        float[] h = DownsampleHeights(res, P);
        float cell = kPlayableSize / P;
        for (int z = 0; z < P; z++)
        {
            for (int x = 0; x < P; x++)
            {
                int hi = (z * res.m_HydroResolution / P) * res.m_HydroResolution + x * res.m_HydroResolution / P;
                float v = 0.45f + 0.45f * Shade(h, P, x, z, cell);
                var c = res.m_WaterSurface[hi] > h[z * P + x] ? (0.25f, 0.45f, 0.75f) : (v * 0.92f, v * 0.88f, v * 0.8f);
                Put(img, P, x, P - 1 - z, c);
            }
        }
        (float, float, float)[] cols =
        {
            (0.05f, 0.4f, 0.1f), (0.9f, 0.6f, 0.0f), (0.6f, 0.1f, 0.7f), (0.0f, 0.75f, 0.75f), (0.85f, 0.1f, 0.1f),
            (0.3f, 0.8f, 0.2f), (0.1f, 0.2f, 0.9f), (0.9f, 0.4f, 0.7f), (0.5f, 0.3f, 0.1f), (1f, 1f, 0.2f),
            (0.0f, 0.0f, 0.0f), (1f, 1f, 1f), (0.5f, 0.5f, 0.0f), (0.0f, 0.5f, 0.4f),
        };
        bool kinds = res.m_Biome != null && res.m_TreeKind.Count == res.m_TreeX.Count;
        for (int i = 0; i < res.m_TreeX.Count; i++)
        {
            int px = (int)((res.m_TreeX[i] + kPlayableHalf) / kPlayableSize * P);
            int pz = (int)((res.m_TreeZ[i] + kPlayableHalf) / kPlayableSize * P);
            if (px < 0 || pz < 0 || px >= P || pz >= P) continue;
            var c = kinds ? cols[res.m_TreeKind[i] % cols.Length] : Lerp((0.1f, 0.5f, 0.1f), (0.8f, 0.5f, 0.1f), res.m_TreeSpecies[i]);
            Put(img, P, px, P - 1 - pz, c);
        }
        if (kinds)
        {
            string[] names = { "dark green", "orange", "purple", "cyan", "red", "light green", "blue", "pink", "brown", "yellow", "black", "white", "olive", "teal" };
            for (int j = 0; j < res.m_Biome.m_Palette.Length; j++)
                Console.WriteLine($"   tree colour {names[j % names.Length]}: {res.m_Biome.m_Palette[j].m_Prefab}");
        }
        WritePng(path, P, P, img);
        Console.WriteLine("   -> " + path);
    }

    private static int ToPx(float v) => (int)((v + kPlayableHalf) / kPlayableSize * 1024f);

    private static float Shade(float[] h, int n, int x, int z, float cell)
    {
        int x0 = Math.Max(0, x - 1), x1 = Math.Min(n - 1, x + 1);
        int z0 = Math.Max(0, z - 1), z1 = Math.Min(n - 1, z + 1);
        float gx = (h[z * n + x1] - h[z * n + x0]) / ((x1 - x0) * cell);
        float gz = (h[z1 * n + x] - h[z0 * n + x]) / ((z1 - z0) * cell);
        // Light from the north-west, 45 degrees up; exaggerate relief x3 for readability.
        gx *= 3f; gz *= 3f;
        float nx = -gx, ny = 1f, nz = -gz;
        float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
        float lx = -0.5f, ly = 0.7071f, lz = 0.5f;
        return Math.Clamp((nx * lx + ny * ly + nz * lz) / len, 0f, 1f);
    }

    private static (float, float, float) Hypso(float a)
    {
        if (a < 3f) return (0.86f, 0.82f, 0.62f);
        if (a < 40f) return Lerp((0.55f, 0.72f, 0.4f), (0.45f, 0.65f, 0.32f), a / 40f);
        if (a < 200f) return Lerp((0.45f, 0.65f, 0.32f), (0.62f, 0.62f, 0.38f), (a - 40f) / 160f);
        if (a < 600f) return Lerp((0.62f, 0.62f, 0.38f), (0.55f, 0.45f, 0.33f), (a - 200f) / 400f);
        if (a < 1100f) return Lerp((0.55f, 0.45f, 0.33f), (0.6f, 0.58f, 0.56f), (a - 600f) / 500f);
        return Lerp((0.6f, 0.58f, 0.56f), (0.97f, 0.97f, 0.97f), Math.Min(1f, (a - 1100f) / 300f));
    }

    private static void DrawField(byte[] img, int w, int ox, int oy, float[] field, (float r, float g, float b) col)
    {
        for (int z = 0; z < 256; z++)
            for (int x = 0; x < 256; x++)
            {
                float v = Math.Clamp(field[z * 256 + x], 0f, 1f);
                var c = Lerp((0.92f, 0.92f, 0.92f), col, v);
                if (x == 0 || z == 0) c = (0.3f, 0.3f, 0.3f);
                Put(img, w, ox + x, oy + 255 - z, c);
            }
    }

    private static (float, float, float) Lerp((float r, float g, float b) a, (float r, float g, float b) b, float t)
        => (a.r + (b.r - a.r) * t, a.g + (b.g - a.g) * t, a.b + (b.b - a.b) * t);

    private static (float, float, float) Mul((float r, float g, float b) a, float k) => (a.r * k, a.g * k, a.b * k);

    private static void Put(byte[] img, int w, int x, int y, (float r, float g, float b) c)
    {
        if (x < 0 || y < 0 || x >= w || y * w * 3 >= img.Length) return;
        int i = (y * w + x) * 3;
        img[i] = (byte)Math.Clamp(c.r * 255f, 0f, 255f);
        img[i + 1] = (byte)Math.Clamp(c.g * 255f, 0f, 255f);
        img[i + 2] = (byte)Math.Clamp(c.b * 255f, 0f, 255f);
    }

    private static void Line(byte[] img, int w, int p, int x0, int z0, int x1, int z1, (float, float, float) c)
    {
        int steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(z1 - z0)) + 1;
        for (int s = 0; s <= steps; s++)
        {
            int x = x0 + (x1 - x0) * s / steps;
            int z = z0 + (z1 - z0) * s / steps;
            if (x >= 0 && x < p && z >= 0 && z < p) Put(img, w, x, p - 1 - z, c);
        }
    }

    private static void Circle(byte[] img, int w, int p, int cx, int cz, float r, (float, float, float) c)
    {
        int steps = Math.Max(12, (int)(r * 6));
        for (int s = 0; s < steps; s++)
        {
            double a = 2 * Math.PI * s / steps;
            int x = cx + (int)(r * Math.Cos(a));
            int z = cz + (int)(r * Math.Sin(a));
            if (x >= 0 && x < p && z >= 0 && z < p) Put(img, w, x, p - 1 - z, c);
        }
    }

    private static void WritePng(string path, int w, int h, byte[] rgb)
    {
        using var fs = File.Create(path);
        fs.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, w); WriteBE(ihdr, 4, h);
        ihdr[8] = 8; ihdr[9] = 2;
        Chunk(fs, "IHDR", ihdr);
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, true))
        {
            for (int y = 0; y < h; y++)
            {
                z.WriteByte(0);
                z.Write(rgb, y * w * 3, w * 3);
            }
        }
        Chunk(fs, "IDAT", ms.ToArray());
        Chunk(fs, "IEND", Array.Empty<byte>());
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteBE(len, 0, data.Length);
        s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        uint crc = Crc(t, 0xFFFFFFFFu);
        crc = Crc(data, crc) ^ 0xFFFFFFFFu;
        var c = new byte[4];
        WriteBE(c, 0, (int)crc);
        s.Write(c);
    }

    private static readonly uint[] s_Crc = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    private static uint Crc(byte[] data, uint crc)
    {
        foreach (byte b in data) crc = s_Crc[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static void WriteBE(byte[] b, int o, int v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }
}
