using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RandomMap.Generation;

/// <summary>
/// `Preview routebench [reps=10] [Style:seed[:mix] ...]`: generates the maps, captures the inputs of every route Search
/// (TerrainGenerator.RouteCapture), then replays the ORIGINAL Dijkstra (TerrainGenerator.RouteRef) against the current
/// production path (RouteNew) K times (interleaved, median), compares cost[] (settled cells only after an early exit:
/// cost below the exit key) and parent[] bitwise, and prints per-search stats (settled/pushed/stale pops, max heap,
/// settled fraction at exit). Informational only.
/// </summary>
internal static class RouteBench
{
    private static readonly string[] kDefault =
    {
        "Custom:425620686:sea=Island,land=Mountainous,river=FromALake,lakes=Random,region=Random",
        "Mountains:444112816:region=Random",
        "Custom:784434597:sea=Coast,land=Flat,river=FlowingThrough,lakes=Many,region=Random",
        "Custom:767563798:sea=None,land=Mountainous,river=IntoALake,lakes=Few,region=Random",
        "RiverValley:507063439:region=Random,streams=2",
        "Surprise:343737272:region=Random,streams=0.5",
    };

    private static double Median(List<double> v) => BenchUtil.Median(v);
    private static double Ms(Action a) => BenchUtil.Ms(a);

    public static int Run(string[] args)
    {
        int reps = 10;
        bool verbose = false;
        var specs = new List<string>();
        foreach (string a in args.Skip(1))
        {
            if (a == "-v") verbose = true;
            else if (int.TryParse(a, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r)) reps = Math.Max(1, r);
            else specs.Add(a);
        }
        if (specs.Count == 0) specs.AddRange(kDefault);
        Console.WriteLine($"routebench: runtime {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, DOTNET_TieredCompilation={Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "(default)"}, reps {reps}, cpus {Environment.ProcessorCount}");
        Console.WriteLine("map\t#\tmode\tkind\told_ms\tnew_ms\tspeedup\tsettled\tpushed\tstale\tmaxheap\tnew_settled%\tidentical");
        int bad = 0;
        double totOld = 0, totNew = 0;
        var summary = new List<string>();
        foreach (string s in specs)
        {
            MapSpec spec = MapSpec.Parse(s);
            var caps = new List<TerrainGenerator.RouteInput>();
            TerrainGenerator.RouteCapture = c => { lock (caps) caps.Add(c); };
            try
            {
                TerrainGenerator.Generate(spec.BuildRequest(MapSpecOptions.Sweep(null)));
            }
            finally
            {
                TerrainGenerator.RouteCapture = null;
            }
            string label = s.Length > 22 ? s.Substring(0, 22) : s;
            double mapOld = 0, mapNew = 0;
            long mapSettled = 0, mapNewSettled = 0;
            int idx = 0;
            foreach (var c in caps)
            {
                int n = TerrainGenerator.kRouteCellsTotal;
                idx++;
                var cO = new float[n]; var pO = new int[n];
                float[] cN = null; int[] pN = null;
                RouteScratch keep = null;
                var stO = new TerrainGenerator.RouteBenchStats();
                var stN = new TerrainGenerator.RouteBenchStats();
                var tOld = new List<double>();
                var tNew = new List<double>();
                for (int r = -2; r < reps; r++)
                {
                    double a = Ms(() => TerrainGenerator.RouteRef.Search(c, cO, pO, r == -2 ? stO : null));
                    if (keep != null) { TerrainGenerator.RouteDone(c, keep); keep = null; }
                    RouteScratch last = null;
                    double b = Ms(() => last = TerrainGenerator.RouteNew(c, r == -2 ? stN : null));
                    keep = last; cN = last.m_Cost; pN = last.m_Parent;
                    if (r >= 0) { tOld.Add(a); tNew.Add(b); }
                }
                float exit = stN.m_ExitKey;
                bool same = true;
                for (int i = 0; i < n && same; i++)
                {
                    if (cO[i] < exit)
                    {
                        same = BitConverter.SingleToInt32Bits(cO[i]) == BitConverter.SingleToInt32Bits(cN[i]) && pO[i] == pN[i];
                    }
                }
                if (float.IsPositiveInfinity(exit))
                {
                    for (int i = 0; i < n && same; i++)
                    {
                        same = BitConverter.SingleToInt32Bits(cO[i]) == BitConverter.SingleToInt32Bits(cN[i]) && pO[i] == pN[i];
                    }
                }
                TerrainGenerator.RouteDone(c, keep);
                if (!same) bad++;
                double mo = Median(tOld), mn = Median(tNew);
                mapOld += mo; mapNew += mn;
                mapSettled += stO.m_Settled; mapNewSettled += stN.m_Settled > 0 ? stN.m_Settled : stO.m_Settled;
                if (verbose)
                {
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t{2}{3}\t{4}\t{5:F1}\t{6:F1}\t{7:F2}x\t{8}\t{9}\t{10}\t{11}\t{12:F0}\t{13}",
                        label, idx, c.m_Mode, c.m_Rail4 ? "r" : "", c.m_Kind, mo, mn, mo / Math.Max(1e-9, mn),
                        stO.m_Settled, stO.m_Pushed, stO.m_Stale, stO.m_MaxHeap,
                        stN.m_Settled > 0 ? 100.0 * stN.m_Settled / Math.Max(1, stO.m_Settled) : 100.0,
                        same ? "yes" : "NO"));
                }
            }
            var rail4 = caps.Where(x => x.m_Rail4).ToArray();
            if (rail4.Length > 1)
            {
                var tSeq = new List<double>(); var tPar = new List<double>();
                for (int r = -2; r < reps; r++)
                {
                    double a = Ms(() => TerrainGenerator.RouteRailGroup(rail4, false));
                    double b = Ms(() => TerrainGenerator.RouteRailGroup(rail4, true));
                    if (r >= 0) { tSeq.Add(a); tPar.Add(b); }
                }
                double mSeq = Median(tSeq), mPar = Median(tPar);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0}\trail group of {1}: sequential {2:F1} ms, parallel {3:F1} ms, {4:F2}x (search part only)",
                    label, rail4.Length, mSeq, mPar, mSeq / Math.Max(1e-9, mPar)));
            }
            totOld += mapOld; totNew += mapNew;
            summary.Add($"{label}\tsearches {caps.Count}\told {mapOld:F1} ms\tnew {mapNew:F1} ms\t{mapOld / Math.Max(1e-9, mapNew):F2}x\tsettled {mapSettled}\tnew settled {100.0 * mapNewSettled / Math.Max(1, mapSettled):F0}%");
        }
        Console.WriteLine("-- per map (sum of per-search medians)");
        foreach (string l in summary) Console.WriteLine(l);
        Console.WriteLine($"TOTAL old {totOld:F1} ms, new {totNew:F1} ms, {totOld / Math.Max(1e-9, totNew):F2}x");
        Console.WriteLine(bad == 0 ? "ALL IDENTICAL" : $"MISMATCH in {bad} searches");
        return bad == 0 ? 0 : 1;
    }
}
