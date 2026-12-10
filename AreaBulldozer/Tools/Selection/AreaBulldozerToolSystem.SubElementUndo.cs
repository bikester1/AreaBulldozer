using Game.Common;
using Game.Net;
using System.Collections.Generic;
using Unity.Entities;

namespace AreaBulldozer.Tools
{
    public partial class AreaBulldozerToolSystem
    {
        // Lanes of a building or network (fences, parking spaces, markings) are rebuilt by the game from their owner.
        private readonly List<(Entity Original, Entity Owner, bool OwnerPending)> m_SubElementLaneUndo = new();

        private bool CanRestoreSubElementOwner(Entity owner, bool preview = false) =>
            IsEntityUsable(owner, allowOverridden: true) && !IsPendingUndoDeletion(owner, preview);

        private bool TryRecordOwnedNetworkForUndo(Entity entity, bool record)
        {
            Entity owner = ReadUndoComponent<Owner>(entity)?.m_Owner ?? Entity.Null;
            return owner != Entity.Null && CanRestoreSubElementOwner(owner, preview: !record) &&
                TryRecordNetworkForUndo(entity, record, owner);
        }

        private bool TryRecordSubElementLaneForUndo(Entity entity, bool record)
        {
            Entity owner = ReadUndoComponent<Owner>(entity)?.m_Owner ?? Entity.Null;
            if (!EntityManager.HasComponent<Lane>(entity) || owner == Entity.Null || !EntityManager.HasBuffer<SubLane>(owner))
            {
                return false;
            }

            // A restored owner object gets its lanes from the game again.
            bool ownerPending = IsRestorablePendingDecorationOwner(owner, preview: !record, depth: 0);
            if (!ownerPending && !CanRestoreSubElementOwner(owner, preview: !record))
            {
                return false;
            }

            if (record)
            {
                m_SubElementLaneUndo.Add((entity, owner, ownerPending));
            }

            return true;
        }

        // Diagnostic only: which deleted objects could not get an undo entry, and why.
        private readonly Dictionary<string, int> m_MissingUndoReasons = new();

        private void CountMissingUndo(Entity entity, in SpatialCandidate candidate)
        {
            string key = $"{candidate.Kind}, {GetMissingUndoReason(entity, in candidate)}: {DescribeUndoPrefab(entity)}";
            m_MissingUndoReasons.TryGetValue(key, out int count);
            m_MissingUndoReasons[key] = count + 1;
        }

        private void LogMissingUndoSummary()
        {
            if (m_MissingUndoReasons.Count == 0)
            {
                return;
            }

            List<KeyValuePair<string, int>> entries = new(m_MissingUndoReasons);
            entries.Sort((left, right) => right.Value.CompareTo(left.Value));
            System.Text.StringBuilder summary = new("Deleted without undo:");
            for (int i = 0; i < entries.Count && i < 25; i++)
            {
                summary.Append($"\n  {entries[i].Value}x {entries[i].Key}");
            }
            m_MissingUndoReasons.Clear();
            SafeLogInfo(summary.ToString());
        }

        private string DescribeUndoPrefab(Entity entity)
        {
            if (EntityManager.HasComponent<Game.Prefabs.PrefabRef>(entity) &&
                m_PrefabSystem.TryGetPrefab(EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(entity).m_Prefab,
                    out Game.Prefabs.PrefabBase prefab) && prefab != null)
            {
                return prefab.name;
            }

            return "unknown prefab";
        }

        private string GetMissingUndoReason(Entity entity, in SpatialCandidate candidate)
        {
            Entity owner = ReadUndoComponent<Owner>(entity)?.m_Owner ?? Entity.Null;
            if (owner != Entity.Null && IsPendingUndoDeletion(owner, preview: false))
            {
                return "owner deleted in the same pass";
            }

            if (candidate.IsSegment)
            {
                if (EntityManager.HasComponent<Edge>(entity))
                {
                    return owner == Entity.Null ? "edge without owner" : "edge or end node not restorable";
                }

                return !EntityManager.HasComponent<Lane>(entity) ? "curve without lane" :
                    owner == Entity.Null ? "lane without owner" : "owner has no lane list";
            }

            if (IsBuildingEntity(entity))
            {
                return "building part";
            }

            if (EntityManager.HasBuffer<Game.Objects.SubObject>(entity) &&
                EntityManager.GetBuffer<Game.Objects.SubObject>(entity, true).Length > 0)
            {
                return "has own sub-objects";
            }

            if (!EntityManager.HasComponent<Game.Objects.Transform>(entity))
            {
                return "no transform";
            }

            if (candidate.IsSubElement && !IsStaticObjectEntity(entity) && !IsSpawnPointMarker(entity))
            {
                return "not a static object";
            }

            return "parent or prefab not restorable";
        }

