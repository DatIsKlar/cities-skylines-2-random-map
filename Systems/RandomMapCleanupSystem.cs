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
    /// </summary>
    public partial class RandomMapCleanupSystem : GameSystemBase
    {
        public static int s_FramesToWait = -1;

        /// <summary>Frames since a random map came up, while ground-texture refreshes are due; -1 when idle.</summary>
        public static int s_SplatFrames = -1;

        /// <summary>
        /// When to redraw the whole ground texture (grass, sand, rock depend on the water). The game draws it once at
        /// load, before the new water is in, then fixes one 1/1024 square every 8 frames, so the map turned green in
        /// bands over minutes.
        /// </summary>
        private static readonly int[] kSplatRefreshFrames = { 30, 150, 600, 1800 };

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

        protected override void OnUpdate()
        {
            if (GameManager.instance.isGameLoading)
            {
                return;
            }
            if (s_SplatFrames >= 0)
            {
                s_SplatFrames++;
                if (System.Array.IndexOf(kSplatRefreshFrames, s_SplatFrames) >= 0)
                {
                    m_TerrainMaterialSystem.ForceUpdateWholeSplatmap();
                    Mod.Log.Info($"ground texture redrawn ({s_SplatFrames} frames after load)");
                }
                if (s_Climate != Entity.Null && (s_SplatFrames == 2 || s_SplatFrames == 30))
                {
                    var climate = World.GetOrCreateSystemManaged<Game.Simulation.ClimateSystem>();
                    if (climate.currentClimate != s_Climate)
                    {
                        climate.currentClimate = s_Climate;
                        Mod.Log.Info($"climate set again ({s_SplatFrames} frames after load): the game had changed it back");
                    }
                    if (s_SplatFrames == 30)
                    {
                        s_Climate = Entity.Null;
                    }
                }
                if (s_GroundSet != Entity.Null && (s_SplatFrames == 2 || s_SplatFrames == 30))
                {
                    if (m_TerrainMaterialSystem.currentTerrainRenderSettings != s_GroundSet)
                    {
                        RandomMapLoadSystem.SetGroundSet(m_TerrainMaterialSystem, s_GroundSet);
                        Mod.Log.Info($"ground textures set again ({s_SplatFrames} frames after load): the game had changed them back");
                    }
                    if (s_SplatFrames == 30)
                    {
                        s_GroundSet = Entity.Null;
                    }
                }
                if (s_CameraPivot.HasValue && (s_SplatFrames == 2 || s_SplatFrames == 30) && m_CameraUpdateSystem.gamePlayController != null)
                {
                    m_CameraUpdateSystem.gamePlayController.pivot = s_CameraPivot.Value;
                    Mod.Log.Info($"camera set to the starting area ({s_SplatFrames} frames after load)");
                    if (s_SplatFrames == 30)
                    {
                        s_CameraPivot = null;
                    }
                }
                if (s_SplatFrames >= kSplatRefreshFrames[kSplatRefreshFrames.Length - 1])
                {
                    s_SplatFrames = -1;
                }
            }
            if (s_FramesToWait < 0)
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
            Mod.Log.Info($"cleanup: removed {count} used build orders, marked {nets} new nodes and edges as map-provided.");
        }
    }
}
