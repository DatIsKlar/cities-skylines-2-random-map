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

        /// <summary>
        /// Deletes every road, track, ship lane and power line of the base map (edges and the nodes only they use) and
        /// returns what they were, for rebuilding or logging.
        /// </summary>
        private List<NetRecord> RemoveBaseConnections()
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
                        m_StartElevation = Elevation2(edge.m_Start),
                        m_EndElevation = Elevation2(edge.m_End),
                        m_Elevation = Elevation2(e),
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
            EntityManager.AddComponent<Deleted>(deleteList.AsArray());
            deleteList.Dispose();

            var parts = new List<string>();
            foreach (var kv in kinds)
            {
                parts.Add($"{kv.Key} x{kv.Value}");
            }
            Mod.Log.Info($"  connections removed: {edgesToDelete.Count} edges, {nodes.Count - keptNodes} nodes ({keptNodes} shared nodes kept), {attached} objects on them: " +
                         string.Join(", ", parts));
            return records;
        }

        private float2 Elevation2(Entity e)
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
        /// </summary>
        private void BuildPlannedConnections(GenResult res)
        {
            List<NetRecord> removed = RemoveBaseConnections();
            // A four-lane highway to the map edge, like the vanilla maps' connections; city roads only as a fallback.
            Entity road = FindPrefab("RoadPrefab", "Highway Twoway - 4 lanes", "Large Road Divided", "Large Road", "Medium Road Divided", "Medium Road");
            Entity rail = FindPrefab("TrackPrefab", "Double Train Track");
            Entity ship = FindPrefab("WaterwayPrefab", "Wide Seaway", "Medium Seaway");
            Entity power = FindPrefab("PowerLinePrefab", "High-voltage Line");
            // Fall back on whatever the base map used.
            foreach (NetRecord r in removed)
            {
                if (rail == Entity.Null && r.m_Kind == "track") rail = r.m_Prefab;
                if (ship == Entity.Null && r.m_Kind == "ship lane") ship = r.m_Prefab;
                if (power == Entity.Null && r.m_Kind == "power line") power = r.m_Prefab;
                if (road == Entity.Null && r.m_Kind == "road") road = r.m_Prefab;
            }

            var ecb = new EntityCommandBuffer(Allocator.Temp);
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
                    Mod.Log.Warn($"  no prefab for planned {net.m_Kind}; not built");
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
            ecb.Playback(EntityManager);
            ecb.Dispose();
            RandomMapCleanupSystem.s_FramesToWait = 5;
            Mod.Log.Info("  own connections ordered: " + (built.Count == 0 ? "(none)" : string.Join("; ", built)));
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

        /// <summary>Test: delete the base map's connections and order identical ones from code.</summary>
        private void RebuildBaseConnectionsExperiment()
        {
            List<NetRecord> records = RemoveBaseConnections();
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            int seed = 12345;
            foreach (NetRecord r in records)
            {
                BuildNet(ecb, r.m_Prefab, r.m_Curve, r.m_StartElevation, r.m_EndElevation, r.m_Elevation, seed++);
            }
            ecb.Playback(EntityManager);
            ecb.Dispose();
            RandomMapCleanupSystem.s_FramesToWait = 5;
            Mod.Log.Info($"  connections re-ordered from code: {records.Count} net pieces (experiment)");
        }
    }
}
