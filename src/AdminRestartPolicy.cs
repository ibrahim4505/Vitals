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

        // Whether Enter on the startup prompt means "Yes, restart as admin". It does not: elevation needs a deliberate click.
        internal const bool PromptEnterMeansYes = false;

        // Panel actions that restart, quit, reset or install. These must not fire from the click that only brings
        // the panel to the front.
        internal static bool IsGuardedAction(string id)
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
        private string _pressed;
        private bool _activation;

        // activationClick: this press is the one that brought the panel window to the front.
        // Returns the id to fire now, or null. Nothing fires on press.
        internal string Press(string id, bool activationClick)
        {
            _pressed = id;
            _activation = activationClick;
            return null;
        }

        // Returns the id to fire on release, or null.
        internal string Release(string id)
        {
            string pressed = _pressed;
            bool activation = _activation;
            _pressed = null;
            _activation = false;
            if (pressed == null || id != pressed) return null;
            if (activation && AdminRestartPolicy.IsGuardedAction(pressed)) return null;
            return pressed;
        }

        internal void Cancel()
        {
            _pressed = null;
            _activation = false;
        }
    }
}
