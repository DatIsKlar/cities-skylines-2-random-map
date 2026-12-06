using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Serialization;
using Game.Simulation;
using Game.Tools;
using Game.UI;
using HarmonyLib;
using RandomMap.Generation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Edge = Game.Net.Edge;
using Transform = Game.Objects.Transform;
using WaterSourceData = Game.Simulation.WaterSourceData;

namespace RandomMap.Systems
{
    /// <summary>
    /// Runs at the end of the Deserialize phase of a new-game load. If the map is the random entry, it reads the base
    /// map's roads, tracks, ship lanes, starting tiles and resource totals, generates the new terrain around them, and
    /// replaces the heightmaps, water, resources and painted ground textures. Trees are thinned or replanted; whatever
    /// stays on the ground (trees, power lines) is re-seated by the game's GroundHeightSystem.
    /// </summary>
    public partial class RandomMapLoadSystem : GameSystemBase
    {
        private LoadGameSystem m_LoadGameSystem;
        private MapMetadataSystem m_MapMetadataSystem;
        private TerrainSystem m_TerrainSystem;
        private WaterSystem m_WaterSystem;
        private MapTileSystem m_MapTileSystem;
        private NaturalResourceSystem m_NaturalResourceSystem;
        private GroundWaterSystem m_GroundWaterSystem;
        private TerrainMaterialSystem m_TerrainMaterialSystem;
        private PrefabSystem m_PrefabSystem;

        private EntityQuery m_EdgeQuery;
        private EntityQuery m_TreeQuery;
        private EntityQuery m_NatureQuery;
        private EntityQuery m_WaterSourceQuery;
        private EntityQuery m_BuildingQuery;
        private EntityQuery m_MapFeatureQuery;

        private const float kHalf = GenRequest.kPlayableHalf;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_LoadGameSystem = World.GetOrCreateSystemManaged<LoadGameSystem>();
            m_MapMetadataSystem = World.GetOrCreateSystemManaged<MapMetadataSystem>();
            m_TerrainSystem = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_WaterSystem = World.GetOrCreateSystemManaged<WaterSystem>();
            m_MapTileSystem = World.GetOrCreateSystemManaged<MapTileSystem>();
            m_NaturalResourceSystem = World.GetOrCreateSystemManaged<NaturalResourceSystem>();
            m_GroundWaterSystem = World.GetOrCreateSystemManaged<GroundWaterSystem>();
            m_TerrainMaterialSystem = World.GetOrCreateSystemManaged<TerrainMaterialSystem>();
            m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();

