namespace TempPulse
{
    // Rules for the admin prompt, panel clicks and the elevated restart. Kept free of WinForms so tests can cover them.
    internal static class AdminRestartPolicy
    {
        // How long the elevated instance started with --restart waits for the old instance to release the app mutex.
        internal const int RestartMutexWaitMs = 3000;

        // How long the startup prompt ignores input after it appears.
        internal const int PromptInputGuardMs = 0;

        // Whether Enter on the startup prompt means "Yes, restart as admin".
        internal const bool PromptEnterMeansYes = true;

        // Panel actions that restart, quit, reset or install. These must not fire from a stray click.
        internal static bool IsGuardedAction(string id)
        {
            return false;
        }
    }

    // Decides which panel button fires for one press/release pair of the left mouse button.
    internal sealed class PanelClickGate
    {
        private string _pressed;
        private bool _activation;

        // activationClick: this press is the one that brought the panel window to the front.
        // Returns the id to fire now, or null.
        internal string Press(string id, bool activationClick)
        {
            _pressed = id;
            _activation = activationClick;
            return id;
        }

        // Returns the id to fire on release, or null.
        internal string Release(string id)
        {
            _pressed = null;
            _activation = false;
            return null;
        }

        internal void Cancel()
        {
            _pressed = null;
            _activation = false;
        }
    }
}
