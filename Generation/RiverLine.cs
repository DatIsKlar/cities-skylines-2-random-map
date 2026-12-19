using System;
using System.Collections.Generic;
using System.Linq;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        private static readonly float[] kBankOffsets = { 70f, 90f, 120f, 180f, 240f };
        private static readonly float[] kBankOffsetsLine = { 0f, 70f, 90f, 120f, 180f, 240f }; // default; flag no-bank-cap-line uses kBankOffsets
        private static readonly float[] kSides = { -1f, 1f };
        /// <summary>Vertices (50 m apart, so 2 km of river) kept at the head: the spring moves down to at least this far above the outlet, and a head lake leaves at least this many.</summary>
        private const int kHeadKeepVerts = 40;

        /// <summary>Grid path -> smooth line with water surface, width and the spring or mouth.</summary>
        /// <param name="exitX">Where the chosen stream leaves the map or reaches the sea; a spring stays at least 4 km above it.</param>
        private void BuildRiverLine(List<int> path, float[] h, int[] acc, bool[] isSea, float exitX, float exitZ, int headSkip = 0)
        {
            SmoothAndClampRiverPath(path, h, acc, isSea, out List<float> xs, out List<float> zs, out List<float> hookX, out List<float> hookZ);

            int m = xs.Count;
            var along = new float[m];
            for (int i = 1; i < m; i++)
            {
                along[i] = along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }

            SampleRiverLand(xs, zs, out float[] rawBowl, out float[] land);
            if (!FindRiverOutlet(xs, zs, along, land, isSea, out int last, out int mouth, out bool toSea, out bool highExit, out int outlet))
            {
                m_RvCount = 0;
                return;
            }

            SolveRiverSurface(xs, zs, along, land, mouth, toSea, highExit, outlet, out int entryAt, out float[] target, out float[] surf);
            int first = SettleSpringHead(xs, zs, along, land, target, surf, mouth, outlet, exitX, exitZ, headSkip);

            // The line above the settled spring, part of its ravine (with the hook dropped, or the ravine doubled back).
            m_LineAboveX = hookX.Concat(xs.GetRange(0, first)).ToList();
            m_LineAboveZ = hookZ.Concat(zs.GetRange(0, first)).ToList();
            PopulateRiverArrays(path, h, acc, xs, zs, along, land, rawBowl, target, surf, first, last, entryAt);
            LogRiverCourse(xs, zs, h, land, surf, first, toSea, highExit, outlet);
        }

        /// <summary>Between first entry and last exit the line stays 30 m inside the edge; smoothed, it crossed back and forth.
        /// Clamped runs that end in sharp corners are trimmed (river-edge-bend).</summary>
        private void ClampRiverLineInsideEdge(List<float> xs, List<float> zs)
        {
            int fi = 0, li = xs.Count - 1;
            while (fi < xs.Count && !InMap(xs[fi], zs[fi], 0f))
            {
                fi++;
            }
            while (li >= 0 && !InMap(xs[li], zs[li], 0f))
            {
                li--;
            }
            const bool edgeBend = true;
            bool[] clamped = edgeBend ? new bool[xs.Count] : null;
            bool anyClamped = false;
            for (int i = fi + 1; i < li; i++)
            {
                float cx = Clamp(xs[i], -kHalf + 30f, kHalf - 30f), cz = Clamp(zs[i], -kHalf + 30f, kHalf - 30f);
                if (cx != xs[i] || cz != zs[i])
                {
                    anyClamped = true;
                    if (edgeBend)
                    {
                        clamped[i] = true;
                    }
                }
                xs[i] = cx;
                zs[i] = cz;
            }
            if (edgeBend)
            {
                // Trim clamped edge runs that end in sharp corners (> 55 degrees; detector threshold is 60).
                int headRun = fi;
                while (headRun + 1 < li && clamped[headRun + 1])
                {
                    headRun++;
                }
                int lastClamped = li - 1;
                while (lastClamped > headRun && li - lastClamped <= 3 && !clamped[lastClamped])
                {
                    lastClamped--;
                }
                int tail = lastClamped;
                while (tail - 1 > headRun && clamped[tail - 1])
                {
                    tail--;
                }
                List<float> lxs = xs, lzs = zs;
                float TurnAt(int k)
                {
                    if (k < 1 || k + 1 >= lxs.Count)
                    {
                        return 0f;
                    }
                    float ax = lxs[k] - lxs[k - 1], az = lzs[k] - lzs[k - 1], cx2 = lxs[k + 1] - lxs[k], cz2 = lzs[k + 1] - lzs[k];
                    float la = (float)Math.Sqrt(ax * ax + az * az), lc = (float)Math.Sqrt(cx2 * cx2 + cz2 * cz2);
                    return la < 1f || lc < 1f ? 0f : (float)(Math.Acos(Clamp((ax * cx2 + az * cz2) / (la * lc), -1f, 1f)) * 180.0 / Math.PI);
                }
                bool tailCorner = TurnAt(tail) > 55f, headCorner = TurnAt(headRun) > 55f;
                if (tailCorner && li == xs.Count - 1 && lastClamped > headRun && clamped[lastClamped] && li - lastClamped <= 3 && lastClamped - tail >= 1)
                {
                    Log($"river: line ends {xs.Count - 1 - tail} vertices earlier, at the edge (river-edge-bend)");
                    xs.RemoveRange(tail + 1, xs.Count - tail - 1);
                    zs.RemoveRange(tail + 1, zs.Count - tail - 1);
                }
                if (headCorner && headRun > fi + 1 && xs.Count - headRun > 40)
                {
                    xs.RemoveRange(0, headRun);
                    zs.RemoveRange(0, headRun);
                    Log($"river: line starts {headRun} vertices later, at the edge (river-edge-bend)");
                }
                // Clamping interior vertices onto the convex playable box can create sharp corners at mid-river
                // edge grazes or single-vertex clamps; re-limiting bends pulls corners strictly inward.
                if (anyClamped)
                {
                    LimitBends(xs, zs, kMinBendRadius);
                }
            }
        }

        private void SmoothAndClampRiverPath(List<int> path, float[] h, int[] acc, bool[] isSea,
            out List<float> xs, out List<float> zs, out List<float> hookX, out List<float> hookZ)
        {
            xs = new List<float>();
            zs = new List<float>();
            foreach (int c in path)
            {
                xs.Add(TraceX(c));
                zs.Add(TraceZ(c));
            }
            Simplify(xs, zs, 40f);
            for (int s = 0; s < 3; s++)
            {
                Chaikin(xs, zs);
            }
            Resample(xs, zs, 50f);
            float neckClear = Clamp(2.1f * m_P.m_RiverHalfWidth, 125f, 185f);
            int preLoops = PruneChannelLoopsAndSpurs(xs, zs, neckClear, 180f, 50f);
            if (preLoops > 0)
            {
                LimitBends(xs, zs, 80f);
            }
            if (!m_Req.Flag(Flags.NoFloodplainMeanders))
            {
                FloodplainMeander(xs, zs, h, path, acc, isSea);
            }
            else
            {
                MeanderOld(xs, zs, h);
            }
            Resample(xs, zs, 50f);
            SnapToValleyFloor(xs, zs);
            int postLoops = PruneChannelLoopsAndSpurs(xs, zs, neckClear, 180f, 50f);
            if (preLoops + postLoops > 0)
            {
                Log($"river: cut out {preLoops + postLoops} self-fold loop/spur(s)");
            }
            LimitBends(xs, zs, kMinBendRadius);
            ClampRiverLineInsideEdge(xs, zs);
            // Drop leading points heading more than 80 degrees off the first kilometre's direction (the top of the
            // traced path wanders, and the river started in a J).
            hookX = new List<float>();
            hookZ = new List<float>();
            if (InMap(xs[0], zs[0], 500f) && !m_RvHollowHead)
            {
                int k = Math.Min(xs.Count - 1, 20);
                int dropped = 0;
                while (xs.Count > 40 && dropped < 10)
                {
                    float fx = xs[k] - xs[0], fz = zs[k] - zs[0], lx = xs[1] - xs[0], lz = zs[1] - zs[0];
                    float fl = (float)Math.Sqrt(fx * fx + fz * fz), ll = (float)Math.Sqrt(lx * lx + lz * lz);
                    if (fl < 1f || ll < 1f || (fx * lx + fz * lz) / (fl * ll) > 0.17f)
                    {
                        break;
                    }
                    hookX.Add(xs[0]);
                    hookZ.Add(zs[0]);
                    xs.RemoveAt(0);
                    zs.RemoveAt(0);
                    dropped++;
                }
            }
        }

        private void SampleRiverLand(List<float> xs, List<float> zs, out float[] rawBowl, out float[] land)
        {
            // Land under the line: the lowest ground within 150 m either side (the smoothed line can sit off the valley
            // floor), then averaged over 600 m. A lake bowl on the way is crossed at the level of the land round it, as
            // a lake on the river. rawBowl: the land with the bowls, to find them.
            int m = xs.Count;
            var raw = new float[m];
            rawBowl = new float[m];
            for (int i = 0; i < m; i++)
            {
                int a = Math.Max(0, i - 1), b = Math.Min(m - 1, i + 1);
                float tx = xs[b] - xs[a], tz = zs[b] - zs[a];
                float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                // Full-detail land: the finer layers lie up to 10 m below the coarse trace grid.
                float low = float.MaxValue, lowBowl = float.MaxValue;
                for (int k = -2; k <= 2; k++)
                {
                    float o = 75f * k;
                    float px = xs[i] - tz / tl * o, pz = zs[i] + tx / tl * o;
                    low = Math.Min(low, Math.Min(Shape(px, pz, lod: true, bowls: false), Shape(px, pz, lod: false, bowls: false)));
                    if (m_P.m_Bowls)
                    {
                        // The same land with its bowls (the coarse grid differs by metres and mistook banks for lakes).
                        lowBowl = Math.Min(lowBowl, Math.Min(Shape(px, pz, lod: true), Shape(px, pz, lod: false)));
                    }
                }
                raw[i] = low;
                rawBowl[i] = m_P.m_Bowls ? lowBowl : low;
            }
            land = new float[m];
            for (int i = 0; i < m; i++)
            {
                float sum = 0f;
                int cnt = 0;
                for (int j = Math.Max(0, i - 6); j <= Math.Min(m - 1, i + 6); j++)
                {
                    sum += raw[j];
                    cnt++;
                }
                // Never above the lowest ground beside this point: averaging along a hillside lifted the water over the low side.
                land[i] = Math.Min(sum / cnt, raw[i]);
            }
        }

        private static bool FindRiverOutlet(List<float> xs, List<float> zs, float[] along, float[] land, bool[] isSea,
            out int last, out int mouth, out bool toSea, out bool highExit, out int outlet)
        {
            // Outlet: the first vertex in the open sea. Without sea: a mouth 1.5 km before the edge, then a sea-level
            // channel (the game's sea drains it).
            int m = xs.Count;
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            last = m - 1;
            mouth = -1;
            for (int i = 0; i < m; i++)
            {
                int c = Clamp((int)((zs[i] + half) / kTraceCell), 0, n - 1) * n + Clamp((int)((xs[i] + half) / kTraceCell), 0, n - 1);
                if (isSea[c])
                {
                    mouth = i;
                    // 800 m on into the sea, so the channel is cut clean through the beach and the shallows.
                    last = Math.Min(m - 1, i + 16);
                    break;
                }
            }
            toSea = mouth >= 0;
            highExit = false;
            outlet = mouth;
            if (!toSea)
            {
                int exit = -1;
                for (int i = m - 1; i >= 0; i--)
                {
                    if (InMap(xs[i], zs[i], 0f))
                    {
                        exit = i;
                        break;
                    }
                }
                if (exit < 0)
                {
                    return false;
                }
                mouth = exit;
                while (mouth > 0 && along[exit] - along[mouth] < kMouthBeforeEdge)
                {
                    mouth--;
                }
                // Where the land at the edge stands well above sea level the river leaves at its own level; dug to sea
                // level it ran in a deep canyon. The water outside the map continues downhill (BuildBackdropWater).
                outlet = mouth;
                if (land[exit] > kHighExit)
                {
                    highExit = true;
                    mouth = m;
                    outlet = exit;
                }
            }
            return true;
        }

        private void SolveRiverSurface(List<float> xs, List<float> zs, float[] along, float[] land,
            int mouth, bool toSea, bool highExit, int outlet, out int entryAt, out float[] target, out float[] surf)
        {
            // Water: 4 m under the land, never rising downstream (cutting through rims), sea level from the mouth, and
            // climbing upstream at most kRiverMaxGradeHead (10 %) near the head, easing to kRiverMaxGrade (6 %) over 1.5 km.
            int m = xs.Count;
            surf = new float[m];
            // A spring starts 1 m under the land and sinks to kRiverIncision over 800 m (4 m at once left a blunt trench).
            bool risesHere = InMap(xs[0], zs[0], 500f);
            // A river flowing in counts its land from the map edge: a low spot far outside held its water down all along.
            entryAt = 0;
            while (!risesHere && entryAt < m - 1 && !InMap(xs[entryAt], zs[entryAt], 0f))
            {
                entryAt++;
            }
            target = new float[m];
            for (int i = 0; i < m; i++)
            {
                target[i] = land[i] - kRiverIncision * (risesHere ? 0.25f + 0.75f * SmoothStep(0f, 800f, along[i]) : 1f);
            }
            int fillEnd = toSea || !highExit ? Math.Min(mouth, m - 1) : outlet;
            FillLimitedSurface(target, entryAt, fillEnd, surf);
            float[] preGrade = toSea ? (float[])surf.Clone() : null;
            float exitOwn = surf[fillEnd];
            bool exitLimitSea = highExit;
            float exitDrop = exitLimitSea ? kExitDropMax : float.PositiveInfinity;
            float exitWanted = GradeSurface(along, surf, entryAt, fillEnd, highExit ? float.NaN : 0f, exitDrop, exitLimitSea);
            if (highExit && (exitWanted < 0f || exitOwn - exitWanted > kExitDropMax))
            {
                Log($"river: minimum grade asks for an exit at {exitWanted:F1} m (own level {exitOwn:F1} m), set to {surf[fillEnd]:F1} m");
            }
            if (toSea)
            {
                // A river entering the sea falls at least kRiverMinGrade too (the hull ended flat above the mouth: long
                // dead-water reaches), without rising over the water it had before grading.
                int lifted = 0;
                float liftMax = 0f;
                for (int i = fillEnd - 1; i >= entryAt; i--)
                {
                    float floor = Math.Min(Math.Min(preGrade[i], surf[i] + kMouthLiftMax), kRiverMinGrade * (along[fillEnd] - along[i]));
                    if (floor > surf[i] + 0.01f)
                    {
                        lifted++;
                        liftMax = Math.Max(liftMax, floor - surf[i]);
                        surf[i] = floor;
                    }
                }
                if (lifted > 0)
                {
                    Log($"river: sea mouth minimum grade lifted {lifted} points, up to {liftMax:F1} m");
                }
            }
            CapBreach(target, surf, entryAt, fillEnd);
            for (int i = fillEnd + 1; i < m; i++)
            {
                surf[i] = Math.Min(target[i], surf[i - 1]);
            }
            for (int i = mouth; i < m; i++)
            {
                surf[i] = 0f;
            }
            // From the map edge for a river leaving at its own level (from the line's end, the climb limit held a spring far under the land).
            CapRiverGradeUpstream(surf, along, (highExit ? outlet : Math.Min(mouth, m - 1)) - 1);

            // A hollow crossed "as a lake" holds water only if the land beside it does: on flat land the water stood
            // over low banks and spilled. Capped at the lowest land 0/70-240 m to either side (not the sea), at most
            // 12 m lower (8 m and no channel line with no-bank-cap-line), then never rising downstream again.
            int capped = 0;
            float cappedMax = 0f;
            const bool capLine = true;
            float capDrop = capLine ? 12f : 8f;
            for (int i = entryAt + 1; i + 1 < Math.Min(m, fillEnd + 1); i++)
            {
                if (surf[i] <= 0.3f || !InMap(xs[i], zs[i], 0f))
                {
                    continue;
                }
                float tx = xs[i + 1] - xs[i - 1], tz = zs[i + 1] - zs[i - 1];
                float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                float low = float.MaxValue;
                foreach (float off in capLine ? kBankOffsetsLine : kBankOffsets)
                {
                    foreach (float side in kSides)
                    {
                        if (off == 0f && side > 0f)
                        {
                            continue;
                        }
                        float g = Shape(xs[i] - tz / tl * off * side, zs[i] + tx / tl * off * side, lod: false);
                        if (g >= 0.3f)
                        {
                            low = Math.Min(low, g);
                        }
                    }
                }
                float limit = Math.Max(surf[i] - capDrop, low - 0.5f);
                if (limit < surf[i])
                {
                    capped++;
                    cappedMax = Math.Max(cappedMax, surf[i] - limit);
                    surf[i] = Math.Max(0f, limit);
                }
            }
            if (capped > 0)
            {
                for (int i = entryAt + 1; i < m; i++)
                {
                    surf[i] = Math.Min(surf[i], surf[i - 1]);
                }
                // Off the map it stays level with where it comes in.
                for (int i = entryAt - 1; i >= 0; i--)
                {
                    surf[i] = Math.Min(surf[i], surf[i + 1]);
                }
                // Ramp the upstream water down towards the lowered reach at the allowed grade so it leaves no cliff.
                CapRiverGradeUpstream(surf, along, (highExit ? outlet : Math.Min(mouth, m - 1)) - 1);
                Log($"river: water lowered under low banks at {capped} points, up to {cappedMax:F1} m");
            }
        }

        private int SettleSpringHead(List<float> xs, List<float> zs, float[] along, float[] land, float[] target, float[] surf,
            int mouth, int outlet, float exitX, float exitZ, int headSkip)
        {
            // Head: on the map a spring, moved down to within kSpringGap (or kGullyDepth in a gully) of the land.
            // Off the map the water stays level upstream of the edge (no sources out there, so falling water would drain away).
            int m = xs.Count;
            int first = 0;
            m_RvSpring = InMap(xs[0], zs[0], 500f);
            if (m_RvSpring)
            {
                // The line vertex closest to where the chosen stream leaves the map or reaches the sea.
                int exitAt = 0;
                float exitDist = float.MaxValue;
                for (int i = 0; i < m; i++)
                {
                    float d = Dist(xs[i], zs[i], exitX, exitZ);
                    if (d < exitDist)
                    {
                        exitDist = d;
                        exitAt = i;
                    }
                }
                // The spring stays 4 km (80 vertices of 50 m) above the exit; not the kHeadKeepVerts below.
                int limit = Math.Max(0, Math.Min(mouth - 1, exitAt - (int)(4000f / 50f)));
                int pick = -1;
                float minGap = float.MaxValue;
                int minAt = 0;
                for (int i = 0; i <= limit; i++)
                {
                    float gap = land[i] - kRiverIncision - surf[i];
                    if (gap <= kSpringGap)
                    {
                        pick = i;
                        break;
                    }
                    if (gap < minGap)
                    {
                        minGap = gap;
                        minAt = i;
                    }
                }
                first = pick >= 0 ? pick : minAt;
                // Gully: where the land below the spring falls faster than the water may (kRiverMaxGradeHead), the
                // spring stays up the slope as long as its water lies at most kGullyDepth under the land all the way
                // down; the channel banks cut the gully. Only where the land above rises gently (kGullyHeadRise over
                // 150 m), or the gully ends in a headwall. Not for lakes or hollows: there the lake is the head.
                bool gully = false;
                if (pick > 0 && !m_RvLakeHead && !m_RvHollowHead)
                {
                    float deepest = 0f;
                    for (int i = pick - 1; i >= 0 && Math.Max(deepest, land[i] - surf[i]) <= kGullyDepth; i--)
                    {
                        deepest = Math.Max(deepest, land[i] - surf[i]);
                        float rise = 0f;
                        for (float up = 25f; up <= 150f; up += 25f)
                        {
                            float a = along[i] - up;
                            float above;
                            if (a >= 0f)
                            {
                                int k = i;
                                while (k > 0 && along[k] > a)
                                {
                                    k--;
                                }
                                above = land[k];
                            }
                            else
                            {
                                float dx = xs[0] - xs[1], dz = zs[0] - zs[1];
                                float dl = Math.Max(1e-3f, (float)Math.Sqrt(dx * dx + dz * dz));
                                above = Shape(xs[0] + dx / dl * -a, zs[0] + dz / dl * -a, lod: false);
                            }
                            rise = Math.Max(rise, above - land[i]);
                        }
                        if (rise <= kGullyHeadRise)
                        {
                            first = i;
                            gully = true;
                        }
                    }
                }
                if (DebugRiver)
                {
                    var sb = new System.Text.StringBuilder("river: head settle (along land target surf gap):");
                    for (int i = 0; i < Math.Min(m, 40); i += 2)
                    {
                        sb.Append($" [{along[i]:F0} {land[i]:F1} {target[i]:F1} {surf[i]:F1} {land[i] - kRiverIncision - surf[i]:F1}]");
                    }
                    Log(sb + $"; gap pick {pick}, first {first}");
                }
                if (m_RvHollowHead)
                {
                    // Out of a hollow: start at the outlet (FindHollowAbove checked the fall).
                    first = 0;
                }
                // Move down to where the first 400 m fall at most 95 % of kRiverMaxGradeHead, down to 2 km above the outlet if need be.
                int lowest = Math.Max(limit, Math.Min(m - 1, outlet) - kHeadKeepVerts);
                while (first < lowest && !m_RvHollowHead)
                {
                    int k = first;
                    while (k < m - 1 && along[k] - along[first] < 400f)
                    {
                        k++;
                    }
                    if ((surf[first] - surf[k]) / Math.Max(1f, along[k] - along[first]) <= 0.95f * kRiverMaxGradeHead)
                    {
                        break;
                    }
                    first++;
                }
                if (gully && pick > first)
                {
                    float deepest = 0f;
                    for (int i = first; i < pick; i++)
                    {
                        deepest = Math.Max(deepest, land[i] - surf[i]);
                    }
                    Log($"river: spring kept {along[pick] - along[first]:F0} m up the slope, in a gully (its water up to {deepest:F0} m " +
                        $"under the natural land; {land[first] - land[pick]:F0} m higher than where its water meets the land)");
                }
                // Further down, where a head lake fits (TryHeadLake); keep at least 2 km of river.
                first = Math.Max(first, Math.Min(first + headSkip, m - kHeadKeepVerts - 1));
            }
            else
            {
                int entry = 0;
                while (entry < m - 1 && !InMap(xs[entry], zs[entry], 0f))
                {
                    entry++;
                }
                for (int i = 0; i < entry; i++)
                {
                    surf[i] = surf[entry];
                }
            }
            return first;
        }

        private void PopulateRiverArrays(List<int> path, float[] h, int[] acc, List<float> xs, List<float> zs,
            float[] along, float[] land, float[] rawBowl, float[] target, float[] surf, int first, int last, int entryAt)
        {
            m_RvCount = last - first + 1;
            m_Out.m_RiverLineLand = new float[m_RvCount];
            Array.Copy(land, first, m_Out.m_RiverLineLand, 0, m_RvCount);
            m_RvX = new float[m_RvCount];
            m_RvZ = new float[m_RvCount];
            m_RvS = new float[m_RvCount];
            m_RvSurf = new float[m_RvCount];
            m_RvW = new float[m_RvCount];
            m_RvNarrow = new float[m_RvCount];
            m_RvHead = new float[m_RvCount];
            m_RvFill = new float[m_RvCount];
            m_RvAlluv = new float[m_RvCount];
            m_RvArea = new float[m_RvCount];
            var cutRaw = new float[m_RvCount];
            float headAlong = m_RvSpring ? along[first] : 0f;
            float[] halfW = RiverWidths(path, acc, xs, zs, along, first, entryAt, out float[] vertArea);
            bool hardGorge = !m_Req.Flag(Flags.NoHardnessGorge);
            bool valleyCatch = !m_Req.Flag(Flags.NoValleyCatchment);
            for (int i = 0; i < m_RvCount; i++)
            {
                int j = first + i;
                m_RvX[i] = xs[j];
                m_RvZ[i] = zs[j];
                m_RvS[i] = along[j] - along[first];
                m_RvSurf[i] = surf[j];
                float fromHead = along[j] - (m_RvSpring ? headAlong : 0f);
                m_RvW[i] = halfW[j];
                m_RvArea[i] = vertArea[j];
                m_RvNarrow[i] = 0.4f + 0.6f * SmoothStep(0f, 4000f, fromHead);
                m_RvHead[i] = m_RvSpring ? SmoothStep(0f, 1000f, fromHead) : 1f;
                m_RvFill[i] = Math.Max(0f, surf[j] - rawBowl[j]);
                m_RvAlluv[i] = surf[j] > 0.3f && land[j] > 0f ? Math.Max(0f, surf[j] - target[j]) : 0f;
                cutRaw[i] = SmoothStep(20f, 50f, land[j] - kRiverIncision - surf[j]);
                if (hardGorge && surf[j] > 0.5f)
                {
                    int j0 = Math.Max(0, j - 1), j1 = Math.Min(xs.Count - 1, j + 1);
                    float tx = xs[j1] - xs[j0], tz = zs[j1] - zs[j0];
                    float tl = MathF.Sqrt(tx * tx + tz * tz);
                    if (tl > 1e-3f)
                    {
                        float ux = tx / tl, uz = tz / tl;
                        float nx = -uz, nz = ux;
                        float hL = TraceHeight(h, xs[j] + nx * (halfW[j] + 220f), zs[j] + nz * (halfW[j] + 220f));
                        float hR = TraceHeight(h, xs[j] - nx * (halfW[j] + 220f), zs[j] - nz * (halfW[j] + 220f));
                        float flankRise = SmoothStep(8f, 30f, Math.Min(hL, hR) - surf[j]);
                        float rock = HardnessAt(xs[j], zs[j]);
                        float cross = 0.45f + 0.55f * Math.Abs(ux * m_StrikeCos + uz * m_StrikeSin);
                        float springFade = m_RvSpring ? SmoothStep(350f, 800f, fromHead) : 1f;
                        float lakeFade = 1f - SmoothStep(0.3f, 1.5f, m_RvFill[i]);
                        float seaFade = SmoothStep(0.5f, 3.0f, surf[j]);
                        float hg = SmoothStep(0.45f, 0.74f, rock) * cross * flankRise * springFade * lakeFade * seaFade;
                        cutRaw[i] = Math.Max(cutRaw[i], hg);
                    }
                }
            }
            // Gorge factor eased along the river: max within 400 m, averaged over 400 m.
            m_RvGorge = new float[m_RvCount];
            m_RvHasGorge = false;
            {
                var wide = new float[m_RvCount];
                for (int i = 0; i < m_RvCount; i++)
                {
                    float mx = 0f;
                    for (int j = Math.Max(0, i - 8); j <= Math.Min(m_RvCount - 1, i + 8); j++)
                    {
                        mx = Math.Max(mx, cutRaw[j]);
                    }
                    wide[i] = mx;
                }
                for (int i = 0; i < m_RvCount; i++)
                {
                    float sum = 0f;
                    int cnt = 0;
                    for (int j = Math.Max(0, i - 8); j <= Math.Min(m_RvCount - 1, i + 8); j++)
                    {
                        sum += wide[j];
                        cnt++;
                    }
                    m_RvGorge[i] = sum / cnt;
                    m_RvHasGorge |= m_RvGorge[i] > 0.01f;
                }
            }
            if (valleyCatch && m_RvCount > 1)
            {
                // Smooth tributary jumps in catchment area over ~400 m so valley widths never step abruptly at junctions.
                var smA = new float[m_RvCount];
                for (int i = 0; i < m_RvCount; i++)
                {
                    float sum = 0f;
                    int cnt = 0;
                    for (int j = Math.Max(0, i - 8); j <= Math.Min(m_RvCount - 1, i + 8); j++)
                    {
                        sum += m_RvArea[j];
                        cnt++;
                    }
                    smA[i] = sum / cnt;
                }
                m_RvArea = smA;
            }
            ValleyWidths(hardGorge, valleyCatch);
            m_RvDX = new float[m_RvCount];
            m_RvDZ = new float[m_RvCount];
            m_RvLen2 = new float[m_RvCount];
            for (int i = 0; i + 1 < m_RvCount; i++)
            {
                m_RvDX[i] = m_RvX[i + 1] - m_RvX[i];
                m_RvDZ[i] = m_RvZ[i + 1] - m_RvZ[i];
                m_RvLen2[i] = Math.Max(1e-4f, m_RvDX[i] * m_RvDX[i] + m_RvDZ[i] * m_RvDZ[i]);
            }
        }

        private void LogRiverCourse(List<float> xs, List<float> zs, float[] h, float[] land, float[] surf,
            int first, bool toSea, bool highExit, int outlet)
        {
            int inMap = 0;
            float steepest = 0f;
            for (int i = 0; i < m_RvCount; i++)
            {
                if (InMap(m_RvX[i], m_RvZ[i], 0f))
                {
                    inMap++;
                }
                if (i > 0)
                {
                    steepest = Math.Max(steepest, (m_RvSurf[i - 1] - m_RvSurf[i]) / Math.Max(1f, m_RvS[i] - m_RvS[i - 1]));
                }
            }
            float high = float.MinValue;
            if (m_RvSpring)
            {
                for (float dz = -1500f; dz <= 1500f; dz += 100f)
                {
                    for (float dx = -1500f; dx <= 1500f; dx += 100f)
                    {
                        if (dx * dx + dz * dz <= 1500f * 1500f)
                        {
                            high = Math.Max(high, TraceHeight(h, m_RvX[0] + dx, m_RvZ[0] + dz));
                        }
                    }
                }
            }
            string head = m_RvSpring
                ? $"rises on the map at ({m_RvX[0]:F0},{m_RvZ[0]:F0}), {m_RvSurf[0]:F0} m above sea, under land rising to {high:F0} m within 1.5 km"
                : $"flows in from outside the map";
            string end = toSea ? "runs into the sea" : highExit ? $"leaves the map at its own level, {surf[outlet]:F0} m above sea," : "reaches sea level 1.5 km before leaving the map";
            Log($"river course: {head}; {end} at ({xs[outlet]:F0},{zs[outlet]:F0}); {inMap * 0.05f:F1} km on the map, steepest {steepest * 1000f:F0} m/km");
            if (s_RepairStats)
            {
                // Measurement only: how much the repair layers had to do on this river.
                int pts = 0, alluv = 0, fill = 0, gorge = 0, deep = 0;
                float alluvMax = 0f, fillMax = 0f, underSum = 0f, underMax = 0f;
                for (int i = 0; i < m_RvCount; i++)
                {
                    if (!InMap(m_RvX[i], m_RvZ[i], 0f))
                    {
                        continue;
                    }
                    pts++;
                    if (m_RvAlluv[i] > 0.3f) alluv++;
                    if (m_RvFill[i] > 0.5f) fill++;
                    if (m_RvGorge[i] > 0.3f) gorge++;
                    alluvMax = Math.Max(alluvMax, m_RvAlluv[i]);
                    fillMax = Math.Max(fillMax, m_RvFill[i]);
                    float under = Math.Max(0f, land[first + i] - m_RvSurf[i]);
                    underSum += under;
                    underMax = Math.Max(underMax, under);
                    if (under > 15f) deep++;
                }
                if (pts > 0)
                {
                    Log($"repairstats: points {pts}, alluvial {alluv / (float)pts:P1} max {alluvMax:F1} m, fill {fill / (float)pts:P1} max {fillMax:F1} m, " +
                        $"gorge {gorge / (float)pts:P1}, water under land mean {underSum / pts:F1} m max {underMax:F0} m, deeper than 15 m {deep / (float)pts:P1}");
                }
            }
            if (DebugRiver)
            {
                for (int i = 0; i < m_RvCount; i += 20)
                {
                    Log($"  river profile {m_RvS[i] / 1000f,5:F1} km ({m_RvX[i]:F0},{m_RvZ[i]:F0}): land {land[first + i],6:F1} water {m_RvSurf[i],6:F1} half-width {m_RvW[i],4:F0}");
                }
            }
        }


        /// <summary>The valley's half-width per vertex (m_RvValleyW): the style's, narrower towards a spring.</summary>
        private void ValleyWidths(bool hardGorge, bool valleyCatch)
        {
            m_RvValleyW = new float[m_RvCount];
            float styleScale = Clamp(m_P.m_ValleyWidth / 0.25f, 0.55f, 1.45f);
            for (int i = 0; i < m_RvCount; i++)
            {
                if (valleyCatch)
                {
                    float defW = m_P.m_ValleyWidth * kHalf * m_RvNarrow[i];
                    float a35 = MathF.Pow(Math.Max(1f, m_RvArea[i]), 0.35f);
                    float soft = 1f - HardnessAt(m_RvX[i], m_RvZ[i]);
                    float catchW = Clamp((95f + 270f * soft * (0.45f + 0.55f * soft)) * a35 * styleScale, 200f, 3400f);
                    float lakeFade = 1f - SmoothStep(0.3f, 1.5f, m_RvFill[i]);
                    m_RvValleyW[i] = defW + (catchW - defW) * lakeFade;
                }
                else
                {
                    float rockScale = 1f;
                    if (hardGorge)
                    {
                        float rock = HardnessAt(m_RvX[i], m_RvZ[i]);
                        float lakeFade = 1f - SmoothStep(0.3f, 1.5f, m_RvFill[i]);
                        rockScale = 1f + ((1.08f - 0.78f * rock) - 1f) * lakeFade;
                    }
                    m_RvValleyW[i] = m_P.m_ValleyWidth * kHalf * m_RvNarrow[i] * rockScale;
                }
            }
        }
    }
}
