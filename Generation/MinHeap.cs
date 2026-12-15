using System;

namespace RandomMap.Generation
{
    /// <summary>
    /// Shared binary min-heap of (key, value) with struct entries (one cache line holds 8 of them).
    /// Replaces the three identical copies (MinHeap, FloodHeap, RouteHeap) with one implementation so priority floods,
    /// breach floods, and Dijkstra route searches all share the exact same sift and equal-key tie pop order by construction.
    /// </summary>
    internal sealed class MinHeap
    {
        private struct Entry
        {
            public float m_K;
            public int m_V;
        }

        private Entry[] m_A;
        private int m_Count;

        public int Count => m_Count;

        /// <summary>The smallest key (only valid when Count &gt; 0).</summary>
        public float TopKey => m_A[0].m_K;

        public MinHeap(int capacity)
        {
            m_A = new Entry[Math.Max(capacity, 16)];
        }

        public void Clear() => m_Count = 0;

        public void Push(float key, int value)
        {
            if (m_Count == m_A.Length)
            {
                Array.Resize(ref m_A, m_Count * 2);
            }
            var a = m_A;
            int i = m_Count++;
            while (i > 0)
            {
                int parent = (i - 1) >> 1;
                if (a[parent].m_K <= key)
                {
                    break;
                }
                a[i] = a[parent];
                i = parent;
            }
            a[i].m_K = key;
            a[i].m_V = value;
        }

        public void Pop(out float key, out int value)
        {
            var a = m_A;
            key = a[0].m_K;
            value = a[0].m_V;
            int last = --m_Count;
            if (last == 0)
            {
                return;
            }
            float k = a[last].m_K;
            int v = a[last].m_V;
            int i = 0;
            while (true)
            {
                int child = 2 * i + 1;
                if (child >= last)
                {
                    break;
                }
                Entry c = a[child];
                if (child + 1 < last)
                {
                    Entry c1 = a[child + 1];
                    if (c1.m_K < c.m_K)
                    {
                        child++;
                        c = c1;
                    }
                }
                if (c.m_K >= k)
                {
                    break;
                }
                a[i] = c;
                i = child;
            }
            a[i].m_K = k;
            a[i].m_V = v;
        }
    }
}
