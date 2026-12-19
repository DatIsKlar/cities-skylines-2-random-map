using System;
using System.IO;
using System.IO.Compression;

namespace RandomMap.Generation
{
    /// <summary>
    /// Zero-dependency 2D shaded-relief PNG renderer for the New-Game screen's live map preview and custom map-card
    /// thumbnail. Uses netstandard2.1's built-in DeflateStream so it runs cleanly inside CS2 without extra packages.
    /// </summary>
    public static class PreviewImage
    {
        private static readonly uint[] s_CrcTable = BuildCrcTable();
        // Filled on first use without a lock: only the UI thread asks for it (a race would at worst render it twice).
        private static string s_CachedThumbnailDataUrl;

        /// <summary>
        /// Custom 256x256 procedural topographic map card thumbnail (replaces CS2's default shovel-on-mountain icon),
        /// generated once in memory as a data:image/png;base64 URI.
        /// </summary>
        public static string GetCardThumbnailDataUrl()
        {
            if (s_CachedThumbnailDataUrl != null)
            {
                return s_CachedThumbnailDataUrl;
            }
            const int size = 256;
            var rgb = new byte[size * size * 3];
            var h = new float[size * size];
            var n1 = new Noise(20261215);
            var n2 = new Noise(98765431);
            for (int py = 0; py < size; py++)
            {
                float nz = (py / (float)(size - 1)) * 2f - 1f;
                for (int px = 0; px < size; px++)
                {
                    float nx = (px / (float)(size - 1)) * 2f - 1f;
                    float wx = nx + 0.35f * n1.Fbm(nx * 1.4f + 2.1f, nz * 1.4f - 1.7f, 3);
                    float wz = nz + 0.35f * n2.Fbm(nx * 1.4f - 3.3f, nz * 1.4f + 2.6f, 3);
                    // Stylized coastal mountain bay + islands + winding river valley
                    float coast = (wx * 0.65f + wz * 0.45f) + 0.38f * n1.Fbm(wx * 2.1f, wz * 2.1f, 4)
                                  - 0.28f * (float)Math.Exp(-((wx + 0.32f) * (wx + 0.32f) + (wz + 0.15f) * (wz + 0.15f)) * 4.5f);
                    float ridge = n2.RidgedFrom(wx * 2.6f + 4.1f, wz * 2.6f - 2.2f, 4, 2f, 0.45f, 0, 0f, 0f);
                    // Carve a scenic winding fjord/river channel from NE to SW
                    float riverC = Math.Abs(wz - 0.18f * (float)Math.Sin(wx * 3.8f) + 0.25f * wx);
                    float riverCut = 0.22f * (float)Math.Exp(-riverC * riverC * 95f);
                    float elev = coast > 0f
                        ? (coast * 240f + coast * ridge * 320f) * (1f - 0.88f * (float)Math.Exp(-riverC * riverC * 120f)) - riverCut * 95f
                        : coast * 90f;
                    h[py * size + px] = elev;
                }
            }

            for (int py = 0; py < size; py++)
            {
                int y0 = Math.Max(0, py - 1), y1 = Math.Min(size - 1, py + 1);
                for (int px = 0; px < size; px++)
                {
                    int x0 = Math.Max(0, px - 1), x1 = Math.Min(size - 1, px + 1);
                    float v = h[py * size + px];
                    int o = (py * size + px) * 3;
                    if (v <= 0f)
                    {
                        float d = Math.Min(1f, -v / 42f);
                        rgb[o] = (byte)(36 - 18 * d);
                        rgb[o + 1] = (byte)(108 - 44 * d);
                        rgb[o + 2] = (byte)(156 - 38 * d);
                        continue;
                    }
                    float gx = (h[py * size + x1] - h[py * size + x0]) * 0.045f;
                    float gy = (h[y1 * size + px] - h[y0 * size + px]) * 0.045f;
                    float inv = 1f / (float)Math.Sqrt(gx * gx + gy * gy + 1f);
                    // Northwest (top-left) illumination: py grows downward, so L = (-0.58, -0.58, +0.57) => +gy * 0.58.
                    float shade = 0.50f + 0.65f * Clamp((-gx * -0.58f + gy * 0.58f + 0.57f) * inv, 0f, 1f);

                    float t = Math.Min(1f, v / 280f);
                    float r, g, b;
                    if (t < 0.08f) { r = 186f; g = 178f; b = 132f; } // sandy shore
                    else if (t < 0.45f)
                    {
                        float k = (t - 0.08f) / 0.37f;
                        r = 74f + 42f * k; g = 118f + 16f * k; b = 64f + 16f * k;
                    }
                    else if (t < 0.80f)
                    {
                        float k = (t - 0.45f) / 0.35f;
                        r = 116f + 22f * k; g = 134f - 8f * k; b = 80f + 38f * k;
                    }
                    else
                    {
                        float k = (t - 0.80f) / 0.20f;
                        r = 138f + 84f * k; g = 126f + 98f * k; b = 118f + 112f * k;
                    }
                    rgb[o] = ToByte(r * shade);
                    rgb[o + 1] = ToByte(g * shade);
                    rgb[o + 2] = ToByte(b * shade);
                }
            }

            // Crisp compass-rose watermark in the bottom-right corner so the card immediately reads as procedural/random.
            DrawCompassGlyph(rgb, size, size - 30, size - 30, 16);

            s_CachedThumbnailDataUrl = "data:image/png;base64," + Convert.ToBase64String(EncodeRgbPng(rgb, size, size));
            return s_CachedThumbnailDataUrl;
        }

