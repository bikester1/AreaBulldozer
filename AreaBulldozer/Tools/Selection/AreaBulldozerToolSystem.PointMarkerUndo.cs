using Game.Common;
using Game.Objects;
using Unity.Entities;

namespace AreaBulldozer.Tools
{
    public partial class AreaBulldozerToolSystem
    {
        private struct PointMarkerSnapshot
        {
            public bool Marker;
            public bool Activity;
            public bool Native;
            public SpawnLocation? Spawn;
            public Game.Tools.EditorContainer? EditorContainer;
        }

        private PointMarkerSnapshot CapturePointMarker(Entity entity) => new()
        {
            Marker = EntityManager.HasComponent<Marker>(entity),
            Activity = EntityManager.HasComponent<ActivityLocation>(entity),
            Native = EntityManager.HasComponent<Native>(entity),
            Spawn = ReadUndoComponent<SpawnLocation>(entity),
            EditorContainer = ReadUndoComponent<Game.Tools.EditorContainer>(entity)
        };

        private void RestorePointMarker(Entity entity, in PointMarkerSnapshot snapshot)
        {
            if (snapshot.Marker && !EntityManager.HasComponent<Marker>(entity))
            {
                EntityManager.AddComponent<Marker>(entity);
            }
            if (snapshot.Activity && !EntityManager.HasComponent<ActivityLocation>(entity))
            {
                EntityManager.AddComponent<ActivityLocation>(entity);
            }
            if (snapshot.Native && !EntityManager.HasComponent<Native>(entity))
            {
                EntityManager.AddComponent<Native>(entity);
            }
            if (snapshot.EditorContainer is Game.Tools.EditorContainer container)
            {
                SetUndoComponent(entity, container);
            }
            if (snapshot.Spawn is SpawnLocation spawn)
            {
                // Created/Updated lets the game's connection system resolve rebuilt lanes.
                if (!IsEntityUsable(spawn.m_ConnectedLane1, allowOverridden: true))
                {
                    spawn.m_ConnectedLane1 = Entity.Null;
                    spawn.m_CurvePosition1 = 0f;
                }
                if (!IsEntityUsable(spawn.m_ConnectedLane2, allowOverridden: true))
                {
                    spawn.m_ConnectedLane2 = Entity.Null;
                    spawn.m_CurvePosition2 = 0f;
                }
                if (!IsEntityUsable(spawn.m_AccessRestriction, allowOverridden: true))
                {
                    spawn.m_AccessRestriction = Entity.Null;
                }

                SetUndoComponent(entity, spawn);
            }
        }
    }
}
