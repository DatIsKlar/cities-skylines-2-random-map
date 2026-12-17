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

        // Sea level when the base map has none: with its roads known, just above the water floor (5 m over the
        // lowest height, or 12 m under the lowest ground a net sits on, whichever is higher); otherwise a default
        // 40 m above the lowest height. The UI preview uses the same default.
        private const float kSeaFallbackAboveMin = 5f;
        private const float kSeaFallbackBelowGround = 12f;
        internal const float kDefaultSeaAboveMin = 40f;

        // The forest target follows the base map's tree count, kept inside these bounds.
        private const int kTreeTargetMin = 80000;
        private const int kTreeTargetMax = 250000;

        // Net survey: fallback half width of a net without geometry data, its floor, the sampling step along a
        // curve, and the elevation (+/-, symmetric) above which a piece counts as elevated or as a tunnel.
        private const float kDefaultNetHalfWidth = 6f;
        private const float kMinNetHalfWidth = 2f;
        private const float kNetSampleStep = 40f;
        private const float kElevatedMargin = 1.5f;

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
                All = new[] { ComponentType.ReadOnly<Game.Objects.Tree>(), ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<PrefabRef>() },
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
                // Apply reports its own stage failures; this is the last resort for anything outside its Step calls.
                Mod.Log.Error(e, $"Making the random map failed in stage '{s_ApplyStage}' " +
                    (s_ApplyMutated
                        ? "unexpectedly; the city may show parts of the base map."
                        : "before any change was made; the base map is unchanged."));
            }
        }

        /// <summary>Stage the random-map build is in, for the last-resort error in OnUpdate.</summary>
        private static string s_ApplyStage = "none";
        private static bool s_ApplyMutated;

        private void Apply(PendingMap pending)
        {
            var sw = Stopwatch.StartNew();
            RandomMapSetting settings = Mod.Settings;
            // The survey + generate phase reads the base map (upgrading legacy water sources first if needed so
            // SeaLevel is valid) without touching terrain, trees, or nets: if it fails, we return early. The apply
            // phase then runs stage by stage (Step below), so a failure names its stage in the log, dependent stages
            // are skipped, and the others still run.
            s_ApplyStage = "survey";
            s_ApplyMutated = false;
            float2 hso;
            GenRequest req;
            float sea;
            GenResult res = null;
            double tFert, tOre, tOil, tGround;
            HashSet<Entity> elevated;
            bool own;
            var failedStages = new List<string>();
            var skippedStages = new List<string>();
            // needs: the stage this one builds on; why: what it takes from it, for the log.
            void Step(string name, Action action, string needs = null, string why = null)
            {
                if (needs != null && (failedStages.Contains(needs) || skippedStages.Contains(needs)))
                {
                    skippedStages.Add(name);
                    Mod.Log.Warn($"Skipping stage '{name}' because stage '{needs}' did not complete: {why}. " +
                                 "That part stays as on the base map.");
                    return;
                }
                s_ApplyStage = name;
                s_ApplyMutated = true;
                try
                {
#if DEV_BUILD
                    // Dev test hook: Mods/RandomMap/fail-stage.txt naming a stage forces that stage to fail, so the
                    // self-test can check stage isolation (dependent stages are skipped, the others still run, and the
                    // log names each).
                    string failFile = Path.Combine(Application.persistentDataPath, "Mods", "RandomMap", "fail-stage.txt");
                    if (File.Exists(failFile) && File.ReadAllText(failFile).Trim() == name)
                    {
                        throw new InvalidOperationException($"Test hook: forced failure in stage '{name}' (fail-stage.txt).");
                    }
                    ForcedFailure(name);
#endif
                    action();
#if DEV_BUILD
                    s_Safety?.m_Ran.Add(name);
#endif
                }
                catch (Exception e)
                {
                    failedStages.Add(name);
                    Mod.Log.Error(e, $"Making the random map failed in stage '{name}', which stopped part-way: " +
                                     "what it had already changed stays changed, the rest is still the base map's. " +
                                     "Stages that need it are skipped, the others still run.");
                }
            }
            // A camera position left from an earlier map must not be applied to this one.
            RandomMapCleanupSystem.s_CameraPivot = null;
            RandomMapCleanupSystem.s_Climate = Entity.Null;
            RandomMapCleanupSystem.s_GroundSet = Entity.Null;
#if DEV_BUILD
            s_ExpectClimate = null;
            s_ExpectGround = null;
            s_Safety = null;
#endif
            Mod.Log.Info($"Building random map: style {pending.m_Style}, seed {pending.m_Seed}, base map '{pending.m_TemplateName}'.");

            // ---- survey the base map
            hso = m_TerrainSystem.heightScaleOffset;
            if (m_WaterSystem.UseLegacyWaterSources)
            {
                m_WaterSystem.UseLegacyWaterSources = false;
                s_ApplyMutated = true; // the upgrade itself changes the base map, so a later failure must not claim otherwise
                Mod.Log.Info($"  base map used legacy water sources; upgraded (sea level now {m_WaterSystem.SeaLevel:F1}).");
            }

            req = new GenRequest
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
                // Plant forests with about as many trees as the base map had, scaled by the slider.
                m_TreeTarget = (int)(Mathf.Clamp(m_TreeQuery.CalculateEntityCount(), kTreeTargetMin, kTreeTargetMax) * (settings?.ForestAmount ?? 1f)),
                m_BackdropWaterResolution = m_WaterSystem.WaterBackdropTexture != null ? m_WaterSystem.WaterBackdropTexture.width : 0,
            };