        /// <summary>
        /// Renders a 256x256 shaded-relief topographic preview of a generated map (water, biome-tinted relief,
        /// starting tiles, and planned highway/rail/ship connections) as a data:image/png;base64 URI.
        /// </summary>
        public static string RenderResultDataUrl(GenResult res, float seaLevel, int size = 256)
        {
            byte[] png = RenderResultPng(res, seaLevel, size);
            return "data:image/png;base64," + Convert.ToBase64String(png);
        }

        public static byte[] RenderResultPng(GenResult res, float seaLevel, int size = 256)
        {
            int n = res.m_Resolution;
            int hn = res.m_HydroResolution;
            float[] heights = res.m_Heights;
            float[] water = res.m_WaterSurface;
            float cell = 2f * GenRequest.kPlayableHalf / size;
            var elev = new float[size * size];
            var wetDepth = new float[size * size];
            // Water surface under each pixel (only with a water layer), kept so the colour pass need not look it up again.
            var waterAt = water != null ? new float[size * size] : null;
            float maxLand = 80f;

            for (int py = 0; py < size; py++)
            {
                // Top of image = North (+z)
                int hz = ClampInt((int)((1f - (py + 0.5f) / size) * n), 0, n - 1);
                int wz = ClampInt((int)((1f - (py + 0.5f) / size) * hn), 0, hn - 1);
                for (int px = 0; px < size; px++)
                {
                    int hx = ClampInt((int)(((px + 0.5f) / size) * n), 0, n - 1);
                    int wx = ClampInt((int)(((px + 0.5f) / size) * hn), 0, hn - 1);
                    float y = heights[hz * n + hx];
                    float a = y - seaLevel;
                    elev[py * size + px] = a;
                    if (a > maxLand) maxLand = a;
                    float ws = water != null ? water[wz * hn + wx] : GenResult.Dry;
                    if (waterAt != null) waterAt[py * size + px] = ws;
                    float depth = ws > GenResult.Dry ? ws - y : (a < 0f ? -a : 0f);
                    wetDepth[py * size + px] = depth > 0.08f ? depth : 0f;
                }
            }

            GetBiomePalette(res.m_Region, out float lr, out float lg, out float lb,
                out float mr, out float mg, out float mb, out float hr, out float hg, out float hb);
            float snowAlt = res.m_Region == RegionChoice.Alpine || res.m_Region == RegionChoice.Fjords || res.m_Region == RegionChoice.Subarctic
                ? Math.Min(maxLand * 0.72f, 420f)
                : 9999f;

            var rgb = new byte[size * size * 3];
            float normH = Math.Max(140f, maxLand);
            for (int py = 0; py < size; py++)
            {
                int y0 = Math.Max(0, py - 1), y1 = Math.Min(size - 1, py + 1);
                for (int px = 0; px < size; px++)
                {
                    int x0 = Math.Max(0, px - 1), x1 = Math.Min(size - 1, px + 1);
                    int idx = py * size + px;
                    int o = idx * 3;
                    float wd = wetDepth[idx];
                    if (wd > 0f)
                    {
                        float d = Math.Min(1f, wd / 28f);
                        bool isSea = elev[idx] < 0.25f && (waterAt == null || (waterAt[idx] - seaLevel) < 0.4f);
                        if (isSea)
                        {
                            rgb[o] = (byte)(36 - 19 * d);
                            rgb[o + 1] = (byte)(104 - 46 * d);
                            rgb[o + 2] = (byte)(156 - 42 * d);
                        }
                        else
                        {
                            // Fresh water (river/lakes): slightly brighter turquoise-blue so valleys stand out clearly.
                            rgb[o] = (byte)(52 - 14 * d);
                            rgb[o + 1] = (byte)(136 - 30 * d);
                            rgb[o + 2] = (byte)(184 - 26 * d);
                        }
                        continue;
                    }

                    float gx = (elev[py * size + x1] - elev[py * size + x0]) / ((x1 - x0) * cell) * 2.4f;
                    float gy = (elev[y1 * size + px] - elev[y0 * size + px]) / ((y1 - y0) * cell) * 2.4f;
                    float inv = 1f / (float)Math.Sqrt(gx * gx + gy * gy + 1f);
                    // Northwest (top-left) illumination: py grows southward, matching Preview/Program.cs.
                    float ndotl = Clamp((-gx * -0.58f + gy * 0.58f + 0.57f) * inv, 0f, 1f);
                    float shade = 0.42f + 0.78f * ndotl;

                    float a = Math.Max(0f, elev[idx]);
                    float t = Clamp(a / normH, 0f, 1f);
                    float r, g, b;
                    if (t < 0.45f)
                    {
                        float k = t / 0.45f;
                        r = lr + (mr - lr) * k;
                        g = lg + (mg - lg) * k;
                        b = lb + (mb - lb) * k;
                    }
                    else
                    {
                        float k = (t - 0.45f) / 0.55f;
                        r = mr + (hr - mr) * k;
                        g = mg + (hg - mg) * k;
                        b = mb + (hb - mb) * k;
                    }
                    if (a > snowAlt)
                    {
                        float sk = Clamp((a - snowAlt) / 140f, 0f, 0.85f);
                        r += (232f - r) * sk;
                        g += (236f - g) * sk;
                        b += (242f - b) * sk;
                    }
                    rgb[o] = ToByte(r * shade);
                    rgb[o + 1] = ToByte(g * shade);
                    rgb[o + 2] = ToByte(b * shade);
                }
            }

            // Draw planned outside connections (ship cyan, rail pale slate, highway warm gold).
            if (res.m_Planned != null)
            {
                foreach (PlannedNet net in res.m_Planned)
                {
                    if (net == null || net.Count < 2 || net.m_Kind == PlannedKind.Power)
                    {
                        continue;
                    }
                    byte cr, cg, cb;
                    int thick;
                    if (net.m_Kind == PlannedKind.Road) { cr = 246; cg = 204; cb = 68; thick = 1; }
                    else if (net.m_Kind == PlannedKind.Rail) { cr = 224; cg = 228; cb = 238; thick = 0; }
                    else { cr = 96; cg = 216; cb = 238; thick = 0; }
                    for (int i = 0; i + 1 < net.Count; i++)
                    {
                        WorldToPx(net.m_X[i], net.m_Z[i], size, out int x0, out int y0);
                        WorldToPx(net.m_X[i + 1], net.m_Z[i + 1], size, out int x1, out int y1);
                        DrawLine(rgb, size, x0, y0, x1, y1, cr, cg, cb, thick);
                    }
                }
            }

            // Draw starting tiles perimeter in crisp coral-red (handles both 3x3 blocks and non-rectangular island clusters).
            if (res.m_StartTiles != null && res.m_StartTiles.Length > 0)
            {
                const int grid = TerrainGenerator.kMapTiles;
                var occupied = new System.Collections.Generic.HashSet<int>(res.m_StartTiles);
                float tile = 2f * GenRequest.kPlayableHalf / grid;
                foreach (int idx in occupied)
                {
                    int tx = idx % grid, tz = idx / grid;
                    float wx0 = -GenRequest.kPlayableHalf + tx * tile;
                    float wx1 = wx0 + tile;
                    float wz0 = -GenRequest.kPlayableHalf + tz * tile;
                    float wz1 = wz0 + tile;
                    WorldToPx(wx0, wz1, size, out int px0, out int py0);
                    WorldToPx(wx1, wz0, size, out int px1, out int py1);
                    if (tz + 1 >= grid || !occupied.Contains((tz + 1) * grid + tx))
                        DrawLine(rgb, size, px0, py0, px1, py0, 236, 78, 72, 1);
                    if (tz - 1 < 0 || !occupied.Contains((tz - 1) * grid + tx))
                        DrawLine(rgb, size, px0, py1, px1, py1, 236, 78, 72, 1);
                    if (tx - 1 < 0 || !occupied.Contains(tz * grid + (tx - 1)))
                        DrawLine(rgb, size, px0, py0, px0, py1, 236, 78, 72, 1);
                    if (tx + 1 >= grid || !occupied.Contains(tz * grid + (tx + 1)))
                        DrawLine(rgb, size, px1, py0, px1, py1, 236, 78, 72, 1);
                }
            }

            return EncodeRgbPng(rgb, size, size);
        }

