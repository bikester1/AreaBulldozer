using Game;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace AreaBulldozer.Tools
{
    public partial class AreaBulldozerToolSystem
    {
        // Owned objects with Transform: incremental layer (SpatialLayers.cs).
        private EntityQuery m_OwnedSubElementPointQuery;

        private EntityQuery m_OwnedSubElementCurveQuery;

        private void InitializeSubElementQuery()
        {
            m_OwnedSubElementPointQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Owner>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.ReadOnly<Transform>()
                },
                None = SubElementExcludedComponents(
                    ComponentType.ReadOnly<Edge>(),
                    ComponentType.ReadOnly<Lane>())
            });

            m_OwnedSubElementCurveQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<PrefabRef>() },
                Any = new[]
                {
                    ComponentType.ReadOnly<Edge>(),
                    ComponentType.ReadOnly<Lane>()
                },
                None = SubElementExcludedComponents()
            });
        }

        private static ComponentType[] SubElementExcludedComponents(params ComponentType[] additional)
        {
            var excluded = new List<ComponentType>
            {
                ComponentType.ReadOnly<Deleted>(),
                ComponentType.ReadOnly<Temp>(),
                ComponentType.ReadOnly<PrefabData>(),
                ComponentType.ReadOnly<Game.Vehicles.Vehicle>(),
                ComponentType.ReadOnly<Game.Creatures.Creature>(),
                ComponentType.ReadOnly<Game.Net.Node>(),
                ComponentType.ReadOnly<Game.Buildings.ServiceUpgrade>(),
                ComponentType.ReadOnly<Extension>(),
                ComponentType.ReadOnly<Extractor>()
            };
            excluded.AddRange(additional);
            return excluded.ToArray();
        }

        private bool TryGetSubElementParent(Entity entity, out Entity parent)
        {
            parent = Entity.Null;
            if (!IsEntityUsable(entity, allowOverridden: true) ||
                !TryGetExistingPrefab(entity, out Entity prefab) ||
                EntityManager.HasComponent<Game.Net.Node>(entity) ||
                EntityManager.HasComponent<Game.Buildings.ServiceUpgrade>(entity) ||
                EntityManager.HasComponent<Extension>(entity) ||
                EntityManager.HasComponent<Extractor>(entity))
            {
                return false;
            }

            if (EntityManager.HasComponent<Owner>(entity))
            {
                parent = EntityManager.GetComponentData<Owner>(entity).m_Owner;
            }
            else
            {
                // Some asset children are registered only in the parent's SubObject buffer.
                if (!m_SpatialLinkedProps.TryGetValue(entity, out parent) ||
                    !IsEntityUsable(parent, allowOverridden: true) ||
                    FindDecorationChild(parent, entity) < 0)
                {
                    return false;
                }
            }

            if (parent == entity ||
                !IsEntityUsable(parent, allowOverridden: true) ||
                m_PendingDeletion?.Contains(parent) == true ||
                EntityManager.HasComponent<Aggregate>(parent) ||
                EntityManager.HasComponent<Game.Vehicles.Vehicle>(parent) ||
                EntityManager.HasComponent<Game.Creatures.Creature>(parent))
            {
                return false;
            }

            if (EntityManager.HasComponent<Edge>(entity))
            {
                return EntityManager.HasComponent<Curve>(entity);
            }

            if (EntityManager.HasComponent<Lane>(entity))
            {
                return EntityManager.HasComponent<Curve>(entity) &&
                    (IsFenceLanePrefab(prefab) ||
                     (!EntityManager.HasComponent<Edge>(parent) &&
                      !EntityManager.HasComponent<Game.Net.Node>(parent) &&
                      !EntityManager.HasComponent<Lane>(parent) &&
                      IsAssetLaneMarker(entity) &&
                      TryGetOwningRootBuilding(entity, out _)));
            }

            return EntityManager.HasComponent<Transform>(entity) &&
                (EntityManager.HasComponent<Plant>(entity) ||
                 IsStaticObjectEntity(entity) ||
                 IsBuildingEntity(entity) ||
                 IsSpawnPointMarker(entity) ||
                 IsActivityLocationTarget(entity));
        }

        private void AddSubElementsToSpatialIndex()
        {
            m_OwnedSubElementCurveQuery.CompleteDependency();

            EntityTypeHandle entityHandle = GetEntityTypeHandle();
            ComponentTypeHandle<Owner> ownerHandle = GetComponentTypeHandle<Owner>(true);
            ComponentTypeHandle<PrefabRef> prefabRefHandle = GetComponentTypeHandle<PrefabRef>(true);
            ComponentTypeHandle<Lane> laneHandle = GetComponentTypeHandle<Lane>(true);
            ComponentTypeHandle<Edge> edgeHandle = GetComponentTypeHandle<Edge>(true);
            ComponentLookup<Edge> edgeLookup = GetComponentLookup<Edge>(true);
            ComponentLookup<Game.Net.Node> nodeLookup = GetComponentLookup<Game.Net.Node>(true);
            var fencePrefabs = new Dictionary<Entity, bool>();

            using NativeArray<ArchetypeChunk> chunks =
                m_OwnedSubElementCurveQuery.ToArchetypeChunkArray(Allocator.Temp);

            for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
            {
                ArchetypeChunk chunk = chunks[chunkIndex];
                NativeArray<Entity> entities = chunk.GetNativeArray(entityHandle);
                bool networkLaneChunk = chunk.Has(ref laneHandle) && !chunk.Has(ref edgeHandle);

                if (!networkLaneChunk)
                {
                    for (int index = 0; index < entities.Length; index++)
                    {
                        AddSubElementToSpatialIndex(entities[index]);
                    }

                    continue;
                }

                NativeArray<Owner> owners = chunk.GetNativeArray(ref ownerHandle);
                NativeArray<PrefabRef> prefabRefs = chunk.GetNativeArray(ref prefabRefHandle);

                for (int index = 0; index < entities.Length; index++)
                {
                    Entity owner = owners[index].m_Owner;
                    if (edgeLookup.HasComponent(owner) || nodeLookup.HasComponent(owner))
                    {
                        Entity prefab = prefabRefs[index].m_Prefab;
                        if (!fencePrefabs.TryGetValue(prefab, out bool isFence))
                        {
                            isFence = prefab != Entity.Null &&
                                EntityManager.Exists(prefab) &&
                                IsFenceLanePrefab(prefab);
                            fencePrefabs.Add(prefab, isFence);
                        }

                        if (!isFence)
                        {
                            continue;
                        }
                    }

                    AddSubElementToSpatialIndex(entities[index]);
                }
            }

            foreach (Entity entity in m_SpatialLinkedProps.Keys)
            {
                AddSubElementToSpatialIndex(entity);
            }
        }

        private void AddSubElementToSpatialIndex(Entity entity)
        {
            if (!TryGetSubElementParent(entity, out _) ||
                (m_PendingDeletion != null && m_PendingDeletion.Contains(entity)))
            {
                return;
            }

            if (EntityManager.HasComponent<Edge>(entity) || EntityManager.HasComponent<Lane>(entity))
            {
                AddNetworkCurveToSpatialIndex(entity, SpatialCandidateKind.SubElement, default, default);
            }
            else if (TryGetTransformPosition(entity, out float2 position) && math.all(math.isfinite(position)))
            {
                AddSpatialCandidate(new SpatialCandidate(
                    entity, position, SpatialCandidateKind.SubElement, StaticObjectCategory.None));
            }
        }

        private bool CanSelectSubElement(Entity entity, HashSet<Entity> selectedBuildings)
        {
            if (!TryGetSubElementParent(entity, out Entity parent))
            {
                return false;
            }

            return selectedBuildings.Count == 0 ||
                (!selectedBuildings.Contains(parent) &&
                 (!TryGetOwningRootBuilding(parent, out Entity building) || !selectedBuildings.Contains(building)));
        }
    }
}
