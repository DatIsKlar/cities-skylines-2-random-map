#if DEV_BUILD
using System.Collections.Generic;
#endif
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Rendering;
using Game.SceneFlow;
using Game.Tools;
using Unity.Entities;
using UnityEngine;

namespace RandomMap.Systems
{
    /// <summary>
    /// Removes the build orders (CreationDefinition) the load system made, a few frames after a random map's city is
    /// up and the game has built the nets, and has the ground texture redrawn once the new water is in. Idle otherwise.
    /// Everything pending belongs to the city being loaded when it was set; the next load or unload drops it.
    /// </summary>
    public partial class RandomMapCleanupSystem : GameSystemBase
    {
        // Shared log-prefix constants also checked by RandomMapAutoTestReload.kDelayedWork (GAM12/XFL5):
        // do not reword without updating the reload check.
        internal const string kLogCleanup = "cleanup:";
        internal const string kLogGroundRedrawn = "ground texture redrawn";
        internal const string kLogClimateAgain = "climate set again";
        internal const string kLogGroundAgain = "ground textures set again";
        internal const string kLogCameraSet = "camera set";

        /// <summary>Counts city loads and unloads (the main menu is one), so pending work can name its city.</summary>
        private static int s_Load;

        /// <summary>The <see cref="s_Load"/> the build-order countdown was started in.</summary>
        private static int s_ArmedLoad;

        /// <summary>Frames to wait after a load before the build orders it made are cleaned up.</summary>
        private const int kBuildOrderFrames = 5;

        /// <summary>Frames until the build orders are cleaned up; -1 when idle. Set through <see cref="ArmCleanup"/>.</summary>
        private static int s_FramesToWait = -1;

        /// <summary>Frames since a random map came up, while ground-texture refreshes are due; -1 when idle.</summary>
        public static int s_SplatFrames = -1;

        /// <summary>
        /// When to redraw the whole ground texture (grass, sand, rock depend on the water). The game draws it once at
        /// load, before the new water is in, then fixes one 1/1024 square every 8 frames, so the map turned green in
        /// bands over minutes.
        /// </summary>
        private static readonly int[] kSplatRefreshFrames = { 30, 150, 600, 1800 };
        private const int kReapplyFirstFrame = 2;
        private const int kReapplyLastFrame = 30;
        private static bool IsReapplyFrame(int frame) => frame == kReapplyFirstFrame || frame == kReapplyLastFrame;

        /// <summary>
        /// Where the camera should look when a map with chosen starting tiles comes up. Some base maps put their own
        /// start view back after load, so it is applied again 2 and 30 frames after loading.
        /// </summary>
        public static Vector3? s_CameraPivot;

        /// <summary>The climate a region switched the city to, checked again 2 and 30 frames after load; Null when none.</summary>
        public static Entity s_Climate = Entity.Null;

        /// <summary>The terrain texture set a region chose, checked again 2 and 30 frames after load; Null when none.</summary>
        public static Entity s_GroundSet = Entity.Null;

        private TerrainMaterialSystem m_TerrainMaterialSystem;
        private CameraUpdateSystem m_CameraUpdateSystem;
        private EntityQuery m_LeftoverQuery;
        private EntityQuery m_NewNetQuery;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_TerrainMaterialSystem = World.GetOrCreateSystemManaged<TerrainMaterialSystem>();
            m_CameraUpdateSystem = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
            m_LeftoverQuery = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(), ComponentType.Exclude<Updated>());
            // Nets the mod built: a brand-new city has no player nets yet, so every top-level node or edge without
            // Native is ours (base maps mark all of theirs Native).
            m_NewNetQuery = GetEntityQuery(new EntityQueryDesc
            {
                Any = new[] { ComponentType.ReadOnly<Game.Net.Edge>(), ComponentType.ReadOnly<Game.Net.Node>() },
                None = new[]
                {
                    ComponentType.ReadOnly<Native>(), ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Temp>(),
                },
            });
        }

        /// <summary>Starts the countdown for the city being loaded now: build orders were just made in it.</summary>
        public static void ArmCleanup()
        {
            s_ArmedLoad = s_Load;
            s_FramesToWait = kBuildOrderFrames;
        }

        /// <summary>
        /// The game raises this before it reads in any city, new or saved, and before the main menu; so before
        /// RandomMapLoadSystem (Deserialize phase) sets anything for a new random map. Whatever an earlier city left
        /// pending is dropped: applied later it would mark the player's own roads map-provided, destroy their build
        /// orders, or change climate, ground textures and camera.
        /// </summary>
        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            s_Load++;
            s_FramesToWait = -1;
            s_SplatFrames = -1;
            s_CameraPivot = null;
            s_Climate = Entity.Null;
            s_GroundSet = Entity.Null;
        }