        private static void GetBiomePalette(RegionChoice r, out float lr, out float lg, out float lb,
            out float mr, out float mg, out float mb, out float hr, out float hg, out float hb)
        {
            switch (r)
            {
                case RegionChoice.Desert:
                    lr = 196; lg = 162; lb = 104; mr = 186; mg = 122; mb = 74; hr = 150; hg = 88; hb = 58;
                    break;
                case RegionChoice.Australian:
                case RegionChoice.DryHills:
                    lr = 166; lg = 152; lb = 94; mr = 164; mg = 118; mb = 74; hr = 142; hg = 98; hb = 70;
                    break;
                case RegionChoice.Mediterranean:
                    lr = 132; lg = 148; lb = 84; mr = 156; mg = 140; mb = 98; hr = 162; hg = 150; hb = 134;
                    break;
                case RegionChoice.Tropical:
                case RegionChoice.Subtropical:
                    lr = 62; lg = 126; lb = 62; mr = 94; mg = 134; mb = 74; hr = 138; hg = 134; hb = 112;
                    break;
                case RegionChoice.Fjords:
                case RegionChoice.Alpine:
                case RegionChoice.Subarctic:
                    lr = 76; lg = 118; lb = 70; mr = 124; mg = 128; mb = 114; hr = 154; hg = 156; hb = 158;
                    break;
                default:
                    lr = 84; lg = 132; lb = 70; mr = 142; mg = 136; mb = 92; hr = 156; hg = 146; hb = 136;
                    break;
            }
        }

