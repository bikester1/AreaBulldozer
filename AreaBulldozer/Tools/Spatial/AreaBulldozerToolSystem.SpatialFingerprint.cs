using Game.Common;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace AreaBulldozer.Tools
{
    // Order-independent hashes of the main index sources, to ignore chunk moves caused by tag components.
    public partial class AreaBulldozerToolSystem
    {
        private ulong ComputeSpatialNetworkFingerprint()
        {
            ulong fingerprint = FingerprintNetworkEdges();
            fingerprint = CombineFingerprint(fingerprint, FingerprintSurfaceAreas());

            if (m_SpatialAssetLanesEnabled)
            {
                fingerprint = CombineFingerprint(fingerprint, FingerprintSubLaneOwners());
            }

            if (m_SpatialSubElementsEnabled)
            {
                fingerprint = CombineFingerprint(fingerprint, FingerprintOwnedSubElements());
            }

            return fingerprint;
        }

        // Lanes hash only entity, owner and prefab (can be millions).
        private ulong FingerprintOwnedSubElements()
        {
            m_OwnedSubElementCurveQuery.CompleteDependency();
            EntityManager.CompleteDependencyBeforeRO<Game.Objects.Transform>();
            EntityManager.CompleteDependencyBeforeRO<Game.Net.Curve>();

            EntityTypeHandle entityHandle = GetEntityTypeHandle();
            ComponentTypeHandle<Owner> ownerHandle = GetComponentTypeHandle<Owner>(true);
            ComponentTypeHandle<Game.Prefabs.PrefabRef> prefabRefHandle =
                GetComponentTypeHandle<Game.Prefabs.PrefabRef>(true);
            ComponentTypeHandle<Game.Objects.Transform> transformHandle =
                GetComponentTypeHandle<Game.Objects.Transform>(true);
            ComponentTypeHandle<Game.Net.Curve> curveHandle =
                GetComponentTypeHandle<Game.Net.Curve>(true);
            ComponentTypeHandle<Game.Net.Lane> laneHandle =
                GetComponentTypeHandle<Game.Net.Lane>(true);
            ComponentTypeHandle<Game.Net.Edge> edgeHandle =
                GetComponentTypeHandle<Game.Net.Edge>(true);

            ulong sum = 0;
            ulong count = 0;

            using NativeArray<ArchetypeChunk> chunks =
                m_OwnedSubElementCurveQuery.ToArchetypeChunkArray(Allocator.Temp);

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

                bool laneOnly = chunk.Has(ref laneHandle) && !chunk.Has(ref edgeHandle);
                bool hasTransform = !laneOnly && chunk.Has(ref transformHandle);
                bool hasCurve = !laneOnly && chunk.Has(ref curveHandle);
                NativeArray<Game.Objects.Transform> transforms = hasTransform
                    ? chunk.GetNativeArray(ref transformHandle)
                    : default;
                NativeArray<Game.Net.Curve> curves = hasCurve
                    ? chunk.GetNativeArray(ref curveHandle)
                    : default;

                ulong traits = (laneOnly ? 1UL : 0UL) | (hasTransform ? 2UL : 0UL) | (hasCurve ? 4UL : 0UL);

                for (int index = 0; index < entities.Length; index++)
                {
                    ulong hash = MixFingerprint(HashEntity(entities[index]) + traits);
                    hash = MixFingerprint(hash + HashEntity(owners[index].m_Owner));
                    hash = MixFingerprint(hash + HashEntity(prefabRefs[index].m_Prefab));

                    if (hasTransform)
                    {
                        hash = MixFingerprint(hash + math.hash(transforms[index].m_Position));
                    }

                    if (hasCurve)
                    {
                        Game.Net.Curve curve = curves[index];
                        hash = MixFingerprint(hash + math.hash(curve.m_Bezier.a));
                        hash = MixFingerprint(hash + math.hash(curve.m_Bezier.d));
                    }

                    sum += hash;
                }

                count += (ulong)entities.Length;
            }

            return MixFingerprint(sum + count);
        }

        private ulong ComputeSpatialSubObjectFingerprint()
        {
            m_SubObjectOwnerQuery.CompleteDependency();

            EntityTypeHandle entityHandle = GetEntityTypeHandle();
            BufferTypeHandle<Game.Objects.SubObject> subObjectHandle =
                GetBufferTypeHandle<Game.Objects.SubObject>(true);

            ulong sum = 0;
            ulong count = 0;

            using NativeArray<ArchetypeChunk> chunks =
                m_SubObjectOwnerQuery.ToArchetypeChunkArray(Allocator.Temp);

            for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
            {
                ArchetypeChunk chunk = chunks[chunkIndex];
                NativeArray<Entity> entities = chunk.GetNativeArray(entityHandle);
                BufferAccessor<Game.Objects.SubObject> buffers =
                    chunk.GetBufferAccessor(ref subObjectHandle);

                for (int index = 0; index < entities.Length; index++)
                {
                    DynamicBuffer<Game.Objects.SubObject> children = buffers[index];
                    ulong hash = MixFingerprint(HashEntity(entities[index]) + (ulong)children.Length);

                    for (int child = 0; child < children.Length; child++)
                    {
                        hash = MixFingerprint(hash + HashEntity(children[child].m_SubObject));
                    }

                    sum += hash;
                }

                count += (ulong)entities.Length;
            }

            return MixFingerprint(sum + count);
        }

        private ulong FingerprintNetworkEdges()
        {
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

            ulong sum = 0;
            ulong count = 0;

            using NativeArray<ArchetypeChunk> chunks =
                m_NetEdgeQuery.ToArchetypeChunkArray(Allocator.Temp);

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

                ulong traits = GetNetworkFingerprintTraits(entities[0], hasCurve, hasOwner);

                for (int index = 0; index < entities.Length; index++)
                {
                    ulong hash = MixFingerprint(HashEntity(entities[index]) + traits);
                    hash = MixFingerprint(hash + HashEntity(prefabRefs[index].m_Prefab));
                    hash = MixFingerprint(hash + HashEntity(edges[index].m_Start));
                    hash = MixFingerprint(hash + HashEntity(edges[index].m_End));

                    if (hasCurve)
                    {
                        Game.Net.Curve curve = curves[index];
                        hash = MixFingerprint(hash + math.hash(curve.m_Bezier.a));
                        hash = MixFingerprint(hash + math.hash(curve.m_Bezier.b));
                        hash = MixFingerprint(hash + math.hash(curve.m_Bezier.c));
                        hash = MixFingerprint(hash + math.hash(curve.m_Bezier.d));
                    }

                    if (hasOwner)
                    {
                        hash = MixFingerprint(hash + HashEntity(owners[index].m_Owner));
                    }

                    sum += hash;
                }

                count += (ulong)entities.Length;
            }

            return MixFingerprint(sum + count);
        }

        private ulong GetNetworkFingerprintTraits(Entity entity, bool hasCurve, bool hasOwner)
        {
            ulong traits = 0;
            if (hasCurve) traits |= 1UL;
            if (hasOwner) traits |= 2UL;
            if (EntityManager.HasComponent<Overridden>(entity)) traits |= 4UL;
            if (EntityManager.HasComponent<Game.Net.Road>(entity)) traits |= 8UL;
            if (EntityManager.HasComponent<Game.Net.Marker>(entity)) traits |= 16UL;
            if (EntityManager.HasComponent<Game.Tools.EditorContainer>(entity)) traits |= 32UL;
            return traits;
        }

        private ulong FingerprintSurfaceAreas()
        {
            m_SurfaceAreaQuery.CompleteDependency();

            EntityTypeHandle entityHandle = GetEntityTypeHandle();
            BufferTypeHandle<Game.Areas.Node> nodeHandle =
                GetBufferTypeHandle<Game.Areas.Node>(true);

            ulong sum = 0;
            ulong count = 0;

            using NativeArray<ArchetypeChunk> chunks =
                m_SurfaceAreaQuery.ToArchetypeChunkArray(Allocator.Temp);

            for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
            {
                ArchetypeChunk chunk = chunks[chunkIndex];
                NativeArray<Entity> entities = chunk.GetNativeArray(entityHandle);
                BufferAccessor<Game.Areas.Node> buffers = chunk.GetBufferAccessor(ref nodeHandle);

                for (int index = 0; index < entities.Length; index++)
                {
                    DynamicBuffer<Game.Areas.Node> nodes = buffers[index];
                    ulong hash = MixFingerprint(HashEntity(entities[index]) + (ulong)nodes.Length);

                    for (int node = 0; node < nodes.Length; node++)
                    {
                        hash = MixFingerprint(hash + math.hash(nodes[node].m_Position));
                    }

                    sum += hash;
                }

                count += (ulong)entities.Length;
            }

            return MixFingerprint(sum + count);
        }

        private ulong FingerprintSubLaneOwners()
        {
            m_SubLaneOwnerQuery.CompleteDependency();

            EntityTypeHandle entityHandle = GetEntityTypeHandle();
            BufferTypeHandle<Game.Net.SubLane> subLaneHandle =
                GetBufferTypeHandle<Game.Net.SubLane>(true);

            ulong sum = 0;
            ulong count = 0;

            using NativeArray<ArchetypeChunk> chunks =
                m_SubLaneOwnerQuery.ToArchetypeChunkArray(Allocator.Temp);

            for (int chunkIndex = 0; chunkIndex < chunks.Length; chunkIndex++)
            {
                ArchetypeChunk chunk = chunks[chunkIndex];
                NativeArray<Entity> entities = chunk.GetNativeArray(entityHandle);
                BufferAccessor<Game.Net.SubLane> buffers = chunk.GetBufferAccessor(ref subLaneHandle);

                for (int index = 0; index < entities.Length; index++)
                {
                    DynamicBuffer<Game.Net.SubLane> lanes = buffers[index];
                    ulong hash = MixFingerprint(HashEntity(entities[index]) + (ulong)lanes.Length);

                    for (int lane = 0; lane < lanes.Length; lane++)
                    {
                        hash = MixFingerprint(hash + HashEntity(lanes[lane].m_SubLane));
                    }

                    sum += hash;
                }

                count += (ulong)entities.Length;
            }

            return MixFingerprint(sum + count);
        }

        private static ulong HashEntity(Entity entity) =>
            ((ulong)(uint)entity.Index << 32) | (uint)entity.Version;

        private static ulong CombineFingerprint(ulong first, ulong second) =>
            MixFingerprint(first ^ (second + 0x9E3779B97F4A7C15UL + (first << 6) + (first >> 2)));

        private static ulong MixFingerprint(ulong value)
        {
            value ^= value >> 30;
            value *= 0xBF58476D1CE4E5B9UL;
            value ^= value >> 27;
            value *= 0x94D049BB133111EBUL;
            value ^= value >> 31;
            return value;
        }
    }
}
