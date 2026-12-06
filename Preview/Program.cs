using System.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using RandomMap.Generation;

// Usage: Preview <outDir> [style|all] [seed ...] [--constraints file.tsv]
// Renders the playable map (shaded relief, water, start area, constraints, lake sources), the world map and the
// four resource fields side by side.
internal static class Program
{
    private static int Main(string[] args)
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
        if (args[0] == "dump")
        {
            // dump <prefix> <style> <seed>: like a render with --own; writes <prefix>.h (playable heights, float32), .w
            // (world map), .water (planned water) and .log, to compare two code versions height by height.
            // MIX="..." as for renders.
            GenRequest q = SyntheticRequest();
            q.m_Style = Enum.Parse<MapStyle>(args[2], true);
            q.m_Seed = int.Parse(args[3], CultureInfo.InvariantCulture);
            ApplyMix(q);
            q.m_OwnConnections = true; q.m_ChooseStart = true; q.m_StartTileCount = Math.Max(1, q.m_StartAreas.Count);
            q.m_Constraints.Clear(); q.m_TreeTarget = 200000;
            var dsw = Stopwatch.StartNew();
            GenResult r = TerrainGenerator.Generate(q);
            long ms = dsw.ElapsedMilliseconds;
            void W(string path, float[] a) { var b = new byte[a.Length * 4]; Buffer.BlockCopy(a, 0, b, 0, b.Length); File.WriteAllBytes(path, b); }
            W(args[1] + ".h", r.m_Heights);
            if (r.m_WorldHeights != null) W(args[1] + ".w", r.m_WorldHeights);
            W(args[1] + ".water", r.m_WaterSurface);
            File.WriteAllLines(args[1] + ".log", new[] { $"generate {ms} ms",
                $"res {r.m_Resolution} world {r.m_WorldResolution} hydro {r.m_HydroResolution} sea {q.m_SeaLevel}",
                $"lakes {r.m_Lakes.Count} land {r.m_LandFraction} recipe {r.m_Recipe}" }.Concat(r.m_Log));
            Console.WriteLine($"{args[2]} {args[3]}: {ms} ms");
            return 0;
        }
        if (args[0] == "riverdiag")
        {
            // riverdiag <outPrefix> <style> <seed> [constraints.tsv]: <prefix>.csv (river line: along, x, z, in map,
            // land, water, final ground, lower bank 30-150 m out, half-width), <prefix>.trace.csv (traced grid course)
            // and <prefix>.heights (512 x 512 float32). MIX="..." as for renders.
            var cid = CultureInfo.InvariantCulture;
            GenRequest dreq = args.Length > 4 ? LoadRequest(args[4]) : SyntheticRequest();
            dreq.m_Style = Enum.Parse<MapStyle>(args[2], true);
            dreq.m_Seed = int.Parse(args[3], cid);
            foreach (string part in (Environment.GetEnvironmentVariable("MIX") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] kv = part.Split('=');
                if (kv.Length != 2) continue;
                if (kv[0] == "sea") dreq.m_Sea = Enum.Parse<SeaChoice>(kv[1], true);
                if (kv[0] == "land") dreq.m_Land = Enum.Parse<LandChoice>(kv[1], true);
                if (kv[0] == "river") dreq.m_River = Enum.Parse<RiverChoice>(kv[1], true);
                if (kv[0] == "lakes") dreq.m_Lakes = Enum.Parse<LakeChoice>(kv[1], true);
                if (kv[0] == "region") dreq.m_Region = Enum.Parse<RegionChoice>(kv[1], true);
                if (kv[0] == "streams") dreq.m_Streams = float.Parse(kv[1], CultureInfo.InvariantCulture);
            }
            dreq.m_WorldResolution = 0;
            dreq.m_OwnConnections = true; dreq.m_ChooseStart = true; dreq.m_StartTileCount = 9; dreq.m_Constraints.Clear();
            GenResult dres = TerrainGenerator.Generate(dreq);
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
                        bool inmap = Math.Abs(x) < 7168f && Math.Abs(z) < 7168f;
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
                                    float qx = Math.Clamp(x - tz / tl * (hw + off) * side, -7167f, 7167f), qz = Math.Clamp(z + tx / tl * (hw + off) * side, -7167f, 7167f);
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
                        bw.Write(Sample(dres, -7168f + (xi + 0.5f) * 28f, -7168f + (zi + 0.5f) * 28f) - dsea);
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
                float step = 14336f / dres.m_Resolution;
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
        if (args[0] == "riverhead")
        {
            // riverhead <style> <seed> [points [every [constraints.tsv]]]: the river's points from its head: the line's
            // water, the ground, the planned water and the nearest water source. MIX="..." as for renders.
            var cih = CultureInfo.InvariantCulture;
            GenRequest hreq = args.Length > 5 ? LoadRequest(args[5]) : SyntheticRequest();
            hreq.m_Style = Enum.Parse<MapStyle>(args[1], true);
            hreq.m_Seed = int.Parse(args[2], cih);
            foreach (string part in (Environment.GetEnvironmentVariable("MIX") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] kv = part.Split('=');
                if (kv.Length != 2) continue;
                if (kv[0] == "sea") hreq.m_Sea = Enum.Parse<SeaChoice>(kv[1], true);
                if (kv[0] == "land") hreq.m_Land = Enum.Parse<LandChoice>(kv[1], true);
                if (kv[0] == "river") hreq.m_River = Enum.Parse<RiverChoice>(kv[1], true);
                if (kv[0] == "lakes") hreq.m_Lakes = Enum.Parse<LakeChoice>(kv[1], true);
                if (kv[0] == "region") hreq.m_Region = Enum.Parse<RegionChoice>(kv[1], true);
                if (kv[0] == "streams") hreq.m_Streams = float.Parse(kv[1], CultureInfo.InvariantCulture);
            }
            hreq.m_WorldResolution = 0;
            hreq.m_OwnConnections = true; hreq.m_ChooseStart = true; hreq.m_StartTileCount = 9; hreq.m_Constraints.Clear();
            GenResult hres = TerrainGenerator.Generate(hreq);
            if (hres.m_RiverLineX == null)
            {
                Console.WriteLine("no river");
                return 0;
            }
            int hn = hres.m_HydroResolution;
            float hcell = 14336f / hn;
            int points = args.Length > 3 ? int.Parse(args[3], cih) : 12;
            int every = args.Length > 4 ? int.Parse(args[4], cih) : 1;
            for (int i = 0; i < Math.Min(points, hres.m_RiverLineX.Length); i += every)
            {
                float x = hres.m_RiverLineX[i], z = hres.m_RiverLineZ[i];
                int c = Math.Clamp((int)((z + 7168f) / hcell), 0, hn - 1) * hn + Math.Clamp((int)((x + 7168f) / hcell), 0, hn - 1);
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
                if (line.Contains("river") || line.Contains("spring") || line.Contains("source")) Console.WriteLine("   " + line);
            }
            return 0;
        }
        if (args[0] == "probe")
        {
            // probe <constraints.tsv> <style> <seed> <x> <z>: heights on a 1.6 km cross through (x, z), and the nets near it.
            var ci2 = CultureInfo.InvariantCulture;
            GenRequest preq = args[1] == "synthetic" ? SyntheticRequest() : LoadRequest(args[1]);
            if (Array.IndexOf(args, "--own") >= 0)
            {
                preq.m_OwnConnections = true; preq.m_ChooseStart = true; preq.m_StartTileCount = Math.Max(1, preq.m_StartAreas.Count);
                preq.m_Constraints.Clear();
            }
            preq.m_Style = Enum.Parse<MapStyle>(args[2], true);
            preq.m_Seed = int.Parse(args[3], ci2);
            float px = float.Parse(args[4], ci2), pz = float.Parse(args[5], ci2);
            GenResult pres = TerrainGenerator.Generate(preq);
            Console.WriteLine($"sea {preq.m_SeaLevel:F1}");
            foreach (Constraint c in preq.m_Constraints)
            {
                float mx = 0.5f * (c.m_X0 + c.m_X1), mz = 0.5f * (c.m_Z0 + c.m_Z1);
                if (Math.Abs(mx - px) < 300f && Math.Abs(mz - pz) < 300f)
                    Console.WriteLine($"  net {c.m_Kind,-8} ({mx:F0},{mz:F0}) y {0.5f * (c.m_Y0 + c.m_Y1) - preq.m_SeaLevel:F1} half-width {c.m_HalfWidth:F0} ground here {Sample(pres, mx, mz) - preq.m_SeaLevel:F1}");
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
        if (args[0] == "slopes")
        {
            // slopes <style> <seed...> [--own]: how steep the land is (slope over 14 m), how much is flat.
            var ci3 = CultureInfo.InvariantCulture;
            MapStyle st = Enum.Parse<MapStyle>(args[1], true);
            bool ownS = Array.IndexOf(args, "--own") >= 0;
            for (int a = 2; a < args.Length; a++)
            {
                if (!char.IsDigit(args[a][0])) continue;
                GenRequest sreq = SyntheticRequest();
                sreq.m_Style = st;
                sreq.m_Seed = int.Parse(args[a], ci3);
                sreq.m_WorldResolution = 0;
                if (ownS) { sreq.m_OwnConnections = true; sreq.m_ChooseStart = true; sreq.m_StartTileCount = Math.Max(1, sreq.m_StartAreas.Count); sreq.m_Constraints.Clear(); }
                GenResult sres = TerrainGenerator.Generate(sreq);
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
                Console.WriteLine($"{st} {sreq.m_Seed} ({sres.m_Recipe}): flat (<10%) {100.0 * flat / land:F0}% | steeper than 50% {100.0 * s50 / land:F1}%, 100% {100.0 * s100 / land:F1}%, 150% {100.0 * s150 / land:F1}% | above 150 m {100.0 * up150 / land:F0}%, above 400 m {100.0 * up400 / land:F0}% | highest {top:F0} m");
            }
            return 0;
        }
        if (args[0] == "resources")
        {
            // resources <style> <seed...>: deposits at the richest base maps' amounts (oil 7.55e7, ore 6.73e7) and a
            // poor one; how much of the target the game's scaling reaches.
            MapStyle rst = Enum.Parse<MapStyle>(args[1], true);
            foreach (float cells in new[] { 7550f, 1400f })
            {
                for (int a = 2; a < args.Length; a++)
                {
                    GenRequest rreq = SyntheticRequest();
                    rreq.m_Style = rst;
                    rreq.m_Seed = int.Parse(args[a], CultureInfo.InvariantCulture);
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
        if (args[0] == "channels")
        {
            // channels <seed...>: per archipelago, the narrowest gap from each island to the rest and its deepest
            // point.
            foreach (string sd in args.Skip(1))
            {
                GenRequest creq = SyntheticRequest();
                creq.m_Style = MapStyle.Archipelago;
                creq.m_Seed = int.Parse(sd, CultureInfo.InvariantCulture);
                creq.m_WorldResolution = 0;
                creq.m_OwnConnections = true; creq.m_ChooseStart = true; creq.m_StartTileCount = 9; creq.m_Constraints.Clear();
                GenResult cres = TerrainGenerator.Generate(creq);
                int n = cres.m_HydroResolution;
                float cell = 14336f / n;
                // Label islands (dry cells above sea, 4-connected).
                var label = new int[n * n];
                int islands = 0;
                var sizes = new List<int> { 0 };
                for (int i = 0; i < n * n; i++)
                {
                    if (label[i] != 0 || cres.m_WaterSurface[i] > float.MinValue / 2 && cres.m_WaterSurface[i] > Sample(cres, -7168f + (i % n + 0.5f) * cell, -7168f + (i / n + 0.5f) * cell)) continue;
                    float g0 = Sample(cres, -7168f + (i % n + 0.5f) * cell, -7168f + (i / n + 0.5f) * cell);
                    if (g0 < creq.m_SeaLevel) continue;
                    islands++;
                    int size = 0;
                    var q = new Queue<int>();
                    q.Enqueue(i);
                    label[i] = islands;
                    while (q.Count > 0)
                    {
                        int c = q.Dequeue();
                        size++;
                        foreach (int nb in new[] { c - 1, c + 1, c - n, c + n })
                        {
                            if (nb < 0 || nb >= n * n || label[nb] != 0) continue;
                            float g = Sample(cres, -7168f + (nb % n + 0.5f) * cell, -7168f + (nb / n + 0.5f) * cell);
                            if (g < creq.m_SeaLevel) continue;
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
                                float g = Sample(cres, -7168f + (x + 0.5f) * cell, -7168f + (z + 0.5f) * cell);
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
        if (args[0] == "sweep")
        {
            return Sweep.Run(args);
        }
        if (args[0] == "nets")
        {
            // nets <constraints.tsv|synthetic> <style> <seed>: per planned road/rail, self-crossings, stretches
            // doubling back alongside themselves (within 60 m of a part 600 m+ further along), and length over water.
            var ci4 = CultureInfo.InvariantCulture;
            GenRequest nreq = args[1] == "synthetic" ? SyntheticRequest() : LoadRequest(args[1]);
            nreq.m_OwnConnections = true; nreq.m_ChooseStart = true; nreq.m_StartTileCount = Math.Max(1, nreq.m_StartAreas.Count); nreq.m_Constraints.Clear();
            nreq.m_Style = Enum.Parse<MapStyle>(args[2], true);
            nreq.m_WorldResolution = 0;
            for (int a = 3; a < args.Length; a++)
            {
                nreq.m_Seed = int.Parse(args[a], ci4);
                GenResult nres = TerrainGenerator.Generate(nreq);
                Console.WriteLine(NetReport(nreq, nres));
            }
            return 0;
        }
        if (args[0] == "check")
        {
            bool ownCheck = Array.IndexOf(args, "--own") >= 0;
            int ci = Array.IndexOf(args, "--constraints");
            return Check(int.Parse(args[1], CultureInfo.InvariantCulture), ci > 0 ? args[ci + 1] : null, ownCheck);
        }
        string outDir = args[0];
        Directory.CreateDirectory(outDir);
        var styles = new List<MapStyle>();
        var seeds = new List<int>();
        string constraintFile = null;
        bool own = false;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--own")
            {
                own = true;
            }
            else if (args[i] == "--constraints")
            {
                constraintFile = args[++i];
            }
            else if (args[i] == "all")
            {
                styles.AddRange(new[] { MapStyle.Island, MapStyle.Archipelago, MapStyle.Coast, MapStyle.RiverValley, MapStyle.Mountains, MapStyle.Lakes });
            }
            else if (!char.IsDigit(args[i][0]) && Enum.TryParse(args[i], true, out MapStyle s))
            {
                styles.Add(s);
            }
            else
            {
                seeds.Add(int.Parse(args[i], CultureInfo.InvariantCulture));
            }
        }
        if (styles.Count == 0) styles.Add(MapStyle.Island);
        if (seeds.Count == 0) seeds.Add(12345);

        foreach (MapStyle style in styles)
        {
            foreach (int seed in seeds)
            {
                GenRequest req = constraintFile != null ? LoadRequest(constraintFile) : SyntheticRequest();
                req.m_Style = style;
                req.m_Seed = seed;
                // MIX="sea=Island land=Mountainous river=FromTheHills lakes=Few" for the Custom style.
                foreach (string part in (Environment.GetEnvironmentVariable("MIX") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] kv = part.Split('=');
                    if (kv.Length != 2) continue;
                    switch (kv[0])
                    {
                        case "sea": req.m_Sea = Enum.Parse<SeaChoice>(kv[1], true); break;
                        case "land": req.m_Land = Enum.Parse<LandChoice>(kv[1], true); break;
                        case "river": req.m_River = Enum.Parse<RiverChoice>(kv[1], true); break;
                        case "lakes": req.m_Lakes = Enum.Parse<LakeChoice>(kv[1], true); break;
                        case "region": req.m_Region = Enum.Parse<RegionChoice>(kv[1], true); break;
                        case "streams": req.m_Streams = float.Parse(kv[1], CultureInfo.InvariantCulture); break;
                    }
                }
                if (own)
                {
                    req.m_OwnConnections = true; req.m_ChooseStart = true; req.m_StartTileCount = Math.Max(1, req.m_StartAreas.Count);
                    req.m_Constraints.Clear();
                    req.m_TreeTarget = 200000;
                }
                var sw = Stopwatch.StartNew();
                GenResult res = TerrainGenerator.Generate(req);
                Console.WriteLine($"== {style} seed {seed}: {sw.ElapsedMilliseconds} ms");
                string dumpNet = Environment.GetEnvironmentVariable("DUMP_NET") ?? (Environment.GetEnvironmentVariable("DUMP_ROAD") == "1" ? "Road" : null);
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
                string path = Path.Combine(outDir, $"{style}_{seed}.png");
                Render(req, res, path);
                Console.WriteLine("   -> " + path);
            }
        }
        return 0;
    }

    /// <summary>
    /// Generates every style for n seeds and checks: finite heights in range, roads met by the ground, bridges clear,
    /// ship lanes navigable, a dry starting area, sea on island/coast maps, a sane source count.
    /// </summary>
    private static int Check(int n, string constraintFile, bool own)
    {
        int failures = 0;
        var styles = new[] { MapStyle.Island, MapStyle.Archipelago, MapStyle.Coast, MapStyle.RiverValley, MapStyle.Mountains, MapStyle.Lakes, MapStyle.Surprise };
        foreach (MapStyle style in styles)
        {
            long ms = 0;
            float worstRoad = 0f, worstBridge = float.MinValue, worstLane = float.MinValue, minStart = 1f, minLand = 1f, maxLand = 0f;
            float worstCover = float.MaxValue;
            string worstCoverAt = "";
            int maxSpill = 0;
            int nets = 0, edgeEnds = 0;
            int maxSources = 0;
            string worstAt = "", worstBridgeAt = "";
            var recipes = new List<string>();
            for (int i = 0; i < n; i++)
            {
                GenRequest req = constraintFile != null ? LoadRequest(constraintFile) : SyntheticRequest();
                req.m_Style = style;
                req.m_Seed = 1000 + i * 7919;
                if (own)
                {
                    req.m_OwnConnections = true; req.m_ChooseStart = true; req.m_StartTileCount = Math.Max(1, req.m_StartAreas.Count);
                    req.m_Constraints.Clear();
                    req.m_TreeTarget = 200000;
                }
                var sw = Stopwatch.StartNew();
                GenResult res = TerrainGenerator.Generate(req);
                ms += sw.ElapsedMilliseconds;
                var problems = new List<string>();
                foreach (float h in res.m_Heights)
                {
                    if (float.IsNaN(h) || h < req.m_MinHeight || h > req.m_MaxHeight) { problems.Add($"bad height {h}"); break; }
                }
                foreach (float h in res.m_WorldHeights)
                {
                    if (float.IsNaN(h) || h < req.m_MinHeight || h > req.m_MaxHeight) { problems.Add($"bad world height {h}"); break; }
                }
                foreach (Constraint c in req.m_Constraints)
                {
                    float mx = 0.5f * (c.m_X0 + c.m_X1), mz = 0.5f * (c.m_Z0 + c.m_Z1), my = 0.5f * (c.m_Y0 + c.m_Y1);
                    if (Math.Abs(mx) > 7100f || Math.Abs(mz) > 7100f) continue;
                    float h = Sample(res, mx, mz);
                    switch (c.m_Kind)
                    {
                        case ConstraintKind.Ground:
                            if (Math.Abs(h - my) > worstRoad) { worstRoad = Math.Abs(h - my); worstAt = $"seed {req.m_Seed} ({mx:F0},{mz:F0}) road {my:F1} ground {h:F1}"; }
                            break;
                        case ConstraintKind.Elevated:
                            // Mid-span only: within 100 m of an at-grade road the ground follows the road.
                            if (DistanceToGround(req, mx, mz) > 100f && h - my > worstBridge)
                            {
                                worstBridge = h - my;
                                worstBridgeAt = $"seed {req.m_Seed} ({mx:F0},{mz:F0}) deck {my:F1} ground {h:F1}";
                            }
                            break;
                        case ConstraintKind.Water: worstLane = Math.Max(worstLane, h - req.m_SeaLevel); break;
                        case ConstraintKind.Tunnel:
                            if (h - my < worstCover) { worstCover = h - my; worstCoverAt = $"seed {req.m_Seed} ({mx:F0},{mz:F0}) tunnel {my:F1} ground {h:F1}"; }
                            break;
                    }
                }
                minStart = Math.Min(minStart, res.m_StartAreaLandFraction);
                minLand = Math.Min(minLand, res.m_LandFraction);
                maxLand = Math.Max(maxLand, res.m_LandFraction);
                maxSources = Math.Max(maxSources, res.m_Lakes.Count);
                if (res.m_StartAreaLandFraction < (res.m_Recipe.Contains("river") ? 0.85f : 0.9f)) problems.Add($"start area only {res.m_StartAreaLandFraction:P0} dry");
                bool seaMap = res.m_Recipe.StartsWith("island") || res.m_Recipe.StartsWith("archipelago") || res.m_Recipe.StartsWith("coast");
                if (seaMap && (res.m_LandFraction < 0.15f || res.m_LandFraction > 0.92f))
                    problems.Add($"land {res.m_LandFraction:P0} on a {res.m_Recipe} map");
                if (style == MapStyle.Surprise) recipes.Add(res.m_Recipe);
                if (res.m_Lakes.Count > 200) problems.Add($"{res.m_Lakes.Count} water sources");
                int spill = SpillCells(res);
                maxSpill = Math.Max(maxSpill, spill);
                foreach (PlannedNet net in res.m_Planned)
                {
                    nets++;
                    float ex = Math.Abs(net.m_X[net.Count - 1]), ez = Math.Abs(net.m_Z[net.Count - 1]);
                    if (Math.Max(ex, ez) >= 7167.9f) edgeEnds++;
                    else problems.Add($"{net.m_Kind} does not reach the map edge");
                }
                if (own && !res.m_Planned.Exists(pn => pn.m_Kind == PlannedKind.Road)) problems.Add("no road connection");
                foreach (string p in problems) { Console.WriteLine($"  FAIL {style} seed {req.m_Seed} ({res.m_Style}): {p}"); failures++; }
            }
            Console.WriteLine($"{style,-12} {n} maps, avg {ms / n} ms | road fit worst {worstRoad:F2} m at {worstAt} | bridge clearance worst {-worstBridge:F1} m below deck {worstBridgeAt} | " +
                              $"ship lane worst {-worstLane:F1} m below sea | tunnel cover worst {(worstCover == float.MaxValue ? 0f : worstCover):F1} m {worstCoverAt} | nets {nets} ({edgeEnds} reach the edge) | stray water cells <= {maxSpill} | start dry >= {minStart:P0} | land {minLand:P0}..{maxLand:P0} | sources <= {maxSources}");
            if (recipes.Count > 0) Console.WriteLine("   mixes: " + string.Join(" / ", recipes));
        }
        Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : $"{failures} FAILURES");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// Ground a source would flood outside its planned lake or river: cells within its radius, below its level,
    /// planned dry. skip: cells to leave out.
    /// </summary>
    private static int SpillCells(GenResult res, Func<float, float, bool> skip = null)
    {
        int n = res.m_HydroResolution;
        float cell = 14336f / n;
        var seen = new HashSet<int>();
        foreach (LakeSource l in res.m_Lakes)
        {
            int cx = (int)((l.m_X + 7168f) / cell), cz = (int)((l.m_Z + 7168f) / cell);
            int r = (int)(l.m_Radius / cell) + 1;
            for (int dz = -r; dz <= r; dz++)
                for (int dx = -r; dx <= r; dx++)
                {
                    int x = cx + dx, z = cz + dz;
                    if (x < 0 || z < 0 || x >= n || z >= n || (dx * dx + dz * dz) * cell * cell > l.m_Radius * l.m_Radius) continue;
                    int c = z * n + x;
                    float wx = -7168f + (x + 0.5f) * cell, wz = -7168f + (z + 0.5f) * cell;
                    float g = Sample(res, wx, wz);
                    if (g < l.m_Level - 0.3f && res.m_WaterSurface[c] < g && (skip == null || !skip(wx, wz))) seen.Add(c);
                }
        }
        return seen.Count;
    }

    /// <summary>Clusters of stray water cells (see SpillCells) and the source that floods each.</summary>
    private static void DumpPonds(GenResult res, float seaLevel)
    {
        int n = res.m_HydroResolution;
        float cell = 14336f / n;
        var owner = new Dictionary<int, int>();
        for (int s = 0; s < res.m_Lakes.Count; s++)
        {
            LakeSource l = res.m_Lakes[s];
            int cx = (int)((l.m_X + 7168f) / cell), cz = (int)((l.m_Z + 7168f) / cell);
            int r = (int)(l.m_Radius / cell) + 1;
            for (int dz = -r; dz <= r; dz++)
                for (int dx = -r; dx <= r; dx++)
                {
                    int x = cx + dx, z = cz + dz;
                    if (x < 0 || z < 0 || x >= n || z >= n || (dx * dx + dz * dz) * cell * cell > l.m_Radius * l.m_Radius) continue;
                    int c = z * n + x;
                    float g = Sample(res, -7168f + (x + 0.5f) * cell, -7168f + (z + 0.5f) * cell);
                    if (g < l.m_Level - 0.3f && res.m_WaterSurface[c] < g) owner.TryAdd(c, s);
                }
        }
        // Dry ground below sea level (the game's sea fill may flood it even unconnected), and small sources (which fill
        // only their radius at first).
        foreach (LakeSource l in res.m_Lakes)
            if (l.m_Radius < 150f) Console.WriteLine($"   small source at ({l.m_X:F0},{l.m_Z:F0}) level {l.m_Level:F1} radius {l.m_Radius:F0}");
        int belowSea = 0;
        for (int z = 0; z < n; z++)
            for (int x = 0; x < n; x++)
            {
                int c = z * n + x;
                float g = Sample(res, -7168f + (x + 0.5f) * cell, -7168f + (z + 0.5f) * cell);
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
                count++;
                sx += c % n; sz += c / n;
                foreach (int nb in new[] { c - 1, c + 1, c - n, c + n })
                    if (nb >= 0 && nb < n * n && owner.ContainsKey(nb) && seen.Add(nb)) q.Enqueue(nb);
            }
            if (count < 4) continue;
            LakeSource l = res.m_Lakes[owner[start]];
            Console.WriteLine($"   pond {count * cell * cell / 1e6f:F3} km2 at ({-7168f + (sx / count + 0.5f) * cell:F0},{-7168f + (sz / count + 0.5f) * cell:F0}) from source #{owner[start]} at ({l.m_X:F0},{l.m_Z:F0}) level {l.m_Level:F1} radius {l.m_Radius:F0}");
        }
    }

    /// <summary>One line per planned road/rail: crossings of itself, doubling back, metres over water.</summary>
    internal static string NetReport(GenRequest req, GenResult res)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"seed {req.m_Seed} ({res.m_Recipe}):");
        int n = res.m_HydroResolution;
        float cell = 14336f / n;
        foreach (PlannedNet net in res.m_Planned)
        {
            if (net.m_Kind != PlannedKind.Road && net.m_Kind != PlannedKind.Rail) continue;
            int count = net.Count;
            var along = new float[count];
            for (int i = 1; i < count; i++) along[i] = along[i - 1] + Dist2(net.m_X[i - 1], net.m_Z[i - 1], net.m_X[i], net.m_Z[i]);
            int crossings = 0;
            for (int i = 0; i + 1 < count; i++)
                for (int j = i + 2; j + 1 < count; j++)
                    if (SegmentsCross(net.m_X[i], net.m_Z[i], net.m_X[i + 1], net.m_Z[i + 1], net.m_X[j], net.m_Z[j], net.m_X[j + 1], net.m_Z[j + 1])) crossings++;
            float doubled = 0f;
            for (int i = 0; i < count; i++)
            {
                for (int j = 0; j < count; j++)
                {
                    if (Math.Abs(along[j] - along[i]) < 600f) continue;
                    if (Dist2(net.m_X[i], net.m_Z[i], net.m_X[j], net.m_Z[j]) < 60f) { doubled += i > 0 ? along[i] - along[i - 1] : 0f; break; }
                }
            }
            float water = 0f, waterGround = 0f;
            for (int i = 0; i + 1 < count; i++)
            {
                float len = along[i + 1] - along[i];
                for (int q = 0; q < 4; q++)
                {
                    float f = (q + 0.5f) / 4f;
                    float x = net.m_X[i] + (net.m_X[i + 1] - net.m_X[i]) * f, z = net.m_Z[i] + (net.m_Z[i + 1] - net.m_Z[i]) * f;
                    int cx = Math.Clamp((int)((x + 7168f) / cell), 0, n - 1), cz = Math.Clamp((int)((z + 7168f) / cell), 0, n - 1);
                    float g = Sample(res, x, z);
                    bool wet = res.m_WaterSurface[cz * n + cx] > g + 0.3f || g < req.m_SeaLevel - 0.3f;
                    if (wet)
                    {
                        water += len / 4f;
                        // At grade or in a cut over water: really in the water.
                        sbyte mode = net.m_Mode[f < 0.5f ? i : i + 1];
                        if (mode <= 0) waterGround += len / 4f;
                    }
                }
            }
            sb.Append($" | {net.m_Kind} {along[count - 1] / 1000f:F1} km: crosses itself {crossings}x, doubles back {doubled:F0} m, over water {water:F0} m ({waterGround:F0} m not on a bridge)");
        }
        return sb.ToString();
    }

    private static float Dist2(float x0, float z0, float x1, float z1) => (float)Math.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0));

    private static bool SegmentsCross(float ax, float az, float bx, float bz, float cx, float cz, float dx, float dz)
    {
        // Proper crossings only: collinear pieces never count (the cross-product sign test misfired on long straights).
        float rX = bx - ax, rZ = bz - az, sX = dx - cx, sZ = dz - cz;
        float den = rX * sZ - rZ * sX;
        float lens = (float)Math.Sqrt((rX * rX + rZ * rZ) * (sX * sX + sZ * sZ));
        if (Math.Abs(den) < 1e-4f * lens)
        {
            return false;
        }
        float t = ((cx - ax) * sZ - (cz - az) * sX) / den;
        float u = ((cx - ax) * rZ - (cz - az) * rX) / den;
        return t > 0f && t < 1f && u > 0f && u < 1f;
    }


    private static float DistanceToGround(GenRequest req, float x, float z)
    {
        float best = float.MaxValue;
        foreach (Constraint c in req.m_Constraints)
        {
            if (c.m_Kind != ConstraintKind.Ground) continue;
            best = Math.Min(best, MathF.Sqrt((c.m_X0 - x) * (c.m_X0 - x) + (c.m_Z0 - z) * (c.m_Z0 - z)));
            best = Math.Min(best, MathF.Sqrt((c.m_X1 - x) * (c.m_X1 - x) + (c.m_Z1 - z) * (c.m_Z1 - z)));
        }
        return best;
    }

    internal static float SamplePublic(GenResult res, float x, float z) => Sample(res, x, z);
    internal static int SpillCellsPublic(GenResult res, Func<float, float, bool> skip = null) => SpillCells(res, skip);
    /// <summary>MIX="sea=Island land=Mountainous river=FromALake lakes=Few": the Custom style's choices.</summary>
    private static void ApplyMix(GenRequest req)
    {
        foreach (string part in (Environment.GetEnvironmentVariable("MIX") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] kv = part.Split('=');
            if (kv.Length != 2) continue;
            if (kv[0] == "sea") req.m_Sea = Enum.Parse<SeaChoice>(kv[1], true);
            if (kv[0] == "land") req.m_Land = Enum.Parse<LandChoice>(kv[1], true);
            if (kv[0] == "river") req.m_River = Enum.Parse<RiverChoice>(kv[1], true);
            if (kv[0] == "lakes") req.m_Lakes = Enum.Parse<LakeChoice>(kv[1], true);
            if (kv[0] == "region") req.m_Region = Enum.Parse<RegionChoice>(kv[1], true);
            if (kv[0] == "streams") req.m_Streams = float.Parse(kv[1], CultureInfo.InvariantCulture);
        }
    }

    internal static GenRequest SyntheticRequestPublic() => SyntheticRequest();
    internal static GenRequest LoadRequestPublic(string path) => LoadRequest(path);

    private static float Sample(GenResult res, float x, float z)
    {
        int n = res.m_Resolution;
        int xi = Math.Clamp((int)((x + 7168f) / 14336f * n), 0, n - 1);
        int zi = Math.Clamp((int)((z + 7168f) / 14336f * n), 0, n - 1);
        return res.m_Heights[zi * n + xi];
    }

    /// <summary>A stand-in for a vanilla map: a highway with a bridge, a railway, a ship lane, 3x3 start tiles.</summary>
    private static GenRequest SyntheticRequest()
    {
        var req = new GenRequest { m_SeaLevel = 40f, m_MinHeight = 0f, m_MaxHeight = 4096f };
        AddPolyline(req, ConstraintKind.Ground, 12f, new[] { -7168f, -2000f, 45f, -4000f, -1400f, 55f, -900f, -330f, 70f });
        AddPolyline(req, ConstraintKind.Elevated, 12f, new[] { -900f, -330f, 70f, -400f, -170f, 72f });
        // The highway bridges the railway near x = 2200, as it would on a real map.
        AddPolyline(req, ConstraintKind.Ground, 12f, new[] { -400f, -170f, 72f, 1800f, 450f, 82f });
        AddPolyline(req, ConstraintKind.Elevated, 12f, new[] { 1800f, 450f, 82f, 2600f, 680f, 84f });
        AddPolyline(req, ConstraintKind.Ground, 12f, new[] { 2600f, 680f, 84f, 7168f, 1500f, 60f });
        AddPolyline(req, ConstraintKind.Ground, 6f, new[] { -7168f, 3000f, 50f, -1500f, 1800f, 62f, 3000f, 300f, 70f, 7168f, -1000f, 58f });
        AddPolyline(req, ConstraintKind.Water, 30f, new[] { 7168f, -6000f, 40f, 3000f, -3500f, 40f });
        const float tile = 14336f / 23f;
        float cx = -800f, cz = 600f;
        for (int i = -1; i <= 1; i++)
        {
            for (int j = -1; j <= 1; j++)
            {
                float x0 = cx + (i - 0.5f) * tile, z0 = cz + (j - 0.5f) * tile;
                req.m_StartAreas.Add(new[] { x0, z0, x0 + tile, z0, x0 + tile, z0 + tile, x0, z0 + tile });
            }
        }
        return req;
    }

    private static void AddPolyline(GenRequest req, ConstraintKind kind, float halfWidth, float[] pts)
    {
        for (int i = 0; i + 5 < pts.Length; i += 3)
        {
            float x0 = pts[i], z0 = pts[i + 1], y0 = pts[i + 2];
            float x1 = pts[i + 3], z1 = pts[i + 4], y1 = pts[i + 5];
            int steps = Math.Max(1, (int)(Math.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0)) / 100f));
            for (int s = 0; s < steps; s++)
            {
                float a = s / (float)steps, b = (s + 1) / (float)steps;
                req.m_Constraints.Add(new Constraint
                {
                    m_Kind = kind,
                    m_X0 = x0 + (x1 - x0) * a, m_Z0 = z0 + (z1 - z0) * a, m_Y0 = y0 + (y1 - y0) * a,
                    m_X1 = x0 + (x1 - x0) * b, m_Z1 = z0 + (z1 - z0) * b, m_Y1 = y0 + (y1 - y0) * b,
                    m_HalfWidth = halfWidth,
                });
            }
        }
    }

    /// <summary>Reads a request dumped by the mod (RandomMap-request.tsv) so an in-game base map can be replayed here.</summary>
    private static GenRequest LoadRequest(string path)
    {
        var req = new GenRequest();
        var ci = CultureInfo.InvariantCulture;
        foreach (string line in File.ReadAllLines(path))
        {
            string[] f = line.Split('\t');
            switch (f[0])
            {
                case "sea": req.m_SeaLevel = float.Parse(f[1], ci); break;
                case "range": req.m_MinHeight = float.Parse(f[1], ci); req.m_MaxHeight = float.Parse(f[2], ci); break;
                case "hilliness": req.m_Hilliness = float.Parse(f[1], ci); break;
                case "water": req.m_WaterAmount = float.Parse(f[1], ci); break;
                case "seg":
                    req.m_Constraints.Add(new Constraint
                    {
                        m_Kind = (ConstraintKind)Enum.Parse(typeof(ConstraintKind), f[1]),
                        m_X0 = float.Parse(f[2], ci), m_Z0 = float.Parse(f[3], ci), m_Y0 = float.Parse(f[4], ci),
                        m_X1 = float.Parse(f[5], ci), m_Z1 = float.Parse(f[6], ci), m_Y1 = float.Parse(f[7], ci),
                        m_HalfWidth = float.Parse(f[8], ci),
                    });
                    break;
                case "start":
                    var poly = new float[f.Length - 1];
                    for (int i = 1; i < f.Length; i++) poly[i - 1] = float.Parse(f[i], ci);
                    req.m_StartAreas.Add(poly);
                    break;
            }
        }
        return req;
    }

    // ------------------------------------------------------------------ rendering

    private static void Render(GenRequest req, GenResult res, string path)
    {
        const int P = 1024;
        const int W = P + 512;
        var img = new byte[W * P * 3];
        int f = res.m_Resolution / P;
        var h = new float[P * P];
        for (int z = 0; z < P; z++)
            for (int x = 0; x < P; x++)
                h[z * P + x] = res.m_Heights[(z * f) * res.m_Resolution + x * f];

        float sea = req.m_SeaLevel;
        float cell = 14336f / P;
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
        int f = res.m_Resolution / P;
        var h = new float[P * P];
        for (int z = 0; z < P; z++)
        {
            for (int x = 0; x < P; x++)
            {
                h[z * P + x] = res.m_Heights[(z * f) * res.m_Resolution + x * f];
            }
        }
        int hn = res.m_HydroResolution;
        float cell = 14336f / P;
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
        int f = res.m_Resolution / P;
        var h = new float[P * P];
        for (int z = 0; z < P; z++)
            for (int x = 0; x < P; x++)
                h[z * P + x] = res.m_Heights[(z * f) * res.m_Resolution + x * f];
        float cell = 14336f / P;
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
            int px = (int)((res.m_TreeX[i] + 7168f) / 14336f * P);
            int pz = (int)((res.m_TreeZ[i] + 7168f) / 14336f * P);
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

    private static int ToPx(float v) => (int)((v + 7168f) / 14336f * 1024f);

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

    private static uint[] s_Crc;

    private static uint Crc(byte[] data, uint crc)
    {
        if (s_Crc == null)
        {
            s_Crc = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                s_Crc[n] = c;
            }
        }
        foreach (byte b in data) crc = s_Crc[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static void WriteBE(byte[] b, int o, int v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }
}
