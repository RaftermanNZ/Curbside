using System;
using Unity.Entities;

namespace MedianGrassReplacement.Systems
{
    // Error handling shared by Curbside systems.
    //
    // Left to the game, an exception from a system's OnGamePreload switches
    // that system off for the rest of the session, and an exception from its
    // OnUpdate is reported again on every frame it repeats. Here an error
    // pauses the system for the current city only. At the next city load the
    // system runs its normal reset, and only once that reset has succeeded is
    // it switched back on, so it never continues with half-cleared state.
    //
    // Player choices are saved on roads and nodes. A pause leaves them alone;
    // only the system's generated visuals are cleaned up.
    internal class ErrorRecovery
    {
        private bool _errorStopped;

        // True while the system is paused by an error.
        internal bool ErrorStopped => _errorStopped;

        // From a system's error handler: pause the system for the rest of
        // this city, then run its optional cleanup. A cleanup failure is
        // logged and cannot keep the system running.
        internal void Fail(ComponentSystemBase system, Exception error, string message, Action cleanup = null)
        {
            system.Enabled = false;
            MarkStopped();
            if (cleanup != null)
            {
                try { cleanup(); }
                catch (Exception failure) { Mod.Log.Warn(system.GetType().Name + ": cleanup after an error failed: " + failure.Message); }
            }
            Mod.Log.Error(message + " Paused until the next city load. " + error);
        }

        // From OnGamePreload, wrapping the system's own reset. A reset that
        // throws pauses an enabled system for this load. A system paused by
        // an error is switched back on after a reset that succeeds. A system
        // that switched itself off for its own reasons is left as it is.
        internal void Reset(ComponentSystemBase system, Action reset)
        {
            BeforeReset();
            try { reset?.Invoke(); }
            catch (Exception error)
            {
                if (system.Enabled) { system.Enabled = false; MarkStopped(); }
                Mod.Log.Error(system.GetType().Name + ": reset before the city load failed; paused for this city and retried at the next load. " + error);
                return;
            }
            if (!_errorStopped) return;
            ClearStopped();
            system.Enabled = true;
            Mod.Log.Info(system.GetType().Name + ": starting again after an earlier error.");
        }

        protected virtual void MarkStopped() { _errorStopped = true; }
        protected virtual void ClearStopped() { _errorStopped = false; }
        protected virtual void BeforeReset() { }
    }
}