#if DEV_BUILD
            {
                // Dev builds: experimental flags from the options field plus the self-test line's flag.<name>=1 tokens.
                var known = new List<string>();
                var unknown = new List<string>();
                RandomMapState.ParseFlags(settings?.ExperimentalFlags, known, unknown);
                foreach (string f in RandomMapState.AutoTestFlags)
                {
                    if (!known.Contains(f)) { known.Add(f); }
                }
                foreach (string f in known)
                {
                    if (Flags.LegacyNoOp(f)) { Mod.Log.Info($"  flags: '{f}' is the default behaviour now, ignored (use no-{f} to switch it off)"); }
                    req.SetFlag(f);
                }
                if (unknown.Count > 0)
                {
                    Mod.Log.Warn($"  flags: ignoring unknown flag name(s) {string.Join(", ", unknown)} (known: {Flags.KnownList()})");
                }
                Mod.Log.Info($"  flags: {(known.Count > 0 ? string.Join(" ", known) : "(none)")}");
            }
#else
            Mod.Log.Info("  flags: (none)");
#endif
            elevated = new HashSet<Entity>();
            CollectConstraints(req, elevated, out int roadEdges, out int trackEdges, out int shipEdges, out float lowestGround);
            CollectStartTiles(req);
            int surveyedSegments = req.m_Constraints.Count; // before own connections drop them below
            own = RandomMapState.OwnConnections;
            if (own)
            {
                // Replace the base map's nets, so the terrain is not fitted to them and starting tiles are chosen on the new terrain.
                req.m_Constraints.Clear();
                req.m_OwnConnections = true;
                req.m_ChooseStart = true;
                req.m_StartTileCount = Math.Max(1, req.m_StartAreas.Count);
            }

            sea = m_WaterSystem.SeaLevel;
            bool hadSea = sea > hso.y + 1f;
            if (!hadSea)
            {
                sea = lowestGround < float.MaxValue && !own ? Math.Max(hso.y + kSeaFallbackAboveMin, lowestGround - kSeaFallbackBelowGround) : hso.y + kDefaultSeaAboveMin;
            }
            req.m_SeaLevel = sea;
            Mod.Log.Info($"  base map: height scale {hso.x:F0} offset {hso.y:F0}, sea level {m_WaterSystem.SeaLevel:F1}" +
                         (hadSea ? "" : $" (no sea; using {sea:F1})") +
                         $", {roadEdges} road / {trackEdges} track / {shipEdges} ship-lane edges -> {surveyedSegments} segments{(own ? " (not used: own connections)" : "")}, " +
                         $"{req.m_StartAreas.Count} starting tiles");

            ReadResourceTotals(out tFert, out tOre, out tOil, out tGround);
            float amountSetting = settings?.ResourceAmount ?? 1f;
            req.m_OreCells = (float)(ResourceTarget(tOre, amountSetting) / kMaxResourceCell);
            req.m_OilCells = (float)(ResourceTarget(tOil, amountSetting) / kMaxResourceCell);
            req.m_FertileCells = (float)(ResourceTarget(tFert, amountSetting) / kMaxResourceCell);
            req.m_GroundWaterCells = (float)(ResourceTarget(tGround, amountSetting) / kMaxResourceCell);
            Mod.Log.Info($"  base map resources (raw): fertile {tFert:E2}, ore {tOre:E2}, oil {tOil:E2}, groundwater {tGround:E2}");
            DumpRequest(req, pending);

            // ---- generate
            s_ApplyStage = "generate";
            res = TerrainGenerator.Generate(req);
            foreach (string line in res.m_Log)
            {
                Mod.Log.Info("  gen: " + line);
            }
            Mod.Log.Info($"  generated in {sw.ElapsedMilliseconds} ms");
            // Same FNV-1a as Preview/Sweep.cs Hash, over the same arrays straight out of Generate (before any Apply step),
            // so equal to the offline heights_hash / water_hash for the same request.
            Mod.Log.Info($"  map hashes: heights {HashFloats(res.m_Heights):x16} water {HashFloats(res.m_WaterSurface):x16}");

            // ---- terrain (tree species heights are read first, from the base map's own ground)
