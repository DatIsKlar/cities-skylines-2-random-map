using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using RandomMap.Generation;

// Routing diagnostic (Preview only, never part of a result or a cache entry):
// RANDOMMAP_ROUTEDIAG=1 makes the generator keep its route grids (GenResult.m_RouteDiag) and the sweep (cache bypassed) calls
// RouteDiag after Detect for each map that has a routing finding. RANDOMMAP_ROUTEDIAG_OUT=<file> receives the rows (tab separated,
// first column the row type: BRIDGE, WATER, PILLAR; the header of each type is written once as "#TYPE\tcolumns").
internal static partial class Sweep
{
    private static readonly object s_RouteDiagLock = new object();

    private static readonly string[] kRouteDiagKinds =
    {
        "rail-mostly-bridge", "rail-tall-bridge", "rail-along-water", "road-tall-bridge", "rail-pillar-on-road", "rail-in-water", "road-mostly-bridge",
        "road-in-water", "road-along-water",
    };

    internal static void RouteDiagRun(GenRequest req, GenResult res, string style, int seed, IReadOnlyList<(string kind, string detail)> findings)
    {
        string outFile = Environment.GetEnvironmentVariable("RANDOMMAP_ROUTEDIAG_OUT");
        if (string.IsNullOrEmpty(outFile) || res.m_RouteDiag == null)
        {
            return;
        }
        var kinds = findings.Select(f => f.kind).Where(k => kRouteDiagKinds.Contains(k)).Distinct().ToList();
        if (kinds.Count == 0)
        {
            return;
        }
        var rows = new List<string>();
        string id = $"{style}\t{seed}\t{res.m_Recipe}";
        foreach (string netName in new[] { "rail", "road" })
        {
            PlannedNet net = res.m_Planned.Find(p => p.m_Kind == (netName == "rail" ? PlannedKind.Rail : PlannedKind.Road));
            if (net == null) { continue; }
            string have = string.Join("+", kinds.Where(k => k.StartsWith(netName + "-")).Select(k => k.Substring(netName.Length + 1)));
            if (have.Length == 0) { continue; }
            if (kinds.Contains(netName + "-mostly-bridge") || kinds.Contains(netName + "-tall-bridge"))
            {
                rows.AddRange(RouteDiagBridge(req, res, net, id, netName, have));
            }
            foreach (string wk in new[] { "-in-water", "-along-water" })
            {
                if (kinds.Contains(netName + wk))
                {
                    string det = findings.First(f => f.kind == netName + wk).detail;
                    rows.Add(RouteDiagWater(req, res, net, id, netName, wk.Substring(1), det));
                }
            }
        }
        if (kinds.Contains("rail-pillar-on-road"))
        {
            rows.Add(RouteDiagPillar(res, id));
        }
        lock (s_RouteDiagLock)
        {
            File.AppendAllLines(outFile, rows);
        }
    }

    private const float kDiagHalf = GenRequest.kPlayableHalf;
    // Thresholds of this report (the wet test is Sweep.kWetPlanned; the pillar and in-water ones repeat the sweep detectors).
    private const float kDiagClear = 12f;          // planning-clearance edge (m) of the bridge buckets and the "deep" tall-point class
    private const float kDiagTrackAbove = 0.5f;    // a tunnel-mode point counts as at grade when its track is within this of the water (Sweep.cs in-water detector)
    private const float kDiagWideWater = 150f;     // water wider than this (m) is a lake, not a river
    private const float kDiagRiverNear = 40f;      // a point is on a river when it is within half-width + this of the river line
    private const float kDiagPillarOnRoad = 22f;   // Sweep.cs rail-pillar-on-road distance (m)
    private const float kDiagPillarClear = 32f;    // distance (m) MovePillarsOffRoad slides a pillar to

