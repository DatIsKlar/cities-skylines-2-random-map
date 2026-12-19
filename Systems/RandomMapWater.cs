using System;
using Game.Common;
using Game.Simulation;
using HarmonyLib;
using RandomMap.Generation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Transform = Game.Objects.Transform;
using WaterSourceData = Game.Simulation.WaterSourceData;


namespace RandomMap.Systems
{
    public partial class RandomMapLoadSystem
    {
        private static readonly AccessTools.FieldRef<WaterSystem, WaterSimulation> s_WaterSim =
            AccessTools.FieldRefAccess<WaterSystem, WaterSimulation>("m_waterSim");

        // A water source needs at least this much water over the ground to hold its level; a cell counts as wet
        // (in the prefill textures) when its water is deeper than the second value.
        private const float kMinSourceDepth = Cs2Contract.kMinSourceDepth;
        private const float kMinWaterDepth = Cs2Contract.kMinWaterDepth;

        /// <summary>
        /// Empties the base map's water (it is stored as depth, so its lakes would pour over the new
        /// ground), then sets the sea level, which makes the water system re-evaluate where the sea
        /// reaches on the new terrain and refill it on its next step (the same path as moving the
        /// sea level slider in the editor; ResetToSealevel would use the base map's sea extent).
        /// </summary>
        private void ResetWater(float2 hso, float sea, bool wantBackdropSim = false)
        {
            WaterSimulation sim = s_WaterSim(m_WaterSystem);
            sim.ResetToLevel(hso.y - 10f, m_WaterSystem.WaterTexture, false, false);
            if (wantBackdropSim && !m_WaterSystem.simulateBackdrop)
            {
                m_WaterSystem.simulateBackdrop = true;
            }
            m_WaterSystem.SeaLevel = sea;
            m_WaterSystem.UseActiveCellsCulling = false;
        }

        /// <summary>Records the planned water sources in <paramref name="ecb"/> and returns how many. Changes nothing.</summary>
        private int RecordWaterSources(EntityCommandBuffer ecb, GenResult res)
        {
            // Through a command buffer: EntityManager.CreateEntity's Span overload trips CS7069 in a mod assembly.
            EntityArchetype archetype = EntityManager.CreateArchetype(
                ComponentType.ReadWrite<WaterSourceData>(), ComponentType.ReadWrite<Transform>(),
                ComponentType.ReadWrite<Created>(), ComponentType.ReadWrite<Updated>());
            int count = 0;
            foreach (LakeSource planned in res.m_Lakes)
            {
                // A copy: a moved source below changes only where the entity stands, not the plan (the planned
                // point is still inside the lake's footprint, where the water must reach the level all the same).
                LakeSource lake = planned;
                float ground = SampleHeights(res, lake.m_X, lake.m_Z);
                if (lake.m_Level - ground < kMinSourceDepth)
                {
                    // Too shallow here: the source's water would stand above the lake's level. Rather than dropping
                    // it (a lake whose only source is dropped ends up dry), move it to the deepest spot nearby: the
                    // level stays the planned one and only the position changes, so the lake cannot overfill.
                    if (!FindDeeperSourceSpot(res, lake.m_Level, lake.m_X, lake.m_Z, out float nx, out float nz, out ground))
                    {
                        Mod.Log.Warn($"  water source at ({lake.m_X:F0},{lake.m_Z:F0}) dropped: no ground within 400 m " +
                                     $"is 0.5 m under level {lake.m_Level:F1}.");
                        continue;
                    }
                    Mod.Log.Info($"  water source moved ({lake.m_X:F0},{lake.m_Z:F0}) -> ({nx:F0},{nz:F0}): " +
                                 $"ground {ground:F1}, level {lake.m_Level:F1}.");
                    lake.m_X = nx;
                    lake.m_Z = nz;
                }
                Entity e = ecb.CreateEntity(archetype);
                ecb.SetComponent(e, new WaterSourceData
                {
                    m_ConstantDepth = 0,
                    m_Radius = lake.m_Radius,
                    m_Height = lake.m_Level - ground,
                    m_Multiplier = 1f,
                    m_Polluted = 0f,
                    m_Id = m_WaterSystem.GetNextSourceId(),
                    m_Modifier = 1f,
                });
                ecb.SetComponent(e, new Transform(new float3(lake.m_X, ground, lake.m_Z), quaternion.identity));
                count++;
                if (Mod.Settings?.VerboseLogging == true)
                {
                    Mod.Log.Info($"    source at ({lake.m_X:F0},{lake.m_Z:F0}) ground {ground:F1} level {lake.m_Level:F1} radius {lake.m_Radius:F0}");
                }
            }
            int backdropAdded = 0;
            foreach (LakeSource src in res.m_BackdropSources)
            {
                float ground = res.SampleWorldHeight(src.m_X, src.m_Z);
                float h = src.m_Level - ground;
                if (h < kMinSourceDepth)
                {
                    // On 56 m backdrop cells the riverbed sample can be slightly higher than the fine channel centre;
                    // keep a modest floor above local ground so SourceStepBackdrop reliably feeds the channel.
                    h = Math.Max(1.5f, h);
                }
                Entity e = ecb.CreateEntity(archetype);
                ecb.SetComponent(e, new WaterSourceData
                {
                    m_ConstantDepth = 0,
                    m_Radius = src.m_Radius,
                    m_Height = h,
                    m_Multiplier = 1f,
                    m_Polluted = 0f,
                    m_Id = m_WaterSystem.GetNextSourceId(),
                    m_Modifier = 1f,
                });
                ecb.SetComponent(e, new Transform(new float3(src.m_X, ground, src.m_Z), quaternion.identity));
                count++;
                backdropAdded++;
            }
            if (backdropAdded > 0)
            {
                Mod.Log.Info($"  backdrop river sources added: {backdropAdded}");
            }
            return count;
        }

