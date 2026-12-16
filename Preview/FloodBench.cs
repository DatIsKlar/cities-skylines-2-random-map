using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RandomMap.Generation;

/// <summary>
/// `Preview floodbench [reps=20] [Style:seed[:mix] ...]`: generates the maps, captures the inputs of the three priority floods
/// (Erosion DrainGrid, TraceRiver, Hydrology) through TerrainGenerator.FloodCapture, then times the original MinHeap versions
/// (TerrainGenerator.FloodRef) against the current kernels (median of reps, interleaved), compares the outputs element-wise
/// (parent[]/acc[] for the breach floods, filled[] for the fill) and counts tie pops of the breach floods.
/// Informational only; no effect on sweeps (the hook is null there).
/// </summary>
internal static class FloodBench
{
    private static readonly string[] kDefault =
    {
        "Island:563876322:region=Random,streams=2",
        "RiverValley:507063439:region=Random,streams=2",
        "Mountains:444112816:region=Random",
        "Custom:597480578:sea=None,land=Hilly,river=FromTheHills,lakes=Few,region=Random",
    };

    private static double Median(List<double> v) => BenchUtil.Median(v);
    private static double Ms(Action a) => BenchUtil.Ms(a);

    public static int Run(string[] args)
    {
        int reps = 20;
        var specs = new List<string>();
        foreach (string a in args.Skip(1))
        {
            if (int.TryParse(a, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r)) reps = Math.Max(1, r);
            else specs.Add(a);
        }
        if (specs.Count == 0) specs.AddRange(kDefault);
        Console.WriteLine($"floodbench: runtime {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, tiered compilation env DOTNET_TieredCompilation={Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "(default)"}, reps {reps}");
        Console.WriteLine("map\tflood\told_ms\tnew_ms\tspeedup\tidentical\tpops\tties\ttie%\tpeakheap\tbucket_ms\tbk_speedup_vs_new\tbk_speedup_vs_old\tparent_diff\tparent_diff%\tacc_max_rel\tacc_mean_rel");
        int bad = 0;
        var sumOld = new Dictionary<string, double>();
        var sumNew = new Dictionary<string, double>();
        var sumBk = new Dictionary<string, double>();
        foreach (string s in specs)
        {
            MapSpec spec = MapSpec.Parse(s);
            var caps = new List<TerrainGenerator.FloodInput>();
            TerrainGenerator.FloodCapture = c => { lock (caps) caps.Add(c); };
            try
            {
                TerrainGenerator.Generate(spec.BuildRequest(MapSpecOptions.Sweep(null)));
            }
            finally
            {
                TerrainGenerator.FloodCapture = null;
            }
            string label = s.Length > 28 ? s.Substring(0, 28) : s;
            var nameCount = new Dictionary<string, int>();
            foreach (var c in caps)
            {
                nameCount.TryGetValue(c.m_Name, out int idx);
                nameCount[c.m_Name] = idx + 1;
                // Only "erosion" is always numbered ("erosion#1"); any other repeated case name starts at "#2".
                string name = c.m_Name + (idx > 0 || c.m_Name == "erosion" ? "#" + (idx + 1) : "");
                int n = c.m_N;
                var tOld = new List<double>();
                var tNew = new List<double>();
                bool same = true;
                string bucketCols = "";
                long pops = 0, ties = 0;
                int peak = 0;
                if (c.m_Filled == null)
                {
                    int[] pO = null, aO = null, pN = null, aN = null;
                    for (int r = -2; r < reps; r++)
                    {
                        double a = Ms(() => TerrainGenerator.FloodRef.Breach(c.m_H, n, c.m_NegSeeds, out pO, out aO));
                        double b = Ms(() => TerrainGenerator.FloodRef.NewBreach(c.m_H, n, c.m_NegSeeds, out pN, out aN));
                        if (r >= 0) { tOld.Add(a); tNew.Add(b); }
                    }
                    same = pO.AsSpan().SequenceEqual(pN) && aO.AsSpan().SequenceEqual(aN);
                    // bucket queue (flag bucket-flood): time and difference to the exact heap result
                    var tBk = new List<double>();
                    int[] pB = null, aB = null;
                    for (int r = -2; r < reps; r++)
                    {
                        double b = Ms(() => TerrainGenerator.FloodRef.NewBucket(c.m_H, n, c.m_NegSeeds, out pB, out aB));
                        if (r >= 0) tBk.Add(b);
                    }
                    int pdiff = 0;
                    double accMax = 0, accSum = 0;
                    for (int i = 0; i < pN.Length; i++)
                    {
                        if (pN[i] != pB[i]) pdiff++;
                        int denom = Math.Max(aN[i], aB[i]);
                        double rel = denom > 0 ? Math.Abs(aN[i] - aB[i]) / (double)denom : 0.0; // symmetric, 0..1
                        accSum += rel;
                        if (rel > accMax) accMax = rel;
                    }
                    double mb = Median(tBk);
                    sumBk[c.m_Name] = sumBk.GetValueOrDefault(c.m_Name) + mb;
                    bucketCols = string.Format(CultureInfo.InvariantCulture, "\t{0:F1}\t{1:F2}x\t{2:F2}x\t{3}\t{4:F2}\t{5:F3}\t{6:F5}",
                        mb, Median(tNew) / Math.Max(1e-9, mb), Median(tOld) / Math.Max(1e-9, mb), pdiff, 100.0 * pdiff / pN.Length, accMax, accSum / pN.Length);
                    TerrainGenerator.FloodRef.CountTies(c.m_H, n, c.m_NegSeeds, out pops, out ties, out peak);
                }
                else
                {
                    bucketCols = "\t-\t-\t-\t-\t-\t-\t-"; // no bucket run for fills: pad to the header's 17 columns
                    float[] fO = null, fN = null;
                    for (int r = -2; r < reps; r++)
                    {
                        var f1 = (float[])c.m_Filled.Clone(); var d1 = (bool[])c.m_Done.Clone();
                        var f2 = (float[])c.m_Filled.Clone(); var d2 = (bool[])c.m_Done.Clone();
                        double a = Ms(() => TerrainGenerator.FloodRef.Fill(c.m_H, f1, d1, n));
                        double b = Ms(() => TerrainGenerator.FloodRef.NewFill(c.m_H, f2, d2, n));
                        fO = f1; fN = f2;
                        if (r >= 0) { tOld.Add(a); tNew.Add(b); }
                    }
                    // bit-exact, including the sign of zero
                    same = fO.Length == fN.Length;
                    for (int i = 0; same && i < fO.Length; i++) same = BitConverter.SingleToInt32Bits(fO[i]) == BitConverter.SingleToInt32Bits(fN[i]);
                }
                if (!same) bad++;
                double mo = Median(tOld), mn = Median(tNew);
                string key = c.m_Name;
                sumOld[key] = sumOld.GetValueOrDefault(key) + mo;
                sumNew[key] = sumNew.GetValueOrDefault(key) + mn;
                string tie = c.m_Filled == null ? $"{pops}\t{ties}\t{100.0 * ties / Math.Max(1, pops):F2}\t{peak}" : "-\t-\t-\t-";
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t{2:F1}\t{3:F1}\t{4:F2}x\t{5}\t{6}{7}",
                    label, name, mo, mn, mo / Math.Max(1e-9, mn), same ? "yes" : "NO", tie, bucketCols));
            }
        }
        foreach (string k in sumOld.Keys)
        {
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "TOTAL {0}: old {1:F1} ms, new {2:F1} ms, {3:F2}x",
                k, sumOld[k], sumNew[k], sumOld[k] / Math.Max(1e-9, sumNew[k]))
                + (sumBk.ContainsKey(k) ? string.Format(CultureInfo.InvariantCulture, ", bucket {0:F1} ms, {1:F2}x vs old", sumBk[k], sumOld[k] / Math.Max(1e-9, sumBk[k])) : ""));
        }
        Console.WriteLine(bad == 0 ? "ALL IDENTICAL" : $"MISMATCH in {bad} floods");
        return bad == 0 ? 0 : 1;
    }
}