#if DEV_BUILD
            DumpCatalog();
            // What the base map has before anything changes, so the self-test can count what survived.
            s_Safety = SnapshotBaseMap(failedStages, skippedStages);
            s_Safety.m_ReplacesNets = own || RandomMapState.ExperimentRebuildConnections;
#endif
            Step("heightmaps", () =>
            {
                SurveyTreeHeights();
                ApplyHeightmaps(res, hso);
                ResetSnow();
                Mod.Log.Info($"  heightmaps applied at {sw.ElapsedMilliseconds} ms");
            });

            Step("water", () =>
            {
                // ---- water
                // Everything of ours that can fail comes first (the new sources as recorded orders, the two prefill
                // images); only then is the base map's water replaced. An error while preparing leaves the base
                // map's sources and water as they were, not a dry or sea-only map.
                var ecb = new EntityCommandBuffer(Allocator.Temp);
                Texture2D fill = null, outsideFill = null;
                try
                {
                    int added = RecordWaterSources(ecb, res);
                    fill = BuildWaterPrefill(res, out int prefilled);
                    outsideFill = BuildBackdropPrefill(res, sea, out int outside);
#if DEV_BUILD
                    ForcedFailure("water-replace");
#endif
                    int removed = ReplaceWaterSources(ecb);
                    ResetWater(hso, sea, wantBackdropSim: res.m_BackdropSources.Count > 0);
                    // After ResetWater: it empties the water texture and setting the sea level rewrites the outside one.
                    ApplyWaterPrefill(fill);
                    ApplyBackdropPrefill(outsideFill);
                    // Not done: stretching the water system's "new map" mode (m_NewMap 5 -> 720) to pre-fill flowing
                    // rivers left even lakes empty at load. Rivers fill in 40-60 s of play.
                    Mod.Log.Info($"  water: removed {removed} base-map sources, added {added} lake/river sources, sea level {sea:F1}, " +
                                 $"{prefilled} water cells filled at load, {outside} river cells outside the map " +
                                 $"(outside water {(m_WaterSystem.simulateBackdrop ? "simulated" : "static")})");
                }
                finally
                {
                    ecb.Dispose();
                    if (fill != null) UnityEngine.Object.Destroy(fill);
                    if (outsideFill != null) UnityEngine.Object.Destroy(outsideFill);
                }
            }, needs: "heightmaps", why: "the water depths and source heights are measured from the new ground");

            Step("resources", () =>
            {
                WriteResources(res, settings?.ResourceAmount ?? 1f, tFert, tOre, tOil, tGround);
            }, needs: "heightmaps", why: "the resources are placed to fit the new terrain");

            Step("climate and trees", () =>
            {
                // ---- climate (a region brings its own), rocks/props/buildings, then trees
                if (res.m_Biome != null)
                {
                    ApplyClimate(res.m_Biome);
                    ApplyGroundSet(res.m_Biome);
#if DEV_BUILD
                    s_ExpectClimate = res.m_Biome.m_Climate;
                    s_ExpectGround = res.m_Biome.m_Ground;
#endif
                }
                // Thin nature objects and remove base buildings before planting trees so a tree failure never leaves
                // base rocks/buildings stranded in pits on the new heightmap.
                bool plantedRocks = PlantRocks(res);
                ThinNatureObjects(res, settings?.ForestAmount ?? 1f, sea, skipRocks: plantedRocks);
                RemoveBaseMapBuildings();
                if (!PlantForests(res))
                {
                    ThinTrees(res, settings?.ForestAmount ?? 1f, sea);
                }
            }, needs: "heightmaps", why: "forests and rocks follow the new terrain, and the base map's buildings only have to go when the ground changes");

            Step("textures and connections", () =>
            {
                // ---- ground textures, dependants
                if (res.m_SurfaceSplat != null)
                {
                    ApplyPaintedSurfaces(res);
                }
                else
                {
                    ClearPaintedTextures();
                }
                m_TerrainSystem.OnAreaChanged(new Bounds2(new float2(-kHalf - 100f), new float2(kHalf + 100f)));
                EntityManager.AddComponent<Updated>(m_MapFeatureQuery);
                if (own)
                {
                    // Build connections before moving starting tiles/camera so a net failure leaves the base start intact.
                    if (BuildPlannedConnections(res)) MarkElevatedNets(elevated);
                    MoveStartingTiles(res);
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
            }, needs: "heightmaps", why: "the starting tiles and connections are planned on the new terrain");

            Step("checkpoints", () =>
            {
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
                RandomMapState.LastRegion = res.m_Region;
                RandomMapState.LastConfluenceShot = null;
                RandomMapState.LastBorderRiverShot = null;
                RandomMapState.LastWorstFillShot = null;
                RandomMapState.LastBackdropRiverProbes.Clear();
                if (res.m_CreekInfos.Count > 0)
                {
                    // Prefer a main-river tributary (not a tiny side stream) so 9d-creek-confluence frames a prominent Y-junction.
                    CreekInfo ci0 = res.m_CreekInfos.Find(c => !c.m_IsSideStream && c.m_X != null && c.m_X.Length > 0) ?? res.m_CreekInfos[0];
                    if (ci0.m_X != null && ci0.m_X.Length > 0)
                    {
                        RandomMapState.LastConfluenceShot = new[] { ci0.m_ParentX, ci0.m_ParentZ };
                    }
                }
                if (res.m_RiverLineX != null && res.m_RiverLineX.Length > 1)
                {
                    for (int i = 0; i + 1 < res.m_RiverLineX.Length; i++)
                    {
                        bool in0 = Math.Abs(res.m_RiverLineX[i]) < kHalf && Math.Abs(res.m_RiverLineZ[i]) < kHalf;
                        bool in1 = Math.Abs(res.m_RiverLineX[i + 1]) < kHalf && Math.Abs(res.m_RiverLineZ[i + 1]) < kHalf;
                        if (in0 != in1 && res.m_RiverLineSurface[i] > 0.3f)
                        {
                            // Place camera pivot 250 m inside the border, looking straight outward across the border along the river.
                            int inside = in0 ? i : i + 1;
                            int outside = in0 ? i + 1 : i;
                            float ox = res.m_RiverLineX[outside] - res.m_RiverLineX[inside];
                            float oz = res.m_RiverLineZ[outside] - res.m_RiverLineZ[inside];
                            float yaw = Mathf.Atan2(ox, oz) * Mathf.Rad2Deg;
                            float px = Mathf.Clamp(res.m_RiverLineX[inside], -kHalf + 300f, kHalf - 300f);
                            float pz = Mathf.Clamp(res.m_RiverLineZ[inside], -kHalf + 300f, kHalf - 300f);
                            RandomMapState.LastBorderRiverShot = new[] { px, pz, yaw };
                            break;
                        }
                    }
                    // Sample up to 6 flowing river points outside ±kHalf (350 m .. 3500 m past the border).
                    float nextOut = 350f;
                    for (int i = 0; i < res.m_RiverLineX.Length && RandomMapState.LastBackdropRiverProbes.Count < 6; i++)
                    {
                        float x = res.m_RiverLineX[i], z = res.m_RiverLineZ[i];
                        float outside = Math.Max(Math.Abs(x) - kHalf, Math.Abs(z) - kHalf);
                        if (outside >= nextOut && outside <= 3500f && res.m_RiverLineSurface[i] > 0.3f)
                        {
                            RandomMapState.LastBackdropRiverProbes.Add(new[] { x, z, sea + res.m_RiverLineSurface[i] });
                            nextOut = outside + 550f;
                        }
                    }
                }
                float worstFill = -999f;
                foreach (PlannedNet net in res.m_Planned)
                {
                    if ((net.m_Kind != PlannedKind.Road && net.m_Kind != PlannedKind.Rail) || net.m_NaturalGround == null) continue;
                    for (int i = 0; i < net.Count && i < net.m_NaturalGround.Count; i++)
                    {
                        if (net.m_Mode[i] != 0 || net.m_UnderSea[i]) continue;
                        float fill = net.m_Y[i] - net.m_NaturalGround[i];
                        if (fill > worstFill)
                        {
                            worstFill = fill;
                            RandomMapState.LastWorstFillShot = new[] { net.m_X[i], net.m_Z[i] };
                        }
                    }
                }
#endif
            });
            bool heightmapsFailed = failedStages.Contains("heightmaps");
            if (!heightmapsFailed)
            {
                RandomMapCleanupSystem.s_SplatFrames = 0;
            }

            Step("record", () =>
            {
                string record = string.Format(CultureInfo.InvariantCulture, "{0}{4}, seed {1}, base map {2} ({3:yyyy-MM-dd HH:mm})",
                    res.m_Style == MapStyle.Surprise || res.m_Style == MapStyle.Custom ? $"{RandomMapMenu.StyleName(res.m_Style)} ({res.m_Recipe})" : RandomMapMenu.StyleName(res.m_Style),
                    pending.m_Seed, pending.m_TemplateName, DateTime.Now, res.m_Biome != null ? $", region {res.m_Biome.m_Name}" : "");
                if (!heightmapsFailed && settings != null)
                {
                    settings.LastMapRecord = record;
                    settings.LastSeed = pending.m_Seed;
                    settings.ApplyAndSave();
                }
                Mod.Log.Info($"Random map ready in {sw.ElapsedMilliseconds} ms: {record}. Land {res.m_LandFraction:P0}, starting area dry {res.m_StartAreaLandFraction:P0}.");
            });
            if (failedStages.Count > 0)
            {
                Mod.Log.Error($"Random map built with failed stages: {string.Join(", ", failedStages)}" +
                              (skippedStages.Count > 0 ? $" (skipped because of that: {string.Join(", ", skippedStages)})" : "") +
                              "; the city may show parts of the base map in those.");
            }
        }

