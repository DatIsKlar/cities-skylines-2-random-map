using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using RandomMap.Generation;

// The parts of Program that the sweep runs for every map (request building, height sampling, spill count). Moved here
// verbatim from Program.cs so that SweepCache can hash exactly the sources that can change a sweep's results (editing
// the rest of Program.cs, SelfTest.cs or NoiseTest.cs does not invalidate the result cache).
internal static partial class Program
{
    private const float kPlayableHalf = GenRequest.kPlayableHalf;
    private const float kPlayableSize = 2f * kPlayableHalf;
    /// <summary>A point clamped 1 m inside the playable edge, so a sample taken there stays on the map.</summary>
    private const float kClampInset = kPlayableHalf - 1f;

    /// <summary>
    /// Ground cells a source would flood outside its planned lake or river: cells within its radius, below its level,
    /// planned dry, mapped to the first flooding source index. skip: cells to leave out.
    /// </summary>
    internal static Dictionary<int, int> SpillCellOwners(GenResult res, Func<float, float, bool> skip = null)
    {
        int n = res.m_HydroResolution;
        float cell = kPlayableSize / n;
        var owner = new Dictionary<int, int>();
        for (int s = 0; s < res.m_Lakes.Count; s++)
        {
            LakeSource l = res.m_Lakes[s];
            int cx = (int)((l.m_X + kPlayableHalf) / cell), cz = (int)((l.m_Z + kPlayableHalf) / cell);
            int r = (int)(l.m_Radius / cell) + 1;
            for (int dz = -r; dz <= r; dz++)
                for (int dx = -r; dx <= r; dx++)
                {
                    int x = cx + dx, z = cz + dz;
                    if (x < 0 || z < 0 || x >= n || z >= n || (dx * dx + dz * dz) * cell * cell > l.m_Radius * l.m_Radius) continue;
                    int c = z * n + x;
                    float wx = -kPlayableHalf + (x + 0.5f) * cell, wz = -kPlayableHalf + (z + 0.5f) * cell;
                    float g = Sample(res, wx, wz);
                    if (g < l.m_Level - 0.3f && res.m_WaterSurface[c] < g && (skip == null || !skip(wx, wz))) owner.TryAdd(c, s);
                }
        }
        return owner;
    }

    private static int SpillCells(GenResult res, Func<float, float, bool> skip = null) => SpillCellOwners(res, skip).Count;

    internal static float Dist2D(float x0, float z0, float x1, float z1) =>
        (float)Math.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0));

    internal static bool SegmentsCross(float ax, float az, float bx, float bz, float cx, float cz, float dx, float dz)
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

    internal static float SamplePublic(GenResult res, float x, float z) => Sample(res, x, z);
    internal static int SpillCellsPublic(GenResult res, Func<float, float, bool> skip = null) => SpillCells(res, skip);
    internal static GenRequest SyntheticRequestPublic() => SyntheticRequest();
    internal static GenRequest LoadRequestPublic(string path) => LoadRequest(path);

    /// <summary>Ground height at a point, delegated to <see cref="GenResult.SampleHeight"/>.</summary>
    private static float Sample(GenResult res, float x, float z) => res.SampleHeight(x, z);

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
            // Fields each row type reads (f[1]..f[n]); a short row is a clear error, not an IndexOutOfRangeException.
            int fields = f[0] switch { "sea" or "hilliness" or "water" => 1, "range" => 2, "seg" => 8, _ => 0 };
            if (f.Length <= fields)
            {
                throw new ArgumentException($"{path}: '{f[0]}' row has {f.Length - 1} field(s), needs at least {fields}");
            }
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
}
