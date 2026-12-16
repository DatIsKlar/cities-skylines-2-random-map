using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using RandomMap.Generation;
using Unity.Mathematics;
using Edge = Game.Net.Edge;

namespace RandomMap.Systems
{
    /// <summary>
    /// Stage 2 groundwork: removing the base map's outside-connection nets and building nets from code. A net is built
    /// the way UpgradeDeletedSystem builds sub-nets: a CreationDefinition with CreationFlags.Permanent plus a
    /// NetCourse, which GenerateNodesSystem / GenerateEdgesSystem turn into nodes and edges next frame. Nodes on the
    /// map edge get Game.Net.OutsideConnection automatically, and the prefab's RequireOutsideConnection sub-objects
    /// add the markers. Deleting works like ApplyNetSystem for a bulldozed net: Deleted on the edge and its nodes.
    /// Nothing is deleted before every replacement has been ordered, so an error on the way leaves the base map's nets.
    /// </summary>
    public partial class RandomMapLoadSystem
    {
        public struct NetRecord
        {
            public Entity m_Prefab;
            public Bezier4x3 m_Curve;
            public float2 m_StartElevation, m_EndElevation, m_Elevation;
            public string m_Kind;
        }

        /// <summary>What <see cref="ReplaceBaseConnections"/> will delete, and what to log once it has.</summary>
        private struct BaseRemoval
        {
            public List<NetRecord> m_Records;
            public NativeList<Entity> m_Delete;
            public string m_PylonReport, m_Report;
        }

        /// <summary>
        /// Finds every road, track, ship lane and power line of the base map (edges and the nodes only they use) and
        /// what goes with them, and records what they were, for rebuilding or logging. Changes nothing.
        /// </summary>
        private BaseRemoval FindBaseConnections()
        {
            var records = new List<NetRecord>();
            var edgesToDelete = new HashSet<Entity>();
            var nodes = new HashSet<Entity>();
            var kinds = new Dictionary<string, int>();
            using (NativeArray<Entity> edges = m_EdgeQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in edges)
                {
                    if (EntityManager.HasComponent<Owner>(e))
                    {
                        continue;
                    }
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                    string kind = EntityManager.HasComponent<RoadData>(prefab) ? "road"
                        : EntityManager.HasComponent<TrackData>(prefab) ? "track"
                        : EntityManager.HasComponent<WaterwayData>(prefab) ? "ship lane"
                        : EntityManager.HasComponent<PowerLineData>(prefab) ? "power line"
                        : null;
                    if (kind == null)
                    {
                        continue;
                    }
                    Edge edge = EntityManager.GetComponentData<Edge>(e);
                    records.Add(new NetRecord
                    {
                        m_Prefab = prefab,
                        m_Curve = EntityManager.GetComponentData<Curve>(e).m_Bezier,
                        m_StartElevation = ElevationPair(edge.m_Start),
                        m_EndElevation = ElevationPair(edge.m_End),
                        m_Elevation = ElevationPair(e),
                        m_Kind = kind,
                    });
                    edgesToDelete.Add(e);
                    nodes.Add(edge.m_Start);
                    nodes.Add(edge.m_End);
                    string name = kind + " " + m_PrefabSystem.GetPrefabName(prefab);
                    kinds.TryGetValue(name, out int n);
                    kinds[name] = n + 1;
                }
            }

            int nativeEdges = 0, ocNodes = 0, nativeNodes = 0;
            foreach (Entity e in edgesToDelete)
            {
                if (EntityManager.HasComponent<Native>(e)) nativeEdges++;
            }
            foreach (Entity node in nodes)
            {
                if (EntityManager.HasComponent<Game.Net.OutsideConnection>(node)) ocNodes++;
                if (EntityManager.HasComponent<Native>(node)) nativeNodes++;
            }
            int ocObjects = GetEntityQuery(ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), ComponentType.Exclude<Deleted>()).CalculateEntityCount();
            Mod.Log.Info($"  base connections before removal: {nativeEdges} of {edgesToDelete.Count} edges and {nativeNodes} of {nodes.Count} nodes map-provided (Native), " +
                         $"{ocNodes} outside-connection nodes, {ocObjects} connection objects in the city");

