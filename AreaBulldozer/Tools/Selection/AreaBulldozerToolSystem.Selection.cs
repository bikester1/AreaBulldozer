using AreaBulldozer.Diagnostics;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace AreaBulldozer.Tools
{
    public partial class AreaBulldozerToolSystem
    {

        private readonly HashSet<Entity> m_DeleteSegmentEntities = new();

        private readonly HashSet<Entity> m_QueuedBrushDeletion = new();
        private readonly Dictionary<Entity, SpatialCandidate> m_QueuedBrushUndoTargets = new();
        private int m_QueuedBrushNetworkEdges;
        private bool m_ApplyQueuedBrushDeletion;
        private struct WriteDeletionCommandsJob : IJob
        {
            [ReadOnly]
            public NativeArray<Entity> DeletedEntities;

            [ReadOnly]
            public NativeArray<Entity> UpdatedEntities;

            public EntityCommandBuffer CommandBuffer;

            public void Execute()
            {
                for (int index = 0; index < DeletedEntities.Length; index++)
                {
                    CommandBuffer.AddComponent<Deleted>(DeletedEntities[index]);
                }

                for (int index = 0; index < UpdatedEntities.Length; index++)
                {
                    CommandBuffer.AddComponent<Updated>(UpdatedEntities[index]);
                }
            }
        }

        private void ScheduleDeletionCommands(
            EntityCommandBuffer commandBuffer,
            HashSet<Entity> deletedEntities,
            HashSet<Entity> updatedEntities)
        {
            NativeArray<Entity> deletedArray =
                new NativeArray<Entity>(
                    deletedEntities.Count,
                    Allocator.TempJob,
                    NativeArrayOptions.UninitializedMemory);

            NativeArray<Entity> updatedArray =
                new NativeArray<Entity>(
                    updatedEntities.Count,
                    Allocator.TempJob,
                    NativeArrayOptions.UninitializedMemory);

            int index = 0;

            foreach (Entity entity in deletedEntities)
            {
                deletedArray[index++] = entity;
            }

            index = 0;

            foreach (Entity entity in updatedEntities)
            {
                updatedArray[index++] = entity;
            }

            JobHandle jobHandle = default;

            bool scheduled =
                deletedEntities.Count > 0 ||
                updatedEntities.Count > 0;

            if (scheduled)
            {
                jobHandle = new WriteDeletionCommandsJob
                {
                    DeletedEntities = deletedArray,
                    UpdatedEntities = updatedArray,
                    CommandBuffer = commandBuffer
                }.Schedule();

                m_ToolOutputBarrier.AddJobHandleForProducer(jobHandle);
            }

            if (deletedArray.IsCreated)
            {
                deletedArray.Dispose(jobHandle);
            }

            if (updatedArray.IsCreated)
            {
                updatedArray.Dispose(jobHandle);
            }
        }

        private void QueueRoadDeletionDefinition(
            EntityCommandBuffer commandBuffer,
            Entity edgeEntity)
        {
            // ApplyNetSystem (and the other apply systems) are driven by the
            // active tool's apply mode. Without this the definition/temp is
            // generated but never applied, so the original road stays alive.
            applyMode = ApplyMode.Apply;
            Edge edge =
                EntityManager.GetComponentData<Edge>(edgeEntity);

            CreationDefinition definition =
                default;

            definition.m_Original = edgeEntity;

            definition.m_Flags |= CreationFlags.Delete;

            Entity definitionEntity =
                commandBuffer.CreateEntity();

            commandBuffer.AddComponent(definitionEntity, definition);
            commandBuffer.AddComponent<Updated>(definitionEntity);

            m_PendingRoadDefinitionOriginals.Add(edgeEntity);
            m_RoadCleanupStartTime = UnityEngine.Time.unscaledTime;
            m_NextRoadApplyAllowedTime = float.MaxValue;

            Curve curve =
                EntityManager.GetComponentData<Curve>(edgeEntity);

            NetCourse course =
                default;

            course.m_Curve = curve.m_Bezier;
            course.m_Length = MathUtils.Length(course.m_Curve);
            course.m_FixedIndex =
                EntityManager.HasComponent<Fixed>(edgeEntity)
                    ? EntityManager.GetComponentData<Fixed>(edgeEntity).m_Index
                    : -1;

            course.m_StartPosition.m_Entity = edge.m_Start;
            course.m_StartPosition.m_Position = course.m_Curve.a;
            course.m_StartPosition.m_Rotation =
                NetUtils.GetNodeRotation(
                    MathUtils.StartTangent(course.m_Curve));
            course.m_StartPosition.m_CourseDelta = 0f;

            course.m_EndPosition.m_Entity = edge.m_End;
            course.m_EndPosition.m_Position = course.m_Curve.d;
            course.m_EndPosition.m_Rotation =
                NetUtils.GetNodeRotation(
                    MathUtils.EndTangent(course.m_Curve));
            course.m_EndPosition.m_CourseDelta = 1f;

            commandBuffer.AddComponent(definitionEntity, course);
        }

        private void QueueBrushSelection(
            HashSet<Entity> entitiesToDelete,
            Dictionary<Entity, SpatialCandidate> undoTargets)
        {
            int added = 0;

            foreach (Entity entity in entitiesToDelete)
            {
                if (entity == Entity.Null ||
                    !EntityManager.Exists(entity) ||
                    m_QueuedBrushDeletion.Contains(entity))
                {
                    continue;
                }

                m_QueuedBrushDeletion.Add(entity);
                added++;

                if (EntityManager.HasComponent<Edge>(entity))
                {
                    m_QueuedBrushNetworkEdges++;
                }

                if (undoTargets.TryGetValue(
                        entity,
                        out SpatialCandidate candidate))
                {
                    m_QueuedBrushUndoTargets[entity] = candidate;
                }
            }
        }

        private void DeleteSelectedObjects(bool continueUndoStroke = false, bool queueOnly = false)
        {
            long deleteStart = PerfTrace.Begin();
            DeleteSelectedObjectsCore(continueUndoStroke, queueOnly);
            PerfTrace.End(PerfTrace.DeleteSelection, deleteStart);
        }

        private void DeleteSelectedObjectsCore(bool continueUndoStroke, bool queueOnly)
        {
            if (!HasValidPosition)
            {
                return;
            }

            if (Mod.Settings == null)
            {
                SafeLogWarn(
                    "Area Bulldozer settings are not available.");

                return;
            }

            FilterSnapshot filters = FilterSnapshot.FromSettings(Mod.Settings);

            if (!filters.HasAnyPrimaryFilter)
            {
                SafeLogInfo(
                    "Area Bulldozer: all object filters are disabled.");

                return;
            }

            m_PendingDeletion ??=
                new();

            if (m_ToolOutputBarrier == null)
            {
                SafeLogError(
                    "ToolOutputBarrier is not available. " +
                    "Deletion was cancelled.");

                return;
            }

            // The deletion code below reads components, buffers and chunks
            // directly. Finish every tracked game job first so those reads
            // cannot race with a job that is still writing the network.
            EntityManager.CompleteAllTrackedJobs();

            HashSet<Entity> entitiesToDelete =
                new();

            HashSet<Entity> networkEdgesToDelete =
                new();

            HashSet<Entity> selectedAssetLanes = new();
            Dictionary<Entity, SpatialCandidate> undoTargets = new();
            HashSet<Entity> selectedNetworks = new();
            int vegetationCount = 0;
            int missingAssetCount = 0;
            int buildingCount = 0;
            int carCount = 0;
            int roadCount = 0;
            int pathCount = 0;
            int railwayCount = 0;
            int utilityCount = 0;
            int surfaceCount = 0;
            int staticObjectCount = 0;
            int spawnLocationCount = 0;
            int markerNetworkCount = 0;

            int generalPropCount = 0;
            int streetLightCount = 0;
            int quantityObjectCount = 0;
            int brandingObjectCount = 0;
            int activityLocationCount = 0;

            int protectedVegetationCount = 0;
            int protectedSurfaceCount = 0;
            int protectedStaticObjectCount = 0;
            int protectedSpawnLocationCount = 0;
            int protectedMarkerNetworkCount = 0;

            float radius =
                CurrentRadius;

            // Only used for diagnostic logging; skip the string work otherwise.
            string selectionDescription =
                !Mod.DiagnosticLoggingEnabled
                    ? string.Empty
                    : UseSquareBrush
                        ? $"square with {radius:0} m half-side at " +
                          $"{SquareRotationDegrees:0} degrees"
                        : $"circle with {radius:0} m radius";

            float2 selectionCenter =
                new float2(
                    CurrentPosition.x,
                    CurrentPosition.z);

            List<SpatialCandidate> candidates =
                GetSpatialCandidates(
                    selectionCenter,
                    CurrentSpatialQueryRadius);

            HashSet<Entity> selectedBuildings =
                new();
            HashSet<Entity> selectedCars =
                new();

            m_DeleteSegmentEntities.Clear();

            if (filters.DeleteBuildings)
            {
                foreach (
                    SpatialCandidate candidate
                    in candidates)
                {
                    if (!candidate.IsBuilding ||
                        !IsCandidateInsideSelection(
                            candidate,
                            selectionCenter,
                            radius) ||
                        !IsEntityUsable(candidate.Entity) ||
                        !MatchesBuildingConditionFilter(candidate.Entity, filters.BuildingConditionFilter) ||
                        m_PendingDeletion.Contains(
                            candidate.Entity))
                    {
                        continue;
                    }

                    selectedBuildings.Add(
                        candidate.Entity);
                }
            }

            foreach (
                SpatialCandidate candidate
                in candidates)
            {
                if (candidate.IsMissingAsset)
                {
                    if (!filters.DeleteMissingAssets || !IsMissingAssetObject(candidate.Entity))
                    {
                        continue;
                    }
                }
                else if (candidate.IsBuilding)
                {
                    if (!filters.DeleteBuildings ||
                        !MatchesBuildingConditionFilter(candidate.Entity, filters.BuildingConditionFilter))
                    {
                        continue;
                    }
                }
                else if (candidate.IsCar)
                {
                    if (!filters.DeleteCars)
                    {
                        continue;
                    }
                }
                else if (candidate.IsRoad)
                {
                    if (!filters.DeleteRoads)
                    {
                        continue;
                    }
                }
                else if (candidate.IsPedestrianPath)
                {
                    if (!filters.DeletePaths)
                    {
                        continue;
                    }
                }
                else if (candidate.IsRailway)
                {
                    if (!filters.DeleteRailways)
                    {
                        continue;
                    }
                }
                else if (candidate.IsUtility)
                {
                    if (!filters.DeleteUtilities)
                    {
                        continue;
                    }
                }
                else if (candidate.IsSurfaceArea)
                {
                    if (!filters.DeleteSurfaces)
                    {
                        continue;
                    }
                }
                else if (candidate.IsStaticObject)
                {
                    if (!IsStaticCategoryEnabled(
                            candidate.StaticCategory,
                            in filters))
                    {
                        continue;
                    }
                }
                else if (candidate.IsSpawnLocation)
                {
                    if (!filters.DeleteStaticObjects ||
                        !filters.DeleteSpawnLocations)
                    {
                        continue;
                    }
                }
                else if (candidate.IsAssetLane)
                {
                    if (!filters.DeleteStaticObjects ||
                        !filters.DeleteMarkerNetworks)
                    {
                        continue;
                    }
                }
                else if (candidate.IsSubElement)
                {
                    if (!filters.DeleteSubElements)
                    {
                        continue;
                    }
                }
                else if (!filters.DeleteTrees)
                {
                    continue;
                }

                if (candidate.IsSegment &&
                    m_DeleteSegmentEntities.Contains(candidate.Entity))
                {
                    continue;
                }

                if (!IsCandidateInsideSelection(
                        candidate,
                        selectionCenter,
                        radius))
                {
                    continue;
                }

                if (candidate.IsSegment)
                {
                    m_DeleteSegmentEntities.Add(candidate.Entity);
                }

                Entity entity =
                    candidate.Entity;

                if (!IsSelectionCandidateUsable(in candidate, in filters))
                {
                    continue;
                }

                if (m_PendingDeletion.Contains(
                        entity))
                {
                    continue;
                }

                if (IsMarkerCandidate(in candidate) && !MatchesCurrentMarkerType(in candidate))
                {
                    continue;
                }

                if (candidate.IsVegetation &&
                    !MatchesTreeAgeFilter(entity, filters.TreeAgeFilter))
                {
                    continue;
                }

                if (!candidate.IsBuilding &&
                    !candidate.IsRoad &&
                    !candidate.IsPedestrianPath &&
                    !candidate.IsRailway &&
                    !candidate.IsUtility &&
                    TryGetOwningRootBuilding(
                        entity,
                        out Entity owningBuilding) &&
                    selectedBuildings.Contains(
                        owningBuilding))
                {
                    continue;
                }

                if (candidate.IsSubElement && !CanSelectSubElement(entity, selectedBuildings))
                {
                    continue;
                }

                if (!candidate.IsBuilding &&
                    !candidate.IsRoad &&
                    !candidate.IsPedestrianPath &&
                    !candidate.IsRailway &&
                    !candidate.IsUtility &&
                    IsCandidateOwnedObjectProtected(
                        in candidate,
                        in filters))
                {
                    if (candidate.IsSurfaceArea)
                    {
                        protectedSurfaceCount++;
                    }
                    else if (candidate.IsStaticObject)
                    {
                        protectedStaticObjectCount++;
                    }
                    else if (candidate.IsSpawnLocation)
                    {
                        protectedSpawnLocationCount++;
                    }
                    else if (candidate.IsAssetLane)
                    {
                        protectedMarkerNetworkCount++;
                    }
                    else
                    {
                        protectedVegetationCount++;
                    }

                    continue;
                }

                if (candidate.IsCar)
                {
                    entity = GetSelectedCarRoot(entity);
                    if (m_PendingDeletion.Contains(entity))
                    {
                        continue;
                    }
                }

                if (!entitiesToDelete.Add(entity))
                {
                    continue;
                }

                undoTargets.Add(entity, candidate);

                if (candidate.IsMissingAsset)
                {
                    missingAssetCount++;
                }
                else if (candidate.IsBuilding)
                {
                    buildingCount++;
                }
                else if (candidate.IsCar)
                {
                    selectedCars.Add(entity);
                    carCount++;
                }
                else if (candidate.IsRoad)
                {
                    roadCount++;
                    networkEdgesToDelete.Add(entity);
                    selectedNetworks.Add(entity);
                }
                else if (candidate.IsPedestrianPath)
                {
                    pathCount++;
                    networkEdgesToDelete.Add(entity);
                    selectedNetworks.Add(entity);
                }
                else if (candidate.IsRailway)
                {
                    railwayCount++;
                    networkEdgesToDelete.Add(entity);
                    selectedNetworks.Add(entity);
                }
                else if (candidate.IsUtility)
                {
                    utilityCount++;
                    networkEdgesToDelete.Add(entity);
                }
                else if (candidate.IsSurfaceArea)
                {
                    surfaceCount++;
                }
                else if (candidate.IsStaticObject)
                {
                    staticObjectCount++;
                    IncrementStaticCategoryCount(
                        candidate.StaticCategory,
                        ref generalPropCount,
                        ref streetLightCount,
                        ref quantityObjectCount,
                        ref brandingObjectCount,
                        ref activityLocationCount);
                }
                else if (candidate.IsSpawnLocation)
                {
                    spawnLocationCount++;
                }
                else if (candidate.IsAssetLane)
                {
                    markerNetworkCount++;

                    if (EntityManager.HasComponent<Edge>(entity))
                    {
                        networkEdgesToDelete.Add(entity);
                    }
                    else
                    {
                        selectedAssetLanes.Add(entity);
                    }
                }
                else if (candidate.IsSubElement && !EntityManager.HasComponent<Plant>(entity))
                {
                    if (EntityManager.HasComponent<Edge>(entity))
                    {
                        networkEdgesToDelete.Add(entity);
                        markerNetworkCount++;
                    }
                    else if (EntityManager.HasComponent<Lane>(entity))
                    {
                        selectedAssetLanes.Add(entity);
                        markerNetworkCount++;
                    }
                    else
                    {
                        staticObjectCount++;
                    }
                }
                else
                {
                    vegetationCount++;
                }
            }

            foreach (Entity lane in selectedAssetLanes)
            {
                if (TryGetOwnedAssetLaneEdge(lane, out Entity edge) && networkEdgesToDelete.Contains(edge))
                {
                    // Deleting the edge already removes its owned lanes.
                    entitiesToDelete.Remove(lane);
                    markerNetworkCount--;
                }
            }

            foreach (Entity car in selectedCars)
            {
                if (!EntityManager.HasBuffer<Game.Vehicles.LayoutElement>(car))
                {
                    continue;
                }

                DynamicBuffer<Game.Vehicles.LayoutElement> layout =
                    EntityManager.GetBuffer<Game.Vehicles.LayoutElement>(car, true);
                for (int i = 0; i < layout.Length; i++)
                {
                    Entity member = layout[i].m_Vehicle;
                    if (IsEntityUsable(member) && !m_PendingDeletion.Contains(member))
                    {
                        entitiesToDelete.Add(member);
                    }
                }
            }

            int protectedTotal =
                protectedVegetationCount +
                protectedSurfaceCount +
                protectedStaticObjectCount +
                protectedSpawnLocationCount +
                protectedMarkerNetworkCount;

            if (queueOnly)
            {
                QueueBrushSelection(
                    entitiesToDelete,
                    undoTargets);

                return;
            }

            bool applyQueuedBrush = false;

            if (m_ApplyQueuedBrushDeletion)
            {
                applyQueuedBrush = true;

                entitiesToDelete =
                    new HashSet<Entity>(
                        m_QueuedBrushDeletion);

                undoTargets =
                    new Dictionary<Entity, SpatialCandidate>(
                        m_QueuedBrushUndoTargets);

                networkEdgesToDelete.Clear();
                selectedNetworks.Clear();

                foreach (Entity entity in entitiesToDelete)
                {
                    if (EntityManager.HasComponent<Edge>(entity))
                    {
                        networkEdgesToDelete.Add(entity);
                        selectedNetworks.Add(entity);
                    }
                }

                m_ApplyQueuedBrushDeletion = false;

            }

            if (entitiesToDelete.Count == 0)
            {
                if (!continueUndoStroke)
                {
                    LogPedestrianAccessSelection(candidates, in filters, selectionCenter, radius);
                }

                CancelLargeSelectionConfirmation();
                // A click that hits no plant of the current pick still draws a new one.
                MarkVegetationThinningUsed();

                if (!m_ContinuousDeleteActive)
                {
                    SafeLogInfo(
                        $"Area Bulldozer: no removable objects " +
                        $"inside {selectionDescription}. " +
                        $"{protectedTotal} protected " +
                        $"sub-objects ignored.");
                }

                return;
            }

            bool confirmationEnabled =
                Mod.Settings.ConfirmLargeSelection;

            bool confirmationAlreadyPending =
                m_LargeSelectionConfirmationPending;

            bool reachesConfiguredThreshold =
                entitiesToDelete.Count >=
                    CurrentLargeSelectionThreshold;

            bool requiresConfirmation =
                !applyQueuedBrush &&
                confirmationEnabled &&
                (confirmationAlreadyPending ||
                 reachesConfiguredThreshold);

            if (applyQueuedBrush &&
                reachesConfiguredThreshold)
            {
                SafeLogInfo(
                    $"Area Bulldozer: applying large queued brush " +
                    $"batch ({entitiesToDelete.Count} objects) without a " +
                    $"second confirmation.");
            }

            if (requiresConfirmation)
            {
                bool confirmed =
                    confirmationAlreadyPending &&
                    IsMatchingLargeSelectionConfirmation(
                        entitiesToDelete,
                        vegetationCount,
                        buildingCount,
                        carCount,
                        roadCount,
                        pathCount,
                        railwayCount,
                        surfaceCount,
                        staticObjectCount,
                        spawnLocationCount,
                        markerNetworkCount);

                if (!confirmed)
                {
                    BeginLargeSelectionConfirmation(
                        entitiesToDelete,
                        vegetationCount,
                        buildingCount,
                        carCount,
                        roadCount,
                        pathCount,
                        railwayCount,
                        surfaceCount,
                        staticObjectCount,
                        spawnLocationCount,
                        markerNetworkCount,
                        protectedTotal);

                    return;
                }

                SafeLogInfo(
                    $"Area Bulldozer: large selection " +
                    $"confirmed. " +
                    $"{entitiesToDelete.Count} objects " +
                    $"will be deleted.");

                CancelLargeSelectionConfirmation();
            }
            else
            {
                CancelLargeSelectionConfirmation();
            }

            foreach (
                Entity entity
                in entitiesToDelete)
            {
                m_PendingDeletion.Add(entity);
            }

            RemoveHighlightsBeforeDeletion(
                entitiesToDelete);

            ClearSelectionPreview(
                resetPreviewState: false);

            m_LastPreviewPosition =
                CurrentPosition;

            m_LastPreviewRadius =
                radius;

            m_NextPreviewUpdateTime =
                UnityEngine.Time.unscaledTime +
                kPreviewUpdateInterval;

            // The deletion commands are written by a job into the game's
            // ToolOutputBarrier command buffer and registered as a producer.
            // This is the same pattern the vanilla bulldoze tool uses: the
            // barrier waits for the job and plays the structural changes at
            // the game's safe modification point, instead of applying them
            // in the middle of the tool update.
            EntityCommandBuffer commandBuffer =
                m_ToolOutputBarrier.CreateCommandBuffer();

            HashSet<Entity> queuedDeletedEntities =
                new();

            HashSet<Entity> queuedUpdatedEntities =
                new();

            if (!continueUndoStroke || !m_ContinuousStrokeRecordedDeletion)
            {
                ClearDeletionUndo();
            }

            RecordNetworkTransitForUndo(selectedNetworks);

            int queuedCount = 0;

            HashSet<Entity> deletedRoadNodes =
                new();

            HashSet<Entity> updatedRoadNodes =
                new();

            HashSet<Entity> updatedConnectedRoadEdges =
                new();

            foreach (
                Entity entity
                in entitiesToDelete)
            {
                if (entity == Entity.Null ||
                    !EntityManager.Exists(entity))
                {
                    m_PendingDeletion.Remove(entity);
                    continue;
                }

                if (EntityManager.HasComponent<Deleted>(
                        entity))
                {
                    m_PendingDeletion.Remove(entity);
                    continue;
                }

                if (networkEdgesToDelete.Contains(
                        entity))
                {
                    if (EntityManager.HasComponent<Edge>(entity) &&
                        EntityManager.HasComponent<Curve>(entity))
                    {
                        QueueRoadDeletionDefinition(
                            commandBuffer,
                            entity);

                        if (undoTargets.TryGetValue(entity, out SpatialCandidate target) &&
                            !TryRecordDeletionUndo(entity, in target, record: true))
                        {
                            m_LastDeletionWithoutUndo++;
                        }

                        m_ContinuousStrokeRecordedDeletion = true;
                        queuedCount++;
                    }
                    else
                    {
                        SafeLogWarn(
                            $"Area Bulldozer: skipped network entity " +
                            $"{entity.Index} because it has no Edge/Curve " +
                            $"component.");
                    }

                    continue;
                }

                if (QueueDeletedComponent(entity, queuedDeletedEntities, commandBuffer))
                {
                    if (undoTargets.TryGetValue(entity, out SpatialCandidate target) &&
                        !TryRecordDeletionUndo(entity, in target, record: true))
                    {
                        m_LastDeletionWithoutUndo++;
                        if (Mod.DiagnosticLoggingEnabled)
                        {
                            CountMissingUndo(entity, in target);
                        }
                    }

                    m_ContinuousStrokeRecordedDeletion = true;
                    queuedCount++;
                }
            }

            MarkVegetationThinningUsed();
            LogMissingUndoSummary();

            if (m_ContinuousDeleteActive)
            {
                AccumulateContinuousDeleteStats(
                    queuedCount,
                    vegetationCount,
                    buildingCount,
                    carCount,
                    roadCount,
                    pathCount,
                    railwayCount,
                    surfaceCount,
                    staticObjectCount,
                    spawnLocationCount,
                    markerNetworkCount,
                    deletedRoadNodes.Count,
                    updatedRoadNodes.Count,
                    updatedConnectedRoadEdges.Count,
                    protectedTotal);

                ScheduleDeletionCommands(
                    commandBuffer,
                    queuedDeletedEntities,
                    queuedUpdatedEntities);

                return;
            }

            SafeLogInfo(
                $"missing asset objects: {missingAssetCount}, " +
                $"buildings: {buildingCount}, " +
                $"cars: {carCount}, " +
                $"roads: {roadCount}, " +
                $"pedestrian paths: {pathCount}, " +
                $"railway tracks: {railwayCount}, " +
                $"power lines and pipes: {utilityCount}, " +
                $"surfaces and spaces: {surfaceCount}, " +
                $"static objects: {staticObjectCount} " +
                $"(general props: {generalPropCount}, " +
                $"street lights: {streetLightCount}, " +
                $"quantity objects: {quantityObjectCount}, " +
                $"branding: {brandingObjectCount}, " +
                $"activity locations: {activityLocationCount}), " +
                $"spawn locations: {spawnLocationCount}, " +
                $"asset lanes: {markerNetworkCount}, " +
                $"network endpoint nodes deleted: " +
                $"{deletedRoadNodes.Count}, " +
                $"network nodes updated: " +
                $"{updatedRoadNodes.Count}, " +
                $"connected network edges updated: " +
                $"{updatedConnectedRoadEdges.Count}, " +
                $"protected sub-objects ignored: " +
                $"{protectedTotal}.");

            ScheduleDeletionCommands(
                commandBuffer,
                queuedDeletedEntities,
                queuedUpdatedEntities);
        }

        private bool IsNodeOwnedByOtherObject(Entity nodeEntity)
        {
            if (!EntityManager.HasComponent<Owner>(nodeEntity))
            {
                return false;
            }

            // An owner that is deleted in the same action removes its nodes itself.
            Entity owner = EntityManager.GetComponentData<Owner>(nodeEntity).m_Owner;
            return owner != Entity.Null &&
                EntityManager.Exists(owner) &&
                !EntityManager.HasComponent<Deleted>(owner) &&
                !EntityManager.HasComponent<Aggregate>(owner) &&
                (m_PendingDeletion == null || !m_PendingDeletion.Contains(owner));
        }

        private bool QueueDeletedComponent(
            Entity entity,
            HashSet<Entity> queuedDeletedEntities,
            EntityCommandBuffer commandBuffer)
        {
            if (entity == Entity.Null ||
                !EntityManager.Exists(entity) ||
                EntityManager.HasComponent<Deleted>(entity) ||
                !queuedDeletedEntities.Add(entity))
            {
                return false;
            }

            return true;
        }

        private void QueueUpdatedComponent(
            Entity entity,
            HashSet<Entity> queuedUpdatedEntities,
            HashSet<Entity> queuedDeletedEntities,
            EntityCommandBuffer commandBuffer)
        {
            if (entity == Entity.Null ||
                !EntityManager.Exists(entity) ||
                EntityManager.HasComponent<Deleted>(entity) ||
                queuedDeletedEntities.Contains(entity) ||
                EntityManager.HasComponent<Updated>(entity) ||
                !queuedUpdatedEntities.Add(entity))
            {
                return;
            }
        }
    }
}
