using System;
using System.Collections.Generic;
using System.Text;
using Game.Common;
using Game.Prefabs;
#if DEV_BUILD
using System.Globalization;
using Game.Simulation;
using HarmonyLib;
#endif
using RandomMap.Generation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using Transform = Game.Objects.Transform;


namespace RandomMap.Systems
{
    public partial class RandomMapLoadSystem
    {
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

        // Mixed into the tree and rock counts to seed the planting random generators (a fixed number, so the same map
        // always gets the same trees; the tree and rock streams differ).
        private const int kForestSalt = 0x11E5;
        private const int kRockSalt = 0x520C1;

        /// <summary>
        /// Removes the base map's trees and plants the generator's forest points. Species come from the base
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

            int removed = PlantAndReplaceTrees(res.m_TreeX.Count ^ kForestSalt, (EntityCommandBuffer ecb, ref Rng rng) =>
            {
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
                    CreateTree(ecb, species[k], new float3(x, heights[i], z), res.m_TreeRotation[i], res.m_TreeAge[i], ref rng);
                }
            });
            var names = new List<string>();
            for (int i = 0; i < species.Count && i < 6; i++)
            {
                string where = m_SpeciesHeights.TryGetValue(species[i], out var h) ? $" at height rank {h.rank:F2}" : "";
                names.Add($"{m_PrefabSystem.GetPrefabName(species[i])} {mix[species[i]] * 100f / total:F0}%{where}");
            }
            Mod.Log.Info($"  forests: removed {removed} base-map trees, planting {res.m_TreeX.Count} ({species.Count} species: {string.Join(", ", names)}{(species.Count > 6 ? ", ..." : "")})");
            return true;
        }

        private delegate void TreeOrders(EntityCommandBuffer ecb, ref Rng rng);

        /// <summary>
        /// Orders the new trees through <paramref name="order"/> (given a fresh generator seeded with
        /// <paramref name="seed"/>), then swaps them in for the base map's with <see cref="ReplaceTrees"/>; returns
        /// how many base trees went.
        /// </summary>
        private int PlantAndReplaceTrees(int seed, TreeOrders order)
        {
            var ecb = new EntityCommandBuffer(Allocator.Temp);
            try
            {
                var rng = new Rng(seed);
                order(ecb, ref rng);
                return ReplaceTrees(ecb);
            }
            finally
            {
                ecb.Dispose();
            }
        }

        /// <summary>
        /// Swaps the base map's trees for the ones ordered in <paramref name="ecb"/> and returns how many went. Call
        /// it only with every order recorded: an error while preparing them then leaves the base trees standing. The
        /// new ones are ordered before the old are removed, so a failure in between leaves both rather than none.
        /// </summary>
        private int ReplaceTrees(EntityCommandBuffer ecb)
        {
#if DEV_BUILD
            ForcedFailure("trees-commit");
#endif
            using (NativeArray<Entity> old = m_TreeQuery.ToEntityArray(Allocator.Temp))
            {
                ecb.Playback(EntityManager);
                RandomMapCleanupSystem.ArmCleanup();
                EntityManager.AddComponent<Deleted>(old);
                return old.Length;
            }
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

            int removed = PlantAndReplaceTrees(res.m_TreeX.Count ^ kForestSalt, (EntityCommandBuffer ecb, ref Rng rng) =>
            {
                for (int i = 0; i < res.m_TreeX.Count; i++)
                {
                    float x = res.m_TreeX[i], z = res.m_TreeZ[i];
                    CreateTree(ecb, prefabs[res.m_TreeKind[i]], new float3(x, SampleHeights(res, x, z), z), res.m_TreeRotation[i], res.m_TreeAge[i], ref rng);
                }
            });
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

        // Base rock prefabs are sorted into the generator's three size tiers by their footprint (metres): below the
        // first bound small, below the second medium, else large; footprints outside the min/max are ignored.
        private const float kRockSmallBelow = 4.5f;
        private const float kRockMediumBelow = 10.5f;
        private const float kRockMinFootprint = 0.2f;
        private const float kRockMaxFootprint = 35f;

        /// <summary>
        /// Replaces the base map's loose brushable rocks/decals with geology-driven boulders and outcrops placed by
        /// Track 3a (<see cref="Flags.ProceduralRocks"/>). Orders all new rocks before deleting the old ones so an
        /// error leaves the base map's rocks intact. Returns false when no procedural rocks were generated (leaving
        /// <see cref="ThinNatureObjects"/> to handle base rocks as before).
        /// </summary>
        private bool PlantRocks(GenResult res)
        {
            int count = res.m_RockX.Count;
            if (count == 0)
            {
                return false;
            }
            var small = new List<Entity>();
            var medium = new List<Entity>();
            var large = new List<Entity>();
            using (EntityQuery q = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<ObjectGeometryData>(), ComponentType.ReadOnly<PrefabData>() },
                None = new[] { ComponentType.ReadOnly<PlantData>(), ComponentType.ReadOnly<TreeData>(), ComponentType.ReadOnly<BuildingData>() },
            }))
            using (NativeArray<Entity> all = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in all)
                {
                    ObjectGeometryData geom = EntityManager.GetComponentData<ObjectGeometryData>(e);
                    if ((geom.m_Flags & Game.Objects.GeometryFlags.Brushable) == 0)
                    {
                        continue;
                    }
                    string name = m_PrefabSystem.GetPrefabName(e);
                    if (!IsRockPrefabName(name))
                    {
                        continue;
                    }
                    float footprint = Math.Max(geom.m_Size.x, geom.m_Size.z);
                    if (footprint <= kRockMinFootprint || footprint > kRockMaxFootprint)
                    {
                        continue;
                    }
                    if (footprint < kRockSmallBelow) small.Add(e);
                    else if (footprint < kRockMediumBelow) medium.Add(e);
                    else large.Add(e);
                }
            }
            if (small.Count == 0 && medium.Count == 0 && large.Count == 0)
            {
                Mod.Log.Warn("  procedural rocks: no brushable Boulder/Rock prefabs found; thinning base rocks instead.");
                return false;
            }
            // Fall back cleanly between tiers if a bucket happens to be empty.
            List<Entity> any = medium.Count > 0 ? medium : (small.Count > 0 ? small : large);
            if (small.Count == 0) small = any;
            if (medium.Count == 0) medium = any;
            if (large.Count == 0) large = any;

            var ecb = new EntityCommandBuffer(Allocator.Temp);
            int removed;
            try
            {
                var rng = new Rng(count ^ kRockSalt);
                for (int i = 0; i < count; i++)
                {
                    byte tier = res.m_RockTier[i];
                    List<Entity> bucket = tier == 0 ? small : (tier == 2 ? large : medium);
                    Entity prefab = bucket[rng.Next(bucket.Count)];
                    float x = res.m_RockX[i], z = res.m_RockZ[i];
                    CreateTree(ecb, prefab, new float3(x, SampleHeights(res, x, z), z), res.m_RockRot[i], 0f, ref rng);
                }
                using (NativeArray<Entity> objects = m_NatureQuery.ToEntityArray(Allocator.Temp))
                using (NativeArray<PrefabRef> prefabs = m_NatureQuery.ToComponentDataArray<PrefabRef>(Allocator.Temp))
                using (var oldRocks = new NativeList<Entity>(objects.Length, Allocator.Temp))
                {
                    for (int i = 0; i < objects.Length; i++)
                    {
                        Entity prefab = prefabs[i].m_Prefab;
                        if (!EntityManager.HasComponent<ObjectGeometryData>(prefab))
                        {
                            continue;
                        }
                        Game.Objects.GeometryFlags flags = EntityManager.GetComponentData<ObjectGeometryData>(prefab).m_Flags;
                        if ((flags & Game.Objects.GeometryFlags.Marker) != 0 || (flags & Game.Objects.GeometryFlags.Brushable) == 0
                            || EntityManager.HasComponent<Game.Objects.Attached>(objects[i])
                            || EntityManager.HasComponent<Game.Objects.Plant>(objects[i]))
                        {
                            continue;
                        }
                        oldRocks.Add(objects[i]);
                    }
                    ecb.Playback(EntityManager);
                    RandomMapCleanupSystem.ArmCleanup();
                    EntityManager.AddComponent<Deleted>(oldRocks.AsArray());
                    removed = oldRocks.Length;
                }
            }
            finally
            {
                ecb.Dispose();
            }
            Mod.Log.Info($"  rocks: removed {removed} base-map rocks/decals, planting {count} procedural rocks " +
                         $"(prefabs: {small.Count} small, {medium.Count} medium, {large.Count} large)");
            return true;
        }

        private static bool IsRockPrefabName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.StartsWith("Boulder", StringComparison.Ordinal) && name.Length == 9)
            {
                return char.IsDigit(name[7]) && char.IsDigit(name[8]);
            }
            if (name.StartsWith("Rock", StringComparison.Ordinal) && name.Length == 6)
            {
                return char.IsDigit(name[4]) && char.IsDigit(name[5]);
            }
            return false;
        }

        /// <summary>
        /// Keeps the base map's trees only where the new map has forest, never under water. No trees are created, so a
        /// base map with few trees gives a sparse map.
        /// </summary>
        private void ThinTrees(GenResult res, float amount, float sea)
        {
            using (NativeArray<Entity> trees = m_TreeQuery.ToEntityArray(Allocator.Temp))
            using (NativeArray<Transform> transforms = m_TreeQuery.ToComponentDataArray<Transform>(Allocator.Temp))
            using (var remove = new NativeList<Entity>(trees.Length, Allocator.Temp))
            {
                int n = res.m_HydroResolution;
                float cell = 2f * kHalf / n;
                int wet = 0;
                for (int i = 0; i < trees.Length; i++)
                {
                    float3 p = transforms[i].m_Position;
                    if (HydroCellAndWet(res, p, sea, n, cell, out int c))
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
            }
        }

        /// <summary>
        /// The base map's other loose objects. Brushable prefabs (rocks, cliffs, bushes, decals) are thinned: plants
        /// follow the forest like trees; rocks stay only on steep dry ground (elsewhere they trace the old coastlines
        /// and hills). Other placed props are removed; markers and objects attached to a net are left alone.
        /// </summary>
        private void ThinNatureObjects(GenResult res, float forestAmount, float sea, bool skipRocks = false)
        {
            const float kRockSlope = 0.35f;
            const float kRockKeep = 0.7f;
            using (NativeArray<Entity> objects = m_NatureQuery.ToEntityArray(Allocator.Temp))
            using (NativeArray<Transform> transforms = m_NatureQuery.ToComponentDataArray<Transform>(Allocator.Temp))
            using (NativeArray<PrefabRef> prefabs = m_NatureQuery.ToComponentDataArray<PrefabRef>(Allocator.Temp))
            using (var remove = new NativeList<Entity>(objects.Length, Allocator.Temp))
            {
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
                    bool wet = HydroCellAndWet(res, p, sea, n, cell, out int c);
                    bool keep;
                    if (EntityManager.HasComponent<Game.Objects.Plant>(objects[i]))
                    {
                        plants++;
                        keep = !wet && Hash01(p.x, p.z) < res.m_Forest[c] * forestAmount;
                        if (keep) plantsKept++;
                    }
                    else if (skipRocks)
                    {
                        continue;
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
        /// <summary>Hydrology cell index and underwater check shared by ThinTrees and ThinNatureObjects.</summary>
        private static bool HydroCellAndWet(GenResult res, float3 p, float sea, int n, float cell, out int cellIndex)
        {
            int cx = Mathf.Clamp((int)((p.x + kHalf) / cell), 0, n - 1);
            int cz = Mathf.Clamp((int)((p.z + kHalf) / cell), 0, n - 1);
            cellIndex = cz * n + cx;
            float ground = SampleHeights(res, p.x, p.z);
            return res.m_WaterSurface[cellIndex] > ground - 0.5f || ground < sea + 0.3f;
        }
    }
}
