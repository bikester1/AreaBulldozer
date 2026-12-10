using AreaBulldozer.Diagnostics;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace AreaBulldozer.Tools
{
    // Spatial index sources: asset sub-objects, network edges, surfaces and asset lanes.
    public partial class AreaBulldozerToolSystem
    {
        private void IndexAssetSubObjects()
        {
            // Some plants and props are registered only in the parent's buffer.
            m_SubObjectOwnerQuery.CompleteDependency();

            EntityTypeHandle entityHandle = GetEntityTypeHandle();
            BufferTypeHandle<Game.Objects.SubObject> subObjectHandle =
                GetBufferTypeHandle<Game.Objects.SubObject>(true);
            ComponentLookup<Owner> ownerLookup = GetComponentLookup<Owner>(true);
            ComponentLookup<Plant> plantLookup = GetComponentLookup<Plant>(true);

            using NativeArray<ArchetypeChunk> chunks =
                m_SubObjectOwnerQuery.ToArchetypeChunkArray(Allocator.Temp);

            for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
            {
                ArchetypeChunk chunk = chunks[chunkIndex];
                NativeArray<Entity> parents = chunk.GetNativeArray(entityHandle);
                BufferAccessor<Game.Objects.SubObject> buffers =
                    chunk.GetBufferAccessor(ref subObjectHandle);

                for (int parentIndex = 0; parentIndex < parents.Length; parentIndex++)
                {
                    IndexAssetSubObjectsOf(parents[parentIndex], buffers[parentIndex], ref ownerLookup, ref plantLookup);
                }
            }
        }

        private void IndexAssetSubObjectsOf(
            Entity parent,
            DynamicBuffer<Game.Objects.SubObject> children,
            ref ComponentLookup<Owner> ownerLookup,
            ref ComponentLookup<Plant> plantLookup)
        {
            for (int index = 0; index < children.Length; index++)
            {
                Entity child = children[index].m_SubObject;
                if (child == Entity.Null || !EntityManager.Exists(child) ||
                    ownerLookup.HasComponent(child))
                {
                    continue;
                }

                if ((m_SpatialAssetVegetationIndexed || m_SpatialSubElementsEnabled) &&
                    plantLookup.HasComponent(child))
                {
                    m_SpatialAssetVegetation[child] =
                        m_SpatialAssetVegetation.TryGetValue(child, out Entity indexedParent) &&
                        indexedParent != parent
                            ? Entity.Null
                            : parent;
                }

                if (m_SpatialLinkedPropsIndexed)
                {
                    m_SpatialLinkedProps[child] =
                        m_SpatialLinkedProps.TryGetValue(child, out Entity linkedParent) &&
                        linkedParent != parent
                            ? Entity.Null
                            : parent;
                }
            }
        }

        // One edge; the loop is in UpdateNetworkEdgeSource.
        private void ClassifyNetworkEdge(Entity entity)
        {
            if (!IsEntityUsable(entity, allowOverridden: true) ||
                (m_PendingDeletion != null &&
                 m_PendingDeletion.Contains(entity)))
            {
                return;
            }

            bool overridden = EntityManager.HasComponent<Overridden>(entity);
            bool isMainRoad = !overridden && IsMainRoadEdgeEntity(entity);

            if (!overridden)
            {
                if (isMainRoad)
                {
                    if (TryGetNetworkEndpointPositions(
                            entity,
                            out float3 roadStart,
                            out float3 roadEnd))
                    {
                        AddNetworkCurveToSpatialIndex(entity, SpatialCandidateKind.Road,
                            roadStart, roadEnd);
                    }
                    else
                    {
                        m_SpatialRoadEndpointFailureCount++;
                    }
                }
                else
                {
                    m_SpatialRejectedRoadOwnerCount++;
                }
            }

            if (overridden && !m_SpatialAssetLanesEnabled)
            {
                return;
            }

            if (IsAssetMarkerNetwork(entity))
            {
                if (m_SpatialAssetLanesEnabled)
                {
                    AddAssetLaneCurveToSpatialIndex(entity);
                }

                return;
            }

            if (overridden || isMainRoad)
            {
                return;
            }

            bool isPedestrianPath =
                IsMainPedestrianPathEdgeEntity(entity);

            bool isRailway =
                !isPedestrianPath &&
                IsMainRailwayEdgeEntity(entity);

            if (!isPedestrianPath &&
                !isRailway &&
                IsMainUtilityEdgeEntity(entity))
            {
                if (TryGetNetworkEndpointPositions(entity, out float3 utilityStart, out float3 utilityEnd))
                {
                    AddNetworkCurveToSpatialIndex(entity, SpatialCandidateKind.Utility, utilityStart, utilityEnd);
                }

                return;
            }

            if (!isPedestrianPath &&
                !isRailway)
            {
                m_SpatialRejectedPathCount++;
                m_SpatialRejectedRailwayCount++;

                AddRejectedPathPrefabSample(entity);
                AddRejectedRailwayPrefabSample(entity);

                return;
            }

            if (!TryGetNetworkEndpointPositions(
                    entity,
                    out float3 startPosition,
                    out float3 endPosition))
            {
                if (isPedestrianPath)
                {
                    m_SpatialPathEndpointFailureCount++;
                }
                else
                {
                    m_SpatialRailwayEndpointFailureCount++;
                }

                return;
            }

            AddNetworkCurveToSpatialIndex(entity,
                isPedestrianPath ? SpatialCandidateKind.PedestrianPath : SpatialCandidateKind.Railway,
                startPosition, endPosition);
        }

        private void AddNetworkCurveToSpatialIndex(
            Entity entity, SpatialCandidateKind kind, float3 startPosition, float3 endPosition)
        {
            if (!EntityManager.HasComponent<Curve>(entity))
            {
                AddSpatialCandidate(new SpatialCandidate(entity, startPosition.xz, endPosition.xz,
                    kind, StaticObjectCategory.None, true));
                return;
            }

            Curve curve = EntityManager.GetComponentData<Curve>(entity);
            if (!math.all(math.isfinite(curve.m_Bezier.a)) || !math.all(math.isfinite(curve.m_Bezier.b)) ||
                !math.all(math.isfinite(curve.m_Bezier.c)) || !math.all(math.isfinite(curve.m_Bezier.d)))
            {
                return;
            }

            float length = math.distance(curve.m_Bezier.a, curve.m_Bezier.b) +
                math.distance(curve.m_Bezier.b, curve.m_Bezier.c) +
                math.distance(curve.m_Bezier.c, curve.m_Bezier.d);
            int segments = math.clamp((int)math.ceil(length / 4f), 4, 256);
            float2 start = curve.m_Bezier.a.xz;
            for (int i = 1; i <= segments; i++)
            {
                float2 end = MathUtils.Position(curve.m_Bezier, (float)i / segments).xz;
                var candidate = new SpatialCandidate(entity, start, end, kind, StaticObjectCategory.None, true);
                if (i == 1)
                {
                    AddSpatialCandidate(candidate);
                }
                else
                {
                    AddMainIndexCandidate(candidate);
                }
                start = end;
            }
        }

        private void AddRejectedPathPrefabSample(
            Entity entity)
        {
            if (m_SpatialRejectedPathPrefabSamples == null ||
                m_SpatialRejectedPathPrefabSamples.Count >= 12 ||
                IsMainRoadEdgeEntity(entity) ||
                !TryGetPrefabBase(
                    entity,
                    out PrefabBase prefabBase))
            {
                return;
            }

            string prefabName =
                prefabBase.name ??
                prefabBase.GetType().Name;

            if (!string.IsNullOrWhiteSpace(prefabName))
            {
                m_SpatialRejectedPathPrefabSamples.Add(
                    prefabName);
            }
        }

        private void AddRejectedRailwayPrefabSample(
            Entity entity)
        {
            if (m_SpatialRejectedRailwayPrefabSamples == null ||
                m_SpatialRejectedRailwayPrefabSamples.Count >= 16 ||
                IsMainRoadEdgeEntity(entity) ||
                IsMainPedestrianPathEdgeEntity(entity) ||
                !TryGetPrefabBase(
                    entity,
                    out PrefabBase prefabBase))
            {
                return;
            }

            string prefabName =
                $"{prefabBase.GetType().Name}:" +
                $"{prefabBase.name}";

            if (!string.IsNullOrWhiteSpace(prefabName))
            {
                m_SpatialRejectedRailwayPrefabSamples.Add(
                    prefabName);
            }
        }

        private bool TryGetNetworkEndpointPositions(
            Entity networkEdge,
            out float3 startPosition,
            out float3 endPosition)
        {
            startPosition = default;
            endPosition = default;

            if (!EntityManager.HasComponent<Edge>(networkEdge))
            {
                return false;
            }

            Edge edge =
                EntityManager.GetComponentData<Edge>(
                    networkEdge);

            if (edge.m_Start == Entity.Null ||
                edge.m_End == Entity.Null ||
                !EntityManager.Exists(edge.m_Start) ||
                !EntityManager.Exists(edge.m_End) ||
                !EntityManager.HasComponent<Game.Net.Node>(
                    edge.m_Start) ||
                !EntityManager.HasComponent<Game.Net.Node>(
                    edge.m_End))
            {
                return false;
            }

            Game.Net.Node startNode =
                EntityManager.GetComponentData<Game.Net.Node>(
                    edge.m_Start);

            Game.Net.Node endNode =
                EntityManager.GetComponentData<Game.Net.Node>(
                    edge.m_End);

            startPosition = startNode.m_Position;
            endPosition = endNode.m_Position;

            return true;
        }

        private void AddSurfaceAreasToSpatialIndex()
        {
            NativeArray<Entity> areaEntities =
                m_SurfaceAreaQuery.ToEntityArray(
                    Allocator.Temp);

            m_SpatialSurfaceAreaQueryCount =
                areaEntities.Length;

            try
            {
                foreach (Entity entity in areaEntities)
                {
                    if (!IsEntityUsable(entity) ||
                        (m_PendingDeletion != null &&
                         m_PendingDeletion.Contains(entity)) ||
                        !EntityManager.HasBuffer<Game.Areas.Node>(
                            entity))
                    {
                        m_SpatialInvalidSurfaceAreaCount++;
                        continue;
                    }

                    DynamicBuffer<Game.Areas.Node> nodes =
                        EntityManager.GetBuffer<Game.Areas.Node>(
                            entity,
                            true);

                    if (nodes.Length < 3)
                    {
                        m_SpatialInvalidSurfaceAreaCount++;
                        continue;
                    }

                    float2 minimum =
                        new float2(
                            nodes[0].m_Position.x,
                            nodes[0].m_Position.z);

                    float2 maximum =
                        minimum;

                    bool validPolygon =
                        math.all(math.isfinite(minimum));

                    for (int index = 1;
                         index < nodes.Length && validPolygon;
                         index++)
                    {
                        float2 position =
                            new float2(
                                nodes[index].m_Position.x,
                                nodes[index].m_Position.z);

                        if (!math.all(math.isfinite(position)))
                        {
                            validPolygon = false;
                            break;
                        }

                        minimum =
                            math.min(
                                minimum,
                                position);

                        maximum =
                            math.max(
                                maximum,
                                position);
                    }

                    if (!validPolygon)
                    {
                        m_SpatialInvalidSurfaceAreaCount++;
                        continue;
                    }

                    AddSpatialCandidate(
                        new(
                            entity,
                            minimum,
                            maximum,
                            SpatialCandidateKind.SurfaceArea,
                            StaticObjectCategory.None,
                            false));
                }
            }
            finally
            {
                areaEntities.Dispose();
            }
        }

        private void AddAssetLanesToSpatialIndex()
        {
            NativeArray<Entity> owners =
                m_SubLaneOwnerQuery.ToEntityArray(
                    Allocator.Temp);

            HashSet<Entity> indexedLanes =
                new();

            try
            {
                foreach (Entity ownerEntity in owners)
                {
                    if (!IsEntityUsable(ownerEntity, allowOverridden: true) ||
                        !EntityManager.HasBuffer<Game.Net.SubLane>(
                            ownerEntity))
                    {
                        continue;
                    }

                    m_SpatialSubLaneOwnerScanCount++;

                    if (!IsSupportedAssetLaneOwner(ownerEntity))
                    {
                        m_SpatialRejectedNetworkLaneOwnerCount++;
                        continue;
                    }

                    if (IsStandaloneAssetLane(ownerEntity))
                    {
                        if (indexedLanes.Add(ownerEntity) && AddAssetLaneCurveToSpatialIndex(ownerEntity))
                        {
                            m_SpatialAssetLaneOwnerCount++;
                        }
                        continue;
                    }

                    DynamicBuffer<Game.Net.SubLane> subLanes =
                        EntityManager.GetBuffer<Game.Net.SubLane>(ownerEntity, true);

                    bool ownerContainsAssetLane = false;
                    for (int index = 0; index < subLanes.Length; index++)
                    {
                        Entity lane = subLanes[index].m_SubLane;
                        m_SpatialSubLaneEntryCount++;
                        if (!IsEntityUsable(lane, allowOverridden: true) ||
                            (m_PendingDeletion != null && m_PendingDeletion.Contains(lane)) ||
                            !indexedLanes.Add(lane))
                        {
                            continue;
                        }

                        if (IsAssetLaneMarker(lane) &&
                            AddAssetLaneCurveToSpatialIndex(lane))
                        {
                            ownerContainsAssetLane = true;
                        }
                    }

                    if (ownerContainsAssetLane)
                    {
                        m_SpatialAssetLaneOwnerCount++;
                    }
                }
            }
            finally
            {
                owners.Dispose();
            }
        }

        private bool IsSupportedAssetLaneOwner(
            Entity ownerEntity)
        {
            if (ownerEntity == Entity.Null ||
                !EntityManager.Exists(ownerEntity))
            {
                return false;
            }

            return IsBuildingEntity(ownerEntity) || IsStandaloneAssetLane(ownerEntity) ||
                   TryGetOwningRootBuilding(ownerEntity, out _);
        }

        private bool IsAssetMarkerNetwork(Entity entity)
        {
            if (!EntityManager.HasComponent<Edge>(entity) ||
                !EntityManager.HasComponent<PrefabRef>(entity) ||
                !EntityManager.HasComponent<Curve>(entity))
            {
                return false;
            }

            Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (!EntityManager.Exists(prefab) || !EntityManager.HasComponent<NetData>(prefab))
            {
                return false;
            }

            NetData net = EntityManager.GetComponentData<NetData>(prefab);
            Game.Net.Layer layers = net.m_RequiredLayers;
            if (EntityManager.HasComponent<Game.Net.Marker>(entity) ||
                EntityManager.HasComponent<MarkerNetData>(prefab))
            {
                layers |= net.m_ConnectLayers | net.m_LocalConnectLayers;
            }

            return (layers & (Game.Net.Layer.MarkerPathway | Game.Net.Layer.MarkerTaxiway)) != 0 &&
                   (net.m_RequiredLayers & (Game.Net.Layer.Fence | Game.Net.Layer.NetFence)) == 0 &&
                   TryGetOwningRootBuilding(entity, out _);
        }

        private bool IsStandaloneAssetLane(Entity entity)
        {
            if (!EntityManager.HasComponent<Game.Tools.EditorContainer>(entity) ||
                !EntityManager.HasComponent<Edge>(entity) ||
                EntityManager.HasComponent<Owner>(entity))
            {
                return false;
            }

            Entity prefab = EntityManager.GetComponentData<Game.Tools.EditorContainer>(entity).m_Prefab;
            if (!IsMarkerLanePrefab(prefab) || !EntityManager.HasBuffer<Game.Net.SubLane>(entity))
            {
                return false;
            }

            DynamicBuffer<Game.Net.SubLane> subLanes = EntityManager.GetBuffer<Game.Net.SubLane>(entity, true);
            bool hasMarkerGeometry = false;
            for (int i = 0; i < subLanes.Length; i++)
            {
                Entity child = subLanes[i].m_SubLane;
                if (!EntityManager.Exists(child) || !EntityManager.HasComponent<Game.Net.LaneGeometry>(child))
                {
                    continue;
                }

                if (!IsAssetLaneMarker(child))
                {
                    return false;
                }

                hasMarkerGeometry = true;
            }

            return hasMarkerGeometry;
        }

        private bool IsAssetLaneMarker(Entity lane)
        {
            if (!EntityManager.HasComponent<Game.Net.Lane>(lane) ||
                !EntityManager.HasComponent<PrefabRef>(lane) ||
                !EntityManager.HasComponent<Curve>(lane))
            {
                return false;
            }

            Entity prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
            if (!EntityManager.Exists(prefab) || IsFenceLanePrefab(prefab))
            {
                return false;
            }

            return EntityManager.HasComponent<Game.Net.CarLane>(lane) ||
                   EntityManager.HasComponent<Game.Net.PedestrianLane>(lane) ||
                   EntityManager.HasComponent<Game.Net.ParkingLane>(lane) ||
                   IsMarkerLanePrefab(prefab);
        }

        private bool IsMarkerLanePrefab(Entity prefab)
        {
            if (!EntityManager.Exists(prefab) || !EntityManager.HasComponent<NetLaneData>(prefab))
            {
                return false;
            }

            if (IsFenceLanePrefab(prefab))
            {
                return false;
            }

            var flags = EntityManager.GetComponentData<NetLaneData>(prefab).m_Flags;
            if ((flags & (Game.Prefabs.LaneFlags.Road |
                          Game.Prefabs.LaneFlags.Pedestrian |
                          Game.Prefabs.LaneFlags.Parking)) != 0)
            {
                return true;
            }

            if (!EntityManager.HasComponent<NetLaneGeometryData>(prefab))
            {
                return false;
            }

            NetLaneGeometryData geometry = EntityManager.GetComponentData<NetLaneGeometryData>(prefab);
            return (geometry.m_GameLayers & MeshLayer.Default) == 0 &&
                   ((geometry.m_GameLayers | geometry.m_EditorLayers) & MeshLayer.Marker) != 0;
        }

        private bool IsFenceLanePrefab(Entity prefab) =>
            EntityManager.HasComponent<UtilityLaneData>(prefab) &&
            (EntityManager.GetComponentData<UtilityLaneData>(prefab).m_UtilityTypes & UtilityTypes.Fence) != 0;

        private bool AddAssetLaneCurveToSpatialIndex(Entity entity)
        {
            if (!EntityManager.HasComponent<Curve>(entity))
            {
                return false;
            }

            Curve curve = EntityManager.GetComponentData<Curve>(entity);
            if (!math.isfinite(curve.m_Length) ||
                !math.all(math.isfinite(curve.m_Bezier.a)) || !math.all(math.isfinite(curve.m_Bezier.b)) ||
                !math.all(math.isfinite(curve.m_Bezier.c)) || !math.all(math.isfinite(curve.m_Bezier.d)))
            {
                return false;
            }

            int segments = math.clamp((int)math.ceil(curve.m_Length / 4f), 4, 64);
            float2 start = curve.m_Bezier.a.xz;
            for (int i = 1; i <= segments; i++)
            {
                float2 end = MathUtils.Position(curve.m_Bezier, (float)i / segments).xz;
                AddMainIndexCandidate(new SpatialCandidate(entity, start, end,
                    SpatialCandidateKind.AssetLane, StaticObjectCategory.None, true));
                start = end;
            }

            m_SpatialIndexedObjectCount++;
            m_SpatialAssetLaneCount++;
            return true;
        }
    }
}