#if DEV_BUILD
        // ------------------------------------------------------------------ self-test: forced failures

        /// <summary>The base map's entities before the load changed anything, and what the load then did.</summary>
        internal sealed class SafetyEvidence
        {
            public Entity[] m_BaseTrees, m_BaseWaterSources, m_BaseNets;
            /// <summary>Whether this load swaps the base map's nets (own connections, or the rebuild experiment).</summary>
            public bool m_ReplacesNets;
            /// <summary>Whether the place named by the line's fail= word was reached.</summary>
            public bool m_HookFired;
            public readonly List<string> m_Ran = new List<string>();
            public List<string> m_Failed, m_Skipped;
        }

        /// <summary>Of the last random map loaded; null if its load did not get to the first stage.</summary>
        internal static SafetyEvidence s_Safety;

        /// <summary>
        /// Throws when the self-test line says fail=<paramref name="at"/>: a stage's name, or one of the points just
        /// before something of the base map is replaced (trees-commit, nets-replace, water-replace).
        /// </summary>
        private static void ForcedFailure(string at)
        {
            if (RandomMapState.AutoTestFail != at)
            {
                return;
            }
            if (s_Safety != null)
            {
                s_Safety.m_HookFired = true;
            }
            throw new InvalidOperationException($"Test hook: forced failure at '{at}' (self-test fail={at}); this error is expected.");
        }

        private SafetyEvidence SnapshotBaseMap(List<string> failed, List<string> skipped)
        {
            var evidence = new SafetyEvidence { m_Failed = failed, m_Skipped = skipped };
            using (NativeArray<Entity> trees = m_TreeQuery.ToEntityArray(Allocator.Temp))
            {
                evidence.m_BaseTrees = trees.ToArray();
            }
            using (NativeArray<Entity> sources = m_WaterSourceQuery.ToEntityArray(Allocator.Temp))
            {
                evidence.m_BaseWaterSources = sources.ToArray();
            }
            var nets = new List<Entity>();
            using (NativeArray<Entity> edges = m_EdgeQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in edges)
                {
                    if (IsConnectionEdge(EntityManager, e))
                    {
                        nets.Add(e);
                    }
                }
            }
            evidence.m_BaseNets = nets.ToArray();
            return evidence;
        }

        /// <summary>A road, track, ship lane or power line of its own: what FindBaseConnections removes.</summary>
        internal static bool IsConnectionEdge(EntityManager em, Entity edge)
        {
            if (em.HasComponent<Owner>(edge))
            {
                return false;
            }
            Entity prefab = em.GetComponentData<PrefabRef>(edge).m_Prefab;
            return em.HasComponent<RoadData>(prefab) || em.HasComponent<TrackData>(prefab) ||
                   em.HasComponent<WaterwayData>(prefab) || em.HasComponent<PowerLineData>(prefab);
        }
