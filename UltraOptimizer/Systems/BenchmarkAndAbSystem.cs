using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Graphics;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Built-in zero-idle-overhead ABBA A/B benchmark system (/uo ab):
    /// - Alternates ON -> OFF -> OFF -> ON (ABBA) to cancel out boss phase drift, camera movement, and thermals.
    /// - Measures Avg FPS, 1% Low FPS, 0.1% Low FPS, P99 frame time (ms), GC Gen0/1/2 deltas, and Alloc MB/s
    ///   using a preallocated float ring buffer (zero per-frame allocations).
    /// - Restores exact original settings automatically on completion, cancel, or world/mod unload.
    /// - Flags any feature whose 1% low FPS gain is <= 0 on the player's actual hardware.
    /// </summary>
    public class BenchmarkAndAbSystem : ModSystem
    {
        private const int MaxSamplesPerArm = 4096;
        private const int WarmupFramesPerPhase = 24;

        private enum FeatureId
        {
            Parallax,
            Afterimages,
            DebuffFx,
            LightRate,
            Gore,
            BossSky,
            EffectRes,
            DustLight,
            HideDust,
            SwingFx,
            WeaponCap,
            FargoTrails,
            LumShaders,
            StormAndRain,
            DamageMerge,
            OffscreenCull
        }

        private struct SavedSnapshot
        {
            public BackgroundParallaxMode BackgroundParallax;
            public TrailAfterimageMode ProjectileAfterimages;
            public DebuffFxThrottleMode NpcDebuffEffects;
            public LightingUpdateRateMode LightingUpdateRate;
            public GoreDetailMode GoreDetail;
            public BossSkyDetailMode BossSkyMode;
            public EffectResolutionScaleMode EffectResolutionScale;
            public DustLightingMode DustLightingMode;
            public HideDustMode HideDust;
            public UniversalWeaponFxMode UniversalWeaponFx;
            public ProjDensityCapMode WeaponProjectileFxCap;
            public bool FargoDirectTrails;
            public LuminanceShaderMode LuminanceShaders;
            public bool OptimizeStormAndRain;
            public bool AggregateDamageNumbers;
            public bool OffscreenEntityCulling;
            public bool EnableAdaptiveStressMode;
        }

        private struct ArmStats
        {
            public int Count;
            public float AvgFps;
            public float OnePctLowFps;
            public float PointOnePctLowFps;
            public float P99Ms;
            public float AllocMbPerSec;
            public int Gc0;
            public int Gc1;
            public int Gc2;
        }

        private static readonly FeatureId[] DefaultSuite =
        {
            FeatureId.Parallax,
            FeatureId.Afterimages,
            FeatureId.DebuffFx,
            FeatureId.LightRate,
            FeatureId.Gore,
            FeatureId.EffectRes,
            FeatureId.DustLight
        };

        private static readonly float[] _onFramesMs = new float[MaxSamplesPerArm];
        private static readonly float[] _offFramesMs = new float[MaxSamplesPerArm];
        private static readonly float[] _sortScratch = new float[MaxSamplesPerArm];
        private static readonly List<FeatureId> _queue = new(16);
        private static readonly List<string> _flaggedNoGain = new(16);

        private static bool _running;
        private static FeatureId _activeFeature;
        private static SavedSnapshot _saved;
        private static double _phaseSeconds = 5.0;
        private static int _phaseIndex; // 0=ON, 1=OFF, 2=OFF, 3=ON (ABBA)
        private static int _phaseWarmupLeft;
        private static double _phaseActiveSec;
        private static long _phaseActiveAllocBytes;
        private static long _lastFrameTs;
        private static long _lastFrameAlloc;
        private static int _phaseStartGc0;
        private static int _phaseStartGc1;
        private static int _phaseStartGc2;

        private static int _onCount;
        private static int _offCount;
        private static double _onTotalSec;
        private static double _offTotalSec;
        private static long _onAllocBytes;
        private static long _offAllocBytes;
        private static int _onGc0, _onGc1, _onGc2;
        private static int _offGc0, _offGc1, _offGc2;

        private static readonly Color AccentColor = new(110, 235, 200);
        private static readonly Color GoodColor = new(130, 255, 145);
        private static readonly Color NeutralColor = new(235, 225, 130);
        private static readonly Color FlagColor = new(255, 135, 95);

        public static bool IsRunning => _running;

        public override void ModifyTransformMatrix(ref SpriteViewMatrix Transform)
        {
            if (!_running || Main.dedServ)
                return;

            if (Main.gameMenu || Main.gamePaused || !Main.hasFocus)
            {
                _lastFrameTs = Stopwatch.GetTimestamp();
                _lastFrameAlloc = GC.GetAllocatedBytesForCurrentThread();
                return;
            }

            long now = Stopwatch.GetTimestamp();
            long allocNow = GC.GetAllocatedBytesForCurrentThread();
            if (_lastFrameTs == 0)
            {
                _lastFrameTs = now;
                _lastFrameAlloc = allocNow;
                return;
            }

            double dtSec = (now - _lastFrameTs) / (double)Stopwatch.Frequency;
            long dtAlloc = allocNow >= _lastFrameAlloc ? (allocNow - _lastFrameAlloc) : 0L;
            _lastFrameTs = now;
            _lastFrameAlloc = allocNow;

            if (dtSec <= 0.0001 || dtSec > 0.5)
                return;

            if (_phaseWarmupLeft > 0)
            {
                _phaseWarmupLeft--;
                if (_phaseWarmupLeft == 0)
                    BeginMeasurementWindow();
                return;
            }

            float dtMs = (float)(dtSec * 1000.0);
            _phaseActiveSec += dtSec;
            _phaseActiveAllocBytes += dtAlloc;

            bool isOnArm = (_phaseIndex == 0 || _phaseIndex == 3);
            if (isOnArm)
            {
                if (_onCount < MaxSamplesPerArm)
                    _onFramesMs[_onCount++] = dtMs;
            }
            else
            {
                if (_offCount < MaxSamplesPerArm)
                    _offFramesMs[_offCount++] = dtMs;
            }

            if (_phaseActiveSec >= _phaseSeconds)
            {
                FinishCurrentPhase(isOnArm);
                AdvancePhaseOrFeature();
            }
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;
            StopInternal(notify: false);
        }

        public override void Unload()
        {
            StopInternal(notify: false);
            _queue.Clear();
            _flaggedNoGain.Clear();
            Array.Clear(_onFramesMs, 0, _onFramesMs.Length);
            Array.Clear(_offFramesMs, 0, _offFramesMs.Length);
            Array.Clear(_sortScratch, 0, _sortScratch.Length);
        }

        internal static bool StartSingle(string featureName, double phaseSeconds, out string reply)
        {
            if (!TryParseFeature(featureName, out FeatureId id))
            {
                reply = "[UltraOptimizer AB] Unknown feature. Options: parallax, afterimages, debuff, lightrate, gore, bosssky, effectres, dustlight, hidedust, swingfx, weaponcap, fargotrails, lumshaders, storm, dmgmerge, cull, suite.";
                return false;
            }

            if (id == FeatureId.EffectRes &&
                (OptimizerCache.IsDynamicResScaleEnabled || OptimizerCache.IsDecoupledWorldScaleEnabled))
            {
                reply = "[UltraOptimizer AB] EffectResolutionScale yields while tML Pocket Launcher DRS or DecoupledWorldScale is active (both arms would run at Full). Disable launcher scaling to A/B test effectres.";
                return false;
            }

            StopInternal(notify: false);
            _queue.Clear();
            _flaggedNoGain.Clear();
            _queue.Add(id);
            _phaseSeconds = Math.Clamp(phaseSeconds, 2.0, 20.0);
            CaptureBaseline();
            StartNextQueuedFeature();
            reply = $"[UltraOptimizer AB] Started ABBA test for {GetFeatureLabel(id)} ({_phaseSeconds:0.#}s x 4 phases = {_phaseSeconds * 4.0:0.#}s; keep playing normally). Use /uo ab stop to cancel.";
            return true;
        }

        internal static bool StartSuite(double phaseSeconds, out string reply)
        {
            StopInternal(notify: false);
            _queue.Clear();
            _flaggedNoGain.Clear();
            bool skipEffectRes = OptimizerCache.IsDynamicResScaleEnabled || OptimizerCache.IsDecoupledWorldScaleEnabled;
            for (int i = 0; i < DefaultSuite.Length; i++)
            {
                if (skipEffectRes && DefaultSuite[i] == FeatureId.EffectRes)
                    continue;
                _queue.Add(DefaultSuite[i]);
            }
            int totalFeatures = _queue.Count;
            _phaseSeconds = Math.Clamp(phaseSeconds, 2.0, 15.0);
            CaptureBaseline();
            StartNextQueuedFeature();
            reply = $"[UltraOptimizer AB] Started {totalFeatures}-feature ABBA suite ({_phaseSeconds:0.#}s/phase). Original settings restore automatically when finished or via /uo ab stop.";
            return true;
        }

        internal static string StopUser()
        {
            if (!_running)
                return "[UltraOptimizer AB] No A/B test is currently running.";

            StopInternal(notify: false);
            return "[UltraOptimizer AB] Stopped and restored all original settings.";
        }

        private static void StopInternal(bool notify)
        {
            bool wasRunning = _running;
            _running = false;
            _queue.Clear();
            _lastFrameTs = 0;
            _lastFrameAlloc = 0;
            _phaseActiveSec = 0;
            _phaseActiveAllocBytes = 0;

            if (wasRunning)
                RestoreBaseline();

            if (notify && wasRunning && !Main.gameMenu)
                Main.NewText("[UltraOptimizer AB] Complete. All original settings restored.", AccentColor);
        }

        private static void CaptureBaseline()
        {
            _saved = new SavedSnapshot
            {
                BackgroundParallax = OptimizerCache.BackgroundParallax,
                ProjectileAfterimages = OptimizerCache.ProjectileAfterimages,
                NpcDebuffEffects = OptimizerCache.NpcDebuffEffects,
                LightingUpdateRate = OptimizerCache.LightingUpdateRate,
                GoreDetail = OptimizerCache.GoreDetail,
                BossSkyMode = OptimizerCache.BossSkyMode,
                EffectResolutionScale = OptimizerCache.EffectResolutionScale,
                DustLightingMode = OptimizerCache.DustLightingMode,
                HideDust = OptimizerCache.HideDust,
                UniversalWeaponFx = OptimizerCache.UniversalWeaponFx,
                WeaponProjectileFxCap = OptimizerCache.WeaponProjectileFxCap,
                FargoDirectTrails = OptimizerCache.FargoDirectTrails,
                LuminanceShaders = OptimizerCache.LuminanceShaders,
                OptimizeStormAndRain = OptimizerCache.OptimizeStormAndRain,
                AggregateDamageNumbers = OptimizerCache.AggregateDamageNumbers,
                OffscreenEntityCulling = OptimizerCache.OffscreenEntityCulling,
                EnableAdaptiveStressMode = OptimizerCache.EnableAdaptiveStressMode
            };
        }

        private static void RestoreBaseline()
        {
            OptimizerCache.BackgroundParallax = _saved.BackgroundParallax;
            OptimizerCache.ProjectileAfterimages = _saved.ProjectileAfterimages;
            OptimizerCache.NpcDebuffEffects = _saved.NpcDebuffEffects;
            OptimizerCache.LightingUpdateRate = _saved.LightingUpdateRate;
            OptimizerCache.GoreDetail = _saved.GoreDetail;
            OptimizerCache.BossSkyMode = _saved.BossSkyMode;
            OptimizerCache.EffectResolutionScale = _saved.EffectResolutionScale;
            OptimizerCache.DustLightingMode = _saved.DustLightingMode;
            OptimizerCache.HideDust = _saved.HideDust;
            OptimizerCache.UniversalWeaponFx = _saved.UniversalWeaponFx;
            OptimizerCache.WeaponProjectileFxCap = _saved.WeaponProjectileFxCap;
            OptimizerCache.FargoDirectTrails = _saved.FargoDirectTrails;
            OptimizerCache.LuminanceShaders = _saved.LuminanceShaders;
            OptimizerCache.OptimizeStormAndRain = _saved.OptimizeStormAndRain;
            OptimizerCache.AggregateDamageNumbers = _saved.AggregateDamageNumbers;
            OptimizerCache.OffscreenEntityCulling = _saved.OffscreenEntityCulling;
            OptimizerCache.EnableAdaptiveStressMode = _saved.EnableAdaptiveStressMode;
            OptimizerCache.BumpConfigRevision();
            OptimizerCache.PendingGraphicsSync = true;
            OptimizerCache.PendingLightingSync = true;
            OptimizerCache.RefreshHotCullFlags();
        }

        private static void StartNextQueuedFeature()
        {
            if (_queue.Count == 0)
            {
                if (_flaggedNoGain.Count > 0 && !Main.gameMenu)
                {
                    Main.NewText($"[UltraOptimizer AB] Flagged (no 1% Low gain on this device): {string.Join(", ", _flaggedNoGain)}", FlagColor);
                }
                StopInternal(notify: true);
                return;
            }

            _activeFeature = _queue[0];
            _queue.RemoveAt(0);
            RestoreBaseline();
            // Freeze adaptive stress flapping while measuring a single feature
            OptimizerCache.EnableAdaptiveStressMode = false;

            _onCount = 0;
            _offCount = 0;
            _onTotalSec = 0;
            _offTotalSec = 0;
            _onAllocBytes = 0;
            _offAllocBytes = 0;
            _onGc0 = _onGc1 = _onGc2 = 0;
            _offGc0 = _offGc1 = _offGc2 = 0;

            _phaseIndex = 0;
            _running = true;
            _lastFrameTs = Stopwatch.GetTimestamp();
            _lastFrameAlloc = GC.GetAllocatedBytesForCurrentThread();
            ApplyArmAndBeginWarmup(enabled: true);
        }

        private static void ApplyArmAndBeginWarmup(bool enabled)
        {
            ApplyFeatureState(_activeFeature, enabled);
            _phaseWarmupLeft = WarmupFramesPerPhase;
            _phaseActiveSec = 0;
            _phaseActiveAllocBytes = 0;
        }

        private static void BeginMeasurementWindow()
        {
            _phaseActiveSec = 0;
            _phaseActiveAllocBytes = 0;
            _phaseStartGc0 = GC.CollectionCount(0);
            _phaseStartGc1 = GC.CollectionCount(1);
            _phaseStartGc2 = GC.CollectionCount(2);
        }

        private static void FinishCurrentPhase(bool isOnArm)
        {
            double sec = Math.Max(0.01, _phaseActiveSec);
            long alloc = Math.Max(0L, _phaseActiveAllocBytes);
            int g0 = Math.Max(0, GC.CollectionCount(0) - _phaseStartGc0);
            int g1 = Math.Max(0, GC.CollectionCount(1) - _phaseStartGc1);
            int g2 = Math.Max(0, GC.CollectionCount(2) - _phaseStartGc2);

            if (isOnArm)
            {
                _onTotalSec += sec;
                _onAllocBytes += alloc;
                _onGc0 += g0;
                _onGc1 += g1;
                _onGc2 += g2;
            }
            else
            {
                _offTotalSec += sec;
                _offAllocBytes += alloc;
                _offGc0 += g0;
                _offGc1 += g1;
                _offGc2 += g2;
            }
        }

        private static void AdvancePhaseOrFeature()
        {
            _phaseIndex++;
            if (_phaseIndex < 4)
            {
                bool nextOn = (_phaseIndex == 0 || _phaseIndex == 3);
                ApplyArmAndBeginWarmup(nextOn);
                return;
            }

            ReportActiveFeatureResult();
            StartNextQueuedFeature();
        }

        private static void ReportActiveFeatureResult()
        {
            ArmStats onStats = ComputeStats(_onFramesMs, _onCount, _onTotalSec, _onAllocBytes, _onGc0, _onGc1, _onGc2);
            ArmStats offStats = ComputeStats(_offFramesMs, _offCount, _offTotalSec, _offAllocBytes, _offGc0, _offGc1, _offGc2);

            float delta1Pct = onStats.OnePctLowFps - offStats.OnePctLowFps;
            float deltaAvg = onStats.AvgFps - offStats.AvgFps;
            float deltaAlloc = onStats.AllocMbPerSec - offStats.AllocMbPerSec;

            string label = GetFeatureLabel(_activeFeature);
            string verdict;
            Color color;
            if (delta1Pct >= 1.5f || (delta1Pct >= 0.5f && deltaAvg >= 2.0f))
            {
                verdict = $"HELPS (+{delta1Pct:0.0} 1% Low)";
                color = GoodColor;
            }
            else if (delta1Pct <= -0.5f)
            {
                verdict = $"FLAG: HURTS ({delta1Pct:0.0} 1% Low)";
                color = FlagColor;
                _flaggedNoGain.Add(label);
            }
            else
            {
                verdict = $"FLAG: NO GAIN ({delta1Pct:+0.0;-0.0;0.0} 1% Low)";
                color = NeutralColor;
                _flaggedNoGain.Add(label);
            }

            string summary =
                $"[UO AB] {label}: {verdict} | ON: Avg={onStats.AvgFps:0.0} 1%Low={onStats.OnePctLowFps:0.0} 0.1%={onStats.PointOnePctLowFps:0.0} P99={onStats.P99Ms:0.0}ms Alloc={onStats.AllocMbPerSec:0.1}MB/s GC={onStats.Gc0}/{onStats.Gc1}/{onStats.Gc2} | OFF: Avg={offStats.AvgFps:0.0} 1%Low={offStats.OnePctLowFps:0.0} P99={offStats.P99Ms:0.0}ms Alloc={offStats.AllocMbPerSec:0.1}MB/s (dAlloc={deltaAlloc:+0.1;-0.1;0.0}MB/s)";

            if (!Main.gameMenu)
                Main.NewText(summary, color);

            Mod mod = ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>();
            mod?.Logger.Info(summary);
        }

        private static ArmStats ComputeStats(float[] rawMs, int count, double totalSec, long allocBytes, int g0, int g1, int g2)
        {
            ArmStats st = default;
            st.Count = count;
            st.Gc0 = g0;
            st.Gc1 = g1;
            st.Gc2 = g2;
            st.AllocMbPerSec = totalSec > 0.01 ? (float)(allocBytes / (1048576.0 * totalSec)) : 0f;
            if (count <= 0)
                return st;

            double sumMs = 0.0;
            for (int i = 0; i < count; i++)
            {
                float ms = rawMs[i];
                _sortScratch[i] = ms;
                sumMs += ms;
            }

            Array.Sort(_sortScratch, 0, count);
            st.AvgFps = sumMs > 0.01 ? (float)((count * 1000.0) / sumMs) : 0f;

            int p99Idx = Math.Clamp((int)(count * 0.99), 0, count - 1);
            st.P99Ms = _sortScratch[p99Idx];

            int worst1Pct = Math.Max(1, count / 100);
            double sum1Pct = 0.0;
            for (int i = count - worst1Pct; i < count; i++)
                sum1Pct += _sortScratch[i];
            st.OnePctLowFps = sum1Pct > 0.01 ? (float)((worst1Pct * 1000.0) / sum1Pct) : 0f;

            int worst01Pct = Math.Max(1, count / 1000);
            double sum01Pct = 0.0;
            for (int i = count - worst01Pct; i < count; i++)
                sum01Pct += _sortScratch[i];
            st.PointOnePctLowFps = sum01Pct > 0.01 ? (float)((worst01Pct * 1000.0) / sum01Pct) : 0f;

            return st;
        }

        private static void ApplyFeatureState(FeatureId id, bool enabled)
        {
            switch (id)
            {
                case FeatureId.Parallax:
                    OptimizerCache.BackgroundParallax = enabled ? BackgroundParallaxMode.NoParallax : BackgroundParallaxMode.Vanilla;
                    break;
                case FeatureId.Afterimages:
                    OptimizerCache.ProjectileAfterimages = enabled ? TrailAfterimageMode.Off : TrailAfterimageMode.Vanilla;
                    break;
                case FeatureId.DebuffFx:
                    OptimizerCache.NpcDebuffEffects = enabled ? DebuffFxThrottleMode.Minimal : DebuffFxThrottleMode.Vanilla;
                    break;
                case FeatureId.LightRate:
                    OptimizerCache.LightingUpdateRate = enabled ? LightingUpdateRateMode.Half : LightingUpdateRateMode.Full;
                    break;
                case FeatureId.Gore:
                    OptimizerCache.GoreDetail = enabled ? GoreDetailMode.Off : GoreDetailMode.Vanilla;
                    break;
                case FeatureId.BossSky:
                    OptimizerCache.BossSkyMode = enabled ? BossSkyDetailMode.Off : BossSkyDetailMode.Full;
                    break;
                case FeatureId.EffectRes:
                    OptimizerCache.EffectResolutionScale = enabled ? EffectResolutionScaleMode.Half : EffectResolutionScaleMode.Full;
                    break;
                case FeatureId.DustLight:
                    OptimizerCache.DustLightingMode = enabled ? DustLightingMode.DisableAlways : DustLightingMode.Vanilla;
                    break;
                case FeatureId.HideDust:
                    OptimizerCache.HideDust = enabled ? HideDustMode.Always : HideDustMode.Off;
                    break;
                case FeatureId.SwingFx:
                    OptimizerCache.UniversalWeaponFx = enabled ? UniversalWeaponFxMode.Strong : UniversalWeaponFxMode.Off;
                    break;
                case FeatureId.WeaponCap:
                    OptimizerCache.WeaponProjectileFxCap = enabled ? ProjDensityCapMode.Balanced : ProjDensityCapMode.Off;
                    break;
                case FeatureId.FargoTrails:
                    OptimizerCache.FargoDirectTrails = enabled;
                    break;
                case FeatureId.LumShaders:
                    OptimizerCache.LuminanceShaders = enabled ? LuminanceShaderMode.AlwaysSkip : LuminanceShaderMode.Keep;
                    break;
                case FeatureId.StormAndRain:
                    OptimizerCache.OptimizeStormAndRain = enabled;
                    break;
                case FeatureId.DamageMerge:
                    OptimizerCache.AggregateDamageNumbers = enabled;
                    break;
                case FeatureId.OffscreenCull:
                    OptimizerCache.OffscreenEntityCulling = enabled;
                    break;
            }

            OptimizerCache.BumpConfigRevision();
            OptimizerCache.PendingGraphicsSync = true;
            OptimizerCache.PendingLightingSync = true;
            OptimizerCache.RefreshHotCullFlags();
        }

        private static string GetFeatureLabel(FeatureId id) => id switch
        {
            FeatureId.Parallax => "BackgroundParallax",
            FeatureId.Afterimages => "ProjectileAfterimages",
            FeatureId.DebuffFx => "NpcDebuffEffects",
            FeatureId.LightRate => "LightingUpdateRate",
            FeatureId.Gore => "GoreDetail",
            FeatureId.BossSky => "BossSkyMode",
            FeatureId.EffectRes => "EffectResolutionScale(Half)",
            FeatureId.DustLight => "DustLightingMode",
            FeatureId.HideDust => "HideDust",
            FeatureId.SwingFx => "UniversalWeaponFx",
            FeatureId.WeaponCap => "WeaponProjectileFxCap",
            FeatureId.FargoTrails => "FargoDirectTrails",
            FeatureId.LumShaders => "LuminanceShaders",
            FeatureId.StormAndRain => "OptimizeStormAndRain",
            FeatureId.DamageMerge => "AggregateDamageNumbers",
            FeatureId.OffscreenCull => "OffscreenEntityCulling",
            _ => id.ToString()
        };

        private static bool TryParseFeature(string arg, out FeatureId id)
        {
            switch (arg.Trim().ToLowerInvariant())
            {
                case "parallax":
                case "bgparallax":
                case "bg":
                    id = FeatureId.Parallax;
                    return true;
                case "afterimages":
                case "afterimage":
                case "ghosts":
                    id = FeatureId.Afterimages;
                    return true;
                case "debuff":
                case "debuffs":
                case "debufffx":
                    id = FeatureId.DebuffFx;
                    return true;
                case "lightrate":
                case "lightingrate":
                case "tilelight":
                    id = FeatureId.LightRate;
                    return true;
                case "gore":
                case "gibs":
                    id = FeatureId.Gore;
                    return true;
                case "bosssky":
                case "sky":
                    id = FeatureId.BossSky;
                    return true;
                case "effectres":
                case "halfres":
                case "rtscale":
                    id = FeatureId.EffectRes;
                    return true;
                case "dustlight":
                case "dustlighting":
                    id = FeatureId.DustLight;
                    return true;
                case "hidedust":
                case "dust":
                    id = FeatureId.HideDust;
                    return true;
                case "swingfx":
                case "weaponfx":
                    id = FeatureId.SwingFx;
                    return true;
                case "weaponcap":
                case "projcap":
                    id = FeatureId.WeaponCap;
                    return true;
                case "fargotrails":
                case "fargobeams":
                    id = FeatureId.FargoTrails;
                    return true;
                case "lumshaders":
                case "luminance":
                case "shaders":
                    id = FeatureId.LumShaders;
                    return true;
                case "storm":
                case "rain":
                case "lightning":
                    id = FeatureId.StormAndRain;
                    return true;
                case "dmgmerge":
                case "mergetext":
                case "aggdmg":
                    id = FeatureId.DamageMerge;
                    return true;
                case "cull":
                case "wormcull":
                case "offscreencull":
                    id = FeatureId.OffscreenCull;
                    return true;
                default:
                    id = FeatureId.Parallax;
                    return false;
            }
        }
    }
}