            var deleteList = new NativeList<Entity>(edgesToDelete.Count + nodes.Count, Allocator.Temp);
            foreach (Entity e in edgesToDelete)
            {
                deleteList.Add(e);
            }
            int keptNodes = 0;
            foreach (Entity node in nodes)
            {
                bool onlyOurs = true;
                if (EntityManager.HasBuffer<ConnectedEdge>(node))
                {
                    DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, isReadOnly: true);
                    for (int i = 0; i < connected.Length; i++)
                    {
                        if (!edgesToDelete.Contains(connected[i].m_Edge))
                        {
                            onlyOurs = false;
                            break;
                        }
                    }
                }
                if (onlyOurs)
                {
                    deleteList.Add(node);
                }
                else
                {
                    keptNodes++;
                }
            }
            // Ownerless objects on those nets (a roundabout on a highway node) would be left standing in a field.
            var deletedNets = new HashSet<Entity>();
            foreach (Entity e in deleteList)
            {
                deletedNets.Add(e);
            }
            int attached = 0;
            using (EntityQuery q = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Objects.Attached>() },
                None = new[] { ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            }))
            using (NativeArray<Entity> objects = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity o in objects)
                {
                    if (deletedNets.Contains(EntityManager.GetComponentData<Game.Objects.Attached>(o).m_Parent))
                    {
                        deleteList.Add(o);
                        attached++;
                    }
                }
            }
            // Objects owned by a removed base net (power-line pylons are sub-objects of the line's nodes and edges,
            // lamps and signs likewise) are removed with it so none is left standing where the new connections run.
            // Only owners from deletedNets qualify; this query excludes Edge/Node so entries are disjoint from deleteList.
            int owned = 0, pylons = 0;
            using (EntityQuery q = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Node>() },
            }))
            using (NativeArray<Entity> objects = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity o in objects)
                {
                    if (!deletedNets.Contains(EntityManager.GetComponentData<Owner>(o).m_Owner))
                    {
                        continue;
                    }
                    deleteList.Add(o);
                    owned++;
                    string pn = m_PrefabSystem.GetPrefabName(EntityManager.GetComponentData<PrefabRef>(o).m_Prefab);
                    if (pn != null && pn.IndexOf("pylon", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        pylons++;
                    }
                }
            }
            var parts = new List<string>();
            foreach (var kv in kinds)
            {
                parts.Add($"{kv.Key} x{kv.Value}");
            }
            return new BaseRemoval
            {
                m_Records = records,
                m_Delete = deleteList,
                m_PylonReport = $"  removed {pylons} base pylons ({owned} objects owned by the removed base nets in all)",
                m_Report = $"  connections removed: {edgesToDelete.Count} edges, {nodes.Count - keptNodes} nodes ({keptNodes} shared nodes kept), {attached} objects on them: " +
                           string.Join(", ", parts),
            };
        }

        /// <summary>
        /// Orders the nets recorded in <paramref name="ecb"/>, then deletes the base map's. Call it only with every
        /// order recorded. Both take effect before the game next updates, so the new nets are built with the old ones
        /// already gone.
        /// </summary>
        private void ReplaceBaseConnections(EntityCommandBuffer ecb, BaseRemoval removal)
        {
#if DEV_BUILD
            ForcedFailure("nets-replace");
#endif
            ecb.Playback(EntityManager);
            RandomMapCleanupSystem.ArmCleanup();
            EntityManager.AddComponent<Deleted>(removal.m_Delete.AsArray());
            Mod.Log.Info(removal.m_PylonReport);
            Mod.Log.Info(removal.m_Report);
        }

        private float2 ElevationPair(Entity e)
        {
            return EntityManager.HasComponent<Game.Net.Elevation>(e)
                ? EntityManager.GetComponentData<Game.Net.Elevation>(e).m_Elevation
                : float2.zero;
        }

        /// <summary>Orders one net piece: the game builds it on the next frame.</summary>
        private void BuildNet(EntityCommandBuffer ecb, Entity prefab, Bezier4x3 curve, float2 startElevation, float2 endElevation, float2 elevation, int seed)
        {
            Entity e = ecb.CreateEntity();
            ecb.AddComponent(e, new CreationDefinition
            {
                m_Prefab = prefab,
                m_RandomSeed = seed,
                m_Flags = CreationFlags.Permanent,
            });
            ecb.AddComponent(e, default(Updated));
            var course = new NetCourse
            {
                m_Curve = curve,
                m_Elevation = elevation,
                m_Length = MathUtils.Length(curve),
                m_FixedIndex = -1,
            };
            course.m_StartPosition.m_Position = curve.a;
            course.m_StartPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(curve));
            course.m_StartPosition.m_CourseDelta = 0f;
            course.m_StartPosition.m_Elevation = startElevation;
            course.m_StartPosition.m_ParentMesh = -1;
            course.m_StartPosition.m_Flags = CoursePosFlags.IsFirst;
            course.m_EndPosition.m_Position = curve.d;
            course.m_EndPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(curve));
            course.m_EndPosition.m_CourseDelta = 1f;
            course.m_EndPosition.m_Elevation = endElevation;
            course.m_EndPosition.m_ParentMesh = -1;
            course.m_EndPosition.m_Flags = CoursePosFlags.IsLast;
            ecb.AddComponent(e, course);
        }

        /// <summary>
        /// Replaces the base map's connections with the planned ones. Each polyline becomes a chain of net pieces
        /// (Catmull-Rom tangents, so it is smooth); a point's elevation is its height above the final ground, which
        /// makes the game pick bridge, ground or tunnel pieces. At-grade points take the final ground height exactly.
        /// Returns true when nothing could be built and the base map's connections were kept.
        /// </summary>
        private bool BuildPlannedConnections(GenResult res)
        {
            BaseRemoval removal = FindBaseConnections();
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            try
            {
                // A four-lane highway to the map edge, like the vanilla maps' connections; city roads only as a fallback.
                Entity road = FindPrefab("RoadPrefab", "Highway Twoway - 4 lanes", "Large Road Divided", "Large Road", "Medium Road Divided", "Medium Road");
                Entity rail = FindPrefab("TrackPrefab", "Double Train Track");
                Entity ship = FindPrefab("WaterwayPrefab", "Wide Seaway", "Medium Seaway");
                Entity power = FindPrefab("PowerLinePrefab", "High-voltage Line");
                // Fall back on whatever the base map used.
                foreach (NetRecord r in removal.m_Records)
                {
                    if (rail == Entity.Null && r.m_Kind == "track") rail = r.m_Prefab;
                    if (ship == Entity.Null && r.m_Kind == "ship lane") ship = r.m_Prefab;
                    if (power == Entity.Null && r.m_Kind == "power line") power = r.m_Prefab;
                    if (road == Entity.Null && r.m_Kind == "road") road = r.m_Prefab;
                }

                int seed = 1;
                var built = new List<string>();
                foreach (PlannedNet net in res.m_Planned)
                {
                    Entity prefab = net.m_Kind == PlannedKind.Road ? road
                        : net.m_Kind == PlannedKind.Rail ? rail
                        : net.m_Kind == PlannedKind.Ship ? ship
                        : power;
                    if (prefab == Entity.Null || net.Count < 2)
                    {
                        Mod.Log.Error($"  planned {net.m_Kind} connection NOT built ({(prefab == Entity.Null ? "no prefab for it" : "too few points")}); " +
                                      "that outside connection is missing on this map");
                        continue;
                    }
                    int count = net.Count;
                    var pos = new float3[count];
                    var elev = new float[count];
                    int bridges = 0, tunnels = 0;
                    for (int i = 0; i < count; i++)
                    {
                        float ground = SampleHeights(res, net.m_X[i], net.m_Z[i]);
                        float y = net.m_Y[i];
                        float e;
                        if (net.m_Kind == PlannedKind.Ship)
                        {
                            e = 0f;
                        }
                        else if (net.m_Kind == PlannedKind.Power || net.m_Mode[i] == 0)
                        {
                            y = ground;
                            e = 0f;
                        }
                        else
                        {
                            // Bridge or tunnel by the planned mode, measured against the final ground.
                            e = y - ground;
                            if (net.m_Mode[i] > 0) bridges++; else tunnels++;
                        }
                        pos[i] = new float3(net.m_X[i], y, net.m_Z[i]);
                        elev[i] = e;
                    }
                    for (int i = 0; i + 1 < count; i++)
                    {
                        float3 t0 = (pos[Math.Min(i + 1, count - 1)] - pos[Math.Max(i - 1, 0)]) * (i == 0 ? 1f : 0.5f);
                        float3 t1 = (pos[Math.Min(i + 2, count - 1)] - pos[i]) * (i + 2 >= count ? 1f : 0.5f);
                        var curve = new Bezier4x3(pos[i], pos[i] + t0 / 3f, pos[i + 1] - t1 / 3f, pos[i + 1]);
                        float em = 0.5f * (elev[i] + elev[i + 1]);
                        BuildNet(ecb, prefab, curve, new float2(elev[i]), new float2(elev[i + 1]), new float2(em), seed++);
                    }
                    built.Add($"{net.m_Kind} {m_PrefabSystem.GetPrefabName(prefab)}: {count - 1} pieces, {bridges} bridge / {tunnels} tunnel points");
                }
                // An empty plan counts too: deleting every base connection and building none leaves a map with no way in.
                if (built.Count == 0)
                {
                    Mod.Log.Error("  no planned connections could be built; keeping the base map's connections");
                    return true;
                }
                ReplaceBaseConnections(ecb, removal);
                Mod.Log.Info("  own connections ordered: " + string.Join("; ", built));
                return false;
            }
            finally
            {
                ecb.Dispose();
                if (removal.m_Delete.IsCreated) removal.m_Delete.Dispose();
            }
        }

        private Entity FindPrefab(string type, params string[] names)
        {
            foreach (string name in names)
            {
                if (m_PrefabSystem.TryGetPrefab(new PrefabID(type, name), out PrefabBase prefab))
                {
                    return m_PrefabSystem.GetEntity(prefab);
                }
            }
            Mod.Log.Warn($"  none of {type} {string.Join(" / ", names)} found");
            return Entity.Null;
        }

#if DEV_BUILD
        /// <summary>Test: delete the base map's connections and order identical ones from code.</summary>
        private void RebuildBaseConnectionsExperiment()
        {
            BaseRemoval removal = FindBaseConnections();
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            try
            {
                int seed = 12345;
                foreach (NetRecord r in removal.m_Records)
                {
                    BuildNet(ecb, r.m_Prefab, r.m_Curve, r.m_StartElevation, r.m_EndElevation, r.m_Elevation, seed++);
                }
                ReplaceBaseConnections(ecb, removal);
                Mod.Log.Info($"  connections re-ordered from code: {removal.m_Records.Count} net pieces (experiment)");
            }
            finally
            {
                ecb.Dispose();
                if (removal.m_Delete.IsCreated) removal.m_Delete.Dispose();
            }
        }
#endif
    }
}