        /// <summary>
        /// Swaps the base map's water sources for the ones recorded in <paramref name="ecb"/> and returns how many
        /// went. The new ones are created before the old are destroyed, so a failure in between leaves both rather
        /// than none.
        /// </summary>
        private int ReplaceWaterSources(EntityCommandBuffer ecb)
        {
            using (NativeArray<Entity> old = m_WaterSourceQuery.ToEntityArray(Allocator.Temp))
            {
                ecb.Playback(EntityManager);
                EntityManager.DestroyEntity(old);
                return old.Length;
            }
        }

        /// <summary>Best spot for a water source: the deepest wet cell in the same basin (surface within 1.5 m of
        /// <paramref name="level"/>) within 400 m, when at least 0.5 m under the planned level. Staying inside the
        /// planned basin prevents a perched lake source from teleporting across a rim into a lower valley.</summary>
        private bool FindDeeperSourceSpot(GenResult res, float level, float x0, float z0,
            out float bestX, out float bestZ, out float bestGround)
        {
            bestX = x0;
            bestZ = z0;
            bestGround = SampleHeights(res, x0, z0);
            float bestDepth = level - bestGround;
            const float kRange = 400f, kStep = 25f;
            int hn = res.m_HydroResolution;
            float[] surf = res.m_WaterSurface;
            float hydroCell = hn > 0 ? 2f * kHalf / hn : 0f;
            for (float dz = -kRange; dz <= kRange + 0.1f; dz += kStep)
            {
                float cz = Mathf.Clamp(z0 + dz, -kHalf, kHalf);
                int hz = hn > 0 ? Mathf.Clamp((int)((cz + kHalf) / hydroCell), 0, hn - 1) : 0;
                for (float dx = -kRange; dx <= kRange + 0.1f; dx += kStep)
                {
                    float cx = Mathf.Clamp(x0 + dx, -kHalf, kHalf);
                    if (surf != null && hn > 0)
                    {
                        int hx = Mathf.Clamp((int)((cx + kHalf) / hydroCell), 0, hn - 1);
                        float s = surf[hz * hn + hx];
                        if (s <= GenResult.Dry || Math.Abs(s - level) > 1.5f)
                        {
                            continue;
                        }
                    }
                    float g = SampleHeights(res, cx, cz);
                    if (level - g > bestDepth)
                    {
                        bestDepth = level - g;
                        bestX = cx;
                        bestZ = cz;
                        bestGround = g;
                    }
                }
            }
            return bestDepth >= kMinSourceDepth;
        }
        /// <summary>
        /// The planned lakes, river and sea as the water simulation stores them, so the map starts full instead of
        /// filling from its sources over minutes. The texture holds depth above ground per 7 m cell (x depth, yz
        /// velocity, w pollution). Returns null if the game's texture is not as expected. Changes nothing;
        /// <see cref="ApplyWaterPrefill"/> writes it in.
        /// </summary>
        private Texture2D BuildWaterPrefill(GenResult res, out int wet)
        {
            wet = 0;
            RenderTexture target = m_WaterSystem.WaterTexture;
            if (target == null || target.graphicsFormat != GraphicsFormat.R32G32B32A32_SFloat)
            {
                Mod.Log.Warn($"  water prefill skipped: unexpected water texture {target?.graphicsFormat}");
                return null;
            }
            int w = target.width, h = target.height;
            float cell = 2f * kHalf / w;
            int n = res.m_HydroResolution;
            float hydroCell = 2f * kHalf / n;
            var depths = new NativeArray<float4>(w * h, Allocator.Temp);
            try
            {
                for (int z = 0; z < h; z++)
                {
                    float wz = -kHalf + (z + 0.5f) * cell;
                    int hz = Mathf.Clamp((int)((wz + kHalf) / hydroCell), 0, n - 1);
                    for (int x = 0; x < w; x++)
                    {
                        float wx = -kHalf + (x + 0.5f) * cell;
                        float surface = res.m_WaterSurface[hz * n + Mathf.Clamp((int)((wx + kHalf) / hydroCell), 0, n - 1)];
                        if (surface <= GenResult.Dry)
                        {
                            continue;
                        }
                        float depth = surface - SampleHeights(res, wx, wz);
                        if (depth > kMinWaterDepth)
                        {
                            depths[z * w + x] = new float4(depth, 0f, 0f, 0f);
                            wet++;
                        }
                    }
                }
                return CreateWaterPrefillTexture(w, h, depths);
            }
            finally
            {
                depths.Dispose();
            }
        }
        private static Texture2D CreateWaterPrefillTexture(int w, int h, NativeArray<float4> depths)
        {
            var texture = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
            try
            {
                texture.SetPixelData(depths, 0);
                texture.Apply(false, false);
                return texture;
            }
            catch
            {
                UnityEngine.Object.Destroy(texture);
                throw;
            }
        }