            m_EdgeQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_TreeQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Objects.Tree>(), ComponentType.ReadOnly<Transform>() },
                None = new[] { ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            // Loose static objects other than trees: rocks, cliffs, bushes, decals (Brushable, thinned to the new
            // terrain) and placed props such as monuments (removed).
            m_NatureQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Objects.Static>(), ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[]
                {
                    ComponentType.ReadOnly<Game.Objects.Tree>(), ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Buildings.Building>(),
                    ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), ComponentType.ReadOnly<Game.Objects.Marker>(),
                },
            });
            // The base map's own buildings (landmarks, monuments), not its outside connections.
            m_BuildingQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Buildings.Building>(), ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[]
                {
                    ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<Game.Objects.OutsideConnection>(),
                },
            });
            m_WaterSourceQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<WaterSourceData>() },
                None = new[] { ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Temp>() },
            });
            m_MapFeatureQuery = GetEntityQuery(ComponentType.ReadOnly<MapFeatureElement>());
        }

        protected override void OnUpdate()
        {
            PendingMap pending = RandomMapState.Pending;
            if (pending == null)
            {
                return;
            }
            Context context = m_LoadGameSystem.context;
            if (context.purpose != Purpose.NewGame)
            {
                return;
            }
            RandomMapState.Pending = null;
            if (m_MapMetadataSystem.mapName != pending.m_DisplayName)
            {
                Mod.Log.Warn($"Expected map '{pending.m_DisplayName}' but '{m_MapMetadataSystem.mapName}' is loading; leaving it unchanged.");
                return;
            }
            try
            {
                Apply(pending);
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "Making the random map failed part-way; the city may show parts of the base map.");
            }
        }

        private void Apply(PendingMap pending)
        {
            var sw = Stopwatch.StartNew();
            RandomMapSetting settings = Mod.Settings;
            // A camera position left from an earlier map must not be applied to this one.
            RandomMapCleanupSystem.s_CameraPivot = null;
            RandomMapCleanupSystem.s_Climate = Entity.Null;
            RandomMapCleanupSystem.s_GroundSet = Entity.Null;
            s_ExpectClimate = null;
            s_ExpectGround = null;
            Mod.Log.Info($"Building random map: style {pending.m_Style}, seed {pending.m_Seed}, base map '{pending.m_TemplateName}'.");

            // ---- survey the base map
            float2 hso = m_TerrainSystem.heightScaleOffset;
            if (m_WaterSystem.UseLegacyWaterSources)
            {
                m_WaterSystem.UseLegacyWaterSources = false;
                Mod.Log.Info($"  base map used legacy water sources; upgraded (sea level now {m_WaterSystem.SeaLevel:F1}).");
            }

            var req = new GenRequest
            {
                m_Seed = pending.m_Seed,
                m_Style = pending.m_Style,
                m_Sea = pending.m_Sea,
                m_Land = pending.m_Land,
                m_River = pending.m_River,
                m_Lakes = pending.m_Lakes,
                m_Region = pending.m_Region,
                m_Streams = GenRequest.StreamDensity(pending.m_Streams),
                m_MinHeight = hso.y,
                m_MaxHeight = hso.y + hso.x,
                m_Hilliness = settings?.Hilliness ?? 1f,
                m_WaterAmount = settings?.WaterAmount ?? 1f,
                // Stage 2 plants its own forests: about as many trees as the base map had, scaled by the slider.
                m_TreeTarget = (int)(Mathf.Clamp(m_TreeQuery.CalculateEntityCount(), 80000, 250000) * (settings?.ForestAmount ?? 1f)),
                m_BackdropWaterResolution = m_WaterSystem.WaterBackdropTexture != null ? m_WaterSystem.WaterBackdropTexture.width : 0,
            };
            var elevated = new HashSet<Entity>();
            CollectConstraints(req, elevated, out int roadEdges, out int trackEdges, out int shipEdges, out float lowestGround);
            CollectStartTiles(req);
            bool own = RandomMapState.OwnConnections;
            if (own)
            {
                // Stage 2: the base map's nets are replaced, so the terrain is not fitted to them, and the starting
                // tiles are chosen on the new terrain.
                req.m_Constraints.Clear();
                req.m_OwnConnections = true;
                req.m_ChooseStart = true;
                req.m_StartTileCount = Math.Max(1, req.m_StartAreas.Count);
            }

            float sea = m_WaterSystem.SeaLevel;
            bool hadSea = sea > hso.y + 1f;
            if (!hadSea)
            {
                sea = lowestGround < float.MaxValue && !own ? Math.Max(hso.y + 5f, lowestGround - 12f) : hso.y + 40f;
            }
            req.m_SeaLevel = sea;
            Mod.Log.Info($"  base map: height scale {hso.x:F0} offset {hso.y:F0}, sea level {m_WaterSystem.SeaLevel:F1}" +
                         (hadSea ? "" : $" (no sea; using {sea:F1})") +
                         $", {roadEdges} road / {trackEdges} track / {shipEdges} ship-lane edges -> {req.m_Constraints.Count} segments, " +
                         $"{req.m_StartAreas.Count} starting tiles");

            ReadResourceTotals(out double tFert, out double tOre, out double tOil, out double tGround);
            float amountSetting = settings?.ResourceAmount ?? 1f;
            req.m_OreCells = (float)(ResourceTarget(tOre, amountSetting) / 10000.0);
            req.m_OilCells = (float)(ResourceTarget(tOil, amountSetting) / 10000.0);
            req.m_FertileCells = (float)(ResourceTarget(tFert, amountSetting) / 10000.0);
            req.m_GroundWaterCells = (float)(ResourceTarget(tGround, amountSetting) / 10000.0);
            Mod.Log.Info($"  base map resources (raw): fertile {tFert:E2}, ore {tOre:E2}, oil {tOil:E2}, groundwater {tGround:E2}");
            DumpRequest(req, pending);

            // ---- generate
            GenResult res = TerrainGenerator.Generate(req);
            foreach (string line in res.m_Log)
            {
                Mod.Log.Info("  gen: " + line);
            }
            Mod.Log.Info($"  generated in {sw.ElapsedMilliseconds} ms");

            // ---- terrain (tree species heights are read first, from the base map's own ground)
#if DEV_BUILD
            DumpCatalog();
#endif
            SurveyTreeHeights();
            ApplyHeightmaps(res, hso);
            Mod.Log.Info($"  heightmaps applied at {sw.ElapsedMilliseconds} ms");

            // ---- water
            int removed = m_WaterSourceQuery.CalculateEntityCount();
            EntityManager.DestroyEntity(m_WaterSourceQuery);
            ResetWater(hso, sea);
            int added = CreateWaterSources(res);
            int prefilled = PrefillWater(res);
            int outside = PrefillBackdrop(res, sea);
            // Not done: stretching the water system's "new map" mode (m_NewMap 5 -> 720) to pre-fill flowing rivers
            // left even lakes empty at load. Rivers fill in 40-60 s of play.
            Mod.Log.Info($"  water: removed {removed} base-map sources, added {added} lake/river sources, sea level {sea:F1}, " +
                         $"{prefilled} water cells filled at load, {outside} river cells outside the map " +
                         $"(outside water {(m_WaterSystem.simulateBackdrop ? "simulated" : "static")})");

            // ---- resources
            WriteResources(res, settings?.ResourceAmount ?? 1f, tFert, tOre, tOil, tGround);

            // ---- climate (a region brings its own), trees, bushes, rocks
            if (res.m_Biome != null)
            {
                ApplyClimate(res.m_Biome);
                ApplyGroundSet(res.m_Biome);
                s_ExpectClimate = res.m_Biome.m_Climate;
                s_ExpectGround = res.m_Biome.m_Ground;
            }
            if (!PlantForests(res))
            {
                ThinTrees(res, settings?.ForestAmount ?? 1f, sea);
            }
            ThinNatureObjects(res, settings?.ForestAmount ?? 1f, sea);
            RemoveBaseMapBuildings();

            // ---- ground textures, dependants
            ClearPaintedTextures();
            m_TerrainSystem.OnAreaChanged(new Bounds2(new float2(-kHalf - 100f), new float2(kHalf + 100f)));
            EntityManager.AddComponent<Updated>(m_MapFeatureQuery);
            if (own)
            {
                MoveStartingTiles(res);
                BuildPlannedConnections(res);
            }
#if DEV_BUILD
            else if (RandomMapState.ExperimentRebuildConnections)
            {
                RebuildBaseConnectionsExperiment();
            }
#endif
            else
            {
                MarkElevatedNets(elevated);
            }

#if DEV_BUILD
            // What the self-test checks in the running city.
            RecordCheckPoints(req, res, sea);
            RandomMapState.LastRiverInflow = res.m_RiverInflow;
            RandomMapState.LastRiverLake = res.m_RiverLakeCheck;
            RandomMapState.LastCreek = res.m_CreekProbes.Count > 0
                ? new[] { res.m_CreekProbes[0][0], res.m_CreekProbes[0][1], req.m_SeaLevel + res.m_CreekProbes[0][2] }
                : null;
            RandomMapState.LastWaterPlan.Clear();
            foreach (LakeSource l in res.m_Lakes)
            {
                RandomMapState.LastWaterPlan.Add(new[] { 0f, l.m_X, l.m_Z, l.m_Level });
            }
            if (res.m_RiverLineX != null)
            {
                float along = 0f, next = 0f;
                for (int i = 0; i < res.m_RiverLineX.Length; i++)
                {
                    if (i > 0)
                    {
                        float dx = res.m_RiverLineX[i] - res.m_RiverLineX[i - 1], dz = res.m_RiverLineZ[i] - res.m_RiverLineZ[i - 1];
                        along += (float)Math.Sqrt(dx * dx + dz * dz);
                    }
                    if (along >= next && Math.Abs(res.m_RiverLineX[i]) < kHalf && Math.Abs(res.m_RiverLineZ[i]) < kHalf)
                    {
                        RandomMapState.LastWaterPlan.Add(new[] { 1f, res.m_RiverLineX[i], res.m_RiverLineZ[i], sea + res.m_RiverLineSurface[i] });
                        next = along + 500f;
                    }
                }
            }
            RandomMapState.LastRailCrossing = res.m_RailCrossing;
            RandomMapState.LastStartCentre = own ? res.m_StartCentre : null;
#endif
            RandomMapCleanupSystem.s_SplatFrames = 0;

            string record = string.Format(CultureInfo.InvariantCulture, "{0}{4}, seed {1}, base map {2} ({3:yyyy-MM-dd HH:mm})",
                res.m_Style == MapStyle.Surprise || res.m_Style == MapStyle.Custom ? $"{RandomMapMenu.StyleName(res.m_Style)} ({res.m_Recipe})" : RandomMapMenu.StyleName(res.m_Style),
                pending.m_Seed, pending.m_TemplateName, DateTime.Now, res.m_Biome != null ? $", region {res.m_Biome.m_Name}" : "");
            if (settings != null)
            {
                settings.LastMapRecord = record;
                settings.LastSeed = pending.m_Seed;
                settings.ApplyAndSave();
            }
            Mod.Log.Info($"Random map ready in {sw.ElapsedMilliseconds} ms: {record}. Land {res.m_LandFraction:P0}, starting area dry {res.m_StartAreaLandFraction:P0}.");
        }

        // ------------------------------------------------------------------ survey

        private void CollectConstraints(GenRequest req, HashSet<Entity> elevated, out int roads, out int tracks, out int ships, out float lowestGround)
        {
            roads = tracks = ships = 0;
            lowestGround = float.MaxValue;
            using (NativeArray<Entity> edges = m_EdgeQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in edges)
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                    bool road = EntityManager.HasComponent<RoadData>(prefab);
                    bool track = EntityManager.HasComponent<TrackData>(prefab);
                    bool waterway = EntityManager.HasComponent<WaterwayData>(prefab);
                    if (!road && !track && !waterway)
                    {
                        continue;
                    }
                    float halfWidth = 6f;
                    bool onWater = waterway;
                    if (EntityManager.HasComponent<NetGeometryData>(prefab))
                    {
                        NetGeometryData geo = EntityManager.GetComponentData<NetGeometryData>(prefab);
                        if ((geo.m_Flags & Game.Net.GeometryFlags.Marker) != 0)
                        {
                            continue;
                        }
                        halfWidth = Math.Max(2f, geo.m_DefaultWidth * 0.5f);
                        onWater |= (geo.m_Flags & Game.Net.GeometryFlags.OnWater) != 0;
                    }
                    if (onWater) ships++;
                    else if (road) roads++;
                    else tracks++;

                    Curve curve = EntityManager.GetComponentData<Curve>(e);
                    Edge edge = EntityManager.GetComponentData<Edge>(e);
                    float eStart = ElevationOf(edge.m_Start);
                    float eEnd = ElevationOf(edge.m_End);
                    float eMid = ElevationOf(e);
                    int steps = Math.Max(1, (int)Math.Ceiling(curve.m_Length / 40f));
                    bool raised = false;
                    for (int s = 0; s < steps; s++)
                    {
                        float t0 = s / (float)steps;
                        float t1 = (s + 1) / (float)steps;
                        float3 p0 = MathUtils.Position(curve.m_Bezier, t0);
                        float3 p1 = MathUtils.Position(curve.m_Bezier, t1);
                        if (Outside(p0) && Outside(p1))
                        {
                            continue;
                        }
                        float e0 = Elev(t0, eStart, eMid, eEnd);
                        float e1 = Elev(t1, eStart, eMid, eEnd);
                        float em = 0.5f * (e0 + e1);
                        ConstraintKind kind = onWater ? ConstraintKind.Water
                            : em > 1.5f ? ConstraintKind.Elevated
                            : em < -1.5f ? ConstraintKind.Tunnel
                            : ConstraintKind.Ground;
                        float y0 = p0.y, y1 = p1.y;
                        if (kind == ConstraintKind.Ground)
                        {
                            // The ground the net was built on.
                            y0 -= e0;
                            y1 -= e1;
                            lowestGround = Math.Min(lowestGround, Math.Min(y0, y1));
                        }
                        else if (kind != ConstraintKind.Water)
                        {
                            raised = true;
                        }
                        req.m_Constraints.Add(new Constraint
                        {
                            m_Kind = kind,
                            m_X0 = p0.x, m_Z0 = p0.z, m_Y0 = y0,
                            m_X1 = p1.x, m_Z1 = p1.z, m_Y1 = y1,
                            m_HalfWidth = halfWidth,
                        });
                    }
                    if (raised)
                    {
                        elevated.Add(e);
                        elevated.Add(edge.m_Start);
                        elevated.Add(edge.m_End);
                    }
                }
            }
        }

        private static bool Outside(float3 p) => Math.Abs(p.x) > kHalf || Math.Abs(p.z) > kHalf;

        private static float Elev(float t, float start, float mid, float end)
            => t < 0.5f ? math.lerp(start, mid, t * 2f) : math.lerp(mid, end, t * 2f - 1f);

        private float ElevationOf(Entity e)
        {
            if (EntityManager.HasComponent<Game.Net.Elevation>(e))
            {
                float2 v = EntityManager.GetComponentData<Game.Net.Elevation>(e).m_Elevation;
                return 0.5f * (v.x + v.y);
            }
            return 0f;
        }

        private void CollectStartTiles(GenRequest req)
        {
            NativeList<Entity> tiles = m_MapTileSystem.GetStartTiles();
            for (int i = 0; i < tiles.Length; i++)
            {
                Entity tile = tiles[i];
                if (tile == Entity.Null || !EntityManager.HasBuffer<Game.Areas.Node>(tile))
                {
                    continue;
                }
                DynamicBuffer<Game.Areas.Node> nodes = EntityManager.GetBuffer<Game.Areas.Node>(tile, isReadOnly: true);
                var poly = new float[nodes.Length * 2];
                for (int n = 0; n < nodes.Length; n++)
                {
                    poly[2 * n] = nodes[n].m_Position.x;
                    poly[2 * n + 1] = nodes[n].m_Position.z;
                }
                if (poly.Length >= 6)
                {
                    req.m_StartAreas.Add(poly);
                }
            }
        }

        private void ReadResourceTotals(out double fert, out double ore, out double oil, out double ground)
        {
            fert = ore = oil = ground = 0;
            NativeArray<NaturalResourceCell> map = m_NaturalResourceSystem.GetMap(readOnly: true, out JobHandle deps);
            deps.Complete();
            for (int i = 0; i < map.Length; i++)
            {
                fert += map[i].m_Fertility.m_Base;
                ore += map[i].m_Ore.m_Base;
                oil += map[i].m_Oil.m_Base;
            }
            NativeArray<GroundWater> gw = m_GroundWaterSystem.GetMap(readOnly: true, out JobHandle deps2);
            deps2.Complete();
            for (int i = 0; i < gw.Length; i++)
            {
                ground += gw[i].m_Max;
            }
        }

        // ------------------------------------------------------------------ apply

        private void ApplyHeightmaps(GenResult res, float2 hso)
        {
            if (res.m_WorldHeights != null)
            {
                // Game mode keeps this texture as the world map, so it is not destroyed here.
                Texture2D world = MakeHeightTexture(res.m_WorldHeights, res.m_WorldResolution, hso, "RandomMapWorld", keepReadable: false);
                m_TerrainSystem.ReplaceWorldHeightmap(world);
            }
            Texture2D playable = MakeHeightTexture(res.m_Heights, res.m_Resolution, hso, "RandomMapHeights", keepReadable: true);
            m_TerrainSystem.ReplaceHeightmap(playable);
            UnityEngine.Object.Destroy(playable);
        }

        private static Texture2D MakeHeightTexture(float[] heights, int res, float2 hso, string name, bool keepReadable)
        {
            var raw = new ushort[res * res];
            float k = 65535f / hso.x;
            float offset = hso.y;
            Parallel.For(0, res, z =>
            {
                int row = z * res;
                for (int x = 0; x < res; x++)
                {
                    float v = (heights[row + x] - offset) * k;
                    raw[row + x] = (ushort)(v < 0f ? 0f : (v > 65535f ? 65535f : v + 0.5f));
                }
            });
            var tex = new Texture2D(res, res, GraphicsFormat.R16_UNorm, TextureCreationFlags.DontInitializePixels | TextureCreationFlags.DontUploadUponCreate)
            {
                name = name,
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
            };
            NativeArray<ushort> pixels = tex.GetRawTextureData<ushort>();
            for (int i = 0; i < raw.Length; i++)
            {
                pixels[i] = raw[i];
            }
            tex.Apply(updateMipmaps: false, makeNoLongerReadable: !keepReadable);
            return tex;
        }

        private static readonly AccessTools.FieldRef<WaterSystem, WaterSimulation> s_WaterSim =
            AccessTools.FieldRefAccess<WaterSystem, WaterSimulation>("m_waterSim");

        /// <summary>
        /// Empties the base map's water (it is stored as depth, so its lakes would pour over the new
        /// ground), then sets the sea level, which makes the water system re-evaluate where the sea
        /// reaches on the new terrain and refill it on its next step (the same path as moving the
        /// sea level slider in the editor; ResetToSealevel would use the base map's sea extent).
        /// </summary>
        private void ResetWater(float2 hso, float sea)
        {
            WaterSimulation sim = s_WaterSim(m_WaterSystem);
            sim.ResetToLevel(hso.y - 10f, m_WaterSystem.WaterTexture, false, false);
            m_WaterSystem.SeaLevel = sea;
            m_WaterSystem.UseActiveCellsCulling = false;
        }

        private int CreateWaterSources(GenResult res)
        {
            // Through a command buffer: EntityManager.CreateEntity's Span overload trips CS7069 in a mod assembly.
            EntityArchetype archetype = EntityManager.CreateArchetype(
                ComponentType.ReadWrite<WaterSourceData>(), ComponentType.ReadWrite<Transform>(),
                ComponentType.ReadWrite<Created>(), ComponentType.ReadWrite<Updated>());
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            int count = 0;
            foreach (LakeSource lake in res.m_Lakes)
            {
                float ground = SampleHeights(res, lake.m_X, lake.m_Z);
                if (lake.m_Level - ground < 0.5f)
                {
                    // Too shallow here: the source's water would stand above the lake's level.
                    continue;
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
            ecb.Playback(EntityManager);
            ecb.Dispose();
            return count;
        }

        private void WriteResources(GenResult res, float amount, double tFert, double tOre, double tOil, double tGround)
        {
            ushort[] fert = Calibrate(res.m_Fertility, ResourceTarget(tFert, amount) * res.m_FertilityScale);
            ushort[] ore = Calibrate(res.m_Ore, ResourceTarget(tOre, amount));
            ushort[] oil = Calibrate(res.m_Oil, ResourceTarget(tOil, amount));
            ushort[] ground = Calibrate(res.m_GroundWater, ResourceTarget(tGround, amount) * res.m_GroundWaterScale);

            NativeArray<NaturalResourceCell> map = m_NaturalResourceSystem.GetMap(readOnly: false, out JobHandle deps);
            deps.Complete();
            if (map.Length == fert.Length)
            {
                for (int i = 0; i < map.Length; i++)
                {
                    NaturalResourceCell cell = map[i];
                    cell.m_Fertility = new NaturalResourceAmount { m_Base = fert[i] };
                    cell.m_Ore = new NaturalResourceAmount { m_Base = ore[i] };
                    cell.m_Oil = new NaturalResourceAmount { m_Base = oil[i] };
                    // Fish is recomputed from the water by NaturalResourceSystem.
                    cell.m_Fish = default;
                    map[i] = cell;
                }
            }
            else
            {
                Mod.Log.Warn($"  natural resource map is {map.Length} cells, expected {fert.Length}; left unchanged.");
            }

            NativeArray<GroundWater> gw = m_GroundWaterSystem.GetMap(readOnly: false, out JobHandle deps2);
            deps2.Complete();
            if (gw.Length == ground.Length)
            {
                for (int i = 0; i < gw.Length; i++)
                {
                    short v = (short)Math.Min(ground[i], (ushort)10000);
                    gw[i] = new GroundWater { m_Amount = v, m_Max = v, m_Polluted = 0 };
                }
            }
            else
            {
                Mod.Log.Warn($"  groundwater map is {gw.Length} cells, expected {ground.Length}; left unchanged.");
            }
            Mod.Log.Info($"  resources written (x{amount:F1}): fertile {Sum(fert):E2}, ore {Sum(ore):E2}, oil {Sum(oil):E2}, groundwater {Sum(ground):E2}");
        }

        /// <summary>
        /// Total cell value a resource gets: the base map's total x the slider. A base map with (almost) none of a
        /// resource still gets half the typical vanilla amount (12 % of the map at full strength).
        /// </summary>
        private static double ResourceTarget(double baseTotal, float amount)
        {
            const double kTypical = 0.12 * 256 * 256 * 10000;
            return Math.Max(baseTotal, kTypical * 0.5) * amount;
        }

        /// <summary>Scales a 0..1 field to cell values (max 10000) whose sum hits the target.</summary>
        private static ushort[] Calibrate(float[] field, double target)
        {
            double lo = 0, hi = 1e7;
            for (int iter = 0; iter < 40; iter++)
            {
                double k = 0.5 * (lo + hi);
                double total = 0;
                foreach (float v in field)
                {
                    total += Math.Min(10000.0, v * k);
                }
                if (total < target) lo = k; else hi = k;
            }
            var result = new ushort[field.Length];
            for (int i = 0; i < field.Length; i++)
            {
                result[i] = (ushort)Math.Min(10000.0, field[i] * lo);
            }
            return result;
        }

        private static double Sum(ushort[] values)
        {
            double s = 0;
            foreach (ushort v in values) s += v;
            return s;
        }

#if DEV_BUILD
        private static bool s_CatalogDumped;

        /// <summary>Dev: logs every plant prefab (tree or not, size, count on this map) and every climate, once a session.</summary>
        private void DumpCatalog()
        {
            if (s_CatalogDumped)
            {
                return;
            }
            s_CatalogDumped = true;
            var onMap = new Dictionary<Entity, int>();
            using (NativeArray<PrefabRef> prefabs = m_TreeQuery.ToComponentDataArray<PrefabRef>(Allocator.Temp))
            {
                foreach (PrefabRef p in prefabs)
                {
                    onMap.TryGetValue(p.m_Prefab, out int n);
                    onMap[p.m_Prefab] = n + 1;
                }
            }
            var sb = new StringBuilder("  catalog: plants (name, tree, wood, size, on this map)\n");
            using (EntityQuery q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<PlantData>(), ComponentType.ReadOnly<PrefabData>()))
            using (NativeArray<Entity> all = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in all)
                {
                    bool tree = EntityManager.HasComponent<TreeData>(e);
                    float wood = tree ? EntityManager.GetComponentData<TreeData>(e).m_WoodAmount : 0f;
                    float3 size = EntityManager.HasComponent<ObjectGeometryData>(e) ? EntityManager.GetComponentData<ObjectGeometryData>(e).m_Size : default;
                    onMap.TryGetValue(e, out int n);
                    sb.Append(string.Format(CultureInfo.InvariantCulture, "    plant\t{0}\t{1}\t{2:F0}\t{3:F1}x{4:F1}x{5:F1}\t{6}\n",
                        m_PrefabSystem.GetPrefabName(e), tree ? "tree" : "-", wood, size.x, size.y, size.z, n));
                }
            }
            var climateSystem = World.GetOrCreateSystemManaged<ClimateSystem>();
            sb.Append("  catalog: climates (current: ")
              .Append(climateSystem.currentClimate != Entity.Null ? m_PrefabSystem.GetPrefabName(climateSystem.currentClimate) : "none").Append(")\n");
            using (EntityQuery q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.Climate.ClimateData>(), ComponentType.ReadOnly<PrefabData>()))
            using (NativeArray<Entity> all = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in all)
                {
                    var c = m_PrefabSystem.GetPrefab<Game.Prefabs.Climate.ClimatePrefab>(e);
                    sb.Append(string.Format(CultureInfo.InvariantCulture, "    climate\t{0}\tlat {1:F1}\tfreeze {2:F1}\ttemp", c.name, c.m_Latitude, c.m_FreezingTemperature));
                    for (int m = 0; m < 12; m++)
                    {
                        sb.Append(string.Format(CultureInfo.InvariantCulture, " {0:F0}", c.m_Temperature != null ? c.m_Temperature.Evaluate(m / 12f) : float.NaN));
                    }
                    sb.Append("\tprecip");
                    for (int m = 0; m < 12; m++)
                    {
                        sb.Append(string.Format(CultureInfo.InvariantCulture, " {0:F2}", c.m_Precipitation != null ? c.m_Precipitation.Evaluate(m / 12f) : float.NaN));
                    }
                    sb.Append("\tseasons");
                    foreach (var s in c.m_Seasons)
                    {
                        sb.Append(string.Format(CultureInfo.InvariantCulture, " {0}@{1:F2}({2:F0}/{3:F0})", s.m_Prefab != null ? s.m_Prefab.name : "?", s.m_StartTime, s.m_TempNightDay.x, s.m_TempNightDay.y));
                    }
                    sb.Append('\n');
                }
            }
            // Terrain texture sets (grass/dirt/rock and four extra layers) a map can use.
            Entity curSet = m_TerrainMaterialSystem.currentTerrainRenderSettings;
            sb.Append("  catalog: terrain texture sets (current: ")
              .Append(curSet != Entity.Null ? m_PrefabSystem.GetPrefabName(curSet) : "none").Append(")\n");
            var allPrefabs = Traverse.Create(m_PrefabSystem).Field("m_Prefabs").GetValue<List<PrefabBase>>();
            foreach (PrefabBase pb in allPrefabs ?? new List<PrefabBase>())
            {
                if (pb is Game.Prefabs.Terrain.TerrainRenderSettingsPrefab t)
                {
                    sb.Append(string.Format(CultureInfo.InvariantCulture, "    terrainset\t{0}\tclimate {1}\tlegacy {2}\tgrass {3}\tdirt {4}\trock {5}\textra {6} | {7} | {8} | {9}\tsplat x{10:F2}^{11:F2}\n",
                        t.name, t.m_SpawnableCategories.m_Climate, t.m_UseLegacyTextureFormat, t.m_GrassDiffuse, t.m_DirtDiffuse, t.m_RockDiffuse,
                        t.m_Extra1Diffuse, t.m_Extra2Diffuse, t.m_Extra3Diffuse, t.m_Extra4Diffuse, t.m_SplatMultiplier, t.m_SplatPower));
                }
            }
            Mod.Log.Info(sb.ToString());
        }
