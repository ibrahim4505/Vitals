using System;

namespace TempPulse
{
    // Rules for the admin prompt, panel clicks and the elevated restart. Kept free of WinForms so tests can cover them.
    internal static class AdminRestartPolicy
    {
        // How long the elevated instance started with --restart waits for the old instance to release the app mutex.
        // The old instance releases it only after its whole shutdown (poll join, sensor and ETW dispose), which can
        // take more than 3 s; if the wait runs out, no Vitals is left running.
        internal const int RestartMutexWaitMs = 15000;

        // How long the startup prompt ignores input after it appears. It opens over the panel shortly after the panel
        // paints, so a click aimed at the panel can otherwise land on "Yes".
        internal const int PromptInputGuardMs = 600;

        // Panel actions that restart, quit, reset or install. These must not fire from the click that only brings
        // the panel to the front. closeQuits: the header X quits Vitals instead of hiding the panel.
        internal static bool IsGuardedAction(string id, bool closeQuits)
        {
            switch (id)
            {
                case "admin_fps":
                case "about_admin":
                case "about_exit":
                case "about_reset":
                case "about_update":
                case "about_pawnio":
                case "about_pawnio_repair":
                    return true;
                case "close":
                    return closeQuits;
                default:
                    return false;
            }
        }
    }

    // Decides which panel button fires for one press/release pair of the left mouse button.
    // A button fires on release, only when the press and the release are on the same button,
    // and a guarded button never fires from the press that activated the window.
    internal sealed class PanelClickGate
    {
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int HTCLIENT = 1;

        // A WM_MOUSEACTIVATE counts for the next press only within this time.
        internal const int ActivationWindowMs = 500;

        private string _pressed;
        private bool _guardedActivation;

        // WM_MOUSEACTIVATE lParam: hit-test code in the low word, the mouse message in the high word.
        internal static bool IsLeftClientActivation(IntPtr lParam)
        {
            long v = lParam.ToInt64();
            return (v & 0xFFFF) == HTCLIENT && ((v >> 16) & 0xFFFF) == WM_LBUTTONDOWN;
        }

        // Never returns 0, which means "no activation pending". Tick 0 becomes the tick before it, so that a press
        // in the same tick is not earlier than its activation.
        internal static int MarkTick(int nowTick)
        {
            return nowTick == 0 ? -1 : nowTick;
        }

        internal static bool IsRecentActivation(int nowTick, int markTick)
        {
            if (markTick == 0) return false;
            int elapsed = unchecked(nowTick - markTick);
            return elapsed >= 0 && elapsed <= ActivationWindowMs;
        }

        // guarded: AdminRestartPolicy.IsGuardedAction for this button. activationClick: this press brought the
        // panel window to the front. Nothing fires on press.
        internal void Press(string id, bool guarded, bool activationClick)
        {
            _pressed = id;
            _guardedActivation = guarded && activationClick;
        }

        // Returns the id to fire on release, or null.
        internal string Release(string id)
        {
            string pressed = _pressed;
            bool blocked = _guardedActivation;
            _pressed = null;
            _guardedActivation = false;
            if (pressed == null || id != pressed || blocked) return null;
            return pressed;
        }

        internal void Cancel()
        {
            _pressed = null;
            _guardedActivation = false;
        }
    }
}
