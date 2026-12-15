using System;
using System.Collections.Generic;
using System.Diagnostics;

/// <summary>Shared timing helpers for FloodBench and RouteBench.</summary>
internal static class BenchUtil
{
    public static double Median(List<double> v)
    {
        if (v == null || v.Count == 0) return 0.0;
        v.Sort();
        return v[v.Count / 2];
    }

    public static double Ms(Action a)
    {
        long t = Stopwatch.GetTimestamp();
        a();
        return (Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency;
    }
}