#endif

        /// <summary>Per species: base-map tree count and where it grows, as a height rank among all base trees (0 low
        /// .. 1 high).</summary>
        private readonly Dictionary<Entity, (int count, float rank, float spread)> m_SpeciesHeights = new Dictionary<Entity, (int, float, float)>();

        private void SurveyTreeHeights()
        {
            m_SpeciesHeights.Clear();
            using (NativeArray<PrefabRef> prefabs = m_TreeQuery.ToComponentDataArray<PrefabRef>(Allocator.Temp))
            using (NativeArray<Transform> transforms = m_TreeQuery.ToComponentDataArray<Transform>(Allocator.Temp))
            {
                int n = prefabs.Length;
                if (n == 0)
                {
                    return;
                }
                var order = new int[n];
                var ys = new float[n];
                for (int i = 0; i < n; i++)
                {
                    order[i] = i;
                    ys[i] = transforms[i].m_Position.y;
                }
                Array.Sort(ys, order);
                var sum = new Dictionary<Entity, (int c, double s, double s2)>();
                for (int r = 0; r < n; r++)
                {
                    Entity p = prefabs[order[r]].m_Prefab;
                    double q = (r + 0.5) / n;
                    sum.TryGetValue(p, out var t);
                    sum[p] = (t.c + 1, t.s + q, t.s2 + q * q);
                }
                foreach (var kv in sum)
                {
                    double mean = kv.Value.s / kv.Value.c;
                    double var = Math.Max(0.0, kv.Value.s2 / kv.Value.c - mean * mean);
                    m_SpeciesHeights[kv.Key] = (kv.Value.c, (float)mean, (float)Math.Sqrt(var));
                }
            }
        }

        /// <summary>
        /// Stage 2: removes the base map's trees and plants the generator's forest points. Species come from the base
        /// map's own mix (so they suit its climate), laid out along the generator's clustered species value so a wood is
        /// mostly one kind, with a fifth picked at random. Built with permanent build orders (no cost). Returns false,
        /// leaving the trees alone, if no tree species can be found.
        /// </summary>
        private bool PlantForests(GenResult res)
        {
            if (res.m_Biome != null && res.m_TreeKind.Count == res.m_TreeX.Count)
            {
                return PlantBiomeForests(res);
            }
            var mix = new Dictionary<Entity, int>();
            using (NativeArray<PrefabRef> prefabs = m_TreeQuery.ToComponentDataArray<PrefabRef>(Allocator.Temp))
            {
                foreach (PrefabRef p in prefabs)
                {
                    mix.TryGetValue(p.m_Prefab, out int n);
                    mix[p.m_Prefab] = n + 1;
                }
            }
            if (mix.Count == 0)
            {
                using (EntityQuery q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<TreeData>(), ComponentType.ReadOnly<PrefabData>()))
                using (NativeArray<Entity> all = q.ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity e in all)
                    {
                        mix[e] = 1;
                    }
                }
            }
            if (mix.Count == 0)
            {
                Mod.Log.Warn("  no tree species found; thinning the base map's trees instead of planting.");
                return false;
            }
            var species = new List<Entity>(mix.Keys);
            species.Sort((a, b) => mix[b].CompareTo(mix[a]));
            var cumulative = new float[species.Count];
            float total = 0f;
            for (int i = 0; i < species.Count; i++)
            {
                total += mix[species[i]];
                cumulative[i] = total;
            }

            int removed = m_TreeQuery.CalculateEntityCount();
            using (NativeArray<Entity> old = m_TreeQuery.ToEntityArray(Allocator.Temp))
            {
                EntityManager.AddComponent<Deleted>(old);
            }

            // Each new tree's height rank among the new trees, so species keep the base map's low-to-high order (palms
            // by the shore, pines up high) whatever the absolute heights.
            int count = res.m_TreeX.Count;
            var heights = new float[count];
            var byHeight = new int[count];
            for (int i = 0; i < count; i++)
            {
                heights[i] = SampleHeights(res, res.m_TreeX[i], res.m_TreeZ[i]);
                byHeight[i] = i;
            }
            var sortedHeights = (float[])heights.Clone();
            Array.Sort(sortedHeights, byHeight);
            var rankOf = new float[count];
            for (int r = 0; r < count; r++)
            {
                rankOf[byHeight[r]] = (r + 0.5f) / count;
            }
            var weights = new float[species.Count];

            var ecb = new EntityCommandBuffer(Allocator.Temp);
            var rng = new Rng(res.m_TreeX.Count ^ 0x11E5);
            for (int i = 0; i < count; i++)
            {
                float pick = rng.NextFloat() < 0.2f ? rng.NextFloat() : res.m_TreeSpecies[i];
                int k;
                if (m_SpeciesHeights.Count > 0)
                {
                    float wsum = 0f;
                    for (int j = 0; j < species.Count; j++)
                    {
                        float w = 0f;
                        if (m_SpeciesHeights.TryGetValue(species[j], out var h))
                        {
                            float d = (rankOf[i] - h.rank) / Math.Max(h.spread, 0.12f);
                            w = h.count * (float)Math.Exp(-0.5 * d * d);
                        }
                        wsum += w;
                        weights[j] = wsum;
                    }
                    k = Array.BinarySearch(weights, pick * wsum);
                    k = k < 0 ? Math.Min(~k, species.Count - 1) : k;
                }
                else
                {
                    k = Array.BinarySearch(cumulative, pick * total);
                    k = k < 0 ? Math.Min(~k, species.Count - 1) : k;
                }
                float x = res.m_TreeX[i], z = res.m_TreeZ[i];
                var pos = new float3(x, heights[i], z);
                Entity e = ecb.CreateEntity();
                ecb.AddComponent(e, new Game.Tools.CreationDefinition
                {
                    m_Prefab = species[k],
                    m_RandomSeed = (int)rng.NextULong(),
                    m_Flags = Game.Tools.CreationFlags.Permanent,
                });
                ecb.AddComponent(e, new Game.Tools.ObjectDefinition
                {
                    m_Position = pos,
                    m_Rotation = quaternion.RotateY(res.m_TreeRotation[i]),
                    m_ParentMesh = -1,
                    m_Probability = 100,
                    m_PrefabSubIndex = -1,
                    m_Scale = 1f,
                    m_Intensity = 1f,
                    m_Age = res.m_TreeAge[i],
                });
                ecb.AddComponent(e, default(Updated));
            }
            ecb.Playback(EntityManager);
            ecb.Dispose();
            RandomMapCleanupSystem.s_FramesToWait = Math.Max(RandomMapCleanupSystem.s_FramesToWait, 5);
            var names = new List<string>();
            for (int i = 0; i < species.Count && i < 6; i++)
            {
                string where = m_SpeciesHeights.TryGetValue(species[i], out var h) ? $" at height rank {h.rank:F2}" : "";
                names.Add($"{m_PrefabSystem.GetPrefabName(species[i])} {mix[species[i]] * 100f / total:F0}%{where}");
            }
            Mod.Log.Info($"  forests: removed {removed} base-map trees, planting {res.m_TreeX.Count} ({species.Count} species: {string.Join(", ", names)}{(species.Count > 6 ? ", ..." : "")})");
            return true;
        }

        /// <summary>Tree and bush prefabs by name (wild plants with TreeData).</summary>
        private Dictionary<string, Entity> TreePrefabsByName()
        {
            var byName = new Dictionary<string, Entity>();
            using (EntityQuery q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<TreeData>(), ComponentType.ReadOnly<PrefabData>()))
            using (NativeArray<Entity> all = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in all)
                {
                    byName[m_PrefabSystem.GetPrefabName(e)] = e;
                }
            }
            return byName;
        }

        /// <summary>
        /// A region's forest: the base map's trees go, and the generator's points are planted with the species it
        /// chose from the region's palette. A species the game lacks (a removed pack) is replaced by the palette's first
        /// one that exists. Returns false, leaving the trees alone, if none exists.
        /// </summary>
        private bool PlantBiomeForests(GenResult res)
        {
            Species[] pal = res.m_Biome.m_Palette;
            Dictionary<string, Entity> byName = TreePrefabsByName();
            var prefabs = new Entity[pal.Length];
            Entity fallback = Entity.Null;
            var missing = new List<string>();
            for (int j = 0; j < pal.Length; j++)
            {
                if (byName.TryGetValue(pal[j].m_Prefab, out Entity e))
                {
                    prefabs[j] = e;
                    if (fallback == Entity.Null) fallback = e;
                }
                else
                {
                    missing.Add(pal[j].m_Prefab);
                }
            }
            if (fallback == Entity.Null)
            {
                Mod.Log.Warn($"  none of the {res.m_Biome.m_Name} trees exist in this game; thinning the base map's trees instead.");
                return false;
            }
            for (int j = 0; j < pal.Length; j++)
            {
                if (prefabs[j] == Entity.Null) prefabs[j] = fallback;
            }

            int removed = m_TreeQuery.CalculateEntityCount();
            using (NativeArray<Entity> old = m_TreeQuery.ToEntityArray(Allocator.Temp))
            {
                EntityManager.AddComponent<Deleted>(old);
            }
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            var rng = new Rng(res.m_TreeX.Count ^ 0x11E5);
            for (int i = 0; i < res.m_TreeX.Count; i++)
            {
                float x = res.m_TreeX[i], z = res.m_TreeZ[i];
                CreateTree(ecb, prefabs[res.m_TreeKind[i]], new float3(x, SampleHeights(res, x, z), z), res.m_TreeRotation[i], res.m_TreeAge[i], ref rng);
            }
            ecb.Playback(EntityManager);
            ecb.Dispose();
            RandomMapCleanupSystem.s_FramesToWait = Math.Max(RandomMapCleanupSystem.s_FramesToWait, 5);
            Mod.Log.Info($"  forests ({res.m_Biome.m_Name}): removed {removed} base-map trees, planting {res.m_TreeX.Count} of {pal.Length} species" +
                         (missing.Count > 0 ? $"; missing in this game, replaced: {string.Join(", ", missing)}" : ""));
            return true;
        }

        private static void CreateTree(EntityCommandBuffer ecb, Entity prefab, float3 pos, float rotation, float age, ref Rng rng)
        {
            Entity e = ecb.CreateEntity();
            ecb.AddComponent(e, new Game.Tools.CreationDefinition
            {
                m_Prefab = prefab,
                m_RandomSeed = (int)rng.NextULong(),
                m_Flags = Game.Tools.CreationFlags.Permanent,
            });
            ecb.AddComponent(e, new Game.Tools.ObjectDefinition
            {
                m_Position = pos,
                m_Rotation = quaternion.RotateY(rotation),
                m_ParentMesh = -1,
                m_Probability = 100,
                m_PrefabSubIndex = -1,
                m_Scale = 1f,
                m_Intensity = 1f,
                m_Age = age,
            });
            ecb.AddComponent(e, default(Updated));
        }

        /// <summary>
        /// Switches the city to the region's climate (temperatures, seasons, rain and snow). Saved with the city; a
        /// save loaded without the mod keeps it, as it is a base-game climate. Applied again after load in case the
        /// game's own post-load step puts the map's climate back.
        /// </summary>
        private void ApplyClimate(Biome biome)
        {
            var climateSystem = World.GetOrCreateSystemManaged<ClimateSystem>();
            using (EntityQuery q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.Climate.ClimateData>(), ComponentType.ReadOnly<PrefabData>()))
            using (NativeArray<Entity> all = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in all)
                {
                    if (m_PrefabSystem.GetPrefabName(e) == biome.m_Climate)
                    {
                        string before = climateSystem.currentClimate != Entity.Null ? m_PrefabSystem.GetPrefabName(climateSystem.currentClimate) : "none";
                        climateSystem.currentClimate = e;
                        RandomMapCleanupSystem.s_Climate = e;
                        Mod.Log.Info($"  climate: {before} -> {biome.m_Climate} ({biome.m_Name})");
                        return;
                    }
                }
            }
            Mod.Log.Warn($"  climate {biome.m_Climate} not found; the base map's climate stays.");
        }

        /// <summary>The region's terrain texture set: sandy ground for deserts, alpine rock, tropical soil.</summary>
        private void ApplyGroundSet(Biome biome)
        {
            var all = Traverse.Create(m_PrefabSystem).Field("m_Prefabs").GetValue<List<PrefabBase>>();
            foreach (PrefabBase pb in all ?? new List<PrefabBase>())
            {
                if (pb is Game.Prefabs.Terrain.TerrainRenderSettingsPrefab && pb.name == biome.m_Ground && m_PrefabSystem.TryGetEntity(pb, out Entity e))
                {
                    Entity cur = m_TerrainMaterialSystem.currentTerrainRenderSettings;
                    string before = cur != Entity.Null ? m_PrefabSystem.GetPrefabName(cur) : "none";
                    SetGroundSet(m_TerrainMaterialSystem, e);
                    RandomMapCleanupSystem.s_GroundSet = e;
                    Mod.Log.Info($"  ground textures: {before} -> {biome.m_Ground}");
                    return;
                }
            }
            Mod.Log.Warn($"  terrain texture set {biome.m_Ground} not found; the base map's ground stays.");
        }

        /// <summary>What the last region asked for, for the self-test; null without a region.</summary>
        internal static string s_ExpectClimate, s_ExpectGround;

        /// <summary>Switches the set and lets the game refresh which climate-bound decorations may spawn.</summary>
        internal static void SetGroundSet(TerrainMaterialSystem tms, Entity set)
        {
            tms.currentTerrainRenderSettings = set;
            Traverse.Create(tms).Field("m_SpawnableFilterDirty").SetValue(true);
        }

        /// <summary>
        /// Keeps the base map's trees only where the new map has forest, never under water. No trees are created, so a
        /// base map with few trees gives a sparse map.
        /// </summary>
        private void ThinTrees(GenResult res, float amount, float sea)
        {
            using (NativeArray<Entity> trees = m_TreeQuery.ToEntityArray(Allocator.Temp))
            using (NativeArray<Transform> transforms = m_TreeQuery.ToComponentDataArray<Transform>(Allocator.Temp))
            {
                var remove = new NativeList<Entity>(trees.Length, Allocator.Temp);
                int n = res.m_HydroResolution;
                float cell = 2f * kHalf / n;
                int wet = 0;
                for (int i = 0; i < trees.Length; i++)
                {
                    float3 p = transforms[i].m_Position;
                    int cx = Mathf.Clamp((int)((p.x + kHalf) / cell), 0, n - 1);
                    int cz = Mathf.Clamp((int)((p.z + kHalf) / cell), 0, n - 1);
                    int c = cz * n + cx;
                    float ground = SampleHeights(res, p.x, p.z);
                    if (res.m_WaterSurface[c] > ground - 0.5f || ground < sea + 0.3f)
                    {
                        remove.Add(trees[i]);
                        wet++;
                        continue;
                    }
                    float keep = res.m_Forest[c] * amount;
                    if (Hash01(p.x, p.z) >= keep)
                    {
                        remove.Add(trees[i]);
                    }
                }
                EntityManager.AddComponent<Deleted>(remove.AsArray());
                Mod.Log.Info($"  trees: {trees.Length} on the base map, {trees.Length - remove.Length} kept, {wet} removed for water, {remove.Length - wet} thinned");
                remove.Dispose();
            }
        }

        /// <summary>
        /// The base map's other loose objects. Brushable prefabs (rocks, cliffs, bushes, decals) are thinned: plants
        /// follow the forest like trees; rocks stay only on steep dry ground (elsewhere they trace the old coastlines
        /// and hills). Other placed props are removed; markers and objects attached to a net are left alone.
        /// </summary>
        private void ThinNatureObjects(GenResult res, float forestAmount, float sea)
        {
            const float kRockSlope = 0.35f;
            const float kRockKeep = 0.7f;
            using (NativeArray<Entity> objects = m_NatureQuery.ToEntityArray(Allocator.Temp))
            using (NativeArray<Transform> transforms = m_NatureQuery.ToComponentDataArray<Transform>(Allocator.Temp))
            using (NativeArray<PrefabRef> prefabs = m_NatureQuery.ToComponentDataArray<PrefabRef>(Allocator.Temp))
            {
                var remove = new NativeList<Entity>(objects.Length, Allocator.Temp);
                var removedNames = new Dictionary<Entity, int>();
                var keptNames = new Dictionary<Entity, int>();
                int n = res.m_HydroResolution;
                float cell = 2f * kHalf / n;
                var removedProps = new Dictionary<Entity, int>();
                int skipped = 0, plants = 0, plantsKept = 0, rocks = 0, rocksKept = 0, props = 0;
                for (int i = 0; i < objects.Length; i++)
                {
                    Entity prefab = prefabs[i].m_Prefab;
                    if (!EntityManager.HasComponent<ObjectGeometryData>(prefab))
                    {
                        skipped++;
                        continue;
                    }
                    Game.Objects.GeometryFlags flags = EntityManager.GetComponentData<ObjectGeometryData>(prefab).m_Flags;
                    if ((flags & Game.Objects.GeometryFlags.Marker) != 0 || EntityManager.HasComponent<Game.Objects.Attached>(objects[i]))
                    {
                        // Markers, and objects on a net (a roundabout on a highway node): they go or stay with their
                        // net.
                        skipped++;
                        continue;
                    }
                    if ((flags & Game.Objects.GeometryFlags.Brushable) == 0)
                    {
                        // Placed props sit on a flattened lot at the base map's height, so on new terrain they stand in
                        // a pit or on a plinth.
                        props++;
                        removedProps.TryGetValue(prefab, out int pc);
                        removedProps[prefab] = pc + 1;
                        remove.Add(objects[i]);
                        continue;
                    }

                    float3 p = transforms[i].m_Position;
                    int cx = Mathf.Clamp((int)((p.x + kHalf) / cell), 0, n - 1);
                    int cz = Mathf.Clamp((int)((p.z + kHalf) / cell), 0, n - 1);
                    int c = cz * n + cx;
                    float ground = SampleHeights(res, p.x, p.z);
                    bool wet = res.m_WaterSurface[c] > ground - 0.5f || ground < sea + 0.3f;
                    bool keep;
                    if (EntityManager.HasComponent<Game.Objects.Plant>(objects[i]))
                    {
                        plants++;
                        keep = !wet && Hash01(p.x, p.z) < res.m_Forest[c] * forestAmount;
                        if (keep) plantsKept++;
                    }
                    else
                    {
                        rocks++;
                        keep = !wet && Slope(res, p.x, p.z) >= kRockSlope && Hash01(p.z, p.x) < kRockKeep;
                        if (keep) rocksKept++;
                    }
                    Dictionary<Entity, int> tally = keep ? keptNames : removedNames;
                    tally.TryGetValue(prefab, out int count);
                    tally[prefab] = count + 1;
                    if (!keep)
                    {
                        remove.Add(objects[i]);
                    }
                }
                EntityManager.AddComponent<Deleted>(remove.AsArray());
                Mod.Log.Info($"  nature objects: {plants} plants ({plantsKept} kept), {rocks} rocks/decals/other ({rocksKept} kept, only on slopes >= {kRockSlope:F2}), " +
                             $"{props} placed props removed, {skipped} markers and net objects left alone");
                Mod.Log.Info("    removed: " + TopNames(removedNames));
                Mod.Log.Info("    kept: " + TopNames(keptNames));
                if (props > 0)
                {
                    Mod.Log.Info("    props removed: " + TopNames(removedProps));
                }
                remove.Dispose();
            }
        }

        private string TopNames(Dictionary<Entity, int> tally)
        {
            var list = new List<KeyValuePair<Entity, int>>(tally);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new StringBuilder();
            for (int i = 0; i < list.Count && i < 10; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(m_PrefabSystem.GetPrefabName(list[i].Key)).Append(" x").Append(list[i].Value);
            }
            return list.Count == 0 ? "(none)" : sb.ToString() + (list.Count > 10 ? $" (+{list.Count - 10} more kinds)" : "");
        }

        /// <summary>
        /// Gives the city the generator's starting tiles instead of the base map's. The game unlocked the base map's
        /// list at load (MapTileSystem.PostDeserialize removes Native), so those get Native back, the chosen ones lose
        /// it, and the list is replaced (the tile purchase screen and city boundary read it). The start camera moves
        /// there too.
        /// </summary>
        private void MoveStartingTiles(GenResult res)
        {
            if (res.m_StartTiles == null)
            {
                return;
            }
            const int grid = TerrainGenerator.kMapTiles;
            float tileSize = 2f * kHalf / grid;
            var byIndex = new Dictionary<int, Entity>();
            using (EntityQuery q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Game.Areas.MapTile>(), ComponentType.ReadOnly<Game.Areas.Node>()))
            using (NativeArray<Entity> tiles = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity tile in tiles)
                {
                    DynamicBuffer<Game.Areas.Node> nodes = EntityManager.GetBuffer<Game.Areas.Node>(tile, isReadOnly: true);
                    if (nodes.Length == 0)
                    {
                        continue;
                    }
                    float cx = 0f, cz = 0f;
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        cx += nodes[i].m_Position.x;
                        cz += nodes[i].m_Position.z;
                    }
                    cx /= nodes.Length;
                    cz /= nodes.Length;
                    int tx = (int)Math.Floor((cx + kHalf) / tileSize), tz = (int)Math.Floor((cz + kHalf) / tileSize);
                    if (tx >= 0 && tz >= 0 && tx < grid && tz < grid)
                    {
                        byIndex[tz * grid + tx] = tile;
                    }
                }
            }
            var wanted = new List<Entity>();
            foreach (int index in res.m_StartTiles)
            {
                if (!byIndex.TryGetValue(index, out Entity tile))
                {
                    Mod.Log.Warn($"  starting tiles: tile {index % grid},{index / grid} not found on the base map ({byIndex.Count} tiles); keeping the base map's");
                    return;
                }
                wanted.Add(tile);
            }
            NativeList<Entity> start = m_MapTileSystem.GetStartTiles();
            int locked = 0, unlocked = 0;
            for (int i = 0; i < start.Length; i++)
            {
                Entity old = start[i];
                if (old != Entity.Null && EntityManager.Exists(old) && !wanted.Contains(old) && !EntityManager.HasComponent<Native>(old))
                {
                    EntityManager.AddComponent<Native>(old);
                    locked++;
                }
            }
            foreach (Entity tile in wanted)
            {
                if (EntityManager.HasComponent<Native>(tile))
                {
                    EntityManager.RemoveComponent<Native>(tile);
                    unlocked++;
                }
            }
            start.Clear();
            foreach (Entity tile in wanted)
            {
                start.Add(tile);
            }

            float x = res.m_StartCentre[0], z = res.m_StartCentre[1];
            CameraUpdateSystem cameras = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
            bool moved = false;
            var pivot = new Vector3(x, SampleHeights(res, x, z), z);
            if (cameras.gamePlayController != null)
            {
                cameras.gamePlayController.pivot = pivot;
                moved = true;
            }
            RandomMapCleanupSystem.s_CameraPivot = pivot;
            Mod.Log.Info($"  starting tiles: moved to {wanted.Count} tiles round ({x:F0},{z:F0}); {locked} base-map tiles locked again, " +
                         $"{unlocked} unlocked{(moved ? ", camera moved there" : "")}");
        }

        /// <summary>
        /// Deletes the base map's own buildings (not its outside connections): they keep the old ground height and lot,
        /// so on new terrain they stand in water-filled pits. Attached parts go with them (SubObjectSystem).
        /// </summary>
        private void RemoveBaseMapBuildings()
        {
            using (NativeArray<Entity> buildings = m_BuildingQuery.ToEntityArray(Allocator.Temp))
            using (NativeArray<PrefabRef> prefabs = m_BuildingQuery.ToComponentDataArray<PrefabRef>(Allocator.Temp))
            {
                var names = new Dictionary<Entity, int>();
                foreach (PrefabRef prefab in prefabs)
                {
                    names.TryGetValue(prefab.m_Prefab, out int count);
                    names[prefab.m_Prefab] = count + 1;
                }
                EntityManager.AddComponent<Deleted>(buildings);
                Mod.Log.Info($"  base-map buildings removed: {buildings.Length}" + (buildings.Length > 0 ? " (" + TopNames(names) + ")" : ""));
            }
        }

        /// <summary>
        /// Writes the planned lakes, river and sea straight into the water simulation, so the map starts full instead
        /// of filling from its sources over minutes. The texture holds depth above ground per 7 m cell (x depth, yz
        /// velocity, w pollution).
        /// </summary>
        private int PrefillWater(GenResult res)
        {
            RenderTexture target = m_WaterSystem.WaterTexture;
            if (target == null || target.graphicsFormat != GraphicsFormat.R32G32B32A32_SFloat)
            {
                Mod.Log.Warn($"  water prefill skipped: unexpected water texture {target?.graphicsFormat}");
                return 0;
            }
            int w = target.width, h = target.height;
            float cell = 2f * kHalf / w;
            int n = res.m_HydroResolution;
            float hydroCell = 2f * kHalf / n;
            var depths = new NativeArray<float4>(w * h, Allocator.Temp);
            int wet = 0;
            for (int z = 0; z < h; z++)
            {
                float wz = -kHalf + (z + 0.5f) * cell;
                int hz = Mathf.Clamp((int)((wz + kHalf) / hydroCell), 0, n - 1);
                for (int x = 0; x < w; x++)
                {
                    float wx = -kHalf + (x + 0.5f) * cell;
                    float surface = res.m_WaterSurface[hz * n + Mathf.Clamp((int)((wx + kHalf) / hydroCell), 0, n - 1)];
                    if (surface < -1e6f)
                    {
                        continue;
                    }
                    float depth = surface - SampleHeights(res, wx, wz);
                    if (depth > 0.05f)
                    {
                        depths[z * w + x] = new float4(depth, 0f, 0f, 0f);
                        wet++;
                    }
                }
            }
            var texture = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
            texture.SetPixelData(depths, 0);
            texture.Apply(false, false);
            Graphics.CopyTexture(texture, target);
            UnityEngine.Object.Destroy(texture);
            depths.Dispose();
            return wet;
        }

        /// <summary>
        /// Writes the river beyond the map edge into the game's water layer for the world outside the map (56 m cells,
        /// same layout as the main water texture). Setting the sea level filled it with sea only, so an inflowing river
        /// started at the border. The sea is rewritten as the game does it (depth to sea level where ground is lower),
        /// the river on top.
        /// </summary>
        private int PrefillBackdrop(GenResult res, float sea)
        {
            RenderTexture target = m_WaterSystem.WaterBackdropTexture;
            if (res.m_BackdropWater == null || target == null || target.graphicsFormat != GraphicsFormat.R32G32B32A32_SFloat ||
                target.width != res.m_BackdropWaterResolution || target.height != res.m_BackdropWaterResolution)
            {
                Mod.Log.Warn($"  outside water skipped: texture {target?.width}x{target?.height} {target?.graphicsFormat}");
                return 0;
            }
            int n = target.width;
            float cell = 2f * GenRequest.kWorldHalf / n;
            int wres = res.m_WorldResolution;
            int f = Math.Max(1, wres / n);
            var depths = new NativeArray<float4>(n * n, Allocator.Temp);
            int river = 0;
            for (int z = 0; z < n; z++)
            {
                for (int x = 0; x < n; x++)
                {
                    // Ground: the mean of the world-map pixels in this cell.
                    float sum = 0f;
                    for (int dz = 0; dz < f; dz++)
                    {
                        int row = (Math.Min(z * f + dz, wres - 1)) * wres;
                        for (int dx = 0; dx < f; dx++)
                        {
                            sum += res.m_WorldHeights[row + Math.Min(x * f + dx, wres - 1)];
                        }
                    }
                    float ground = sum / (f * f);
                    int i = z * n + x;
                    float depth = sea - ground;
                    float surface = res.m_BackdropWater[i];
                    if (surface > float.MinValue && surface - ground > Math.Max(depth, 0.05f))
                    {
                        depth = surface - ground;
                        river++;
                    }
                    if (depth > 0.05f)
                    {
                        depths[i] = new float4(depth, 0f, 0f, 0f);
                    }
                }
            }
            var texture = new Texture2D(n, n, TextureFormat.RGBAFloat, false, true);
            texture.SetPixelData(depths, 0);
            texture.Apply(false, false);
            Graphics.CopyTexture(texture, target);
            if (m_WaterSystem.WaterBackdropRenderTexture != null)
            {
                Graphics.CopyTexture(texture, m_WaterSystem.WaterBackdropRenderTexture);
            }
            UnityEngine.Object.Destroy(texture);
            depths.Dispose();
            return river;
        }

        /// <summary>Ground slope (rise over run) of the generated heights, over about 14 m.</summary>
        private static float Slope(GenResult res, float x, float z)
        {
            const float d = 7f;
            float gx = (SampleHeights(res, x + d, z) - SampleHeights(res, x - d, z)) / (2f * d);
            float gz = (SampleHeights(res, x, z + d) - SampleHeights(res, x, z - d)) / (2f * d);
            return (float)Math.Sqrt(gx * gx + gz * gz);
        }

        private static float Hash01(float x, float z)
        {
            uint h = (uint)(int)(x * 7.31f) * 73856093u ^ (uint)(int)(z * 5.77f) * 19349663u;
            h ^= h >> 13;
            h *= 0x5bd1e995u;
            h ^= h >> 15;
            return (h & 0xFFFFFF) / (float)0x1000000;
        }

        private static readonly AccessTools.FieldRef<TerrainMaterialSystem, RenderTexture> s_UserSplatmap =
            AccessTools.FieldRefAccess<TerrainMaterialSystem, RenderTexture>("m_UserSplatmap");
        private static readonly AccessTools.FieldRef<TerrainMaterialSystem, RenderTexture> s_UserSplatmapWorld =
            AccessTools.FieldRefAccess<TerrainMaterialSystem, RenderTexture>("m_UserSplatmapWorld");

        /// <summary>The base map's hand-painted sand and rock would sit in the wrong places, so drop them.</summary>
        private void ClearPaintedTextures()
        {
            try
            {
                s_UserSplatmap(m_TerrainMaterialSystem)?.Release();
                s_UserSplatmapWorld(m_TerrainMaterialSystem)?.Release();
                m_TerrainMaterialSystem.ForceUpdateWholeSplatmap();
            }
            catch (Exception e)
            {
                Mod.Log.Warn(e, "  clearing the painted ground textures failed; some sand or rock may show in odd places.");
            }
        }

        /// <summary>Bridges and tunnels rebuild their pillars and portals against the new ground.</summary>
        private void MarkElevatedNets(HashSet<Entity> entities)
        {
            int count = 0;
            foreach (Entity e in entities)
            {
                if (e != Entity.Null && EntityManager.Exists(e) && !EntityManager.HasComponent<Updated>(e))
                {
                    EntityManager.AddComponent<Updated>(e);
                    count++;
                }
            }
            Mod.Log.Info($"  {count} bridge/tunnel edges and nodes marked for rebuild");
        }

        /// <summary>A handful of places whose water and ground the self-test checks in the running game.</summary>
        private static void RecordCheckPoints(GenRequest req, GenResult res, float sea)
        {
            List<CheckPoint> checks = RandomMapState.LastChecks;
            checks.Clear();
            int n = res.m_HydroResolution;
            float cell = 2f * kHalf / n;
            var rng = new Rng(req.m_Seed ^ 0x7E57);
            int sea0 = 0, dry0 = 0;
            for (int tries = 0; tries < 20000 && (sea0 < 6 || dry0 < 6); tries++)
            {
                int c = rng.Next(n * n);
                float x = -kHalf + (c % n + 0.5f) * cell;
                float z = -kHalf + (c / n + 0.5f) * cell;
                float ground = SampleHeights(res, x, z);
                float surface = res.m_WaterSurface[c];
                if (sea0 < 6 && Math.Abs(surface - sea) < 0.01f && ground < sea - 4f)
                {
                    checks.Add(new CheckPoint { m_Kind = CheckKind.Sea, m_X = x, m_Z = z, m_Y = sea });
                    sea0++;
                }
                else if (dry0 < 6 && surface < ground - 1f && ground > sea + 3f)
                {
                    checks.Add(new CheckPoint { m_Kind = CheckKind.Dry, m_X = x, m_Z = z, m_Y = ground });
                    dry0++;
                }
            }
            // The river's head or end lake first (a lake with no outlet may rise: its level is watched).
            if (res.m_RiverLakeCheck != null)
            {
                checks.Add(new CheckPoint { m_Kind = CheckKind.Lake, m_X = res.m_RiverLakeCheck[0], m_Z = res.m_RiverLakeCheck[1], m_Y = sea + res.m_RiverLakeCheck[2] });
            }
            for (int i = 0; i < res.m_Lakes.Count && i < 8; i++)
            {
                LakeSource l = res.m_Lakes[i];
                checks.Add(new CheckPoint { m_Kind = CheckKind.Lake, m_X = l.m_X, m_Z = l.m_Z, m_Y = l.m_Level });
            }
            // Up to 10 of each, spread along the whole river and both banks.
            int rivers = res.m_RiverProbes.Count;
            for (int k = 0; k < Math.Min(10, rivers); k++)
            {
                float[] r = res.m_RiverProbes[k * rivers / Math.Min(10, rivers)];
                checks.Add(new CheckPoint { m_Kind = CheckKind.River, m_X = r[0], m_Z = r[1], m_Y = sea + r[2] });
            }
            foreach (float[] c in res.m_CreekProbes)
            {
                checks.Add(new CheckPoint { m_Kind = CheckKind.Creek, m_X = c[0], m_Z = c[1], m_Y = sea + c[2] });
            }
            foreach (float[] b in res.m_CreekBankProbes)
            {
                checks.Add(new CheckPoint { m_Kind = CheckKind.CreekBank, m_X = b[0], m_Z = b[1], m_Y = SampleHeights(res, b[0], b[1]) });
            }
            int banks = res.m_BankProbes.Count;
            for (int k = 0; k < Math.Min(10, banks); k++)
            {
                int i = k * banks / Math.Min(10, banks);
                if (k % 2 == 1 && i % 2 == 0 && i + 1 < banks)
                {
                    i++;
                }
                float[] b = res.m_BankProbes[i];
                checks.Add(new CheckPoint { m_Kind = CheckKind.Bank, m_X = b[0], m_Z = b[1], m_Y = SampleHeights(res, b[0], b[1]) });
            }
            int roads = 0;
            for (int i = 0; i < req.m_Constraints.Count && roads < 12; i += Math.Max(1, req.m_Constraints.Count / 40))
            {
                Constraint c = req.m_Constraints[i];
                if (c.m_Kind != ConstraintKind.Ground || Math.Abs(c.m_X0) > kHalf - 100f || Math.Abs(c.m_Z0) > kHalf - 100f)
                {
                    continue;
                }
                checks.Add(new CheckPoint { m_Kind = CheckKind.Road, m_X = c.m_X0, m_Z = c.m_Z0, m_Y = c.m_Y0 });
                roads++;
            }
        }

        private static float SampleHeights(GenResult res, float x, float z)
        {
            int n = res.m_Resolution;
            float fx = (x + kHalf) / (2f * kHalf) * n - 0.5f;
            float fz = (z + kHalf) / (2f * kHalf) * n - 0.5f;
            int x0 = Mathf.Clamp((int)Math.Floor(fx), 0, n - 1);
            int z0 = Mathf.Clamp((int)Math.Floor(fz), 0, n - 1);
            int x1 = Math.Min(x0 + 1, n - 1);
            int z1 = Math.Min(z0 + 1, n - 1);
            float tx = Mathf.Clamp01(fx - x0);
            float tz = Mathf.Clamp01(fz - z0);
            float[] h = res.m_Heights;
            float a = h[z0 * n + x0] + (h[z0 * n + x1] - h[z0 * n + x0]) * tx;
            float b = h[z1 * n + x0] + (h[z1 * n + x1] - h[z1 * n + x0]) * tx;
            return a + (b - a) * tz;
        }

        /// <summary>Writes the generator input next to the logs, so the Preview tool can replay this base map offline.</summary>
        private static void DumpRequest(GenRequest req, PendingMap pending)
        {
            try
            {
                var ci = CultureInfo.InvariantCulture;
                var sb = new StringBuilder();
                sb.Append("# ").Append(pending.m_TemplateName).Append(" seed ").Append(pending.m_Seed).Append(' ').Append(pending.m_Style).Append('\n');
                sb.Append("sea\t").Append(req.m_SeaLevel.ToString(ci)).Append('\n');
                sb.Append("range\t").Append(req.m_MinHeight.ToString(ci)).Append('\t').Append(req.m_MaxHeight.ToString(ci)).Append('\n');
                sb.Append("hilliness\t").Append(req.m_Hilliness.ToString(ci)).Append('\n');
                sb.Append("water\t").Append(req.m_WaterAmount.ToString(ci)).Append('\n');
                foreach (Constraint c in req.m_Constraints)
                {
                    sb.Append("seg\t").Append(c.m_Kind).Append('\t')
                      .Append(c.m_X0.ToString("F1", ci)).Append('\t').Append(c.m_Z0.ToString("F1", ci)).Append('\t').Append(c.m_Y0.ToString("F2", ci)).Append('\t')
                      .Append(c.m_X1.ToString("F1", ci)).Append('\t').Append(c.m_Z1.ToString("F1", ci)).Append('\t').Append(c.m_Y1.ToString("F2", ci)).Append('\t')
                      .Append(c.m_HalfWidth.ToString("F1", ci)).Append('\n');
                }
                foreach (float[] poly in req.m_StartAreas)
                {
                    sb.Append("start");
                    foreach (float v in poly)
                    {
                        sb.Append('\t').Append(v.ToString("F1", ci));
                    }
                    sb.Append('\n');
                }
                string dir = Path.Combine(Application.persistentDataPath, "Logs");
                Directory.CreateDirectory(dir);
                string name = "RandomMap-request-" + string.Join("_", pending.m_TemplateName.Split(Path.GetInvalidFileNameChars())).Replace(' ', '_') + ".tsv";
                File.WriteAllText(Path.Combine(dir, name), sb.ToString());
            }
            catch (Exception e)
            {
                Mod.Log.Warn(e, "  could not write the request dump.");
            }
        }
    }
}