        private static void WorldToPx(float wx, float wz, int size, out int px, out int py)
        {
            float u = (wx + GenRequest.kPlayableHalf) / (2f * GenRequest.kPlayableHalf);
            float v = 1f - (wz + GenRequest.kPlayableHalf) / (2f * GenRequest.kPlayableHalf);
            px = ClampInt((int)(u * size), 0, size - 1);
            py = ClampInt((int)(v * size), 0, size - 1);
        }

        private static void DrawLine(byte[] rgb, int size, int x0, int y0, int x1, int y1, byte r, byte g, byte b, int thick)
        {
            int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
            int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
            int err = dx + dy;
            for (int guard = 0; guard < size * 4; guard++)
            {
                Plot(rgb, size, x0, y0, r, g, b, thick);
                if (x0 == x1 && y0 == y1) break;
                int e2 = 2 * err;
                if (e2 >= dy) { err += dy; x0 += sx; }
                if (e2 <= dx) { err += dx; y0 += sy; }
            }
        }

        private static void Plot(byte[] rgb, int size, int x, int y, byte r, byte g, byte b, int thick)
        {
            for (int dy = -thick; dy <= thick; dy++)
            {
                int yy = y + dy;
                if (yy < 0 || yy >= size) continue;
                for (int dx = -thick; dx <= thick; dx++)
                {
                    int xx = x + dx;
                    if (xx < 0 || xx >= size) continue;
                    int o = (yy * size + xx) * 3;
                    rgb[o] = r; rgb[o + 1] = g; rgb[o + 2] = b;
                }
            }
        }