    private static string F(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    private static int RouteCell(RouteDiagData d, float x, float z)
    {
        float cell = 2f * kDiagHalf / d.m_N;
        int cx = Math.Clamp((int)((x + kDiagHalf) / cell), 0, d.m_N - 1), cz = Math.Clamp((int)((z + kDiagHalf) / cell), 0, d.m_N - 1);
        return cz * d.m_N + cx;
    }

    private static bool RouteNear(RouteDiagData d, bool[] grid, float x, float z, int r)
    {
        int c = RouteCell(d, x, z), cx = c % d.m_N, cz = c / d.m_N;
        for (int dz = -r; dz <= r; dz++)
            for (int dx = -r; dx <= r; dx++)
            {
                int ax = cx + dx, az = cz + dz;
                if (ax >= 0 && az >= 0 && ax < d.m_N && az < d.m_N && grid[az * d.m_N + ax]) { return true; }
            }
        return false;
    }

    // ---- bridges
    // Every bridge piece (both ends mode 1, not undersea) is cut into quarter samples; per sample: deck height, planning ground
    // (m_Y - sea - m_Elevation, linear between the points: the ground the profile was fitted to), final ground (the result's heights).
    // Cause, first match: river (an end flagged over-river, or a river cell on the route grid), hollow (route grid hollow >= 0.3 m, m_RouteWet),
    // wetX (final water under the deck that the router did not know), shallow (<= 12 m over planning ground and <= 12 m over final),
    // shallowLowered (<= 12 m over planning but > 12 m over final: the ground was lowered after routing), deep (> 12 m over planning).
    private static List<string> RouteDiagBridge(GenRequest req, GenResult res, PlannedNet net, string id, string netName, string have)
    {
        RouteDiagData d = res.m_RouteDiag;
        float sea = req.m_SeaLevel;
        int n = res.m_HydroResolution;
        float hcell = 2f * kDiagHalf / n;
        int count = net.Count;
        var along = new float[count];
        for (int i = 1; i < count; i++) { along[i] = along[i - 1] + D(net.m_X[i - 1], net.m_Z[i - 1], net.m_X[i], net.m_Z[i]); }
        float total = along[count - 1];
        float hollowLakeWet = 0f, hollowLakeDry = 0f, hollowShallowH = 0f, hollowLe12 = 0f;
        float len = 0f, tunnel = 0f, bridge = 0f, river = 0f, hollow = 0f, wetX = 0f, shallow = 0f, shallowLow = 0f, deep = 0f;
        float e10 = 0f, e12 = 0f, e12dry = 0f, low3 = 0f, raised3 = 0f, second = 0f;
        var bins = new float[5]; // planning clearance 4-12, 12-20, 20-35, 35-60, > 60
        float maxP = 0f, maxF = 0f;
        for (int i = 0; i + 1 < count; i++)
        {
            float sl = along[i + 1] - along[i];
            len += sl;
            if (net.m_Mode[i] == -1 && net.m_Mode[i + 1] == -1 && !net.m_UnderSea[i] && !net.m_UnderSea[i + 1]) { tunnel += sl; }
            if (!(net.m_Mode[i] == 1 && net.m_Mode[i + 1] == 1)) { continue; }
            bridge += sl;
            for (int q = 0; q < 4; q++)
            {
                float f = (q + 0.5f) / 4f, w = sl / 4f;
                float x = net.m_X[i] + (net.m_X[i + 1] - net.m_X[i]) * f, z = net.m_Z[i] + (net.m_Z[i + 1] - net.m_Z[i]) * f;
                float deck = net.m_Y[i] + (net.m_Y[i + 1] - net.m_Y[i]) * f;
                float gP = (net.m_Y[i] - net.m_Elevation[i]) + ((net.m_Y[i + 1] - net.m_Elevation[i + 1]) - (net.m_Y[i] - net.m_Elevation[i])) * f;
                float gF = Program.SamplePublic(res, x, z) - sea;
                gP -= sea;
                deck -= sea;
                float bP = deck - gP, bF = deck - gF;
                int rc = RouteCell(d, x, z);
                int cx = Math.Clamp((int)((x + kDiagHalf) / hcell), 0, n - 1), cz = Math.Clamp((int)((z + kDiagHalf) / hcell), 0, n - 1);
                bool finalWet = res.m_WaterSurface[cz * n + cx] > Program.SamplePublic(res, x, z) + kWetPlanned;
                bool isRiver = net.m_OverRiver[i] || net.m_OverRiver[i + 1] || d.m_River[rc];
                bool isHollow = !isRiver && d.m_Wet[rc];
                bool isWetX = !isRiver && !isHollow && finalWet;
                if (isRiver) river += w;
                else if (isHollow) { hollow += w; if (d.m_Lake[rc]) { if (finalWet) hollowLakeWet += w; else hollowLakeDry += w; } else hollowShallowH += w; if (bP <= kDiagClear) hollowLe12 += w; }
                else if (isWetX) wetX += w;
                else if (bP <= kDiagClear) { if (bF <= kDiagClear) shallow += w; else shallowLow += w; }
                else deep += w;
                if (bP <= 10f) e10 += w;
                if (bP <= kDiagClear) e12 += w;
                if (bP <= kDiagClear && !isRiver && !isHollow) e12dry += w;
                if (gP - gF >= 3f) low3 += w;
                if (gF - gP >= 3f) raised3 += w;
                bins[bP <= kDiagClear ? 0 : bP <= 20f ? 1 : bP <= 35f ? 2 : bP <= 60f ? 3 : 4] += w;
                if ((along[i] + along[i + 1]) * 0.5f > total * 0.5f) { second += w; }
                maxP = Math.Max(maxP, bP);
                if (bF > maxF) { maxF = bF; }
            }
        }
        // The tall point itself, as Stats sees it (deck over final ground at a bridge point): planning ground there and the span around it.
        float tallF = 0f, tallP = 0f, tallLow = 0f, tallSpan = 0f;
        string tallClass = "-";
        int tallI = -1;
        for (int i = 0; i < count; i++)
        {
            if (net.m_Mode[i] == 1 && !net.m_UnderSea[i])
            {
                float bF = net.m_Y[i] - Program.SamplePublic(res, net.m_X[i], net.m_Z[i]);
                if (bF > tallF) { tallF = bF; tallI = i; }
            }
        }
        if (tallI >= 0)
        {
            tallP = net.m_Elevation[tallI];
            tallLow = net.m_Y[tallI] - net.m_Elevation[tallI] - Program.SamplePublic(res, net.m_X[tallI], net.m_Z[tallI]);
            int a = tallI, b = tallI;
            while (a > 0 && net.m_Mode[a - 1] == 1) { a--; }
            while (b < count - 1 && net.m_Mode[b + 1] == 1) { b++; }
            tallSpan = along[b] - along[a];
            int rc = RouteCell(d, net.m_X[tallI], net.m_Z[tallI]);
            tallClass = net.m_OverRiver[tallI] || d.m_River[rc] ? "river" : d.m_Wet[rc] ? "hollow" : tallP > kDiagClear ? "deep" : "shallow";
        }
        float shareNow = bridge / Math.Max(1f, len);
        float shareAfter12 = (bridge - e12dry) / Math.Max(1f, len);
        var sb = new StringBuilder();
        sb.Append("BRIDGE\t").Append(id).Append('\t').Append(netName).Append('\t').Append(have)
            .Append('\t').Append(F(len)).Append('\t').Append(F(bridge)).Append('\t').Append(F(tunnel))
            .Append('\t').Append(F(river)).Append('\t').Append(F(hollow)).Append('\t').Append(F(wetX)).Append('\t').Append(F(shallow))
            .Append('\t').Append(F(shallowLow)).Append('\t').Append(F(deep))
            .Append('\t').Append(F(e10)).Append('\t').Append(F(e12)).Append('\t').Append(F(e12dry))
            .Append('\t').Append(F(low3)).Append('\t').Append(F(raised3)).Append('\t').Append(F(second))
            .Append('\t').Append(string.Join(",", bins.Select(F)))
            .Append('\t').Append(shareNow.ToString("0.00", CultureInfo.InvariantCulture)).Append('\t').Append(shareAfter12.ToString("0.00", CultureInfo.InvariantCulture))
            .Append('\t').Append(F(maxP)).Append('\t').Append(F(maxF))
            .Append('\t').Append(F(tallF)).Append('\t').Append(F(tallP)).Append('\t').Append(F(tallLow)).Append('\t').Append(F(tallSpan)).Append('\t').Append(tallClass)
            .Append('\t').Append(tallI >= 0 && total > 0f ? (along[tallI] / total).ToString("0.00", CultureInfo.InvariantCulture) : "-")
            .Append('\t').Append(F(hollowLakeWet)).Append('\t').Append(F(hollowLakeDry)).Append('\t').Append(F(hollowShallowH)).Append('\t').Append(F(hollowLe12));
        return new List<string> { sb.ToString() };
    }

    // ---- water
    private static string RouteDiagWater(GenRequest req, GenResult res, PlannedNet net, string id, string netName, string what, string detail)
    {
        RouteDiagData d = res.m_RouteDiag;
        float sea = req.m_SeaLevel;
        int n = res.m_HydroResolution;
        float hcell = 2f * kDiagHalf / n;
        int count = net.Count;
        var along = new float[count];
        for (int i = 1; i < count; i++) { along[i] = along[i - 1] + D(net.m_X[i - 1], net.m_Z[i - 1], net.m_X[i], net.m_Z[i]); }
        // The detector's quarter samples.
        var xs = new List<float>(); var zs = new List<float>(); var ws = new List<float>(); var st = new List<bool>(); var gr = new List<bool>();
        var hps = new List<float>(); var modes = new List<int>();
        for (int i = 0; i + 1 < count; i++)
        {
            float sl = along[i + 1] - along[i];
            for (int q = 0; q < 4; q++)
            {
                float f = (q + 0.5f) / 4f;
                float x = net.m_X[i] + (net.m_X[i + 1] - net.m_X[i]) * f, z = net.m_Z[i] + (net.m_Z[i + 1] - net.m_Z[i]) * f;
                if (Math.Abs(x) > kDiagHalf - 30f || Math.Abs(z) > kDiagHalf - 30f) { continue; }
                int at = f < 0.5f ? i : i + 1;
                bool tunnel = net.m_UnderSea[at] || (net.m_Covered != null && net.m_Covered[at]);
                int cx = Math.Clamp((int)((x + kDiagHalf) / hcell), 0, n - 1), cz = Math.Clamp((int)((z + kDiagHalf) / hcell), 0, n - 1);
                float g = Program.SamplePublic(res, x, z);
                bool wet = (res.m_WaterSurface[cz * n + cx] > g + kWetPlanned || g < sea - kWetPlanned) && !tunnel;
                float trackY = net.m_Y[i] + (net.m_Y[i + 1] - net.m_Y[i]) * f;
                bool atGrade = wet && (net.m_Mode[at] == 0 || (net.m_Mode[at] < 0 && trackY < res.m_WaterSurface[cz * n + cx] + kDiagTrackAbove));
                xs.Add(x); zs.Add(z); ws.Add(sl / 4f); st.Add(wet); gr.Add(atGrade); modes.Add(net.m_Mode[at]);
                hps.Add((net.m_Y[i] - net.m_Elevation[i]) + ((net.m_Y[i + 1] - net.m_Elevation[i + 1]) - (net.m_Y[i] - net.m_Elevation[i])) * f - sea);
            }
        }
        // The stretch: in-water = every at-grade wet sample; along-water = the wet run that ends at the reported end point.
        var pick = new List<int>();
        if (what == "in-water")
        {
            for (int s = 0; s < xs.Count; s++) { if (gr[s]) { pick.Add(s); } }
        }
        else
        {
            int e = detail.LastIndexOf('(');
            int close = e >= 0 ? detail.IndexOf(')', e + 1) : -1;
            string[] ep = e >= 0 && close > e ? detail.Substring(e + 1, close - e - 1).Split(',') : Array.Empty<string>();
            if (ep.Length >= 2
                && float.TryParse(ep[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float ex)
                && float.TryParse(ep[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float ez))
            {
                int best = -1; float bd = float.MaxValue;
                for (int s = 0; s < xs.Count; s++)
                {
                    float dd = D(xs[s], zs[s], ex, ez);
                    if (st[s] && dd < bd) { bd = dd; best = s; }
                }
                for (int s = best; s >= 0 && st[s]; s--) { pick.Add(s); }
            }
        }
        // Buckets: final water type x what the router knew.
        float mTot = 0f, finSea = 0f, finRiver = 0f, finLake = 0f;
        float kSea = 0f, kRiver = 0f, kLake = 0f, kWet = 0f, kNone = 0f, nonePlanHollow = 0f, noneLowered = 0f, noneNear = 0f;
        float onBridge = 0f, lakeKnown = 0f, lakeUnknown = 0f, lakeUnkPlanHollow = 0f, lakeUnkLowered = 0f, lakeUnkNear = 0f;
        float rvLake = 0f, rvWet = 0f, rvNone = 0f, rvNonePlan = 0f, rvNoneLow = 0f, rvNoneNear = 0f;
        float lowMax = 0f, wSum = 0f, wideM = 0f, cosSum = 0f, cosM = 0f;
        foreach (int s in pick)
        {
            float w = ws[s];
            mTot += w;
            if (modes[s] == 1) { onBridge += w; }
            float g = Program.SamplePublic(res, xs[s], zs[s]);
            int cx = Math.Clamp((int)((xs[s] + kDiagHalf) / hcell), 0, n - 1), cz = Math.Clamp((int)((zs[s] + kDiagHalf) / hcell), 0, n - 1);
            float wsRel = res.m_WaterSurface[cz * n + cx] - sea;
            int rc = RouteCell(d, xs[s], zs[s]);
            bool seaFinal = g < sea - kWetPlanned;
            float dr = float.MaxValue, hw = 0f;
            int kk = 0; // the nearest river-line point
            if (res.m_RiverLineX != null)
            {
                for (int k = 0; k < res.m_RiverLineX.Length; k++)
                {
                    float dd = D(xs[s], zs[s], res.m_RiverLineX[k], res.m_RiverLineZ[k]);
                    if (dd < dr) { dr = dd; kk = k; hw = res.m_RiverLineHalfWidth != null ? res.m_RiverLineHalfWidth[k] : 0f; }
                }
            }
            // Width of the water here (smallest of the four straight-through extents, hydrology cells): a river is narrow, a lake is not.
            float width = float.MaxValue;
            for (int dir = 0; dir < 4; dir++)
            {
                float ddx = dir == 0 ? 1f : dir == 1 ? 0f : dir == 2 ? 0.7071f : -0.7071f, ddz = dir == 0 ? 0f : dir == 1 ? 1f : 0.7071f, ext = 0f;
                for (int sgn = -1; sgn <= 1; sgn += 2)
                {
                    float t = 0f;
                    for (; t < 600f; t += hcell)
                    {
                        float px = xs[s] + sgn * ddx * t, pz = zs[s] + sgn * ddz * t;
                        int ax = Math.Clamp((int)((px + kDiagHalf) / hcell), 0, n - 1), az = Math.Clamp((int)((pz + kDiagHalf) / hcell), 0, n - 1);
                        float pg = Program.SamplePublic(res, px, pz);
                        if (!(res.m_WaterSurface[az * n + ax] > pg + kWetPlanned || pg < sea - kWetPlanned)) { break; }
                    }
                    ext += t;
                }
                width = Math.Min(width, ext);
            }
            wSum += width * w;
            if (width > kDiagWideWater) { wideM += w; }
            bool riverFinal = !seaFinal && width <= kDiagWideWater && dr < hw + kDiagRiverNear;
            if (!seaFinal && dr < hw + kDiagRiverNear && res.m_RiverLineX != null)
            {
                // Direction of the line against the river there.
                int k0 = Math.Max(0, kk - 2), k1 = Math.Min(res.m_RiverLineX.Length - 1, kk + 2);
                float rx = res.m_RiverLineX[k1] - res.m_RiverLineX[k0], rz = res.m_RiverLineZ[k1] - res.m_RiverLineZ[k0];
                int s0 = Math.Max(0, s - 3), s1 = Math.Min(xs.Count - 1, s + 3);
                float lx = xs[s1] - xs[s0], lz = zs[s1] - zs[s0];
                float ll = (float)Math.Sqrt(lx * lx + lz * lz) * (float)Math.Sqrt(rx * rx + rz * rz);
                if (ll > 1e-3f) { cosSum += Math.Abs(lx * rx + lz * rz) / ll * w; cosM += w; }
            }
            int wetRad = Math.Max(1, (int)Math.Round(112f / (2f * kDiagHalf / d.m_N)));
            if (seaFinal) finSea += w; else if (riverFinal) finRiver += w; else finLake += w;
            bool known = true;
            if (d.m_H[rc] < 0.5f) kSea += w;
            else if (d.m_River[rc])
            {
                kRiver += w;
                // A river cell inside a wide water body: does the grid also know the hollow (lake / shallow hollow) there?
                if (d.m_Lake[rc]) rvLake += w; else if (d.m_Wet[rc]) rvWet += w;
                else
                {
                    rvNone += w;
                    if (hps[s] <= wsRel) rvNonePlan += w; else rvNoneLow += w;
                    if (RouteNear(d, d.m_Wet, xs[s], zs[s], wetRad)) rvNoneNear += w;
                }
            }
            else if (d.m_Lake[rc]) kLake += w;
            else if (d.m_Wet[rc]) kWet += w;
            else
            {
                known = false;
                kNone += w;
                bool planHollow = hps[s] <= wsRel;
                bool near = RouteNear(d, d.m_Wet, xs[s], zs[s], wetRad);
                if (planHollow) nonePlanHollow += w; else noneLowered += w;
                if (near) noneNear += w;
                lowMax = Math.Max(lowMax, hps[s] - (g - sea));
            }
            if (!seaFinal && !riverFinal)
            {
                if (known) lakeKnown += w;
                else
                {
                    lakeUnknown += w;
                    if (hps[s] <= wsRel) lakeUnkPlanHollow += w; else lakeUnkLowered += w;
                    if (RouteNear(d, d.m_Wet, xs[s], zs[s], wetRad)) lakeUnkNear += w;
                }
            }
        }
        return "WATER\t" + id + "\t" + netName + "\t" + what + "\t" + string.Join("\t", new[]
        {
            mTot, onBridge, finSea, finRiver, finLake, kSea, kRiver, kLake, kWet, kNone, nonePlanHollow, noneLowered, noneNear,
            lakeKnown, lakeUnknown, lakeUnkPlanHollow, lakeUnkLowered, lakeUnkNear, lowMax, wSum / Math.Max(1f, mTot), wideM, cosM > 0f ? cosSum / cosM : -1f, rvLake, rvWet, rvNone, rvNonePlan, rvNoneLow, rvNoneNear,
        }.Select(F));
    }

    // ---- pillar on the avenue
    private static string RouteDiagPillar(GenResult res, string id)
    {
        PlannedNet rail = res.m_Planned.Find(p => p.m_Kind == PlannedKind.Rail);
        PlannedNet road = res.m_Planned.Find(p => p.m_Kind == PlannedKind.Road);
        if (rail == null || road == null) { return "PILLAR\t" + id + "\trail\t0\t"; }
        float RoadDist(float x, float z)
        {
            float best = float.MaxValue;
            for (int j = 0; j + 1 < road.Count; j++) { best = Math.Min(best, SegDist(x, z, road.m_X[j], road.m_Z[j], road.m_X[j + 1], road.m_Z[j + 1])); }
            return best;
        }
        var parts = new List<string>();
        int bad = 0;
        for (int i = 0; i < rail.Count; i++)
        {
            if (rail.m_Mode[i] != 1 || RoadDist(rail.m_X[i], rail.m_Z[i]) >= kDiagPillarOnRoad) { continue; }
            bad++;
            string why;
            float need = float.NaN, roomA = float.NaN, roomB = float.NaN;
            if (i == 0 || i == rail.Count - 1)
            {
                why = "line-end";
            }
            else
            {
                float dx = rail.m_X[i + 1] - rail.m_X[i - 1], dz = rail.m_Z[i + 1] - rail.m_Z[i - 1];
                float l = Math.Max(1f, (float)Math.Sqrt(dx * dx + dz * dz));
                dx /= l; dz /= l;
                roomA = 0.7f * D(rail.m_X[i], rail.m_Z[i], rail.m_X[i + 1], rail.m_Z[i + 1]);
                roomB = 0.7f * D(rail.m_X[i], rail.m_Z[i], rail.m_X[i - 1], rail.m_Z[i - 1]);
                // Shortest slide per side (up to 600 m) that clears the avenue by 32 m, as MovePillarsOffRoad measures it; the slide works
                // if either side clears within its room.
                float needP = float.NaN, needN = float.NaN;
                for (float shift = 8f; shift <= 600f && (float.IsNaN(needP) || float.IsNaN(needN)); shift += 4f)
                {
                    if (float.IsNaN(needP) && RoadDist(rail.m_X[i] + shift * dx, rail.m_Z[i] + shift * dz) >= kDiagPillarClear) { needP = shift; }
                    if (float.IsNaN(needN) && RoadDist(rail.m_X[i] - shift * dx, rail.m_Z[i] - shift * dz) >= kDiagPillarClear) { needN = shift; }
                }
                need = Math.Min(float.IsNaN(needP) ? 9999f : needP, float.IsNaN(needN) ? 9999f : needN);
                bool fits = (!float.IsNaN(needP) && needP <= roomA) || (!float.IsNaN(needN) && needN <= roomB);
                why = need >= 9999f ? "never-clears" : !fits ? "gap-too-short" : "slide-fits(other)";
                parts.Add($"sides +{F(needP)}/room {F(roomA)}, -{F(needN)}/room {F(roomB)}");
            }
            bool nbrBridge = (i > 0 && rail.m_Mode[i - 1] == 1) || (i + 1 < rail.Count && rail.m_Mode[i + 1] == 1);
            parts.Add($"pt{i}/{rail.Count}:{why}:dist {F(RoadDist(rail.m_X[i], rail.m_Z[i]))}:need {F(need)}:room {F(roomA)}/{F(roomB)}:nbrBridge {nbrBridge}:elev {F(rail.m_Elevation[i])}");
        }
        return "PILLAR\t" + id + "\trail\t" + bad + "\t" + string.Join(" | ", parts);
    }

    internal static void RouteDiagHeaders(string outFile)
    {
        File.WriteAllLines(outFile, new[]
        {
            "#BRIDGE\tstyle\tseed\trecipe\tnet\tfindings\tlen\tbridge\ttunnel\triver\thollow\twetX\tshallow\tshallowLowered\tdeep\te10\te12\te12dry\tlow3\traised3\tsecondHalf\tbins(4-12,12-20,20-35,35-60,>60 over planning)\tshare\tshareAfter12dry\tmaxOverPlan\tmaxOverFinal\ttallOverFinal\ttallElevPlan\ttallLowering\ttallSpan\ttallClass\ttallAlong\thollowLakeWet\thollowLakeDry\thollowShallow\thollowLe12",
            "#WATER\tstyle\tseed\trecipe\tnet\tkind\tmetres\tonBridge\tfinalSea\tfinalRiver\tfinalLake\tknownSea\tknownRiver\tknownLake\tknownWetOnly\tunknown\tunkPlanHollow\tunkLowered\tunkNearKnown\tlakeKnown\tlakeUnknown\tlakeUnkPlanHollow\tlakeUnkLowered\tlakeUnkNear\tmaxLowering\tmeanWidth\twideM\tcosVsRiver\triverCellAlsoLake\triverCellAlsoWet\triverCellNoHollow\triverNoHollowPlanHollow\triverNoHollowLowered\triverNoHollowNearKnown",
            "#PILLAR\tstyle\tseed\trecipe\tnet\tpoints\tdetails",
        });
    }
}
