using AreaBulldozer.Diagnostics;
using System;
using System.Globalization;

namespace AreaBulldozer.Tools
{
    // Debug only (PerfTrace.Enabled): forces two full garbage collections per build.
    public partial class AreaBulldozerToolSystem
    {
#pragma warning disable CS0162 // Unreachable while PerfTrace.Enabled is false.
        private long BeginSpatialMemoryMeasurement()
        {
            if (!PerfTrace.Enabled)
            {
                return 0;
            }

            try
            {
                // New containers, otherwise reused capacity hides the real size.
                ReleaseSpatialIndexMemory();
                return GC.GetTotalMemory(true);
            }
            catch (Exception exception)
            {
                TryLogSpatialMemory("[Memory] measurement could not start: " + exception.Message);
                return 0;
            }
        }

        private void EndSpatialMemoryMeasurement(long before, long buildMilliseconds)
        {
            if (!PerfTrace.Enabled || before <= 0)
            {
                return;
            }

            try
            {
                long after = GC.GetTotalMemory(true);
                long delta = after - before;

                int mainCandidates = m_SpatialIndex?.CountStoredCandidates() ?? 0;
                int edgeCandidates = m_NetworkEdgeSource?.Index.CountStoredCandidates() ?? 0;
                int curveCandidates = m_SubElementCurveSource?.Index.CountStoredCandidates() ?? 0;
                int curveCacheEntries = (m_NetworkEdgeSource?.Slots.Count ?? 0) +
                    (m_SubElementCurveSource?.Slots.Count ?? 0);

                int layerCandidates = 0;
                int layerEntries = 0;
                int layerChunks = 0;
                int builtLayerObjects = 0;
                if (m_SpatialLayers != null)
                {
                    foreach (SpatialChunkLayer layer in m_SpatialLayers)
                    {
                        layerCandidates += layer.Index.CountStoredCandidates();
                        layerEntries += layer.Entries.Count;
                        layerChunks += layer.Chunks.Count;
                        builtLayerObjects += layer.Count;
                    }
                }

                // Includes prepared parts of disabled filters.
                int objects = m_SpatialIndexedObjectCount + builtLayerObjects +
                    (m_SpatialSubElementsEnabled ? 0 : m_SubElementCurveSource?.ObjectCount ?? 0);
                string bytesPerObject = objects > 0
                    ? (delta / (double)objects).ToString("0", CultureInfo.InvariantCulture)
                    : "-";

                TryLogSpatialMemory(
                    $"[Memory] full spatial index build: +{FormatMegabytes(delta)} MB managed heap " +
                    $"(before {FormatMegabytes(before)} MB, after {FormatMegabytes(after)} MB), " +
                    $"{objects} objects, ~{bytesPerObject} bytes per object. " +
                    $"Stored candidates (multi-cell segments count per cell): main {mainCandidates}, " +
                    $"network edges {edgeCandidates}, sub-element curves {curveCandidates}, " +
                    $"point layers {layerCandidates} ({layerEntries} entries, {layerChunks} chunks). " +
                    $"Curve cache entries: {curveCacheEntries}. " +
                    $"Sub-object links: {m_SpatialAssetVegetation.Count + m_SpatialLinkedProps.Count}. " +
                    $"Build time (without the measuring GC): {buildMilliseconds} ms.");
            }
            catch (Exception exception)
            {
                TryLogSpatialMemory("[Memory] measurement failed: " + exception.Message);
            }
        }
#pragma warning restore CS0162

        private static string FormatMegabytes(long bytes) =>
            (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture);

        private static void TryLogSpatialMemory(string message)
        {
            try
            {
                Mod.Log?.Info(message);
            }
            catch
            {
                // Measuring must never affect gameplay.
            }
        }
    }
}
