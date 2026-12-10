using Unity.Mathematics;

namespace AreaBulldozer.Tools
{
    public partial class AreaBulldozerToolSystem
    {
        internal const int kVegetationThinningMin = 10;
        internal const int kVegetationThinningMax = 100;

        // Fixed per stroke so preview and deletion pick the same plants; every new click or stroke draws again.
        private uint m_VegetationThinningSeed = 0x9E3779B9u;
        private bool m_VegetationThinningSeedAdvancePending;

        internal static int ClampVegetationThinning(int value) =>
            math.clamp(value <= 0 ? kVegetationThinningMax : value, kVegetationThinningMin, kVegetationThinningMax);

        private static int ActiveVegetationThinning =>
            Mod.Settings?.DeleteTrees == true ? ClampVegetationThinning(Mod.Settings.VegetationThinning) : kVegetationThinningMax;

        private bool PassesVegetationThinning(in SpatialCandidate candidate)
        {
            if (candidate.Kind != SpatialCandidateKind.Vegetation)
            {
                return true;
            }

            int percent = ActiveVegetationThinning;
            if (percent >= kVegetationThinningMax)
            {
                return true;
            }

            uint hash = math.hash(new uint3((uint)candidate.Entity.Index, (uint)candidate.Entity.Version, m_VegetationThinningSeed));
            return hash % 100u < (uint)percent;
        }

        private void MarkVegetationThinningUsed()
        {
            if (ActiveVegetationThinning < kVegetationThinningMax)
            {
                m_VegetationThinningSeedAdvancePending = true;
            }
        }

        // Waits for the button release, then shows the next selection of the remaining plants.
        private void AdvanceVegetationThinningSeedIfDue()
        {
            if (!m_VegetationThinningSeedAdvancePending || ApplyHeld)
            {
                return;
            }

            m_VegetationThinningSeedAdvancePending = false;
            m_VegetationThinningSeed = math.hash(new uint2(m_VegetationThinningSeed, 0x85EBCA6Bu)) | 1u;
            m_LastFilterSnapshot = default;
            m_NextPreviewUpdateTime = 0f;
        }
    }
}
