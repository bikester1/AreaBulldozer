using UnityEngine.InputSystem;

namespace AreaBulldozer.Tools
{
    public partial class AreaBulldozerToolSystem
    {
        // Left/right click come from the game's tool actions: rebindable, gamepad-ready and shown in the input hints.
        private bool m_SecondaryActionEnabled;

        private bool ApplyPressedThisFrame => applyAction?.WasPressedThisFrame() == true;
        private bool ApplyReleasedThisFrame => applyAction?.WasReleasedThisFrame() == true;
        private bool ApplyHeld => applyAction?.IsPressed() == true;
        private bool SecondaryPressedThisFrame => secondaryApplyAction?.WasPressedThisFrame() == true;
        private bool SecondaryHeld => secondaryApplyAction?.IsPressed() == true;

        // Esc keeps its own meaning (cancel the whole shape); the game's cancel action also uses right click.
        private static bool CancelKeyPressedThisFrame => Keyboard.current?.escapeKey.wasPressedThisFrame == true;

        // Pointer movement while rotating has no game action.
        private static float PointerDeltaX => Mouse.current?.delta.ReadValue().x ?? 0f;

        private void EnableToolActions()
        {
            if (applyAction != null) applyAction.shouldBeEnabled = true;
            m_SecondaryActionEnabled = false;
            UpdateSecondaryActionState();
        }

        // Right click is only offered where it does something, so the hint bar stays accurate.
        private void UpdateSecondaryActionState()
        {
            bool needed = AssetPickerActive || IsRotatableSelection || UsePolylineBrush || UseFreeAreaPolygon;
            if (needed == m_SecondaryActionEnabled || secondaryApplyAction == null) return;
            secondaryApplyAction.shouldBeEnabled = needed;
            m_SecondaryActionEnabled = needed;
        }
    }
}
