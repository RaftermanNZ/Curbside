using System;
using System.Diagnostics;
using Game;
using Game.SceneFlow;

namespace MedianGrassReplacement.Systems
{
    // The game raises OnGameLoaded as soon as a save has been read in. It then
    // keeps the loading screen up for many more frames while textures, meshes
    // and the simulation warm up, with every update phase running, and only
    // raises OnGameLoadingComplete after that. Curbside's visual systems start
    // their per-city pass at OnGameLoaded so the work happens behind the
    // loading screen instead of as a visible wave afterwards. The later
    // callback starts any system that did not see OnGameLoaded for this load.
    //
    // Error pauses and the next-load restart come from ErrorRecovery: call
    // Reset(this, ...) from OnGamePreload and Fail(...) from error handlers.
    internal sealed class CityLoadStart : ErrorRecovery
    {
        private bool _started, _stoppedWhileLoading;

        // A new load is starting.
        protected override void BeforeReset() { _started = false; _stoppedWhileLoading = false; }

        // An error pause after this load's start, while the loading screen is
        // still up, also earns the one fresh start at loading complete
        // described below. A failed reset happens before the start and does
        // not: that system stays paused until a later reset succeeds.
        protected override void MarkStopped() { base.MarkStopped(); if (Loading && _started) _stoppedWhileLoading = true; }

        // From OnGameLoadingComplete. Starts a system that has not started for
        // this load. A system that stopped on an error while the loading screen
        // was up gets one fresh start here, the point it used before the early
        // start existed, so the early start never leaves lines missing where
        // the old start point would have drawn them.
        internal bool AtLoadingComplete(Unity.Entities.ComponentSystemBase system)
        {
            if (Begin()) return true;
            if (!_stoppedWhileLoading) return false;
            _stoppedWhileLoading = false;
            ClearStopped();
            Mod.Log.Warn(system.GetType().Name + ": stopped while the loading screen was up; starting again after load.");
            system.Enabled = true;
            return true;
        }

        // True once per load, for whichever callback comes first. A system
        // paused by an error, including a failed reset, does not start.
        internal bool Begin()
        {
            if (_started || ErrorStopped) return false;
            _started = true;
            return true;
        }

        // From OnGameLoaded. The game disables a system whose OnGameLoaded
        // throws, but only logs an exception from OnGameLoadingComplete. An
        // early start that fails is logged and left for OnGameLoadingComplete
        // to run again, as before this change, so it never disables a system.
        internal void StartEarly(string system, Action start)
        {
            if (!Begin()) return;
            try { start(); }
            catch (Exception error)
            {
                _started = false;
                Mod.Log.Warn(system + ": early load start failed; retrying at loading complete. " + error.Message);
            }
        }

        // OnGamePreload receives GameManager.gameMode, so this is the same
        // mode the load's other callbacks see.
        internal static GameMode Mode
        {
            get { var game = GameManager.instance; return game != null ? game.gameMode : GameMode.None; }
        }

        // True from the start of a load until its loading-complete callbacks
        // have run, i.e. while the loading screen is up.
        internal static bool Loading
        {
            get { var game = GameManager.instance; return game != null && game.isGameLoading; }
        }

        // While the loading screen is up, a pass may continue past its normal
        // per-frame budget until one shared allowance for the frame is used.
        // The allowance is shared by every Curbside system, so the loading
        // screen grows by at most about this much per frame whatever the city
        // size. Work that does not fit continues after load at normal budgets.
        internal const double LoadingFrameMs = 16;
        private static int s_frame = -1;
        private static long s_deadline;
        internal static bool Over(double elapsedMs, double normalMs)
        {
            if (elapsedMs < normalMs) return false;
            if (!Loading) return true;
            int frame = UnityEngine.Time.frameCount;
            long now = Stopwatch.GetTimestamp();
            if (frame != s_frame)
            {
                s_frame = frame;
                s_deadline = now + (long)(LoadingFrameMs * Stopwatch.Frequency / 1000.0);
            }
            return now >= s_deadline;
        }
        internal static int Count(int normal) => Loading ? normal * 8 : normal;
    }
}
