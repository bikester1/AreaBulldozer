using System;
using System.Collections.Generic;
using Game.Common;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace AreaBulldozer.Tools
{
    // Edges and sub-element curves: own index and per-entity key; only changed entities are reclassified.
    public partial class AreaBulldozerToolSystem
    {
        private enum SpatialCurveSourceKind
        {
            NetworkEdge,
            SubElementCurve
        }

        private struct SpatialCurveEntry
        {
            public ulong Key;
            public int2 MinCell;
            public int2 MaxCell;
            public int ObjectCount;
            public uint Generation;
            public bool HasCandidates;
        }

        private struct PendingCurveEntity
        {
            public Entity Entity;
            public ulong Key;
            public int Slot;
        }

        private sealed class SpatialCurveSource
        {
            public SpatialCurveSource(SpatialCurveSourceKind kind, float cellSize)
            {
                Kind = kind;
                Index = new SpatialCandidateIndex(cellSize);
            }

            public SpatialCurveSourceKind Kind { get; }

            public SpatialCandidateIndex Index { get; }

            public readonly Dictionary<Entity, int> Slots = new();

            public readonly List<int> FreeSlots = new();

            public SpatialCurveEntry[] Entries = new SpatialCurveEntry[256];

            public int SlotCount;

            public uint Generation;

            public int ObjectCount;

            public uint Context;

            public bool Built;

            public void Clear()
            {
                Index.Clear();
                Slots.Clear();
                FreeSlots.Clear();
                SlotCount = 0;
                ObjectCount = 0;
                Built = false;
            }

            public int AllocateSlot()
            {
                int last = FreeSlots.Count - 1;
                if (last >= 0)
                {
                    int slot = FreeSlots[last];
                    FreeSlots.RemoveAt(last);
                    return slot;
                }

                if (SlotCount == Entries.Length)
                {
                    Array.Resize(ref Entries, Entries.Length * 2);
                }

                return SlotCount++;
            }
        }

        private SpatialCurveSource m_NetworkEdgeSource;
        private SpatialCurveSource m_SubElementCurveSource;

        private readonly List<PendingCurveEntity> m_CurvePending = new();
        private readonly List<Entity> m_CurveVanished = new();
        private int m_CurveVisitedExisting;
        private int m_SpatialCurveReclassified;

        // While set, candidates go to this source index and their bounds are recorded.
        private SpatialCandidateIndex m_CurveTargetIndex;
        private int m_CurveRecordedCandidates;
        private float2 m_CurveRecordedMin;
        private float2 m_CurveRecordedMax;

        private void InitializeSpatialCurveSources()
        {
            m_NetworkEdgeSource = new SpatialCurveSource(SpatialCurveSourceKind.NetworkEdge, kSpatialCellSize);
            m_SubElementCurveSource = new SpatialCurveSource(SpatialCurveSourceKind.SubElementCurve, kSpatialCellSize);
        }

        private void ClearSpatialCurveSources()
        {
            m_NetworkEdgeSource?.Clear();
            m_SubElementCurveSource?.Clear();
            m_CurvePending.Clear();
            m_CurveVanished.Clear();
        }

        private void AppendSpatialCurveCandidates(
            float2 center,
            float radius,
            List<SpatialCandidate> target)
        {
            m_NetworkEdgeSource?.Index.AppendQuery(center, radius, target);

            if (m_SpatialSubElementsEnabled)
            {
                m_SubElementCurveSource?.Index.AppendQuery(center, radius, target);
            }
        }

        private int SpatialCurveObjectCount =>
            (m_NetworkEdgeSource?.ObjectCount ?? 0) +
            (m_SpatialSubElementsEnabled ? m_SubElementCurveSource?.ObjectCount ?? 0 : 0);

        private int SpatialCurveCellCount =>
            (m_NetworkEdgeSource?.Index.CellCount ?? 0) +
            (m_SpatialSubElementsEnabled ? m_SubElementCurveSource?.Index.CellCount ?? 0 : 0);

        // Single entry point for main index candidates.
        private void AddMainIndexCandidate(in SpatialCandidate candidate)
        {
            if (m_CurveTargetIndex == null)
            {
                m_SpatialIndex.Add(candidate);
                return;
            }

            m_CurveTargetIndex.Add(candidate);

            float2 minimum = math.min(candidate.Position, candidate.EndPosition);
            float2 maximum = math.max(candidate.Position, candidate.EndPosition);
            if (m_CurveRecordedCandidates == 0)
            {
                m_CurveRecordedMin = minimum;
                m_CurveRecordedMax = maximum;
            }
            else
            {
                m_CurveRecordedMin = math.min(m_CurveRecordedMin, minimum);
                m_CurveRecordedMax = math.max(m_CurveRecordedMax, maximum);
            }

            m_CurveRecordedCandidates++;
        }

        private void UpdateNetworkEdgeSource()
        {
            SpatialCurveSource source = m_NetworkEdgeSource;
            BeginCurveSourceUpdate(source, m_SpatialAssetLanesEnabled ? 1u : 0u);

            // Curve and Owner are not part of the query.
            m_NetEdgeQuery.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<Game.Net.Curve>();
            EntityManager.CompleteDependencyBeforeRO<Owner>();

            EntityTypeHandle entityHandle = GetEntityTypeHandle();
            ComponentTypeHandle<Game.Prefabs.PrefabRef> prefabRefHandle =
                GetComponentTypeHandle<Game.Prefabs.PrefabRef>(true);
            ComponentTypeHandle<Game.Net.Edge> edgeHandle =
                GetComponentTypeHandle<Game.Net.Edge>(true);
            ComponentTypeHandle<Game.Net.Curve> curveHandle =
                GetComponentTypeHandle<Game.Net.Curve>(true);
            ComponentTypeHandle<Owner> ownerHandle =
                GetComponentTypeHandle<Owner>(true);

            int total = 0;

            using (NativeArray<ArchetypeChunk> chunks =
                m_NetEdgeQuery.ToArchetypeChunkArray(Allocator.Temp))
            {
                for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
                {
                    ArchetypeChunk chunk = chunks[chunkIndex];
                    NativeArray<Entity> entities = chunk.GetNativeArray(entityHandle);
                    if (entities.Length == 0)
                    {
                        continue;
                    }

                    NativeArray<Game.Prefabs.PrefabRef> prefabRefs = chunk.GetNativeArray(ref prefabRefHandle);
                    NativeArray<Game.Net.Edge> edges = chunk.GetNativeArray(ref edgeHandle);

                    bool hasCurve = chunk.Has(ref curveHandle);
                    NativeArray<Game.Net.Curve> curves = hasCurve
                        ? chunk.GetNativeArray(ref curveHandle)
                        : default;

                    bool hasOwner = chunk.Has(ref ownerHandle);
                    NativeArray<Owner> owners = hasOwner
                        ? chunk.GetNativeArray(ref ownerHandle)
                        : default;

                    // The archetype covers every component check of the classification.
                    ulong archetype = (uint)chunk.Archetype.GetHashCode();

                    for (int index = 0; index < entities.Length; index++)
                    {
                        Entity entity = entities[index];
                        ulong key = MixFingerprint(HashEntity(entity) + archetype);
                        key = MixFingerprint(key + HashEntity(prefabRefs[index].m_Prefab));
                        key = MixFingerprint(key + HashEntity(edges[index].m_Start));
                        key = MixFingerprint(key + HashEntity(edges[index].m_End));

                        if (hasCurve)
                        {
                            Game.Net.Curve curve = curves[index];
                            key = MixFingerprint(key + math.hash(curve.m_Bezier.a));
                            key = MixFingerprint(key + math.hash(curve.m_Bezier.b));
                            key = MixFingerprint(key + math.hash(curve.m_Bezier.c));
                            key = MixFingerprint(key + math.hash(curve.m_Bezier.d));
                        }

                        if (hasOwner)
                        {
                            key = MixFingerprint(key + HashEntity(owners[index].m_Owner));
                        }

                        VisitCurveSourceEntity(source, entity, key);
                    }

                    total += entities.Length;
                }
            }

            m_SpatialRoadQueryCount = total;
            m_SpatialPathQueryCount = total;
            m_SpatialRailwayQueryCount = total;

            EndCurveSourceUpdate(source);
        }

        private void UpdateSubElementCurveSource()
        {
            SpatialCurveSource source = m_SubElementCurveSource;
            BeginCurveSourceUpdate(source, 0u);

            m_OwnedSubElementCurveQuery.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<Game.Net.Curve>();

            EntityTypeHandle entityHandle = GetEntityTypeHandle();
            ComponentTypeHandle<Owner> ownerHandle = GetComponentTypeHandle<Owner>(true);
            ComponentTypeHandle<Game.Prefabs.PrefabRef> prefabRefHandle =
                GetComponentTypeHandle<Game.Prefabs.PrefabRef>(true);
            ComponentTypeHandle<Game.Net.Lane> laneHandle = GetComponentTypeHandle<Game.Net.Lane>(true);
            ComponentTypeHandle<Game.Net.Edge> edgeHandle = GetComponentTypeHandle<Game.Net.Edge>(true);
            ComponentTypeHandle<Game.Net.Curve> curveHandle = GetComponentTypeHandle<Game.Net.Curve>(true);
            ComponentLookup<Game.Net.Edge> edgeLookup = GetComponentLookup<Game.Net.Edge>(true);
            ComponentLookup<Game.Net.Node> nodeLookup = GetComponentLookup<Game.Net.Node>(true);
            Dictionary<Entity, bool> fencePrefabs = m_SubElementFencePrefabs;
            fencePrefabs.Clear();

            using (NativeArray<ArchetypeChunk> chunks =
                m_OwnedSubElementCurveQuery.ToArchetypeChunkArray(Allocator.Temp))
            {
                for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
                {
                    ArchetypeChunk chunk = chunks[chunkIndex];
                    NativeArray<Entity> entities = chunk.GetNativeArray(entityHandle);
                    if (entities.Length == 0)
                    {
                        continue;
                    }

                    NativeArray<Owner> owners = chunk.GetNativeArray(ref ownerHandle);
                    NativeArray<Game.Prefabs.PrefabRef> prefabRefs = chunk.GetNativeArray(ref prefabRefHandle);
                    bool networkLaneChunk = chunk.Has(ref laneHandle) && !chunk.Has(ref edgeHandle);

                    bool hasCurve = chunk.Has(ref curveHandle);
                    NativeArray<Game.Net.Curve> curves = hasCurve
                        ? chunk.GetNativeArray(ref curveHandle)
                        : default;

                    ulong archetype = (uint)chunk.Archetype.GetHashCode();

                    for (int index = 0; index < entities.Length; index++)
                    {
                        Entity owner = owners[index].m_Owner;
                        Entity prefab = prefabRefs[index].m_Prefab;

                        // Road/intersection lanes that are no fence are never sub-elements (exact).
                        if (networkLaneChunk &&
                            (edgeLookup.HasComponent(owner) || nodeLookup.HasComponent(owner)) &&
                            !IsCachedFenceLanePrefab(fencePrefabs, prefab))
                        {
                            continue;
                        }

                        Entity entity = entities[index];
                        ulong key = MixFingerprint(HashEntity(entity) + archetype);
                        key = MixFingerprint(key + HashEntity(owner));
                        key = MixFingerprint(key + HashEntity(prefab));

                        if (hasCurve)
                        {
                            Game.Net.Curve curve = curves[index];
                            key = MixFingerprint(key + math.hash(curve.m_Bezier.a));
                            key = MixFingerprint(key + math.hash(curve.m_Bezier.d));
                        }

                        VisitCurveSourceEntity(source, entity, key);
                    }
                }
            }

            EndCurveSourceUpdate(source);
        }

        private readonly Dictionary<Entity, bool> m_SubElementFencePrefabs = new();

        private bool IsCachedFenceLanePrefab(Dictionary<Entity, bool> cache, Entity prefab)
        {
            if (!cache.TryGetValue(prefab, out bool isFence))
            {
                isFence = prefab != Entity.Null &&
                    EntityManager.Exists(prefab) &&
                    IsFenceLanePrefab(prefab);
                cache.Add(prefab, isFence);
            }

            return isFence;
        }

        private void BeginCurveSourceUpdate(SpatialCurveSource source, uint context)
        {
            if (!source.Built || source.Context != context)
            {
                source.Clear();
                source.Context = context;
                source.Built = true;
            }

            source.Generation++;
            m_CurveVisitedExisting = 0;
            m_CurvePending.Clear();
        }

        private void VisitCurveSourceEntity(SpatialCurveSource source, Entity entity, ulong key)
        {
            if (!source.Slots.TryGetValue(entity, out int slot))
            {
                m_CurvePending.Add(new PendingCurveEntity { Entity = entity, Key = key, Slot = -1 });
                return;
            }

            m_CurveVisitedExisting++;
            ref SpatialCurveEntry entry = ref source.Entries[slot];
            entry.Generation = source.Generation;

            if (entry.Key == key)
            {
                return;
            }

            AddCurveEntryRemoval(entity, in entry);
            source.ObjectCount -= entry.ObjectCount;
            entry.ObjectCount = 0;
            entry.HasCandidates = false;

            m_CurvePending.Add(new PendingCurveEntity { Entity = entity, Key = key, Slot = slot });
        }

        private void EndCurveSourceUpdate(SpatialCurveSource source)
        {
            try
            {
                RemoveVanishedCurveEntries(source);
                ApplyIndexRemovals(source.Index);
                ClassifyPendingCurveEntities(source);
                m_SpatialCurveReclassified += m_CurvePending.Count;
            }
            catch
            {
                // Never keep a half-updated source.
                source.Clear();
                throw;
            }
            finally
            {
                m_CurveTargetIndex = null;
                m_CurvePending.Clear();
                m_CurveVanished.Clear();
            }
        }

        private void RemoveVanishedCurveEntries(SpatialCurveSource source)
        {
            if (m_CurveVisitedExisting >= source.Slots.Count)
            {
                return;
            }

            m_CurveVanished.Clear();
            foreach (KeyValuePair<Entity, int> pair in source.Slots)
            {
                if (source.Entries[pair.Value].Generation != source.Generation)
                {
                    m_CurveVanished.Add(pair.Key);
                }
            }

            foreach (Entity entity in m_CurveVanished)
            {
                int slot = source.Slots[entity];
                SpatialCurveEntry entry = source.Entries[slot];
                AddCurveEntryRemoval(entity, in entry);
                source.ObjectCount -= entry.ObjectCount;
                source.Slots.Remove(entity);
                source.FreeSlots.Add(slot);
            }
        }

        private void ClassifyPendingCurveEntities(SpatialCurveSource source)
        {
            m_CurveTargetIndex = source.Index;

            for (int index = 0; index < m_CurvePending.Count; index++)
            {
                PendingCurveEntity pending = m_CurvePending[index];
                m_CurveRecordedCandidates = 0;

                int objectsBefore = m_SpatialIndexedObjectCount;
                if (source.Kind == SpatialCurveSourceKind.NetworkEdge)
                {
                    ClassifyNetworkEdge(pending.Entity);
                }
                else
                {
                    AddSubElementToSpatialIndex(pending.Entity);
                }

                int objects = m_SpatialIndexedObjectCount - objectsBefore;
                m_SpatialIndexedObjectCount = objectsBefore;
                bool hasCandidates = m_CurveRecordedCandidates > 0;

                // A rejection caused by a queued deletion is not remembered.
                if (!hasCandidates && IsPendingDeletionRelated(pending.Entity))
                {
                    if (pending.Slot >= 0)
                    {
                        source.Slots.Remove(pending.Entity);
                        source.FreeSlots.Add(pending.Slot);
                    }

                    continue;
                }

                int slot = pending.Slot;
                if (slot < 0)
                {
                    slot = source.AllocateSlot();
                    source.Slots.Add(pending.Entity, slot);
                }

                source.Entries[slot] = new SpatialCurveEntry
                {
                    Key = pending.Key,
                    MinCell = hasCandidates ? source.Index.GetCell(m_CurveRecordedMin) : default,
                    MaxCell = hasCandidates ? source.Index.GetCell(m_CurveRecordedMax) : default,
                    ObjectCount = objects,
                    Generation = source.Generation,
                    HasCandidates = hasCandidates
                };

                source.ObjectCount += objects;
            }

            m_CurveTargetIndex = null;
        }

        private bool IsPendingDeletionRelated(Entity entity)
        {
            if (m_PendingDeletion == null || m_PendingDeletion.Count == 0)
            {
                return false;
            }

            if (m_PendingDeletion.Contains(entity))
            {
                return true;
            }

            return EntityManager.Exists(entity) &&
                EntityManager.HasComponent<Owner>(entity) &&
                m_PendingDeletion.Contains(EntityManager.GetComponentData<Owner>(entity).m_Owner);
        }

        private void AddCurveEntryRemoval(Entity entity, in SpatialCurveEntry entry)
        {
            if (!entry.HasCandidates)
            {
                return;
            }

            for (int cellZ = entry.MinCell.y; cellZ <= entry.MaxCell.y; cellZ++)
            {
                for (int cellX = entry.MinCell.x; cellX <= entry.MaxCell.x; cellX++)
                {
                    AddIndexRemoval(SpatialCandidateIndex.GetCellKey(cellX, cellZ), entity);
                }
            }
        }
    }
}
