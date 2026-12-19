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
        private static readonly float[] s_StartWetLimits = { 0.045f, 0.08f, 0.25f };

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
        /// Stage B: picks the starting tiles directly on the finished Stage-A terrain and hydrology (real eroded
        /// slopes, rivers, creeks, sea, and admitted lakes). Zero pre-nature noise re-evaluation or hollow guessing.
        /// </summary>
        private void ChooseStartTiles()
        {
            const int per = 8;
            int n = kMapTiles * per;
            float cell = kTileSize / per;
            int cells = n * n;
            var h = new float[cells];
            var river = new bool[cells];
            var openSea = new bool[cells];
            var lake = new bool[cells];
            float sea = m_Req.m_SeaLevel;
            int hn = kCtrlRes;
            Parallel.For(0, n, z =>
            {
                float wz0 = -kHalf + z * cell, wz1 = wz0 + cell;
                int cz0 = Clamp((int)((wz0 + kHalf) / kCtrlCell), 0, hn - 1);
                int cz1 = Clamp((int)((wz1 + kHalf) / kCtrlCell), 0, hn - 1);
                for (int x = 0; x < n; x++)
                {
                    float wx0 = -kHalf + x * cell, wx1 = wx0 + cell;
                    int cx0 = Clamp((int)((wx0 + kHalf) / kCtrlCell), 0, hn - 1);
                    int cx1 = Clamp((int)((wx1 + kHalf) / kCtrlCell), 0, hn - 1);
                    float sumH = 0f;
                    int cnt = 0;
                    bool isRv = false, isSea = false, isLk = false;
                    for (int cz = cz0; cz <= cz1; cz++)
                    {
                        int row = cz * hn;
                        for (int cx = cx0; cx <= cx1; cx++)
                        {
                            int ci = row + cx;
                            sumH += m_Hydro[ci] - sea;
                            cnt++;
                            if (m_RiverBand[ci]) isRv = true;
                            if (m_IsSea[ci]) isSea = true;
                            else if (m_Surface[ci] > m_Hydro[ci])
                            {
                                if (m_RiverBand[ci]) isRv = true;
                                else isLk = true;
                            }
                        }
                    }
                    int i = z * n + x;
                    h[i] = cnt > 0 ? sumH / cnt : 0f;
                    river[i] = isRv;
                    openSea[i] = isSea;
                    lake[i] = isLk;
                }
            });
            // Exact wet fraction per 184x184 cell from Stage-A m_Surface > m_Hydro (matches ComputeStartAreaLandFraction).
            var wetCellFrac = new float[cells];
            Parallel.For(0, n, z =>
            {
                float wz0 = -kHalf + z * cell, wz1 = wz0 + cell;
                int cz0 = Clamp((int)((wz0 + kHalf) / kCtrlCell), 0, hn - 1);
                int cz1 = Clamp((int)((wz1 + kHalf) / kCtrlCell), 0, hn - 1);
                for (int x = 0; x < n; x++)
                {
                    float wx0 = -kHalf + x * cell, wx1 = wx0 + cell;
                    int cx0 = Clamp((int)((wx0 + kHalf) / kCtrlCell), 0, hn - 1);
                    int cx1 = Clamp((int)((wx1 + kHalf) / kCtrlCell), 0, hn - 1);
                    int wCnt = 0, cCnt = 0;
                    for (int cz = cz0; cz <= cz1; cz++)
                    {
                        int row = cz * hn;
                        for (int cx = cx0; cx <= cx1; cx++)
                        {
                            cCnt++;
                            if (m_Surface[row + cx] > m_Hydro[row + cx]) wCnt++;
                        }
                    }
                    wetCellFrac[z * n + x] = cCnt > 0 ? wCnt / (float)cCnt : 0f;
                }
            });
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
            // Pass 1 requires <= 4.5 % wet AND buildable slope (<= 22 %) so dry valleys win without picking 50 % cliffs;
            // later passes relax wetness (8 %, 25 %) on ultra-wet archipelagos/mountain islands.
            for (int pass = 0; pass < s_StartWetLimits.Length; pass++)
            {
                float wetLimit = s_StartWetLimits[pass];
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
                        float wetSum = 0f;
                        int steep = 0, total = 0, inLake = 0;
                        float slopeSum = 0f, minH = float.MaxValue, maxH = float.MinValue;
                        float nearRiver = float.MaxValue, nearSea = float.MaxValue, nearLake = float.MaxValue;
                        for (int z = tz * per; z < (tz + k) * per; z++)
                        {
                            for (int x = tx * per; x < (tx + k) * per; x++)
                            {
                                int i = z * n + x;
                                total++;
                                wetSum += wetCellFrac[i];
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
                        float wetFrac = wetSum / total;
                        float meanSlope = slopeSum / total;
                        float relief = maxH - minH;
                        float cx = -kHalf + (tx + 0.5f * k) * kTileSize, cz = -kHalf + (tz + 0.5f * k) * kTileSize;
                        if (DebugRiver && Dist(cx, cz, coreX, coreZ) < kTileSize)
                        {
                            Log($"  start block ({tx},{tz}) near the core: {wetFrac:P0} wet, {inLake / (float)total:P0} in a lake, slope {meanSlope:P0}, steep {steep / (float)total:P0}, relief {relief:F0} m");
                        }
                        if (wetFrac > wetLimit || (pass == 0 && meanSlope > 0.22f))
                        {
                            continue;
                        }
                        // Near the core and well inside the map: a start in a corner leaves most of the map behind it.
                        float extraWet = Math.Max(0f, wetFrac - 0.03f);
                        float score = -30f * wetFrac - 70f * extraWet - 6f * inLake / total - 25f * meanSlope - 8f * steep / total - relief / 50f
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
            // If no 3x3 square achieved <= 4.5 % wet (e.g. curved archipelago islands or dense lake peninsulas),
            // grow a contiguous island-hugging cluster of k*k dry tiles so starting tiles stay >= 95 % dry without bulldozing.
            int[] clusterTiles = null;
            float clusterWet = float.MaxValue, clusterSlope = 0f, clusterX = 0f, clusterZ = 0f;
            if (bx < 0 || bWet > 0.045f)
            {
                int wantCount = k * k;
                var tileWet = new float[kMapTiles * kMapTiles];
                var tileSlope = new float[kMapTiles * kMapTiles];
                for (int tz = 0; tz < kMapTiles; tz++)
                {
                    for (int tx = 0; tx < kMapTiles; tx++)
                    {
                        float ws = 0f, ss = 0f;
                        for (int z = tz * per; z < (tz + 1) * per; z++)
                        {
                            for (int x = tx * per; x < (tx + 1) * per; x++)
                            {
                                int i = z * n + x;
                                ws += wetCellFrac[i];
                                ss += slope[i];
                            }
                        }
                        tileWet[tz * kMapTiles + tx] = ws / (per * per);
                        tileSlope[tz * kMapTiles + tx] = ss / (per * per);
                    }
                }
                // Try growing a contiguous cluster from the top 8 driest/gentlest interior seed tiles.
                var seeds = new List<int>();
                for (int tz = 1; tz < kMapTiles - 1; tz++)
                {
                    for (int tx = 1; tx < kMapTiles - 1; tx++)
                    {
                        int ti = tz * kMapTiles + tx;
                        if (tileWet[ti] <= 0.12f) seeds.Add(ti);
                    }
                }
                seeds.Sort((a, b) =>
                {
                    float sa = tileWet[a] * 30f + tileSlope[a] * 10f + Dist(-kHalf + (a % kMapTiles + 0.5f) * kTileSize, -kHalf + (a / kMapTiles + 0.5f) * kTileSize, coreX, coreZ) / 6000f;
                    float sb = tileWet[b] * 30f + tileSlope[b] * 10f + Dist(-kHalf + (b % kMapTiles + 0.5f) * kTileSize, -kHalf + (b / kMapTiles + 0.5f) * kTileSize, coreX, coreZ) / 6000f;
                    return sa.CompareTo(sb);
                });
                int trySeeds = Math.Min(8, seeds.Count);
                int[] dtx = { 1, -1, 0, 0 }, dtz = { 0, 0, 1, -1 };
                for (int si = 0; si < trySeeds; si++)
                {
                    var picked = new List<int> { seeds[si] };
                    var used = new bool[kMapTiles * kMapTiles];
                    used[seeds[si]] = true;
                    while (picked.Count < wantCount)
                    {
                        int bestNb = -1;
                        float bestNbScore = float.MaxValue;
                        foreach (int p in picked)
                        {
                            int px = p % kMapTiles, pz = p / kMapTiles;
                            for (int d = 0; d < 4; d++)
                            {
                                int nx = px + dtx[d], nz = pz + dtz[d];
                                if (nx < 1 || nz < 1 || nx >= kMapTiles - 1 || nz >= kMapTiles - 1) continue;
                                int ni = nz * kMapTiles + nx;
                                if (used[ni]) continue;
                                float sc = tileWet[ni] * 40f + tileSlope[ni] * 8f;
                                if (sc < bestNbScore) { bestNbScore = sc; bestNb = ni; }
                            }
                        }
                        if (bestNb < 0) break;
                        used[bestNb] = true;
                        picked.Add(bestNb);
                    }
                    if (picked.Count == wantCount)
                    {
                        float wSum = 0f, sSum = 0f;
                        int anchor = picked[0];
                        foreach (int ti in picked)
                        {
                            wSum += tileWet[ti];
                            sSum += tileSlope[ti];
                            if (tileWet[ti] < tileWet[anchor]) anchor = ti;
                        }
                        float avgW = wSum / wantCount;
                        if (avgW < clusterWet)
                        {
                            clusterWet = avgW;
                            clusterSlope = sSum / wantCount;
                            clusterTiles = picked.ToArray();
                            clusterX = -kHalf + (anchor % kMapTiles + 0.5f) * kTileSize;
                            clusterZ = -kHalf + (anchor / kMapTiles + 0.5f) * kTileSize;
                        }
                    }
                }
            }

            if (clusterTiles != null && (bx < 0 || clusterWet + 0.01f < bWet))
            {
                m_Req.m_StartAreas.Clear();
                foreach (int ti in clusterTiles)
                {
                    int tx = ti % kMapTiles, tz = ti / kMapTiles;
                    float x0 = -kHalf + tx * kTileSize, z0 = -kHalf + tz * kTileSize;
                    m_Req.m_StartAreas.Add(new[] { x0, z0, x0 + kTileSize, z0, x0 + kTileSize, z0 + kTileSize, x0, z0 + kTileSize });
                }
                m_SiteX = clusterX;
                m_SiteZ = clusterZ;
                m_SiteR = 0.5f * k * kTileSize;
                m_Out.m_StartTiles = clusterTiles;
                m_Out.m_StartCentre = new[] { m_SiteX, m_SiteZ };
                Log($"starting tiles: {clusterTiles.Length}-tile island-hugging cluster round ({m_SiteX:F0},{m_SiteZ:F0}); {clusterWet:P0} wet, mean slope {clusterSlope:P0}");
                return;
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
    }
}