        private void ApplyWaterPrefill(Texture2D fill)
        {
            CopyTo(fill, m_WaterSystem.WaterTexture);
        }

        /// <summary>Copies a prefill texture into a game texture; does nothing when there is no prefill.</summary>
        private static void CopyTo(Texture2D fill, Texture target)
        {
            if (fill != null)
            {
                Graphics.CopyTexture(fill, target);
            }
        }

        /// <summary>
        /// The river beyond the map edge for the game's water layer for the world outside the map (56 m cells, same
        /// layout as the main water texture). Setting the sea level fills that with sea only, so an inflowing river
        /// started at the border. The sea is rewritten as the game does it (depth to sea level where ground is lower),
        /// the river on top. Returns null if the game's texture is not as expected. Changes nothing;
        /// <see cref="ApplyBackdropPrefill"/> writes it in.
        /// </summary>
        private Texture2D BuildBackdropPrefill(GenResult res, float sea, out int river)
        {
            river = 0;
            RenderTexture target = m_WaterSystem.WaterBackdropTexture;
            if (res.m_BackdropWater == null || target == null || target.graphicsFormat != GraphicsFormat.R32G32B32A32_SFloat ||
                target.width != res.m_BackdropWaterResolution || target.height != res.m_BackdropWaterResolution)
            {
                Mod.Log.Warn($"  outside water skipped: texture {target?.width}x{target?.height} {target?.graphicsFormat}");
                return null;
            }
            int n = target.width;
            int wres = res.m_WorldResolution;
            int f = Math.Max(1, wres / n);
            var depths = new NativeArray<float4>(n * n, Allocator.Temp);
            try
            {
                for (int z = 0; z < n; z++)
                {
                    for (int x = 0; x < n; x++)
                    {
                        // Ground: the mean of the world-map pixels in this cell (and min for narrow diagonal river cells).
                        float sum = 0f, minG = float.MaxValue;
                        for (int dz = 0; dz < f; dz++)
                        {
                            int row = (Math.Min(z * f + dz, wres - 1)) * wres;
                            for (int dx = 0; dx < f; dx++)
                            {
                                float gv = res.m_WorldHeights[row + Math.Min(x * f + dx, wres - 1)];
                                sum += gv;
                                if (gv < minG) minG = gv;
                            }
                        }
                        float ground = sum / (f * f);
                        int i = z * n + x;
                        float depth = sea - ground;
                        float surface = res.m_BackdropWater[i];
                        if (surface > GenResult.Dry)
                        {
                            float riverGround = Math.Min(ground, minG + 1.0f);
                            if (surface - riverGround > Math.Max(depth, kMinWaterDepth))
                            {
                                depth = surface - riverGround;
                                river++;
                            }
                        }
                        if (depth > kMinWaterDepth)
                        {
                            depths[i] = new float4(depth, 0f, 0f, 0f);
                        }
                    }
                }
                return CreateWaterPrefillTexture(n, n, depths);
            }
            finally
            {
                depths.Dispose();
            }
        }

        private void ApplyBackdropPrefill(Texture2D fill)
        {
            CopyTo(fill, m_WaterSystem.WaterBackdropTexture);
            if (m_WaterSystem.WaterBackdropRenderTexture != null)
            {
                CopyTo(fill, m_WaterSystem.WaterBackdropRenderTexture);
            }
        }
    }
}
