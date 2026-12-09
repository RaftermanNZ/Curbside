using System;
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
    internal sealed class CityLoadStart
    {
        private bool _started;

        // Call from OnGamePreload: a new load is starting.
        internal void Reset() { _started = false; }

        // True once per load, for whichever callback comes first.
        internal bool Begin()
        {
            if (_started) return false;
            _started = true;
            return true;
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

        // Per-frame work limits are raised while the loading screen hides the
        // frames, so the first pass finishes before the city is shown.
        internal const double LoadingBudgetMs = 12;
        internal static double Budget(double normalMs) => Loading ? Math.Max(normalMs, LoadingBudgetMs) : normalMs;
        internal static int Count(int normal) => Loading ? normal * 8 : normal;
    }
}