        private int FindOwnerSubNet(Entity owner, Entity edge)
        {
            if (owner == Entity.Null || !EntityManager.HasBuffer<SubNet>(owner))
            {
                return -1;
            }

            DynamicBuffer<SubNet> subNets = EntityManager.GetBuffer<SubNet>(owner, true);
            for (int i = 0; i < subNets.Length; i++)
            {
                if (subNets[i].m_SubNet == edge)
                {
                    return i;
                }
            }

            return -1;
        }

        private void RestoreOwnedNetworkLink(NetworkSnapshot saved, Entity edge)
        {
            if (saved.Owner == Entity.Null)
            {
                return;
            }

            SetUndoComponent(edge, new Owner { m_Owner = saved.Owner });
            if (!saved.InOwnerSubNets || FindOwnerSubNet(saved.Owner, edge) >= 0)
            {
                return;
            }

            // Reuse the slot of the deleted edge if the game has not removed it yet.
            int oldIndex = FindOwnerSubNet(saved.Owner, saved.Original);
            DynamicBuffer<SubNet> subNets = EntityManager.HasBuffer<SubNet>(saved.Owner)
                ? EntityManager.GetBuffer<SubNet>(saved.Owner)
                : EntityManager.AddBuffer<SubNet>(saved.Owner);
            if (oldIndex >= 0)
            {
                subNets[oldIndex] = new SubNet { m_SubNet = edge };
            }
            else
            {
                subNets.Add(new SubNet { m_SubNet = edge });
            }
        }

        private void RemoveOwnedNetworkLink(Entity owner, Entity edge)
        {
            int index = FindOwnerSubNet(owner, edge);
            if (index >= 0)
            {
                EntityManager.GetBuffer<SubNet>(owner).RemoveAt(index);
            }
        }

        private Entity FindPendingSubElementLane()
        {
            foreach ((Entity Original, Entity Owner, bool OwnerPending) lane in m_SubElementLaneUndo)
            {
                if (m_PendingDeletion.Contains(lane.Original))
                {
                    return lane.Original;
                }
            }

            return Entity.Null;
        }

        // Updating the owner lets the game's lane system create the missing lanes again.
        private void RestoreSubElementLanes(Dictionary<Entity, Entity> restoredNetworks,
            Dictionary<Entity, Entity> restoredObjects, ref int restored, ref int skipped)
        {
            if (m_SubElementLaneUndo.Count == 0)
            {
                return;
            }

            HashSet<Entity> owners = new();
            foreach ((Entity Original, Entity Owner, bool OwnerPending) lane in m_SubElementLaneUndo)
            {
                Entity savedOwner = lane.Owner;
                if (lane.OwnerPending)
                {
                    // The restored owner was created with Updated, so its lanes are rebuilt.
                    if (restoredObjects != null && restoredObjects.ContainsKey(savedOwner))
                    {
                        restored++;
                    }
                    else
                    {
                        skipped++;
                    }
                    continue;
                }

                if (restoredNetworks != null &&
                    restoredNetworks.TryGetValue(savedOwner, out Entity replacement) &&
                    replacement != savedOwner)
                {
                    // A restored edge builds its own lanes.
                    restored++;
                    continue;
                }

                Entity owner = savedOwner;
                if (!IsEntityUsable(owner, allowOverridden: true) || !EntityManager.HasBuffer<SubLane>(owner))
                {
                    skipped++;
                    continue;
                }

                owners.Add(owner);
                restored++;
            }

            foreach (Entity owner in owners)
            {
                if (!EntityManager.HasComponent<Updated>(owner))
                {
                    EntityManager.AddComponent<Updated>(owner);
                }
            }

            m_SubElementLaneUndo.Clear();
        }
    }
}
