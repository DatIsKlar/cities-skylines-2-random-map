using System;
using System.Collections.Generic;
using System.Linq;
using RandomMap.Generation;

/// Detector unit tests: `Preview selftest`. Generates one clean map (a river out of a lake), injects synthetic faults
/// in memory (one at a time, undone afterwards) and checks that the matching detector fires and that no other detector
/// starts firing. Independent of the generator's version except for the base map, so it catches detectors that went
/// blind. Exit code 0 = all green. Also run as a preflight by sweep.sh.
internal static class SelfTest
{
    private const float kHalf = GenRequest.kPlayableHalf;

    private sealed class Fault
    {
        public string Name;
        public string[] Expect;      // kinds that must fire
        public string[] Tolerate = Array.Empty<string>();   // kinds that may fire too (a fault can't always be pure)
        public Func<GenResult, Action> Apply;   // returns the undo
    }

    public static int Run()
    {
        GenRequest req = null;
        GenResult res = null;
        // Seeds known to give a river out of a lake (Custom mix); the first that has a planned head lake and a clean
        // base is used.
        int[] seeds = { 1, 3, 5, 7, 11 };
        HashSet<string> baseKinds = null;
        foreach (int seed in seeds)
        {
            req = Program.SyntheticRequestPublic();
            req.m_Style = MapStyle.Custom;
            req.m_Seed = seed;
            req.m_Sea = SeaChoice.None;
            req.m_Land = LandChoice.Hilly;
            req.m_River = RiverChoice.FromALake;
            req.m_Lakes = LakeChoice.Random;
            req.m_WorldResolution = 0;
            req.m_ChooseStart = true;
            req.m_StartTileCount = Math.Max(1, req.m_StartAreas.Count);
            req.m_Constraints.Clear();
            req.m_TreeTarget = 0;
            res = TerrainGenerator.Generate(req);
            baseKinds = Sweep.Detect(req, res).Select(f => f.Item1).ToHashSet();
            Console.WriteLine($"selftest base map Custom:{seed}: {(res.m_HeadLake != null ? "head lake planned" : "no head lake")}, findings: {(baseKinds.Count == 0 ? "none" : string.Join(",", baseKinds))}");
            if (res.m_HeadLake != null && res.m_RiverLineX != null && baseKinds.Count == 0)
            {
                break;
            }
            res = null;
        }
        if (res == null)
        {
            Console.WriteLine("selftest FAILED: no clean base map with a head lake among the seeds");
            return 1;
        }
        int r = res.m_Resolution, n = res.m_HydroResolution;
        float px = 2f * kHalf / r, hcell = 2f * kHalf / n;
        int m = res.m_RiverLineX.Length;
        float sea = req.m_SeaLevel;

        // A river stretch away from the head lake (line points mid..mid+k), for the dam and the wall.
        var inside = new List<int>();
        for (int k = 5; k + 12 < m; k++)
        {
            if (Math.Abs(res.m_RiverLineX[k]) < kHalf - 800f && Math.Abs(res.m_RiverLineZ[k]) < kHalf - 800f
                && Math.Abs(res.m_RiverLineX[k + 12]) < kHalf - 800f && Math.Abs(res.m_RiverLineZ[k + 12]) < kHalf - 800f)
            {
                inside.Add(k);
            }
        }
        if (inside.Count < 20)
        {
            Console.WriteLine("selftest FAILED: the river's course inside the map is too short on the base map");
            return 1;
        }
        int mid = inside[inside.Count * 2 / 3], wallAt = inside[inside.Count / 4];
        int PX(float x) => Math.Clamp((int)((x + kHalf) / px), 0, r - 1);

        var faults = new List<Fault>
        {
            new Fault
            {
                Name = "one-pixel spike (25 m), odd pixel",
                Expect = new[] { "terrain-spike" },
                Apply = g => Spike(g, 1001, 1001, 25f),   // far from the river, on land
            },
            new Fault
            {
                // The detector once looked at odd pixels only: a spike here went unseen.
                Name = "one-pixel spike (25 m), even pixel",
                Expect = new[] { "terrain-spike" },
                Apply = g => Spike(g, 1000, 1000, 25f),
            },
            new Fault
            {
                Name = "dam across the river (250 m of channel raised to the water)",
                Expect = new[] { "river-dry-stretch" },
                Tolerate = new[] { "river-bank-wall" },   // the dam's own edge is a wall
                Apply = g =>
                {
                    float[] saved = (float[])g.m_Heights.Clone();
                    float[] savedW = (float[])g.m_WaterSurface.Clone();
                    for (int k = mid; k < mid + 6 && k < m; k++)
                    {
                        float w = g.m_RiverLineHalfWidth[k] + 6f;
                        float top = sea + g.m_RiverLineSurface[k] + 0.5f;
                        int c0x = PX(g.m_RiverLineX[k]), c0z = PX(g.m_RiverLineZ[k]), rr = (int)(w / px) + 2;
                        for (int z = c0z - rr; z <= c0z + rr; z++)
                        {
                            for (int x = c0x - rr; x <= c0x + rr; x++)
                            {
                                float dx = -kHalf + (x + 0.5f) * px - g.m_RiverLineX[k], dz = -kHalf + (z + 0.5f) * px - g.m_RiverLineZ[k];
                                if (dx * dx + dz * dz < w * w)
                                {
                                    g.m_Heights[z * r + x] = Math.Max(g.m_Heights[z * r + x], top);
                                }
                            }
                        }
                    }
                    // Water cells over the dam go dry, as the hydrology would leave them.
                    for (int k = mid; k < mid + 6 && k < m; k++)
                    {
                        int cx = Math.Clamp((int)((g.m_RiverLineX[k] + kHalf) / hcell), 0, n - 1), cz = Math.Clamp((int)((g.m_RiverLineZ[k] + kHalf) / hcell), 0, n - 1);
                        for (int dz = -2; dz <= 2; dz++)
                        {
                            for (int dx = -2; dx <= 2; dx++)
                            {
                                int ci = Math.Clamp(cz + dz, 0, n - 1) * n + Math.Clamp(cx + dx, 0, n - 1);
                                g.m_WaterSurface[ci] = GenResult.Dry;
                            }
                        }
                    }
                    return () => { Array.Copy(saved, g.m_Heights, saved.Length); Array.Copy(savedW, g.m_WaterSurface, savedW.Length); };
                },
            },
            new Fault
            {
                Name = "head lake water removed",
                Expect = new[] { "river-lake-head-lost", "river-lake-head-dry" },
                Tolerate = new[] { "river-dry-stretch", "stray-water" },   // the river below is cut off from its source
                Apply = g =>
                {
                    float[] savedW = (float[])g.m_WaterSurface.Clone();
                    for (int i = 0; i + 1 < g.m_HeadLakeCells.Length; i += 2)
                    {
                        int cx = Math.Clamp((int)((g.m_HeadLakeCells[i] + kHalf) / hcell), 0, n - 1), cz = Math.Clamp((int)((g.m_HeadLakeCells[i + 1] + kHalf) / hcell), 0, n - 1);
                        int e = (int)(130f / hcell) + 1;
                        for (int dz = -e; dz <= e; dz++)
                        {
                            for (int dx = -e; dx <= e; dx++)
                            {
                                g.m_WaterSurface[Math.Clamp(cz + dz, 0, n - 1) * n + Math.Clamp(cx + dx, 0, n - 1)] = GenResult.Dry;
                            }
                        }
                    }
                    return () => Array.Copy(savedW, g.m_WaterSurface, savedW.Length);
                },
            },
            new Fault
            {
                Name = "head lake planned 2 m under the river's head",
                Expect = new[] { "river-lake-level" },
                Apply = g => { g.m_HeadLake[2] -= 2f; return () => g.m_HeadLake[2] += 2f; },
            },
            new Fault
            {
                Name = "head lake planned 3 m over the river's head",
                Expect = new[] { "river-lake-level" },
                Apply = g => { g.m_HeadLake[2] += 3f; return () => g.m_HeadLake[2] -= 3f; },
            },
            new Fault
            {
                Name = "2 m wall along the bank (600 m)",
                Expect = new[] { "river-bank-wall" },
                Tolerate = new[] { "net-cut-wall" },
                Apply = g =>
                {
                    float[] saved = (float[])g.m_Heights.Clone();
                    var done = new HashSet<int>();
                    for (int k = wallAt; k < wallAt + 12; k++)
                    {
                        float w = g.m_RiverLineHalfWidth[k];
                        int c0x = PX(g.m_RiverLineX[k]), c0z = PX(g.m_RiverLineZ[k]), rr = (int)((w + 70f) / px) + 1;
                        for (int z = c0z - rr; z <= c0z + rr; z++)
                        {
                            for (int x = c0x - rr; x <= c0x + rr; x++)
                            {
                                float dx = -kHalf + (x + 0.5f) * px - g.m_RiverLineX[k], dz = -kHalf + (z + 0.5f) * px - g.m_RiverLineZ[k];
                                float d = MathF.Sqrt(dx * dx + dz * dz);
                                // Land well above the water, in a ring 35-60 m past the bank edge: its inner edge is a 2 m step.
                                if (d > w + 35f && d < w + 60f && g.m_Heights[z * r + x] > sea + g.m_RiverLineSurface[k] + 3f && done.Add(z * r + x))
                                {
                                    g.m_Heights[z * r + x] += 2f;
                                }
                            }
                        }
                    }
                    return () => Array.Copy(saved, g.m_Heights, saved.Length);
                },
            },
            new Fault
            {
                Name = "4-pixel-periodic crease (+0.4 m on every 4th column)",
                Expect = new[] { "grid-crease" },
                Apply = g =>
                {
                    float[] saved = (float[])g.m_Heights.Clone();
                    for (int z = 0; z < r; z++)
                    {
                        for (int x = 0; x < r; x += 4)
                        {
                            g.m_Heights[z * r + x] += 0.4f;
                        }
                    }
                    return () => Array.Copy(saved, g.m_Heights, saved.Length);
                },
            },
            new Fault
            {
                Name = "16-pixel-periodic crease (+0.4 m on every 16th row)",
                Expect = new[] { "grid-crease" },
                Apply = g =>
                {
                    float[] saved = (float[])g.m_Heights.Clone();
                    for (int z = 0; z < r; z += 16)
                    {
                        for (int x = 0; x < r; x++)
                        {
                            g.m_Heights[z * r + x] += 0.4f;
                        }
                    }
                    return () => Array.Copy(saved, g.m_Heights, saved.Length);
                },
            },
            // ---- stage C: faults for detectors that had none (thresholds read in Sweep.cs, faults put just past them) ----
            new Fault
            {
                // river-spills: > 3 points, land more than 15 m past the bank and > 0.3 m under the river's water, no crest in between.
                Name = "ditch 1.5 m under the water beside the river (bank strip 5-70 m, 600 m)",
                Expect = new[] { "river-spills" },
                Tolerate = new[] { "river-bank-wall", "stray-water" },
                Apply = g => Reshape(g, wallAt, wallAt + 12, 80f, sea, (h, water, edge, u) => edge >= 5f && edge <= 70f ? Math.Min(h, water - 1.5f) : h),
            },
            new Fault
            {
                // river-canyon: both sides' ground at 60 m from the channel > 20 m over the water.
                Name = "both banks raised 0.9 m per m from 30 m out (40 m cap) (canyon, 600 m)",
                Expect = new[] { "river-canyon" },
                // The slot's foot may count as a wall; ~170 pixels beside the line (110 m out, where the nearest-piece distance
                // has a crease) read as 17 m "spikes": an artefact of the synthetic raise, not of the detectors.
                Tolerate = new[] { "river-bank-wall", "terrain-spike" },
                Apply = g => Reshape(g, mid, mid + 12, 220f, sea, (h, water, edge, u) => edge > 30f ? Math.Max(h, water + Math.Min(40f, (edge - 30f) * 0.9f) * Smooth(u / 200f)) : h),
            },
            new Fault
            {
                // net-cut-wall: > 20 one-pixel steps > 1.5 m near a constraint (half-width + 40 m); the synthetic base map has no
                // constraints, so one is laid along the river stretch (wide enough to cover the step ring).
                Name = "5.5 m one-pixel step 35-60 m off the bank, beside a road constraint (600 m)",
                Expect = new[] { "net-cut-wall" },
                Tolerate = new[] { "river-bank-wall" },
                Apply = g =>
                {
                    int before = req.m_Constraints.Count;
                    for (int k = wallAt; k < wallAt + 12; k++)
                    {
                        req.m_Constraints.Add(new Constraint { m_Kind = ConstraintKind.Ground, m_X0 = g.m_RiverLineX[k], m_Z0 = g.m_RiverLineZ[k], m_Y0 = sea + 20f,
                            m_X1 = g.m_RiverLineX[k + 1], m_Z1 = g.m_RiverLineZ[k + 1], m_Y1 = sea + 20f, m_HalfWidth = 100f });
                    }
                    Action undoH = Reshape(g, wallAt, wallAt + 12, 80f, sea, (h, water, edge, u) => edge >= 35f && edge <= 60f && h > water + 3f ? h + 5.5f : h);
                    return () => { undoH(); req.m_Constraints.RemoveRange(before, req.m_Constraints.Count - before); };
                },
            },
            new Fault
            {
                // dry-below-sea: > 30 dry hydro cells > 0.5 m under the sea, not on a river bank nor within 2 cells of sea water.
                Name = "dry pit 3 m under the sea level on land (150 m radius)",
                Expect = new[] { "dry-below-sea" },
                Apply = g => Pit(g, FindLand(g, sea, 0), 150f, sea - 3f),
            },
            new Fault
            {
                // pond: a water body (surface != sea) of >= 3 cells and < 40000 m2, away from the river.
                Name = "isolated 8 m pond on land (60 m radius)",
                Expect = new[] { "pond" },
                Apply = g => { (float x, float z) = FindLand(g, sea, 1); return Pond(g, (x, z), 60f, Program.SamplePublic(g, x, z) + 8f); },
            },
            new Fault
            {
                // stray-water: > 300 dry cells inside a lake source's radius lower than its level - 0.3 m.
                Name = "lake source 8 m over the ground with no planned water (600 m radius)",
                Expect = new[] { "stray-water" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 2);
                    g.m_Lakes.Add(new LakeSource { m_X = x, m_Z = z, m_Level = Program.SamplePublic(g, x, z) + 8f, m_Radius = 600f });
                    int at = g.m_Lakes.Count - 1;
                    return () => g.m_Lakes.RemoveAt(at);
                },
            },
            new Fault
            {
                // river-runs-uphill: a river point's water more than 0.05 m over its upstream neighbour's.
                Name = "one river point's water 0.4 m over its upstream neighbour",
                Expect = new[] { "river-runs-uphill" },
                Tolerate = new[] { "river-bank-wall", "river-spills" },
                Apply = g => { float old = g.m_RiverLineSurface[mid]; g.m_RiverLineSurface[mid] = g.m_RiverLineSurface[mid - 1] + 0.4f; return () => g.m_RiverLineSurface[mid] = old; },
            },
            new Fault
            {
                // river-bend: a vertex of the line turning more than 60 degrees (50 m spacing): push one 100 m sideways (~126 deg).
                Name = "one river vertex pushed 100 m sideways (sharp bend)",
                Expect = new[] { "river-bend" },
                Apply = g =>
                {
                    float ox = g.m_RiverLineX[mid], oz = g.m_RiverLineZ[mid];
                    float tx = g.m_RiverLineX[mid + 1] - g.m_RiverLineX[mid - 1], tz = g.m_RiverLineZ[mid + 1] - g.m_RiverLineZ[mid - 1];
                    float tl = MathF.Sqrt(tx * tx + tz * tz);
                    g.m_RiverLineX[mid] = ox - tz / tl * 100f;
                    g.m_RiverLineZ[mid] = oz + tx / tl * 100f;
                    return () => { g.m_RiverLineX[mid] = ox; g.m_RiverLineZ[mid] = oz; };
                },
            },
            // ---- stage G: detectors that need roads, rails, start tiles or a river built differently. The clean base map has no planned
            // nets (and a start area it does not check), so the faults synthesise them (bridges on dry land, so no other net check reads them).
            new Fault
            {
                // bad-height: any pixel NaN or outside [min, max] height.
                Name = "one pixel 500 m over the maximum height",
                Expect = new[] { "bad-height" },
                Tolerate = new[] { "terrain-spike", "grid-crease" },
                Apply = g => { float old = g.m_Heights[0]; g.m_Heights[0] = req.m_MaxHeight + 500f; return () => g.m_Heights[0] = old; },
            },
            new Fault
            {
                // resource-missing: a resource field summing to under 50.
                Name = "ore field zeroed",
                Expect = new[] { "resource-missing" },
                Apply = g => { float[] old = g.m_Ore; g.m_Ore = new float[old.Length]; return () => g.m_Ore = old; },
            },
            new Fault
            {
                // start-wet: under 95 % of the starting tiles dry.
                Name = "start area 50 % under water",
                Expect = new[] { "start-wet" },
                Apply = g => { float old = g.m_StartAreaLandFraction; g.m_StartAreaLandFraction = 0.5f; return () => g.m_StartAreaLandFraction = old; },
            },
            new Fault
            {
                // no-railway: a railway wanted (not an island or archipelago) and none planned.
                Name = "railway wanted, none planned",
                Expect = new[] { "no-railway" },
                Apply = g =>
                {
                    bool oldWant = req.m_WantRail; string oldRecipe = g.m_Recipe;
                    var oldPlan = g.m_Planned.ToList();
                    req.m_WantRail = true;
                    if (g.m_Recipe != null && (g.m_Recipe.StartsWith("island") || g.m_Recipe.StartsWith("archipelago"))) { g.m_Recipe = "coast"; }
                    g.m_Planned.RemoveAll(q => q.m_Kind == PlannedKind.Rail);
                    return () => { req.m_WantRail = oldWant; g.m_Recipe = oldRecipe; g.m_Planned.Clear(); g.m_Planned.AddRange(oldPlan); };
                },
            },
            new Fault
            {
                // road-misses-start: the avenue's first point over 600 m from the start centre.
                Name = "avenue starts 1000 m from the start centre",
                Expect = new[] { "road-misses-start" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 10f;
                    Action undoNet = AddNets(g, false, Net(g, PlannedKind.Road, Line(x - 300f, z, x + 300f, z, 100f), 1, y));
                    g.m_StartCentre = new[] { x - 300f + 1000f, z };   // (AddNets' undo restores the original)
                    return undoNet;
                },
            },
            new Fault
            {
                // rail-road-level-crossing: rail and road centre lines cross less than 6 m apart in height.
                Name = "rail crosses the avenue at the same height",
                Expect = new[] { "rail-road-level-crossing" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 10f;
                    return AddNets(g, true, Net(g, PlannedKind.Road, Line(x - 300f, z, x + 300f, z, 100f), 1, y), Net(g, PlannedKind.Rail, new[] { (x + 25f, z - 300f), (x + 25f, z + 300f) }, 1, y));
                },
            },
            new Fault
            {
                // rail-pillar-on-road: a railway bridge point (mode 1) within 22 m of the avenue.
                Name = "railway on pillars 10 m beside the avenue",
                Expect = new[] { "rail-pillar-on-road" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 10f;
                    return AddNets(g, true, Net(g, PlannedKind.Road, Line(x - 300f, z, x + 300f, z, 100f), 1, y), Net(g, PlannedKind.Rail, Line(x - 300f, z + 10f, x + 300f, z + 10f, 100f), 1, y));
                },
            },
            new Fault
            {
                // road-crosses-itself: two pieces of one net cross.
                Name = "avenue crossing itself (figure of eight)",
                Expect = new[] { "road-crosses-itself" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 10f;
                    return AddNets(g, true, Net(g, PlannedKind.Road, new[] { (x - 150f, z - 100f), (x + 150f, z + 100f), (x + 150f, z - 100f), (x - 150f, z + 100f) }, 1, y));
                },
            },
            new Fault
            {
                // road-doubles-back: over 150 m of the net within 60 m of a part of it 600 m+ away along the line.
                Name = "avenue turning round and running back 40 m beside itself",
                Expect = new[] { "road-doubles-back" },
                Tolerate = new[] { "road-tight-curve" },   // the turn at the end
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 10f;
                    var pts = new List<(float, float)>();
                    pts.AddRange(Line(x - 225f, z, x + 225f, z, 50f));
                    pts.AddRange(Line(x + 225f, z + 40f, x - 225f, z + 40f, 50f));
                    return AddNets(g, true, Net(g, PlannedKind.Road, pts.ToArray(), 1, y));
                },
            },
            new Fault
            {
                // road-tight-curve: circumradius under 50 m for three points ~100 m apart along the line (here a 40 m radius arc).
                Name = "avenue bent round a 40 m radius arc",
                Expect = new[] { "road-tight-curve" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 10f;
                    var pts = new List<(float, float)>();
                    for (int i = 0; i <= 11; i++)
                    {
                        float a = i * (20f / 40f);
                        pts.Add((x + 40f * MathF.Cos(a), z + 40f * MathF.Sin(a)));
                    }
                    return AddNets(g, true, Net(g, PlannedKind.Road, pts.ToArray(), 1, y));
                },
            },
            new Fault
            {
                // road-tall-bridge: a bridge point over 60 m above the final ground.
                Name = "avenue bridge 90 m over the ground",
                Expect = new[] { "road-tall-bridge" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 90f;
                    return AddNets(g, true, Net(g, PlannedKind.Road, Line(x - 300f, z, x + 300f, z, 100f), 1, y));
                },
            },
            new Fault
            {
                // rail-mostly-bridge: over 1000 m long and over 40 % on bridges.
                Name = "railway 1.2 km, all on a viaduct",
                Expect = new[] { "rail-mostly-bridge" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 10f;
                    return AddNets(g, true, Net(g, PlannedKind.Road, Line(x - 300f, z + 300f, x + 300f, z + 300f, 100f), 1, y),
                        Net(g, PlannedKind.Rail, Line(x - 600f, z, x + 600f, z, 100f), 1, y));
                },
            },
            new Fault
            {
                // road-mostly-bridge: over 1000 m long and over 40 % on bridges (the road twin of the railway fault below).
                Name = "avenue 1.2 km, all on a viaduct",
                Expect = new[] { "road-mostly-bridge" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 10f;
                    return AddNets(g, true, Net(g, PlannedKind.Road, Line(x - 600f, z, x + 600f, z, 100f), 1, y));
                },
            },
            new Fault
            {
                // road-in-water: over 40 m at grade (mode 0) on wet cells: laid across the head lake.
                Name = "avenue laid at grade across the head lake",
                Expect = new[] { "road-in-water" },
                Tolerate = new[] { "road-along-water", "road-steep" },   // the lake's bank at grade on the final ground (like the railway twin; C1b/FA defaults 2026-12-09 made the Custom:1 bank steeper)
                Apply = g =>
                {
                    float hx = g.m_HeadLake[0], hz = g.m_HeadLake[1];
                    return AddNets(g, true, Net(g, PlannedKind.Road, Line(hx - 200f, hz, hx + 200f, hz, 50f), 0, null));
                },
            },
            new Fault
            {
                Name = "railway crossing itself (figure of eight)",
                Expect = new[] { "rail-crosses-itself" },
                Tolerate = new[] { "rail-tight-curve" },   // the small figure's corners
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 10f;
                    return AddNets(g, true, Net(g, PlannedKind.Rail, new[] { (x - 150f, z - 100f), (x + 150f, z + 100f), (x + 150f, z - 100f), (x - 150f, z + 100f) }, 1, y));
                },
            },
            new Fault
            {
                Name = "railway turning round and running back 40 m beside itself",
                Expect = new[] { "rail-doubles-back" },
                Tolerate = new[] { "rail-tight-curve" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 10f;
                    var pts = new List<(float, float)>();
                    pts.AddRange(Line(x - 225f, z, x + 225f, z, 50f));
                    pts.AddRange(Line(x + 225f, z + 40f, x - 225f, z + 40f, 50f));
                    return AddNets(g, true, Net(g, PlannedKind.Rail, pts.ToArray(), 1, y));
                },
            },
            new Fault
            {
                // rail-tight-curve: circumradius under 200 m (the arc is 40 m).
                Name = "railway bent round a 40 m radius arc",
                Expect = new[] { "rail-tight-curve" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 10f;
                    var pts = new List<(float, float)>();
                    for (int i = 0; i <= 11; i++)
                    {
                        float a = i * (20f / 40f);
                        pts.Add((x + 40f * MathF.Cos(a), z + 40f * MathF.Sin(a)));
                    }
                    return AddNets(g, true, Net(g, PlannedKind.Rail, pts.ToArray(), 1, y));
                },
            },
            new Fault
            {
                Name = "railway bridge 90 m over the ground",
                Expect = new[] { "rail-tall-bridge" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float y = Program.SamplePublic(g, x, z) + 90f;
                    return AddNets(g, true, Net(g, PlannedKind.Rail, Line(x - 300f, z, x + 300f, z, 100f), 1, y));
                },
            },
            new Fault
            {
                // road-steep: over 10 % between two at-grade points (a synthetic 30 m ramp across 300 m, undone afterwards).
                Name = "avenue at grade up a 20 % ramp",
                Expect = new[] { "road-steep" },
                Tolerate = new[] { "terrain-spike", "grid-crease" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    Action undoRamp = Ramp(g, x, z, 40f);
                    Action undoNet = AddNets(g, true, Net(g, PlannedKind.Road, Line(x - 100f, z, x + 100f, z, 50f), 0, null));
                    return () => { undoNet(); undoRamp(); };
                },
            },
            new Fault
            {
                // rail-steep: over 4.5 % at grade.
                Name = "railway at grade up a 20 % ramp",
                Expect = new[] { "rail-steep" },
                Tolerate = new[] { "terrain-spike", "grid-crease" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    Action undoRamp = Ramp(g, x, z, 40f);
                    Action undoNet = AddNets(g, true, Net(g, PlannedKind.Rail, Line(x - 100f, z, x + 100f, z, 50f), 0, null));
                    return () => { undoNet(); undoRamp(); };
                },
            },
            new Fault
            {
                // road-along-water: over 450 m on average within 80 m of land, over water (a bridge 15 m inside the edge of a made pond).
                Name = "avenue on a bridge hugging a made shore for 900 m",
                Expect = new[] { "road-along-water" },
                Tolerate = new[] { "road-tall-bridge" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    Action undoPond = Slab(g, x - 500f, x + 500f, z, z + 300f);
                    Action undoNet = AddNets(g, true, Net(g, PlannedKind.Road, Line(x - 450f, z + 15f, x + 450f, z + 15f, 50f), 1, Program.SamplePublic(g, x, z) + 20f));
                    return () => { undoNet(); undoPond(); };
                },
            },
            new Fault
            {
                Name = "railway on a viaduct hugging a made shore for 900 m",
                Expect = new[] { "rail-along-water" },
                Tolerate = new[] { "rail-tall-bridge" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    Action undoPond = Slab(g, x - 500f, x + 500f, z, z + 300f);
                    Action undoNet = AddNets(g, true, Net(g, PlannedKind.Rail, Line(x - 450f, z + 15f, x + 450f, z + 15f, 50f), 1, Program.SamplePublic(g, x, z) + 20f));
                    return () => { undoNet(); undoPond(); };
                },
            },
            new Fault
            {
                // road-edge-in-water: a net end on the map edge with wet ground 40 m inside it.
                Name = "avenue leaves the map edge over water",
                Expect = new[] { "road-edge-in-water" },
                Tolerate = new[] { "road-tall-bridge", "pond" },   // the made water is a pond
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    Action undoPond = Slab(g, kHalf - 120f, kHalf, z - 150f, z + 150f);
                    Action undoNet = AddNets(g, true, Net(g, PlannedKind.Road, Line(kHalf, z, kHalf - 300f, z, 50f), 1, Program.SamplePublic(g, kHalf - 40f, z) + 20f));
                    return () => { undoNet(); undoPond(); };
                },
            },
            new Fault
            {
                Name = "railway leaves the map edge over water",
                Expect = new[] { "rail-edge-in-water" },
                Tolerate = new[] { "rail-tall-bridge", "pond" },   // the made water is a pond
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    Action undoPond = Slab(g, kHalf - 120f, kHalf, z - 150f, z + 150f);
                    Action undoNet = AddNets(g, true, Net(g, PlannedKind.Rail, Line(kHalf, z, kHalf - 300f, z, 50f), 1, Program.SamplePublic(g, kHalf - 40f, z) + 20f));
                    return () => { undoNet(); undoPond(); };
                },
            },
            new Fault
            {
                Name = "railway laid at grade across the head lake",
                Expect = new[] { "rail-in-water" },
                Tolerate = new[] { "rail-along-water", "rail-steep" },   // the lake's bank: at grade on the final ground
                Apply = g =>
                {
                    float hx = g.m_HeadLake[0], hz = g.m_HeadLake[1];
                    return AddNets(g, true, Net(g, PlannedKind.Rail, Line(hx - 200f, hz, hx + 200f, hz, 50f), 0, null));
                },
            },
            // ---- stage G, river and recipe plan faults (bookkeeping fields the detectors cross-check against the water plan)
            new Fault
            {
                // river-lake-head-unplanned: the recipe asks for a river from a lake and the river does not come out of one.
                Name = "river from a lake asked for, river rises from a spring",
                Expect = new[] { "river-lake-head-unplanned" },
                Tolerate = new[] { "river-spring-low" },
                Apply = g => { string old = g.m_Recipe; bool oldHead = g.m_RiverLakeHead; g.m_Recipe = (old ?? "") + " + river from a lake"; g.m_RiverLakeHead = false; return () => { g.m_Recipe = old; g.m_RiverLakeHead = oldHead; }; },
            },
            new Fault
            {
                // river-spring-low: a spring (no head lake) with less than 30 m of land over it within 1.5 km.
                Name = "spring with no high ground above it",
                Expect = new[] { "river-spring-low" },
                // (The base recipe asks for a river from a lake, so river-lake-head-unplanned comes with it; the first 2 km of water are
                // lifted 150 m so that no land stands 30 m over the spring.)
                Tolerate = new[] { "river-lake-head-unplanned", "river-bank-wall", "river-spills", "river-dry-stretch", "stray-water", "river-canyon", "river-runs-uphill" },
                Apply = g =>
                {
                    bool oldHead = g.m_RiverLakeHead; g.m_RiverLakeHead = false;
                    int top = Math.Min(m, 40);
                    for (int k = 0; k < top; k++) { g.m_RiverLineSurface[k] += 150f; }
                    g.m_HeadLake[2] += 150f;
                    return () => { g.m_RiverLakeHead = oldHead; for (int k = 0; k < top; k++) { g.m_RiverLineSurface[k] -= 150f; } g.m_HeadLake[2] -= 150f; };
                },
            },
            new Fault
            {
                // river-into-lake-unplanned: the recipe asks for a river into a lake and none was made.
                Name = "river into a lake asked for, none planned",
                Expect = new[] { "river-into-lake-unplanned" },
                Apply = g => { string old = g.m_Recipe; g.m_Recipe = (old ?? "") + " + river into a lake"; return () => g.m_Recipe = old; },
            },
            new Fault
            {
                // river-into-lake-dry: a terminal lake planned but under 10 ha of planned water near the river's end.
                Name = "terminal lake flagged, no lake at the river's end",
                Expect = new[] { "river-into-lake-dry" },
                Apply = g => { bool old = g.m_RiverIntoLake; g.m_RiverIntoLake = true; return () => g.m_RiverIntoLake = old; },
            },
            new Fault
            {
                // river-head-steep: water falling over 8.5 % in the first km below the spring.
                Name = "river's head water 90 m over the rest (steep first km)",
                Expect = new[] { "river-head-steep" },
                Tolerate = new[] { "river-bank-wall", "river-spills", "river-dry-stretch", "stray-water" },
                Apply = g =>
                {
                    g.m_RiverLineSurface[0] += 90f; g.m_HeadLake[2] += 90f;
                    return () => { g.m_RiverLineSurface[0] -= 90f; g.m_HeadLake[2] -= 90f; };
                },
            },
            new Fault
            {
                // river-ends-on-land: the last point of the line inside the map (more than 250 m from the edge) and dry.
                Name = "river's last point moved to dry land",
                Expect = new[] { "river-ends-on-land" },
                Tolerate = new[] { "river-bend", "river-dry-stretch", "river-leaves-and-returns", "river-bank-wall", "river-spills", "river-runs-uphill", "stray-water" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float ox = g.m_RiverLineX[m - 1], oz = g.m_RiverLineZ[m - 1];
                    g.m_RiverLineX[m - 1] = x; g.m_RiverLineZ[m - 1] = z;
                    return () => { g.m_RiverLineX[m - 1] = ox; g.m_RiverLineZ[m - 1] = oz; };
                },
            },
            new Fault
            {
                // river-leaves-and-returns: the line crosses the map edge more than once (a spring head: more than once in total).
                Name = "river's line leaves the map and comes back (two points outside)",
                Expect = new[] { "river-leaves-and-returns" },
                Tolerate = new[] { "river-bend", "river-hairpin-spur", "river-bank-stub", "river-dry-stretch", "river-bank-wall", "river-spills", "river-ends-on-land", "stray-water", "river-canyon" },
                Apply = g =>
                {
                    int k = mid;
                    float ax = g.m_RiverLineX[k], az = g.m_RiverLineZ[k], bx = g.m_RiverLineX[k + 1], bz = g.m_RiverLineZ[k + 1];
                    g.m_RiverLineX[k] = kHalf + 500f; g.m_RiverLineX[k + 1] = kHalf + 500f;
                    return () => { g.m_RiverLineX[k] = ax; g.m_RiverLineZ[k] = az; g.m_RiverLineX[k + 1] = bx; g.m_RiverLineZ[k + 1] = bz; };
                },
            },
            new Fault
            {
                // road-embankment-wedge: Ground-mode road standing > 12 m above natural ground away from bridge landings.
                Name = "road on a 25 m earthen embankment wedge (ground mode)",
                Expect = new[] { "road-embankment-wedge" },
                Tolerate = new[] { "road-steep" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    PlannedNet road = Net(g, PlannedKind.Road, Line(x, z, x + 500f, z, 50f), 0, null);
                    for (int i = 0; i < road.Count; i++)
                    {
                        float nat = road.m_Y[i];
                        road.m_NaturalGround.Add(nat);
                        if (i >= 3 && i <= 7) road.m_Y[i] = nat + 25f;
                    }
                    return AddNets(g, true, road);
                },
            },
            new Fault
            {
                // rail-embankment-wedge: Ground-mode railway standing > 12 m above natural ground away from bridge landings.
                Name = "railway on a 25 m earthen embankment wedge (ground mode)",
                Expect = new[] { "rail-embankment-wedge" },
                Tolerate = new[] { "rail-steep", "road-steep" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    PlannedNet road = Net(g, PlannedKind.Road, Line(x, z, x + 200f, z, 50f), 0, null);
                    PlannedNet rail = Net(g, PlannedKind.Rail, Line(x, z + 600f, x + 500f, z + 600f, 50f), 0, null);
                    for (int i = 0; i < rail.Count; i++)
                    {
                        float nat = rail.m_Y[i];
                        rail.m_NaturalGround.Add(nat);
                        if (i >= 3 && i <= 7) rail.m_Y[i] = nat + 25f;
                    }
                    return AddNets(g, true, road, rail);
                },
            },
            new Fault
            {
                // road-embankment-wedge (cross-track berm variant): road stands +7 m on an isolated linear berm
                // above flat surroundings even though m_Y == m_NaturalGround (catches lowered start-area wedges).
                Name = "road standing on a +7 m isolated berm across flat land",
                Expect = new[] { "road-embankment-wedge" },
                Tolerate = new[] { "road-steep", "terrain-spike", "grid-crease" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 0);
                    float[] saved = (float[])g.m_Heights.Clone();
                    int r = g.m_Resolution;
                    float px = 2f * kHalf / r;
                    float baseH = Program.SamplePublic(g, x, z);
                    for (int gz = 0; gz < r; gz++)
                    {
                        float wz = -kHalf + (gz + 0.5f) * px;
                        float dz = Math.Abs(wz - z);
                        if (dz > 220f) continue;
                        for (int gx = 0; gx < r; gx++)
                        {
                            float wx = -kHalf + (gx + 0.5f) * px;
                            if (wx < x - 40f || wx > x + 440f) continue;
                            float berm = 7f * (1f - Smooth(dz / 60f));
                            g.m_Heights[gz * r + gx] = baseH + berm;
                        }
                    }
                    PlannedNet road = Net(g, PlannedKind.Road, Line(x, z, x + 400f, z, 50f), 0, null);
                    for (int i = 0; i < road.Count; i++) road.m_NaturalGround.Add(road.m_Y[i]);
                    Action undoNet = AddNets(g, true, road);
                    return () => { undoNet(); Array.Copy(saved, g.m_Heights, saved.Length); };
                },
            },
            new Fault
            {
                // creek-mouth-dam: a dirt plug across the mouth of a tributary (>= 0.25 m above water or >= 10 m dry).
                Name = "creek mouth plugged by a +2 m dirt dam",
                Expect = new[] { "creek-mouth-dam" },
                Tolerate = new[] { "creek-shallow" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 1);
                    float surf = Program.SamplePublic(g, x, z) - sea - 2f;
                    var ck = new CreekInfo
                    {
                        m_X = new[] { x - 200f, x - 150f, x - 100f, x - 50f, x },
                        m_Z = new[] { z, z, z, z, z },
                        m_Surf = new[] { surf + 0.4f, surf + 0.3f, surf + 0.2f, surf + 0.1f, surf },
                        m_W = new[] { 10f, 10f, 10f, 10f, 10f },
                        m_Wet = int.MaxValue,
                        m_FlowsIn = true,
                        m_ParentX = x,
                        m_ParentZ = z,
                        m_ParentTx = 1f,
                        m_ParentTz = 0f,
                        m_ParentSurf = surf,
                    };
                    g.m_CreekInfos.Add(ck);
                    int at = g.m_CreekInfos.Count - 1;
                    return () => g.m_CreekInfos.RemoveAt(at);
                },
            },
            new Fault
            {
                // creek-t-junction: tributary joining parent at > 80 deg (here 90 deg perpendicular).
                Name = "creek joining parent at 90 degrees (T-junction)",
                Expect = new[] { "creek-t-junction" },
                Tolerate = new[] { "creek-mouth-dam", "creek-shallow" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 1);
                    float surf = Program.SamplePublic(g, x, z) - sea + 5f;
                    var ck = new CreekInfo
                    {
                        m_X = new[] { x, x, x, x, x },
                        m_Z = new[] { z - 200f, z - 150f, z - 100f, z - 50f, z },
                        m_Surf = new[] { surf, surf, surf, surf, surf },
                        m_W = new[] { 10f, 10f, 10f, 10f, 10f },
                        m_Wet = int.MaxValue,
                        m_FlowsIn = true,
                        m_ParentX = x,
                        m_ParentZ = z,
                        m_ParentTx = 1f,
                        m_ParentTz = 0f,
                        m_ParentSurf = surf,
                    };
                    g.m_CreekInfos.Add(ck);
                    int at = g.m_CreekInfos.Count - 1;
                    return () => g.m_CreekInfos.RemoveAt(at);
                },
            },
            new Fault
            {
                // creek-spring-low: on-map creek spring starting on flat meadow (< 28 m relief within 1.5 km).
                Name = "creek spring on flat meadow",
                Expect = new[] { "creek-spring-low" },
                Tolerate = new[] { "creek-mouth-dam", "creek-shallow" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 1);
                    float surf = Program.SamplePublic(g, x, z) - sea + 300f;
                    var ck = new CreekInfo
                    {
                        m_X = new[] { x - 200f, x - 150f, x - 100f, x - 50f, x },
                        m_Z = new[] { z, z, z, z, z },
                        m_Surf = new[] { surf, surf, surf, surf, surf },
                        m_W = new[] { 12f, 12f, 12f, 12f, 12f },
                        m_Wet = int.MaxValue,
                        m_FlowsIn = false,
                        m_ParentX = x,
                        m_ParentZ = z,
                        m_ParentTx = 1f,
                        m_ParentTz = 0f,
                        m_ParentSurf = surf,
                    };
                    g.m_CreekInfos.Add(ck);
                    int at = g.m_CreekInfos.Count - 1;
                    return () => g.m_CreekInfos.RemoveAt(at);
                },
            },
            new Fault
            {
                // creek-shallow: creek channel < 1.45 m deep / < 6.5 m half-width (muddy brown worm ditch).
                Name = "shallow narrow creek ditch",
                Expect = new[] { "creek-shallow" },
                Tolerate = new[] { "creek-mouth-dam" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 1);
                    float g0 = Program.SamplePublic(g, x, z);
                    float surf = g0 - sea + 0.6f;
                    var ck = new CreekInfo
                    {
                        m_X = new[] { x - 400f, x - 350f, x - 300f, x - 250f, x - 200f, x - 150f, x - 100f, x - 50f, x },
                        m_Z = new[] { z, z, z, z, z, z, z, z, z },
                        m_Surf = new[] { surf, surf, surf, surf, surf, surf, surf, surf, surf },
                        m_W = new[] { 5f, 5f, 5f, 5f, 5f, 5f, 5f, 5f, 5f },
                        m_Wet = int.MaxValue,
                        m_FlowsIn = true,
                        m_ParentX = x,
                        m_ParentZ = z,
                        m_ParentTx = 1f,
                        m_ParentTz = 0f,
                        m_ParentSurf = surf,
                    };
                    g.m_CreekInfos.Add(ck);
                    int at = g.m_CreekInfos.Count - 1;
                    return () => g.m_CreekInfos.RemoveAt(at);
                },
            },
            new Fault
            {
                // rail-shallow-cut: 400 m rail stretch in mode -1 only 3.5 m below ground (open concrete trench).
                Name = "rail in 3.5 m shallow concrete trench",
                Expect = new[] { "rail-shallow-cut" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 2);
                    var rail = new PlannedNet { m_Kind = PlannedKind.Rail };
                    for (int i = 0; i < 6; i++)
                    {
                        float px = x + i * 80f, pz = z;
                        float gh = Program.SamplePublic(g, px, pz);
                        rail.m_X.Add(px);
                        rail.m_Z.Add(pz);
                        rail.m_Y.Add(gh - 3.5f);
                        rail.m_NaturalGround.Add(gh);
                        rail.m_Elevation.Add(-3.5f);
                        rail.m_Mode.Add(-1);
                        rail.m_UnderSea.Add(false);
                        rail.m_OverRiver.Add(false);
                    }
                    return AddNets(g, true, rail);
                },
            },
            new Fault
            {
                // road-shallow-cut: 400 m road stretch in mode -1 only 3.5 m below ground (open concrete trench).
                Name = "road in 3.5 m shallow concrete trench",
                Expect = new[] { "road-shallow-cut" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 2);
                    var road = new PlannedNet { m_Kind = PlannedKind.Road };
                    for (int i = 0; i < 6; i++)
                    {
                        float px = x + i * 80f, pz = z;
                        float gh = Program.SamplePublic(g, px, pz);
                        road.m_X.Add(px);
                        road.m_Z.Add(pz);
                        road.m_Y.Add(gh - 3.5f);
                        road.m_NaturalGround.Add(gh);
                        road.m_Elevation.Add(-3.5f);
                        road.m_Mode.Add(-1);
                        road.m_UnderSea.Add(false);
                        road.m_OverRiver.Add(false);
                    }
                    return AddNets(g, true, road);
                },
            },
            new Fault
            {
                // river-hairpin-spur: river centerline folds out 220 m and doubles back onto itself across a 30 m neck.
                Name = "river centerline folded into a 220 m dead-end hairpin spur",
                Expect = new[] { "river-hairpin-spur" },
                Tolerate = new[] { "river-bend", "river-dry-stretch", "river-bank-wall", "river-spills", "river-canyon", "stray-water" },
                Apply = g =>
                {
                    float[] sx = (float[])g.m_RiverLineX.Clone(), sz = (float[])g.m_RiverLineZ.Clone();
                    int k = mid;
                    float bx = sx[k], bz = sz[k];
                    float tx = sx[k + 1] - sx[k - 1], tz = sz[k + 1] - sz[k - 1];
                    float tl = Math.Max(1f, MathF.Sqrt(tx * tx + tz * tz));
                    float nx = -tz / tl, nz = tx / tl;
                    g.m_RiverLineX[k + 1] = bx + nx * 110f; g.m_RiverLineZ[k + 1] = bz + nz * 110f;
                    g.m_RiverLineX[k + 2] = bx + nx * 220f; g.m_RiverLineZ[k + 2] = bz + nz * 220f;
                    g.m_RiverLineX[k + 3] = bx + nx * 110f + (tx / tl) * 20f; g.m_RiverLineZ[k + 3] = bz + nz * 110f + (tz / tl) * 20f;
                    g.m_RiverLineX[k + 4] = bx + (tx / tl) * 25f; g.m_RiverLineZ[k + 4] = bz + (tz / tl) * 25f;
                    return () => { Array.Copy(sx, g.m_RiverLineX, sx.Length); Array.Copy(sz, g.m_RiverLineZ, sz.Length); };
                },
            },
            new Fault
            {
                // creek-lake-orphan: a lake-outflow creek whose source lake drained away, leaving it starting on dry land.
                Name = "lake outflow creek starting on dry flat ground with no connected lake",
                Expect = new[] { "creek-lake-orphan" },
                Tolerate = new[] { "creek-mouth-dam", "creek-shallow" },
                Apply = g =>
                {
                    (float x, float z) = FindLand(g, sea, 1);
                    float surf = Program.SamplePublic(g, x, z) - sea + 2.5f;
                    var ck = new CreekInfo
                    {
                        m_X = new[] { x - 200f, x - 150f, x - 100f, x - 50f, x },
                        m_Z = new[] { z, z, z, z, z },
                        m_Surf = new[] { surf, surf, surf, surf, surf },
                        m_W = new[] { 14f, 14f, 14f, 14f, 14f },
                        m_Wet = int.MaxValue,
                        m_FromLake = true,
                        m_ParentX = x,
                        m_ParentZ = z,
                        m_ParentTx = 1f,
                        m_ParentTz = 0f,
                        m_ParentSurf = surf,
                    };
                    g.m_CreekInfos.Add(ck);
                    int at = g.m_CreekInfos.Count - 1;
                    return () => g.m_CreekInfos.RemoveAt(at);
                },
            },
            new Fault
            {
                // river-bank-stub: a 55 m x 260 m (~1.4 ha) dead-end water trench sticking perpendicular out of the river bank on flat land.
                Name = "dead-end 260 m water stub protruding perpendicular from the river bank",
                Expect = new[] { "river-bank-stub" },
                Tolerate = new[] { "river-bank-wall", "river-spills", "stray-water", "terrain-spike", "grid-crease" },
                Apply = g =>
                {
                    float[] savedW = (float[])g.m_WaterSurface.Clone();
                    float[] savedH = (float[])g.m_Heights.Clone();
                    int k = mid;
                    float rx = g.m_RiverLineX[k], rz = g.m_RiverLineZ[k];
                    float tx = g.m_RiverLineX[k + 1] - g.m_RiverLineX[k - 1], tz = g.m_RiverLineZ[k + 1] - g.m_RiverLineZ[k - 1];
                    float tl = Math.Max(1f, MathF.Sqrt(tx * tx + tz * tz));
                    float nx = -tz / tl, nz = tx / tl;
                    float hw = g.m_RiverLineHalfWidth[k];
                    float sfc = sea + g.m_RiverLineSurface[k];
                    for (float d = hw; d <= hw + 260f; d += 10f)
                    {
                        for (float s = -25f; s <= 25f; s += 10f)
                        {
                            float wx = rx + nx * d + (tx / tl) * s, wz = rz + nz * d + (tz / tl) * s;
                            int cx = Math.Clamp((int)((wx + kHalf) / hcell), 0, n - 1), cz = Math.Clamp((int)((wz + kHalf) / hcell), 0, n - 1);
                            g.m_WaterSurface[cz * n + cx] = sfc;
                            int px0 = Math.Clamp(PX(wx), 1, r - 2), pz0 = Math.Clamp( PX(wz), 1, r - 2);
                            for (int dz = -1; dz <= 1; dz++)
                                for (int dx = -1; dx <= 1; dx++)
                                    g.m_Heights[(pz0 + dz) * r + (px0 + dx)] = Math.Min(g.m_Heights[(pz0 + dz) * r + (px0 + dx)], sfc - 3f);
                        }
                    }
                    return () => { Array.Copy(savedW, g.m_WaterSurface, savedW.Length); Array.Copy(savedH, g.m_Heights, savedH.Length); };
                },
            },
        };

        int failures = 0;
        var tested = new HashSet<string>();
        foreach (Fault f in faults)
        {
            Action undo = f.Apply(res);
            List<(string, string)> firedAll;
            try
            {
                firedAll = Sweep.Detect(req, res).ToList();
                if (Environment.GetEnvironmentVariable("ST_DEBUG") != null) foreach (var q in firedAll) Console.WriteLine("      " + q.Item1 + ": " + q.Item2);
            }
            finally
            {
                undo();
            }
            HashSet<string> fired = firedAll.Select(x => x.Item1).ToHashSet();
            var missing = f.Expect.Where(k => !fired.Contains(k)).ToList();
            var extra = fired.Where(k => !baseKinds.Contains(k) && !f.Expect.Contains(k) && !f.Tolerate.Contains(k)).ToList();
            bool ok = missing.Count == 0 && extra.Count == 0;
            if (ok)
            {
                tested.UnionWith(f.Expect);
            }
            Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {f.Name}: fired {(fired.Count == 0 ? "nothing" : string.Join(",", fired))}"
                + (missing.Count > 0 ? $"; MISSING {string.Join(",", missing)}" : "") + (extra.Count > 0 ? $"; UNEXPECTED {string.Join(",", extra)}" : ""));
            if (!ok)
            {
                failures++;
            }
        }
        // After undoing every fault the map must be clean again (the undo is exact).
        HashSet<string> after = Sweep.Detect(req, res).Select(x => x.Item1).ToHashSet();
        if (!after.SetEquals(baseKinds))
        {
            Console.WriteLine($"  FAIL base map findings changed after the undo: {string.Join(",", after)}");
            failures++;
        }
        int kindCount = CountKinds();
        Console.WriteLine($"faults tested: {tested.Count} kinds of {kindCount}");
        if (tested.Count < kindCount)
        {
            Console.WriteLine($"  FAIL fault coverage: tested {tested.Count} of {kindCount} detector kinds");
            failures++;
        }
        failures += CheckFlagsRead();
        failures += CheckRetryRestore();
        failures += CheckMixStreams();
        failures += RealismMetrics.SelfTest();
        failures += CheckMapCodeAndPreview();
        failures += CheckStageABInvariants();
        Console.WriteLine(failures == 0 ? "selftest PASSED" : $"selftest FAILED ({failures})");
        return failures == 0 ? 0 : 1;
    }

    /// Every switch in Flags.Known (not the legacy no-ops, not the numeric keys) must be asked for with Flag(...) or CachedFlag(ref field, ...) somewhere
    /// in Generation/*.cs, else setting it silently does nothing. Read from the source: many flags are only reached with
    /// certain maps or other flags, so no set of generated maps would read them all. Returns the number of failures.
    private static int CheckFlagsRead()
    {
        string gen = null;
        for (string d = AppContext.BaseDirectory; d != null && gen == null; d = System.IO.Path.GetDirectoryName(d))
        {
            string p = System.IO.Path.Combine(d, "Generation");
            if (System.IO.File.Exists(System.IO.Path.Combine(p, "Flags.cs"))) { gen = p; }
        }
        if (gen == null)
        {
            Console.WriteLine("  FAIL flags read: Generation/*.cs not found above the binary");
            return 1;
        }
        // Line comments removed, so a commented-out read does not count.
        string src = string.Join("\n", System.IO.Directory.GetFiles(gen, "*.cs").Select(f => System.IO.File.ReadAllText(f)));
        src = StripComments(src);
        var constants = typeof(Flags).GetFields().Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .ToLookup(f => (string)f.GetRawConstantValue(), f => f.Name);
        var switches = Flags.Known.Select(k => k.Name).ToList();
        var unread = switches.Where(name => !constants[name].Any(c => System.Text.RegularExpressions.Regex.IsMatch(src, $@"\b(?:Cached)?Flag\(\s*(?:ref\s+\w+\s*,\s*)?Flags\.{c}\b"))).ToList();
        Console.WriteLine(unread.Count == 0 ? $"  ok   flags read: all {switches.Count} switches are read by the generator"
            : $"  FAIL flags read: in Flags.Known but never read by the generator: {string.Join(", ", unread)}");
        return unread.Count == 0 ? 0 : 1;
    }

    /// Audit V12, on a map whose terminal-lake retry fails and restores the first river. No field of the generator or
    /// its result may differ from before the retry, so a written field that the restore does not cover fails here.
    /// (The old buggy prefix-only snapshot path behind no-retry-restore-all was retired in RIV25.) Returns the number of failures.
    private static int CheckRetryRestore()
    {
        const string spec = "Custom:414143935:sea=Island,land=Mountainous,river=IntoALake,lakes=Few,region=Random";
        GenRequest q = MapSpec.Parse(spec, false).BuildRequest(MapSpecOptions.Sweep());
        q.m_CheckRetryRestore = true;
        string[] diff = TerrainGenerator.Generate(q).m_RetryRestoreDiff;
        if (diff == null)
        {
            Console.WriteLine($"  FAIL retry restore: {spec} no longer takes the restore path; pick another map (log line \"back to the first\")");
            return 1;
        }
        bool ok = diff.Length == 0;
        Console.WriteLine(ok ? "  ok   retry restore: nothing left changed after failed terminal-lake retry"
            : $"  FAIL retry restore: left changed: [{string.Join(", ", diff)}]");
        return ok ? 0 : 1;
    }

    /// Audit V13: Custom maps with the sea set to Island, then to Coast, everything else on Random. By default the
    /// region, the land numbers, the river's widths (where both maps have a river; an island gets one less often) and
    /// the warp, drawn after the mix, must be the same. With no-mix-own-streams land and river must differ (else the check
    /// has gone blind). Only the style setup runs, no map is generated. Returns the number of failures.
    private static int CheckMixStreams()
    {
        const int kSeeds = 40;
        (RegionChoice region, StyleParams p) Roll(int seed, string sea)
        {
            GenRequest q = MapSpec.Parse($"Custom:{seed}:sea={sea},region=Random", false).BuildRequest(MapSpecOptions.Sweep());
            RegionChoice region = Biomes.Resolve(q.m_Region, q.m_Seed);
            var rng = new Rng(q.m_Seed);
            return (region, StyleParams.Create(q, ref rng, Biomes.Get(region)));
        }
        int region = 0, land = 0, river = 0, warp = 0, rivers = 0;
        for (int seed = 1; seed <= kSeeds; seed++)
        {
            var (ra, a) = Roll(seed, "Island");
            var (rb, b) = Roll(seed, "Coast");
            if (ra != rb) { region++; }
            if ((a.m_PlainsAmp, a.m_HillAmp, a.m_MtnAmp, a.m_MtnBias) != (b.m_PlainsAmp, b.m_HillAmp, b.m_MtnAmp, b.m_MtnBias)) { land++; }
            if (a.m_River && b.m_River)
            {
                rivers++;
                if ((a.m_RiverHalfWidth, a.m_ValleyWidth) != (b.m_RiverHalfWidth, b.m_ValleyWidth)) { river++; }
            }
            if (a.m_WarpAmp != b.m_WarpAmp) { warp++; }
        }
        bool ok = rivers > 0 && (region, land, river, warp) == (0, 0, 0, 0);
        Console.WriteLine(ok ? $"  ok   mix streams: Island -> Coast moves nothing else ({rivers} river pairs checked)"
            : $"  FAIL mix streams: Island -> Coast moved region {region}, land {land}, warp {warp} of {kSeeds}, river {river} of {rivers}");
        return ok ? 0 : 1;
    }

    /// <summary>Source text without // and /* */ comments; string and char literals are kept whole (a "//" inside one is not a comment).</summary>
    private static string StripComments(string src) =>
        System.Text.RegularExpressions.Regex.Replace(src, @"(""(?:\\.|[^""\\\r\n])*""|'(?:\\.|[^'\\\r\n])*')|//[^\r\n]*|/\*[\s\S]*?\*/", "$1");

    // Detector kinds in Sweep.cs: the fixed names (excluding synthetic "crash"), CheckLakeNear kinds, and net kinds (road/rail).
    // Counted from the source when it is found next to the binary, else the last known count.
    private static int CountKinds()
    {
        for (string d = AppContext.BaseDirectory; d != null; d = System.IO.Path.GetDirectoryName(d))
        {
            foreach (string p in new[] { System.IO.Path.Combine(d, "Sweep.cs"), System.IO.Path.Combine(d, "Preview", "Sweep.cs") })
            {
                if (System.IO.File.Exists(p))
                {
                    string src = StripComments(System.IO.File.ReadAllText(p));
                    var fixedSet = System.Text.RegularExpressions.Regex.Matches(src, "Add\\(\\(\"([a-z0-9-]+)\"")
                        .Select(x => x.Groups[1].Value).Where(v => v != "crash").ToHashSet();
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(src, "CheckLakeNear\\([^;]+?\"([a-z0-9-]+)\""))
                    {
                        fixedSet.Add(m.Groups[1].Value);
                    }
                    int netKinds = System.Text.RegularExpressions.Regex.Matches(src, "Add\\(\\(name \\+ \"-([a-z0-9-]+)\"").Select(x => x.Groups[1].Value).Distinct().Count();
                    return fixedSet.Count + 2 * netKinds;
                }
            }
        }
        return 58;
    }

    /// Raises one height pixel by `rise` metres. Returns the undo.
    private static Action Spike(GenResult g, int x, int z, float rise)
    {
        int i = z * g.m_Resolution + x;
        float old = g.m_Heights[i];
        g.m_Heights[i] = old + rise;
        return () => g.m_Heights[i] = old;
    }

    /// Rewrites the heights near river points k0..k1: f(height, river water level, distance from the bank edge, metres along the line from the nearest end of the stretch) -> new height.
    /// Each pixel is judged against its nearest piece of the line. Returns the undo.
    private static Action Reshape(GenResult g, int k0, int k1, float reach, float sea, Func<float, float, float, float, float> f)
    {
        float[] saved = (float[])g.m_Heights.Clone();
        int r = g.m_Resolution;
        float px = 2f * kHalf / r;
        float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue, maxW = 0f;
        int kEnd = Math.Min(k1 + 1, g.m_RiverLineX.Length - 1);
        for (int k = k0; k <= kEnd; k++)
        {
            minX = Math.Min(minX, g.m_RiverLineX[k]); maxX = Math.Max(maxX, g.m_RiverLineX[k]);
            minZ = Math.Min(minZ, g.m_RiverLineZ[k]); maxZ = Math.Max(maxZ, g.m_RiverLineZ[k]);
            maxW = Math.Max(maxW, g.m_RiverLineHalfWidth[k]);
        }
        float ext = maxW + reach;
        int x0 = Math.Clamp((int)((minX - ext + kHalf) / px), 0, r - 1), x1 = Math.Clamp((int)((maxX + ext + kHalf) / px), 0, r - 1);
        int z0 = Math.Clamp((int)((minZ - ext + kHalf) / px), 0, r - 1), z1 = Math.Clamp((int)((maxZ + ext + kHalf) / px), 0, r - 1);
        for (int z = z0; z <= z1; z++)
        {
            for (int x = x0; x <= x1; x++)
            {
                float qx = -kHalf + (x + 0.5f) * px, qz = -kHalf + (z + 0.5f) * px;
                float best = float.MaxValue, bw = 0f, bs = 0f, bu = 0f;
                bool beyondEnd = false;   // nearest point is the stretch's end: leave it alone (a ramp there would dam the channel)
                for (int k = k0; k <= k1; k++)
                {
                    float ax = g.m_RiverLineX[k], az = g.m_RiverLineZ[k], bx = g.m_RiverLineX[k + 1] - ax, bz = g.m_RiverLineZ[k + 1] - az;
                    float t = Math.Clamp(((qx - ax) * bx + (qz - az) * bz) / Math.Max(1e-3f, bx * bx + bz * bz), 0f, 1f);
                    float d = MathF.Sqrt((qx - ax - bx * t) * (qx - ax - bx * t) + (qz - az - bz * t) * (qz - az - bz * t));
                    if (d < best)
                    {
                        best = d;
                        beyondEnd = k == k0 && t == 0f || k == k1 && t == 1f;
                        bu = Math.Min(k - k0 + t, k1 + 1 - k - t) * 50f;
                        bw = g.m_RiverLineHalfWidth[k] + (g.m_RiverLineHalfWidth[k + 1] - g.m_RiverLineHalfWidth[k]) * t;
                        bs = g.m_RiverLineSurface[k] + (g.m_RiverLineSurface[k + 1] - g.m_RiverLineSurface[k]) * t;
                    }
                }
                if (best - bw < reach && !beyondEnd)
                {
                    g.m_Heights[z * r + x] = f(g.m_Heights[z * r + x], sea + bs, best - bw, bu);
                }
            }
        }
        return () => Array.Copy(saved, g.m_Heights, saved.Length);
    }

    /// The (skip)th open dry-land spot: land above the sea, no water within ~600 m, 1500 m+ from the river and the start tiles.
    private static (float x, float z) FindLand(GenResult g, float sea, int skip)
    {
        int n = g.m_HydroResolution;
        float cell = 2f * kHalf / n;
        bool Dry(float x, float z)
        {
            int cx = Math.Clamp((int)((x + kHalf) / cell), 0, n - 1), cz = Math.Clamp((int)((z + kHalf) / cell), 0, n - 1);
            return g.m_WaterSurface[cz * n + cx] < -1e6f && Program.SamplePublic(g, x, z) > sea + 3f;
        }
        var found = new List<(float, float)>();
        for (float z = -kHalf + 1500f; z < kHalf - 1500f; z += 500f)
        {
            for (float x = -kHalf + 1500f; x < kHalf - 1500f; x += 500f)
            {
                bool ok = Math.Abs(x + 800f) + Math.Abs(z - 600f) > 3500f && found.All(p => Math.Abs(p.Item1 - x) + Math.Abs(p.Item2 - z) > 1500f);
                for (int a = 0; ok && a < 8; a++)
                {
                    float ca = MathF.Cos(a * MathF.PI / 4f), sa = MathF.Sin(a * MathF.PI / 4f);
                    ok = Dry(x + ca * 120f, z + sa * 120f) && Dry(x + ca * 300f, z + sa * 300f) && Dry(x + ca * 600f, z + sa * 600f);
                }
                for (int k = 0; ok && k < g.m_RiverLineX.Length; k += 2)
                {
                    ok = Math.Abs(g.m_RiverLineX[k] - x) + Math.Abs(g.m_RiverLineZ[k] - z) > 1500f;
                }
                for (int p = 0; ok && g.m_Planned != null && p < g.m_Planned.Count; p++)
                {
                    PlannedNet net = g.m_Planned[p];
                    for (int k = 0; ok && k < net.Count; k++)
                    {
                        ok = Math.Abs(net.m_X[k] - x) + Math.Abs(net.m_Z[k] - z) > 600f;
                    }
                }
                if (ok && Dry(x, z))
                {
                    found.Add((x, z));
                }
            }
        }
        if (found.Count <= skip)
        {
            throw new InvalidOperationException($"selftest: no open dry land spot #{skip} on the base map");
        }
        return found[skip];
    }

    private static (float, float)[] Line(float x0, float z0, float x1, float z1, float step)
    {
        int k = Math.Max(1, (int)Math.Round(MathF.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0)) / step));
        var pts = new (float, float)[k + 1];
        for (int i = 0; i <= k; i++)
        {
            pts[i] = (x0 + (x1 - x0) * i / k, z0 + (z1 - z0) * i / k);
        }
        return pts;
    }

    /// A synthetic planned net: every point in the same mode (1 bridge, 0 ground); height `y`, or the ground when null.
    private static PlannedNet Net(GenResult g, PlannedKind kind, (float x, float z)[] pts, sbyte mode, float? y)
    {
        var net = new PlannedNet { m_Kind = kind };
        foreach ((float x, float z) in pts)
        {
            float ground = Program.SamplePublic(g, x, z), yy = y ?? ground;
            net.m_X.Add(x); net.m_Z.Add(z); net.m_Y.Add(yy); net.m_Elevation.Add(yy - ground);
            net.m_Mode.Add(mode); net.m_UnderSea.Add(false); net.m_OverRiver.Add(false);
        }
        return net;
    }

    /// Replaces the plan with these nets; with `startAtRoad` the start centre is moved to the road's first point (road-misses-start would
    /// otherwise fire for every synthetic road). Returns the undo.
    private static Action AddNets(GenResult g, bool startAtRoad, params PlannedNet[] nets)
    {
        float[] oldStart = g.m_StartCentre;
        var oldPlan = g.m_Planned.ToList();   // the base map has its own avenue and railway: set them aside, the faults supply theirs
        g.m_Planned.Clear();
        g.m_Planned.AddRange(nets);
        PlannedNet road = nets.FirstOrDefault(q => q.m_Kind == PlannedKind.Road);
        if (road != null && !nets.Any(q => q.m_Kind == PlannedKind.Rail))
        {
            // A quiet railway 600 m off the avenue's start, so that no-railway stays silent for the road faults.
            float rx = road.m_X[0], rz = road.m_Z[0] + 600f, ry = Program.SamplePublic(g, rx, rz) + 10f;
            g.m_Planned.Add(Net(g, PlannedKind.Rail, new[] { (rx, rz), (rx + 100f, rz) }, 1, ry));
        }
        if (startAtRoad && road != null)
        {
            g.m_StartCentre = new[] { road.m_X[0], road.m_Z[0] };
        }
        return () => { g.m_Planned.Clear(); g.m_Planned.AddRange(oldPlan); g.m_StartCentre = oldStart; };
    }

    private static float Smooth(float t) { t = Math.Clamp(t, 0f, 1f); return t * t * (3f - 2f * t); }

    private static Action Pit(GenResult g, (float x, float z) at, float radius, float level)
    {
        float[] saved = (float[])g.m_Heights.Clone();
        int r = g.m_Resolution;
        float px = 2f * kHalf / r;
        for (int z = 0; z < r; z++)
        {
            for (int x = 0; x < r; x++)
            {
                float dx = -kHalf + (x + 0.5f) * px - at.x, dz = -kHalf + (z + 0.5f) * px - at.z;
                float d = MathF.Sqrt(dx * dx + dz * dz);
                if (d < radius + 150f)
                {
                    // Flat floor, then a smoothstep back to the ground (a sharp rim would read as a terrain spike).
                    float t = Smooth((d - radius) / 150f);
                    g.m_Heights[z * r + x] = level + (g.m_Heights[z * r + x] - level) * t;
                }
            }
        }
        return () => Array.Copy(saved, g.m_Heights, saved.Length);
    }

    /// A smooth ramp of `amp` metres rising along +x over 300 m around (cx, cz) (max slope ~1.5 x amp / 300). Returns the undo.
    private static Action Ramp(GenResult g, float cx, float cz, float amp)
    {
        float[] saved = (float[])g.m_Heights.Clone();
        int r = g.m_Resolution;
        float px = 2f * kHalf / r;
        for (int z = 0; z < r; z++)
        {
            for (int x = 0; x < r; x++)
            {
                float dx = -kHalf + (x + 0.5f) * px - cx, dz = -kHalf + (z + 0.5f) * px - cz;
                if (Math.Abs(dx) < 150f && Math.Abs(dz) < 400f)
                {
                    g.m_Heights[z * r + x] += amp * Smooth((dx + 150f) / 300f) * (1f - Smooth((Math.Abs(dz) - 250f) / 150f));
                }
            }
        }
        return () => Array.Copy(saved, g.m_Heights, saved.Length);
    }

    /// Water over a rectangle (hydro cells whose centre lies inside), its surface 2 m above the highest ground in it, so that every cell reads wet. Returns the undo.
    private static Action Slab(GenResult g, float x0, float x1, float z0, float z1)
    {
        float[] saved = (float[])g.m_WaterSurface.Clone();
        int n = g.m_HydroResolution;
        float cell = 2f * kHalf / n;
        var cells = new List<int>();
        float top = float.MinValue;
        for (int z = 0; z < n; z++)
        {
            for (int x = 0; x < n; x++)
            {
                float qx = -kHalf + (x + 0.5f) * cell, qz = -kHalf + (z + 0.5f) * cell;
                if (qx >= x0 && qx <= x1 && qz >= z0 && qz <= z1)
                {
                    cells.Add(z * n + x);
                    top = Math.Max(top, Program.SamplePublic(g, qx, qz));
                }
            }
        }
        foreach (int c in cells)
        {
            g.m_WaterSurface[c] = top + 2f;
        }
        return () => Array.Copy(saved, g.m_WaterSurface, saved.Length);
    }

    private static int CheckMapCodeAndPreview()
    {
        int fail = 0;
        var cases = new[]
        {
            new MapCode.Data { Preset = MapStyle.Surprise, Region = RegionChoice.BaseMap, Streams = StreamChoice.Normal, Hilliness = 1f, WaterAmount = 1f, ResourceAmount = 1f, ForestAmount = 1f, Seed = 42, BaseMap = "*" },
            new MapCode.Data { Preset = MapStyle.Coast, Region = RegionChoice.Fjords, Streams = StreamChoice.Many, Hilliness = 1.4f, WaterAmount = 0.8f, ResourceAmount = 1.2f, ForestAmount = 0.7f, Seed = 203, BaseMap = "*" },
            new MapCode.Data { Preset = MapStyle.Coast, River = RiverChoice.FromTheHills, Region = RegionChoice.Fjords, Streams = StreamChoice.Many, Hilliness = 1.4f, WaterAmount = 0.8f, ResourceAmount = 1.2f, ForestAmount = 0.7f, Seed = 203, BaseMap = "*" },
            new MapCode.Data { Preset = MapStyle.Lakes, River = RiverChoice.None, Region = RegionChoice.Subarctic, Streams = StreamChoice.None, Hilliness = 1f, WaterAmount = 1f, ResourceAmount = 1f, ForestAmount = 1f, Seed = 99, BaseMap = "*" },
            new MapCode.Data { Preset = MapStyle.Custom, Sea = SeaChoice.Coast, Land = LandChoice.Mountainous, River = RiverChoice.IntoALake, Lakes = LakeChoice.Few, Region = RegionChoice.Desert, Streams = StreamChoice.None, Hilliness = 2f, WaterAmount = 0.5f, ResourceAmount = 0.6f, ForestAmount = 0f, Seed = 812, BaseMap = "Mountain Village" },
        };
        foreach (MapCode.Data d in cases)
        {
            string code = MapCode.Encode(d);
            if (!MapCode.TryDecode(code, out MapCode.Data back)
                || back.Preset != d.Preset || back.River != d.River || back.Region != d.Region || back.Streams != d.Streams
                || back.Seed != d.Seed || back.BaseMap != d.BaseMap
                || Math.Abs(back.Hilliness - d.Hilliness) > 0.01f || Math.Abs(back.WaterAmount - d.WaterAmount) > 0.01f
                || Math.Abs(back.ResourceAmount - d.ResourceAmount) > 0.01f || Math.Abs(back.ForestAmount - d.ForestAmount) > 0.01f
                || (d.Preset == MapStyle.Custom && (back.Sea != d.Sea || back.Land != d.Land || back.Lakes != d.Lakes)))
            {
                Console.WriteLine($"FAIL MapCode round-trip: '{code}'");
                fail++;
            }
        }
        if (!MapCode.TryDecode("RM1-CO-FJ-M-14.8.12.7-1-203", out MapCode.Data legacy)
            || legacy.Preset != MapStyle.Coast || legacy.River != RiverChoice.Random || legacy.Seed != 203)
        {
            Console.WriteLine("FAIL MapCode legacy bare-preset decode");
            fail++;
        }
        if (!MapCode.TryDecode("RM1-CU.C.M.E.F-DE-0-20.5.6.0-0-812@Mountain Village", out MapCode.Data legacyOwn0)
            || legacyOwn0.River != RiverChoice.IntoALake || legacyOwn0.Seed != 812 || legacyOwn0.BaseMap != "Mountain Village")
        {
            Console.WriteLine("FAIL MapCode legacy own=0 backwards-compatible decode");
            fail++;
        }
        foreach (string bad in new[] { "", "RM2-SU-BM-N-10.10.10.10-1-42", "RM1-XX-BM-N-10.10.10.10-1-42", "RM1-SU-BM-N-99.10.10.10-1-42", "RM1-SU-BM-N-10.10.10.10-1-0" })
        {
            if (MapCode.TryDecode(bad, out _))
            {
                Console.WriteLine($"FAIL MapCode accepted invalid '{bad}'");
                fail++;
            }
        }
        string thumb = PreviewImage.GetCardThumbnailDataUrl();
        if (thumb == null || !thumb.StartsWith("data:image/png;base64,", StringComparison.Ordinal) || thumb.Length < 4000)
        {
            Console.WriteLine("FAIL PreviewImage card thumbnail invalid");
            fail++;
        }
        var preq = Program.SyntheticRequestPublic();
        preq.m_Style = MapStyle.Coast;
        preq.m_Region = RegionChoice.Fjords;
        preq.m_Seed = 203;
        preq.m_Resolution = 1024;
        preq.m_WorldResolution = 1024;
        preq.m_TreeTarget = 0;
        preq.m_ChooseStart = true;
        preq.m_StartTileCount = 9;
        preq.m_Constraints.Clear();
        GenResult pres = TerrainGenerator.Generate(preq);
        byte[] png = PreviewImage.RenderResultPng(pres, preq.m_SeaLevel, 256);
        if (png.Length < 4000 || png[0] != 137 || png[1] != 80 || png[2] != 78 || png[3] != 71)
        {
            Console.WriteLine($"FAIL PreviewImage 1024->256 PNG invalid (len {png.Length})");
            fail++;
        }
        // Track 3 default ON check: procedural rocks + playable & world painted surfaces.
        if (pres.m_RockX.Count < 100 || pres.m_RockX.Count > 14000
            || pres.m_RockZ.Count != pres.m_RockX.Count || pres.m_RockRot.Count != pres.m_RockX.Count || pres.m_RockTier.Count != pres.m_RockX.Count)
        {
            Console.WriteLine($"FAIL Track 3a procedural-rocks count invalid ({pres.m_RockX.Count})");
            fail++;
        }
        if (pres.m_SurfaceSplatResolution != 1024 || pres.m_SurfaceSplat == null || pres.m_SurfaceSplat.Length != 1024 * 1024 * 4)
        {
            Console.WriteLine("FAIL Track 3b playable surface splat missing or wrong size");
            fail++;
        }
        else
        {
            long[] chSum = new long[4];
            for (int i = 0; i < pres.m_SurfaceSplat.Length; i += 4)
            {
                chSum[0] += pres.m_SurfaceSplat[i];
                chSum[1] += pres.m_SurfaceSplat[i + 1];
                chSum[2] += pres.m_SurfaceSplat[i + 2];
                chSum[3] += pres.m_SurfaceSplat[i + 3];
            }
            for (int c = 0; c < 4; c++)
            {
                if (chSum[c] == 0)
                {
                    Console.WriteLine($"FAIL Track 3b playable surface splat channel Extra{c + 1} is all zero");
                    fail++;
                }
            }
        }
        if (pres.m_WorldSurfaceSplat == null || pres.m_WorldSurfaceSplat.Length != 1024 * 1024 * 2)
        {
            Console.WriteLine("FAIL Track 3b world surface splat missing or wrong size");
            fail++;
        }
        // Track 3 opt-out check: no-procedural-rocks & no-painted-surfaces leave buffers empty/null.
        preq.SetFlag(Flags.NoProceduralRocks);
        preq.SetFlag(Flags.NoPaintedSurfaces);
        preq.m_WorldResolution = 0;
        GenResult offRes = TerrainGenerator.Generate(preq);
        if (offRes.m_RockX.Count != 0 || offRes.m_SurfaceSplat != null || offRes.m_WorldSurfaceSplat != null)
        {
            Console.WriteLine("FAIL Track 3 generated rocks/splats when no-* opt-out flags were set");
            fail++;
        }
        return fail;
    }

    /// <summary>
    /// Milestone 4 architectural invariants:
    ///   1. Zero land-tunnel roof lifting (non-undersea Tunnel constraints have cover == 0 and Stage B never lifts rock over them).
    ///   2. Zero Stage-B freshwater modification (0.000 m height delta on every Stage-A wet freshwater 1024 cell).
    ///   3. 1024 UI preview vs 4096 full load agreement on starting area and planned connections.
    /// </summary>
    private static int CheckStageABInvariants()
    {
        int fail = 0;
        var cases = new (MapStyle style, RegionChoice region, int seed)[]
        {
            (MapStyle.Mountains, RegionChoice.Alpine, 308),
            (MapStyle.RiverValley, RegionChoice.Continental, 109),
        };
        int landTunnelsChecked = 0;
        foreach (var tc in cases)
        {
            GenRequest BuildReq(int res)
            {
                var r = Program.SyntheticRequestPublic();
                r.m_Style = tc.style;
                r.m_Region = tc.region;
                r.m_Seed = tc.seed;
                r.m_Resolution = res;
                r.m_WorldResolution = 0;
                r.m_TreeTarget = 0;
                r.m_ChooseStart = true;
                r.m_StartTileCount = 9;
                r.m_Constraints.Clear();
                r.m_CaptureDiscover = res == 4096;
                r.m_DiscoverNaturalRes = 1024;
                return r;
            }

            GenRequest req4096 = BuildReq(4096);
            GenResult res4096 = TerrainGenerator.Generate(req4096);

            // 1. Zero land-tunnel roof lift invariant.
            float sea = req4096.m_SeaLevel;
            int n = res4096.m_HydroResolution;
            float[] nat1024 = res4096.m_NaturalHeights512;
            if (nat1024 == null || nat1024.Length != n * n)
            {
                Console.WriteLine($"FAIL StageA/B invariant {tc.style}:{tc.seed}: missing 1024 Stage-A natural snapshot");
                fail++;
                continue;
            }
            foreach (Constraint c in req4096.m_Constraints)
            {
                if (c.m_Kind == ConstraintKind.Tunnel && c.m_Cover > 0f)
                {
                    // Only undersea island tunnels may carry seabed cover; inland Mountains/RiverValley have none.
                    Console.WriteLine($"FAIL StageA/B invariant {tc.style}:{tc.seed}: non-undersea Tunnel constraint has cover={c.m_Cover:F1} m");
                    fail++;
                    break;
                }
            }
            int f = res4096.m_Resolution / n;
            foreach (PlannedNet net in res4096.m_Planned)
            {
                if (net.m_Covered == null) continue;
                for (int i = 1; i + 1 < net.Count; i++)
                {
                    if (net.m_UnderSea[i] || !net.m_Covered[i] || !net.m_Covered[i - 1] || !net.m_Covered[i + 1]) continue;
                    landTunnelsChecked++;
                    int cx = Math.Clamp((int)((net.m_X[i] + kHalf) / (2f * kHalf / n)), 0, n - 1);
                    int cz = Math.Clamp((int)((net.m_Z[i] + kHalf) / (2f * kHalf / n)), 0, n - 1);
                    float stageAH = nat1024[cz * n + cx];
                    float sum4 = 0f;
                    for (int dz = 0; dz < f; dz++)
                    {
                        int row = (cz * f + dz) * res4096.m_Resolution + cx * f;
                        for (int dx = 0; dx < f; dx++) sum4 += res4096.m_Heights[row + dx];
                    }
                    float finalCellH = sum4 / (f * f);
                    if (finalCellH - stageAH > 0.01f)
                    {
                        Console.WriteLine($"FAIL StageA/B invariant {tc.style}:{tc.seed}: land tunnel {net.m_Kind} lifted ground +{finalCellH - stageAH:F3} m at ({net.m_X[i]:F0},{net.m_Z[i]:F0})");
                        fail++;
                        break;
                    }
                }
            }

            // 2. Zero freshwater-cell modification by Stage B invariant (exact 1024 block average vs Stage A).
            float maxFreshDelta = 0f;
            int freshCells = 0, worstCi = -1;
            for (int cz = 0; cz < n; cz++)
            {
                for (int cx = 0; cx < n; cx++)
                {
                    int ci = cz * n + cx;
                    float ws = res4096.m_WaterSurface[ci];
                    float hA = nat1024[ci];
                    if (ws <= hA + 0.05f || Math.Abs(ws - sea) <= 0.25f) continue;
                    freshCells++;
                    float sum = 0f;
                    for (int dz = 0; dz < f; dz++)
                    {
                        int row = (cz * f + dz) * res4096.m_Resolution + cx * f;
                        for (int dx = 0; dx < f; dx++) sum += res4096.m_Heights[row + dx];
                    }
                    float delta = Math.Abs(sum / (f * f) - hA);
                    if (delta > maxFreshDelta) { maxFreshDelta = delta; worstCi = ci; }
                }
            }
            if (freshCells < 50 || maxFreshDelta > 0.001f)
            {
                Console.WriteLine($"FAIL StageA/B invariant {tc.style}:{tc.seed}: freshwater modified by Stage B (cells={freshCells}, maxDelta={maxFreshDelta:F4} m at ci={worstCi})");
                fail++;
            }

            // 3. 1024 preview == 4096 map load start & route match invariant.
            GenRequest req1024 = BuildReq(1024);
            GenResult res1024 = TerrainGenerator.Generate(req1024);
            (float sx4, float sz4) = StartCenter(req4096);
            (float sx1, float sz1) = StartCenter(req1024);
            float startDiff = MathF.Sqrt((sx4 - sx1) * (sx4 - sx1) + (sz4 - sz1) * (sz4 - sz1));
            PlannedNet road4 = res4096.m_Planned.Find(p => p.m_Kind == PlannedKind.Road);
            PlannedNet road1 = res1024.m_Planned.Find(p => p.m_Kind == PlannedKind.Road);
            float roadEndDiff = road4 != null && road1 != null
                ? MathF.Sqrt(MathF.Pow(road4.m_X[road4.Count - 1] - road1.m_X[road1.Count - 1], 2f)
                           + MathF.Pow(road4.m_Z[road4.Count - 1] - road1.m_Z[road1.Count - 1], 2f))
                : float.PositiveInfinity;
            Console.WriteLine($"selftest StageA/B {tc.style}:{tc.seed}: freshCells={freshCells} maxFreshDelta={maxFreshDelta:F5} m, 1024vs4096 startDiff={startDiff:F0} m roadEndDiff={roadEndDiff:F0} m");
            if (startDiff > 250f || road4 == null || road1 == null || roadEndDiff > 800f)
            {
                Console.WriteLine($"FAIL StageA/B invariant {tc.style}:{tc.seed}: 1024 preview diverged from 4096 load (startDiff={startDiff:F0} m, roadEndDiff={roadEndDiff:F0} m)");
                fail++;
            }
        }
        if (landTunnelsChecked == 0)
        {
            Console.WriteLine("FAIL StageA/B invariant: no interior land tunnel points exercised on Mountains:308 / RiverValley:109");
            fail++;
        }
        else
        {
            Console.WriteLine($"selftest StageA/B land tunnels verified zero-lift: {landTunnelsChecked} interior points");
        }
        return fail;
    }

    private static (float x, float z) StartCenter(GenRequest req)
    {
        float sx = 0f, sz = 0f;
        int n = 0;
        foreach (float[] poly in req.m_StartAreas)
        {
            for (int i = 0; i + 1 < poly.Length; i += 2) { sx += poly[i]; sz += poly[i + 1]; n++; }
        }
        return n > 0 ? (sx / n, sz / n) : (0f, 0f);
    }

    private static Action Pond(GenResult g, (float x, float z) at, float radius, float level)
    {
        float[] saved = (float[])g.m_WaterSurface.Clone();
        int n = g.m_HydroResolution;
        float cell = 2f * kHalf / n;
        for (int z = 0; z < n; z++)
        {
            for (int x = 0; x < n; x++)
            {
                float dx = -kHalf + (x + 0.5f) * cell - at.x, dz = -kHalf + (z + 0.5f) * cell - at.z;
                if (dx * dx + dz * dz < radius * radius)
                {
                    g.m_WaterSurface[z * n + x] = level;
                }
            }
        }
        return () => Array.Copy(saved, g.m_WaterSurface, saved.Length);
    }
}