#if DEV_BUILD
        /// <summary>
        /// Self-test "holdcleanup": while set, nothing pending is counted down or applied, so it is all still pending
        /// when the test saves the city and loads it again. <see cref="OnGamePreload"/> still drops it.
        /// </summary>
        internal static bool s_DevHold;

        /// <summary>Self-test: what is still pending, by name; empty when nothing is.</summary>
        internal static List<string> DevPending()
        {
            var pending = new List<string>();
            if (s_FramesToWait >= 0) pending.Add("build-order countdown");
            if (s_SplatFrames >= 0) pending.Add("ground redraws");
            if (s_Climate != Entity.Null) pending.Add("climate");
            if (s_GroundSet != Entity.Null) pending.Add("ground set");
            if (s_CameraPivot.HasValue) pending.Add("camera");
            return pending;
        }

#endif
        protected override void OnUpdate()
        {
            if (GameManager.instance.isGameLoading)
            {
                return;
            }
#if DEV_BUILD
            if (s_DevHold)
            {
                return;
            }
#endif
            if (s_SplatFrames >= 0)
            {
                s_SplatFrames++;
                if (System.Array.IndexOf(kSplatRefreshFrames, s_SplatFrames) >= 0)
                {
                    m_TerrainMaterialSystem.ForceUpdateWholeSplatmap();
                    Mod.Log.Info($"{kLogGroundRedrawn} ({s_SplatFrames} frames after load)");
                }
                if (s_Climate != Entity.Null && IsReapplyFrame(s_SplatFrames))
                {
                    var climate = World.GetOrCreateSystemManaged<Game.Simulation.ClimateSystem>();
                    if (climate.currentClimate != s_Climate)
                    {
                        climate.currentClimate = s_Climate;
                        Mod.Log.Info($"{kLogClimateAgain} ({s_SplatFrames} frames after load): the game had changed it back");
                    }
                    if (s_SplatFrames == kReapplyLastFrame)
                    {
                        s_Climate = Entity.Null;
                    }
                }
                if (s_GroundSet != Entity.Null && IsReapplyFrame(s_SplatFrames))
                {
                    if (m_TerrainMaterialSystem.currentTerrainRenderSettings != s_GroundSet)
                    {
                        RandomMapLoadSystem.SetGroundSet(m_TerrainMaterialSystem, s_GroundSet);
                        Mod.Log.Info($"{kLogGroundAgain} ({s_SplatFrames} frames after load): the game had changed them back");
                    }
                    if (s_SplatFrames == kReapplyLastFrame)
                    {
                        s_GroundSet = Entity.Null;
                    }
                }
                if (s_CameraPivot.HasValue && IsReapplyFrame(s_SplatFrames))
                {
                    if (m_CameraUpdateSystem.gamePlayController != null)
                    {
                        m_CameraUpdateSystem.gamePlayController.pivot = s_CameraPivot.Value;
                        Mod.Log.Info($"{kLogCameraSet} to the starting area ({s_SplatFrames} frames after load)");
                    }
                    if (s_SplatFrames == kReapplyLastFrame)
                    {
                        s_CameraPivot = null;
                    }
                }
                if (s_SplatFrames >= kSplatRefreshFrames[kSplatRefreshFrames.Length - 1])
                {
                    s_SplatFrames = -1;
                }
            }
            if (s_FramesToWait < 0 || s_ArmedLoad != s_Load)
            {
                return;
            }
            if (s_FramesToWait-- > 0)
            {
                return;
            }
            int count = m_LeftoverQuery.CalculateEntityCount();
            EntityManager.DestroyEntity(m_LeftoverQuery);
            // Map-provided nets cost no upkeep (NetUpkeepSystem skips Native); GenerateEdgesSystem does not set it, so
            // the mod's connections get it here.
            int nets = m_NewNetQuery.CalculateEntityCount();
            EntityManager.AddComponent<Native>(m_NewNetQuery);
            Mod.Log.Info($"{kLogCleanup} removed {count} used build orders, marked {nets} new nodes and edges as map-provided.");
        }
    }
}
