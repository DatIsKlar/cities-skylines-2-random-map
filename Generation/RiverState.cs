using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>Squared distance from (x, z) to river segment k, and the unclamped position t along it.</summary>
        private float SegDist2(int k, float x, float z, out float t)
        {
            float rx = x - m_RvX[k], rz = z - m_RvZ[k];
            t = (rx * m_RvDX[k] + rz * m_RvDZ[k]) / m_RvLen2[k];
            float tc = t < 0f ? 0f : (t > 1f ? 1f : t);
            float px = rx - m_RvDX[k] * tc, pz = rz - m_RvDZ[k] * tc;
            return px * px + pz * pz;
        }

        /// <summary>Resizes all per-vertex river arrays together so new arrays (e.g. m_RvArea) cannot be missed.</summary>
        private void ResizeRiverArrays(int count)
        {
            Array.Resize(ref m_RvX, count);
            Array.Resize(ref m_RvZ, count);
            Array.Resize(ref m_RvS, count);
            Array.Resize(ref m_RvSurf, count);
            Array.Resize(ref m_RvW, count);
            Array.Resize(ref m_RvNarrow, count);
            Array.Resize(ref m_RvHead, count);
            Array.Resize(ref m_RvFill, count);
            Array.Resize(ref m_RvAlluv, count);
            Array.Resize(ref m_RvGorge, count);
            Array.Resize(ref m_RvValleyW, count);
            Array.Resize(ref m_RvDX, count);
            Array.Resize(ref m_RvDZ, count);
            Array.Resize(ref m_RvLen2, count);
            if (m_RvArea != null)
            {
                Array.Resize(ref m_RvArea, count);
            }
        }

        /// <summary>One field's value for RestoreAllState; contents: a copy of an array's or list's elements.</summary>
        private struct SavedField
        {
            public object m_Owner, m_Value, m_Contents;
            public System.Reflection.FieldInfo m_Field;
        }

        /// <summary>
        /// Every instance field of the generator, its result and its style settings, except the log and the stage timer
        /// (and the check's own output). By reflection, so a field added later is covered without listing it.
        /// </summary>
        private IEnumerable<(object owner, System.Reflection.FieldInfo field)> StateFields()
        {
            foreach (object owner in new object[] { this, m_Out, m_P })
            {
                foreach (var f in owner.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
                {
                    if (f.Name != nameof(GenResult.m_Log) && f.Name != nameof(GenResult.m_RetryRestoreDiff) && f.Name != nameof(m_LapAt))
                    {
                        yield return (owner, f);
                    }
                }
            }
        }

        /// <summary>
        /// retry-restore-all: all state, with the elements of arrays and lists (also of read-only ones, e.g. m_TlWhy).
        /// Other objects are kept by reference (the request, noise tables, pools: not changed by a river retry).
        /// </summary>
        private SavedField[] CaptureAllState()
        {
            return StateFields().Select(s =>
            {
                object v = s.field.GetValue(s.owner);
                object contents = v is Array a ? a.Clone() : v is System.Collections.IList l ? l.Cast<object>().ToArray() : null;
                return new SavedField { m_Owner = s.owner, m_Field = s.field, m_Value = v, m_Contents = contents };
            }).ToArray();
        }

        private void RestoreAllState(SavedField[] saved)
        {
            foreach (SavedField s in saved)
            {
                if (s.m_Value is Array a)
                {
                    Array.Copy((Array)s.m_Contents, a, a.Length);
                }
                else if (s.m_Value is System.Collections.IList l)
                {
                    l.Clear();
                    foreach (object e in (object[])s.m_Contents)
                    {
                        l.Add(e);
                    }
                }
                if (!s.m_Field.IsInitOnly)
                {
                    s.m_Field.SetValue(s.m_Owner, s.m_Value);
                }
            }
        }

        /// <summary>
        /// For the self-test (GenRequest.m_CheckRetryRestore): a hash per state field, by value, so a restore that
        /// misses a written field shows. Deliberately separate from CaptureAllState.
        /// </summary>
        private Dictionary<string, long> FingerprintState()
        {
            long Hash(object v)
            {
                if (v == null)
                {
                    return -1;
                }
                if (v is float[] fs)
                {
                    long h = fs.Length;
                    foreach (float x in fs)
                    {
                        h = h * 1000003 + x.GetHashCode();
                    }
                    return h;
                }
                if (v is System.Collections.IEnumerable list && !(v is string))
                {
                    long h = 17;
                    foreach (object e in list)
                    {
                        h = h * 1000003 + Hash(e);
                    }
                    return h;
                }
                // Values by value, other objects by identity.
                return v.GetType().IsValueType || v is string ? v.GetHashCode() : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(v);
            }
            return StateFields().ToDictionary(s => s.field.DeclaringType.Name + "." + s.field.Name, s => Hash(s.field.GetValue(s.owner)));
        }

        private static string[] ChangedFields(Dictionary<string, long> a, Dictionary<string, long> b) =>
            a.Keys.Where(k => a[k] != b[k]).OrderBy(k => k, StringComparer.Ordinal).ToArray();

        /// <summary>Nearest segment per trace cell: seeded along the line, then two sweeps each way.</summary>
        private void BuildRiverField()
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int segs = m_RvCount - 1;
            var seg = new int[n * n];
            var dist = new float[n * n];
            for (int i = 0; i < seg.Length; i++)
            {
                seg[i] = -1;
                dist[i] = float.MaxValue;
            }
            for (int k = 0; k < segs; k++)
            {
                int x0 = Clamp((int)((Math.Min(m_RvX[k], m_RvX[k + 1]) + half) / kTraceCell) - 2, 0, n - 1);
                int x1 = Clamp((int)((Math.Max(m_RvX[k], m_RvX[k + 1]) + half) / kTraceCell) + 2, 0, n - 1);
                int z0 = Clamp((int)((Math.Min(m_RvZ[k], m_RvZ[k + 1]) + half) / kTraceCell) - 2, 0, n - 1);
                int z1 = Clamp((int)((Math.Max(m_RvZ[k], m_RvZ[k + 1]) + half) / kTraceCell) + 2, 0, n - 1);
                for (int z = z0; z <= z1; z++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        float d = SegDist2(k, -half + (x + 0.5f) * kTraceCell, -half + (z + 0.5f) * kTraceCell, out _);
                        if (d < dist[z * n + x])
                        {
                            dist[z * n + x] = d;
                            seg[z * n + x] = k;
                        }
                    }
                }
            }
            int[] fdx = { -1, -1, 0, 1 }, fdz = { 0, -1, -1, -1 };
            // Only over the line's box, widened by the field's reach: no cell outside can come within reach of a
            // segment.
            float mnx = float.MaxValue, mxx = float.MinValue, mnz = float.MaxValue, mxz = float.MinValue;
            for (int k = 0; k < m_RvCount; k++)
            {
                mnx = Math.Min(mnx, m_RvX[k]);
                mxx = Math.Max(mxx, m_RvX[k]);
                mnz = Math.Min(mnz, m_RvZ[k]);
                mxz = Math.Max(mxz, m_RvZ[k]);
            }
            int pad = (int)(kFieldReach / kTraceCell) + 24;
            int bx0 = Clamp((int)((mnx + half) / kTraceCell) - pad, 0, n - 1), bx1 = Clamp((int)((mxx + half) / kTraceCell) + pad, 0, n - 1);
            int bz0 = Clamp((int)((mnz + half) / kTraceCell) - pad, 0, n - 1), bz1 = Clamp((int)((mxz + half) / kTraceCell) + pad, 0, n - 1);
            int bw = bx1 - bx0 + 1, bh = bz1 - bz0 + 1;
            for (int round = 0; round < 2; round++)
            {
                for (int dir = 0; dir < 2; dir++)
                {
                    int sgn = dir == 0 ? 1 : -1;
                    for (int zi = 0; zi < bh; zi++)
                    {
                        int z = dir == 0 ? bz0 + zi : bz1 - zi;
                        float wz = -half + (z + 0.5f) * kTraceCell;
                        for (int xi = 0; xi < bw; xi++)
                        {
                            int x = dir == 0 ? bx0 + xi : bx1 - xi;
                            float wx = -half + (x + 0.5f) * kTraceCell;
                            int i = z * n + x;
                            for (int q = 0; q < 4; q++)
                            {
                                int nx = x + sgn * fdx[q], nz = z + sgn * fdz[q];
                                if (nx < bx0 || nz < bz0 || nx > bx1 || nz > bz1)
                                {
                                    continue;
                                }
                                int k = seg[nz * n + nx];
                                if (k < 0)
                                {
                                    continue;
                                }
                                for (int kk = Math.Max(0, k - kSegWindow); kk <= Math.Min(segs - 1, k + kSegWindow); kk++)
                                {
                                    float d = SegDist2(kk, wx, wz, out _);
                                    if (d < dist[i])
                                    {
                                        dist[i] = d;
                                        seg[i] = kk;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            float reach2 = kFieldReach * kFieldReach;
            for (int i = 0; i < seg.Length; i++)
            {
                if (dist[i] > reach2)
                {
                    seg[i] = -1;
                }
            }
            m_RvField = seg;
        }

        // BuildValleyField gates (m unless noted), all measured from the channel's edge (r.m_W) where it says "bank".
        /// <summary>The floodplain's flattening reaches this far past the bank on a wide valley (halved towards a spring, by m_Narrow).</summary>
        private const float kVfFloodSpan = 250f;
        /// <summary>The valley floor is flattened fully up to this far past the channel's edge; the floodplain span then eases it out.</summary>
        private const float kVfBankOffset = 60f;
        /// <summary>Cells closer than this (plus the channel half-width) are exact; farther ones take the blurred field (350 m, wider under valley-catchment).</summary>
        private const float kVfFixedSpan = 350f;
        /// <summary>Young valley: m_Narrow below From flattens a fifth, above To all of it.</summary>
        private const float kVfYoungFrom = 0.4f, kVfYoungTo = 0.85f;
        /// <summary>The banks' water-level mask falls off between these distances past the channel's edge.</summary>
        private const float kVfBankMaskInner = 150f, kVfBankMaskOuter = 450f;
        /// <summary>The level field is kept unblurred within this far of the channel's edge.</summary>
        private const float kVfNearChannel = 100f;

        /// <summary>
        /// The valley as two smooth fields, so the terrain has no seams where the nearest river piece changes (taking
        /// the nearest piece made cliffs at bends). Exact within 350 m of the channel (the floodplain), blurred
        /// (~200 m) farther out, where the valley only eases the relief.
        /// </summary>
        private void BuildValleyField()
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            var f = new float[n * n];
            var g = new float[n * n];
            var fixedCell = new bool[n * n];
            var exactF = new float[n * n];
            var exactG = new float[n * n];
            var bw = new float[n * n];
            var bwl = new float[n * n];
            var exactBw = new float[n * n];
            var exactBwl = new float[n * n];
            var sw = new float[n * n];
            var swl = new float[n * n];
            var sww = new float[n * n];
            var swh = new float[n * n];
            var exactSwl = new float[n * n];
            var exactSww = new float[n * n];
            var exactSwh = new float[n * n];
            var swg = new float[n * n];
            var exactSwg = new float[n * n];
            var rw = new float[n * n];
            var rwl = new float[n * n];
            var exactRw = new float[n * n];
            var exactRwl = new float[n * n];
            var nearChannel = new bool[n * n];
            bool hardGorge = !m_Req.Flag(Flags.NoHardnessGorge);
            bool valleyCatch = !m_Req.Flag(Flags.NoValleyCatchment);
            float catchStyleScale = Clamp(m_P.m_ValleyWidth / 0.25f, 0.65f, 1.35f);
            Parallel.For(0, n, z =>
            {
                float wz = -half + (z + 0.5f) * kTraceCell;
                for (int x = 0; x < n; x++)
                {
                    int i = z * n + x;
                    if (m_RvField[i] < 0)
                    {
                        continue;
                    }
                    float wx = -half + (x + 0.5f) * kTraceCell;
                    RiverSample r = SampleRiver(wx, wz);
                    if (!r.m_Has)
                    {
                        continue;
                    }
                    float v = SmoothStep(0f, r.m_ValleyW, r.m_D);
                    float fpSpan = kVfFloodSpan * (0.5f + 0.5f * r.m_Narrow);
                    float terraceRaise = 0f;
                    if (valleyCatch)
                    {
                        float rock = HardnessAt(wx, wz);
                        float soft = 1f - rock;
                        float lakeFade = 1f - SmoothStep(0.3f, 1.5f, r.m_Fill);
                        float a35 = MathF.Pow(Math.Max(1f, r.m_Area), 0.35f);
                        float kvHalf = 6f + 44f * soft * soft;
                        float catchFp = Clamp(kvHalf * a35 * catchStyleScale, 14f, 400f);
                        fpSpan += (catchFp - fpSpan) * lakeFade;
                        if (fpSpan > 150f && soft > 0.32f && r.m_Gorge < 0.35f && r.m_Surface > 0.8f)
                        {
                            float fpOuter = r.m_W + kVfBankOffset + fpSpan;
                            float gate = SmoothStep(150f, 220f, fpSpan) * SmoothStep(0.32f, 0.48f, soft)
                                         * (1f - SmoothStep(0.15f, 0.35f, r.m_Gorge)) * SmoothStep(0.8f, 1.8f, r.m_Surface);
                            float th = Clamp(3.5f + 4.5f * soft * SmoothStep(150f, 360f, fpSpan), 0f, 8.5f);
                            terraceRaise = th * gate * SmoothStep(fpOuter, fpOuter + 110f, r.m_D) * lakeFade * (1f - r.m_Gorge);
                        }
                    }
                    else if (hardGorge)
                    {
                        float rock = HardnessAt(wx, wz);
                        float lakeFade = 1f - SmoothStep(0.3f, 1.5f, r.m_Fill);
                        fpSpan *= 1f + ((1.08f - 0.78f * rock) - 1f) * lakeFade;
                    }
                    float keep = (0.1f + 0.9f * v) * SmoothStep(r.m_W + kVfBankOffset, r.m_W + kVfBankOffset + fpSpan, r.m_D);
                    // Near a spring the valley is young: a fifth of the flattening at the spring, all of it ~2.5 km
                    // below (m_Narrow kVfYoungFrom -> kVfYoungTo). Full flattening sank the hills over a spring.
                    float young = 0.2f + 0.8f * SmoothStep(kVfYoungFrom, kVfYoungTo, r.m_Narrow);
                    // In a gorge the land round it stays (no valley flattened through the ridge).
                    f[i] = exactF[i] = (1f - keep) * r.m_Valley * young * (1f - r.m_Gorge);
                    g[i] = exactG[i] = f[i] * (Floodplain(r.m_W) + r.m_Surface + terraceRaise);
                    // Where the water stands over a hollow (CapBreach), its floor is raised to the floodplain.
                    rw[i] = exactRw[i] = (1f - keep) * r.m_Valley * SmoothStep(0.5f, 2f, r.m_Alluv);
                    rwl[i] = exactRwl[i] = rw[i] * (Floodplain(r.m_W) + r.m_Surface);
                    if (r.m_Surface > 0.3f)
                    {
                        bw[i] = exactBw[i] = 1f - SmoothStep(r.m_W + kVfBankMaskInner, r.m_W + kVfBankMaskOuter, r.m_D);
                        bwl[i] = exactBwl[i] = bw[i] * (Floodplain(r.m_W) + r.m_Surface);
                    }
                    sw[i] = 1f;
                    swl[i] = exactSwl[i] = r.m_Surface;
                    sww[i] = exactSww[i] = r.m_W;
                    swh[i] = exactSwh[i] = r.m_Head;
                    swg[i] = exactSwg[i] = r.m_Gorge;
                    nearChannel[i] = r.m_D < r.m_W + kVfNearChannel;
                    fixedCell[i] = r.m_D < r.m_W + (valleyCatch ? Math.Max(kVfFixedSpan, fpSpan + 90f) : kVfFixedSpan);
                }
            });
            // The level field: blurred everywhere but within 100 m of the channel.
            var tmp = new float[n * n];
            // Outside the cells with a field segment every field stays 0. Three radius-3 blur passes spread 9 cells, so
            // blurring that box plus 10 gives identical numbers.
            int vx0 = n, vx1 = -1, vz0 = n, vz1 = -1;
            for (int i = 0; i < n * n; i++)
            {
                if (m_RvField[i] >= 0)
                {
                    int xx = i % n, zz = i / n;
                    vx0 = Math.Min(vx0, xx);
                    vx1 = Math.Max(vx1, xx);
                    vz0 = Math.Min(vz0, zz);
                    vz1 = Math.Max(vz1, zz);
                }
            }
            vx0 = Math.Max(0, vx0 - 10);
            vz0 = Math.Max(0, vz0 - 10);
            vx1 = Math.Min(n - 1, vx1 + 10);
            vz1 = Math.Min(n - 1, vz1 + 10);
            for (int pass = 0; pass < 3; pass++)
            {
                foreach (float[] field in new[] { sw, swl, sww, swh, swg })
                {
                    BoxBlurBox(field, tmp, n, 3, true, vx0, vx1, vz0, vz1);
                    BoxBlurBox(tmp, field, n, 3, false, vx0, vx1, vz0, vz1);
                }
                for (int z = vz0; z <= vz1; z++)
                {
                    int row = z * n;
                    for (int x = vx0; x <= vx1; x++)
                    {
                        int i = row + x;
                        if (nearChannel[i])
                        {
                            sw[i] = 1f;
                            swl[i] = exactSwl[i];
                            sww[i] = exactSww[i];
                            swh[i] = exactSwh[i];
                            swg[i] = exactSwg[i];
                        }
                    }
                }
            }
            m_SurfW = sw;
            m_SurfWL = swl;
            m_SurfWW = sww;
            m_SurfWH = swh;
            m_SurfWG = swg;
            // Three passes of a 7-cell box blur, rows then columns, keeping the floodplain cells as they are.
            for (int pass = 0; pass < 3; pass++)
            {
                foreach (float[] field in new[] { f, g, bw, bwl, rw, rwl })
                {
                    BoxBlurBox(field, tmp, n, 3, true, vx0, vx1, vz0, vz1);
                    BoxBlurBox(tmp, field, n, 3, false, vx0, vx1, vz0, vz1);
                }
                // Put the exact floodplain values back over the blurred ones.
                for (int z = vz0; z <= vz1; z++)
                {
                    int row = z * n;
                    for (int x = vx0; x <= vx1; x++)
                    {
                        int i = row + x;
                        if (fixedCell[i])
                        {
                            f[i] = exactF[i];
                            g[i] = exactG[i];
                            bw[i] = exactBw[i];
                            bwl[i] = exactBwl[i];
                            rw[i] = exactRw[i];
                            rwl[i] = exactRwl[i];
                        }
                    }
                }
            }
            m_ValleyF = f;
            m_ValleyG = g;
            m_BankW = bw;
            m_BankWL = bwl;
            m_RaiseW = rw;
            m_RaiseWL = rwl;
        }

        /// <summary>BoxBlur over [x0..x1] x [z0..z1] only, same taps and order; dst outside is untouched.</summary>
        private static void BoxBlurBox(float[] src, float[] dst, int n, int r, bool rows, int x0, int x1, int z0, int z1) =>
            BoxBlurRect(src, dst, n, n, r, rows, x0, x1, z0, z1);

        /// <summary>
        /// One pass (rows: along x, else along z) of a box blur of radius r over a w x h grid, for the cells [x0..x1] x [z0..z1];
        /// dst outside is untouched. Each output sums its taps from low to high index (the order is part of the result).
        /// </summary>
        private static void BoxBlurRect(float[] src, float[] dst, int w, int h, int r, bool rows, int x0, int x1, int z0, int z1)
        {
            int a0 = rows ? z0 : x0, a1 = rows ? z1 : x1, b0 = rows ? x0 : z0, b1 = rows ? x1 : z1;
            int last = (rows ? w : h) - 1;
            Parallel.For(a0, a1 + 1, a =>
            {
                for (int b = b0; b <= b1; b++)
                {
                    float sum = 0f;
                    int count = 0;
                    for (int k = Math.Max(0, b - r); k <= Math.Min(last, b + r); k++)
                    {
                        sum += rows ? src[a * w + k] : src[k * w + a];
                        count++;
                    }
                    if (rows) dst[a * w + b] = sum / count; else dst[b * w + a] = sum / count;
                }
            });
        }

        /// <summary>Highest cell height within radius r (every 2 cells) around (cx, cz).</summary>
        private static float LocalMaxHeight(float[] h, int n, int cx, int cz, int r)
        {
            float top = float.MinValue;
            for (int dz = -r; dz <= r; dz += 2)
            {
                for (int dx = -r; dx <= r; dx += 2)
                {
                    int x = cx + dx, z = cz + dz;
                    if (x >= 0 && z >= 0 && x < n && z < n && dx * dx + dz * dz <= r * r)
                    {
                        top = Math.Max(top, h[z * n + x]);
                    }
                }
            }
            return top;
        }

        /// <summary>Clamps river surface climb upstream from startIdx to the allowed head-to-trunk grade cap.</summary>
        private static void CapRiverGradeUpstream(float[] surf, float[] along, int startIdx)
        {
            for (int i = startIdx; i >= 0; i--)
            {
                float ds = along[i + 1] - along[i];
                // Steep at a spring, easing within 1.5 km.
                float cap = kRiverMaxGradeHead + (kRiverMaxGrade - kRiverMaxGradeHead) * SmoothStep(0f, 1500f, along[i]);
                surf[i] = Math.Max(0f, Math.Min(surf[i], surf[i + 1] + cap * ds));
            }
        }

        /// <summary>
        /// Box blur of radius r along rows (or columns) from src into dst, same sum order for every run.
        /// </summary>
        private static void BoxBlur(float[] src, float[] dst, int n, int r, bool rows) =>
            BoxBlurBox(src, dst, n, r, rows, 0, n - 1, 0, n - 1);

        /// <summary>
        /// Water level and half-width from the smooth fields at the sample (the sample's own until they are built).
        /// </summary>
        private void SmoothSurface(in RiverSample r, out float surface, out float halfWidth, out float head, out float gorge)
        {
            surface = r.m_Surface;
            halfWidth = r.m_W;
            head = r.m_Head;
            gorge = r.m_Gorge;
            if (m_SurfW == null)
            {
                return;
            }
            float fx = Clamp((r.m_X + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1);
            float fz = Clamp((r.m_Z + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, kTraceRes - 1);
            float w = BilinearN(m_SurfW, kTraceRes, fx, fz);
            if (w > 1e-3f)
            {
                surface = BilinearN(m_SurfWL, kTraceRes, fx, fz) / w;
                halfWidth = BilinearN(m_SurfWW, kTraceRes, fx, fz) / w;
                head = BilinearN(m_SurfWH, kTraceRes, fx, fz) / w;
                gorge = BilinearN(m_SurfWG, kTraceRes, fx, fz) / w;
            }
        }

        /// <summary>The river at a point: nearest segment among those listed by the four surrounding trace cells.</summary>
        private RiverSample SampleRiver(float x, float z)
        {
            var r = default(RiverSample);
            int[] field = m_RvField;
            if (field == null)
            {
                return r;
            }
            int n = kTraceRes;
            float fx = (x + GenRequest.kWorldHalf) / kTraceCell - 0.5f;
            float fz = (z + GenRequest.kWorldHalf) / kTraceCell - 0.5f;
            int x0 = fx < 0f ? 0 : (fx > n - 2 ? n - 2 : (int)fx);
            int z0 = fz < 0f ? 0 : (fz > n - 2 ? n - 2 : (int)fz);
            int k0 = field[z0 * n + x0], k1 = field[z0 * n + x0 + 1], k2 = field[(z0 + 1) * n + x0], k3 = field[(z0 + 1) * n + x0 + 1];
            float best = float.MaxValue, bt = 0f;
            int bk = -1;
            TrySegments(k0, x, z, ref best, ref bk, ref bt);
            if (k1 != k0) TrySegments(k1, x, z, ref best, ref bk, ref bt);
            if (k2 != k0 && k2 != k1) TrySegments(k2, x, z, ref best, ref bk, ref bt);
            if (k3 != k0 && k3 != k1 && k3 != k2) TrySegments(k3, x, z, ref best, ref bk, ref bt);
            if (bk < 0)
            {
                return r;
            }
            float tc = bt < 0f ? 0f : (bt > 1f ? 1f : bt);
            r.m_Has = true;
            r.m_X = x;
            r.m_Z = z;
            r.m_D = (float)Math.Sqrt(best);
            r.m_Surface = m_RvSurf[bk] + (m_RvSurf[bk + 1] - m_RvSurf[bk]) * tc;
            r.m_W = m_RvW[bk] + (m_RvW[bk + 1] - m_RvW[bk]) * tc;
            r.m_Narrow = m_RvNarrow[bk] + (m_RvNarrow[bk + 1] - m_RvNarrow[bk]) * tc;
            r.m_ValleyW = m_RvValleyW[bk] + (m_RvValleyW[bk + 1] - m_RvValleyW[bk]) * tc;
            r.m_Gorge = m_RvGorge[bk] + (m_RvGorge[bk + 1] - m_RvGorge[bk]) * tc;
            r.m_Alluv = m_RvAlluv[bk] + (m_RvAlluv[bk + 1] - m_RvAlluv[bk]) * tc;
            r.m_Head = m_RvHead[bk] + (m_RvHead[bk + 1] - m_RvHead[bk]) * tc;
            r.m_Fill = m_RvFill[bk] + (m_RvFill[bk + 1] - m_RvFill[bk]) * tc;
            r.m_Area = m_RvArea != null ? m_RvArea[bk] + (m_RvArea[bk + 1] - m_RvArea[bk]) * tc : 0f;
            r.m_Valley = 1f;
            if (m_RvSpring && bk == 0 && bt < 0f)
            {
                // Past the spring the valley fades out over 900 m: the river rises at the head of its valley.
                float past = -bt * (float)Math.Sqrt(m_RvLen2[0]);
                r.m_Valley = 1f - SmoothStep(0f, 900f, past);
            }
            return r;
        }

        private void TrySegments(int k, float x, float z, ref float best, ref int bk, ref float bt)
        {
            if (k < 0)
            {
                return;
            }
            int last = m_RvCount - 2;
            for (int kk = Math.Max(0, k - kSegWindow); kk <= Math.Min(last, k + kSegWindow); kk++)
            {
                float d = SegDist2(kk, x, z, out float t);
                if (d < best)
                {
                    best = d;
                    bk = kk;
                    bt = t;
                }
            }
        }
    }
}
