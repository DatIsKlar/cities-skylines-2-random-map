#if FLOOD_BENCH
// Preview-only (Preview.csproj defines FLOOD_BENCH; the mod build does not compile any of this): the capture hook for the
// three priority floods, the ORIGINAL MinHeap versions kept as the reference, and a tie counter. `Preview floodbench`.
using System;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        public sealed class FloodInput
        {
            public string m_Name;
            public float[] m_H;
            public float[] m_Filled;   // hydrology: seed levels (copy at entry)
            public bool[] m_Done;      // hydrology: seed mask (copy at entry)
            public int m_N;
            public bool m_NegSeeds;
        }

        /// <summary>Set by the benchmark only; null = generation behaves exactly as without it.</summary>
        public static Action<FloodInput> FloodCapture;

        private static void CaptureBreach(string name, float[] h, int n, bool negSeeds)
        {
            FloodCapture?.Invoke(new FloodInput { m_Name = name, m_H = (float[])h.Clone(), m_N = n, m_NegSeeds = negSeeds });
        }

        private static void CaptureFill(string name, float[] hy, float[] filled, bool[] done, int n)
        {
            FloodCapture?.Invoke(new FloodInput { m_Name = name, m_H = (float[])hy.Clone(), m_Filled = (float[])filled.Clone(), m_Done = (bool[])done.Clone(), m_N = n });
        }

        public static class FloodRef
        {
            /// <summary>The original Erosion.DrainGrid / TraceRiver flood, verbatim (MinHeap).</summary>
            public static void Breach(float[] h, int n, bool negSeeds, out int[] parent, out int[] acc)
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
                    if (x == 0 || z == 0 || x == n - 1 || z == n - 1 || (negSeeds && h[i] < 0f))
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

            /// <summary>The original Hydrology flood, verbatim (MinHeap, every seed pushed in index order).</summary>
            public static void Fill(float[] hy, float[] filled, bool[] done, int n)
            {
                var heap = new MinHeap(n * 8);
                for (int i = 0; i < n * n; i++)
                {
                    if (done[i])
                    {
                        heap.Push(filled[i], i);
                    }
                }
                while (heap.Count > 0)
                {
                    heap.Pop(out float level, out int c);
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
                        float l = Math.Max(hy[nb], level);
                        filled[nb] = l;
                        heap.Push(l, nb);
                    }
                }
            }

            /// <summary>The current production kernels (wrappers: they are private).</summary>
            public static void NewBreach(float[] h, int n, bool negSeeds, out int[] parent, out int[] acc) => BreachFlood(h, n, negSeeds, false, out parent, out acc);
            public static bool NewBucket(float[] h, int n, bool negSeeds, out int[] parent, out int[] acc) => BucketBreachFlood(h, n, negSeeds, out parent, out acc);
            public static void NewFill(float[] hy, float[] filled, bool[] done, int n) => FillFlood(hy, filled, done, n, n);

            /// <summary>Tie pops of the breach flood: after a Pop the heap's top key equals the popped key (then the pop order of equal heights decides parent[]).</summary>
            public static void CountTies(float[] h, int n, bool negSeeds, out long pops, out long ties, out int peak)
            {
                int cells = n * n;
                var done = new bool[cells];
                var heap = new MinHeap(n * 8);
                pops = ties = 0;
                peak = 0;
                for (int i = 0; i < cells; i++)
                {
                    int x = i % n, z = i / n;
                    if (x == 0 || z == 0 || x == n - 1 || z == n - 1 || (negSeeds && h[i] < 0f))
                    {
                        done[i] = true;
                        heap.Push(h[i], i);
                    }
                }
                while (heap.Count > 0)
                {
                    peak = Math.Max(peak, heap.Count);
                    heap.Pop(out float key, out int c);
                    pops++;
                    if (heap.Count > 0 && heap.TopKey == key)
                    {
                        ties++;
                    }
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
                        heap.Push(h[nb], nb);
                    }
                }
            }
        }
    }
}
#endif
