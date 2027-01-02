using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Visual-only thunderstorm and rain optimizer (opt-in, Off by default):
    /// - Smooths single-frame thunderstorm lightning RGB spikes in ModifySunLightColor
    ///   (zero MonoMod hooks) so the tile lightmap avoids full-screen sky-light invalidation hitches.
    ///   Normal day/night drift (&lt;= 8/channel) and non-rain biome tints pass through untouched.
    /// - Retires far off-screen raindrops in On_Rain.Update using zoom-aware cached viewport bounds
    ///   before vanilla runs tile-collision checks and splash-dust spawns.
    /// - Scales Main.maxRaining strictly inside Rain.MakeRain (restored in finally so fishing power,
    ///   NPC spawns, and weather logic stay 100% vanilla).
    /// Zero overlap with MobilePerfSuite (MobilePerfSuite only hooks Main.DrawRain).
    /// </summary>
    public class StormAndRainOptimizerSystem : ModSystem
    {
        private static bool _rainHooksAttached;
        private static bool _hasPrevSun;
        private static Color _prevTileColor;
        private static Color _prevBgColor;
        private static uint _lastSmoothTick = uint.MaxValue;
        private static Color _smoothedTileColor;
        private static Color _smoothedBgColor;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ;
        }

        public override void Load()
        {
            if (Main.dedServ)
                return;

            try
            {
                On_Rain.MakeRain += OnMakeRain;
                On_Rain.Update += OnRainUpdate;
                _rainHooksAttached = true;
                PatchHealthRegistry.RecordActive("Vanilla.StormAndRain", "Terraria", 2, "MakeRain + Rain.Update + SunLightSmooth");
            }
            catch (Exception ex)
            {
                DetachRainHooks();
                PatchHealthRegistry.RecordAutoDisabled("Vanilla.StormAndRain", "Terraria", ex.Message, Mod);
            }
        }

        public override void Unload()
        {
            DetachRainHooks();
            ResetSunSmoothing();
        }

        public override void OnWorldUnload()
        {
            ResetSunSmoothing();
        }

        private static void DetachRainHooks()
        {
            if (_rainHooksAttached)
            {
                On_Rain.MakeRain -= OnMakeRain;
                On_Rain.Update -= OnRainUpdate;
                _rainHooksAttached = false;
            }
        }

        private static void ResetSunSmoothing()
        {
            _hasPrevSun = false;
            _lastSmoothTick = uint.MaxValue;
            _prevTileColor = default;
            _prevBgColor = default;
            _smoothedTileColor = default;
            _smoothedBgColor = default;
        }

        private static bool IsActiveRuntime()
        {
            return OptimizerCache.OptimizeStormAndRain &&
                OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                !Main.gameMenu &&
                Main.raining;
        }

        private static float GetRainSpawnKeepFactor()
        {
            int tier = OptimizerCache.EffectiveProfileQualityTier;
            float factor = tier >= 3 ? 0.25f : (tier >= 2 ? 0.35f : 0.50f);
            if (OptimizerCache.AdaptiveStressHeavy)
                factor *= 0.50f;
            else if (OptimizerCache.AdaptiveStressActive)
                factor *= 0.70f;
            return Math.Max(0.10f, factor);
        }

        private static void OnMakeRain(On_Rain.orig_MakeRain orig)
        {
            if (!IsActiveRuntime())
            {
                orig();
                return;
            }

            float saved = Main.maxRaining;
            try
            {
                Main.maxRaining = saved * GetRainSpawnKeepFactor();
                orig();
            }
            finally
            {
                Main.maxRaining = saved;
            }
        }

        private static void OnRainUpdate(On_Rain.orig_Update orig, Rain self)
        {
            if (OptimizerCache.OptimizeStormAndRain &&
                OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                self != null &&
                self.active &&
                !Main.gameMenu &&
                Main.raining &&
                OptimizerCache.HasValidViewportBounds)
            {
                Vector2 pos = self.position;
                if (pos.X < OptimizerCache.RainMinX ||
                    pos.X > OptimizerCache.RainMaxX ||
                    pos.Y < OptimizerCache.RainMinY ||
                    pos.Y > OptimizerCache.RainMaxY)
                {
                    self.active = false;
                    return;
                }
            }

            orig(self);
        }

        public override void ModifySunLightColor(ref Color tileColor, ref Color backgroundColor)
        {
            if (Main.dedServ)
                return;

            if (!OptimizerCache.OptimizeStormAndRain || !OptimizerCache.ConfigLoaded || Main.gameMenu)
            {
                _hasPrevSun = false;
                return;
            }

            uint tick = Main.GameUpdateCount;
            if (!_hasPrevSun)
            {
                _prevTileColor = tileColor;
                _prevBgColor = backgroundColor;
                _smoothedTileColor = tileColor;
                _smoothedBgColor = backgroundColor;
                _hasPrevSun = true;
                _lastSmoothTick = tick;
                return;
            }

            if (tick == _lastSmoothTick)
            {
                tileColor = _smoothedTileColor;
                backgroundColor = _smoothedBgColor;
                return;
            }
            _lastSmoothTick = tick;

            int jump = Math.Max(MaxChannelDelta(tileColor, _prevTileColor), MaxChannelDelta(backgroundColor, _prevBgColor));
            if (jump <= 8 || !Main.raining || OptimizerCache.PreserveVanillaVisuals)
            {
                _prevTileColor = tileColor;
                _prevBgColor = backgroundColor;
                _smoothedTileColor = tileColor;
                _smoothedBgColor = backgroundColor;
                return;
            }

            int maxStep = OptimizerCache.AdaptiveStressHeavy ? 6 : (OptimizerCache.AdaptiveStressActive ? 9 : 12);
            _smoothedTileColor = StepToward(_prevTileColor, tileColor, maxStep);
            _smoothedBgColor = StepToward(_prevBgColor, backgroundColor, maxStep);
            _prevTileColor = _smoothedTileColor;
            _prevBgColor = _smoothedBgColor;
            tileColor = _smoothedTileColor;
            backgroundColor = _smoothedBgColor;
        }

        private static int MaxChannelDelta(Color a, Color b)
        {
            int d = Math.Abs(a.R - b.R);
            int dg = Math.Abs(a.G - b.G);
            int db = Math.Abs(a.B - b.B);
            if (dg > d) d = dg;
            if (db > d) d = db;
            return d;
        }

        private static Color StepToward(Color from, Color to, int maxStep)
        {
            return new Color(
                StepChannel(from.R, to.R, maxStep),
                StepChannel(from.G, to.G, maxStep),
                StepChannel(from.B, to.B, maxStep),
                to.A);
        }

        private static byte StepChannel(byte from, byte to, int maxStep)
        {
            int delta = to - from;
            if (delta > maxStep)
                delta = maxStep;
            else if (delta < -maxStep)
                delta = -maxStep;
            return (byte)(from + delta);
        }
    }
}
