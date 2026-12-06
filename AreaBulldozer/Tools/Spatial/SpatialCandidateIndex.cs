using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

namespace AreaBulldozer.Tools
{

    internal sealed class SpatialCandidateIndex
    {
        private readonly float m_CellSize;

        private readonly Dictionary<
            long,
            List<SpatialCandidate>> m_Buckets =
            new();


        private readonly List<SpatialCandidate> m_QueryBuffer =
            new();

        private readonly List<List<SpatialCandidate>> m_BucketPool =
            new();

        public SpatialCandidateIndex(
            float cellSize)
        {
            m_CellSize =
                math.max(
                    1f,
                    cellSize);
        }

        public int CellCount =>
            m_Buckets.Count;

        // Diagnostics only; a multi-cell segment counts once per cell.
        public int CountStoredCandidates()
        {
            int count = 0;
            foreach (List<SpatialCandidate> bucket in m_Buckets.Values)
            {
                count += bucket.Count;
            }

            return count;
        }

        public void Clear()
        {
            foreach (
                List<SpatialCandidate> bucket
                in m_Buckets.Values)
            {
                bucket.Clear();

                m_BucketPool.Add(
                    bucket);
            }

            m_Buckets.Clear();
            m_QueryBuffer.Clear();
        }

        public void Add(
            in SpatialCandidate candidate)
        {
            if (math.all(candidate.Position == candidate.EndPosition))
            {
                long key = GetCellKey(
                    GetCellCoordinate(candidate.Position.x),
                    GetCellCoordinate(candidate.Position.y));
                GetOrCreateBucket(key).Add(candidate);
                return;
            }

            float2 minimum =
                math.min(
                    candidate.Position,
                    candidate.EndPosition);

            float2 maximum =
                math.max(
                    candidate.Position,
                    candidate.EndPosition);

            int minCellX =
                GetCellCoordinate(
                    minimum.x);

            int maxCellX =
                GetCellCoordinate(
                    maximum.x);

            int minCellZ =
                GetCellCoordinate(
                    minimum.y);

            int maxCellZ =
                GetCellCoordinate(
                    maximum.y);

            for (
                int cellZ = minCellZ;
                cellZ <= maxCellZ;
                cellZ++)
            {
                for (
                    int cellX = minCellX;
                    cellX <= maxCellX;
                    cellX++)
                {
                    long key =
                        GetCellKey(
                            cellX,
                            cellZ);

                    GetOrCreateBucket(key).Add(candidate);
                }
            }
        }

        public long AddPoint(
            in SpatialCandidate candidate)
        {
            long key = GetCellKey(
                GetCellCoordinate(candidate.Position.x),
                GetCellCoordinate(candidate.Position.y));

            GetOrCreateBucket(key).Add(candidate);
            return key;
        }

        public void RemoveFromCell(
            long key,
            HashSet<Entity> entities)
        {
            if (entities.Count == 0 ||
                !m_Buckets.TryGetValue(key, out List<SpatialCandidate> bucket))
            {
                return;
            }

            int write = 0;
            for (int read = 0; read < bucket.Count; read++)
            {
                SpatialCandidate candidate = bucket[read];
                if (entities.Contains(candidate.Entity))
                {
                    continue;
                }

                if (write != read)
                {
                    bucket[write] = candidate;
                }

                write++;
            }

            if (write < bucket.Count)
            {
                bucket.RemoveRange(write, bucket.Count - write);
            }

            if (bucket.Count == 0)
            {
                m_Buckets.Remove(key);
                m_BucketPool.Add(bucket);
            }
        }

        private List<SpatialCandidate> GetOrCreateBucket(long key)
        {
            if (m_Buckets.TryGetValue(key, out List<SpatialCandidate> bucket))
            {
                return bucket;
            }

            int poolIndex = m_BucketPool.Count - 1;
            if (poolIndex >= 0)
            {
                bucket = m_BucketPool[poolIndex];
                m_BucketPool.RemoveAt(poolIndex);
            }
            else
            {
                bucket = new();
            }

            m_Buckets.Add(key, bucket);
            return bucket;
        }

        public List<SpatialCandidate> Query(
            float2 center,
            float radius)
        {
            m_QueryBuffer.Clear();
            AppendQuery(center, radius, m_QueryBuffer);
            return m_QueryBuffer;
        }

        public void AppendQuery(
            float2 center,
            float radius,
            List<SpatialCandidate> target)
        {
            int minCellX =
                GetCellCoordinate(
                    center.x - radius);

            int maxCellX =
                GetCellCoordinate(
                    center.x + radius);

            int minCellZ =
                GetCellCoordinate(
                    center.y - radius);

            int maxCellZ =
                GetCellCoordinate(
                    center.y + radius);

            for (
                int cellZ = minCellZ;
                cellZ <= maxCellZ;
                cellZ++)
            {
                for (
                    int cellX = minCellX;
                    cellX <= maxCellX;
                    cellX++)
                {
                    long key =
                        GetCellKey(
                            cellX,
                            cellZ);

                    if (!m_Buckets.TryGetValue(
                            key,
                            out List<SpatialCandidate> bucket))
                    {
                        continue;
                    }

                    for (int index = 0; index < bucket.Count; index++)
                    {
                        SpatialCandidate candidate = bucket[index];
                        if (IsReportedFromCell(in candidate, cellX, cellZ, minCellX, minCellZ))
                        {
                            target.Add(candidate);
                        }
                    }
                }
            }
        }

        // Multi-cell candidates are reported only from their first cell in the query range.
        private bool IsReportedFromCell(
            in SpatialCandidate candidate,
            int cellX,
            int cellZ,
            int queryMinCellX,
            int queryMinCellZ)
        {
            float2 start = candidate.Position;
            float2 end = candidate.EndPosition;

            if (start.x == end.x && start.y == end.y)
            {
                return true;
            }

            int firstCellX = math.max(GetCellCoordinate(math.min(start.x, end.x)), queryMinCellX);
            int firstCellZ = math.max(GetCellCoordinate(math.min(start.y, end.y)), queryMinCellZ);

            return firstCellX == cellX && firstCellZ == cellZ;
        }

        private int GetCellCoordinate(
            float worldCoordinate)
        {
            return (int)math.floor(
                worldCoordinate /
                m_CellSize);
        }

        public int2 GetCell(float2 position) =>
            new(GetCellCoordinate(position.x), GetCellCoordinate(position.y));

        internal static long GetCellKey(
            int cellX,
            int cellZ)
        {
            return
                ((long)cellX << 32) ^
                (uint)cellZ;
        }
    }
}
