using System;
using System.Collections.Generic;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        // ------------------------------------------------------------------ geometry and profile

        private const float kBridgeSeaClear = Cs2Contract.kBridgeSeaClear, kBridgeRiverClear = Cs2Contract.kBridgeRiverClear;
        private const float kRoadCrossNear = 45f, kRoadCrossUnder = Cs2Contract.kRoadCrossUnder, kRoadCrossOver = Cs2Contract.kRoadCrossOver;
        private const float kModeBridgeElev = Cs2Contract.kModeBridgeElev, kModeCutElev = Cs2Contract.kModeCutElev, kModeSeaCutElev = Cs2Contract.kModeSeaCutElev;

        /// <summary>Cells -> smooth polyline with a height profile.</summary>
        private PlannedNet BuildNet(PlannedKind kind, List<int> cells, bool toEdge, int tunnelFromCell = -1, bool fromEdge = false, int anchor = -1,
            bool startAtGrade = false, PlannedNet crossing = null)
        {
            if (cells == null || cells.Count < 2)
            {
                return null;
            }
            CellsToPolyline(cells, toEdge, fromEdge, anchor, tunnelFromCell, out List<float> xs, out List<float> zs, out float anchorX, out float anchorZ, out float portalX, out float portalZ);
            if (!SmoothAndResamplePlan(kind, xs, zs, anchor, tunnelFromCell))
            {
                return null;
            }
            ComputeNetProfile(kind, xs, zs, toEdge, fromEdge, startAtGrade, crossing, anchorX, anchorZ, portalX, portalZ,
                out float[] ground, out float[] along, out float[] riverUnder, out float[] y, out float coastAlong);
            return AssemblePlannedNet(kind, xs, zs, ground, along, riverUnder, y, coastAlong);
        }

        private static void CellsToPolyline(List<int> cells, bool toEdge, bool fromEdge, int anchor, int tunnelFromCell,
            out List<float> xs, out List<float> zs, out float anchorX, out float anchorZ, out float portalX, out float portalZ)
        {
            int n = kRouteRes;
            xs = new List<float>();
            zs = new List<float>();
            foreach (int c in cells)
            {
                xs.Add(-kHalf + (c % n + 0.5f) * kRouteCell);
                zs.Add(-kHalf + (c / n + 0.5f) * kRouteCell);
            }
            anchorX = anchor >= 0 ? xs[anchor] : float.NaN;
            anchorZ = anchor >= 0 ? zs[anchor] : float.NaN;
            if (toEdge && xs.Count > 0)
            {
                // Put the last point exactly on the map edge, where the game makes it an outside connection.
                int last = cells[cells.Count - 1];
                SnapToEdge(xs, zs, xs.Count - 1, Side(last));
            }
            if (fromEdge && xs.Count > 0)
            {
                SnapToEdge(xs, zs, 0, Side(cells[0]));
            }
            portalX = tunnelFromCell >= 0 && tunnelFromCell < xs.Count ? xs[tunnelFromCell] : float.NaN;
            portalZ = tunnelFromCell >= 0 && tunnelFromCell < zs.Count ? zs[tunnelFromCell] : float.NaN;
        }

        private bool SmoothAndResamplePlan(PlannedKind kind, List<float> xs, List<float> zs, int anchor, int tunnelFromCell)
        {
            // The grid path is a staircase: straighten it first, then round the corners.
            if (kind == PlannedKind.Rail || kind == PlannedKind.Road && tunnelFromCell < 0)
            {
                bool rail = kind == PlannedKind.Rail;
                int straights = StringPull(xs, zs, anchor, rail);
                Simplify(xs, zs, 30f);
                float radius = rail ? 900f : 350f;
                float minRadius = rail ? 300f : 60f;
                int merged = MergeTightCorners(xs, zs, minRadius, rail);
                int shrunk = Fillet(xs, zs, radius, minRadius);
                Log($"{(rail ? "railway" : "avenue")}: {straights} straight stretches, curves of {minRadius:F0}-{radius:F0} m radius" +
                    (shrunk > 0 ? $", {shrunk} tightened to stay out of water" : "") + (merged > 0 ? $", {merged} cramped corners merged" : ""));
            }
            else
            {
                Simplify(xs, zs, kind == PlannedKind.Ship ? 120f : 45f);
                for (int s = 0; s < 4; s++)
                {
                    Chaikin(xs, zs);
                }
            }
            // Nothing a net does lies outside the map; a point that does is a broken curve (see Fillet).
            int outside = 0, clamped = 0;
            float badX = 0f, badZ = 0f;
            for (int i = 0; i < xs.Count; i++)
            {
                bool broken = float.IsNaN(xs[i]) || float.IsNaN(zs[i])
                    || Math.Abs(xs[i]) > kHalf + 50f || Math.Abs(zs[i]) > kHalf + 50f;
                if (broken)
                {
                    if (outside == 0)
                    {
                        badX = xs[i];
                        badZ = zs[i];
                    }
                    outside++;
                }
                else if (Math.Abs(xs[i]) > kHalf + 1f || Math.Abs(zs[i]) > kHalf + 1f)
                {
                    clamped++;
                    xs[i] = Clamp(xs[i], -kHalf, kHalf);
                    zs[i] = Clamp(zs[i], -kHalf, kHalf);
                }
            }
            if (outside > 0)
            {
                Log($"{kind}: BROKEN CURVE: {outside} point(s) NaN or far off the map, first ({badX:E1},{badZ:E1}); connection not built");
                return false;
            }
            if (clamped > 0)
            {
                Log($"{kind}: {clamped} point(s) just off the map put back on it");
            }
            int loops = CutPolylineLoops(xs, zs);
            if (loops > 0)
            {
                Log($"{kind}: cut out {loops} loop(s) where the smoothed line crossed itself");
            }
            float spacing = kind == PlannedKind.Rail ? 90f : kind == PlannedKind.Ship ? 150f : kind == PlannedKind.Power ? 120f : 70f;
            Resample(xs, zs, spacing);
            if (kind == PlannedKind.Rail || kind == PlannedKind.Road)
            {
                int eased = RelaxTightCurves(xs, zs, kind == PlannedKind.Rail ? 280f : 55f, guardWater: kind == PlannedKind.Road);
                if (eased > 0)
                {
                    Log($"{kind}: eased {eased} point(s) of too tight curves");
                }
            }
            return true;
        }

        private void ComputeNetProfile(PlannedKind kind, List<float> xs, List<float> zs, bool toEdge, bool fromEdge,
            bool startAtGrade, PlannedNet crossing, float anchorX, float anchorZ, float portalX, float portalZ,
            out float[] ground, out float[] along, out float[] riverUnder, out float[] y, out float coastAlong)
        {
            int count = xs.Count;
            ground = new float[count];
            along = new float[count];
            for (int i = 0; i < count; i++)
            {
                ground[i] = PlanGround(xs[i], zs[i]);
                along[i] = i == 0 ? 0f : along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }

            // Both ends of every piece crossing a river are bridge points, checked along the whole piece.
            riverUnder = new float[count];
            Array.Fill(riverUnder, float.NaN);
            if (kind == PlannedKind.Road || kind == PlannedKind.Rail)
            {
                for (int i = 0; i + 1 < count; i++)
                {
                    float rs = RiverAlong(xs[i], zs[i], xs[i + 1], zs[i + 1]);
                    if (!float.IsNaN(rs))
                    {
                        riverUnder[i] = float.IsNaN(riverUnder[i]) ? rs : Math.Max(riverUnder[i], rs);
                        riverUnder[i + 1] = float.IsNaN(riverUnder[i + 1]) ? rs : Math.Max(riverUnder[i + 1], rs);
                    }
                }
            }

            y = new float[count];
            coastAlong = float.MaxValue;
            switch (kind)
            {
                case PlannedKind.Ship:
                    for (int i = 0; i < count; i++) y[i] = 0f;
                    break;
                case PlannedKind.Power:
                    for (int i = 0; i < count; i++) y[i] = ground[i];
                    break;
                case PlannedKind.Road:
                case PlannedKind.Rail:
                default:
                {
                    float grade = kind == PlannedKind.Rail ? kRailMaxGrade : kRoadMaxGrade;
                    float window = kind == PlannedKind.Rail ? kRailWindow : kRoadWindow;
                    if (float.IsNaN(portalX))
                    {
                        float anchorAlong = -1f;
                        if (!float.IsNaN(anchorX))
                        {
                            float best = float.MaxValue;
                            for (int i = 0; i < count; i++)
                            {
                                float d = Dist(xs[i], zs[i], anchorX, anchorZ);
                                if (d < best)
                                {
                                    best = d;
                                    anchorAlong = along[i];
                                }
                            }
                        }
                        y = OptimalProfile(xs, zs, along, grade, 25f, fromEdge || startAtGrade, toEdge, out float profileCost, crossing, anchorAlong);
                        if (float.IsPositiveInfinity(profileCost))
                        {
                            y = OptimalProfile(xs, zs, along, grade, 25f, startAtGrade, false, out _, crossing, anchorAlong);
                            Log($"{kind}: the edge cannot be reached at ground level within the grade");
                        }
                        for (int i = 0; i < count; i++)
                        {
                            if (!float.IsNaN(riverUnder[i]))
                            {
                                y[i] = Math.Max(y[i], riverUnder[i] + kBridgeRiverClear);
                            }
                        }
                        ClampGradeUp(y, along, grade);
                        break;
                    }
                    // Re-anchor island tunnel portal on the post-smoothing polyline by nearest vertex to (portalX, portalZ).
                    float tunnelStartLen = 0f;
                    float bestPortalD = float.MaxValue;
                    for (int i = 0; i < count; i++)
                    {
                        float d = Dist(xs[i], zs[i], portalX, portalZ);
                        if (d < bestPortalD)
                        {
                            bestPortalD = d;
                            tunnelStartLen = along[i];
                        }
                    }
                    int lastLand = 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (ground[i] >= kRouteWaterH)
                        {
                            lastLand = i;
                        }
                        else if (along[i] >= tunnelStartLen - 100f)
                        {
                            break;
                        }
                    }
                    if (lastLand >= 2)
                    {
                        // Phase 11b: run OptimalProfile on the island road's land leg so steep island ridges are
                        // tunnelled instead of bridged 60-100 m over valleys, then dive into the undersea tunnel.
                        var lxs = xs.GetRange(0, lastLand + 1);
                        var lzs = zs.GetRange(0, lastLand + 1);
                        var lalong = new float[lastLand + 1];
                        Array.Copy(along, lalong, lastLand + 1);
                        float[] ly = OptimalProfile(lxs, lzs, lalong, grade, 25f, true, true, out float lpc);
                        if (float.IsPositiveInfinity(lpc))
                        {
                            ly = OptimalProfile(lxs, lzs, lalong, grade, 25f, true, false, out _);
                        }
                        for (int i = 0; i <= lastLand; i++)
                        {
                            y[i] = ly[i];
                            if (!float.IsNaN(riverUnder[i]))
                            {
                                y[i] = Math.Max(y[i], riverUnder[i] + kBridgeRiverClear);
                            }
                        }
                        for (int i = lastLand + 1; i < count; i++)
                        {
                            y[i] = Math.Max(ground[i], 0f);
                        }
                        coastAlong = TunnelProfile(y, ground, along, riverUnder, along[lastLand]);
                        ClampGrade(y, along, grade);
                        break;
                    }
                    var target = new float[count];
                    for (int i = 0; i < count; i++)
                    {
                        target[i] = Math.Max(ground[i], 0f);
                    }
                    Smooth(target, along, window);
                    for (int i = 0; i < count; i++)
                    {
                        y[i] = ground[i] < kRouteWaterH ? Math.Max(target[i], kBridgeSeaClear) : target[i];
                        if (!float.IsNaN(riverUnder[i]))
                        {
                            y[i] = Math.Max(y[i], riverUnder[i] + kBridgeRiverClear);
                        }
                    }
                    coastAlong = TunnelProfile(y, ground, along, riverUnder, along[lastLand]);
                    ClampGrade(y, along, grade);
                    break;
                }
            }
        }

        private PlannedNet AssemblePlannedNet(PlannedKind kind, List<float> xs, List<float> zs, float[] ground,
            float[] along, float[] riverUnder, float[] y, float coastAlong)
        {
            var net = new PlannedNet { m_Kind = kind };
            int count = xs.Count;
            for (int i = 0; i < count; i++)
            {
                float e = y[i] - ground[i];
                bool underSea = along[i] > coastAlong;
                bool overRiver = !float.IsNaN(riverUnder[i]) && !underSea;
                // Keep shallow cuts (0..-8.5 m above sea + 1.5 m) at grade so TerrainFitting carves gentle grassy
                // cuttings instead of CS2's concrete retaining-wall sunken trenches; keep near-sea cuts in mode -1
                // so RoutingConstraints covers them as tunnels instead of digging below sea level.
                float cutElev = y[i] < 1.5f ? kModeSeaCutElev : kModeCutElev;
                sbyte mode = kind == PlannedKind.Ship || kind == PlannedKind.Power ? (sbyte)0
                    : underSea ? (sbyte)-1
                    : overRiver || e > kModeBridgeElev ? (sbyte)1
                    : e < cutElev ? (sbyte)-1
                    : (sbyte)0;
                net.m_X.Add(xs[i]);
                net.m_Z.Add(zs[i]);
                net.m_Y.Add(y[i] + m_Req.m_SeaLevel);
                net.m_NaturalGround.Add(NaturalCtrlHeight(xs[i], zs[i]) + m_Req.m_SeaLevel);
                net.m_Elevation.Add(e);
                net.m_Mode.Add(mode);
                net.m_UnderSea.Add(underSea);
                net.m_OverRiver.Add(overRiver);
            }
            return net;
        }

        /// <summary>
        /// The track's heights: the cheapest profile within the grade, by dynamic programming over heights (samples
        /// every ~25 m, height steps of half the per-sample grade). Per metre: at grade free; low embankments and cuts
        /// grow with height squared; a bridge (over 4 m) costs a fixed amount plus height, a tunnel (from ~9 m deep) a
        /// fixed amount; rivers and sea are bridged with clearance.
        /// </summary>
        private float[] OptimalProfile(List<float> xs, List<float> zs, float[] along, float grade, float spacing,
            bool startAtGrade, bool endAtGrade, out float totalCost, PlannedNet crossing = null, float atGradeAlong = -1f) =>
            OptimalProfile(xs, zs, along, grade, spacing, startAtGrade, endAtGrade, out totalCost, out _, out _, crossing, atGradeAlong);

        private float[] OptimalProfile(List<float> xs, List<float> zs, float[] along, float grade, float spacing,
            bool startAtGrade, bool endAtGrade, out float totalCost, out float bridgeLen, out float maxBridgeH,
            PlannedNet crossing = null, float atGradeAlong = -1f)
        {
            const int k = 2;
            bool railProfile = grade < 0.03f;
            bridgeLen = 0f;
            maxBridgeH = 0f;
            int count = xs.Count;
            if (count < 2 || along[count - 1] <= 1e-3f)
            {
                totalCost = float.PositiveInfinity;
                var flat = new float[count];
                for (int i = 0; i < count; i++) flat[i] = PlanGround(xs[i], zs[i]);
                return flat;
            }
            float total = along[count - 1];
            // At most 8000 samples (200 km at 25 m), so a broken line cannot make a huge table (see Fillet).
            int m = Math.Max(2, Math.Min(8000, (int)Math.Ceiling(total / spacing) + 1));
            float step = total / (m - 1);
            var g = new float[m];
            var minY = new float[m];
            var sea = new bool[m];
            // Where the line meets the avenue (within 45 m): the road's height, which the track must clear by 9 m above
            // or 12 m below. (Lifting afterwards with grade-limited ramps made huge viaducts.)
            var roadAt = new float[m];
            float lo = float.MaxValue, hi = float.MinValue;
            int seg = 0;
            for (int j = 0; j < m; j++)
            {
                float s = j * step;
                while (seg < count - 2 && along[seg + 1] < s)
                {
                    seg++;
                }
                float len = along[seg + 1] - along[seg];
                float f = len > 1e-3f ? Clamp((s - along[seg]) / len, 0f, 1f) : 0f;
                float x = xs[seg] + (xs[seg + 1] - xs[seg]) * f, z = zs[seg] + (zs[seg + 1] - zs[seg]) * f;
                g[j] = PlanGround(x, z);
                roadAt[j] = float.NaN;
                if (crossing != null && DistanceTo(crossing, x, z, out float roadY) < kRoadCrossNear)
                {
                    roadAt[j] = roadY - m_Req.m_SeaLevel;
                }
                minY[j] = float.MinValue;
                if (g[j] < kRouteWaterH)
                {
                    sea[j] = true;
                    minY[j] = kBridgeSeaClear;
                }
                float rs = ChannelSurfaceAt(x, z, 30f);
                if (!float.IsNaN(rs))
                {
                    minY[j] = Math.Max(minY[j], rs + kBridgeRiverClear);
                }
                float ll = RouteLakeLevelAt(x, z);
                if (ll > g[j] + 0.2f)
                {
                    minY[j] = Math.Max(minY[j], ll + 6f);
                }
                lo = Math.Min(lo, g[j]);
                hi = Math.Max(hi, Math.Max(g[j], minY[j]));
            }
            lo -= 30f;
            hi += 30f;
            float q = step * grade / k;
            int levels = (int)Math.Ceiling((hi - lo) / q) + 1;
            // The station beside the town (the railway's via point) at ground level too.
            int atGradeJ = atGradeAlong >= 0f ? (int)Math.Round(Clamp(atGradeAlong / step, 0f, m - 1)) : -1;

            float Cost(int j, float y)
            {
                if (y < minY[j] || y > roadAt[j] - kRoadCrossUnder && y < roadAt[j] + kRoadCrossOver)
                {
                    return float.PositiveInfinity;
                }
                // An outside connection leaves the map at ground level, not deep in a tunnel.
                if ((j == 0 && startAtGrade || j == m - 1 && endAtGrade || j == atGradeJ) && Math.Abs(y - Math.Max(g[j], minY[j])) > 1.5f)
                {
                    return float.PositiveInfinity;
                }
                // Non-undersea routes never excavate submarine cuttings below sea + 1.5 m on dry land
                // (eliminates shore-flooding cuts without needing artificial cover lifts).
                if (!sea[j] && y < 1.5f && y < g[j] - 1.5f)
                {
                    return float.PositiveInfinity;
                }
                if (sea[j])
                {
                    return 6f + 0.05f * y;
                }
                float e = y - g[j];
                if (minY[j] > float.MinValue)
                {
                    return 5f + 0.08f * Math.Max(0f, e);
                }
                if (e >= 0f)
                {
                    // RailBridgeLimitCost supersedes TunnelCrossBridgeCost for rail: it already embeds a steeper
                    // kRtcFrom quadratic plus an extra penalty above 35 m (E2).
                    if (railProfile && e > 4f)
                    {
                        return RailBridgeLimitCost(e);
                    }
                    // Viaduct piers grow with height squared; with a gentle cost the profile crossed basins high up
                    // instead of tunnelling lower.
                    if (e > kRtcFrom)
                    {
                        // Extra bridge cost above kRtcFrom m so the crossover with tunnels moves down from ~35 m.
                        return TunnelCrossBridgeCost(e, railProfile);
                    }
                    return e <= 4f ? 0.22f * e * e : BridgeCostPerMetre(e);
                }
                if (railProfile)
                {
                    // Land tunnels require >= kMinRockCover (13.5 m) of existing Stage-A rock (zero roof lifting).
                    // Price the awkward -7.5..-13.5 m open-trench zone above tunnel cost so DP stays at grade on low hills
                    // and dives cleanly past -13.5 m through mountain ridges.
                    if (e <= -Cs2Contract.kMinRockCover) return 6.8f - 0.004f * e;
                    return Math.Min(0.22f * e * e, 11.5f);
                }
                if (e <= -Cs2Contract.kMinRockCover) return 8f - 0.005f * e;
                return Math.Min(0.22f * e * e, 12.5f);
            }

            var cost = new float[levels];
            var next = new float[levels];
            var from = new sbyte[m * levels];
            for (int l = 0; l < levels; l++)
            {
                cost[l] = Cost(0, lo + l * q) * step * 0.5f;
            }
            for (int j = 1; j < m; j++)
            {
                float w = j == m - 1 ? step * 0.5f : step;
                for (int l = 0; l < levels; l++)
                {
                    float best = float.PositiveInfinity;
                    int bd = 0;
                    for (int d = -k; d <= k; d++)
                    {
                        int pl = l + d;
                        if (pl < 0 || pl >= levels)
                        {
                            continue;
                        }
                        // A little for every change of height, so the line does not saw up and down for nothing.
                        float c = cost[pl] + 0.02f * Math.Abs(d);
                        if (c < best)
                        {
                            best = c;
                            bd = d;
                        }
                    }
                    next[l] = best + Cost(j, lo + l * q) * w;
                    from[j * levels + l] = (sbyte)bd;
                }
                float[] t = cost;
                cost = next;
                next = t;
            }
            int bl = 0;
            for (int l = 1; l < levels; l++)
            {
                if (cost[l] < cost[bl])
                {
                    bl = l;
                }
            }
            totalCost = cost[bl];
            var yd = new float[m];
            var sd = new float[m];
            if (float.IsPositiveInfinity(totalCost))
            {
                // Infeasible DP: fall back to ground/clearance elevation instead of a flat underground tunnel at lo.
                for (int j = 0; j < m; j++)
                {
                    yd[j] = Math.Max(g[j], minY[j]);
                    sd[j] = j * step;
                }
            }
            else
            {
                for (int j = m - 1; j >= 0; j--)
                {
                    yd[j] = lo + bl * q;
                    sd[j] = j * step;
                    if (j > 0)
                    {
                        bl += from[j * levels + bl];
                    }
                }
            }
            // Round off the corners between grades a little (the steps are whole multiples of the height step), then
            // re-enforce sea/river bridge clearance so smoothing cannot dip decks into water.
            Smooth(yd, sd, 60f);
            ClampGrade(yd, sd, grade);
            bool lifted = false;
            for (int j = 0; j < m; j++)
            {
                if (minY[j] > yd[j])
                {
                    yd[j] = minY[j];
                    lifted = true;
                }
            }
            if (lifted)
            {
                ClampGradeUp(yd, sd, grade);
            }
            for (int j = 0; j < m; j++)
            {
                float eH = yd[j] - g[j];
                if (eH > kModeBridgeElev)
                {
                    bridgeLen += step;
                    if (eH > maxBridgeH) maxBridgeH = eH;
                }
            }

            var y = new float[count];
            for (int i = 0; i < count; i++)
            {
                float fj = Clamp(along[i] / step, 0f, m - 1);
                int j0 = Math.Min((int)fj, m - 2);
                y[i] = yd[j0] + (yd[j0 + 1] - yd[j0]) * (fj - j0);
            }
            return y;
        }

        /// <summary>
        /// Island road: from 450 m before the coast it descends at 5 % to 35 m below sea level and stays there to the
        /// edge. Island shelves drop far faster than a road can, so the seabed along the tunnel is raised to 10 m above
        /// it instead (m_UnderSea -> tunnel constraint with 10 m cover).
        /// </summary>
        private const float kSeaTunnelDepth = -35f;

        private static float TunnelProfile(float[] y, float[] ground, float[] along, float[] riverUnder, float coastLen)
        {
            int count = y.Length;
            // Guarantee the island road is already cleanly underground (<= -14 m) BEFORE reaching the shoreline
            // (coastLen), descending backward inland at 6% without ever lifting land above its planned ground profile.
            // If that backward descent would pull an earlier ocean strait or inland river below bridge clearance, move
            // coastLen back to the dry shore before it so the tunnel dives cleanly under instead of submerging a bridge.
            const float kCoastTunnelY = -14f;
            for (int iter = 0; iter < 6; iter++)
            {
                bool moved = false;
                for (int i = count - 1; i >= 0; i--)
                {
                    if (along[i] >= coastLen) continue;
                    float ceil = kCoastTunnelY + 0.06f * (coastLen - along[i]);
                    bool wetSea = ground[i] < kRouteWaterH && ceil < kBridgeSeaClear;
                    bool wetRiv = !float.IsNaN(riverUnder[i]) && ceil < riverUnder[i] + kBridgeRiverClear;
                    if (wetSea || wetRiv)
                    {
                        int j = i - 1;
                        while (j > 0 && (ground[j] < kRouteWaterH || !float.IsNaN(riverUnder[j]))) j--;
                        if (along[j] < coastLen)
                        {
                            coastLen = along[j];
                            moved = true;
                        }
                        break;
                    }
                }
                if (!moved) break;
            }
            for (int i = 0; i < count; i++)
            {
                if (along[i] <= coastLen)
                {
                    float inlandCeiling = kCoastTunnelY + 0.06f * (coastLen - along[i]);
                    y[i] = Math.Min(y[i], inlandCeiling);
                }
                else
                {
                    float seaRamp = kCoastTunnelY - 0.06f * (along[i] - coastLen);
                    y[i] = Math.Max(seaRamp, kSeaTunnelDepth);
                }
            }
            return coastLen;
        }

        /// <summary>The highest river surface within 30 m of a straight piece (sampled every 10 m), or NaN.</summary>
        private float RiverAlong(float x0, float z0, float x1, float z1)
        {
            float best = float.NaN;
            int steps = Math.Max(1, (int)(Dist(x0, z0, x1, z1) / 10f));
            for (int k = 0; k <= steps; k++)
            {
                float f = k / (float)steps;
                float rs = ChannelSurfaceAt(x0 + (x1 - x0) * f, z0 + (z1 - z0) * f, 30f);
                if (!float.IsNaN(rs) && !(rs <= best))
                {
                    best = rs;
                }
            }
            return best;
        }

        private static float RemoveLoops(List<int> cells, ref int anchor) => RemoveLoops(cells, ref anchor, out _);

        /// <summary>
        /// Where a grid path comes back within 112 m of where it was 650+ m earlier along the path, the part between is a
        /// loop or spur: cut out, the path goes straight across. Returns the arc length (m) removed; anchor moves with the cut.
        /// </summary>
        private static float RemoveLoops(List<int> cells, ref int anchor, out int removedCells)
        {
            int n = kRouteRes;
            int closeCells = Math.Max(1, (int)Math.Round(112f / kRouteCell));
            removedCells = 0;
            float removedLen = 0f;
            for (int i = 0; i < cells.Count; i++)
            {
                int ix = cells[i] % n, iz = cells[i] / n;
                float runLen = 0f;
                int px = ix, pz = iz;
                for (int k = i + 1; k < cells.Count; k++)
                {
                    int kx = cells[k] % n, kz = cells[k] / n;
                    int dx = kx - px, dz = kz - pz;
                    runLen += (float)Math.Sqrt(dx * dx + dz * dz) * kRouteCell;
                    px = kx; pz = kz;
                }
                float backLen = runLen;
                for (int j = cells.Count - 1; j > i + 1; j--)
                {
                    if (backLen < 650f)
                    {
                        break;
                    }
                    int jx = cells[j] % n, jz = cells[j] / n;
                    if (Math.Max(Math.Abs(jx - ix), Math.Abs(jz - iz)) <= closeCells)
                    {
                        int count = j - i - 1;
                        cells.RemoveRange(i + 1, count);
                        removedCells += count;
                        removedLen += backLen;
                        if (anchor > i && anchor < j)
                        {
                            anchor = i;
                        }
                        else if (anchor >= j)
                        {
                            anchor -= count;
                        }
                        break;
                    }
                    int pj = cells[j - 1];
                    int dx = jx - pj % n, dz = jz - pj / n;
                    backLen -= (float)Math.Sqrt(dx * dx + dz * dz) * kRouteCell;
                }
            }
            return removedLen;
        }

        /// <summary>
        /// Where the smoothed line crosses itself, the loop between is cut out and the line runs straight through the
        /// crossing. Returns the loops removed.
        /// </summary>
        private static int CutPolylineLoops(List<float> xs, List<float> zs)
        {
            int cut = 0;
            bool found = true;
            while (found && cut < 50)
            {
                found = false;
                for (int i = 0; i + 1 < xs.Count && !found; i++)
                {
                    for (int j = xs.Count - 2; j > i + 1; j--)
                    {
                        if (!SegmentIntersection(xs[i], zs[i], xs[i + 1], zs[i + 1], xs[j], zs[j], xs[j + 1], zs[j + 1], out float px, out float pz))
                        {
                            continue;
                        }
                        xs.RemoveRange(i + 1, j - i);
                        zs.RemoveRange(i + 1, j - i);
                        xs.Insert(i + 1, px);
                        zs.Insert(i + 1, pz);
                        cut++;
                        found = true;
                        break;
                    }
                }
            }
            return cut;
        }

        private static bool SegmentIntersection(float ax, float az, float bx, float bz, float cx, float cz, float dx, float dz, out float px, out float pz)
        {
            px = pz = 0f;
            float rX = bx - ax, rZ = bz - az, sX = dx - cx, sZ = dz - cz;
            float den = rX * sZ - rZ * sX;
            if (Math.Abs(den) < 1e-6f)
            {
                return false;
            }
            float t = ((cx - ax) * sZ - (cz - az) * sX) / den;
            float u = ((cx - ax) * rZ - (cz - az) * rX) / den;
            if (t <= 0f || t >= 1f || u <= 0f || u >= 1f)
            {
                return false;
            }
            px = ax + rX * t;
            pz = az + rZ * t;
            return true;
        }

        /// <summary>
        /// Final pass on the resampled line: wherever three neighbours bend tighter than minRadius, the middle one
        /// moves halfway to its neighbours' midpoint, repeated until none do (max 300 rounds), so a kink spreads into a
        /// curve. Ends stay put. Returns the points moved.
        /// </summary>
        private int RelaxTightCurves(List<float> xs, List<float> zs, float minRadius, bool guardWater)
        {
            var touched = new HashSet<int>();
            for (int round = 0; round < 300; round++)
            {
                bool any = false;
                for (int i = 1; i + 1 < xs.Count; i++)
                {
                    float ax = xs[i - 1], az = zs[i - 1], bx = xs[i], bz = zs[i], cx = xs[i + 1], cz = zs[i + 1];
                    float a = Dist(bx, bz, cx, cz), b = Dist(ax, az, cx, cz), c = Dist(ax, az, bx, bz);
                    float area2 = Math.Abs((bx - ax) * (cz - az) - (bz - az) * (cx - ax));
                    if (area2 < 1e-3f || a * b * c / (2f * area2) >= minRadius)
                    {
                        continue;
                    }
                    float nx = 0.5f * bx + 0.25f * (ax + cx);
                    float nz = 0.5f * bz + 0.25f * (az + cz);
                    if (guardWater && !Unbuildable(bx, bz) && Unbuildable(nx, nz))
                    {
                        continue;
                    }
                    xs[i] = nx;
                    zs[i] = nz;
                    touched.Add(i);
                    any = true;
                }
                if (!any)
                {
                    break;
                }
            }
            return touched.Count;
        }

        private static void SnapToEdge(List<float> xs, List<float> zs, int i, int side)
        {
            // The game makes a node exactly on the map edge an outside connection.
            switch (side)
            {
                case 0: xs[i] = -kHalf; break;
                case 1: xs[i] = kHalf; break;
                case 2: zs[i] = -kHalf; break;
                case 3: zs[i] = kHalf; break;
            }
        }

        private const float kRailCutFill = 10f;
        private const float kRoadCutFill = 6f;

        /// <summary>
        /// Greedy line of sight over the grid path: from each kept point, jump to the farthest later point whose
        /// straight line is no worse than the path between them (RouteStats). Never past the anchor. Uses prefix sums
        /// for O(1) path water/town/bank/taken bounds so 512x512 paths stay fast. Returns the straight count.
        /// </summary>
        private int StringPull(List<float> xs, List<float> zs, int anchor, bool rail)
        {
            int last = xs.Count - 1;
            if (last < 2)
            {
                return last;
            }
            // Precompute prefix sums in one pass along the original path (matching MeasureRoute's q = k == 0 ? 0 : 1
            // sampling so interior vertices are never double-counted).
            const float step = 28f;
            var prefWater = new float[xs.Count];
            var prefTown = new float[xs.Count];
            var prefBank = new float[xs.Count];
            var prefTaken = new float[xs.Count];
            for (int k = 0; k < last; k++)
            {
                float len = Dist(xs[k], zs[k], xs[k + 1], zs[k + 1]);
                int pieces = Math.Max(1, (int)Math.Ceiling(len / step));
                float w = len / pieces;
                float sw = 0f, st = 0f, sb = 0f, sk = 0f;
                for (int q = (k == 0 ? 0 : 1); q <= pieces; q++)
                {
                    float f = q / (float)pieces;
                    float x = xs[k] + (xs[k + 1] - xs[k]) * f, z = zs[k] + (zs[k + 1] - zs[k]) * f;
                    int c = Cell(x, z);
                    float g = RouteHeightAt(x, z);
                    if (g < 0.5f || m_RouteRiver[c] || m_RouteLake[c]) sw += w;
                    if (m_RouteStart[c]) st += w;
                    if (m_RouteRiverNear[c]) sb += w;
                    if (m_Occupied != null && m_Occupied[c]) sk += w;
                }
                prefWater[k + 1] = prefWater[k] + sw;
                prefTown[k + 1] = prefTown[k] + st;
                prefBank[k + 1] = prefBank[k] + sb;
                prefTaken[k + 1] = prefTaken[k] + sk;
            }

            float baseCutFill = rail ? kRailCutFill : kRoadCutFill;
            var keep = new List<int> { 0 };
            var sx = new List<float>();
            var sz = new List<float>();
            int i = 0;
            while (i < last)
            {
                int limit = anchor > i ? anchor : last;
                int next = i + 1;
                for (int j = limit; j > i + 1; j--)
                {
                    sx.Clear();
                    sz.Clear();
                    sx.Add(xs[i]);
                    sz.Add(zs[i]);
                    sx.Add(xs[j]);
                    sz.Add(zs[j]);
                    RouteStats line = MeasureRoute(sx, sz, rail);
                    float pathWater = prefWater[j] - prefWater[i];
                    float waterSlack = pathWater <= 0.1f ? 0.1f : 15f;
                    if (line.m_Water > pathWater + waterSlack
                        || (rail && line.m_Town > prefTown[j] - prefTown[i] + 1f)
                        || line.m_Bank > prefBank[j] - prefBank[i] + 60f
                        || line.m_Taken > prefTaken[j] - prefTaken[i] + 60f)
                    {
                        continue;
                    }
                    if (line.m_CutFill <= baseCutFill)
                    {
                        next = j;
                        break;
                    }
                    sx.Clear();
                    sz.Clear();
                    for (int k = i; k <= j; k++)
                    {
                        sx.Add(xs[k]);
                        sz.Add(zs[k]);
                    }
                    RouteStats path = MeasureRoute(sx, sz, rail);
                    if (line.m_CutFill <= Math.Max(baseCutFill, path.m_CutFill + 1f))
                    {
                        next = j;
                        break;
                    }
                }
                keep.Add(next);
                i = next;
            }
            var nx = new List<float>(keep.Count);
            var nz = new List<float>(keep.Count);
            foreach (int k in keep)
            {
                nx.Add(xs[k]);
                nz.Add(zs[k]);
            }
            xs.Clear();
            xs.AddRange(nx);
            zs.Clear();
            zs.AddRange(nz);
            return keep.Count - 1;
        }

        private struct RouteStats
        {
            /// <summary>Metres over water (sea or river).</summary>
            public float m_Water;
            /// <summary>Metres through the starting area.</summary>
            public float m_Town;
            /// <summary>Metres beside a river.</summary>
            public float m_Bank;
            /// <summary>Metres on cells taken by nets planned before.</summary>
            public float m_Taken;
            /// <summary>Deepest cut or highest fill over land against a railway profile (smoothed, 2.5 % grade).</summary>
            public float m_CutFill;
        }

        /// <summary>Samples a polyline every 28 m against the route grid.</summary>
        private RouteStats MeasureRoute(List<float> xs, List<float> zs, bool rail, bool computeCutFill = true)
        {
            const float step = 28f;
            var stats = new RouteStats();
            List<float> ground = computeCutFill ? new List<float>() : null;
            List<float> along = computeCutFill ? new List<float>() : null;
            List<bool> land = computeCutFill ? new List<bool>() : null;
            float s0 = 0f;
            for (int k = 0; k + 1 < xs.Count; k++)
            {
                float len = Dist(xs[k], zs[k], xs[k + 1], zs[k + 1]);
                int pieces = Math.Max(1, (int)Math.Ceiling(len / step));
                for (int q = (k == 0 ? 0 : 1); q <= pieces; q++)
                {
                    float f = q / (float)pieces;
                    float x = xs[k] + (xs[k + 1] - xs[k]) * f, z = zs[k] + (zs[k + 1] - zs[k]) * f;
                    int c = Cell(x, z);
                    float g = RouteHeightAt(x, z);
                    bool water = g < 0.5f || m_RouteRiver[c] || m_RouteLake[c];
                    float w = len / pieces;
                    if (water) stats.m_Water += w;
                    if (m_RouteStart[c]) stats.m_Town += w;
                    if (m_RouteRiverNear[c]) stats.m_Bank += w;
                    if (m_Occupied != null && m_Occupied[c]) stats.m_Taken += w;
                    if (computeCutFill)
                    {
                        ground.Add(g);
                        along.Add(s0 + len * f);
                        land.Add(!water);
                    }
                }
                s0 += len;
            }
            if (!computeCutFill)
            {
                return stats;
            }
            var y = new float[ground.Count];
            for (int k = 0; k < y.Length; k++)
            {
                y[k] = Math.Max(ground[k], 0f);
            }
            float[] a = along.ToArray();
            Smooth(y, a, rail ? kRailWindow : kRoadWindow);
            ClampGrade(y, a, rail ? kRailMaxGrade : kRoadMaxGrade);
            for (int k = 0; k < y.Length; k++)
            {
                if (land[k])
                {
                    stats.m_CutFill = Math.Max(stats.m_CutFill, Math.Abs(ground[k] - y[k]));
                }
            }
            return stats;
        }

        /// <summary>Natural height (above sea) from the route grid, bilinear.</summary>
        private float RouteHeightAt(float x, float z)
        {
            int n = kRouteRes;
            float fx = Clamp((x + kHalf) / kRouteCell - 0.5f, 0f, n - 1.001f);
            float fz = Clamp((z + kHalf) / kRouteCell - 0.5f, 0f, n - 1.001f);
            return BilinearN(m_RouteH, n, fx, fz);
        }

        /// <summary>
        /// Replaces each inner corner with a circular arc of the given radius (smaller if the straights are too short),
        /// sampled every 30 m. An arc that would cut across water, a river or a future lake where its corner does not
        /// is tightened (halved, not below minRadius). Returns the corners tightened.
        /// </summary>
        private int Fillet(List<float> xs, List<float> zs, float radius, float minRadius)
        {
            if (xs.Count < 3)
            {
                return 0;
            }
            int tightened = 0;
            var nx = new List<float> { xs[0] };
            var nz = new List<float> { zs[0] };
            var arcX = new List<float>();
            var arcZ = new List<float>();
            for (int k = 1; k < xs.Count - 1; k++)
            {
                float inX = xs[k] - xs[k - 1], inZ = zs[k] - zs[k - 1];
                float outX = xs[k + 1] - xs[k], outZ = zs[k + 1] - zs[k];
                float inLen = (float)Math.Sqrt(inX * inX + inZ * inZ), outLen = (float)Math.Sqrt(outX * outX + outZ * outZ);
                if (inLen < 1e-3f || outLen < 1e-3f)
                {
                    continue;
                }
                inX /= inLen; inZ /= inLen; outX /= outLen; outZ /= outLen;
                float cos = Clamp(inX * outX + inZ * outZ, -1f, 1f);
                float turn = (float)Math.Acos(cos);
                float tanHalf = (float)Math.Tan(turn * 0.5f);
                // Straight on, or turning back over ~170 degrees: no arc. Near 180 degrees the half-angle tangent blows
                // up in float, putting the arc start 2e10 m away, and resampling ate all memory.
                if (turn < 0.01f || turn > 2.97f || !(tanHalf > 0f))
                {
                    nx.Add(xs[k]);
                    nz.Add(zs[k]);
                    continue;
                }
                bool cornerBad = Unbuildable(xs[k], zs[k]);
                float want = radius;
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    arcX.Clear();
                    arcZ.Clear();
                    // Each straight is shared by two corners, so a corner may use up to half of it.
                    float tangent = Math.Min(want * tanHalf, 0.5f * Math.Min(inLen, outLen));
                    float r = tangent / tanHalf;
                    float ax = xs[k] - inX * tangent, az = zs[k] - inZ * tangent;
                    float side = inX * outZ - inZ * outX > 0f ? 1f : -1f;
                    // Centre: from the arc's start, perpendicular to the incoming direction, towards the turn.
                    float cx = ax - inZ * r * side, cz = az + inX * r * side;
                    float a0 = (float)Math.Atan2(az - cz, ax - cx);
                    int steps = Math.Max(2, (int)Math.Ceiling(r * turn / 30f));
                    bool bad = false;
                    for (int q = 0; q <= steps; q++)
                    {
                        float ang = a0 + side * turn * q / steps;
                        float px = cx + r * (float)Math.Cos(ang), pz = cz + r * (float)Math.Sin(ang);
                        arcX.Add(px);
                        arcZ.Add(pz);
                        bad |= !cornerBad && Unbuildable(px, pz);
                    }
                    // Never below the minimum radius: a 30 m railway curve is worse than a bridge.
                    if (!bad || attempt == 5 || want * 0.5f < minRadius)
                    {
                        break;
                    }
                    want *= 0.5f;
                    if (attempt == 0)
                    {
                        tightened++;
                    }
                }
                nx.AddRange(arcX);
                nz.AddRange(arcZ);
            }
            nx.Add(xs[xs.Count - 1]);
            nz.Add(zs[zs.Count - 1]);
            xs.Clear();
            xs.AddRange(nx);
            zs.Clear();
            zs.AddRange(nz);
            return tightened;
        }

        /// <summary>
        /// A corner whose straights are too short for a minRadius curve would become a kink: drop it when the straight
        /// line past it is no worse (string pulling rules). Repeat until stable. Returns the corners dropped.
        /// </summary>
        private int MergeTightCorners(List<float> xs, List<float> zs, float minRadius, bool rail)
        {
            int dropped = 0;
            var path = new List<float>(3);
            var pathZ = new List<float>(3);
            var line = new List<float>(2);
            var lineZ = new List<float>(2);
            bool changed = true;
            while (changed && xs.Count > 3)
            {
                changed = false;
                for (int k = 1; k < xs.Count - 1; k++)
                {
                    float inX = xs[k] - xs[k - 1], inZ = zs[k] - zs[k - 1];
                    float outX = xs[k + 1] - xs[k], outZ = zs[k + 1] - zs[k];
                    float inLen = (float)Math.Sqrt(inX * inX + inZ * inZ), outLen = (float)Math.Sqrt(outX * outX + outZ * outZ);
                    if (inLen < 1e-3f || outLen < 1e-3f)
                    {
                        continue;
                    }
                    float cos = Clamp((inX * outX + inZ * outZ) / (inLen * outLen), -1f, 1f);
                    double turn = Math.Acos(cos);
                    double halfTurn = turn * 0.5;
                    bool hairpin = halfTurn >= Math.PI * 0.5 - 1e-4;
                    double tanHalf = Math.Tan(Math.Min(halfTurn, Math.PI * 0.5 - 1e-4));
                    if (turn < 0.01 || (!hairpin && minRadius * tanHalf <= 0.5 * Math.Min(inLen, outLen)))
                    {
                        continue;
                    }
                    path.Clear(); pathZ.Clear(); line.Clear(); lineZ.Clear();
                    path.Add(xs[k - 1]); path.Add(xs[k]); path.Add(xs[k + 1]);
                    pathZ.Add(zs[k - 1]); pathZ.Add(zs[k]); pathZ.Add(zs[k + 1]);
                    line.Add(xs[k - 1]); line.Add(xs[k + 1]);
                    lineZ.Add(zs[k - 1]); lineZ.Add(zs[k + 1]);
                    RouteStats a = MeasureRoute(path, pathZ, rail), b = MeasureRoute(line, lineZ, rail);
                    // A corner that could only take a really tight curve (under half the minimum) goes even at the
                    // price of a deeper cut or fill: a kink is worse.
                    float room = hairpin ? 0f : (float)(0.5 * Math.Min(inLen, outLen) / tanHalf);
                    float cutFillLimit = room < 0.5f * minRadius ? 25f : Math.Max(rail ? kRailCutFill : kRoadCutFill, a.m_CutFill + 2f);
                    if (b.m_Water <= a.m_Water + 15f && (!rail || b.m_Town <= a.m_Town + 1f) && b.m_CutFill <= cutFillLimit)
                    {
                        xs.RemoveAt(k);
                        zs.RemoveAt(k);
                        dropped++;
                        changed = true;
                        break;
                    }
                }
            }
            return dropped;
        }

        /// <summary>Water, a river channel or a future lake: where a curve should not swing out to.</summary>
        private bool Unbuildable(float x, float z)
        {
            int c = Cell(x, z);
            return RouteHeightAt(x, z) < 0.5f || m_RouteRiver[c] || m_RouteLake[c];
        }

        /// <summary>Douglas-Peucker: drops grid points that lie within tolerance of a straighter line.</summary>
        private static void Simplify(List<float> xs, List<float> zs, float tolerance)
        {
            if (xs.Count < 3)
            {
                return;
            }
            var keep = new bool[xs.Count];
            keep[0] = keep[xs.Count - 1] = true;
            var stack = new Stack<(int, int)>();
            stack.Push((0, xs.Count - 1));
            while (stack.Count > 0)
            {
                var (a, b) = stack.Pop();
                float best = 0f;
                int idx = -1;
                for (int i = a + 1; i < b; i++)
                {
                    float d = PointSegmentDistance(xs[i], zs[i], xs[a], zs[a], xs[b], zs[b]);
                    if (d > best)
                    {
                        best = d;
                        idx = i;
                    }
                }
                if (idx >= 0 && best > tolerance)
                {
                    keep[idx] = true;
                    stack.Push((a, idx));
                    stack.Push((idx, b));
                }
            }
            var nx = new List<float>();
            var nz = new List<float>();
            for (int i = 0; i < xs.Count; i++)
            {
                if (keep[i])
                {
                    nx.Add(xs[i]);
                    nz.Add(zs[i]);
                }
            }
            xs.Clear();
            xs.AddRange(nx);
            zs.Clear();
            zs.AddRange(nz);
        }

        private static float PointSegmentDistance(float px, float pz, float ax, float az, float bx, float bz)
        {
            float dx = bx - ax, dz = bz - az;
            float l2 = dx * dx + dz * dz;
            float t = l2 > 1e-4f ? ((px - ax) * dx + (pz - az) * dz) / l2 : 0f;
            t = t < 0f ? 0f : (t > 1f ? 1f : t);
            return Dist(px, pz, ax + dx * t, az + dz * t);
        }
    }
}
