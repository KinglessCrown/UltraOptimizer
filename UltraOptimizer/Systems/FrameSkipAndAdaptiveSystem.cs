using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Enums;
using Terraria.Graphics;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// 1) Platform &amp; hardware profile resolution (Auto: UltraLow / Mobile / FlagshipOrPC) + HighFPSSupport interop.
    /// 2) Optional Frame Skip control (default: Unchanged) that auto-yields to HighFPSSupport Motion Smoothing
    ///    and respects manual changes in Terraria's Video Settings.
    /// 3) Zero-allocation wall-clock 2-stage FPS-adaptive stress detector (Normal -> Light -> Heavy) with reachable recovery hysteresis.
    /// 4) Vocal incompatibility warnings for conflicting optimizers (Nitrate, Overperformance, etc.)
    ///    and brief notice when redundant clutter/cleanup mods are loaded.
    /// </summary>
    public class FrameSkipAndAdaptiveSystem : ModSystem
    {
        private static FrameSkipMode _originalFrameSkip;
        private static bool _hasSavedOriginalFrameSkip;
        private static bool _didModifyFrameSkip;
        private static FrameSkipMode _lastObservedFrameSkip;
        private static bool _userChangedInTerrariaMenu;
        private static bool _antiSpiralActive;

        // Lightweight rendered-frame FPS meter (independent of Main.frameRate)
        private static long _fpsWindowStart;
        private static int _fpsFrameCount;
        private static long _lastAllocBytes;
        private static int _lowFpsSamples;
        private static int _recoverFpsSamples;
        private static int _uncappedFpsSamples;
        private static uint _lastStressChangeTick;
        private static uint _lastCalmRecoverTick;
        private static int _stressBackoffTier;
        private static uint _worldLoadGraceUntilTick;
        private static float _observedPeakFps = 60f;
        private const uint StressHoldTicksBase = 60u * 4u;
        private const uint StressHoldTicksTier1 = 60u * 8u;
        private const uint StressHoldTicksTier2 = 60u * 14u;
        private const uint StressFlapWindowTicks = 60u * 30u;
        private const uint WorldLoadGraceTicks = 60u * 5u;

        private static bool _hintPending;
        private static int _hintDelayTicks;
        private static bool _tileFixNotified;

        // Save-guarded HighFPSSupport.Config mobile tile mitigation state
        private static readonly (string FieldName, string Label)[] HfsTileFlagSpecs =
        {
            ("solidTileOptimization", "Solid Tile Optimization"),
            ("blackTileOptimization", "Black Tile Optimization"),
            ("blackTileGPUOptimization", "Black Tile GPU Optimization"),
            ("backgroundTileOptimization", "Background Tile Optimization")
        };
        private static Type _hfsConfigType;
        private static object _hfsConfigInstance;
        private static MethodInfo _hfsOnChangedMethod;
        private static readonly FieldInfo[] _hfsTileFields = new FieldInfo[4];
        private static readonly bool[] _hfsOrigTileFlags = new bool[4];
        private static readonly bool[] _hfsHasOrigTileFlags = new bool[4];
        private static bool _hfsTileFlagsApplied;
        private static bool _hfsTileFixChecked;
        private static bool _hfsExternalGuardRegistered;

        public override void Load()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();
            _originalFrameSkip = Main.FrameSkipMode;
            _lastObservedFrameSkip = Main.FrameSkipMode;
            _hasSavedOriginalFrameSkip = true;
            _didModifyFrameSkip = false;
            _userChangedInTerrariaMenu = false;
            _fpsWindowStart = Stopwatch.GetTimestamp();
            _fpsFrameCount = 0;

            if (OptimizerCache.DetectedIncompatibleMods.Length > 0)
            {
                Mod.Logger.Warn(
                    $"Incompatible optimizer mod(s) detected: {string.Join(", ", OptimizerCache.DetectedIncompatibleMods)}. Disable them to prevent 60 FPS locks, hook conflicts, and 1% low drops.");
            }

            if (OptimizerCache.DetectedRedundantMods.Length > 0)
            {
                Mod.Logger.Info(
                    $"Redundant mod(s) detected: {string.Join(", ", OptimizerCache.DetectedRedundantMods)} (unnecessary since UltraOptimizer has built-in clutter & cleanup controls; auto-yielding duplicate sweeps).");
            }
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();
            if (OptimizerCache.ShouldYieldMobilePerfVisuals)
                OptimizerCache.RecordMobilePerfAbort("OffscreenVisualCull");
            if (OptimizerCache.GlobalNpcItemSkippedAtLoad && OptimizerCache.ShouldCooperateWithMobilePerf)
                OptimizerCache.RecordMobilePerfAbort("GlobalEntityPreDraw");
            if (OptimizerCache.ShouldYieldMobilePerfOtherPlayerProjVisuals)
                OptimizerCache.RecordMobilePerfAbort("OtherPlayerProjVisuals");

            bool isBeta = Mod.DisplayName != null && Mod.DisplayName.Contains("Beta", StringComparison.OrdinalIgnoreCase);
            string verTag = isBeta ? $"v{Mod.Version} Beta" : $"v{Mod.Version}";
            Mod.Logger.Info(
                $"DeviceProfile [{verTag}]: mode={OptimizerCache.DeviceProfile}, effective={OptimizerCache.EffectiveProfileLabel}, particleProfile={OptimizerCache.ParticleProfile} (effective={OptimizerCache.EffectiveParticleProfile}), hideDust={OptimizerCache.HideDust}, envDetail={OptimizerCache.EnvironmentDetail}, gore={OptimizerCache.GoreDetail} (effective={OptimizerCache.EffectiveGoreDetail}), bgParallax={OptimizerCache.BackgroundParallax} (effective={OptimizerCache.EffectiveBackgroundParallax}), effectRes={OptimizerCache.EffectResolutionScale} (effective={OptimizerCache.EffectiveEffectResolutionScale}), afterimages={OptimizerCache.ProjectileAfterimages} (effective={OptimizerCache.EffectiveProjectileAfterimages}), debuffFx={OptimizerCache.NpcDebuffEffects} (effective={OptimizerCache.EffectiveNpcDebuffEffects}), light={OptimizerCache.LightingOverride} (effective={OptimizerCache.EffectiveLightingOverride}), lightRate={OptimizerCache.LightingUpdateRate} (effective={OptimizerCache.EffectiveLightingUpdateRate}), dustLight={OptimizerCache.DustLightingMode}, bright={OptimizerCache.LightingBrightness:0.00}x, bossSky={OptimizerCache.BossSkyMode}, preloadBoss={OptimizerCache.PreloadBossAssets}, targetedThrottle={OptimizerCache.EnableTargetedThrottling}, ownVis={OptimizerCache.OwnWeaponVisibility}%, minionVis={OptimizerCache.MinionVisibility}%, bossRtCadence={OptimizerCache.BossRenderTargetCadence}, lumShaders={OptimizerCache.LuminanceShaders} (detected={OptimizerCache.DetectedHardwareSummary}, gpu={OptimizerCache.DetectedGpuFamily}, cpu={OptimizerCache.DetectedCpuTier}, cpuMhz={OptimizerCache.DetectedCpuMaxMhz}, bigCores={OptimizerCache.DetectedHasBigCores}, ramGiB={OptimizerCache.DetectedPhysicalRamGiB:0.0}, renderer={OptimizerCache.DetectedRendererBackend}, mods={OptimizerCache.DetectedTotalModCount}(heavy={OptimizerCache.DetectedHeavyModCount}), fillSensitive={OptimizerCache.IsFillRateSensitiveGpu}, highDrawOverhead={OptimizerCache.IsHighDrawCallOverheadRenderer}, weakCpu={OptimizerCache.IsWeakCpu}, runtime=.NET {OptimizerCache.RuntimeMajorVersion}, mobileLauncher={OptimizerCache.IsMobileLauncher}, mobilePerfCoop={OptimizerCache.ShouldCooperateWithMobilePerf}, mpsCfgLive={OptimizerCache.MobilePerfConfigLive}, mpsHotLoop={OptimizerCache.ShouldYieldMobilePerfHotLoop}, mpsModPack={OptimizerCache.ShouldYieldMobilePerfModPack}, mpsUi={OptimizerCache.ShouldYieldMobilePerfUi}, mpsDust={OptimizerCache.ShouldYieldMobilePerfDust}, mpsGore={OptimizerCache.ShouldYieldMobilePerfGore}, mpsVis={OptimizerCache.ShouldYieldMobilePerfVisuals}, mpsLightCad={OptimizerCache.ShouldYieldMobilePerfLightingCadence}, mpsHideOther={OptimizerCache.ShouldYieldMobilePerfOtherPlayerProjVisuals}, globalsSkipped={OptimizerCache.GlobalNpcItemSkippedAtLoad}, drs={OptimizerCache.IsDynamicResScaleEnabled}, decoupled={OptimizerCache.IsDecoupledWorldScaleEnabled}, extCleanup={OptimizerCache.ShouldYieldExternalCleanup}).");

            var companions = new List<string>(3);
            if (OptimizerCache.ShouldCooperateWithMobilePerf) companions.Add("tML Pocket Launcher MobilePerfSuite");
            if (OptimizerCache.ShouldYieldToPF) companions.Add("PerformanceFixes");
            if (OptimizerCache.HasHighFpsSupport) companions.Add("HighFPSSupport");
            string companionText = companions.Count > 0 ? string.Join(" + ", companions) : "standalone";

            Mod.Logger.Info(
                $"CompanionMode: active (non-conflicting with {companionText}; yields UI/text/RT hooks to PerformanceFixes/HighFPSSupport when loaded, yields overlapping off-screen dust/gore/visual culling to MobilePerfSuite and external cleanup mods (LagRemover / ClientsideLagPrevention) when active).");

            BindHighFpsSupportInterop();
        }

        private void BindHighFpsSupportInterop()
        {
            OptimizerCache.HighFpsIsEnabledGetter = null;
            OptimizerCache.HighFpsIsDustSuppressedGetter = null;

            if (!ModLoader.TryGetMod("HighFPSSupport", out Mod hfs))
                return;

            bool boundEnabled = false;
            bool boundDustSuppress = false;

            try
            {
                object callResult = hfs.Call("GetIsEnabledFunction");
                if (callResult is Func<bool> enabledFn)
                {
                    OptimizerCache.HighFpsIsEnabledGetter = enabledFn;
                    boundEnabled = true;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Debug($"HighFpsCompat GetIsEnabledFunction skipped: {ex.Message}");
            }

            try
            {
                Assembly hfsAsm = hfs.Code;
                if (hfsAsm != null)
                {
                    Type dustFixes = hfsAsm.GetType("HighFPSSupport.Fixes.DustFixes");
                    PropertyInfo suppressedProp = dustFixes?.GetProperty(
                        "IsNewDustSuppressed",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

                    if (suppressedProp != null && suppressedProp.CanRead && suppressedProp.PropertyType == typeof(bool))
                    {
                        OptimizerCache.HighFpsIsDustSuppressedGetter =
                            Expression.Lambda<Func<bool>>(Expression.Property(null, suppressedProp)).Compile(OptimizerCache.PreferInterpretedExpressions);
                        boundDustSuppress = true;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Debug($"HighFpsCompat DustFixes interop skipped: {ex.Message}");
            }

            Mod.Logger.Info(
                $"HighFpsCompat: HighFPSSupport companion mode active (enabledApi={boundEnabled}, dustSuppressApi={boundDustSuppress}, expandedCullMargin=+64px, yieldBgDisable={OptimizerCache.ShouldYieldBackgroundDisable}).");

            OptimizerCache.PendingHighFpsTileFix = true;
        }

        private static bool TryBindHighFpsConfig(Mod hfs)
        {
            if (_hfsConfigInstance != null && _hfsConfigType != null)
                return true;

            try
            {
                Assembly hfsAsm = hfs?.Code;
                Type cfgType = hfsAsm?.GetType("HighFPSSupport.Config");
                if (cfgType == null)
                    return false;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                object cfgInst = cfgType.GetField("instance", sFlags)?.GetValue(null)
                    ?? cfgType.GetProperty("Instance", sFlags)?.GetValue(null);
                if (cfgInst == null)
                    return false;

                _hfsConfigType = cfgType;
                _hfsConfigInstance = cfgInst;
                _hfsOnChangedMethod = cfgType.GetMethod("OnChanged", iFlags, null, Type.EmptyTypes, null);

                for (int i = 0; i < HfsTileFlagSpecs.Length; i++)
                {
                    FieldInfo fi = cfgType.GetField(HfsTileFlagSpecs[i].FieldName, iFlags);
                    _hfsTileFields[i] = (fi != null && fi.FieldType == typeof(bool)) ? fi : null;
                    if (_hfsTileFields[i] != null && _hfsTileFields[i].GetValue(cfgInst) is bool origVal)
                    {
                        _hfsOrigTileFlags[i] = origVal;
                        _hfsHasOrigTileFlags[i] = true;
                    }
                    else
                    {
                        _hfsHasOrigTileFlags[i] = false;
                    }
                }

                if (!_hfsExternalGuardRegistered)
                {
                    OptimizerCache.RegisterExternalConfigGuard(RestoreHighFpsMobileTileFlags, OnExternalHighFpsConfigSaved);
                    _hfsExternalGuardRegistered = true;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void RestoreHighFpsMobileTileFlags()
        {
            if (!_hfsTileFlagsApplied)
            {
                OptimizerCache.MitigatedHighFpsTileFlags = Array.Empty<string>();
                return;
            }

            if (_hfsConfigInstance != null)
            {
                bool changed = false;
                for (int i = 0; i < _hfsTileFields.Length; i++)
                {
                    FieldInfo fi = _hfsTileFields[i];
                    if (fi != null && _hfsHasOrigTileFlags[i])
                    {
                        try
                        {
                            if (fi.GetValue(_hfsConfigInstance) is bool cur && cur != _hfsOrigTileFlags[i])
                            {
                                fi.SetValue(_hfsConfigInstance, _hfsOrigTileFlags[i]);
                                changed = true;
                            }
                        }
                        catch { }
                    }
                }

                if (changed)
                {
                    try { _hfsOnChangedMethod?.Invoke(_hfsConfigInstance, null); } catch { }
                }
            }

            _hfsTileFlagsApplied = false;
            OptimizerCache.MitigatedHighFpsTileFlags = Array.Empty<string>();
        }

        private static void OnExternalHighFpsConfigSaved(ModConfig saved)
        {
            if (saved == null || _hfsConfigType == null || saved.GetType() != _hfsConfigType)
                return;

            try
            {
                for (int i = 0; i < _hfsTileFields.Length; i++)
                {
                    FieldInfo fi = _hfsTileFields[i];
                    if (fi != null && fi.GetValue(saved) is bool val)
                    {
                        _hfsOrigTileFlags[i] = val;
                        _hfsHasOrigTileFlags[i] = true;
                    }
                }
            }
            catch { }

            _hfsTileFixChecked = false;
            if (OptimizerCache.AutoFixHighFpsMobileTileGlitches)
                OptimizerCache.PendingHighFpsTileFix = true;
        }

        private void MitigateHighFpsMobileTileGlitches(Mod hfs, bool logOnApply)
        {
            if (OptimizerCache.ExternalConfigUiOpen)
                return;

            if (hfs == null ||
                !OptimizerCache.IsMobileLauncher ||
                OptimizerCache.IsIOS ||
                !OptimizerCache.AutoFixHighFpsMobileTileGlitches)
            {
                RestoreHighFpsMobileTileFlags();
                return;
            }

            try
            {
                if (!TryBindHighFpsConfig(hfs))
                    return;

                List<string> disabled = null;
                bool anyChanged = false;
                for (int i = 0; i < _hfsTileFields.Length; i++)
                {
                    FieldInfo fi = _hfsTileFields[i];
                    if (fi == null || !_hfsHasOrigTileFlags[i] || !_hfsOrigTileFlags[i])
                        continue;

                    if (fi.GetValue(_hfsConfigInstance) is bool cur && cur)
                    {
                        fi.SetValue(_hfsConfigInstance, false);
                        anyChanged = true;
                    }
                    disabled ??= new List<string>(4);
                    disabled.Add(HfsTileFlagSpecs[i].Label);
                }

                _hfsTileFixChecked = true;
                if (disabled != null && disabled.Count > 0)
                {
                    if (anyChanged)
                        _hfsOnChangedMethod?.Invoke(_hfsConfigInstance, null);

                    _hfsTileFlagsApplied = true;
                    OptimizerCache.MitigatedHighFpsTileFlags = disabled.ToArray();
                    if (logOnApply && anyChanged)
                    {
                        Mod.Logger.Info(
                            $"HighFpsCompat: auto-disabled Android-buggy HighFPSSupport tile optimization(s) in memory ({string.Join(", ", disabled)}) to prevent transparent/missing underground dirt while keeping Motion Smoothing active.");
                    }
                }
                else
                {
                    _hfsTileFlagsApplied = false;
                    OptimizerCache.MitigatedHighFpsTileFlags = Array.Empty<string>();
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Debug($"HighFpsCompat mobile tile-glitch mitigation skipped: {ex.Message}");
            }
        }

        public override void OnWorldLoad()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();
            OptimizerCache.AdaptiveStressLevel = 0;
            OptimizerCache.RefreshHotCullFlags();
            OptimizerCache.ObservedUncappedFps = false;
            _observedPeakFps = 60f;
            _lowFpsSamples = 0;
            _recoverFpsSamples = 0;
            _uncappedFpsSamples = 0;
            _lastStressChangeTick = 0;
            _lastCalmRecoverTick = 0;
            _stressBackoffTier = 0;
            _worldLoadGraceUntilTick = Main.GameUpdateCount + WorldLoadGraceTicks;
            _antiSpiralActive = false;
            _fpsWindowStart = Stopwatch.GetTimestamp();
            _fpsFrameCount = 0;

            OptimizerCache.PendingHighFpsTileFix = true;
            _hfsTileFixChecked = false;
            _tileFixNotified = false;

            if (!_userChangedInTerrariaMenu)
                OptimizerCache.PendingFrameSkipApply = true;

            _hintPending = OptimizerCache.DetectedIncompatibleMods.Length > 0 ||
                OptimizerCache.ShowCompatibilityHints ||
                (OptimizerCache.HasHighFpsSupport &&
                 OptimizerCache.IsMobileLauncher &&
                 OptimizerCache.AutoFixHighFpsMobileTileGlitches);
            _hintDelayTicks = 150;
        }

        public override void ModifyTransformMatrix(ref SpriteViewMatrix Transform)
        {
            if (Main.dedServ)
                return;

            if (Main.gameMenu || Main.gamePaused || !Main.hasFocus)
            {
                _fpsWindowStart = Stopwatch.GetTimestamp();
                _fpsFrameCount = 0;
                return;
            }

            _fpsFrameCount++;
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            uint tick = Main.GameUpdateCount;

            if (OptimizerCache.PendingHighFpsTileFix)
            {
                if (!OptimizerCache.AutoFixHighFpsMobileTileGlitches)
                {
                    OptimizerCache.PendingHighFpsTileFix = false;
                    _hfsTileFixChecked = false;
                    RestoreHighFpsMobileTileFlags();
                }
                else if (!OptimizerCache.ExternalConfigUiOpen)
                {
                    OptimizerCache.PendingHighFpsTileFix = false;
                    if (OptimizerCache.HasHighFpsSupport &&
                        OptimizerCache.IsMobileLauncher &&
                        ModLoader.TryGetMod("HighFPSSupport", out Mod hfsMod))
                    {
                        MitigateHighFpsMobileTileGlitches(hfsMod, logOnApply: true);
                        if (OptimizerCache.MitigatedHighFpsTileFlags.Length > 0 && !_hintPending && !_tileFixNotified)
                        {
                            EmitHighFpsTileFixNotice();
                        }
                    }
                }
            }
            else if (OptimizerCache.HasHighFpsSupport &&
                OptimizerCache.IsMobileLauncher &&
                !OptimizerCache.IsIOS &&
                OptimizerCache.AutoFixHighFpsMobileTileGlitches &&
                !_hfsTileFlagsApplied &&
                !_hfsTileFixChecked &&
                !OptimizerCache.ExternalConfigUiOpen &&
                tick % 30 == 19 &&
                ModLoader.TryGetMod("HighFPSSupport", out Mod hfsReapply))
            {
                MitigateHighFpsMobileTileGlitches(hfsReapply, logOnApply: false);
            }

            if (OptimizerCache.PendingFrameSkipApply)
            {
                RestoreAntiSpiralIfNeeded();
                if (OptimizerCache.FrameSkipOverride != FrameSkipOverrideMode.Unchanged ||
                    OptimizerCache.FrameSkipAntiSpiral)
                {
                    _userChangedInTerrariaMenu = false;
                }
                ApplyConfiguredFrameSkip();
                UpdateFrameSkipAntiSpiral();
                OptimizerCache.PendingFrameSkipApply = false;
            }
            else if (tick % 30 == 4)
            {
                if (Main.FrameSkipMode != _lastObservedFrameSkip)
                {
                    _originalFrameSkip = Main.FrameSkipMode;
                    _lastObservedFrameSkip = Main.FrameSkipMode;
                    _userChangedInTerrariaMenu = true;
                    _didModifyFrameSkip = false;
                    _antiSpiralActive = false;
                }
            }

            // Checked via wall-clock Stopwatch (0.5s window) without a tick-modulo gate so low-FPS slowdown never delays detection
            UpdateAdaptiveFpsMeter();

            if (_hintPending)
            {
                _hintDelayTicks--;
                if (_hintDelayTicks <= 0)
                {
                    _hintPending = false;
                    EmitCompatibilityHintIfNeeded();
                }
            }
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreAntiSpiralIfNeeded();
            RestoreHighFpsMobileTileFlags();
            _hfsTileFixChecked = false;
            OptimizerCache.AdaptiveStressLevel = 0;
            OptimizerCache.RefreshHotCullFlags();
            OptimizerCache.ObservedUncappedFps = false;
            _observedPeakFps = 60f;
            _lowFpsSamples = 0;
            _recoverFpsSamples = 0;
            _uncappedFpsSamples = 0;
            _lastStressChangeTick = 0;
            _lastCalmRecoverTick = 0;
            _stressBackoffTier = 0;
            _hintPending = false;
            _tileFixNotified = false;
        }

        public override void Unload()
        {
            RestoreAntiSpiralIfNeeded();
            RestoreHighFpsMobileTileFlags();
            if (!Main.dedServ && _hasSavedOriginalFrameSkip && _didModifyFrameSkip && !_userChangedInTerrariaMenu)
            {
                try
                {
                    Main.FrameSkipMode = _originalFrameSkip;
                }
                catch { }
            }

            _hasSavedOriginalFrameSkip = false;
            _didModifyFrameSkip = false;
            _userChangedInTerrariaMenu = false;
            _hintPending = false;
            _tileFixNotified = false;
            _fpsFrameCount = 0;
            _lastAllocBytes = 0;
            OptimizerCache.MeasuredAllocMbPerSec = 0f;
            _lowFpsSamples = 0;
            _recoverFpsSamples = 0;
            _uncappedFpsSamples = 0;
            _lastStressChangeTick = 0;
            _lastCalmRecoverTick = 0;
            _stressBackoffTier = 0;
            OptimizerCache.ObservedUncappedFps = false;
            OptimizerCache.HighFpsIsEnabledGetter = null;
            OptimizerCache.HighFpsIsDustSuppressedGetter = null;
            _hfsConfigType = null;
            _hfsConfigInstance = null;
            _hfsOnChangedMethod = null;
            Array.Clear(_hfsTileFields, 0, _hfsTileFields.Length);
            Array.Clear(_hfsOrigTileFlags, 0, _hfsOrigTileFlags.Length);
            Array.Clear(_hfsHasOrigTileFlags, 0, _hfsHasOrigTileFlags.Length);
            _hfsTileFlagsApplied = false;
            _hfsTileFixChecked = false;
            _hfsExternalGuardRegistered = false;
        }

        internal static bool PrepareFrameSkipForSaveSettings(out FrameSkipMode appliedMode)
        {
            appliedMode = Main.FrameSkipMode;
            if (Main.dedServ || !_hasSavedOriginalFrameSkip)
                return false;

            if (!_didModifyFrameSkip && !_antiSpiralActive)
                return false;

            // Preserve any manual change the user made in Terraria's own Video Settings
            if (Main.FrameSkipMode != _lastObservedFrameSkip)
            {
                _originalFrameSkip = Main.FrameSkipMode;
                _lastObservedFrameSkip = Main.FrameSkipMode;
                _userChangedInTerrariaMenu = true;
                _didModifyFrameSkip = false;
                _antiSpiralActive = false;
                return false;
            }

            if (_userChangedInTerrariaMenu || Main.FrameSkipMode == _originalFrameSkip)
                return false;

            appliedMode = Main.FrameSkipMode;
            Main.FrameSkipMode = _originalFrameSkip;
            return true;
        }

        internal static void RestoreFrameSkipAfterSaveSettings(FrameSkipMode appliedMode)
        {
            if (Main.dedServ || (!_didModifyFrameSkip && !_antiSpiralActive) || _userChangedInTerrariaMenu)
                return;

            Main.FrameSkipMode = appliedMode;
            _lastObservedFrameSkip = appliedMode;
        }

        private static void ApplyConfiguredFrameSkip()
        {
            FrameSkipOverrideMode mode = OptimizerCache.FrameSkipOverride;
            if (mode == FrameSkipOverrideMode.Unchanged)
            {
                if (_hasSavedOriginalFrameSkip && _didModifyFrameSkip && !_userChangedInTerrariaMenu)
                {
                    if (Main.FrameSkipMode != _originalFrameSkip)
                        Main.FrameSkipMode = _originalFrameSkip;
                    _didModifyFrameSkip = false;
                }
                _lastObservedFrameSkip = Main.FrameSkipMode;
                return;
            }

            if (OptimizerCache.ShouldYieldMobilePerfFrameSkip ||
                (OptimizerCache.AutoYieldToOtherOptimizers &&
                 OptimizerCache.HasHighFpsSupport &&
                 OptimizerCache.IsHighFpsMotionSmoothingActive() &&
                 mode != FrameSkipOverrideMode.Off))
            {
                _lastObservedFrameSkip = Main.FrameSkipMode;
                return;
            }

            FrameSkipMode target = mode switch
            {
                FrameSkipOverrideMode.On => FrameSkipMode.On,
                FrameSkipOverrideMode.Subtle => FrameSkipMode.Subtle,
                FrameSkipOverrideMode.Off => FrameSkipMode.Off,
                _ => Main.FrameSkipMode
            };

            if (Main.FrameSkipMode != target)
            {
                Main.FrameSkipMode = target;
                _didModifyFrameSkip = true;
            }

            _lastObservedFrameSkip = Main.FrameSkipMode;
        }

        private static void UpdateAdaptiveFpsMeter()
        {
            if (Main.gameMenu || Main.gamePaused || !Main.hasFocus)
            {
                _fpsWindowStart = Stopwatch.GetTimestamp();
                _fpsFrameCount = 0;
                return;
            }

            if (_worldLoadGraceUntilTick != 0 && unchecked((int)(_worldLoadGraceUntilTick - Main.GameUpdateCount)) > 0)
            {
                _fpsWindowStart = Stopwatch.GetTimestamp();
                _fpsFrameCount = 0;
                OptimizerCache.MeasuredFps = OptimizerCache.IsSub60LauncherCap ? OptimizerCache.LauncherFrameRateCap : 60f;
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double elapsedSec = (now - _fpsWindowStart) / (double)Stopwatch.Frequency;
            if (elapsedSec < 0.5)
                return;

            // Discard abnormal gaps (e.g. OS suspend / resume stall) so MeasuredFps isn't poisoned
            if (elapsedSec > 2.5)
            {
                _fpsWindowStart = now;
                _fpsFrameCount = 0;
                return;
            }

            float instantFps = (float)(_fpsFrameCount / elapsedSec);
            _fpsWindowStart = now;
            _fpsFrameCount = 0;

            long allocNow = GC.GetAllocatedBytesForCurrentThread();
            if (_lastAllocBytes > 0 && allocNow >= _lastAllocBytes)
            {
                float instantMbPerSec = (float)((allocNow - _lastAllocBytes) / (1048576.0 * elapsedSec));
                OptimizerCache.MeasuredAllocMbPerSec = OptimizerCache.MeasuredAllocMbPerSec <= 0.01f
                    ? instantMbPerSec
                    : OptimizerCache.MeasuredAllocMbPerSec * 0.65f + instantMbPerSec * 0.35f;
            }
            _lastAllocBytes = allocNow;

            // Fast-attack / slow-release EMA: react quickly to sudden boss FPS drops while keeping recovery smooth
            float alpha = instantFps < OptimizerCache.MeasuredFps ? 0.65f : 0.30f;
            OptimizerCache.MeasuredFps = OptimizerCache.MeasuredFps * (1f - alpha) + instantFps * alpha;
            UpdateFrameSkipAntiSpiral();

            // Require 3 consecutive samples > 68 FPS before treating the session as genuinely uncapped
            // (prevents 60 Hz Swappy/OS caps or 60 Hz HighFPSSupport from locking stress mode ON)
            if (instantFps > 68f)
            {
                if (instantFps > _observedPeakFps && instantFps <= 240f)
                    _observedPeakFps = instantFps;

                if (!OptimizerCache.ObservedUncappedFps)
                {
                    _uncappedFpsSamples++;
                    if (_uncappedFpsSamples >= 3)
                        OptimizerCache.ObservedUncappedFps = true;
                }
            }
            else if (!OptimizerCache.ObservedUncappedFps)
            {
                _uncappedFpsSamples = 0;
            }

            if (!OptimizerCache.EnableAdaptiveStressMode)
            {
                if (OptimizerCache.AdaptiveStressLevel != 0)
                {
                    OptimizerCache.AdaptiveStressLevel = 0;
                    OptimizerCache.BumpConfigRevision();
                    OptimizerCache.PendingGraphicsSync = true;
                    OptimizerCache.RefreshHotCullFlags();
                }
                _lowFpsSamples = 0;
                _recoverFpsSamples = 0;
                _stressBackoffTier = 0;
                _lastCalmRecoverTick = 0;
                return;
            }

            // 5-stage Adaptive Quality Engine anchored directly to user's AdaptiveFpsThreshold (target):
            //   Level 4 (Lowest/Minimal) : FPS <= target (around or below user's target FPS)
            //   Level 3 (Strong)         : target < FPS <= target + 25% of headroom
            //   Level 2 (Balanced)       : target + 25% < FPS <= target + 50% of headroom
            //   Level 1 (Light)          : target + 50% < FPS <= target + 75% of headroom
            //   Level 0 (Full Quality)   : FPS > target + 75% of headroom (smooth FPS -> highest quality!)
            float configuredThreshold = OptimizerCache.AdaptiveFpsThreshold;
            // Only treat the session as uncapped once FPS > 68 has actually been observed;
            // HighFPSSupport on a 60 Hz display still caps at 60 FPS and must use the 60 Hz ceiling.
            bool uncapped = OptimizerCache.ObservedUncappedFps;
            bool sub60Cap = !uncapped && OptimizerCache.IsSub60LauncherCap;

            float targetFloor;
            float ceiling;
            if (sub60Cap)
            {
                // User selected a sub-60 FPS cap (30-59 FPS) in tML Pocket Launcher v0.2.2.1+:
                // anchor adaptive ceiling just below their chosen cap so steady capped FPS stays Level 0.
                int cap = OptimizerCache.LauncherFrameRateCap;
                ceiling = Math.Max(22f, cap - 2f);
                targetFloor = Math.Min(configuredThreshold, Math.Max(18f, cap - 7f));
            }
            else
            {
                // Keep safe headroom below a 60 FPS cap so steady 58-60 FPS always reaches Level 0 (Full Quality).
                // On uncapped 90/120 Hz devices, do NOT inflate the stress ceiling to 75-85 FPS when the player's
                // target is <= 55 FPS (e.g. default 45): smooth 65-85 FPS gameplay must stay calmly at Level 0.
                // Only scale the ceiling above 57.5 FPS if the user explicitly configured a > 55 FPS target.
                targetFloor = uncapped ? configuredThreshold : Math.Min(configuredThreshold, 51f);
                ceiling = (uncapped && configuredThreshold > 55f)
                    ? Math.Max(targetFloor + 12f, Math.Min(_observedPeakFps - 3f, targetFloor + 20f))
                    : 57.5f;
            }
            float span = Math.Max(sub60Cap ? 4f : 6f, ceiling - targetFloor);

            // Upper FPS boundary of each stress level (below threshold[k] => at least level k)
            float t4 = targetFloor;                 // <= t4 -> Level 4 (Lowest)
            float t3 = targetFloor + span * 0.25f;  // <= t3 -> Level 3 (Strong)
            float t2 = targetFloor + span * 0.50f;  // <= t2 -> Level 2 (Balanced)
            float t1 = targetFloor + span * 0.75f;  // <= t1 -> Level 1 (Light); > t1 -> Level 0 (Full)

            float fps = OptimizerCache.MeasuredFps;
            int currentLevel = OptimizerCache.AdaptiveStressLevel;
            int desiredLevel = fps <= t4 ? 4
                : fps <= t3 ? 3
                : fps <= t2 ? 2
                : fps <= t1 ? 1
                : 0;

            uint tick = Main.GameUpdateCount;
            bool inBoss = OptimizerCache.AnyBossAlive;

            // Decay flapping backoff once gameplay stays smooth at Level 0
            if (currentLevel == 0 && _stressBackoffTier > 0 && _lastCalmRecoverTick != 0 &&
                unchecked(tick - _lastCalmRecoverTick) >= StressFlapWindowTicks)
            {
                _stressBackoffTier = 0;
                _lastCalmRecoverTick = 0;
            }

            if (desiredLevel > currentLevel)
            {
                // Dropping quality to protect FPS: respond quickly (bypass settle hold on severe crash <= target)
                bool emergencyDrop = (fps <= t4 - 3f || instantFps <= t4 - 5f) && currentLevel < 4;
                if (!emergencyDrop && _lastStressChangeTick != 0 && unchecked(tick - _lastStressChangeTick) < StressHoldTicksBase / 2u)
                {
                    _recoverFpsSamples = 0;
                    return;
                }

                _lowFpsSamples++;
                _recoverFpsSamples = 0;
                int neededLow = emergencyDrop ? 2 : 3;
                if (_lowFpsSamples >= neededLow)
                {
                    if (_lastCalmRecoverTick != 0 && unchecked(tick - _lastCalmRecoverTick) < StressFlapWindowTicks)
                        _stressBackoffTier = Math.Min(_stressBackoffTier + 1, 2);

                    // Jump straight to desiredLevel on severe drops, otherwise step 1-2 tiers smoothly
                    int nextLevel = emergencyDrop ? desiredLevel : Math.Min(desiredLevel, currentLevel + 2);
                    OptimizerCache.AdaptiveStressLevel = nextLevel;
                    OptimizerCache.BumpConfigRevision();
                    OptimizerCache.PendingGraphicsSync = true;
                    OptimizerCache.RefreshHotCullFlags();
                    _lastStressChangeTick = tick;
                    _lowFpsSamples = 0;
                    _recoverFpsSamples = 0;
                }
            }
            else if (desiredLevel < currentLevel)
            {
                // Stepping quality UP as FPS improves (works in bosses too, with hysteresis to prevent flicker)
                uint holdTicks = _stressBackoffTier switch
                {
                    0 => StressHoldTicksBase,
                    1 => StressHoldTicksTier1,
                    _ => StressHoldTicksTier2
                };
                if (_lastStressChangeTick != 0 && unchecked(tick - _lastStressChangeTick) < holdTicks)
                {
                    _lowFpsSamples = 0;
                    _recoverFpsSamples = 0;
                    return;
                }

                float hysteresis = Math.Min(2.0f, span * 0.12f);
                float recoverGate = currentLevel switch
                {
                    4 => Math.Min(t4 + hysteresis, ceiling),
                    3 => Math.Min(t3 + hysteresis, ceiling),
                    2 => Math.Min(t2 + hysteresis, ceiling),
                    _ => Math.Min(t1 + hysteresis, ceiling)
                };

                if (fps >= recoverGate)
                {
                    _recoverFpsSamples++;
                    _lowFpsSamples = 0;
                    int neededRecover = inBoss ? 6 : 4;
                    if (_recoverFpsSamples >= neededRecover)
                    {
                        // Step UP 1 tier at a time so visuals restore smoothly without sudden stutter
                        int nextLevel = Math.Max(0, currentLevel - 1);
                        OptimizerCache.AdaptiveStressLevel = nextLevel;
                        OptimizerCache.BumpConfigRevision();
                        OptimizerCache.PendingGraphicsSync = true;
                        OptimizerCache.RefreshHotCullFlags();
                        _lastStressChangeTick = tick;
                        if (nextLevel == 0)
                            _lastCalmRecoverTick = tick;
                        _recoverFpsSamples = 0;
                        _lowFpsSamples = 0;
                    }
                }
                else
                {
                    _recoverFpsSamples = 0;
                }
            }
            else
            {
                _lowFpsSamples = 0;
                _recoverFpsSamples = 0;
            }
        }

        private static void UpdateFrameSkipAntiSpiral()
        {
            // Strictly opt-in (default OFF): FrameSkip=Subtle runs exact 60 Hz at >=60 FPS and seamlessly
            // slows simulation proportionally below 60 FPS (like High FPS Support) instead of skipping
            // frames or ping-ponging On <-> Subtle back and forth mid-fight.
            bool yieldedToHighFps =
                (OptimizerCache.AutoYieldToOtherOptimizers &&
                 OptimizerCache.HasHighFpsSupport &&
                 OptimizerCache.IsHighFpsMotionSmoothingActive()) ||
                OptimizerCache.IsLauncherUncapped ||
                OptimizerCache.ShouldYieldMobilePerfFrameSkip;

            if (!OptimizerCache.ShouldApplyFrameSkipAntiSpiral ||
                OptimizerCache.FrameSkipOverride == FrameSkipOverrideMode.On ||
                _userChangedInTerrariaMenu ||
                yieldedToHighFps)
            {
                RestoreAntiSpiralIfNeeded();
                return;
            }

            if (!_antiSpiralActive && Main.FrameSkipMode == FrameSkipMode.On)
            {
                Main.FrameSkipMode = FrameSkipMode.Subtle;
                _lastObservedFrameSkip = FrameSkipMode.Subtle;
                _antiSpiralActive = true;
            }
        }

        private static void RestoreAntiSpiralIfNeeded()
        {
            if (!_antiSpiralActive)
                return;

            _antiSpiralActive = false;

            if (!Main.dedServ && !_userChangedInTerrariaMenu && Main.FrameSkipMode == FrameSkipMode.Subtle)
            {
                FrameSkipMode restore = _hasSavedOriginalFrameSkip ? _originalFrameSkip : FrameSkipMode.On;
                Main.FrameSkipMode = restore;
                _lastObservedFrameSkip = restore;
            }
        }

        private void EmitCompatibilityHintIfNeeded()
        {
            if (OptimizerCache.DetectedIncompatibleMods.Length > 0)
            {
                string conflictList = string.Join(", ", OptimizerCache.DetectedIncompatibleMods);
                string line1 = $"[UltraOptimizer] WARNING: Incompatible optimizer mod(s) detected: {conflictList}!";
                string line2 = "[UltraOptimizer] Stacking mods like Nitrate or Overperformance causes 60 FPS locks, hook clashes, and lower 1% lows. Please disable them for best performance.";
                Mod.Logger.Warn(line1);
                Mod.Logger.Warn(line2);
                try
                {
                    Main.NewText(line1, new Color(255, 110, 80));
                    Main.NewText(line2, new Color(255, 200, 115));
                }
                catch { }
            }

            if (OptimizerCache.ShowCompatibilityHints && OptimizerCache.DetectedRedundantMods.Length > 0)
            {
                string redList = string.Join(", ", OptimizerCache.DetectedRedundantMods);
                string msg = OptimizerCache.HasExternalCleanupMod
                    ? $"[UltraOptimizer] Note: {redList} detected - UltraOptimizer automatically yields dust hooks to avoid overlap."
                    : $"[UltraOptimizer] Note: {redList} detected - UltraOptimizer already includes built-in projectile visibility (/uo proj) and clutter controls.";
                Mod.Logger.Info(msg);
                try { Main.NewText(msg, new Color(150, 230, 220)); } catch { }
            }

            if (OptimizerCache.MitigatedHighFpsTileFlags.Length > 0 && !_tileFixNotified)
            {
                EmitHighFpsTileFixNotice();
            }
        }

        private void EmitHighFpsTileFixNotice()
        {
            _tileFixNotified = true;
            string fixMsg = $"[UltraOptimizer] Auto-fixed Android tile glitch: paused HighFPSSupport {string.Join(", ", OptimizerCache.MitigatedHighFpsTileFlags)} (Motion Smoothing kept ON).";
            Mod.Logger.Info(fixMsg);
            try { Main.NewText(fixMsg, new Color(150, 230, 220)); } catch { }
        }
    }
}
