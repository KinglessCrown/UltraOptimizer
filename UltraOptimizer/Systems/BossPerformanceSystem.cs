using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Utilities;
using Terraria;
using Terraria.Audio;
using Terraria.Graphics;
using Terraria.Graphics.Light;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// High-impact lighting, audio, and modded boss render-target optimizer (NoxusBoss + WoTM):
    /// 1) Safe zero-cost ambient brightness boost via ModSystem.ModifyLightingBrightness (1.00-1.06x).
    /// 2) Off-screen boss Lighting.AddLight(int, int, float, float, float) cull (+18 tiles buffer; zero visual loss on screen).
    /// 3) Standalone Lighting.LightTiles half-rate cadence on heavy tiers (auto-yielded to MobilePerfSuite).
    /// 4) Boss SoundPlayer.Play_Inner spam throttle (never blocks global, UI, dialogue, or looping updateCallback sounds).
    /// 5) Render-target cadence throttling for heavy NoxusBoss &amp; WoTM offscreen targets (2-call warmup + resize grace).
    /// 6) Cosmetic NoxusBoss/WoTM distortion target guards + live WoTGConfig sync (fully restored on unload).
    /// </summary>
    public class BossPerformanceSystem : ModSystem
    {
        private delegate SlotId OrigPlayInnerDelegate(SoundPlayer self, in SoundStyle style, Vector2? position, SoundUpdateCallback updateCallback);
        private delegate SlotId HookPlayInnerDelegate(OrigPlayInnerDelegate orig, SoundPlayer self, in SoundStyle style, Vector2? position, SoundUpdateCallback updateCallback);

        // Boss sound spam limiter state (zero-alloc per-SoundPath repeat tracker)
        private static uint _lastLightTick;
        private static int _bossOnscreenLightsThisTick;
        private static uint _lastSoundTick;
        private static int _bossPosSoundsThisTick;
        private static int _bossGlobalSoundsThisTick;
        private const int SoundDedupMask = 31;
        private static readonly string[] _recentSoundPaths = new string[32];
        private static readonly uint[] _recentSoundTicks = new uint[32];
        private static readonly byte[] _recentSoundCounts = new byte[32];
        private static bool _lastBossState;
        private static bool _loggedTerminusGuard;

        // Standalone Lighting.LightTiles cadence state (auto-yielded to MobilePerfSuite)
        private static bool _lightTilesHookAttached;
        private static bool _lightTilesHasPrev;
        private static int _lightTilesSkippedConsecutive;
        private static int _lastLightFirstX;
        private static int _lastLightFirstY;
        private static int _lastLightSpanX;
        private static int _lastLightSpanY;
        private static LightMode _lastLightCadenceMode;

        // Compiled Luminance MetaballType.ClearInstances() delegate for WoTM HeatDistortionMetaball suppression
        private static Action<object> _clearMetaballInstances;

        // Per-slot invocation counter & resize/idle-GC guard state (immune to 120 FPS draw-frame parity lock)
        private static int _lastScreenW;
        private static int _lastScreenH;
        private static int _resizeGraceFrames = 4;
        private static readonly byte[] _slotWarmup = new byte[24];
        private static readonly uint[] _slotLastTick = new uint[24];
        private static readonly uint[] _slotCalls = new uint[24];

        // Calamity DoGVisualsManager active-target predicates (prevents burning RT cadence warmup when DoG is absent)
        private static Func<bool> _dogShouldDrawBg;
        private static Func<bool> _dogShouldDrawFg;

        // Live WoTGConfig sync state
        private static Type _wotgConfigType;
        private static object _wotgConfigInstance;
        private static PropertyInfo _wotgShatterProp;
        private static bool _origWotgShatter;
        private static bool _hasOrigWotgShatter;
        private static bool _hasAppliedWotgConfig;
        private static bool _lastWotgConfigApplied;

        public override void Load()
        {
            if (Main.dedServ)
                return;

            Array.Clear(_slotWarmup, 0, _slotWarmup.Length);
            Array.Clear(_slotLastTick, 0, _slotLastTick.Length);
            Array.Clear(_slotCalls, 0, _slotCalls.Length);
            _loggedTerminusGuard = false;
            _resizeGraceFrames = 4;
            _lastScreenW = Main.screenWidth;
            _lastScreenH = Main.screenHeight;
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            // Attach configurable AddLight & Play_Inner hooks in PostSetupContent (after ModConfig.OnLoaded)
            OptimizerCache.BossAddLightHookLoaded = false;
            OptimizerCache.BossAddLightVec2Only = false;
            OptimizerCache.BossSoundHookLoaded = false;

            if (!OptimizerCache.IsBossStormProfileEligible)
            {
                if (OptimizerCache.CullOffscreenBossLighting || OptimizerCache.ThrottleBossSoundSpam)
                {
                    Mod.Logger.Info(
                        $"BossPerf: skipped boss AddLight & Sound hooks on {OptimizerCache.EffectiveProfileLabel} profile (disabled for high-end/vanilla).");
                }
            }

            if (OptimizerCache.CullOffscreenBossLighting && OptimizerCache.IsBossStormProfileEligible)
            {
                if (OptimizerCache.ShouldCooperateWithMobilePerf)
                {
                    // Yield Lighting.AddLight(int,int,...) & LightingEngine.AddLight to MobilePerfSuite
                    // (EntityReplayPatch + MobilePerfEntityLight), and guard only the unhooked Vector2
                    // overloads during boss fights to stop 67k/s projectile light storms (e.g. Providence HolyBurnOrb).
                    OptimizerCache.RecordMobilePerfAbort("BossAddLightTileHook");
                    try
                    {
                        int vecHooks = 0;
                        MethodInfo addVecFloats = typeof(Lighting).GetMethod(
                            "AddLight",
                            BindingFlags.Static | BindingFlags.Public,
                            null,
                            new[] { typeof(Vector2), typeof(float), typeof(float), typeof(float) },
                            null);
                        if (addVecFloats != null)
                        {
                            MonoModHooks.Add(
                                addVecFloats,
                                (Action<Action<Vector2, float, float, float>, Vector2, float, float, float>)OnAddLightVec2Floats);
                            vecHooks++;
                        }

                        MethodInfo addVecRgb = typeof(Lighting).GetMethod(
                            "AddLight",
                            BindingFlags.Static | BindingFlags.Public,
                            null,
                            new[] { typeof(Vector2), typeof(Vector3) },
                            null);
                        if (addVecRgb != null)
                        {
                            MonoModHooks.Add(
                                addVecRgb,
                                (Action<Action<Vector2, Vector3>, Vector2, Vector3>)OnAddLightVec2Rgb);
                            vecHooks++;
                        }

                        if (vecHooks > 0)
                        {
                            OptimizerCache.BossAddLightHookLoaded = true;
                            OptimizerCache.BossAddLightVec2Only = true;
                            Mod.Logger.Info($"BossPerf: MobilePerfSuite-safe boss Lighting.AddLight(Vector2) guard active ({vecHooks} hook(s); tile overload yielded).");
                        }
                    }
                    catch (Exception ex)
                    {
                        Mod.Logger.Warn($"BossPerf Vector2 AddLight hook skipped: {ex.Message}");
                    }
                }
                else
                {
                    try
                    {
                        MethodInfo addLight = typeof(Lighting).GetMethod(
                            "AddLight",
                            BindingFlags.Static | BindingFlags.Public,
                            null,
                            new[] { typeof(int), typeof(int), typeof(float), typeof(float), typeof(float) },
                            null);

                        if (addLight != null)
                        {
                            MonoModHooks.Add(
                                addLight,
                                (Action<Action<int, int, float, float, float>, int, int, float, float, float>)OnAddLightTile);
                            OptimizerCache.BossAddLightHookLoaded = true;
                            Mod.Logger.Info("BossPerf: off-screen boss Lighting.AddLight cull active (+18 tile safety buffer).");
                        }
                    }
                    catch (Exception ex)
                    {
                        Mod.Logger.Warn($"BossPerf AddLight hook skipped: {ex.Message}");
                    }
                }
            }

            // Standalone tile lighting update-rate cadence for PC / non-MobilePerfSuite Android
            // (auto-yielded when MobilePerfSuite's MobilePerfLighting is active; lazy-attaches live if switched on later).
            if (OptimizerCache.ShouldYieldMobilePerfLightingCadence)
            {
                OptimizerCache.RecordMobilePerfAbort("LightingCadenceHook");
            }
            else if (OptimizerCache.IsBossStormProfileEligible ||
                OptimizerCache.LightingUpdateRate == LightingUpdateRateMode.Half ||
                OptimizerCache.LightingUpdateRate == LightingUpdateRateMode.Third)
            {
                TryAttachLightTilesHook();
            }

            if (OptimizerCache.ThrottleBossSoundSpam && OptimizerCache.IsBossStormProfileEligible)
            {
                try
                {
                    MethodInfo playInner = typeof(SoundPlayer).GetMethod(
                        "Play_Inner",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                        null,
                        new[] { typeof(SoundStyle).MakeByRefType(), typeof(Vector2?), typeof(SoundUpdateCallback) },
                        null);

                    if (playInner != null)
                    {
                        MonoModHooks.Add(playInner, (HookPlayInnerDelegate)OnPlayInner);
                        OptimizerCache.BossSoundHookLoaded = true;
                        Mod.Logger.Info("BossPerf: boss SoundPlayer.Play_Inner spam throttle active.");
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"BossPerf PlaySound hook skipped: {ex.Message}");
                }
            }

            if (ModLoader.TryGetMod("Luminance", out Mod lum) && lum.Code != null)
            {
                BindMetaballClearInstances(lum.Code);
            }

            if (ModLoader.TryGetMod("NoxusBoss", out Mod noxus) && noxus.Code != null)
            {
                SetupNoxusBossOptimizations(noxus.Code);
            }

            if (ModLoader.TryGetMod("WoTM", out Mod wotm) && wotm.Code != null)
            {
                SetupWotmOptimizations(wotm.Code);
            }

            if (ModLoader.TryGetMod("InfernumMode", out Mod infernum) && infernum.Code != null)
            {
                SetupInfernumRtOptimizations(infernum.Code);
            }

            if (ModLoader.TryGetMod("CatalystMod", out Mod catalyst) && catalyst.Code != null)
            {
                SetupCatalystRtOptimizations(catalyst.Code);
            }

            if (ModLoader.TryGetMod("CalamityMod", out Mod calamity) && calamity.Code != null)
            {
                SetupCalamityDoGRtOptimization(calamity.Code);
            }
        }

        public override void OnWorldLoad()
        {
            if (Main.dedServ)
                return;

            Array.Clear(_slotWarmup, 0, _slotWarmup.Length);
            Array.Clear(_slotLastTick, 0, _slotLastTick.Length);
            Array.Clear(_slotCalls, 0, _slotCalls.Length);
            _resizeGraceFrames = 4;
            _lastLightTick = 0;
            _bossOnscreenLightsThisTick = 0;
            _lastSoundTick = 0;
            _bossPosSoundsThisTick = 0;
            _bossGlobalSoundsThisTick = 0;
            Array.Clear(_recentSoundTicks, 0, _recentSoundTicks.Length);
        }

        public override void ModifyTransformMatrix(ref SpriteViewMatrix Transform)
        {
            if (Main.dedServ || Main.gameMenu || (!_lightTilesHookAttached && OptimizerCache.BossRenderTargetCadence == BossRtCadenceMode.Off))
                return;

            if (Main.screenWidth != _lastScreenW || Main.screenHeight != _lastScreenH)
            {
                _lastScreenW = Main.screenWidth;
                _lastScreenH = Main.screenHeight;
                _resizeGraceFrames = OptimizerCache.IsDynamicResScaleEnabled ? 1 : 4;
                Array.Clear(_slotWarmup, 0, _slotWarmup.Length);
                Array.Clear(_slotLastTick, 0, _slotLastTick.Length);
                Array.Clear(_slotCalls, 0, _slotCalls.Length);
            }
            else if (_resizeGraceFrames > 0)
            {
                _resizeGraceFrames--;
            }
        }

        public override void ModifyLightingBrightness(ref float scale)
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            float boost = OptimizerCache.LightingBrightness;
            if (!float.IsFinite(boost) || !(boost > 1.0001f))
                return;

            float orig = scale;
            if (!float.IsFinite(orig))
                return;

            float boosted = orig * boost;
            if (!float.IsFinite(boosted))
                return;

            // Clamp at 1.06f when orig <= 1.06f to prevent light-map overflow glitches
            if (orig <= 1.06f && boosted > 1.06f)
                boosted = 1.06f;

            scale = boosted;
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            if (!_lightTilesHookAttached &&
                !OptimizerCache.ShouldYieldMobilePerfLightingCadence &&
                OptimizerCache.EffectiveLightingUpdateRate != LightingUpdateRateMode.Full)
            {
                TryAttachLightTilesHook();
            }

            bool bossChanged = _lastBossState != OptimizerCache.AnyBossAlive;
            _lastBossState = OptimizerCache.AnyBossAlive;

            if (_wotgConfigType != null && !OptimizerCache.ExternalConfigUiOpen && (bossChanged || Main.GameUpdateCount % 30 == 17))
                SyncWotgConfig();
        }

        private static void RestoreWotgConfig()
        {
            if (_wotgConfigInstance != null && _hasAppliedWotgConfig && _lastWotgConfigApplied)
            {
                if (_hasOrigWotgShatter && _wotgShatterProp != null && _wotgShatterProp.CanWrite)
                {
                    try { _wotgShatterProp.SetValue(_wotgConfigInstance, _origWotgShatter); } catch { }
                }
            }

            _hasAppliedWotgConfig = false;
            _lastWotgConfigApplied = false;
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreWotgConfig();
            _lastBossState = false;
            _lastLightTick = 0;
            _bossOnscreenLightsThisTick = 0;
            _lightTilesHasPrev = false;
            _lightTilesSkippedConsecutive = 0;
            _lastSoundTick = 0;
            _bossPosSoundsThisTick = 0;
            _bossGlobalSoundsThisTick = 0;
            Array.Clear(_recentSoundPaths, 0, _recentSoundPaths.Length);
            Array.Clear(_recentSoundTicks, 0, _recentSoundTicks.Length);
            Array.Clear(_recentSoundCounts, 0, _recentSoundCounts.Length);
            _resizeGraceFrames = 4;
            Array.Clear(_slotWarmup, 0, _slotWarmup.Length);
            Array.Clear(_slotLastTick, 0, _slotLastTick.Length);
            Array.Clear(_slotCalls, 0, _slotCalls.Length);
        }

        public override void Unload()
        {
            if (_lightTilesHookAttached)
            {
                On_Lighting.LightTiles -= OnLightTiles;
                _lightTilesHookAttached = false;
            }

            RestoreWotgConfig();

            _lastLightTick = 0;
            _bossOnscreenLightsThisTick = 0;
            _lightTilesHasPrev = false;
            _lightTilesSkippedConsecutive = 0;
            _lastLightFirstX = 0;
            _lastLightFirstY = 0;
            _lastLightSpanX = 0;
            _lastLightSpanY = 0;
            _lastSoundTick = 0;
            _bossPosSoundsThisTick = 0;
            _bossGlobalSoundsThisTick = 0;
            Array.Clear(_recentSoundPaths, 0, _recentSoundPaths.Length);
            Array.Clear(_recentSoundTicks, 0, _recentSoundTicks.Length);
            Array.Clear(_recentSoundCounts, 0, _recentSoundCounts.Length);
            _lastScreenW = 0;
            _lastScreenH = 0;
            _resizeGraceFrames = 4;
            Array.Clear(_slotWarmup, 0, _slotWarmup.Length);
            Array.Clear(_slotLastTick, 0, _slotLastTick.Length);
            Array.Clear(_slotCalls, 0, _slotCalls.Length);

            _wotgConfigType = null;
            _wotgConfigInstance = null;
            _wotgShatterProp = null;
            _loggedTerminusGuard = false;
            _hasOrigWotgShatter = false;
            _hasAppliedWotgConfig = false;
            _lastWotgConfigApplied = false;
            _lastBossState = false;
            _clearMetaballInstances = null;
            _dogShouldDrawBg = null;
            _dogShouldDrawFg = null;
        }

        private void TryAttachLightTilesHook()
        {
            if (_lightTilesHookAttached || Main.dedServ || OptimizerCache.ShouldYieldMobilePerfLightingCadence)
                return;

            try
            {
                On_Lighting.LightTiles += OnLightTiles;
                _lightTilesHookAttached = true;
                Mod.Logger.Info("BossPerf: standalone Lighting.LightTiles cadence active (Full/Half/Third).");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"BossPerf Lighting.LightTiles cadence hook skipped: {ex.Message}");
            }
        }

        // =====================================================================
        // Standalone Lighting.LightTiles Cadence (Non-MobilePerfSuite)
        // =====================================================================
        private static void OnLightTiles(On_Lighting.orig_LightTiles orig, int firstX, int lastX, int firstY, int lastY)
        {
            int spanX = lastX - firstX;
            int spanY = lastY - firstY;
            LightMode mode = Lighting.Mode;

            int maxSkip = 0;
            if (!Main.gameMenu &&
                OptimizerCache.ConfigLoaded &&
                !OptimizerCache.ShouldYieldMobilePerfLightingCadence)
            {
                LightingUpdateRateMode rate = OptimizerCache.EffectiveLightingUpdateRate;
                maxSkip = rate switch
                {
                    LightingUpdateRateMode.Third => 2,
                    LightingUpdateRateMode.Half => 1,
                    _ => 0
                };
            }

            int maxTileShift = maxSkip >= 2 ? 4 : 6;
            if (maxSkip > 0 &&
                _resizeGraceFrames <= 0 &&
                _lightTilesHasPrev &&
                _lightTilesSkippedConsecutive < maxSkip &&
                mode == _lastLightCadenceMode &&
                spanX == _lastLightSpanX &&
                spanY == _lastLightSpanY &&
                Math.Abs(firstX - _lastLightFirstX) <= maxTileShift &&
                Math.Abs(firstY - _lastLightFirstY) <= maxTileShift)
            {
                // Terraria pads LightTiles by ~45 OffScreenTiles on all sides, so skipping 1-2 frames
                // while camera shift stays within safe bounds reuses the pre-lit LightMap with zero dark edges.
                _lightTilesSkippedConsecutive++;
                return;
            }

            _lightTilesSkippedConsecutive = 0;
            _lightTilesHasPrev = true;
            _lastLightFirstX = firstX;
            _lastLightFirstY = firstY;
            _lastLightSpanX = spanX;
            _lastLightSpanY = spanY;
            _lastLightCadenceMode = mode;

            orig(firstX, lastX, firstY, lastY);
        }

        // =====================================================================
        // Off-Screen Boss Lighting & Sound Spam Guards
        // =====================================================================
        private static bool ShouldSkipBossLight(int i, int j, bool isTileOverload)
        {
            if (Main.gameMenu || Main.gamePaused)
                return false;

            if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0)
                return true;

            if (!OptimizerCache.ShouldApplyBossAddLightGuard)
                return false;

            bool inBoss = OptimizerCache.AnyBossAlive;
            UniversalWeaponFxMode ufx = OptimizerCache.ActiveUniversalWeaponFx;
            if (!inBoss && ufx == UniversalWeaponFxMode.Off)
                return false;

            if (OptimizerCache.LightMaxTileX > OptimizerCache.LightMinTileX &&
                (i < OptimizerCache.LightMinTileX || i > OptimizerCache.LightMaxTileX ||
                 j < OptimizerCache.LightMinTileY || j > OptimizerCache.LightMaxTileY))
            {
                return true;
            }

            // Cap extreme on-screen boss & weapon AddLight storms (e.g. 67k/s Providence HolyBurnOrb,
            // 500k+/s Infernum lasers, or flashy modded weapon bursts). For the Tile overload outside bosses,
            // only cap on-screen lights under Adaptive Stress so calm mega-lit torch bases never flicker dark.
            if (!OptimizerCache.PreserveVanillaVisuals &&
                (inBoss || !isTileOverload || OptimizerCache.AdaptiveStressActive))
            {
                uint tick = Main.GameUpdateCount;
                if (tick != _lastLightTick)
                {
                    _lastLightTick = tick;
                    _bossOnscreenLightsThisTick = 0;
                }

                int maxOnscreenPerTick = inBoss
                    ? ((OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AdaptiveStressHeavy)
                        ? 180
                        : ((OptimizerCache.AdaptiveStressActive || OptimizerCache.IsHighDrawCallOverheadRenderer || OptimizerCache.IsFillRateSensitiveGpu) ? 260 : 380))
                    : ufx switch
                    {
                        UniversalWeaponFxMode.Light => 480,
                        UniversalWeaponFxMode.Balanced => 360,
                        UniversalWeaponFxMode.Strong => 280,
                        _ => 200
                    };
                if (_bossOnscreenLightsThisTick >= maxOnscreenPerTick)
                    return true;

                _bossOnscreenLightsThisTick++;
            }

            return false;
        }

        private static void OnAddLightTile(
            Action<int, int, float, float, float> orig,
            int i,
            int j,
            float r,
            float g,
            float b)
        {
            if (ShouldSkipBossLight(i, j, isTileOverload: true))
                return;

            orig(i, j, r, g, b);
        }

        private static void OnAddLightVec2Floats(
            Action<Vector2, float, float, float> orig,
            Vector2 position,
            float r,
            float g,
            float b)
        {
            if (ShouldSkipBossLight((int)(position.X * (1f / 16f)), (int)(position.Y * (1f / 16f)), isTileOverload: false))
                return;

            orig(position, r, g, b);
        }

        private static void OnAddLightVec2Rgb(
            Action<Vector2, Vector3> orig,
            Vector2 position,
            Vector3 rgb)
        {
            if (ShouldSkipBossLight((int)(position.X * (1f / 16f)), (int)(position.Y * (1f / 16f)), isTileOverload: false))
                return;

            orig(position, rgb);
        }

        private static SlotId OnPlayInner(
            OrigPlayInnerDelegate orig,
            SoundPlayer self,
            in SoundStyle style,
            Vector2? position,
            SoundUpdateCallback updateCallback)
        {
            // Never throttle looped sounds, sounds with update callbacks, or UI sounds while paused
            if (style.IsLooped ||
                updateCallback != null ||
                !OptimizerCache.AnyBossAlive ||
                !OptimizerCache.ShouldApplyBossSoundThrottle ||
                Main.gameMenu ||
                Main.gamePaused)
            {
                return orig(self, in style, position, updateCallback);
            }

            uint tick = Main.GameUpdateCount;
            uint stamp = tick == 0u ? 1u : tick;
            if (tick != _lastSoundTick)
            {
                _lastSoundTick = tick;
                _bossPosSoundsThisTick = 0;
                _bossGlobalSoundsThisTick = 0;
            }

            // O(1) tick-stamped hash table lookup for repeated one-shot sounds (max 2/tick per SoundPath)
            string path = style.SoundPath;
            int targetSlot = -1;
            bool slotMatched = false;
            if (!string.IsNullOrEmpty(path))
            {
                int bucket = path.GetHashCode() & SoundDedupMask;
                for (int probe = 0; probe < 4; probe++)
                {
                    int idx = (bucket + probe) & SoundDedupMask;
                    if (_recentSoundTicks[idx] != stamp)
                    {
                        targetSlot = idx;
                        break;
                    }

                    string existing = _recentSoundPaths[idx];
                    if (ReferenceEquals(existing, path) || string.Equals(existing, path, StringComparison.Ordinal))
                    {
                        if (_recentSoundCounts[idx] >= 2)
                            return SlotId.Invalid;
                        targetSlot = idx;
                        slotMatched = true;
                        break;
                    }
                }
            }

            if (!position.HasValue)
            {
                if (_bossGlobalSoundsThisTick >= 4)
                    return SlotId.Invalid;

                _bossGlobalSoundsThisTick++;
            }
            else
            {
                if (OptimizerCache.HostileProjMaxX > OptimizerCache.HostileProjMinX)
                {
                    Vector2 pos = position.Value;
                    bool farOffscreen = pos.X < OptimizerCache.HostileProjMinX ||
                                        pos.X > OptimizerCache.HostileProjMaxX ||
                                        pos.Y < OptimizerCache.HostileProjMinY ||
                                        pos.Y > OptimizerCache.HostileProjMaxY;

                    if (farOffscreen && _bossPosSoundsThisTick >= 1)
                        return SlotId.Invalid;
                }

                int maxPerTick = OptimizerCache.EffectiveIsUltraLow ? 3 : 4;
                if (_bossPosSoundsThisTick >= maxPerTick)
                    return SlotId.Invalid;

                _bossPosSoundsThisTick++;
            }

            if (targetSlot >= 0)
            {
                if (slotMatched)
                {
                    _recentSoundCounts[targetSlot]++;
                }
                else
                {
                    _recentSoundPaths[targetSlot] = path;
                    _recentSoundTicks[targetSlot] = stamp;
                    _recentSoundCounts[targetSlot] = 1;
                }
            }

            return orig(self, in style, position, updateCallback);
        }

        // =====================================================================
        // NoxusBoss (Wrath of the Gods) & WoTM (Wrath of the Machines) Hooks
        // =====================================================================
        private void SetupNoxusBossOptimizations(Assembly noxusAsm)
        {
            int rtHooked = 0;
            if (OptimizerCache.BossRenderTargetCadence != BossRtCadenceMode.Off)
            {
                if (TryHookZeroArg(noxusAsm, "NoxusBoss.Content.NPCs.Bosses.NamelessDeity.SpecificEffectManagers.NamelessDeitySkyTargetManager", "UpdateSkyTargetWrapper", OnStaticBg0, OnInstBg0) ||
                    TryHookZeroArg(noxusAsm, "NoxusBoss.Content.NPCs.Bosses.NamelessDeity.SpecificEffectManagers.NamelessDeitySkyTargetManager", "UpdateSkyTarget", OnStaticBg0, OnInstBg0))
                    rtHooked++;
                if (TryHookZeroArg(noxusAsm, "NoxusBoss.Content.NPCs.Bosses.NamelessDeity.SpecificEffectManagers.NamelessDeityDimensionSkyGenerator", "PrepareDimensionTarget", OnStaticBg1, OnInstBg1))
                    rtHooked++;
                if (!OptimizerCache.IsMobileLauncher &&
                    TryHookZeroArg(noxusAsm, "NoxusBoss.Content.NPCs.Bosses.NamelessDeity.SpecificEffectManagers.CosmicBackgroundSystem", "PrepareTarget", OnStaticBg2, OnInstBg2))
                    rtHooked++;
                if (TryHookZeroArg(noxusAsm, "NoxusBoss.Content.NPCs.Bosses.NamelessDeity.SpecificEffectManagers.CodeBackgroundManager", "UpdateCodeTarget", OnStaticBg3, OnInstBg3))
                    rtHooked++;
                if (TryHookZeroArg(noxusAsm, "NoxusBoss.Content.NPCs.Bosses.NamelessDeity.SpecificEffectManagers.LightSlashDrawer", "PrepareAfterimageTarget", OnStaticBoss0, OnInstBoss0))
                    rtHooked++;
                if (TryHookStaticIntArg(noxusAsm, "NoxusBoss.Content.NPCs.Bosses.Avatar.SpecificEffectManagers.AvatarOfEmptinessSky", "RenderToSkyTarget", OnStaticBgInt0))
                    rtHooked++;
                if (TryHookStaticIntArg(noxusAsm, "NoxusBoss.Content.NPCs.Bosses.Avatar.SpecificEffectManagers.AvatarRiftSky", "RenderSkyToTarget", OnStaticBgInt1))
                    rtHooked++;
            }

            int distHooked = 0;
            {
                // Keep ArbitraryScreenDistortionSystem.UpdateTargets active: Nameless Deity's Sun & Black Hole
                // gravitational lensing screen pass reads its targets directly, and skipping UpdateTargets
                // while the screen filter is active blacks out the outer screen.
                if (TryHookZeroArg(noxusAsm, "NoxusBoss.Core.Graphics.SpecificEffectManagers.DivineWingDrawer", "PrepareAfterimageTarget", OnStaticCosmeticSkip, OnInstCosmeticSkip))
                    distHooked++;
                if (TryHookZeroArg(noxusAsm, "NoxusBoss.Core.Graphics.HeatDistortion.MetaballHeatDistortionSystem", "PostUpdateEverything", OnStaticCosmeticSkip, OnInstCosmeticSkip))
                    distHooked++;
                if (TryHookZeroArg(noxusAsm, "NoxusBoss.Core.Graphics.HeatDistortion.ScreenDataHeatDistortionSystem", "PostUpdateEverything", OnStaticCosmeticSkip, OnInstCosmeticSkip))
                    distHooked++;
                if (TryHookZeroArg(noxusAsm, "NoxusBoss.Core.Graphics.SpecificEffectManagers.TileDistortionSystem", "PostUpdateEverything", OnStaticCosmeticSkip, OnInstCosmeticSkip))
                    distHooked++;
            }

            // Bind WoTGConfig for live sync
            try
            {
                _wotgConfigType = noxusAsm.GetType("NoxusBoss.Core.Configuration.WoTGConfig");
                if (_wotgConfigType != null)
                {
                    _wotgShatterProp = _wotgConfigType.GetProperty("ScreenShatterEffects", BindingFlags.Instance | BindingFlags.Public);
                    TryBindWotgConfigInstance();
                    OptimizerCache.RegisterExternalConfigGuard(RestoreWotgConfig, OnExternalConfigSaved);
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"BossPerf WoTGConfig bind skipped: {ex.Message}");
                _wotgConfigType = null;
                _wotgConfigInstance = null;
            }

            bool terminusGuarded = OptimizerCache.HasMobilePerfSuite && OptimizerCache.MobilePerfHotLoopPooling && TryHookTerminusDisintegrationGuard(noxusAsm);

            if (rtHooked > 0 || distHooked > 0 || _wotgConfigType != null || terminusGuarded)
            {
                Mod.Logger.Info($"BossPerf (NoxusBoss): rtCadenceHooks={rtHooked}, cosmeticDistortionGuards={distHooked}, configSync={_wotgConfigType != null}, terminusGuard={terminusGuarded}.");
            }
        }

        private void SetupWotmOptimizations(Assembly wotmAsm)
        {
            int rtHooked = 0;
            if (OptimizerCache.BossRenderTargetCadence != BossRtCadenceMode.Off)
            {
                if (TryHookZeroArg(wotmAsm, "WoTM.Content.NPCs.ExoMechs.SpecificManagers.HadesPostProcessingSystem", "RenderHadesToTarget", OnStaticBoss1, OnInstBoss1))
                    rtHooked++;
                if (TryHookZeroArg(wotmAsm, "WoTM.Content.NPCs.ExoMechs.Ares.AresRenderTargetSystem", "RenderToTargetWrapper", OnStaticBoss2, OnInstBoss2))
                    rtHooked++;
                if (TryHookZeroArg(wotmAsm, "WoTM.Content.NPCs.ExoMechs.ArtemisAndApollo.ExoTwinsRenderTargetSystem", "RenderToTargetWrapper", OnStaticBoss3, OnInstBoss3))
                    rtHooked++;
            }

            int distHooked = 0;
            {
                if (TryHookZeroArg(wotmAsm, "WoTM.Core.Graphics.EffectManagers.HeatDistortionSystem", "PostUpdateEverything", OnStaticCosmeticSkip, OnInstCosmeticSkip))
                    distHooked++;
                if (TryHookBoolGetter(wotmAsm, "WoTM.Content.Particles.Metaballs.HeatDistortionMetaball", "ShouldRender", OnHeatDistortionMetaballShouldRender))
                    distHooked++;
            }

            if (rtHooked > 0 || distHooked > 0)
            {
                Mod.Logger.Info($"BossPerf (WoTM): rtCadenceHooks={rtHooked}, cosmeticDistortionGuards={distHooked}.");
            }
        }

        private void SetupInfernumRtOptimizations(Assembly infAsm)
        {
            if (OptimizerCache.BossRenderTargetCadence == BossRtCadenceMode.Off)
                return;

            int rtHooked = 0;
            // Background / boss RTs (CosmicBackgroundSystem.PrepareTarget only runs once during OnModLoad)
            if (TryHookGameTimeArg(infAsm, "InfernumMode.Common.Graphics.ScreenEffects.CherryBlossomDrawer", "PrepareCherryBlossomTarget", OnStaticBgGt1, OnInstBgGt1))
                rtHooked++;

            // Active boss sprite/shadow RTs (max 2x cadence for smooth boss motion)
            if (TryHookGameTimeArg(infAsm, "InfernumMode.Common.Graphics.Drawers.DrawerManager", "PrepareDrawerTargets", OnStaticBossGt0, OnInstBossGt0))
                rtHooked++;
            if (TryHookGameTimeArg(infAsm, "InfernumMode.Common.Graphics.ScreenEffects.AEWShadowFormDrawSystem", "PrepareAEWTargets", OnStaticBossGt1, OnInstBossGt1))
                rtHooked++;
            if (TryHookGameTimeArg(infAsm, "InfernumMode.Common.Graphics.ScreenEffects.ShadowIllusionDrawSystem", "PrepareShadowTargets", OnStaticBossGt2, OnInstBossGt2))
                rtHooked++;

            if (rtHooked > 0)
            {
                Mod.Logger.Info($"BossPerf (InfernumMode): rtCadenceHooks={rtHooked}.");
            }
        }

        private void SetupCatalystRtOptimizations(Assembly catAsm)
        {
            if (OptimizerCache.BossRenderTargetCadence == BossRtCadenceMode.Off)
                return;

            int rtHooked = 0;
            // Active Astrageldon nebula metaball RT pass (max 2x cadence for smooth boss motion)
            if (TryHookSpriteBatchGdArg(catAsm, "CatalystMod.Graphics.NebulaManager", "DrawToTarget", OnInstBossSbGd0))
                rtHooked++;

            if (rtHooked > 0)
            {
                Mod.Logger.Info($"BossPerf (CatalystMod): rtCadenceHooks={rtHooked}.");
            }
        }

        private void SetupCalamityDoGRtOptimization(Assembly calAsm)
        {
            // DoGVisualsManager rents its 3 distortion targets with RenderTargetUsage.DiscardContents;
            // skip RT cadence on tiled mobile GPUs (Adreno/Mali) where DiscardContents can flicker black.
            if (OptimizerCache.BossRenderTargetCadence == BossRtCadenceMode.Off || OptimizerCache.IsMobileLauncher)
                return;

            try
            {
                Type dogVis = calAsm.GetType("CalamityMod.Systems.Graphic.DoGVisualsManager");
                if (dogVis == null)
                    return;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

                PropertyInfo bgProp = dogVis.GetProperty("ShouldDrawToBackgroundTargets", sFlags);
                PropertyInfo fgProp = dogVis.GetProperty("ShouldDrawToForegroundTarget", sFlags);
                MethodInfo prepTargets = dogVis.GetMethod("PrepareTargets", iDecl, null, Type.EmptyTypes, null);

                if (bgProp == null || fgProp == null || prepTargets == null || prepTargets.ReturnType != typeof(void))
                    return;

                _dogShouldDrawBg = Expression.Lambda<Func<bool>>(Expression.Property(null, bgProp))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _dogShouldDrawFg = Expression.Lambda<Func<bool>>(Expression.Property(null, fgProp))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(prepTargets, (Action<Action<object>, object>)OnDoGPrepareTargets);
                Mod.Logger.Info("BossPerf (CalamityMod): DoGVisualsManager.PrepareTargets RT cadence hook active.");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"BossPerf (CalamityMod) DoG RT cadence skipped: {ex.Message}");
                _dogShouldDrawBg = null;
                _dogShouldDrawFg = null;
            }
        }

        private static bool TryHookSpriteBatchGdArg(
            Assembly asm,
            string typeName,
            string methodName,
            Action<Action<object, SpriteBatch, GraphicsDevice>, object, SpriteBatch, GraphicsDevice> instanceHook)
        {
            try
            {
                Type t = asm.GetType(typeName);
                if (t == null)
                    return false;

                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                MethodInfo m = t.GetMethod(methodName, flags, null, new[] { typeof(SpriteBatch), typeof(GraphicsDevice) }, null);
                if (m == null || m.ReturnType != typeof(void) || m.IsStatic)
                    return false;

                MonoModHooks.Add(m, instanceHook);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryHookTerminusDisintegrationGuard(Assembly noxusAsm)
        {
            // Defensive guard for NoxusBoss.Content.Projectiles.TerminusProjectiveBeam.RenderPlayerDisintegrationEffect(float)
            // and TerminusStairAppearanceBeam.RenderPlayerDisintegrationEffect():
            // On tML Pocket Launcher with MobilePerfNoxusBoss (playerPostSkip=on), FinalPlayerTargets/PlayerTargets can
            // omit key '0' when Terminus is activated, throwing KeyNotFoundException inside PreDraw and breaking Terminus.
            bool any = false;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                Type t = noxusAsm.GetType("NoxusBoss.Content.Projectiles.TerminusProjectiveBeam");
                MethodInfo m = t?.GetMethod("RenderPlayerDisintegrationEffect", flags, null, new[] { typeof(float) }, null);
                if (m != null && m.ReturnType == typeof(void))
                {
                    if (m.IsStatic)
                        MonoModHooks.Add(m, (Action<Action<float>, float>)OnTerminusDisintegrationStatic);
                    else
                        MonoModHooks.Add(m, (Action<Action<object, float>, object, float>)OnTerminusDisintegrationInst);
                    any = true;
                }
            }
            catch { }

            try
            {
                Type t2 = noxusAsm.GetType("NoxusBoss.Content.Projectiles.TerminusStairAppearanceBeam");
                MethodInfo m2 = t2?.GetMethod("RenderPlayerDisintegrationEffect", flags, null, Type.EmptyTypes, null);
                if (m2 != null && m2.ReturnType == typeof(void))
                {
                    if (m2.IsStatic)
                        MonoModHooks.Add(m2, (Action<Action>)OnTerminusStairStatic);
                    else
                        MonoModHooks.Add(m2, (Action<Action<object>, object>)OnTerminusStairInst);
                    any = true;
                }
            }
            catch { }

            return any;
        }

        private static void OnTerminusStairStatic(Action orig)
        {
            try { orig(); }
            catch (KeyNotFoundException ex)
            {
                if (!_loggedTerminusGuard)
                {
                    _loggedTerminusGuard = true;
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>()?.Logger.Warn($"BossPerf TerminusStair guard caught missing MobilePerfSuite player target: {ex.Message}");
                }
            }
        }

        private static void OnTerminusStairInst(Action<object> orig, object self)
        {
            try { orig(self); }
            catch (KeyNotFoundException ex)
            {
                if (!_loggedTerminusGuard)
                {
                    _loggedTerminusGuard = true;
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>()?.Logger.Warn($"BossPerf TerminusStair guard caught missing MobilePerfSuite player target: {ex.Message}");
                }
            }
        }

        private static void OnTerminusDisintegrationStatic(Action<float> orig, float interpolant)
        {
            try
            {
                orig(interpolant);
            }
            catch (KeyNotFoundException ex)
            {
                if (!_loggedTerminusGuard)
                {
                    _loggedTerminusGuard = true;
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>()?.Logger.Warn($"BossPerf TerminusDisintegration guard caught missing MobilePerfSuite player target: {ex.Message}");
                }
            }
        }

        private static void OnTerminusDisintegrationInst(Action<object, float> orig, object self, float interpolant)
        {
            try
            {
                orig(self, interpolant);
            }
            catch (KeyNotFoundException ex)
            {
                if (!_loggedTerminusGuard)
                {
                    _loggedTerminusGuard = true;
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>()?.Logger.Warn($"BossPerf TerminusDisintegration guard caught missing MobilePerfSuite player target: {ex.Message}");
                }
            }
        }

        private static bool TryHookGameTimeArg(
            Assembly asm,
            string typeName,
            string methodName,
            Action<Action<GameTime>, GameTime> staticHook,
            Action<Action<object, GameTime>, object, GameTime> instanceHook)
        {
            try
            {
                Type t = asm.GetType(typeName);
                if (t == null)
                    return false;

                const BindingFlags flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                MethodInfo m = t.GetMethod(methodName, flags, null, new[] { typeof(GameTime) }, null);
                if (m == null || m.ReturnType != typeof(void))
                    return false;

                if (m.IsStatic)
                    MonoModHooks.Add(m, staticHook);
                else
                    MonoModHooks.Add(m, instanceHook);

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryHookZeroArg(
            Assembly asm,
            string typeName,
            string methodName,
            Action<Action> staticHook,
            Action<Action<object>, object> instanceHook)
        {
            try
            {
                Type t = asm.GetType(typeName);
                if (t == null)
                    return false;

                const BindingFlags flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                MethodInfo m = t.GetMethod(methodName, flags, null, Type.EmptyTypes, null);
                if (m == null || m.ReturnType != typeof(void))
                    return false;

                if (m.IsStatic)
                    MonoModHooks.Add(m, staticHook);
                else
                    MonoModHooks.Add(m, instanceHook);

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryHookStaticIntArg(
            Assembly asm,
            string typeName,
            string methodName,
            Action<Action<int>, int> staticHook)
        {
            try
            {
                Type t = asm.GetType(typeName);
                if (t == null)
                    return false;

                const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo m = t.GetMethod(methodName, flags, null, new[] { typeof(int) }, null);
                if (m == null || m.ReturnType != typeof(void))
                    return false;

                MonoModHooks.Add(m, staticHook);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool ShouldSkipCadenceSlot(int slot, bool isBackgroundTarget)
        {
            if (Main.gameMenu || !OptimizerCache.ConfigLoaded || _resizeGraceFrames > 0)
                return false;

            // Reset warmup if this target was idle > 30 ticks (e.g. recreated after Luminance's 10s RT auto-GC or phase switch)
            uint tick = Main.GameUpdateCount;
            uint prev = _slotLastTick[slot];
            _slotLastTick[slot] = tick;
            if (prev == 0 || unchecked(tick - prev) > 30u)
            {
                _slotWarmup[slot] = 1;
                _slotCalls[slot] = 0;
                return false;
            }

            if (_slotWarmup[slot] < 2)
            {
                _slotWarmup[slot]++;
                return false;
            }

            int cadence = OptimizerCache.GetEffectiveBossRtCadence();
            if (!isBackgroundTarget && cadence > 2)
                cadence = 2;

            if (cadence <= 1)
                return false;

            // Count invocations per slot (immune to 120 FPS draw-frame parity lock on 60 Hz RT methods)
            uint call = ++_slotCalls[slot];
            return (call % (uint)cadence) != 0u;
        }

        private static void BindMetaballClearInstances(Assembly lumAsm)
        {
            try
            {
                Type mbType = lumAsm.GetType("Luminance.Core.Graphics.MetaballType");
                MethodInfo clearM = mbType?.GetMethod("ClearInstances", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (clearM != null)
                {
                    ParameterExpression objParam = Expression.Parameter(typeof(object), "mb");
                    _clearMetaballInstances = Expression.Lambda<Action<object>>(
                        Expression.Call(Expression.Convert(objParam, mbType), clearM), objParam).Compile(OptimizerCache.PreferInterpretedExpressions);
                }
            }
            catch
            {
                _clearMetaballInstances = null;
            }
        }

        private static bool TryHookBoolGetter(
            Assembly asm,
            string typeName,
            string propName,
            Func<Func<object, bool>, object, bool> hook)
        {
            try
            {
                Type t = asm.GetType(typeName);
                if (t == null)
                    return false;

                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                PropertyInfo prop = t.GetProperty(propName, flags);
                MethodInfo getter = prop?.GetGetMethod(nonPublic: true);
                if (getter == null || getter.IsAbstract || getter.DeclaringType != t || getter.ReturnType != typeof(bool))
                    return false;

                MonoModHooks.Add(getter, hook);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool OnHeatDistortionMetaballShouldRender(Func<object, bool> orig, object self)
        {
            if (ShouldSkipCosmeticDistortion())
            {
                if (self != null)
                {
                    try { _clearMetaballInstances?.Invoke(self); } catch { }
                }
                return false;
            }

            return orig(self);
        }

        private static bool ShouldSkipCosmeticDistortion()
        {
            return OptimizerCache.ConfigLoaded &&
                   OptimizerCache.OptimizeWotgAndWotmDistortion &&
                   !OptimizerCache.PreserveVanillaVisuals &&
                   !Main.gameMenu &&
                   (OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AdaptiveStressHeavy);
        }

        // Static zero-closure hooks for background targets (full 2x-3x cadence)
        private static void OnStaticBg0(Action orig) { if (!ShouldSkipCadenceSlot(0, true)) orig(); }
        private static void OnInstBg0(Action<object> orig, object self) { if (!ShouldSkipCadenceSlot(0, true)) orig(self); }
        private static void OnStaticBg1(Action orig) { if (!ShouldSkipCadenceSlot(1, true)) orig(); }
        private static void OnInstBg1(Action<object> orig, object self) { if (!ShouldSkipCadenceSlot(1, true)) orig(self); }
        private static void OnStaticBg2(Action orig) { if (!ShouldSkipCadenceSlot(2, true)) orig(); }
        private static void OnInstBg2(Action<object> orig, object self) { if (!ShouldSkipCadenceSlot(2, true)) orig(self); }
        private static void OnStaticBg3(Action orig) { if (!ShouldSkipCadenceSlot(3, true)) orig(); }
        private static void OnInstBg3(Action<object> orig, object self) { if (!ShouldSkipCadenceSlot(3, true)) orig(self); }
        private static void OnStaticBgInt0(Action<int> orig, int id) { if (!ShouldSkipCadenceSlot(4, true)) orig(id); }
        private static void OnStaticBgInt1(Action<int> orig, int id) { if (!ShouldSkipCadenceSlot(5, true)) orig(id); }

        // Static zero-closure hooks for active boss sprite/slash targets (max 2x cadence for smooth motion)
        private static void OnStaticBoss0(Action orig) { if (!ShouldSkipCadenceSlot(8, false)) orig(); }
        private static void OnInstBoss0(Action<object> orig, object self) { if (!ShouldSkipCadenceSlot(8, false)) orig(self); }
        private static void OnStaticBoss1(Action orig) { if (!ShouldSkipCadenceSlot(9, false)) orig(); }
        private static void OnInstBoss1(Action<object> orig, object self) { if (!ShouldSkipCadenceSlot(9, false)) orig(self); }
        private static void OnStaticBoss2(Action orig) { if (!ShouldSkipCadenceSlot(10, false)) orig(); }
        private static void OnInstBoss2(Action<object> orig, object self) { if (!ShouldSkipCadenceSlot(10, false)) orig(self); }
        private static void OnStaticBoss3(Action orig) { if (!ShouldSkipCadenceSlot(11, false)) orig(); }
        private static void OnInstBoss3(Action<object> orig, object self) { if (!ShouldSkipCadenceSlot(11, false)) orig(self); }

        // Static zero-closure hooks for InfernumMode RTs (bg slots 6, 7, 15; active boss slots 12, 13, 14)
        private static void OnStaticBg4(Action orig) { if (!ShouldSkipCadenceSlot(6, true)) orig(); }
        private static void OnInstBg4(Action<object> orig, object self) { if (!ShouldSkipCadenceSlot(6, true)) orig(self); }
        private static void OnStaticBgGt1(Action<GameTime> orig, GameTime gt) { if (!ShouldSkipCadenceSlot(15, true)) orig(gt); }
        private static void OnInstBgGt1(Action<object, GameTime> orig, object self, GameTime gt) { if (!ShouldSkipCadenceSlot(15, true)) orig(self, gt); }
        private static void OnStaticBossGt0(Action<GameTime> orig, GameTime gt) { if (!ShouldSkipCadenceSlot(12, false)) orig(gt); }
        private static void OnInstBossGt0(Action<object, GameTime> orig, object self, GameTime gt) { if (!ShouldSkipCadenceSlot(12, false)) orig(self, gt); }
        private static void OnStaticBossGt1(Action<GameTime> orig, GameTime gt) { if (!ShouldSkipCadenceSlot(13, false)) orig(gt); }
        private static void OnInstBossGt1(Action<object, GameTime> orig, object self, GameTime gt) { if (!ShouldSkipCadenceSlot(13, false)) orig(self, gt); }
        private static void OnStaticBossGt2(Action<GameTime> orig, GameTime gt) { if (!ShouldSkipCadenceSlot(14, false)) orig(gt); }
        private static void OnInstBossGt2(Action<object, GameTime> orig, object self, GameTime gt) { if (!ShouldSkipCadenceSlot(14, false)) orig(self, gt); }

        // Static zero-closure hook for CatalystMod NebulaManager RT (active boss slot 16)
        private static void OnInstBossSbGd0(Action<object, SpriteBatch, GraphicsDevice> orig, object self, SpriteBatch sb, GraphicsDevice gd)
        {
            if (!ShouldSkipCadenceSlot(16, false))
                orig(self, sb, gd);
        }

        // Static zero-closure hook for CalamityMod DoGVisualsManager.PrepareTargets (slot 17, max 2x cadence)
        private static void OnDoGPrepareTargets(Action<object> orig, object self)
        {
            if (_dogShouldDrawBg != null && _dogShouldDrawFg != null)
            {
                bool active = _dogShouldDrawBg() || _dogShouldDrawFg();
                if (!active)
                    return;

                if (ShouldSkipCadenceSlot(17, false))
                    return;
            }

            orig(self);
        }

        // Static zero-closure hooks for cosmetic distortion/afterimage skips under UltraLow/MaxFPS/Heavy Stress
        private static void OnStaticCosmeticSkip(Action orig) { if (!ShouldSkipCosmeticDistortion()) orig(); }
        private static void OnInstCosmeticSkip(Action<object> orig, object self) { if (!ShouldSkipCosmeticDistortion()) orig(self); }

        // =====================================================================
        // Live WoTGConfig Auto-Sync (restored on unload / toggle-off)
        // =====================================================================
        private static bool TryBindWotgConfigInstance()
        {
            if (_wotgConfigInstance != null)
                return true;

            if (_wotgConfigType == null)
                return false;

            try
            {
                MethodInfo getInstGeneric = typeof(ModContent).GetMethod(
                    "GetInstance",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    Type.EmptyTypes,
                    null);

                if (getInstGeneric == null)
                {
                    _wotgConfigType = null;
                    return false;
                }

                _wotgConfigInstance = getInstGeneric.MakeGenericMethod(_wotgConfigType).Invoke(null, null);
                if (_wotgConfigInstance == null || (_wotgConfigInstance is ModConfig mc && mc.Mode != ConfigScope.ClientSide))
                {
                    _wotgConfigInstance = null;
                    _wotgConfigType = null;
                    return false;
                }

                if (_wotgShatterProp != null && _wotgShatterProp.CanRead && _wotgShatterProp.PropertyType == typeof(bool))
                {
                    _origWotgShatter = (bool)_wotgShatterProp.GetValue(_wotgConfigInstance);
                    _hasOrigWotgShatter = true;
                }

                return true;
            }
            catch
            {
                _wotgConfigInstance = null;
                _wotgConfigType = null;
                return false;
            }
        }

        private static void SyncWotgConfig()
        {
            if (_wotgConfigInstance == null && !TryBindWotgConfigInstance())
                return;

            if (OptimizerCache.ExternalConfigUiOpen)
                return;

            // Only disable heavy mesh ScreenShatterEffects on UltraLow/MaxFPS (stable; never flaps on stress)
            bool shouldApply = OptimizerCache.OptimizeWotgAndWotmDistortion &&
                               !OptimizerCache.IsCalmFlagshipOrPC &&
                               !OptimizerCache.PreserveVanillaVisuals &&
                               OptimizerCache.EffectiveIsUltraLow;

            if (_hasAppliedWotgConfig && shouldApply == _lastWotgConfigApplied)
                return;

            try
            {
                if (_wotgShatterProp != null && _wotgShatterProp.CanWrite)
                {
                    if (shouldApply)
                        _wotgShatterProp.SetValue(_wotgConfigInstance, false);
                    else if (_hasOrigWotgShatter)
                        _wotgShatterProp.SetValue(_wotgConfigInstance, _origWotgShatter);
                }

                _lastWotgConfigApplied = shouldApply;
                _hasAppliedWotgConfig = true;
            }
            catch (Exception ex)
            {
                ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>()?.Logger.Warn($"BossPerf SyncWotgConfig failed: {ex.Message}");
                _wotgShatterProp = null;
            }
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null || _wotgConfigType == null || saved.GetType() != _wotgConfigType)
                return;

            try
            {
                if (_wotgShatterProp != null && _wotgShatterProp.CanRead && _wotgShatterProp.GetValue(saved) is bool val)
                {
                    _origWotgShatter = val;
                    _hasOrigWotgShatter = true;
                }
            }
            catch { }
        }
    }
}