#endif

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
                    float halfWidth = kDefaultNetHalfWidth;
                    bool onWater = waterway;
                    if (EntityManager.HasComponent<NetGeometryData>(prefab))
                    {
                        NetGeometryData geo = EntityManager.GetComponentData<NetGeometryData>(prefab);
                        if ((geo.m_Flags & Game.Net.GeometryFlags.Marker) != 0)
                        {
                            continue;
                        }
                        halfWidth = Math.Max(kMinNetHalfWidth, geo.m_DefaultWidth * 0.5f);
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
                    int steps = Math.Max(1, (int)Math.Ceiling(curve.m_Length / kNetSampleStep));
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
                            : em > kElevatedMargin ? ConstraintKind.Elevated
                            : em < -kElevatedMargin ? ConstraintKind.Tunnel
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
            try
            {
                m_TerrainSystem.ReplaceHeightmap(playable);
            }
            finally
            {
                UnityEngine.Object.Destroy(playable);
            }
        }

        /// <summary>
        /// Clears both playable snow (m_SnowHeights) and the world-backdrop snow-line lookup
        /// (m_snowHeightBackdropTextureFinal) inherited from the base map. Without this, a snowy base map such as
        /// Mountain Village or Verdant Vale smears snow across the backdrop of every random map (even Deserts) while
        /// leaving the new playable peaks bare.
        /// </summary>
        private void ResetSnow()
        {
            try
            {
                SnowSystem snow = World.GetOrCreateSystemManaged<SnowSystem>();
                if (snow == null || !snow.Loaded)
                {
                    return;
                }
                snow.DebugReset();
                RenderTexture backdropSnow = snow.SnowHeightBackdropTexture;
                if (backdropSnow != null && backdropSnow.IsCreated())
                {
                    using var cmd = new UnityEngine.Rendering.CommandBuffer { name = "RandomMapClearBackdropSnow" };
                    cmd.SetRenderTarget(backdropSnow);
                    cmd.ClearRenderTarget(false, true, Color.clear);
                    Graphics.ExecuteCommandBuffer(cmd);
                }
                if (snow.SnowDepth != null)
                {
                    Shader.SetGlobalTexture("_SnowMap", snow.SnowDepth);
                }
                Mod.Log.Info("  snow: cleared base-map playable and backdrop snow");
            }
            catch (Exception e)
            {
                Mod.Log.Warn(e, "  resetting base-map snow failed; backdrop snow may reflect the base map.");
            }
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

        private void WriteResources(GenResult res, float amount, double tFert, double tOre, double tOil, double tGround)
        {
            ushort[] fert = Calibrate(res.m_Fertility, ResourceTarget(tFert, amount) * res.m_FertilityScale, "fertile");
            ushort[] ore = Calibrate(res.m_Ore, ResourceTarget(tOre, amount), "ore");
            ushort[] oil = Calibrate(res.m_Oil, ResourceTarget(tOil, amount), "oil");
            ushort[] ground = Calibrate(res.m_GroundWater, ResourceTarget(tGround, amount) * res.m_GroundWaterScale, "groundwater");

            NativeArray<NaturalResourceCell> map = m_NaturalResourceSystem.GetMap(readOnly: false, out JobHandle deps);
            deps.Complete();
            bool wroteNat = map.Length == fert.Length;
            if (wroteNat)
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
                Mod.Log.Error($"  natural resource map is {map.Length} cells, expected {fert.Length}; " +
                              "the generated resources were NOT written — this map has the base map's resources.");
            }

            NativeArray<GroundWater> gw = m_GroundWaterSystem.GetMap(readOnly: false, out JobHandle deps2);
            deps2.Complete();
            bool wroteGw = gw.Length == ground.Length;
            if (wroteGw)
            {
                for (int i = 0; i < gw.Length; i++)
                {
                    short v = (short)Math.Min(ground[i], (ushort)kMaxResourceCell);
                    gw[i] = new GroundWater { m_Amount = v, m_Max = v, m_Polluted = 0 };
                }
            }
            else
            {
                Mod.Log.Error($"  groundwater map is {gw.Length} cells, expected {ground.Length}; " +
                              "the generated groundwater was NOT written — this map has the base map's.");
            }
            if (wroteNat || wroteGw)
            {
                Mod.Log.Info($"  resources written (x{amount:F1}): " +
                    (wroteNat ? $"fertile {Sum(fert):E2}, ore {Sum(ore):E2}, oil {Sum(oil):E2}" : "natural resources skipped") + ", " +
                    (wroteGw ? $"groundwater {Sum(ground):E2}" : "groundwater skipped"));
            }
        }

        private const double kMaxResourceCell = 10000.0;

        /// <summary>
        /// Total cell value a resource gets: the base map's total x the slider. A base map with (almost) none of a
        /// resource still gets half the typical vanilla amount (12 % of the map at full strength).
        /// </summary>
        private static double ResourceTarget(double baseTotal, float amount)
        {
            const double kTypical = 0.12 * 256 * 256 * kMaxResourceCell;
            return Math.Max(baseTotal, kTypical * 0.5) * amount;
        }

        /// <summary>Scales a 0..1 field to cell values (max 10000) whose sum hits the target.</summary>
        private static ushort[] Calibrate(float[] field, double target, string what)
        {
            double lo = 0, hi = 1e7;
            for (int iter = 0; iter < 40; iter++)
            {
                double k = 0.5 * (lo + hi);
                double total = 0;
                foreach (float v in field)
                {
                    total += Math.Min(kMaxResourceCell, v * k);
                }
                if (total < target) lo = k; else hi = k;
            }
            var result = new ushort[field.Length];
            double sum = 0;
            for (int i = 0; i < field.Length; i++)
            {
                result[i] = (ushort)Math.Min(kMaxResourceCell, field[i] * lo);
                sum += result[i];
            }
            if (sum < target * 0.95)
            {
                // Cells saturate at 10000: the field cannot reach the requested total at any scale.
                Mod.Log.Warn($"  {what} calibration saturated at {sum:E2} of target {target:E2}");
            }
            return result;
        }

        private static double Sum(ushort[] values)
        {
            double s = 0;
            foreach (ushort v in values) s += v;
            return s;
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

#if DEV_BUILD
        /// <summary>What the last region asked for, for the self-test; null without a region.</summary>
        internal static string s_ExpectClimate, s_ExpectGround;
#endif

        /// <summary>Switches the set and lets the game refresh which climate-bound decorations may spawn.</summary>
        internal static void SetGroundSet(TerrainMaterialSystem tms, Entity set)
        {
            tms.currentTerrainRenderSettings = set;
            Traverse.Create(tms).Field("m_SpawnableFilterDirty").SetValue(true);
        }

        /// <summary>
        /// Gives the city the generator's starting tiles instead of the base map's. The game unlocked the base map's
        /// list at load (MapTileSystem.PostDeserialize removes Native), so those get Native back, the chosen ones lose
        /// it, and the list is replaced (the tile purchase screen and city boundary read it). The start camera moves
        /// there too.
        /// </summary>
        private void MoveStartingTiles(GenResult res)
        {
            if (res.m_StartTiles == null || res.m_StartTiles.Length == 0)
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

            if (res.m_StartCentre == null || res.m_StartCentre.Length < 2)
            {
                return;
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

        /// <summary>
        /// Writes Track 3b (<see cref="Flags.PaintedSurfaces"/>) terrain surface weights into CS2's native
        /// m_UserSplatmap (4096x4096) and m_UserSplatmapWorld (1024x1024) RenderTextures using CS2's exact
        /// PaintDither R8G8_UNorm nibble layout. Saved natively with the city; falls back to clearing on error.
        /// </summary>
        private void ApplyPaintedSurfaces(GenResult res)
        {
            var sw = Stopwatch.StartNew();
            Texture2D playTex = null;
            Texture2D worldTex = null;
            try
            {
                RenderTexture rt = s_UserSplatmap(m_TerrainMaterialSystem);
                if (rt == null)
                {
                    ClearPaintedTextures();
                    return;
                }
                int dstW = rt.width;
                int dstH = rt.height;
                int srcN = res.m_SurfaceSplatResolution;
                byte[] src = res.m_SurfaceSplat;
                if (dstW <= 0 || dstH <= 0 || srcN <= 0 || src.Length != srcN * srcN * 4)
                {
                    ClearPaintedTextures();
                    return;
                }

                // Bilinear upsample 1024x1024x4 -> dstW x dstH R8G8_UNorm with CS2's PaintDither checkerboard.
                var raw = new byte[dstW * dstH * 2];
                float sxScale = (float)srcN / dstW;
                float szScale = (float)srcN / dstH;
                Parallel.For(0, dstH, z =>
                {
                    float fz = (z + 0.5f) * szScale - 0.5f;
                    int z0 = (int)Math.Floor(fz);
                    float tz = fz - z0;
                    int z1 = z0 + 1;
                    if (z0 < 0) z0 = 0; else if (z0 >= srcN) z0 = srcN - 1;
                    if (z1 < 0) z1 = 0; else if (z1 >= srcN) z1 = srcN - 1;
                    int r0 = z0 * srcN;
                    int r1 = z1 * srcN;
                    int dstRow = z * dstW;
                    const float inv255 = 15f / 255f;

                    for (int x = 0; x < dstW; x++)
                    {
                        float fx = (x + 0.5f) * sxScale - 0.5f;
                        int x0 = (int)Math.Floor(fx);
                        float tx = fx - x0;
                        int x1 = x0 + 1;
                        if (x0 < 0) x0 = 0; else if (x0 >= srcN) x0 = srcN - 1;
                        if (x1 < 0) x1 = 0; else if (x1 >= srcN) x1 = srcN - 1;

                        int o00 = (r0 + x0) * 4;
                        int o10 = (r0 + x1) * 4;
                        int o01 = (r1 + x0) * 4;
                        int o11 = (r1 + x1) * 4;
                        float w00 = (1f - tx) * (1f - tz);
                        float w10 = tx * (1f - tz);
                        float w01 = (1f - tx) * tz;
                        float w11 = tx * tz;

                        float dither = ((x + z) & 1) != 0 ? 0.25f : 0.75f;
                        int q1 = (int)((src[o00] * w00 + src[o10] * w10 + src[o01] * w01 + src[o11] * w11) * inv255 + dither);
                        int q2 = (int)((src[o00 + 1] * w00 + src[o10 + 1] * w10 + src[o01 + 1] * w01 + src[o11 + 1] * w11) * inv255 + dither);
                        int q3 = (int)((src[o00 + 2] * w00 + src[o10 + 2] * w10 + src[o01 + 2] * w01 + src[o11 + 2] * w11) * inv255 + dither);
                        int q4 = (int)((src[o00 + 3] * w00 + src[o10 + 3] * w10 + src[o01 + 3] * w01 + src[o11 + 3] * w11) * inv255 + dither);
                        if (q1 < 0) q1 = 0; else if (q1 > 15) q1 = 15;
                        if (q2 < 0) q2 = 0; else if (q2 > 15) q2 = 15;
                        if (q3 < 0) q3 = 0; else if (q3 > 15) q3 = 15;
                        if (q4 < 0) q4 = 0; else if (q4 > 15) q4 = 15;

                        int o = (dstRow + x) * 2;
                        raw[o] = (byte)((q2 << 4) | q1);
                        raw[o + 1] = (byte)((q4 << 4) | q3);
                    }
                });

                playTex = new Texture2D(dstW, dstH, GraphicsFormat.R8G8_UNorm, TextureCreationFlags.DontInitializePixels | TextureCreationFlags.DontUploadUponCreate)
                {
                    name = "RandomMapUserSplat",
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                };
                NativeArray<byte>.Copy(raw, playTex.GetRawTextureData<byte>());
                playTex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                if (!rt.IsCreated())
                {
                    rt.Create();
                }
                Graphics.CopyTexture(playTex, rt);

                RenderTexture rtWorld = s_UserSplatmapWorld(m_TerrainMaterialSystem);
                bool wroteWorld = false;
                if (rtWorld != null && res.m_WorldSurfaceSplat != null && res.m_WorldSurfaceSplat.Length == rtWorld.width * rtWorld.height * 2)
                {
                    worldTex = new Texture2D(rtWorld.width, rtWorld.height, GraphicsFormat.R8G8_UNorm, TextureCreationFlags.DontInitializePixels | TextureCreationFlags.DontUploadUponCreate)
                    {
                        name = "RandomMapUserSplatWorld",
                        hideFlags = HideFlags.HideAndDontSave,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp,
                    };
                    NativeArray<byte>.Copy(res.m_WorldSurfaceSplat, worldTex.GetRawTextureData<byte>());
                    worldTex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                    if (!rtWorld.IsCreated())
                    {
                        rtWorld.Create();
                    }
                    Graphics.CopyTexture(worldTex, rtWorld);
                    wroteWorld = true;
                }
                else
                {
                    rtWorld?.Release();
                }

                m_TerrainMaterialSystem.ForceUpdateWholeSplatmap();
                Mod.Log.Info($"  painted surfaces: wrote {dstW}x{dstH} playable splat" +
                             (wroteWorld ? $" + {rtWorld.width}x{rtWorld.height} world splat" : "") +
                             $" ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception e)
            {
                Mod.Log.Warn(e, "  applying painted ground textures failed; clearing painted textures instead.");
                ClearPaintedTextures();
            }
            finally
            {
                if (playTex != null) UnityEngine.Object.Destroy(playTex);
                if (worldTex != null) UnityEngine.Object.Destroy(worldTex);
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

#if DEV_BUILD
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
            int mouthCount = 0;
            foreach (CreekInfo ci in res.m_CreekInfos)
            {
                if (ci.m_X == null || ci.m_X.Length < 4 || mouthCount >= 8) continue;
                int last = ci.m_X.Length - 1;
                if (last >= ci.m_Wet) continue; // skip sea-drained lower stretches near ocean
                int kMouth = Math.Max(0, last - 1);
                checks.Add(new CheckPoint { m_Kind = CheckKind.CreekMouth, m_X = ci.m_X[kMouth], m_Z = ci.m_Z[kMouth], m_Y = sea + ci.m_Surf[kMouth] });
                mouthCount++;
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
#endif

        private static float SampleHeights(GenResult res, float x, float z) => res.SampleHeight(x, z);

        private static ulong HashFloats(float[] a) => FnvHash.HashFloats(a);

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
                string name = "RandomMap-request-" + GenRequest.SanitizeBaseName(pending.m_TemplateName) + ".tsv";
                File.WriteAllText(Path.Combine(dir, name), sb.ToString());
            }
            catch (Exception e)
            {
                Mod.Log.Warn(e, "  could not write the request dump.");
            }
        }
    }
}