        private static void DrawCompassGlyph(byte[] rgb, int size, int cx, int cy, int rad)
        {
            // Dark circular badge + white 4-point compass star
            for (int dy = -rad - 2; dy <= rad + 2; dy++)
            {
                int y = cy + dy;
                if (y < 0 || y >= size) continue;
                for (int dx = -rad - 2; dx <= rad + 2; dx++)
                {
                    int x = cx + dx;
                    if (x < 0 || x >= size) continue;
                    float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                    if (dist <= rad + 2f)
                    {
                        int o = (y * size + x) * 3;
                        float a = dist > rad ? 0.55f : 0.62f;
                        rgb[o] = (byte)(rgb[o] * (1f - a) + 18 * a);
                        rgb[o + 1] = (byte)(rgb[o + 1] * (1f - a) + 22 * a);
                        rgb[o + 2] = (byte)(rgb[o + 2] * (1f - a) + 28 * a);
                    }
                }
            }
            int r2 = rad - 3;
            DrawLine(rgb, size, cx, cy - r2, cx, cy + r2, 238, 242, 248, 0);
            DrawLine(rgb, size, cx - r2, cy, cx + r2, cy, 238, 242, 248, 0);
            DrawLine(rgb, size, cx, cy - r2, cx + 3, cy - 3, 246, 204, 68, 0);
            DrawLine(rgb, size, cx, cy - r2, cx - 3, cy - 3, 246, 204, 68, 0);
            Plot(rgb, size, cx, cy, 246, 204, 68, 1);
        }

        private static float Clamp(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);
        private static int ClampInt(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
        private static byte ToByte(float v) => (byte)(v < 0f ? 0 : (v > 255f ? 255 : (int)(v + 0.5f)));

        /// <summary>Encodes an RGB24 buffer (w * h * 3 bytes) as a valid standard PNG byte array.</summary>
        public static byte[] EncodeRgbPng(byte[] rgb, int w, int h)
        {
            using var ms = new MemoryStream(w * h);
            // PNG signature
            ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);

            // IHDR
            var ihdr = new byte[13];
            WriteBE(ihdr, 0, (uint)w);
            WriteBE(ihdr, 4, (uint)h);
            ihdr[8] = 8; // bit depth
            ihdr[9] = 2; // color type RGB
            WriteChunk(ms, "IHDR", ihdr);

            // Zlib stream: 0x78 0x01 (deflate, fastest) + DeflateStream(Sub filter) + Adler32
            byte[] zlib;
            using (var zms = new MemoryStream(w * h))
            {
                zms.WriteByte(0x78);
                zms.WriteByte(0x01);
                uint s1 = 1, s2 = 0;
                int stride = w * 3;
                var row = new byte[stride + 1];
                using (var ds = new DeflateStream(zms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    for (int y = 0; y < h; y++)
                    {
                        row[0] = 1; // PNG Sub filter
                        int src = y * stride;
                        for (int x = 0; x < stride; x++)
                        {
                            byte cur = rgb[src + x];
                            byte left = x >= 3 ? rgb[src + x - 3] : (byte)0;
                            row[x + 1] = unchecked((byte)(cur - left));
                        }
                        ds.Write(row, 0, row.Length);
                        for (int i = 0; i < row.Length; i++)
                        {
                            s1 = (s1 + row[i]) % 65521u;
                            s2 = (s2 + s1) % 65521u;
                        }
                    }
                }
                uint adler = (s2 << 16) | s1;
                var ab = new byte[4];
                WriteBE(ab, 0, adler);
                zms.Write(ab, 0, 4);
                zlib = zms.ToArray();
            }
            WriteChunk(ms, "IDAT", zlib);
            WriteChunk(ms, "IEND", Array.Empty<byte>());
            return ms.ToArray();
        }

        private static void WriteChunk(Stream s, string type, byte[] data)
        {
            var hdr = new byte[8];
            WriteBE(hdr, 0, (uint)data.Length);
            hdr[4] = (byte)type[0]; hdr[5] = (byte)type[1]; hdr[6] = (byte)type[2]; hdr[7] = (byte)type[3];
            s.Write(hdr, 0, 8);
            if (data.Length > 0)
            {
                s.Write(data, 0, data.Length);
            }
            uint crc = 0xFFFFFFFFu;
            for (int i = 4; i < 8; i++) crc = s_CrcTable[(crc ^ hdr[i]) & 0xFF] ^ (crc >> 8);
            for (int i = 0; i < data.Length; i++) crc = s_CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            var cb = new byte[4];
            WriteBE(cb, 0, crc ^ 0xFFFFFFFFu);
            s.Write(cb, 0, 4);
        }

        private static void WriteBE(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v >> 24);
            b[o + 1] = (byte)(v >> 16);
            b[o + 2] = (byte)(v >> 8);
            b[o + 3] = (byte)v;
        }

        private static uint[] BuildCrcTable()
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                {
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : (c >> 1);
                }
                t[n] = c;
            }
            return t;
        }
    }
}
