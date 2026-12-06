using System;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>Metres cut by erosion on the control grid (0 where none), subtracted in FinalHeight.</summary>
        private float[] m_Erosion;

        /// <summary>
        /// Gullies on the hill and mountain sides: the finished ground (roads, river and valleys included) is drained on
        /// the control grid, and each cell is cut by stream power, k * sqrt(catchment) * slope, so water gathering on
        /// steep ground carves branching gullies while plains stay as they are. Two rounds, each drained again. Kept off
        /// roads, rail, tunnels, the starting area, the river, the shore and the map edge, which fade in over ~150 m.
        /// Runs before the tributaries, so they follow the eroded ground.
        /// </summary>
        private void BuildErosion()
        {
            m_Erosion = null;
            float strength = m_Req.m_Erosion * (m_Out.m_Biome?.m_ErosionScale ?? 1f);
            if (strength <= 0f)
            {
                return;
            }
            int n = kCtrlRes;
            var g = new float[n * n];
            Parallel.For(0, n, z =>
            {
                float wz = -kHalf + (z + 0.5f) * kCtrlCell;
                for (int x = 0; x < n; x++)
                {
                    g[z * n + x] = FinalHeight(-kHalf + (x + 0.5f) * kCtrlCell, wz, false);
                }
            });

            // Where erosion may act: 1 on open land, fading out near anything planned.
            var keep = new float[n * n];
            Parallel.For(0, n, z =>
            {
                float wz = -kHalf + (z + 0.5f) * kCtrlCell;
                for (int x = 0; x < n; x++)
                {
                    int i = z * n + x;
                    float wx = -kHalf + (x + 0.5f) * kCtrlCell;
                    float built = Math.Max(Math.Max(Mask(m_RoadMask, x, z), Mask(m_GroundW, x, z)),
                        Math.Max(Math.Max(Mask(m_TunnelW, x, z), Mask(m_ElevW, x, z)), Mask(m_StartMask, x, z)));
                    float k = built > 0.001f ? 0f : 1f;
                    RiverSample rv = SampleRiver(wx, wz);
                    if (rv.m_Has)
                    {
                        k *= SmoothStep(rv.m_W + 60f, rv.m_W + 250f, rv.m_D);
                    }
                    k *= SmoothStep(4f, 15f, g[i]);
                    float edge = kHalf - Math.Max(Math.Abs(wx), Math.Abs(wz));
                    k *= SmoothStep(100f, 400f, edge);
                    keep[i] = k;
                }
            });
            // Spread the "built" zero outwards so the cut fades in over ~150 m around it.
            keep = MinFilter(keep, n, 4);
            keep = BoxBlur(keep, n, 5);

            var cut = new float[n * n];
            float cellArea = kCtrlCell * kCtrlCell;
            for (int round = 0; round < 2; round++)
            {
                var h = new float[n * n];
                for (int i = 0; i < h.Length; i++)
                {
                    h[i] = g[i] - cut[i];
                }
                DrainGrid(h, n, out int[] parent, out int[] acc);
                var e = new float[n * n];
                Parallel.For(0, n, z =>
                {
                    for (int x = 0; x < n; x++)
                    {
                        int i = z * n + x;
                        int p = parent[i];
                        if (p < 0 || keep[i] <= 0f)
                        {
                            continue;
                        }
                        float d = (p % n == x || p / n == z) ? kCtrlCell : kCtrlCell * 1.41421356f;
                        float slope = Math.Max(0f, (h[i] - h[p]) / d);
                        // sqrt of the catchment in hectares: 1 on a bare slope, ~30 in a big gully.
                        float a = (float)Math.Sqrt(acc[i] * cellArea / 10000f);
                        e[i] = Math.Min(20f, 7f * strength * a * Math.Min(slope, 1.2f)) * keep[i];
                    }
                });
                // A gully a few cells wide with sloping sides, not a one-cell slot.
                e = BoxBlur(e, n, 1);
                for (int i = 0; i < cut.Length; i++)
                {
                    cut[i] = Math.Min(cut[i] + e[i], 30f * strength);
                }
            }
            float sum = 0f, max = 0f;
            int cells = 0;
            for (int i = 0; i < cut.Length; i++)
            {
                if (cut[i] > 0.5f)
                {
                    cells++;
                    sum += cut[i];
                }
                max = Math.Max(max, cut[i]);
            }
            m_Erosion = cut;
            Log($"erosion: gullies cut on {cells / (float)(n * n):P0} of the map, {sum * cellArea / 1e6f:F1} million m3, deepest {max:F1} m (strength {strength:F2})");
        }

        private static float Mask(float[] f, int x, int z) => f == null ? 0f : f[z * kCtrlRes + x];

        /// <summary>Minimum over a (2r+1) square, separable.</summary>
        private static float[] MinFilter(float[] f, int n, int r)
        {
            var tmp = new float[f.Length];
            var outp = new float[f.Length];
            for (int z = 0; z < n; z++)
            {
                for (int x = 0; x < n; x++)
                {
                    float m = float.MaxValue;
                    for (int d = Math.Max(0, x - r); d <= Math.Min(n - 1, x + r); d++)
                    {
                        m = Math.Min(m, f[z * n + d]);
                    }
                    tmp[z * n + x] = m;
                }
            }
            for (int z = 0; z < n; z++)
            {
                for (int x = 0; x < n; x++)
                {
                    float m = float.MaxValue;
                    for (int d = Math.Max(0, z - r); d <= Math.Min(n - 1, z + r); d++)
                    {
                        m = Math.Min(m, tmp[d * n + x]);
                    }
                    outp[z * n + x] = m;
                }
            }
            return outp;
        }

        /// <summary>
        /// Drainage of a grid: priority flood from the edge and the sea (heights under 0), each cell draining to the
        /// cell it was reached from (hollows breached); acc = cells upstream including itself.
        /// </summary>
        private static void DrainGrid(float[] h, int n, out int[] parent, out int[] acc)
        {
            int cells = n * n;
            parent = new int[cells];
            var order = new int[cells];
            var done = new bool[cells];
            var heap = new MinHeap(n * 8);
            int count = 0;
            for (int i = 0; i < cells; i++)
            {
                parent[i] = -1;
                int x = i % n, z = i / n;
                if (x == 0 || z == 0 || x == n - 1 || z == n - 1 || h[i] < 0f)
                {
                    done[i] = true;
                    heap.Push(h[i], i);
                }
            }
            while (heap.Count > 0)
            {
                heap.Pop(out float _, out int c);
                order[count++] = c;
                int cx = c % n, cz = c / n;
                for (int k = 0; k < 8; k++)
                {
                    int nx = cx + kDx[k], nz = cz + kDz[k];
                    if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                    {
                        continue;
                    }
                    int nb = nz * n + nx;
                    if (done[nb])
                    {
                        continue;
                    }
                    done[nb] = true;
                    parent[nb] = c;
                    heap.Push(h[nb], nb);
                }
            }
            acc = new int[cells];
            for (int i = 0; i < cells; i++)
            {
                acc[i] = 1;
            }
            for (int k = count - 1; k >= 0; k--)
            {
                int c = order[k];
                if (parent[c] >= 0)
                {
                    acc[parent[c]] += acc[c];
                }
            }
        }
    }
}
