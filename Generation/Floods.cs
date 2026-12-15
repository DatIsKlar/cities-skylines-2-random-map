using System;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>
        /// Breach flood (Erosion.DrainGrid, TraceRiver): priority flood keyed on each cell's own height, every cell draining to the
        /// cell it was reached from; hollows are breached, not filled. Seeds: the grid edge, and with negSeeds every cell under 0
        /// (the sea). parent[] depends on the pop order of equal heights (shared <see cref="MinHeap"/>).
        /// acc = cells upstream including itself.
        /// </summary>
        private static void BreachFlood(float[] h, int n, bool negSeeds, bool bucket, out int[] parent, out int[] acc) =>
            BreachFlood(h, n, negSeeds, bucket, out parent, out acc, out _, out _);

        private static void BreachFlood(float[] h, int n, bool negSeeds, bool bucket, out int[] parent, out int[] acc, out int[] order, out int count)
        {
            if (bucket && BucketBreachFlood(h, n, negSeeds, out parent, out acc, out order, out count))
            {
                return;
            }
            int cells = n * n;
            parent = new int[cells];
            order = new int[cells];
            var done = new bool[cells];
            var heap = new MinHeap(cells);
            count = 0;
            for (int i = 0; i < cells; i++)
            {
                parent[i] = -1;
                int z = i / n, x = i - z * n;
                if (x == 0 || z == 0 || x == n - 1 || z == n - 1 || (negSeeds && h[i] < 0f))
                {
                    done[i] = true;
                    heap.Push(h[i], i);
                }
            }
            // Neighbour offsets in the order of kDx/kDz (the order is part of the result).
            int o0 = 1, o1 = -1, o2 = n, o3 = -n, o4 = n + 1, o5 = -n + 1, o6 = n - 1, o7 = -n - 1;
            while (heap.Count > 0)
            {
                heap.Pop(out float _, out int c);
                order[count++] = c;
                int cz = c / n, cx = c - cz * n;
                if (cx > 0 && cz > 0 && cx < n - 1 && cz < n - 1)
                {
                    int nb = c + o0;
                    if (!done[nb]) { done[nb] = true; parent[nb] = c; heap.Push(h[nb], nb); }
                    nb = c + o1;
                    if (!done[nb]) { done[nb] = true; parent[nb] = c; heap.Push(h[nb], nb); }
                    nb = c + o2;
                    if (!done[nb]) { done[nb] = true; parent[nb] = c; heap.Push(h[nb], nb); }
                    nb = c + o3;
                    if (!done[nb]) { done[nb] = true; parent[nb] = c; heap.Push(h[nb], nb); }
                    nb = c + o4;
                    if (!done[nb]) { done[nb] = true; parent[nb] = c; heap.Push(h[nb], nb); }
                    nb = c + o5;
                    if (!done[nb]) { done[nb] = true; parent[nb] = c; heap.Push(h[nb], nb); }
                    nb = c + o6;
                    if (!done[nb]) { done[nb] = true; parent[nb] = c; heap.Push(h[nb], nb); }
                    nb = c + o7;
                    if (!done[nb]) { done[nb] = true; parent[nb] = c; heap.Push(h[nb], nb); }
                    continue;
                }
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
            AccumulateFlow(parent, order, count, out acc);
        }

        /// <summary>
        /// Bucket-queue version of <see cref="BreachFlood"/> (default on; opt-out via no-bucket-flood): keys are quantised to 1 cm buckets over the
        /// [min, max] of h (coarser when the range would need more than kMaxBuckets), each bucket is a FIFO linked list (next[] per cell,
        /// head[]/tail[] per bucket), the pop cursor moves back down when a lower bucket is pushed (a pit under the current level). Only
        /// the order of cells within one bucket differs from the heap, so parent[] on near-flat ground can differ. Returns false (caller
        /// uses the heap) when the heights are not finite.
        /// </summary>
        private static bool BucketBreachFlood(float[] h, int n, bool negSeeds, out int[] parent, out int[] acc) =>
            BucketBreachFlood(h, n, negSeeds, out parent, out acc, out _, out _);

        private static bool BucketBreachFlood(float[] h, int n, bool negSeeds, out int[] parent, out int[] acc, out int[] order, out int count)
        {
            const int kMaxBuckets = 1 << 22;
            int cells = n * n;
            float mn = float.MaxValue, mx = float.MinValue;
            for (int i = 0; i < cells; i++)
            {
                float v = h[i];
                if (!(v >= -1e9f && v <= 1e9f))
                {
                    parent = null;
                    acc = null;
                    order = null;
                    count = 0;
                    return false;
                }
                if (v < mn) mn = v;
                if (v > mx) mx = v;
            }
            float size = 0.01f;
            if ((double)(mx - mn) / size >= kMaxBuckets - 2)
            {
                size = (float)((mx - mn) / (kMaxBuckets - 3));
            }
            float inv = 1f / size;
            int nb = Math.Min(kMaxBuckets - 1, (int)((mx - mn) * inv) + 2);
            var head = new int[nb];
            var tail = new int[nb];
            for (int i = 0; i < nb; i++)
            {
                head[i] = -1;
            }
            var next = new int[cells];
            parent = new int[cells];
            order = new int[cells];
            var done = new bool[cells];
            count = 0;
            int pending = 0, cur = nb;
            for (int i = 0; i < cells; i++)
            {
                parent[i] = -1;
                int z = i / n, x = i - z * n;
                if (x == 0 || z == 0 || x == n - 1 || z == n - 1 || (negSeeds && h[i] < 0f))
                {
                    done[i] = true;
                    int b = Math.Min(nb - 1, (int)((h[i] - mn) * inv));
                    next[i] = -1;
                    if (head[b] < 0) head[b] = i; else next[tail[b]] = i;
                    tail[b] = i;
                    pending++;
                    if (b < cur) cur = b;
                }
            }
            var off = new[] { 1, -1, n, -n, n + 1, -n + 1, n - 1, -n - 1 };
            while (pending > 0)
            {
                while (head[cur] < 0)
                {
                    cur++;
                }
                int c = head[cur];
                head[cur] = next[c];
                pending--;
                order[count++] = c;
                int cz = c / n, cx = c - cz * n;
                bool interior = cx > 0 && cz > 0 && cx < n - 1 && cz < n - 1;
                for (int k = 0; k < 8; k++)
                {
                    int q;
                    if (interior)
                    {
                        q = c + off[k];
                    }
                    else
                    {
                        int nx = cx + kDx[k], nz = cz + kDz[k];
                        if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                        {
                            continue;
                        }
                        q = nz * n + nx;
                    }
                    if (done[q])
                    {
                        continue;
                    }
                    done[q] = true;
                    parent[q] = c;
                    int b = Math.Min(nb - 1, (int)((h[q] - mn) * inv));
                    next[q] = -1;
                    if (head[b] < 0) head[b] = q; else next[tail[b]] = q;
                    tail[b] = q;
                    pending++;
                    if (b < cur) cur = b;
                }
            }
            AccumulateFlow(parent, order, count, out acc);
            return true;
        }

        private static void AccumulateFlow(int[] parent, int[] order, int count, out int[] acc)
        {
            acc = new int[parent.Length];
            for (int i = 0; i < acc.Length; i++)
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

        /// <summary>
        /// True priority-flood fill (Hydrology, the RiverPath hollow window): on entry done[] marks the seeds and filled[] holds their
        /// levels; on exit filled[c] = the lowest level at which water reaches c from a seed (max of hy along the best path). The result
        /// is the minimax path height, independent of the order cells are taken in, so Barnes' "improved" flood is exact: a cell no
        /// higher than the level that reached it joins a FIFO that is drained before the heap is popped again (no heap work for the
        /// flat and sloping part of the fill). Seeds with no unreached neighbour are not queued at all.
        /// </summary>
        private static void FillFlood(float[] hy, float[] filled, bool[] done, int w, int hgt)
        {
            int cells = w * hgt;
            var heap = new MinHeap(cells);
            var fifo = new int[cells];
            int head = 0, tail = 0;
            var off = new[] { 1, -1, w, -w, w + 1, -w + 1, w - 1, -w - 1 };
            for (int i = 0; i < cells; i++)
            {
                if (!done[i])
                {
                    continue;
                }
                int z = i / w, x = i - z * w;
                bool open = false;
                for (int k = 0; k < 8 && !open; k++)
                {
                    int nx = x + kDx[k], nz = z + kDz[k];
                    open = nx >= 0 && nz >= 0 && nx < w && nz < hgt && !done[nz * w + nx];
                }
                if (open)
                {
                    heap.Push(filled[i], i);
                }
            }
            while (true)
            {
                int c;
                float level;
                if (head < tail)
                {
                    c = fifo[head++];
                    level = filled[c];
                }
                else if (heap.Count > 0)
                {
                    heap.Pop(out level, out c);
                }
                else
                {
                    break;
                }
                int cz = c / w, cx = c - cz * w;
                if (cx > 0 && cz > 0 && cx < w - 1 && cz < hgt - 1)
                {
                    // Interior: no bounds tests (the neighbour order does not matter here).
                    for (int k = 0; k < 8; k++)
                    {
                        int nb = c + off[k];
                        if (done[nb])
                        {
                            continue;
                        }
                        done[nb] = true;
                        float hn = hy[nb];
                        float l = Math.Max(hn, level);
                        filled[nb] = l;
                        if (hn <= level)
                        {
                            fifo[tail++] = nb;
                        }
                        else
                        {
                            heap.Push(l, nb);
                        }
                    }
                    continue;
                }
                for (int k = 0; k < 8; k++)
                {
                    int nx = cx + kDx[k], nz = cz + kDz[k];
                    if (nx < 0 || nz < 0 || nx >= w || nz >= hgt)
                    {
                        continue;
                    }
                    int nb = nz * w + nx;
                    if (done[nb])
                    {
                        continue;
                    }
                    done[nb] = true;
                    float l = Math.Max(hy[nb], level);
                    filled[nb] = l;
                    if (hy[nb] <= level)
                    {
                        fifo[tail++] = nb;
                    }
                    else
                    {
                        heap.Push(l, nb);
                    }
                }
            }
        }
    }
}
