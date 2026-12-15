using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>The map is a 23 x 23 grid of purchasable tiles over the playable square.</summary>
        public const int kMapTiles = 23;
        private const float kTileSize = 2f * kHalf / kMapTiles;
        private static readonly float[] s_StartWetLimits = { 0.03f, 0.08f, 0.25f };

        /// <summary>
        /// The starting area the roads lead to, kept dry and gentle: the chosen tiles, or the base map's. The terrain
        /// is shaped around the style's own core spot (StyleParams.m_StartX/Z); the site is chosen afterwards.
        /// </summary>
        private float m_SiteX, m_SiteZ, m_SiteR;

        private void UseCoreAsSite()
        {
            m_SiteX = m_P.m_StartX * kHalf;
            m_SiteZ = m_P.m_StartZ * kHalf;
            m_SiteR = Math.Max(400f, m_P.m_StartRadius * kHalf);
        }

        /// <summary>
        /// Picks the starting tiles on the finished terrain and river. Of all square tile blocks (as many tiles as the
        /// base map starts with, two tiles in from the edge), the best is dry, gentle and even, with river, sea or lake
        /// near but not in it, and not far from the terrain's core. A little seeded randomness breaks near ties.
        /// </summary>
        private void ChooseStartTiles()
        {
            const int per = 8;
            int n = kMapTiles * per;
            float cell = kTileSize / per;
            int cells = n * n;
            var h = new float[cells];
            var river = new bool[cells];
            var sea = new bool[cells];
            var headLake = new bool[cells];
            Parallel.For(0, n, z =>
            {
                float wz = -kHalf + (z + 0.5f) * cell;
                for (int x = 0; x < n; x++)
                {
                    float wx = -kHalf + (x + 0.5f) * cell;
                    RiverSample r = SampleRiver(wx, wz);
                    float hh = RavineCarve(wx, wz, RiverCarve(ShapeWith(wx, wz, true), r));
                    int i = z * n + x;
                    h[i] = hh;
                    river[i] = r.m_Has && r.m_D < r.m_W + 40f;
                    headLake[i] = InHeadLake(wx, wz, hh) || InTerminalLake(wx, wz, hh);
                    sea[i] = hh < 0.5f;
                }
            });
            // The start's soft edge (levelled ground, ~225 m past the tiles) holds a head lake's water down to its own
            // ground, leaving the lake dry: keep the tiles 3 cells (~300 m) clear of the lake.
            bool oldHeadLake = m_Req.Flag(Flags.NoStartNearHeadlake);
            var nearHeadLake = new bool[cells];
            if (!oldHeadLake && (m_HlMask != null || m_TlMask != null))
            {
                for (int z = 0; z < n; z++)
                {
                    for (int x = 0; x < n; x++)
                    {
                        if (!headLake[z * n + x])
                        {
                            continue;
                        }
                        for (int dz = Math.Max(0, z - 3); dz <= Math.Min(n - 1, z + 3); dz++)
                        {
                            for (int dx = Math.Max(0, x - 3); dx <= Math.Min(n - 1, x + 3); dx++)
                            {
                                nearHeadLake[dz * n + dx] = true;
                            }
                        }
                    }
                }
            }
            // Sea: below sea level and connected to the map edge, not the river's own sea-level stretch.
            var openSea = new bool[cells];
            var queue = new Queue<int>();
            for (int i = 0; i < cells; i++)
            {
                int x = i % n, z = i / n;
                if ((x == 0 || z == 0 || x == n - 1 || z == n - 1) && sea[i] && !river[i])
                {
                    openSea[i] = true;
                    queue.Enqueue(i);
                }
            }
            while (queue.Count > 0)
            {
                int c = queue.Dequeue();
                int cx = c % n, cz = c / n;
                for (int k4 = 0; k4 < 4; k4++)
                {
                    int nx = cx + kDx[k4], nz = cz + kDz[k4];
                    int nb = nz * n + nx;
                    if (nx >= 0 && nz >= 0 && nx < n && nz < n && !openSea[nb] && sea[nb] && !river[nb])
                    {
                        openSea[nb] = true;
                        queue.Enqueue(nb);
                    }
                }
            }
            // Lake candidates: hollows 6 m deep or more. Not counted as wet: the hydrology never floods the starting
            // tiles, and in Mountains the cleared basin round the core is one big hollow (the only flat land).
            bool[] lake = Hollows(h, river, openSea, n, 6f);
            var slope = new float[cells];
            for (int z = 0; z < n; z++)
            {
                for (int x = 0; x < n; x++)
                {
                    int x0 = Math.Max(0, x - 1), x1 = Math.Min(n - 1, x + 1), z0 = Math.Max(0, z - 1), z1 = Math.Min(n - 1, z + 1);
                    float gx = (h[z * n + x1] - h[z * n + x0]) / ((x1 - x0) * cell);
                    float gz = (h[z1 * n + x] - h[z0 * n + x]) / ((z1 - z0) * cell);
                    slope[z * n + x] = (float)Math.Sqrt(gx * gx + gz * gz);
                }
            }
            float[] dRiver = ChamferDistance(river, n, cell);
            float[] dSea = ChamferDistance(openSea, n, cell);
            float[] dLake = ChamferDistance(lake, n, cell);

            int k = Math.Max(1, (int)Math.Round(Math.Sqrt(Math.Max(1, m_Req.m_StartTileCount))));
            float coreX = m_P.m_StartX * kHalf, coreZ = m_P.m_StartZ * kHalf;
            var rng = new Rng(m_Req.m_Seed ^ 0x51735);
            float best = float.MinValue;
            int bx = -1, bz = -1;
            float bWet = 0f, bSlope = 0f, bRelief = 0f, bRiver = 0f, bSea = 0f;
            // At most 3 % wet (no river through the town), then 8 %, then a quarter before giving up: very wet maps
            // (islands at 200 % water) may have no drier block.
            foreach (float wetLimit in s_StartWetLimits)
            {
                if (bx >= 0)
                {
                    break;
                }
                // At least two tiles in from the map edge, so the city has land on every side.
                for (int tz = 2; tz + k <= kMapTiles - 2; tz++)
                {
                    for (int tx = 2; tx + k <= kMapTiles - 2; tx++)
                    {
                        float jitter = rng.Range(-0.25f, 0.25f);
                        int wet = 0, steep = 0, total = 0, inLake = 0, inHeadLake = 0;
                        float slopeSum = 0f, minH = float.MaxValue, maxH = float.MinValue;
                        float nearRiver = float.MaxValue, nearSea = float.MaxValue, nearLake = float.MaxValue;
                        for (int z = tz * per; z < (tz + k) * per; z++)
                        {
                            for (int x = tx * per; x < (tx + k) * per; x++)
                            {
                                int i = z * n + x;
                                total++;
                                if (river[i] || openSea[i] || headLake[i])
                                {
                                    wet++;
                                }
                                if (oldHeadLake ? headLake[i] : nearHeadLake[i])
                                {
                                    inHeadLake++;
                                }
                                if (lake[i])
                                {
                                    inLake++;
                                }
                                slopeSum += slope[i];
                                if (slope[i] > 0.15f)
                                {
                                    steep++;
                                }
                                minH = Math.Min(minH, h[i]);
                                maxH = Math.Max(maxH, h[i]);
                                nearRiver = Math.Min(nearRiver, dRiver[i]);
                                nearSea = Math.Min(nearSea, dSea[i]);
                                nearLake = Math.Min(nearLake, dLake[i]);
                            }
                        }
                        float wetFrac = wet / (float)total;
                        float meanSlope = slopeSum / total;
                        float relief = maxH - minH;
                        float cx = -kHalf + (tx + 0.5f * k) * kTileSize, cz = -kHalf + (tz + 0.5f * k) * kTileSize;
                        if (DebugRiver && Dist(cx, cz, coreX, coreZ) < kTileSize)
                        {
                            Log($"  start block ({tx},{tz}) near the core: {wetFrac:P0} wet, {inLake / (float)total:P0} in a lake hollow, slope {meanSlope:P0}, steep {steep / (float)total:P0}, relief {relief:F0} m");
                        }
                        // Never on the head lake (except on the last try): the town's ground is levelled, which fills
                        // the lake.
                        if (wetFrac > wetLimit || inHeadLake > 0 && wetLimit < 0.25f)
                        {
                            continue;
                        }
                        // Near the core and well inside the map: a start in a corner leaves most of the map behind it.
                        float score = -30f * wetFrac - 6f * inLake / total - 25f * meanSlope - 8f * steep / total - relief / 50f
                                      - Dist(cx, cz, coreX, coreZ) / 3000f - 5f * SmoothStep(3000f, 6000f, Dist(cx, cz, 0f, 0f)) + jitter;
                        if (m_P.m_River)
                        {
                            // On River Valley maps the town belongs by the river.
                            score += (m_P.m_Style == MapStyle.RiverValley ? 3f : 1.5f) * (1f - SmoothStep(300f, 2000f, nearRiver));
                        }
                        score += 1.0f * (1f - SmoothStep(300f, 2500f, nearSea));
                        score += 0.4f * (1f - SmoothStep(200f, 1500f, nearLake));
                        if (score > best)
                        {
                            best = score;
                            bx = tx;
                            bz = tz;
                            bWet = wetFrac;
                            bSlope = meanSlope;
                            bRelief = relief;
                            bRiver = nearRiver;
                            bSea = nearSea;
                        }
                    }
                }
            }
            if (bx < 0)
            {
                // The base map's tiles stay, so the roads must lead there, not to the core.
                float sx = 0f, sz = 0f, minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                int pts = 0;
                foreach (float[] poly in m_Req.m_StartAreas)
                {
                    for (int q = 0; q < poly.Length; q += 2)
                    {
                        sx += poly[q];
                        sz += poly[q + 1];
                        minX = Math.Min(minX, poly[q]);
                        maxX = Math.Max(maxX, poly[q]);
                        minZ = Math.Min(minZ, poly[q + 1]);
                        maxZ = Math.Max(maxZ, poly[q + 1]);
                        pts++;
                    }
                }
                if (pts > 0)
                {
                    m_SiteX = sx / pts;
                    m_SiteZ = sz / pts;
                    m_SiteR = Math.Max(400f, 0.5f * Math.Max(maxX - minX, maxZ - minZ));
                }
                Log($"starting tiles: no dry block found, keeping the base map's round ({m_SiteX:F0},{m_SiteZ:F0})");
                return;
            }

            m_Req.m_StartAreas.Clear();
            var tiles = new int[k * k];
            for (int z = 0; z < k; z++)
            {
                for (int x = 0; x < k; x++)
                {
                    int tx = bx + x, tz = bz + z;
                    tiles[z * k + x] = tz * kMapTiles + tx;
                    float x0 = -kHalf + tx * kTileSize, z0 = -kHalf + tz * kTileSize;
                    m_Req.m_StartAreas.Add(new[] { x0, z0, x0 + kTileSize, z0, x0 + kTileSize, z0 + kTileSize, x0, z0 + kTileSize });
                }
            }
            m_SiteX = -kHalf + (bx + 0.5f * k) * kTileSize;
            m_SiteZ = -kHalf + (bz + 0.5f * k) * kTileSize;
            m_SiteR = 0.5f * k * kTileSize;
            m_Out.m_StartTiles = tiles;
            m_Out.m_StartCentre = new[] { m_SiteX, m_SiteZ };
            Log($"starting tiles: {k}x{k} at tile ({bx},{bz}), centre ({m_SiteX:F0},{m_SiteZ:F0}); {bWet:P0} wet, mean slope {bSlope:P0}, " +
                $"relief {bRelief:F0} m, river {(bRiver < 1e8f ? $"{bRiver:F0} m" : "none")}, sea {(bSea < 1e8f ? $"{bSea:F0} m" : "none")} away; " +
                $"{Dist(m_SiteX, m_SiteZ, coreX, coreZ):F0} m from the core");
        }

        /// <summary>Cells at least minDepth under their spill level (priority flood from the edge, sea and river).</summary>
        private static bool[] Hollows(float[] h, bool[] river, bool[] sea, int n, float minDepth)
        {
            int cells = n * n;
            var filled = new float[cells];
            var done = new bool[cells];
            var heap = new MinHeap(n * 8);
            for (int i = 0; i < cells; i++)
            {
                int x = i % n, z = i / n;
                if (x == 0 || z == 0 || x == n - 1 || z == n - 1 || river[i] || sea[i])
                {
                    filled[i] = h[i];
                    done[i] = true;
                    heap.Push(h[i], i);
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
                    filled[nb] = Math.Max(h[nb], level);
                    heap.Push(filled[nb], nb);
                }
            }
            var hollow = new bool[cells];
            for (int i = 0; i < cells; i++)
            {
                hollow[i] = filled[i] - h[i] >= minDepth;
            }
            return hollow;
        }
    }
}
