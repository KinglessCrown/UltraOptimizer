using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer
{
    internal enum OverhaulSwordFxMode
    {
        Vanilla,
        Reduced,
        Minimal
    }

    public enum GpuFamilyKind
    {
        Unknown,
        Adreno,
        Mali,
        PowerVR,
        Apple,
        DesktopGpu,
        Software
    }

    public enum CpuTierKind
    {
        Unknown,
        Low,
        Mid,
        High
    }

    public enum RendererBackendKind
    {
        Unknown,
        Vulkan,
        GLES,
        ANGLE,
        Metal,
        OpenGL,
        Direct3D,
        Software
    }

    /// <summary>
    /// Flat static cache for hot-path config flags, GPU/CPU/Renderer-aware platform &amp; hardware detection
    /// (MaxFPS / UltraLow / Mobile / FlagshipOrPC), companion &amp; conflict mod detection,
    /// adaptive stress state, and zoom-aware precomputed per-frame viewport bounds.
    /// </summary>
    internal static class OptimizerCache
    {
        public static bool ConfigLoaded;
        public static uint ConfigRevision = 1u;
        public static bool AnyBossAlive;
        // 5-stage Adaptive Quality scale anchored to user's AdaptiveFpsThreshold:
        // 0 = Full Quality (smooth FPS well above target)
        // 1 = Light, 2 = Balanced, 3 = Strong, 4 = Lowest/Minimal (FPS around or below target)
        public static int AdaptiveStressLevel;
        public static bool AdaptiveStressActive => AdaptiveStressLevel > 0;
        public static bool AdaptiveStressHeavy => AdaptiveStressLevel >= 3;
        public static string AdaptiveStressLabel => AdaptiveStressLevel switch
        {
            4 => "MINIMAL(4)",
            3 => "STRONG(3)",
            2 => "BALANCED(2)",
            1 => "LIGHT(1)",
            _ => "FULL(0)"
        };

        public static float MeasuredFps = 60f;
        public static float MeasuredAllocMbPerSec;
        public static bool ObservedUncappedFps;
        public const int CosmeticBucketCount = 6;
        public const int BucketDust = 0;
        public const int BucketModParticles = 1;
        public const int BucketParallax = 2;
        public const int BucketAfterimages = 3;
        public const int BucketDebuffFx = 4;
        public const int BucketGore = 5;
        public static readonly int[] TargetedBucketDelta = new int[CosmeticBucketCount];
        public static bool PendingFrameSkipApply = true;
        public static bool PendingHighFpsTileFix = true;
        public static bool PendingLightingSync = true;
        public static bool PendingGraphicsSync = true;

        // Platform, Runtime & tML-Pocket Launcher Auto-Detection
        public static bool PlatformDetected;
        public static int RuntimeMajorVersion;
        public static bool IsAndroid;
        public static bool IsIOS;
        public static bool IsMobileLauncher;
        public static bool PreferInterpretedExpressions => !RuntimeFeature.IsDynamicCodeCompiled;
        public static bool IsLauncherUncapped;
        public static int LauncherFrameRateCap = 60;
        public static bool IsSub60LauncherCap => IsMobileLauncher && LauncherFrameRateCap >= 30 && LauncherFrameRateCap < 60;
        public static bool ShouldYieldMobilePerfFrameSkip => IsMobileLauncher && AutoYieldToOtherOptimizers && (HasMobilePerfSuite || LauncherFrameRateCap != 60);
        public static bool IsDynamicResScaleEnabled;
        public static bool IsDecoupledWorldScaleEnabled;
        public static int LauncherRenderResolutionPercent = 100;
        public static bool GlobalNpcItemSkippedAtLoad;
        public static bool BossAddLightHookLoaded;
        public static bool BossAddLightVec2Only;
        public static bool BossSoundHookLoaded;
        public static bool HideDustSpawnGuardActive;
        public static bool ProjPostDrawSkipHookLoaded;
        public static bool HasFargoSouls;
        public static int FargoSoulsHooksInstalled;
        public static bool FargoDirectTrailHookLoaded;
        public static bool HasMobilePerfSuite;
        public static bool MobilePerfConfigLoaded;
        public static bool MobilePerfConfigLive;
        public static bool MobilePerfOffscreenDust = true;
        public static bool MobilePerfOffscreenGore = true;
        public static bool MobilePerfOffscreenVisuals = true;
        public static bool MobilePerfThermalStepDown = true;
        public static bool MobilePerfThermalLightingStep = true;
        public static bool MobilePerfHotLoopPooling = true;
        public static bool MobilePerfTileBatching = true;
        public static bool MobilePerfModPackFixes = true;
        public static bool MobilePerfInterfaceListPerTick = true;
        public static bool MobilePerfBlurLightInBackground = true;
        public static bool MobilePerfHideOtherPlayersAttacks;
        public static int MobilePerfLightingBudget = 1;
        public static int MobilePerfDustBudget = 2000;
        public static bool HasPocketCalamityBossPatch;
        public static bool HasPocketWrathBossPatch;
        public static bool HasPocketFargoBossPatch;
        public static DeviceProfileMode AutoDetectedTier = DeviceProfileMode.Mobile;
        public static string DetectedHardwareSummary = "Unknown";
        public static GpuFamilyKind DetectedGpuFamily = GpuFamilyKind.Unknown;
        public static CpuTierKind DetectedCpuTier = CpuTierKind.Unknown;
        public static RendererBackendKind DetectedRendererBackend = RendererBackendKind.Unknown;
        public static bool IsFillRateSensitiveGpu;
        public static bool IsHighDrawCallOverheadRenderer;
        public static bool IsWeakCpu;

        // Detected companion / redundant / incompatible optimizer mods
        public static bool HasPerformanceFixes;
        public static bool HasHighFpsSupport;
        public static bool HasExternalCleanupMod;
        public static bool HasProjectilesBeGone;
        public static string[] DetectedIncompatibleMods = Array.Empty<string>();
        public static string[] DetectedRedundantMods = Array.Empty<string>();
        public static string[] MitigatedHighFpsTileFlags = Array.Empty<string>();

        // Live HighFPSSupport interop delegates (zero-allocation in hot paths)
        public static Func<bool> HighFpsIsEnabledGetter;
        public static Func<bool> HighFpsIsDustSuppressedGetter;

        // Always-on lossless backend flags (auto-yielding to PerformanceFixes / HighFPSSupport / MobilePerfSuite)
        public const bool AutoYieldToOtherOptimizers = true;
        public static bool CooperateWithMobilePerfSuite = true;
        public static bool YieldToMobilePerfSuite = true;
        public const bool CacheInterfaceLayerListPerTick = true;
        public const bool FastPlainTextParse = true;
        public const bool OptimizeLuminanceIdleOverhead = true;
        public const bool SkipEmptyCalamityRenderTargets = true;
        public const bool SpawnTimeDustThrottle = true;
        public const bool CapVanillaParticles = true;
        public const bool OptimizeCalamityParticles = true;
        public const bool CullOffscreenCalamityParticles = true;
        public const bool OptimizeCalamityMetaballs = true;
        public const bool OptimizeLuminanceAndWotgParticles = true;
        public const bool CullOffscreenLuminanceParticles = true;
        public const bool OptimizeLuminanceMetaballs = true;
        public const bool PreserveEssentialWeaponDust = true;

        // Profiles & Quick Setup
        public static DeviceProfileMode DeviceProfile = DeviceProfileMode.Auto;
        public static ParticleProfileMode ParticleProfile = ParticleProfileMode.Auto;
        public static HideDustMode HideDust = HideDustMode.Off;
        public static bool HideBackground = false;
        public static bool HideOtherPlayerProjectiles = false;
        public static int OwnWeaponVisibility = 100;
        public static int MinionVisibility = 100;
        public static float ActiveOwnWeaponDrawAlpha = 1f;
        public static bool OwnWeaponEntityDrawHooksActive;
        public static bool DisableScreenshake = true;
        public static LightingOverrideMode LightingOverride = LightingOverrideMode.Auto;
        public static float LightingBrightness = 1f;

        // Visuals & Environment
        public static DustLightingMode DustLightingMode = DustLightingMode.Auto;
        public static LightingUpdateRateMode LightingUpdateRate = LightingUpdateRateMode.Auto;
        public static GoreDetailMode GoreDetail = GoreDetailMode.Auto;
        public static EnvironmentDetailMode EnvironmentDetail = EnvironmentDetailMode.Auto;
        public static BackgroundParallaxMode BackgroundParallax = BackgroundParallaxMode.Auto;
        public static EffectResolutionScaleMode EffectResolutionScale = EffectResolutionScaleMode.Auto;
        public static DebuffFxThrottleMode NpcDebuffEffects = DebuffFxThrottleMode.Auto;
        public static TrailAfterimageMode ProjectileAfterimages = TrailAfterimageMode.Auto;
        public static bool CutCosmeticFiltersAndWeather = true;
        public static bool DisableBackgroundDuringBoss = false;
        public static bool OffscreenEntityCulling = true;
        public static bool ModBossVisualReduction = true;
        internal static OverhaulSwordFxMode ActiveOverhaulSwordFx = OverhaulSwordFxMode.Vanilla;
        public static ProjDensityCapMode WeaponProjectileFxCap = ProjDensityCapMode.Auto;
        public static UniversalWeaponFxMode UniversalWeaponFx = UniversalWeaponFxMode.Auto;
        public static UniversalWeaponFxMode ActiveUniversalWeaponFx = UniversalWeaponFxMode.Off;
        public static bool OptimizeFargoSouls = true;
        public static bool HideCombatText = false;
        public static int CwrMeleeSwingScopeDepth;
        public static int SuppressOtherPlayerProjFxDepth;
        public static int SuppressOtherPlayerAudioDepth;

        // Bosses & Advanced
        public static BossRtCadenceMode BossRenderTargetCadence = BossRtCadenceMode.Off;
        public static BossSkyDetailMode BossSkyMode = BossSkyDetailMode.Full;
        public static bool PreloadBossAssets = true;
        public static LuminanceShaderMode LuminanceShaders = LuminanceShaderMode.Keep;
        public static bool CullOffscreenBossLighting = true;
        public static bool ThrottleBossSoundSpam = true;
        public static ProjDensityCapMode BossProjectileFxCap = ProjDensityCapMode.Auto;
        public static bool FargoDirectTrails = true;
        public static bool EnableAdaptiveStressMode = true;
        public static bool EnableTargetedThrottling = true;
        public static int AdaptiveFpsThreshold = 45;
        public static FrameSkipOverrideMode FrameSkipOverride = FrameSkipOverrideMode.Unchanged;
        public static bool FrameSkipAntiSpiral = false;
        public static bool AutoFixHighFpsMobileTileGlitches = false;
        public static bool ShowCompatibilityHints = true;

        // Compact Custom Particle Limits (used only when ParticleProfile == Custom)
        public static int MaxActiveDust = 260;
        public static int MaxVanillaParticles = 60;
        public static int MaxCalamityParticles = 100;
        public static int MaxLuminanceParticles = 160;

        // Unified convenience views used across Systems
        public static bool DisableCosmeticScreenFilters => CutCosmeticFiltersAndWeather;
        public static bool DisableWeatherOverlays => CutCosmeticFiltersAndWeather;
        public static bool DisableAmbientSkyEntities => CutCosmeticFiltersAndWeather;
        public static bool DisableHeavyVisuals => CutCosmeticFiltersAndWeather;
        public static bool CullOffscreenNPCs => OffscreenEntityCulling;
        public static bool CullOffscreenItems => OffscreenEntityCulling;
        public static bool CullOffscreenProjectiles => OffscreenEntityCulling;
        public static bool CullFarOffscreenHostileProjectiles => OffscreenEntityCulling;
        public static bool OptimizeWotgAndWotmDistortion => ModBossVisualReduction;
        public static bool DisableCalamityExtraVisuals => ModBossVisualReduction;
        public static bool OptimizeInfernumVisuals => ModBossVisualReduction;
        public static bool DisableInfernumBlurAndFlash => ModBossVisualReduction;
        public static bool DisableCalamityScreenshake => DisableScreenshake;
        public static bool DisableLuminanceScreenshake => DisableScreenshake;
        public static bool AutoSkipLuminanceFiltersUnderStress => LuminanceShaders == LuminanceShaderMode.SkipUnderStress;
        public static bool DisableLuminanceScreenFilters => LuminanceShaders == LuminanceShaderMode.AlwaysSkip;
        public static EnvironmentDetailMode EffectiveEnvironmentDetail
        {
            get
            {
                if (EnvironmentDetail != EnvironmentDetailMode.Auto)
                    return EnvironmentDetail;

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.VanillaBackend ||
                    eff == DeviceProfileMode.FlagshipOrPC ||
                    (eff == DeviceProfileMode.VanillaBossBoost && !AnyBossAlive))
                {
                    return EnvironmentDetailMode.Vanilla;
                }

                if (eff == DeviceProfileMode.UltraLow ||
                    eff == DeviceProfileMode.MaxFPS ||
                    eff == DeviceProfileMode.VanillaBossBoost)
                {
                    return EnvironmentDetailMode.Minimal;
                }

                // Mobile (Balanced): Full at healthy FPS, Reduced on Light/Balanced dips, Minimal on Strong/Minimal dips
                int tier = EffectiveProfileQualityTier;
                if (tier <= 0)
                    return EnvironmentDetailMode.Vanilla;
                return tier >= 3 ? EnvironmentDetailMode.Minimal : EnvironmentDetailMode.Reduced;
            }
        }

        public static bool CapEnvironment => EffectiveEnvironmentDetail != EnvironmentDetailMode.Vanilla;

        public static int GetEnvSkyStarCap(bool tight) => EffectiveEnvironmentDetail == EnvironmentDetailMode.Minimal ? 0 : (tight ? 0 : 24);
        public static int GetEnvCloudCap(bool tight) => EffectiveEnvironmentDetail == EnvironmentDetailMode.Minimal ? 0 : (tight ? 0 : 4);
        public static int GetEnvRainCap(bool tight) => EffectiveEnvironmentDetail == EnvironmentDetailMode.Minimal ? (tight ? 0 : 8) : (tight ? 0 : 25);
        public static int GetEnvWaterfallCap(bool tight) => EffectiveEnvironmentDetail == EnvironmentDetailMode.Minimal ? 0 : (tight ? 0 : 4);

        // Effective Profile & Computed Fast-Path Gates
        public static DeviceProfileMode EffectiveProfile =>
            DeviceProfile == DeviceProfileMode.Auto ? AutoDetectedTier : DeviceProfile;

        public static bool EffectiveIsVanillaBackend => EffectiveProfile == DeviceProfileMode.VanillaBackend;
        public static bool EffectiveIsVanillaBossBoost => EffectiveProfile == DeviceProfileMode.VanillaBossBoost;

        /// <summary>
        /// True when the active profile keeps 100% vanilla visuals while still running all invisible
        /// backend, off-screen culling, empty-RT, and Luminance idle optimizations:
        /// - Always true in VanillaBackend.
        /// - True during non-boss gameplay in VanillaBossBoost (instantly flips false when any boss spawns).
        /// </summary>
        public static bool PreserveVanillaVisuals =>
            EffectiveIsVanillaBackend || (EffectiveIsVanillaBossBoost && !AnyBossAlive);

        public static bool EffectiveIsMaxFps =>
            EffectiveProfile == DeviceProfileMode.MaxFPS ||
            (EffectiveIsVanillaBossBoost && AnyBossAlive);

        public static bool EffectiveIsUltraLow =>
            EffectiveProfile == DeviceProfileMode.UltraLow ||
            EffectiveIsMaxFps;

        public static bool EffectiveIsFlagshipOrPC => EffectiveProfile == DeviceProfileMode.FlagshipOrPC;

        /// <summary>
        /// True on Mobile, UltraLow, MaxFPS, and VanillaBossBoost profiles (never on Flagship/PC high-end or VanillaBackend).
        /// Used for load-time hook eligibility so VanillaBossBoost has hooks ready the moment a boss spawns.
        /// </summary>
        public static bool IsBossStormProfileEligible => !EffectiveIsFlagshipOrPC && !EffectiveIsVanillaBackend;

        /// <summary>
        /// True when boss-storm / Fargo / mobile runtime guards are actively allowed right now.
        /// Automatically stays false during calm exploration in VanillaBossBoost as well as on Flagship/PC and VanillaBackend.
        /// </summary>
        public static bool IsBossStormRuntimeActive => IsBossStormProfileEligible && !PreserveVanillaVisuals;

        public static bool ShouldApplyBossAddLightGuard => CullOffscreenBossLighting && IsBossStormRuntimeActive;
        public static bool ShouldApplyBossSoundThrottle => ThrottleBossSoundSpam && IsBossStormRuntimeActive;
        public static bool ShouldUseMobileDustGuard =>
            IsBossStormProfileEligible &&
            (HideDust != HideDustMode.Off ||
             (UniversalWeaponFx != UniversalWeaponFxMode.Off && UniversalWeaponFx != UniversalWeaponFxMode.Auto));
        public static BackgroundParallaxMode EffectiveBackgroundParallax
        {
            get
            {
                if (BackgroundParallax != BackgroundParallaxMode.Auto)
                    return BackgroundParallax;

                if (PreserveVanillaVisuals || IsCalmFlagshipOrPC)
                    return BackgroundParallaxMode.Vanilla;

                if (EnvironmentDetail == EnvironmentDetailMode.Vanilla)
                    return BackgroundParallaxMode.Vanilla;

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.MaxFPS || eff == DeviceProfileMode.UltraLow || EffectiveEnvironmentDetail == EnvironmentDetailMode.Minimal)
                    return BackgroundParallaxMode.MinimalWithSun;

                if (eff == DeviceProfileMode.VanillaBossBoost)
                    return AdaptiveStressHeavy ? BackgroundParallaxMode.NoParallax : BackgroundParallaxMode.NoFarLayers;

                // Mobile (or stressed Flagship/PC): bias proactively on fill-rate-sensitive GPUs (Mali/PowerVR) or GLES/ANGLE
                int tier = GetEffectiveBucketTier(BucketParallax);
                if (tier >= 3 || (AnyBossAlive && (IsFillRateSensitiveGpu || IsHighDrawCallOverheadRenderer)))
                    return BackgroundParallaxMode.NoParallax;

                if (tier >= 1 || AnyBossAlive || EffectiveEnvironmentDetail == EnvironmentDetailMode.Reduced ||
                    IsFillRateSensitiveGpu || IsHighDrawCallOverheadRenderer)
                {
                    return BackgroundParallaxMode.NoFarLayers;
                }

                return BackgroundParallaxMode.Vanilla;
            }
        }

        public static bool ShouldSkipFarBackgroundParallax =>
            EffectiveBackgroundParallax != BackgroundParallaxMode.Vanilla;

        public static bool ShouldSkipAllSurfaceParallaxLayers =>
            EffectiveBackgroundParallax == BackgroundParallaxMode.NoParallax ||
            EffectiveBackgroundParallax == BackgroundParallaxMode.MinimalWithSun;

        public static bool ShouldSkipSunAndMoonAndBiomeSkies =>
            EffectiveBackgroundParallax == BackgroundParallaxMode.MinimalWithSun;

        public static EffectResolutionScaleMode EffectiveEffectResolutionScale
        {
            get
            {
                // Never double-downscale when tML Pocket Launcher's DRS, DecoupledWorldScale, or very low (<60%) render scale is active
                if (PreserveVanillaVisuals ||
                    IsDynamicResScaleEnabled ||
                    IsDecoupledWorldScaleEnabled ||
                    LauncherRenderResolutionPercent < 60)
                {
                    return EffectResolutionScaleMode.Full;
                }

                // Auto always stays Full (100% sharp native resolution) so the world is never unexpectedly blurred;
                // ThreeQuarter (75%) and Half (50%) are manual opt-in modes for GPU fill-rate relief.
                if (EffectResolutionScale == EffectResolutionScaleMode.ThreeQuarter)
                    return EffectResolutionScaleMode.ThreeQuarter;
                if (EffectResolutionScale == EffectResolutionScaleMode.Half)
                    return EffectResolutionScaleMode.Half;

                return EffectResolutionScaleMode.Full;
            }
        }

        public static bool UseHalfResModEffects =>
            EffectiveEffectResolutionScale == EffectResolutionScaleMode.Half ||
            EffectiveEffectResolutionScale == EffectResolutionScaleMode.ThreeQuarter;

        public static TrailAfterimageMode EffectiveProjectileAfterimages
        {
            get
            {
                if (ProjectileAfterimages != TrailAfterimageMode.Auto)
                    return ProjectileAfterimages;

                if (PreserveVanillaVisuals || IsCalmFlagshipOrPC)
                    return TrailAfterimageMode.Vanilla;

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.MaxFPS)
                    return AnyBossAlive || AdaptiveStressHeavy ? TrailAfterimageMode.Off : TrailAfterimageMode.Minimal;

                if (eff == DeviceProfileMode.UltraLow)
                    return AdaptiveStressHeavy ? TrailAfterimageMode.Off : TrailAfterimageMode.Minimal;

                if (eff == DeviceProfileMode.VanillaBossBoost)
                    return AdaptiveStressHeavy ? TrailAfterimageMode.Minimal : TrailAfterimageMode.Half;

                int tier = GetEffectiveBucketTier(BucketAfterimages);
                if (tier >= 4)
                    return TrailAfterimageMode.Off;
                if (tier >= 3)
                    return TrailAfterimageMode.Minimal;
                if (tier >= 1 || AnyBossAlive || IsFillRateSensitiveGpu || IsHighDrawCallOverheadRenderer)
                    return TrailAfterimageMode.Half;

                return TrailAfterimageMode.Vanilla;
            }
        }

        public static DebuffFxThrottleMode EffectiveNpcDebuffEffects
        {
            get
            {
                if (NpcDebuffEffects != DebuffFxThrottleMode.Auto)
                    return NpcDebuffEffects;

                if (PreserveVanillaVisuals || IsCalmFlagshipOrPC)
                    return DebuffFxThrottleMode.Vanilla;

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.MaxFPS || eff == DeviceProfileMode.UltraLow)
                    return DebuffFxThrottleMode.Minimal;

                if (eff == DeviceProfileMode.VanillaBossBoost)
                    return AdaptiveStressHeavy ? DebuffFxThrottleMode.Minimal : DebuffFxThrottleMode.Reduced;

                int tier = GetEffectiveBucketTier(BucketDebuffFx);
                if (tier >= 3 || (IsWeakCpu && (AnyBossAlive || tier >= 1)))
                    return DebuffFxThrottleMode.Minimal;
                if (tier >= 1 || AnyBossAlive || IsWeakCpu)
                    return DebuffFxThrottleMode.Reduced;

                return DebuffFxThrottleMode.Vanilla;
            }
        }

        public static LightingOverrideMode EffectiveLightingOverride
        {
            get
            {
                if (LightingOverride != LightingOverrideMode.Auto)
                    return LightingOverride;

                if (PreserveVanillaVisuals || IsCalmFlagshipOrPC)
                    return LightingOverrideMode.Unchanged;

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.FlagshipOrPC)
                    return AdaptiveStressHeavy && AnyBossAlive ? LightingOverrideMode.White : LightingOverrideMode.Unchanged;

                if (eff == DeviceProfileMode.VanillaBossBoost)
                    return AdaptiveStressHeavy ? LightingOverrideMode.BossRetro : LightingOverrideMode.BossWhite;

                if (eff == DeviceProfileMode.MaxFPS || eff == DeviceProfileMode.UltraLow)
                    return (AnyBossAlive && (AdaptiveStressHeavy || IsWeakCpu)) ? LightingOverrideMode.Retro : LightingOverrideMode.White;

                // Mobile: stay Unchanged while calm on mid/high CPU, step to White on weak CPUs, bosses, or FPS dips
                if (IsWeakCpu)
                    return (AnyBossAlive && AdaptiveStressHeavy) ? LightingOverrideMode.Retro : LightingOverrideMode.White;

                if (AnyBossAlive || AdaptiveStressActive)
                    return LightingOverrideMode.White;

                return LightingOverrideMode.Unchanged;
            }
        }

        public static LightingUpdateRateMode EffectiveLightingUpdateRate
        {
            get
            {
                if (LightingUpdateRate != LightingUpdateRateMode.Auto)
                    return LightingUpdateRate;

                if (PreserveVanillaVisuals || IsCalmFlagshipOrPC)
                    return LightingUpdateRateMode.Full;

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.FlagshipOrPC)
                    return AdaptiveStressHeavy ? LightingUpdateRateMode.Half : LightingUpdateRateMode.Full;

                if (eff == DeviceProfileMode.MaxFPS || eff == DeviceProfileMode.VanillaBossBoost)
                    return (AnyBossAlive || AdaptiveStressHeavy || IsWeakCpu) ? LightingUpdateRateMode.Third : LightingUpdateRateMode.Half;

                if (eff == DeviceProfileMode.UltraLow)
                    return (AnyBossAlive || AdaptiveStressHeavy) ? LightingUpdateRateMode.Third : LightingUpdateRateMode.Half;

                // Mobile: Full when calm on mid/high CPU; Half on weak CPU, bosses, or FPS dips; Third under heavy boss stress
                if (AnyBossAlive && AdaptiveStressHeavy)
                    return LightingUpdateRateMode.Third;

                if (IsWeakCpu || AnyBossAlive || AdaptiveStressActive)
                    return LightingUpdateRateMode.Half;

                return LightingUpdateRateMode.Full;
            }
        }

        public static GoreDetailMode EffectiveGoreDetail
        {
            get
            {
                if (GoreDetail != GoreDetailMode.Auto)
                    return GoreDetail;

                if (PreserveVanillaVisuals || IsCalmFlagshipOrPC)
                    return GoreDetailMode.Vanilla;

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.MaxFPS || eff == DeviceProfileMode.UltraLow || eff == DeviceProfileMode.VanillaBossBoost)
                    return (AnyBossAlive || AdaptiveStressHeavy) ? GoreDetailMode.Off : GoreDetailMode.Reduced;

                int tier = GetEffectiveBucketTier(BucketGore);
                if (tier >= 3)
                    return GoreDetailMode.Off;
                if (tier >= 1 || AnyBossAlive)
                    return GoreDetailMode.Reduced;

                return GoreDetailMode.Vanilla;
            }
        }

        public static BossSkyDetailMode EffectiveBossSkyMode =>
            PreserveVanillaVisuals ? BossSkyDetailMode.Full : BossSkyMode;

        public static bool ShouldApplyFrameSkipAntiSpiral => FrameSkipAntiSpiral;
        public static bool ShouldUseFargoDirectTrails => OptimizeFargoSouls && FargoDirectTrails && IsBossStormRuntimeActive;
        public static bool ShouldThrottleFargoCutTiles => OptimizeFargoSouls && IsBossStormRuntimeActive;

        internal static bool IsProfileBossStormEligible(DeviceProfileMode profile)
        {
            DeviceProfileMode effective = profile == DeviceProfileMode.Auto ? AutoDetectedTier : profile;
            return effective != DeviceProfileMode.FlagshipOrPC && effective != DeviceProfileMode.VanillaBackend;
        }

        public static string EffectiveProfileLabel => EffectiveProfile switch
        {
            DeviceProfileMode.MaxFPS => "MaxFPS",
            DeviceProfileMode.UltraLow => "Ultra-Low Mobile",
            DeviceProfileMode.FlagshipOrPC => "Flagship/PC",
            DeviceProfileMode.VanillaBackend => "Vanilla (Backend Only)",
            DeviceProfileMode.VanillaBossBoost => AnyBossAlive ? "Vanilla + Boss Boost [BOSS]" : "Vanilla + Boss Boost [Calm]",
            _ => "Mobile"
        };

        /// <summary>
        /// True on Flagship Android / Desktop PC during calm, high-FPS exploration.
        /// Bypasses aggressive exploration overdraw &amp; cleanup sweeps so PF + HighFPSSupport hits peak FPS,
        /// while re-engaging automatically during boss fights or low-FPS stress.
        /// Always false in Mobile, UltraLow, MaxFPS, VanillaBackend, and VanillaBossBoost profiles.
        /// </summary>
        public static bool IsCalmFlagshipOrPC => EffectiveIsFlagshipOrPC && !AnyBossAlive && !AdaptiveStressActive;

        private static ProjDensityCapMode MapAdaptiveLevelToCapMode(int level)
        {
            return level switch
            {
                0 => ProjDensityCapMode.Off,
                1 => ProjDensityCapMode.Light,
                2 => ProjDensityCapMode.Balanced,
                3 => ProjDensityCapMode.Strong,
                _ => ProjDensityCapMode.Minimal
            };
        }

        private static UniversalWeaponFxMode MapAdaptiveLevelToWeaponFxMode(int level)
        {
            return level switch
            {
                0 => UniversalWeaponFxMode.Off,
                1 => UniversalWeaponFxMode.Light,
                2 => UniversalWeaponFxMode.Balanced,
                3 => UniversalWeaponFxMode.Strong,
                _ => UniversalWeaponFxMode.Minimal
            };
        }

        /// <summary>
        /// Unified Profile + Adaptive FPS quality tier (0 = Full, 1 = Light, 2 = Balanced, 3 = Strong, 4 = Minimal).
        /// Every DeviceProfile defines its own healthy-FPS baseline AND its static fallback when Adaptive FPS is Off,
        /// while tier 4 (Minimal / lowest) ONLY engages when AdaptiveStressLevel == 4 (FPS around or below target)
        /// or when MaxFPS runs with Adaptive FPS turned Off:
        /// - VanillaBackend / FlagshipOrPC : 0 (high-end / vanilla stays crisp &amp; untouched)
        /// - VanillaBossBoost (Calm)       : 0 (100% vanilla)
        /// - Mobile (Balanced)             : Adaptive 0..4 -> 0, 1, 2, 3, 4 (static: 2)
        /// - UltraLow                      : Adaptive 0..4 -> 1, 2, 2, 3, 4 (static: 3)
        /// - MaxFPS &amp; VanillaBossBoost[B]  : Adaptive 0..4 -> 2, 2, 3, 3, 4 (static: 4)
        /// </summary>
        public static int EffectiveProfileQualityTier
        {
            get
            {
                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.VanillaBackend ||
                    eff == DeviceProfileMode.FlagshipOrPC ||
                    (eff == DeviceProfileMode.VanillaBossBoost && !AnyBossAlive))
                {
                    return 0;
                }

                int stress = Math.Clamp(AdaptiveStressLevel, 0, 4);
                if (!EnableAdaptiveStressMode)
                {
                    return eff switch
                    {
                        DeviceProfileMode.MaxFPS or DeviceProfileMode.VanillaBossBoost => 4,
                        DeviceProfileMode.UltraLow => 3,
                        _ => 2
                    };
                }

                return eff switch
                {
                    DeviceProfileMode.MaxFPS or DeviceProfileMode.VanillaBossBoost => stress switch
                    {
                        4 => 4,
                        2 or 3 => 3,
                        _ => 2
                    },
                    DeviceProfileMode.UltraLow => stress switch
                    {
                        4 => 4,
                        3 => 3,
                        1 or 2 => 2,
                        _ => 1
                    },
                    _ => stress
                };
            }
        }

        /// <summary>
        /// Returns the targeted quality tier (0..4) for a specific cosmetic bucket.
        /// When Targeted Throttling is enabled during FPS stress, only the slowest cosmetic bucket(s)
        /// step down extra tiers while cool/idle buckets keep higher visual fidelity.
        /// </summary>
        public static int GetEffectiveBucketTier(int bucket)
        {
            int baseTier = EffectiveProfileQualityTier;
            if (baseTier <= 0 || !EnableTargetedThrottling || !AdaptiveStressActive || (uint)bucket >= (uint)TargetedBucketDelta.Length)
                return baseTier;

            return Math.Clamp(baseTier + TargetedBucketDelta[bucket], 0, 4);
        }

        // Dedicated Particle Profile resolution connected directly to DeviceProfile + Targeted Quality Tier.
        public static ParticleProfileMode EffectiveParticleProfile
        {
            get
            {
                if (ParticleProfile != ParticleProfileMode.Auto)
                    return ParticleProfile;

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.VanillaBackend)
                    return ParticleProfileMode.Maximum;
                if (eff == DeviceProfileMode.FlagshipOrPC)
                    return ParticleProfileMode.High;
                if (eff == DeviceProfileMode.VanillaBossBoost && !AnyBossAlive)
                    return ParticleProfileMode.Maximum;

                int pTier = Math.Max(GetEffectiveBucketTier(BucketDust), GetEffectiveBucketTier(BucketModParticles));
                return pTier switch
                {
                    0 => ParticleProfileMode.High,
                    1 => ParticleProfileMode.Balanced,
                    2 => EffectiveIsMaxFps ? ParticleProfileMode.Low : ParticleProfileMode.Balanced,
                    3 => ParticleProfileMode.Low,
                    _ => ParticleProfileMode.Least
                };
            }
        }

        internal static OverhaulSwordFxMode EffectiveOverhaulSwordFx
        {
            get
            {
                if (UniversalWeaponFx != UniversalWeaponFxMode.Auto)
                {
                    return UniversalWeaponFx switch
                    {
                        UniversalWeaponFxMode.Off => OverhaulSwordFxMode.Vanilla,
                        UniversalWeaponFxMode.Light or UniversalWeaponFxMode.Balanced => OverhaulSwordFxMode.Reduced,
                        _ => OverhaulSwordFxMode.Minimal
                    };
                }

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.VanillaBackend)
                    return OverhaulSwordFxMode.Vanilla;
                if (eff == DeviceProfileMode.VanillaBossBoost && !AnyBossAlive)
                    return OverhaulSwordFxMode.Vanilla;
                if (eff == DeviceProfileMode.FlagshipOrPC)
                    return AdaptiveStressLevel >= 3 ? OverhaulSwordFxMode.Reduced : OverhaulSwordFxMode.Vanilla;

                return GetEffectiveBucketTier(BucketAfterimages) switch
                {
                    0 => OverhaulSwordFxMode.Vanilla,
                    1 or 2 => OverhaulSwordFxMode.Reduced,
                    _ => OverhaulSwordFxMode.Minimal
                };
            }
        }

        /// <summary>
        /// Friendly weapon projectile density cap (separate from BossProjectileFxCap), connected directly
        /// to DeviceProfile + Adaptive FPS. Always Off in Auto on Flagship/PC (high-end) and Vanilla Backend.
        /// </summary>
        public static ProjDensityCapMode EffectiveWeaponProjectileFxCap
        {
            get
            {
                if (WeaponProjectileFxCap != ProjDensityCapMode.Auto)
                    return WeaponProjectileFxCap;

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.VanillaBackend ||
                    eff == DeviceProfileMode.FlagshipOrPC ||
                    (eff == DeviceProfileMode.VanillaBossBoost && !AnyBossAlive))
                {
                    return ProjDensityCapMode.Off;
                }

                return MapAdaptiveLevelToCapMode(GetEffectiveBucketTier(BucketAfterimages));
            }
        }

        /// <summary>
        /// Distant non-beam hostile boss projectile clutter cap (separate from WeaponProjectileFxCap).
        /// Always Off in Auto so on-screen boss projectiles are NEVER made invisible (off-screen boss
        /// projectiles are culled strictly outside the viewport instead). Manual overrides (Light..Minimal) still work.
        /// </summary>
        public static ProjDensityCapMode EffectiveBossProjectileFxCap
        {
            get
            {
                if (BossProjectileFxCap != ProjDensityCapMode.Auto)
                    return BossProjectileFxCap;

                return ProjDensityCapMode.Off;
            }
        }

        /// <summary>
        /// Universal weapon-swing &amp; single-weapon animation FX reducer (6 options: Auto/Off/Light/Balanced/Strong/Minimal),
        /// connected directly to DeviceProfile + Adaptive FPS. Always Off in Auto on Flagship/PC &amp; Vanilla Backend.
        /// </summary>
        public static UniversalWeaponFxMode EffectiveUniversalWeaponFx
        {
            get
            {
                if (UniversalWeaponFx != UniversalWeaponFxMode.Auto)
                    return UniversalWeaponFx;

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.VanillaBackend ||
                    eff == DeviceProfileMode.FlagshipOrPC ||
                    (eff == DeviceProfileMode.VanillaBossBoost && !AnyBossAlive))
                {
                    return UniversalWeaponFxMode.Off;
                }

                return MapAdaptiveLevelToWeaponFxMode(GetEffectiveBucketTier(BucketAfterimages));
            }
        }

        public static bool IsMaximumParticles => EffectiveParticleProfile == ParticleProfileMode.Maximum;
        public static bool IsCustomParticles => EffectiveParticleProfile == ParticleProfileMode.Custom;
        public static bool ShouldBypassParticlesForCalmPC =>
            (IsCalmFlagshipOrPC || PreserveVanillaVisuals) && ParticleProfile == ParticleProfileMode.Auto;

        public static DustLightingMode EffectiveDustLightingMode
        {
            get
            {
                if (DustLightingMode != DustLightingMode.Auto)
                    return DustLightingMode;

                DeviceProfileMode eff = EffectiveProfile;
                if (eff == DeviceProfileMode.VanillaBackend || eff == DeviceProfileMode.FlagshipOrPC)
                    return DustLightingMode.Vanilla;
                if (eff == DeviceProfileMode.VanillaBossBoost)
                    return DustLightingMode.DisableInBoss;
                if (eff == DeviceProfileMode.UltraLow || eff == DeviceProfileMode.MaxFPS)
                    return DustLightingMode.DisableAlways;

                // Mobile (Balanced): DisableInBoss at healthy/medium FPS; DisableAlways under Strong/Minimal Dust pressure
                return GetEffectiveBucketTier(BucketDust) >= 3
                    ? DustLightingMode.DisableAlways
                    : DustLightingMode.DisableInBoss;
            }
        }

        public static bool ShouldStripDustLight => EffectiveDustLightingMode switch
        {
            DustLightingMode.DisableAlways => !PreserveVanillaVisuals,
            DustLightingMode.DisableInBoss => AnyBossAlive && !PreserveVanillaVisuals,
            _ => false
        };

        public static int GetEffectiveBossRtCadence()
        {
            return BossRenderTargetCadence switch
            {
                BossRtCadenceMode.Off => 1,
                BossRtCadenceMode.Every2Frames => 2,
                BossRtCadenceMode.Every3Frames => 3,
                _ => (IsCalmFlagshipOrPC || PreserveVanillaVisuals)
                    ? 1
                    : (EffectiveIsUltraLow ? 3 : 2)
            };
        }

        public static bool IsAutoParticleProfile => ParticleProfile == ParticleProfileMode.Auto;

        private static int ApplyStressTighten(int value, int floor)
        {
            // When the user manually selects any non-Auto ParticleProfile, lock it strictly without auto-throttling.
            // In Auto + Adaptive FPS, EffectiveParticleProfile already steps High -> Balanced -> Low -> Least smoothly;
            // apply only a subtle extra trim at Level 2/4 so caps never double-collapse.
            if (!IsAutoParticleProfile || IsCustomParticles || AdaptiveStressLevel < 2 || value <= floor)
                return value;

            return Math.Max(floor, AdaptiveStressLevel >= 4 ? (value * 3) / 4 : (value * 7) / 8);
        }

        public static int GetEffectiveNormalDustCap()
        {
            bool boss = AnyBossAlive;
            int cap = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Maximum => Main.maxDust,
                ParticleProfileMode.Least => boss ? 16 : 32,
                ParticleProfileMode.Low => boss ? 28 : 72,
                ParticleProfileMode.Balanced => boss ? 80 : 260,
                ParticleProfileMode.High => boss ? 250 : 600,
                _ => boss ? (MaxActiveDust <= 0 ? 0 : Math.Min(MaxActiveDust, Math.Max(16, MaxActiveDust / 3))) : MaxActiveDust
            };

            if (IsMaximumParticles)
                return cap;

            int floor = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Least => 12,
                ParticleProfileMode.Low => 16,
                _ => 24
            };
            return ApplyStressTighten(cap, floor);
        }

        public static int GetEffectiveHideDustWhitelistCap()
        {
            int wlCap = EffectiveIsUltraLow ? 32 : 64;
            if (ShouldBypassParticlesForCalmPC || IsMaximumParticles)
                return wlCap;

            int normalCap = GetEffectiveNormalDustCap();
            return Math.Min(wlCap, Math.Max(0, normalCap));
        }

        public static int GetEffectiveDustCap()
        {
            if (ShouldHideAllDust)
                return GetEffectiveHideDustWhitelistCap();

            return GetEffectiveNormalDustCap();
        }

        public static int GetEffectiveDustSpawnPercent()
        {
            bool boss = AnyBossAlive;
            int pct = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Maximum => 100,
                ParticleProfileMode.Least => boss ? 10 : 20,
                ParticleProfileMode.Low => boss ? 20 : 35,
                ParticleProfileMode.Balanced => boss ? 40 : 65,
                ParticleProfileMode.High => boss ? 70 : 85,
                _ => MaxActiveDust <= 0 ? 0
                    : MaxActiveDust >= 500 ? (boss ? 85 : 100)
                    : MaxActiveDust >= 260 ? (boss ? 55 : 80)
                    : MaxActiveDust >= 120 ? (boss ? 35 : 55)
                    : MaxActiveDust >= 40 ? (boss ? 20 : 35)
                    : (boss ? 10 : 20)
            };

            if (!IsAutoParticleProfile || IsMaximumParticles || IsCustomParticles)
                return pct;

            if (AdaptiveStressLevel >= 4)
                pct = (pct * 3) / 4;

            return pct;
        }

        public static int GetEffectiveVanillaParticleCap()
        {
            bool boss = AnyBossAlive;
            int cap = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Maximum => int.MaxValue,
                ParticleProfileMode.Least => boss ? 4 : 8,
                ParticleProfileMode.Low => boss ? 8 : 20,
                ParticleProfileMode.Balanced => boss ? 24 : 60,
                ParticleProfileMode.High => boss ? 80 : 150,
                _ => boss ? (MaxVanillaParticles <= 0 ? 0 : Math.Min(MaxVanillaParticles, Math.Max(4, (MaxVanillaParticles * 2) / 5))) : MaxVanillaParticles
            };

            if (IsMaximumParticles)
                return cap;

            int floor = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Least => 4,
                ParticleProfileMode.Low => 6,
                _ => 8
            };
            return ApplyStressTighten(cap, floor);
        }

        public static int GetEffectiveCalamityParticleCap()
        {
            bool boss = AnyBossAlive;
            int cap = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Maximum => int.MaxValue,
                ParticleProfileMode.Least => boss ? 10 : 20,
                ParticleProfileMode.Low => boss ? 16 : 40,
                ParticleProfileMode.Balanced => boss ? 40 : 100,
                ParticleProfileMode.High => boss ? 120 : 250,
                _ => boss ? Math.Max(10, (MaxCalamityParticles * 2) / 5) : MaxCalamityParticles
            };

            if (IsMaximumParticles)
                return cap;

            int floor = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Least => 8,
                ParticleProfileMode.Low => 10,
                _ => 12
            };
            return ApplyStressTighten(cap, floor);
        }

        public static int GetEffectiveCalamityMetaballCap()
        {
            bool boss = AnyBossAlive;
            int cap = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Maximum => int.MaxValue,
                ParticleProfileMode.Least => boss ? 16 : 32,
                ParticleProfileMode.Low => boss ? 24 : 48,
                ParticleProfileMode.Balanced => boss ? 72 : 160,
                ParticleProfileMode.High => boss ? 160 : 320,
                _ => boss ? Math.Max(10, MaxCalamityParticles) : Math.Max(20, MaxCalamityParticles * 2)
            };

            if (IsMaximumParticles)
                return cap;

            int floor = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Least => 12,
                ParticleProfileMode.Low => 16,
                _ => 20
            };
            return ApplyStressTighten(cap, floor);
        }

        public static int GetEffectiveLuminanceParticleCap()
        {
            bool boss = AnyBossAlive;
            int cap = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Maximum => int.MaxValue,
                ParticleProfileMode.Least => boss ? 24 : 36,
                ParticleProfileMode.Low => boss ? 32 : 52,
                ParticleProfileMode.Balanced => boss ? 140 : 160,
                ParticleProfileMode.High => boss ? 260 : 320,
                _ => boss ? Math.Max(20, (MaxLuminanceParticles * 7) / 8) : MaxLuminanceParticles
            };

            if (IsMaximumParticles)
                return cap;

            int floor = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Least => 16,
                ParticleProfileMode.Low => 24,
                ParticleProfileMode.Balanced => 36,
                _ => 45
            };
            return ApplyStressTighten(cap, floor);
        }

        public static int GetEffectiveFargoParticleLimit()
        {
            bool boss = AnyBossAlive;
            int cap = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Maximum => int.MaxValue,
                ParticleProfileMode.Least => boss ? 60 : 100,
                ParticleProfileMode.Low => boss ? 100 : 180,
                ParticleProfileMode.Balanced => boss ? 200 : 350,
                ParticleProfileMode.High => boss ? 500 : 800,
                _ => boss ? Math.Max(40, MaxCalamityParticles) : Math.Max(60, MaxCalamityParticles * 2)
            };

            if (IsMaximumParticles)
                return cap;

            int floor = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Least => 40,
                ParticleProfileMode.Low => 60,
                ParticleProfileMode.Balanced => 120,
                _ => 180
            };
            return ApplyStressTighten(cap, floor);
        }

        public static int GetEffectiveLuminanceMetaballCap()
        {
            bool boss = AnyBossAlive;
            int cap = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Maximum => int.MaxValue,
                ParticleProfileMode.Least => boss ? 16 : 30,
                ParticleProfileMode.Low => boss ? 24 : 48,
                ParticleProfileMode.Balanced => boss ? 80 : 180,
                ParticleProfileMode.High => boss ? 180 : 350,
                _ => boss ? Math.Max(10, MaxLuminanceParticles / 2) : Math.Max(20, MaxLuminanceParticles)
            };

            if (IsMaximumParticles)
                return cap;

            int floor = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Least => 12,
                ParticleProfileMode.Low => 16,
                _ => 20
            };
            return ApplyStressTighten(cap, floor);
        }

        public static int GetEffectiveInnoVaultPrtCap()
        {
            bool boss = AnyBossAlive;
            int cap = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Maximum => int.MaxValue,
                ParticleProfileMode.Least => boss ? 12 : 24,
                ParticleProfileMode.Low => boss ? 24 : 48,
                ParticleProfileMode.Balanced => boss ? 90 : 150,
                ParticleProfileMode.High => boss ? 220 : 340,
                _ => boss ? Math.Max(12, (MaxLuminanceParticles * 2) / 3) : Math.Max(20, MaxLuminanceParticles)
            };

            if (IsMaximumParticles)
                return cap;

            int floor = EffectiveParticleProfile switch
            {
                ParticleProfileMode.Least => 10,
                ParticleProfileMode.Low => 16,
                ParticleProfileMode.Balanced => 32,
                _ => 40
            };
            return ApplyStressTighten(cap, floor);
        }

        public static bool ShouldHideAllDust => HideDust == HideDustMode.Always || (HideDust == HideDustMode.BossOnly && AnyBossAlive);
        public static bool ShouldYieldToPF => HasPerformanceFixes && AutoYieldToOtherOptimizers;
        public static bool ShouldYieldExternalCleanup => HasExternalCleanupMod && AutoYieldToOtherOptimizers;
        public static bool ShouldCooperateWithMobilePerf => HasMobilePerfSuite && CooperateWithMobilePerfSuite;
        public static bool ShouldYieldMobilePerfHotLoop => ShouldCooperateWithMobilePerf && MobilePerfHotLoopPooling;
        public static bool ShouldYieldMobilePerfDust =>
            ShouldCooperateWithMobilePerf &&
            (MobilePerfOffscreenDust || (MobilePerfDustBudget > 0 && MobilePerfDustBudget < 6000) || MobilePerfThermalStepDown);
        public static bool ShouldYieldMobilePerfGore => ShouldCooperateWithMobilePerf && MobilePerfOffscreenGore;
        public static bool ShouldYieldMobilePerfVisuals => ShouldCooperateWithMobilePerf && MobilePerfOffscreenVisuals;
        public static bool ShouldYieldMobilePerfItemDraw => ShouldCooperateWithMobilePerf;
        public static bool ShouldYieldDustHooks => ShouldYieldExternalCleanup || ShouldYieldMobilePerfDust;
        public static bool ShouldYieldMobilePerfUi => ShouldCooperateWithMobilePerf && MobilePerfInterfaceListPerTick;
        public static bool ShouldYieldUiHooks =>
            (AutoYieldToOtherOptimizers && (HasPerformanceFixes || HasHighFpsSupport)) ||
            ShouldYieldMobilePerfUi;
        public static bool ShouldYieldMobilePerfText =>
            ShouldCooperateWithMobilePerf && (MobilePerfHotLoopPooling || MobilePerfTileBatching);
        public static bool ShouldYieldTextHooks => (AutoYieldToOtherOptimizers && HasPerformanceFixes) || ShouldYieldMobilePerfText;
        public static bool ShouldYieldBackgroundDisable => AutoYieldToOtherOptimizers && HasHighFpsSupport && IsHighFpsMotionSmoothingActive();
        public static bool ShouldYieldPocketCalamityMetaballs => CooperateWithMobilePerfSuite && HasPocketCalamityBossPatch;
        public static bool ShouldYieldMobilePerfModPack => ShouldCooperateWithMobilePerf && MobilePerfModPackFixes;
        public static bool ShouldYieldMobilePerfLuminance => ShouldYieldMobilePerfHotLoop;
        public static bool ShouldYieldMobilePerfLuminancePixelation => ShouldYieldMobilePerfHotLoop || ShouldYieldMobilePerfModPack;
        public static bool ShouldYieldMobilePerfCalamityMetaballRt => ShouldYieldMobilePerfHotLoop || ShouldYieldMobilePerfModPack;
        public static bool ShouldYieldMobilePerfCalamityForeground => ShouldYieldMobilePerfModPack;
        public static bool ShouldYieldMobilePerfInnoVaultTileFlush => ShouldYieldMobilePerfModPack;
        public static bool ShouldYieldMobilePerfOtherPlayerProjVisuals => ShouldCooperateWithMobilePerf && MobilePerfHideOtherPlayersAttacks;
        public static bool ShouldYieldMobilePerfLightingCadence =>
            ShouldCooperateWithMobilePerf &&
            !HasHighFpsSupport &&
            (MobilePerfLightingBudget > 1 || MobilePerfThermalLightingStep || MobilePerfBlurLightInBackground);

        // Load-time MobilePerfSuite abort visibility (evaluated once during PostSetupContent; zero per-tick cost)
        private static readonly List<string> _abortedMobilePerfFeatures = new(16);
        private static string[] _abortedMobilePerfFeaturesCache = Array.Empty<string>();
        public static bool IsMobilePerfAbortActive => ShouldCooperateWithMobilePerf;
        public static bool IsMobilePerfOverrideEnabled => !YieldToMobilePerfSuite;
        public static string[] AbortedMobilePerfFeatures => _abortedMobilePerfFeaturesCache;

        public static void RecordMobilePerfAbort(string featureName)
        {
            if (string.IsNullOrEmpty(featureName) || _abortedMobilePerfFeatures.Contains(featureName))
                return;

            _abortedMobilePerfFeatures.Add(featureName);
            _abortedMobilePerfFeaturesCache = _abortedMobilePerfFeatures.ToArray();
        }

        // Precomputed screen bounds & flat hot-path flags (avoid repeated property chains per drawn entity)
        public static float DustMinX, DustMaxX, DustMinY, DustMaxY;
        public static float NpcMinX, NpcMaxX, NpcMinY, NpcMaxY;
        public static float ItemMinX, ItemMaxX, ItemMinY, ItemMaxY;
        public static float ProjMinX, ProjMaxX, ProjMinY, ProjMaxY;
        public static float HostileProjMinX, HostileProjMaxX, HostileProjMinY, HostileProjMaxY;
        public static int LightMinTileX, LightMaxTileX, LightMinTileY, LightMaxTileY;

        public static bool ActiveNpcCull;
        public static bool ActiveWormSegmentCull;
        public static bool ActiveItemCull;
        public static bool ActiveFriendlyProjCull;
        public static bool ActiveHostileProjCull;
        public static int ActiveFriendlyProjDensityCap;
        public static int ActiveTotalFriendlyProjBudget;
        public static int ActiveFriendlyProjMinPerType;
        public static int ActiveHostileProjDensityCap;
        public static int ActiveWeaponTrailKeepLen;

        private static bool _boundsValid;
        private static float _lastBoundScreenX;
        private static float _lastBoundScreenY;
        private static int _lastBoundScreenW;
        private static int _lastBoundScreenH;
        private static float _lastBoundZoomX;
        private static float _lastBoundZoomY;
        private static int _lastBoundPadKey;

        private static readonly string[] AndroidFlagshipTokens =
        {
            // Qualcomm Flagship GPUs (works across OpenGL, ANGLE, Vulkan, Turnip, DXVK)
            "Adreno 840", "Adreno (TM) 840", "Adreno840",
            "Adreno 830", "Adreno (TM) 830", "Adreno830",
            "Adreno 825", "Adreno (TM) 825", "Adreno825",
            "Adreno 750", "Adreno (TM) 750", "Adreno750",
            "Adreno 740", "Adreno (TM) 740", "Adreno740",
            "Adreno 735", "Adreno (TM) 735", "Adreno735",
            "Adreno 730", "Adreno (TM) 730", "Adreno730",
            // ARM / MediaTek / Samsung Flagship GPUs
            "Immortalis",
            "Mali-G925", "Mali-G720", "Mali-G715",
            "Xclipse 950", "Xclipse 940", "Xclipse 920",
            // Flagship SoC codes (renderer-independent)
            "SM8750", "SM8650", "SM8635", "SM8550", "SM8475", "SM8450",
            "MT6991", "MT6989", "MT6985", "MT6983",
            "Exynos 2500", "Exynos 2400", "Exynos 2200"
        };

        // Entry-level / budget mobile GPUs & SoCs weaker than mid-range Mali-G68 MC4 / Adreno 810
        private static readonly string[] AndroidUltraLowTokens =
        {
            "Mali-G52", "Mali-G57", "Mali-G51", "Mali-G31",
            "Mali-G71", "Mali-G72", "Mali-T8", "Mali-T7",
            "Adreno 610", "Adreno (TM) 610", "Adreno610",
            "Adreno 612", "Adreno (TM) 612", "Adreno612",
            "Adreno 613", "Adreno (TM) 613", "Adreno613",
            "Adreno 615", "Adreno (TM) 615", "Adreno615",
            "Adreno 616", "Adreno (TM) 616", "Adreno616",
            "Adreno 618", "Adreno (TM) 618", "Adreno618",
            "Adreno 619", "Adreno (TM) 619", "Adreno619",
            "Adreno 620", "Adreno (TM) 620", "Adreno620",
            "Adreno 50", "Adreno (TM) 50",
            "Adreno 51", "Adreno (TM) 51",
            "Adreno 53", "Adreno (TM) 53",
            "Adreno 54", "Adreno (TM) 54",
            "PowerVR", "IMG B",
            "Unisoc", "UMS9230", "UMS512", "SC9863", "Tiger T6",
            "MT6761", "MT6762", "MT6765", "MT6768", "MT6769", "MT6781", "MT6785", "MT6789",
            "MT6833", "MT6835", "MT6853", "Helio G", "Helio P", "Helio A",
            "kirin810", "kirin710", "kirin659", "kirin970", "hi6250",
            "Exynos 850", "Exynos 9611", "Exynos 1280", "Exynos 1330", "s5e3830", "s5e8825",
            "SM6375", "SM6225", "SM6115", "SM4450", "SM4375", "SM4350", "SM4250", "SDM4", "SDM6"
        };

        // Mid-range / upper-mid mobile GPUs & SoCs (maps to Mobile tier with accurate hardware label)
        private static readonly (string Token, string Label)[] AndroidMidMobileTokens =
        {
            ("Adreno810", "Adreno 810"),
            ("Adreno 810", "Adreno 810"),
            ("Adreno (TM) 810", "Adreno 810"),
            ("SM6650", "SM6650 / Adreno 810"),
            ("Adreno725", "Adreno 725"),
            ("Adreno 725", "Adreno 725"),
            ("Adreno720", "Adreno 720"),
            ("Adreno 720", "Adreno 720"),
            ("Adreno710", "Adreno 710"),
            ("Adreno 710", "Adreno 710"),
            ("Adreno644", "Adreno 644"),
            ("Adreno 644", "Adreno 644"),
            ("Adreno642", "Adreno 642"),
            ("Adreno 642", "Adreno 642"),
            ("Mali-G615", "Mali-G615"),
            ("Mali-G610", "Mali-G610"),
            ("Mali-G68", "Mali-G68"),
            ("Xclipse 530", "Xclipse 530")
        };

        // Incompatible optimizer mods whose hooks clash with UltraOptimizer / mobile frame pacing
        private static readonly (string InternalName, string DisplayLabel)[] IncompatibleOptimizerCatalog =
        {
            ("UltraOptimizerPreview", "UltraOptimizer (Preview)"),
            ("Nitrate", "Nitrate"),
            ("NotQuiteNitrate", "NotQuiteNitrate"),
            ("NQNitrate", "NotQuiteNitrate"),
            ("Overperformance", "Overperformance"),
            ("CalamityPerformance", "CalamityPerformance"),
            ("OptimizerMod", "OptimizerMod"),
            ("TerrariaOptimizer", "TerrariaOptimizer"),
            ("tOptimization", "tOptimization"),
            ("FPSBooster", "FPSBooster"),
            ("FpsBoost", "FpsBoost")
        };

        public static void DetectLoadedMods()
        {
            HasPerformanceFixes = ModLoader.HasMod("PerformanceFixes");
            HasHighFpsSupport = ModLoader.HasMod("HighFPSSupport");
            bool hasLagRemover = ModLoader.HasMod("LagRemover");
            bool hasClientsideLag = ModLoader.HasMod("ClientsideLagPrevention");
            HasExternalCleanupMod = hasLagRemover || hasClientsideLag;
            HasProjectilesBeGone = ModLoader.HasMod("ProjectilesBeGone");

            var conflicts = new List<string>(4);
            for (int i = 0; i < IncompatibleOptimizerCatalog.Length; i++)
            {
                var entry = IncompatibleOptimizerCatalog[i];
                if (ModLoader.HasMod(entry.InternalName) && !conflicts.Contains(entry.DisplayLabel))
                    conflicts.Add(entry.DisplayLabel);
            }
            DetectedIncompatibleMods = conflicts.Count > 0 ? conflicts.ToArray() : Array.Empty<string>();

            var redundant = new List<string>(3);
            if (hasLagRemover) redundant.Add("LagRemover");
            if (hasClientsideLag) redundant.Add("ClientsideLagPrevention");
            if (HasProjectilesBeGone) redundant.Add("ProjectilesBeGone");
            DetectedRedundantMods = redundant.Count > 0 ? redundant.ToArray() : Array.Empty<string>();

            if (!PlatformDetected)
                DetectPlatformAndHardware();
        }

        public static void DetectPlatformAndHardware()
        {
            if (PlatformDetected)
                return;

            bool isAndroid = OperatingSystem.IsAndroid();
            bool isIOS = OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst();
            bool hasMobileLauncherAsm = false;
            Assembly mobilePatchesAsm = null;

            try
            {
                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < loaded.Length; i++)
                {
                    string asmName = loaded[i].GetName().Name;
                    if (string.IsNullOrEmpty(asmName))
                        continue;

                    if (asmName.StartsWith("MobileLauncher", StringComparison.OrdinalIgnoreCase))
                        hasMobileLauncherAsm = true;

                    if (string.Equals(asmName, "MobileLauncher.Patches", StringComparison.OrdinalIgnoreCase))
                        mobilePatchesAsm = loaded[i];
                }
            }
            catch { }

            try
            {
                string baseDir = AppContext.BaseDirectory ?? string.Empty;
                if (!isIOS &&
                    (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TML_IOS")) ||
                     baseDir.Contains("/var/mobile/", StringComparison.OrdinalIgnoreCase) ||
                     baseDir.Contains("/Containers/Data/Application/", StringComparison.OrdinalIgnoreCase)))
                {
                    isIOS = true;
                }

                if (!hasMobileLauncherAsm &&
                    (baseDir.Contains("tmlpocket", StringComparison.OrdinalIgnoreCase) ||
                     baseDir.Contains("/data/user/", StringComparison.OrdinalIgnoreCase)))
                {
                    hasMobileLauncherAsm = true;
                }
            }
            catch { }

            RuntimeMajorVersion = Environment.Version.Major;
            IsAndroid = isAndroid;
            IsIOS = isIOS;
            IsMobileLauncher = isAndroid || isIOS || hasMobileLauncherAsm;
            try
            {
                string mobilePatchesEnv = Environment.GetEnvironmentVariable("TML_MOBILE_PATCHES") ?? string.Empty;
                string capEnv = Environment.GetEnvironmentVariable("TML_GAME_FRAME_RATE_CAP");
                int resolvedCap = 60;
                if (IsMobileLauncher)
                {
                    if (!string.IsNullOrWhiteSpace(capEnv) &&
                        int.TryParse(capEnv.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCap))
                    {
                        resolvedCap = parsedCap <= 0 ? 0 : Math.Clamp(parsedCap, 30, 240);
                    }
                    else if (mobilePatchesEnv.Contains("mobile-framerate", StringComparison.OrdinalIgnoreCase))
                    {
                        resolvedCap = 120;
                    }
                }
                LauncherFrameRateCap = resolvedCap;
                IsLauncherUncapped = IsMobileLauncher && (resolvedCap == 0 || resolvedCap > 60);

                IsDynamicResScaleEnabled = IsMobileLauncher &&
                    string.Equals(Environment.GetEnvironmentVariable("TML_DYNAMIC_RES_SCALE"), "1", StringComparison.Ordinal);
                IsDecoupledWorldScaleEnabled = IsMobileLauncher &&
                    string.Equals(Environment.GetEnvironmentVariable("TML_DECOUPLED_WORLD_SCALE"), "1", StringComparison.Ordinal);
                string renderResEnv = Environment.GetEnvironmentVariable("TML_RENDER_RESOLUTION_PERCENT");
                LauncherRenderResolutionPercent = IsMobileLauncher &&
                    !string.IsNullOrWhiteSpace(renderResEnv) &&
                    int.TryParse(renderResEnv.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedResPct)
                    ? Math.Clamp(parsedResPct, 25, 100)
                    : 100;

                bool? liveSuiteActive = TryReadLiveMobilePerfActive(mobilePatchesAsm);
                if (liveSuiteActive.HasValue)
                {
                    HasMobilePerfSuite = liveSuiteActive.Value;
                }
                else
                {
                    string mobilePatches = Environment.GetEnvironmentVariable("TML_MOBILE_PATCHES") ?? string.Empty;
                    string perfSuiteEnv = Environment.GetEnvironmentVariable("TML_PERF_SUITE") ?? string.Empty;
                    bool perfSuiteTruthy = string.Equals(perfSuiteEnv, "1", StringComparison.Ordinal) ||
                        string.Equals(perfSuiteEnv, "true", StringComparison.OrdinalIgnoreCase);
                    HasMobilePerfSuite = IsMobileLauncher &&
                        (mobilePatches.Contains("mobile-perf", StringComparison.OrdinalIgnoreCase) || perfSuiteTruthy);
                }

                HasPocketCalamityBossPatch = false;
                HasPocketWrathBossPatch = false;
                HasPocketFargoBossPatch = false;

                // TML_EXTERNAL_PATCH_PLAN points to launch-plan.json containing ONLY enabled code/BossEffects patches
                try
                {
                    string patchPlanPath = Environment.GetEnvironmentVariable("TML_EXTERNAL_PATCH_PLAN") ?? string.Empty;
                    if (IsMobileLauncher && !string.IsNullOrWhiteSpace(patchPlanPath) && File.Exists(patchPlanPath))
                    {
                        string planJson = File.ReadAllText(patchPlanPath);
                        HasPocketCalamityBossPatch = planJson.Contains("pocket.bosseffects.calamity", StringComparison.OrdinalIgnoreCase);
                        HasPocketWrathBossPatch = planJson.Contains("pocket.bosseffects.wrath", StringComparison.OrdinalIgnoreCase);
                        HasPocketFargoBossPatch = planJson.Contains("pocket.bosseffects.fargo", StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch
                {
                    HasPocketCalamityBossPatch = false;
                    HasPocketWrathBossPatch = false;
                    HasPocketFargoBossPatch = false;
                }
            }
            catch
            {
                IsLauncherUncapped = false;
                IsDynamicResScaleEnabled = false;
                IsDecoupledWorldScaleEnabled = false;
                HasMobilePerfSuite = false;
                HasPocketCalamityBossPatch = false;
                HasPocketWrathBossPatch = false;
                HasPocketFargoBossPatch = false;
            }

            if (HasMobilePerfSuite)
                TryLoadMobilePerfConfig(mobilePatchesAsm);

            if (!IsMobileLauncher)
            {
                AutoDetectedTier = DeviceProfileMode.FlagshipOrPC;
                DetectedHardwareSummary = "Desktop PC";
                DetectedGpuFamily = GpuFamilyKind.DesktopGpu;
                DetectedCpuTier = Environment.ProcessorCount <= 4 ? CpuTierKind.Mid : CpuTierKind.High;
                DetectedRendererBackend = DetectRendererBackend(string.Empty, isMobile: false, isIos: false);
                IsFillRateSensitiveGpu = false;
                IsHighDrawCallOverheadRenderer = false;
                IsWeakCpu = Environment.ProcessorCount <= 2;
                PlatformDetected = true;
                return;
            }

            if (IsIOS)
            {
                long availBytes = 0L;
                try { availBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; } catch { }
                double gib = availBytes / (1024.0 * 1024.0 * 1024.0);

                DetectedGpuFamily = GpuFamilyKind.Apple;
                DetectedRendererBackend = RendererBackendKind.Metal;
                IsHighDrawCallOverheadRenderer = false;

                if (availBytes > 0 && gib < 3.2)
                {
                    AutoDetectedTier = DeviceProfileMode.UltraLow;
                    DetectedCpuTier = CpuTierKind.Low;
                    IsFillRateSensitiveGpu = true;
                    IsWeakCpu = true;
                    DetectedHardwareSummary = $"iOS Low-RAM ({gib:0.0} GiB)";
                }
                else if (availBytes > 0 && gib >= 7.5)
                {
                    AutoDetectedTier = DeviceProfileMode.FlagshipOrPC;
                    DetectedCpuTier = CpuTierKind.High;
                    IsFillRateSensitiveGpu = false;
                    IsWeakCpu = false;
                    DetectedHardwareSummary = $"iOS Flagship Metal ({gib:0.0} GiB)";
                }
                else
                {
                    // Covers 4-6 GB iPhones (including A15) safely against iOS Jetsam OOM limits
                    AutoDetectedTier = DeviceProfileMode.Mobile;
                    DetectedCpuTier = CpuTierKind.Mid;
                    IsFillRateSensitiveGpu = false;
                    IsWeakCpu = false;
                    DetectedHardwareSummary = availBytes > 0 ? $"iOS Metal ({gib:0.0} GiB)" : "iOS Metal";
                }

                PlatformDetected = true;
                return;
            }

            // Collect renderer-agnostic hardware clues on Android (OpenGL, ANGLE, Vulkan, Turnip, DXVK, GL4ES)
            long realPhysicalBytes = TryReadProcMemInfoTotalBytes();
            string hwCorpus = CollectAndroidHardwareCorpus();

            DeviceProfileMode detectedTier = DeviceProfileMode.Mobile;
            string reason = realPhysicalBytes > 0
                ? $"Android Mobile ({realPhysicalBytes / (1024.0 * 1024.0 * 1024.0):0.0} GiB)"
                : "Android Mobile";

            bool matched = false;

            if (!string.IsNullOrEmpty(hwCorpus))
            {
                for (int i = 0; i < AndroidFlagshipTokens.Length; i++)
                {
                    if (hwCorpus.Contains(AndroidFlagshipTokens[i], StringComparison.OrdinalIgnoreCase))
                    {
                        detectedTier = DeviceProfileMode.FlagshipOrPC;
                        reason = $"Android Flagship ({AndroidFlagshipTokens[i]})";
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    for (int i = 0; i < AndroidUltraLowTokens.Length; i++)
                    {
                        if (hwCorpus.Contains(AndroidUltraLowTokens[i], StringComparison.OrdinalIgnoreCase))
                        {
                            detectedTier = DeviceProfileMode.UltraLow;
                            reason = $"Android Entry ({AndroidUltraLowTokens[i]})";
                            matched = true;
                            break;
                        }
                    }
                }

                if (!matched)
                {
                    for (int i = 0; i < AndroidMidMobileTokens.Length; i++)
                    {
                        if (hwCorpus.Contains(AndroidMidMobileTokens[i].Token, StringComparison.OrdinalIgnoreCase))
                        {
                            detectedTier = DeviceProfileMode.Mobile;
                            reason = $"Android Mobile ({AndroidMidMobileTokens[i].Label})";
                            matched = true;
                            break;
                        }
                    }
                }
            }

            // Consult tML Pocket Launcher's EGL/SoC/ABI tier recommendation (TML_PERF_RECOMMENDED_TIER)
            // when available: catches 32-bit/4-core devices and masked ANGLE/DXVK GPUs accurately.
            string launcherRecTier = string.Empty;
            try
            {
                launcherRecTier = (Environment.GetEnvironmentVariable("TML_PERF_RECOMMENDED_TIER") ?? string.Empty).Trim().ToLowerInvariant();
            }
            catch { }

            if (!matched && !string.IsNullOrEmpty(launcherRecTier))
            {
                if (launcherRecTier == "low")
                {
                    detectedTier = DeviceProfileMode.UltraLow;
                    reason = "Android Entry (Launcher: low)";
                    matched = true;
                }
                else if (launcherRecTier == "flagship")
                {
                    detectedTier = DeviceProfileMode.FlagshipOrPC;
                    reason = "Android Flagship (Launcher: flagship)";
                    matched = true;
                }
                else if (launcherRecTier == "high")
                {
                    detectedTier = DeviceProfileMode.Mobile;
                    reason = "Android Mobile (Launcher: high)";
                    matched = true;
                }
                else if (launcherRecTier == "mid")
                {
                    // Protect 4-6 GB devices whose masked GPU defaulted to launcher 'mid'
                    double gibCheck = realPhysicalBytes > 0 ? realPhysicalBytes / (1024.0 * 1024.0 * 1024.0) : 0.0;
                    if (gibCheck > 0.0 && gibCheck < 5.8)
                    {
                        detectedTier = DeviceProfileMode.UltraLow;
                        reason = $"Android Low-RAM ({gibCheck:0.0} GiB)";
                    }
                    else
                    {
                        detectedTier = DeviceProfileMode.Mobile;
                        reason = "Android Mobile (Launcher: mid)";
                    }
                    matched = true;
                }
            }
            else if (matched && detectedTier == DeviceProfileMode.Mobile && launcherRecTier == "low")
            {
                // Launcher's native EGL/ABI/RAM probe flagged low-end (e.g., 32-bit or <=4 cores)
                detectedTier = DeviceProfileMode.UltraLow;
                reason = $"{reason} [Launcher: low]";
            }

            // Fallback strictly on REAL physical RAM from /proc/meminfo (never .NET's 4 GB heap cap!)
            if (!matched && realPhysicalBytes > 0)
            {
                double gib = realPhysicalBytes / (1024.0 * 1024.0 * 1024.0);
                if (gib >= 13.5 && Environment.ProcessorCount >= 8)
                {
                    detectedTier = DeviceProfileMode.FlagshipOrPC;
                    reason = $"Android Flagship RAM ({gib:0.0} GiB)";
                }
                else if (gib < 5.8)
                {
                    detectedTier = DeviceProfileMode.UltraLow;
                    reason = $"Android Low-RAM ({gib:0.0} GiB)";
                }
            }

            ClassifyAndroidGpuCpuAndRenderer(hwCorpus, realPhysicalBytes, launcherRecTier, ref detectedTier, ref reason);

            AutoDetectedTier = detectedTier;
            DetectedHardwareSummary = reason;
            PlatformDetected = true;
        }

        private static RendererBackendKind DetectRendererBackend(string hwCorpus, bool isMobile, bool isIos)
        {
            if (isIos)
                return RendererBackendKind.Metal;

            string driverEnv = string.Empty;
            string gles3Env = string.Empty;
            string mojoProfileEnv = string.Empty;
            try
            {
                driverEnv = (Environment.GetEnvironmentVariable("FNA3D_FORCE_DRIVER")
                    ?? Environment.GetEnvironmentVariable("TML_FNA3D_DRIVER")
                    ?? Environment.GetEnvironmentVariable("TML_RENDERER")
                    ?? string.Empty).Trim();
                gles3Env = (Environment.GetEnvironmentVariable("FNA3D_OPENGL_FORCE_ES3") ?? string.Empty).Trim();
                mojoProfileEnv = (Environment.GetEnvironmentVariable("FNA3D_MOJOSHADER_PROFILE") ?? string.Empty).Trim();
            }
            catch { }

            string probe = $"{driverEnv} | {mojoProfileEnv} | {hwCorpus ?? string.Empty}";
            if (gles3Env == "1" || gles3Env.Equals("true", StringComparison.OrdinalIgnoreCase))
                probe = $"GLES | {probe}";
            if (probe.Contains("SwiftShader", StringComparison.OrdinalIgnoreCase) ||
                probe.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase) ||
                probe.Contains("lavapipe", StringComparison.OrdinalIgnoreCase))
            {
                return RendererBackendKind.Software;
            }

            if (probe.Contains("ANGLE", StringComparison.OrdinalIgnoreCase))
                return RendererBackendKind.ANGLE;
            if (probe.Contains("Vulkan", StringComparison.OrdinalIgnoreCase) ||
                probe.Contains("Turnip", StringComparison.OrdinalIgnoreCase) ||
                probe.Contains("MoltenVK", StringComparison.OrdinalIgnoreCase))
            {
                return RendererBackendKind.Vulkan;
            }
            if (probe.Contains("Metal", StringComparison.OrdinalIgnoreCase))
                return RendererBackendKind.Metal;
            if (probe.Contains("D3D11", StringComparison.OrdinalIgnoreCase) ||
                probe.Contains("Direct3D", StringComparison.OrdinalIgnoreCase) ||
                probe.Contains("DXVK", StringComparison.OrdinalIgnoreCase))
            {
                return RendererBackendKind.Direct3D;
            }
            if (probe.Contains("GLES", StringComparison.OrdinalIgnoreCase) ||
                probe.Contains("OpenGL ES", StringComparison.OrdinalIgnoreCase) ||
                probe.Contains("GL4ES", StringComparison.OrdinalIgnoreCase))
            {
                return RendererBackendKind.GLES;
            }
            if (probe.Contains("OpenGL", StringComparison.OrdinalIgnoreCase))
                return isMobile ? RendererBackendKind.GLES : RendererBackendKind.OpenGL;

            return RendererBackendKind.Unknown;
        }

        private static void ClassifyAndroidGpuCpuAndRenderer(
            string hwCorpus,
            long realPhysicalBytes,
            string launcherRecTier,
            ref DeviceProfileMode detectedTier,
            ref string reason)
        {
            string corpus = hwCorpus ?? string.Empty;

            // 1. GPU family classification
            GpuFamilyKind gpu = GpuFamilyKind.Unknown;
            if (corpus.Contains("SwiftShader", StringComparison.OrdinalIgnoreCase) ||
                corpus.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase) ||
                corpus.Contains("lavapipe", StringComparison.OrdinalIgnoreCase))
            {
                gpu = GpuFamilyKind.Software;
                detectedTier = DeviceProfileMode.UltraLow;
                reason = "Android Software Renderer";
            }
            else if (corpus.Contains("PowerVR", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("IMG ", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("BXM-", StringComparison.OrdinalIgnoreCase))
            {
                gpu = GpuFamilyKind.PowerVR;
            }
            else if (corpus.Contains("Mali", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Immortalis", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("MT6", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Dimensity", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Helio", StringComparison.OrdinalIgnoreCase))
            {
                gpu = GpuFamilyKind.Mali;
            }
            else if (corpus.Contains("Adreno", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Turnip", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("SM8", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("SM7", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("SM6", StringComparison.OrdinalIgnoreCase))
            {
                gpu = GpuFamilyKind.Adreno;
            }

            // 2. Renderer backend classification
            RendererBackendKind renderer = DetectRendererBackend(corpus, isMobile: true, isIos: false);
            if (renderer == RendererBackendKind.Software)
            {
                gpu = GpuFamilyKind.Software;
                detectedTier = DeviceProfileMode.UltraLow;
            }

            // 3. CPU tier classification (cores, ABI, RAM, entry SoC tokens, launcher recommendation)
            int cores = Environment.ProcessorCount;
            double gib = realPhysicalBytes > 0 ? realPhysicalBytes / (1024.0 * 1024.0 * 1024.0) : 0.0;
            bool hasBigCores = corpus.Contains("Cortex-A7", StringComparison.OrdinalIgnoreCase) ||
                               corpus.Contains("Cortex-X", StringComparison.OrdinalIgnoreCase) ||
                               corpus.Contains("Oryon", StringComparison.OrdinalIgnoreCase);
            bool isLittleOnlyCortex = !hasBigCores &&
                                      detectedTier != DeviceProfileMode.FlagshipOrPC &&
                                      (corpus.Contains("Cortex-A53", StringComparison.OrdinalIgnoreCase) ||
                                       corpus.Contains("Cortex-A55", StringComparison.OrdinalIgnoreCase));
            CpuTierKind cpu;
            if (!Environment.Is64BitProcess ||
                cores <= 4 ||
                launcherRecTier == "low" ||
                detectedTier == DeviceProfileMode.UltraLow ||
                (gib > 0.0 && gib < 4.5) ||
                corpus.Contains("Helio G", StringComparison.OrdinalIgnoreCase) ||
                corpus.Contains("MT67", StringComparison.OrdinalIgnoreCase) ||
                isLittleOnlyCortex)
            {
                cpu = CpuTierKind.Low;
            }
            else if (detectedTier == DeviceProfileMode.FlagshipOrPC ||
                     launcherRecTier == "flagship" ||
                     (cores >= 8 && gib >= 11.5))
            {
                cpu = CpuTierKind.High;
            }
            else
            {
                cpu = CpuTierKind.Mid;
            }

            DetectedGpuFamily = gpu;
            DetectedCpuTier = cpu;
            DetectedRendererBackend = renderer;

            // Mali (non-Immortalis / non-flagship), PowerVR, Software, and Entry tiers are heavily fill-rate bound
            bool isHighEndImmortalis = corpus.Contains("Immortalis", StringComparison.OrdinalIgnoreCase) &&
                                       detectedTier == DeviceProfileMode.FlagshipOrPC;
            IsFillRateSensitiveGpu =
                gpu == GpuFamilyKind.Software ||
                gpu == GpuFamilyKind.PowerVR ||
                (gpu == GpuFamilyKind.Mali && !isHighEndImmortalis) ||
                detectedTier == DeviceProfileMode.UltraLow;

            // GLES / ANGLE / OpenGL on mobile incur significantly higher draw-call & FBO-switch overhead than Vulkan
            IsHighDrawCallOverheadRenderer =
                renderer == RendererBackendKind.GLES ||
                renderer == RendererBackendKind.ANGLE ||
                renderer == RendererBackendKind.OpenGL ||
                renderer == RendererBackendKind.Software;

            IsWeakCpu = cpu == CpuTierKind.Low;
        }

        private static bool? TryReadLiveMobilePerfActive(Assembly mobilePatchesAsm)
        {
            if (mobilePatchesAsm == null)
                return null;

            try
            {
                Type mgrType = mobilePatchesAsm.GetType("MobileLauncher.Patches.Performance.PerfPatchManager");
                PropertyInfo activeProp = mgrType?.GetProperty("IsSuiteActive", BindingFlags.Static | BindingFlags.Public);
                if (activeProp != null && activeProp.PropertyType == typeof(bool) && activeProp.GetValue(null) is bool active)
                    return active;
            }
            catch { }

            return null;
        }

        private static bool TryReadLiveMobilePerfConfig(Assembly mobilePatchesAsm)
        {
            if (mobilePatchesAsm == null)
                return false;

            try
            {
                Type mgrType = mobilePatchesAsm.GetType("MobileLauncher.Patches.Performance.PerfPatchManager");
                PropertyInfo cfgProp = mgrType?.GetProperty("CurrentConfig", BindingFlags.Static | BindingFlags.Public);
                object cfg = cfgProp?.GetValue(null);
                if (cfg == null)
                    return false;

                Type cfgType = cfg.GetType();
                const BindingFlags pFlags = BindingFlags.Instance | BindingFlags.Public;

                if (cfgType.GetProperty("OffscreenDustCulling", pFlags)?.GetValue(cfg) is bool dustCull)
                    MobilePerfOffscreenDust = dustCull;
                if (cfgType.GetProperty("OffscreenGoreCulling", pFlags)?.GetValue(cfg) is bool goreCull)
                    MobilePerfOffscreenGore = goreCull;
                if (cfgType.GetProperty("OffscreenVisualDrawCulling", pFlags)?.GetValue(cfg) is bool visCull)
                    MobilePerfOffscreenVisuals = visCull;
                if (cfgType.GetProperty("HotLoopPooling", pFlags)?.GetValue(cfg) is bool hotLoop)
                    MobilePerfHotLoopPooling = hotLoop;
                if (cfgType.GetProperty("TileBatching", pFlags)?.GetValue(cfg) is bool tileBatch)
                    MobilePerfTileBatching = tileBatch;
                if (cfgType.GetProperty("ModPackFixes", pFlags)?.GetValue(cfg) is bool modPack)
                    MobilePerfModPackFixes = modPack;
                if (cfgType.GetProperty("InterfaceListPerTick", pFlags)?.GetValue(cfg) is bool uiList)
                    MobilePerfInterfaceListPerTick = uiList;
                if (cfgType.GetProperty("BlurLightInBackground", pFlags)?.GetValue(cfg) is bool blurLight)
                    MobilePerfBlurLightInBackground = blurLight;
                if (cfgType.GetProperty("HideOtherPlayersAttacks", pFlags)?.GetValue(cfg) is bool hideOther)
                    MobilePerfHideOtherPlayersAttacks = hideOther;
                if (cfgType.GetProperty("LightingUpdateBudget", pFlags)?.GetValue(cfg) is int lightBudget)
                    MobilePerfLightingBudget = lightBudget;
                if (cfgType.GetProperty("MaxActiveDustBudget", pFlags)?.GetValue(cfg) is int dustBudget)
                    MobilePerfDustBudget = dustBudget;

                if (cfgType.GetProperty("EffectiveThermalStepDownMode", pFlags)?.GetValue(cfg) is string effThermal)
                {
                    ApplyMobilePerfThermalMode(effThermal);
                }
                else if (cfgType.GetProperty("ThermalStepDownMode", pFlags)?.GetValue(cfg) is string rawThermal)
                {
                    ApplyMobilePerfThermalMode(rawThermal);
                }
                else if (cfgType.GetProperty("ThermalAutoStepDown", pFlags)?.GetValue(cfg) is bool legacyThermal)
                {
                    MobilePerfThermalStepDown = legacyThermal;
                    MobilePerfThermalLightingStep = legacyThermal;
                }

                MobilePerfConfigLive = true;
                MobilePerfConfigLoaded = true;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void ApplyMobilePerfThermalMode(string mode)
        {
            string trimmed = (mode ?? string.Empty).Trim();
            if (string.Equals(trimmed, "on", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase))
            {
                MobilePerfThermalStepDown = true;
                MobilePerfThermalLightingStep = true;
            }
            else if (string.Equals(trimmed, "light", StringComparison.OrdinalIgnoreCase))
            {
                MobilePerfThermalStepDown = true;
                MobilePerfThermalLightingStep = false;
            }
            else if (string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
            {
                MobilePerfThermalStepDown = false;
                MobilePerfThermalLightingStep = false;
            }
        }

        private static void ApplyMobilePerfPresetDefaults(string preset)
        {
            string p = (preset ?? string.Empty).Trim();
            if (string.Equals(p, "off", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "default", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "custom", StringComparison.OrdinalIgnoreCase))
            {
                MobilePerfOffscreenDust = false;
                MobilePerfOffscreenGore = false;
                MobilePerfOffscreenVisuals = false;
                MobilePerfThermalStepDown = false;
                MobilePerfThermalLightingStep = false;
                MobilePerfHotLoopPooling = false;
                MobilePerfTileBatching = false;
                MobilePerfModPackFixes = false;
                MobilePerfInterfaceListPerTick = false;
                MobilePerfBlurLightInBackground = false;
                MobilePerfHideOtherPlayersAttacks = false;
                MobilePerfLightingBudget = 0;
                MobilePerfDustBudget = 0;
            }
            else if (string.Equals(p, "low", StringComparison.OrdinalIgnoreCase))
            {
                MobilePerfOffscreenDust = true;
                MobilePerfOffscreenGore = true;
                MobilePerfOffscreenVisuals = true;
                MobilePerfThermalStepDown = true;
                MobilePerfThermalLightingStep = true;
                MobilePerfHotLoopPooling = true;
                MobilePerfTileBatching = true;
                MobilePerfModPackFixes = true;
                MobilePerfInterfaceListPerTick = true;
                MobilePerfBlurLightInBackground = false;
                MobilePerfHideOtherPlayersAttacks = false;
                MobilePerfLightingBudget = 2;
                MobilePerfDustBudget = 600;
            }
            else if (string.Equals(p, "high", StringComparison.OrdinalIgnoreCase))
            {
                MobilePerfOffscreenDust = true;
                MobilePerfOffscreenGore = true;
                MobilePerfOffscreenVisuals = true;
                MobilePerfThermalStepDown = true;
                MobilePerfThermalLightingStep = false;
                MobilePerfHotLoopPooling = true;
                MobilePerfTileBatching = true;
                MobilePerfModPackFixes = true;
                MobilePerfInterfaceListPerTick = true;
                MobilePerfBlurLightInBackground = true;
                MobilePerfHideOtherPlayersAttacks = false;
                MobilePerfLightingBudget = 1;
                MobilePerfDustBudget = 3500;
            }
            else if (string.Equals(p, "flagship", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "max", StringComparison.OrdinalIgnoreCase))
            {
                MobilePerfOffscreenDust = true;
                MobilePerfOffscreenGore = true;
                MobilePerfOffscreenVisuals = true;
                MobilePerfThermalStepDown = true;
                MobilePerfThermalLightingStep = false;
                MobilePerfHotLoopPooling = true;
                MobilePerfTileBatching = true;
                MobilePerfModPackFixes = true;
                MobilePerfInterfaceListPerTick = true;
                MobilePerfBlurLightInBackground = true;
                MobilePerfHideOtherPlayersAttacks = false;
                MobilePerfLightingBudget = 1;
                MobilePerfDustBudget = 6000;
            }
            else if (string.Equals(p, "ultra", StringComparison.OrdinalIgnoreCase))
            {
                MobilePerfOffscreenDust = true;
                MobilePerfOffscreenGore = true;
                MobilePerfOffscreenVisuals = true;
                MobilePerfThermalStepDown = false;
                MobilePerfThermalLightingStep = false;
                MobilePerfHotLoopPooling = true;
                MobilePerfTileBatching = true;
                MobilePerfModPackFixes = true;
                MobilePerfInterfaceListPerTick = true;
                MobilePerfBlurLightInBackground = true;
                MobilePerfHideOtherPlayersAttacks = true;
                MobilePerfLightingBudget = 3;
                MobilePerfDustBudget = 250;
            }
        }

        private static bool TryGetJsonPropIgnoreCase(JsonElement root, string name, out JsonElement value)
        {
            if (root.TryGetProperty(name, out value))
                return true;

            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        private static void TryLoadMobilePerfConfig(Assembly mobilePatchesAsm)
        {
            MobilePerfConfigLoaded = false;
            MobilePerfConfigLive = false;
            MobilePerfOffscreenDust = true;
            MobilePerfOffscreenGore = true;
            MobilePerfOffscreenVisuals = true;
            MobilePerfThermalStepDown = true;
            MobilePerfThermalLightingStep = true;
            MobilePerfHotLoopPooling = true;
            MobilePerfTileBatching = true;
            MobilePerfModPackFixes = true;
            MobilePerfInterfaceListPerTick = true;
            MobilePerfBlurLightInBackground = true;
            MobilePerfHideOtherPlayersAttacks = false;
            MobilePerfLightingBudget = 1;
            MobilePerfDustBudget = 2000;

            if (TryReadLiveMobilePerfConfig(mobilePatchesAsm))
                return;

            var candidates = new List<string>(6);
            try
            {
                string envPath = Environment.GetEnvironmentVariable("TML_PERF_CONFIG");
                if (!string.IsNullOrWhiteSpace(envPath))
                    candidates.Add(envPath);

                // tML Pocket Launcher 0.2.0 sets HOME and XDG_CONFIG_HOME to the active instance's userDataDirectory
                string xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                if (!string.IsNullOrWhiteSpace(xdgConfig))
                    candidates.Add(Path.Combine(xdgConfig, "PerfConfig.json"));

                string homeDir = Environment.GetEnvironmentVariable("HOME");
                if (!string.IsNullOrWhiteSpace(homeDir))
                    candidates.Add(Path.Combine(homeDir, "PerfConfig.json"));
            }
            catch { }

            try
            {
                string saveDir = Main.SavePath;
                if (!string.IsNullOrWhiteSpace(saveDir))
                {
                    candidates.Add(Path.Combine(saveDir, "PerfConfig.json"));
                    DirectoryInfo parent = Directory.GetParent(saveDir);
                    if (parent != null)
                        candidates.Add(Path.Combine(parent.FullName, "PerfConfig.json"));
                }
            }
            catch { }

            try
            {
                string docsDir = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                if (!string.IsNullOrWhiteSpace(docsDir))
                {
                    candidates.Add(Path.Combine(docsDir, "PerfConfig.json"));
                    candidates.Add(Path.Combine(docsDir, "userdata", "PerfConfig.json"));
                }
            }
            catch { }

            if (!IsIOS)
                candidates.Add("/storage/emulated/0/tML Pocket Launcher/userdata/PerfConfig.json");

            for (int i = 0; i < candidates.Count; i++)
            {
                string path = candidates[i];
                if (string.IsNullOrWhiteSpace(path))
                    continue;

                try
                {
                    if (!File.Exists(path))
                        continue;

                    string raw = File.ReadAllText(path);
                    if (string.IsNullOrWhiteSpace(raw))
                        continue;

                    using JsonDocument doc = JsonDocument.Parse(raw, new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });

                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        continue;

                    if (TryGetJsonPropIgnoreCase(root, "Preset", out JsonElement pPreset) &&
                        pPreset.ValueKind == JsonValueKind.String)
                    {
                        ApplyMobilePerfPresetDefaults(pPreset.GetString());
                    }

                    if (TryGetJsonPropIgnoreCase(root, "OffscreenDustCulling", out JsonElement pDust) &&
                        (pDust.ValueKind == JsonValueKind.True || pDust.ValueKind == JsonValueKind.False))
                    {
                        MobilePerfOffscreenDust = pDust.GetBoolean();
                    }

                    if (TryGetJsonPropIgnoreCase(root, "OffscreenGoreCulling", out JsonElement pGore) &&
                        (pGore.ValueKind == JsonValueKind.True || pGore.ValueKind == JsonValueKind.False))
                    {
                        MobilePerfOffscreenGore = pGore.GetBoolean();
                    }

                    if (TryGetJsonPropIgnoreCase(root, "OffscreenVisualDrawCulling", out JsonElement pVis) &&
                        (pVis.ValueKind == JsonValueKind.True || pVis.ValueKind == JsonValueKind.False))
                    {
                        MobilePerfOffscreenVisuals = pVis.GetBoolean();
                    }

                    if (TryGetJsonPropIgnoreCase(root, "HotLoopPooling", out JsonElement pHotLoop) &&
                        (pHotLoop.ValueKind == JsonValueKind.True || pHotLoop.ValueKind == JsonValueKind.False))
                    {
                        MobilePerfHotLoopPooling = pHotLoop.GetBoolean();
                    }

                    if (TryGetJsonPropIgnoreCase(root, "TileBatching", out JsonElement pTileBatch) &&
                        (pTileBatch.ValueKind == JsonValueKind.True || pTileBatch.ValueKind == JsonValueKind.False))
                    {
                        MobilePerfTileBatching = pTileBatch.GetBoolean();
                    }

                    if (TryGetJsonPropIgnoreCase(root, "ThermalStepDownMode", out JsonElement pThermMode))
                    {
                        if (pThermMode.ValueKind == JsonValueKind.String)
                        {
                            ApplyMobilePerfThermalMode(pThermMode.GetString());
                        }
                        else if (pThermMode.ValueKind == JsonValueKind.True || pThermMode.ValueKind == JsonValueKind.False)
                        {
                            bool on = pThermMode.GetBoolean();
                            MobilePerfThermalStepDown = on;
                            MobilePerfThermalLightingStep = on;
                        }
                    }
                    else if (TryGetJsonPropIgnoreCase(root, "ThermalAutoStepDown", out JsonElement pTherm) &&
                        (pTherm.ValueKind == JsonValueKind.True || pTherm.ValueKind == JsonValueKind.False))
                    {
                        bool on = pTherm.GetBoolean();
                        MobilePerfThermalStepDown = on;
                        MobilePerfThermalLightingStep = on;
                    }

                    if (TryGetJsonPropIgnoreCase(root, "ModPackFixes", out JsonElement pModPack) &&
                        (pModPack.ValueKind == JsonValueKind.True || pModPack.ValueKind == JsonValueKind.False))
                    {
                        MobilePerfModPackFixes = pModPack.GetBoolean();
                    }
                    else if (TryGetJsonPropIgnoreCase(root, "ModCompatPerf", out JsonElement pModCompat) &&
                        (pModCompat.ValueKind == JsonValueKind.True || pModCompat.ValueKind == JsonValueKind.False))
                    {
                        MobilePerfModPackFixes = pModCompat.GetBoolean();
                    }

                    if (TryGetJsonPropIgnoreCase(root, "InterfaceListPerTick", out JsonElement pUiList) &&
                        (pUiList.ValueKind == JsonValueKind.True || pUiList.ValueKind == JsonValueKind.False))
                    {
                        MobilePerfInterfaceListPerTick = pUiList.GetBoolean();
                    }

                    if (TryGetJsonPropIgnoreCase(root, "BlurLightInBackground", out JsonElement pBlur) &&
                        (pBlur.ValueKind == JsonValueKind.True || pBlur.ValueKind == JsonValueKind.False))
                    {
                        MobilePerfBlurLightInBackground = pBlur.GetBoolean();
                    }

                    if (TryGetJsonPropIgnoreCase(root, "HideOtherPlayersAttacks", out JsonElement pHideOther) &&
                        (pHideOther.ValueKind == JsonValueKind.True || pHideOther.ValueKind == JsonValueKind.False))
                    {
                        MobilePerfHideOtherPlayersAttacks = pHideOther.GetBoolean();
                    }

                    if (TryGetJsonPropIgnoreCase(root, "LightingUpdateBudget", out JsonElement pLightBudget) &&
                        pLightBudget.ValueKind == JsonValueKind.Number && pLightBudget.TryGetInt32(out int lightBudgetVal))
                    {
                        MobilePerfLightingBudget = lightBudgetVal < 0 ? 0 : lightBudgetVal;
                    }

                    if (TryGetJsonPropIgnoreCase(root, "MaxActiveDustBudget", out JsonElement pBudget) &&
                        pBudget.ValueKind == JsonValueKind.Number && pBudget.TryGetInt32(out int budgetVal))
                    {
                        MobilePerfDustBudget = budgetVal < 0 ? 0 : budgetVal;
                    }

                    MobilePerfConfigLoaded = true;
                    break;
                }
                catch { }
            }
        }

        private static long TryReadProcMemInfoTotalBytes()
        {
            try
            {
                if (!File.Exists("/proc/meminfo"))
                    return 0L;

                using var fs = new FileStream("/proc/meminfo", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs);
                for (int i = 0; i < 6; i++)
                {
                    string line = sr.ReadLine();
                    if (line == null)
                        break;

                    if (line.StartsWith("MemTotal:", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long kb))
                            return kb * 1024L;
                    }
                }
            }
            catch { }

            return 0L;
        }

        private static string CollectAndroidHardwareCorpus()
        {
            var chunks = new List<string>(8);

            try
            {
                string desc = Main.graphics?.GraphicsDevice?.Adapter?.Description
                    ?? GraphicsAdapter.DefaultAdapter?.Description;
                if (!string.IsNullOrEmpty(desc) && !desc.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase))
                    chunks.Add(desc);
            }
            catch { }

            TryAppendSmallFile(chunks, "/sys/class/kgsl/kgsl-3d0/gpu_model", 256);
            TryAppendSmallFile(chunks, "/sys/devices/soc0/soc_id", 128);
            TryAppendSmallFile(chunks, "/sys/devices/soc0/machine", 128);
            TryAppendProcCpuInfoHardware(chunks);
            TryAppendClientLogRendererLines(chunks);

            return chunks.Count > 0 ? string.Join(" | ", chunks) : string.Empty;
        }

        private static void TryAppendSmallFile(List<string> chunks, string path, int maxChars)
        {
            try
            {
                if (!File.Exists(path))
                    return;

                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs);
                char[] buf = new char[maxChars];
                int read = sr.Read(buf, 0, maxChars);
                if (read > 0)
                {
                    string s = new string(buf, 0, read).Trim();
                    if (!string.IsNullOrEmpty(s))
                        chunks.Add(s);
                }
            }
            catch { }
        }

        private static void TryAppendProcCpuInfoHardware(List<string> chunks)
        {
            try
            {
                if (!File.Exists("/proc/cpuinfo"))
                    return;

                using var fs = new FileStream("/proc/cpuinfo", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs);
                string line;
                int lines = 0;
                while ((line = sr.ReadLine()) != null && lines++ < 220)
                {
                    if (line.StartsWith("Hardware", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("Model", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("SoC", StringComparison.OrdinalIgnoreCase))
                    {
                        chunks.Add(line.Trim());
                    }
                }
            }
            catch { }
        }

        private static void TryAppendClientLogRendererLines(List<string> chunks)
        {
            try
            {
                string savePath = Main.SavePath;
                if (string.IsNullOrEmpty(savePath))
                    return;

                string[] candidates =
                {
                    Path.Combine(savePath, "tModLoader-Logs", "client.log"),
                    Path.Combine(savePath, "Logs", "client.log"),
                    Path.Combine(savePath, "client.log")
                };

                for (int c = 0; c < candidates.Length; c++)
                {
                    string logPath = candidates[c];
                    if (!File.Exists(logPath))
                        continue;

                    using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs);
                    string line;
                    int lines = 0;
                    while ((line = sr.ReadLine()) != null && lines++ < 400)
                    {
                        if (line.Contains("Renderer:", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Vulkan", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("D3D11", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("DXGI", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Adreno", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Mali-", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Immortalis", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Xclipse", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("PowerVR", StringComparison.OrdinalIgnoreCase))
                        {
                            chunks.Add(line.Trim());
                        }
                    }
                    break;
                }
            }
            catch { }
        }

        public static bool IsHighFpsMotionSmoothingActive()
        {
            if (!HasHighFpsSupport)
                return false;

            Func<bool> getter = HighFpsIsEnabledGetter;
            if (getter == null)
                return true;

            try
            {
                return getter();
            }
            catch
            {
                HighFpsIsEnabledGetter = null;
                return false;
            }
        }

        public static bool IsHighFpsSuppressingDust()
        {
            Func<bool> getter = HighFpsIsDustSuppressedGetter;
            if (getter == null)
                return false;

            try
            {
                return getter();
            }
            catch
            {
                HighFpsIsDustSuppressedGetter = null;
                return false;
            }
        }

        public static void SyncFromConfig(UltraOptimizerConfig cfg)
        {
            if (cfg == null)
                return;

            VisualsAndEnvironmentSettings vis = cfg.Visuals ?? new VisualsAndEnvironmentSettings();
            BossesAndAdvancedSettings adv = cfg.BossesAndAdvanced ?? new BossesAndAdvancedSettings();
            CustomParticleLimitsSettings part = cfg.CustomParticles ?? new CustomParticleLimitsSettings();

            DeviceProfile = cfg.DeviceProfile;
            ParticleProfile = cfg.ParticleProfile;
            HideDust = cfg.HideDust;
            HideBackground = cfg.HideBackground;
            HideOtherPlayerProjectiles = cfg.HideOtherPlayerProjectiles;
            OwnWeaponVisibility = Math.Clamp(cfg.OwnWeaponVisibility, 0, 100);
            MinionVisibility = Math.Clamp(cfg.MinionVisibility, 0, 100);
            DisableScreenshake = cfg.DisableScreenshake;
            LightingOverride = cfg.LightingOverride;
            LightingBrightness = float.IsFinite(cfg.LightingBrightness) ? Math.Clamp(cfg.LightingBrightness, 1f, 1.06f) : 1f;

            DustLightingMode = vis.DustLightingMode;
            LightingUpdateRate = vis.LightingUpdateRate;
            GoreDetail = vis.GoreDetail;
            EnvironmentDetail = vis.EnvironmentDetail;
            BackgroundParallax = vis.BackgroundParallax;
            EffectResolutionScale = vis.EffectResolutionScale;
            NpcDebuffEffects = vis.NpcDebuffEffects;
            ProjectileAfterimages = vis.ProjectileAfterimages;
            CutCosmeticFiltersAndWeather = vis.CutCosmeticFiltersAndWeather;
            DisableBackgroundDuringBoss = vis.DisableBackgroundDuringBoss;
            OffscreenEntityCulling = vis.OffscreenEntityCulling;
            ModBossVisualReduction = vis.ModBossVisualReduction;
            WeaponProjectileFxCap = vis.WeaponProjectileFxCap;
            UniversalWeaponFx = vis.UniversalWeaponFx;
            OptimizeFargoSouls = vis.OptimizeFargoSouls;
            HideCombatText = vis.HideCombatText;

            BossRenderTargetCadence = adv.BossRenderTargetCadence;
            BossSkyMode = adv.BossSkyMode;
            PreloadBossAssets = adv.PreloadBossAssets;
            LuminanceShaders = adv.LuminanceShaders;
            CullOffscreenBossLighting = adv.CullOffscreenBossLighting;
            ThrottleBossSoundSpam = adv.ThrottleBossSoundSpam;
            BossProjectileFxCap = adv.BossProjectileFxCap;
            FargoDirectTrails = adv.FargoDirectTrails;
            EnableAdaptiveStressMode = adv.EnableAdaptiveStressMode;
            EnableTargetedThrottling = adv.EnableTargetedThrottling;
            AdaptiveFpsThreshold = Math.Clamp(adv.AdaptiveFpsThreshold, 20, 120);
            FrameSkipOverride = adv.FrameSkipOverride;
            FrameSkipAntiSpiral = adv.FrameSkipAntiSpiral;
            AutoFixHighFpsMobileTileGlitches = adv.AutoFixHighFpsMobileTileGlitches;
            YieldToMobilePerfSuite = adv.YieldToMobilePerfSuite;
            CooperateWithMobilePerfSuite = adv.YieldToMobilePerfSuite;
            ShowCompatibilityHints = adv.ShowCompatibilityHints;

            MaxActiveDust = Math.Clamp(part.MaxActiveDust, 0, 2000);
            MaxVanillaParticles = Math.Clamp(part.MaxVanillaParticles, 0, 300);
            MaxCalamityParticles = Math.Clamp(part.MaxCalamityParticles, 10, 500);
            MaxLuminanceParticles = Math.Clamp(part.MaxLuminanceParticles, 20, 800);

            ConfigLoaded = true;
            _boundsValid = false;
            BumpConfigRevision();
            RefreshHotCullFlags();
        }

        public static void ClearActiveCombatText()
        {
            if (Main.dedServ)
                return;

            CombatText[] texts = Main.combatText;
            if (texts == null)
                return;

            for (int i = 0; i < texts.Length; i++)
            {
                CombatText ct = texts[i];
                if (ct != null && ct.active)
                    ct.active = false;
            }
        }

        private static bool _hotCullValid;
        private static uint _lastHotCullRev;
        private static bool _lastHotCullBoss;
        private static int _lastHotCullStress;
        private static bool _lastHotCullHostileReady;
        private static bool _lastHotCullNpcReady;
        private static bool _lastHotCullLoaded;

        public static void RefreshHotCullFlags()
        {
            bool hostileReady = HostileProjMaxX > HostileProjMinX;
            bool npcReady = NpcMaxX > NpcMinX;
            if (_hotCullValid &&
                _lastHotCullLoaded == ConfigLoaded &&
                _lastHotCullRev == ConfigRevision &&
                _lastHotCullBoss == AnyBossAlive &&
                _lastHotCullStress == AdaptiveStressLevel &&
                _lastHotCullHostileReady == hostileReady &&
                _lastHotCullNpcReady == npcReady)
            {
                return;
            }

            _hotCullValid = true;
            _lastHotCullLoaded = ConfigLoaded;
            _lastHotCullRev = ConfigRevision;
            _lastHotCullBoss = AnyBossAlive;
            _lastHotCullStress = AdaptiveStressLevel;
            _lastHotCullHostileReady = hostileReady;
            _lastHotCullNpcReady = npcReady;

            bool allowCull = ConfigLoaded && !IsCalmFlagshipOrPC && !ShouldYieldMobilePerfVisuals;
            ActiveNpcCull = allowCull && CullOffscreenNPCs;
            ActiveWormSegmentCull = ConfigLoaded && !IsCalmFlagshipOrPC && CullOffscreenNPCs && npcReady;
            ActiveItemCull = allowCull && !ShouldYieldMobilePerfItemDraw && CullOffscreenItems;
            ActiveFriendlyProjCull = allowCull && CullOffscreenProjectiles;
            ActiveHostileProjCull = ConfigLoaded && !IsCalmFlagshipOrPC && CullFarOffscreenHostileProjectiles && hostileReady;
            ActiveOverhaulSwordFx = ConfigLoaded ? EffectiveOverhaulSwordFx : OverhaulSwordFxMode.Vanilla;

            ProjDensityCapMode weaponCap = ConfigLoaded ? EffectiveWeaponProjectileFxCap : ProjDensityCapMode.Off;
            switch (weaponCap)
            {
                case ProjDensityCapMode.Light:
                    ActiveFriendlyProjDensityCap = 36;
                    ActiveTotalFriendlyProjBudget = 96;
                    ActiveFriendlyProjMinPerType = 5;
                    break;
                case ProjDensityCapMode.Balanced:
                    ActiveFriendlyProjDensityCap = 24;
                    ActiveTotalFriendlyProjBudget = 64;
                    ActiveFriendlyProjMinPerType = 4;
                    break;
                case ProjDensityCapMode.Strong:
                    ActiveFriendlyProjDensityCap = 16;
                    ActiveTotalFriendlyProjBudget = 44;
                    ActiveFriendlyProjMinPerType = 3;
                    break;
                case ProjDensityCapMode.Minimal:
                    ActiveFriendlyProjDensityCap = 10;
                    ActiveTotalFriendlyProjBudget = 28;
                    ActiveFriendlyProjMinPerType = 2;
                    break;
                default:
                    ActiveFriendlyProjDensityCap = 0;
                    ActiveTotalFriendlyProjBudget = 0;
                    ActiveFriendlyProjMinPerType = 0;
                    break;
            }

            ProjDensityCapMode bossCap = (ConfigLoaded && AnyBossAlive) ? EffectiveBossProjectileFxCap : ProjDensityCapMode.Off;
            ActiveHostileProjDensityCap = bossCap switch
            {
                ProjDensityCapMode.Light => 60,
                ProjDensityCapMode.Balanced => 48,
                ProjDensityCapMode.Strong => 36,
                ProjDensityCapMode.Minimal => 24,
                _ => 0
            };

            UniversalWeaponFxMode ufx = ConfigLoaded ? EffectiveUniversalWeaponFx : UniversalWeaponFxMode.Off;
            ActiveUniversalWeaponFx = ufx;
            ActiveWeaponTrailKeepLen = ufx switch
            {
                UniversalWeaponFxMode.Light => 12,
                UniversalWeaponFxMode.Balanced => 8,
                UniversalWeaponFxMode.Strong => 5,
                UniversalWeaponFxMode.Minimal => 3,
                _ => 0
            };
        }

        public static void BumpConfigRevision()
        {
            _hotCullValid = false;
            unchecked
            {
                ConfigRevision++;
                if (ConfigRevision == 0u)
                    ConfigRevision = 1u;
            }
        }

        public static void UpdateViewportBounds()
        {
            Vector2 zoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;
            float zx = zoom.X > 0.05f ? Math.Min(zoom.X, 1f) : 1f;
            float zy = zoom.Y > 0.05f ? Math.Min(zoom.Y, 1f) : 1f;

            float sx = Main.screenPosition.X;
            float sy = Main.screenPosition.Y;
            int sw = Main.screenWidth;
            int sh = Main.screenHeight;
            int padKey = (EffectiveIsMaxFps ? 1 : 0) | (EffectiveIsUltraLow ? 2 : 0) | (HasHighFpsSupport ? 4 : 0);

            if (_boundsValid &&
                sx == _lastBoundScreenX &&
                sy == _lastBoundScreenY &&
                sw == _lastBoundScreenW &&
                sh == _lastBoundScreenH &&
                zx == _lastBoundZoomX &&
                zy == _lastBoundZoomY &&
                padKey == _lastBoundPadKey)
            {
                RefreshHotCullFlags();
                return;
            }

            _boundsValid = true;
            _lastBoundScreenX = sx;
            _lastBoundScreenY = sy;
            _lastBoundScreenW = sw;
            _lastBoundScreenH = sh;
            _lastBoundZoomX = zx;
            _lastBoundZoomY = zy;
            _lastBoundPadKey = padKey;

            float halfW = (sw * 0.5f) / zx;
            float halfH = (sh * 0.5f) / zy;
            float cx = sx + sw * 0.5f;
            float cy = sy + sh * 0.5f;

            float x = cx - halfW;
            float r = cx + halfW;
            float y = cy - halfH;
            float b = cy + halfH;

            float dustPad = EffectiveIsMaxFps ? 32f : (EffectiveIsUltraLow ? 48f : 150f);
            float npcPad = EffectiveIsUltraLow ? 96f : 200f;
            float itemPad = EffectiveIsMaxFps ? 32f : (EffectiveIsUltraLow ? 48f : 140f);
            float projPad = EffectiveIsMaxFps ? 32f : (EffectiveIsUltraLow ? 48f : 120f);

            float extra = HasHighFpsSupport ? 64f : 0f;

            DustMinX = x - (dustPad + extra);
            DustMaxX = r + (dustPad + extra);
            DustMinY = y - (dustPad + extra);
            DustMaxY = b + (dustPad + extra);

            NpcMinX = x - (npcPad + extra);
            NpcMaxX = r + (npcPad + extra);
            NpcMinY = y - (npcPad + extra);
            NpcMaxY = b + (npcPad + extra);

            ItemMinX = x - (itemPad + extra);
            ItemMaxX = r + (itemPad + extra);
            ItemMinY = y - (itemPad + extra);
            ItemMaxY = b + (itemPad + extra);

            ProjMinX = x - (projPad + extra);
            ProjMaxX = r + (projPad + extra);
            ProjMinY = y - (projPad + extra);
            ProjMaxY = b + (projPad + extra);

            float hostilePad = 320f + extra;
            HostileProjMinX = x - hostilePad;
            HostileProjMaxX = r + hostilePad;
            HostileProjMinY = y - hostilePad;
            HostileProjMaxY = b + hostilePad;

            // +18 tiles (+288px) guarantees light propagation reaches every on-screen tile identically
            const float lightPad = 288f;
            LightMinTileX = (int)MathF.Floor((x - lightPad) * (1f / 16f));
            LightMaxTileX = (int)MathF.Ceiling((r + lightPad) * (1f / 16f));
            LightMinTileY = (int)MathF.Floor((y - lightPad) * (1f / 16f));
            LightMaxTileY = (int)MathF.Ceiling((b + lightPad) * (1f / 16f));

            RefreshHotCullFlags();
        }

        // External ModConfig save / UI coordination (prevents temporary overrides from ever being saved to disk)
        public static bool ExternalConfigUiOpen;
        private static readonly List<Action> ExternalConfigRestorers = new(6);
        private static readonly List<Action<ModConfig>> ExternalConfigSavedListeners = new(6);
        private static readonly List<Func<bool>> ExternalConfigUiProbes = new(4);

        public static void RegisterExternalConfigGuard(Action restoreAll, Action<ModConfig> onExternalSaved)
        {
            if (restoreAll != null && !ExternalConfigRestorers.Contains(restoreAll))
                ExternalConfigRestorers.Add(restoreAll);
            if (onExternalSaved != null && !ExternalConfigSavedListeners.Contains(onExternalSaved))
                ExternalConfigSavedListeners.Add(onExternalSaved);
        }

        public static void RegisterExternalConfigUiProbe(Func<bool> isOpenProbe)
        {
            if (isOpenProbe != null && !ExternalConfigUiProbes.Contains(isOpenProbe))
                ExternalConfigUiProbes.Add(isOpenProbe);
        }

        private static uint _uiProbeFrame;
        private static bool _lastProbeUiOpen;

        public static void SyncExternalConfigUiState(bool fancyUiOpen)
        {
            bool uiOpen = fancyUiOpen;
            if (!uiOpen && ExternalConfigUiProbes.Count > 0)
            {
                // Poll custom mod config UI probes (e.g. OverhaulSettingsUI.OnActive) via monotonic draw-frame
                // counter (~7.5 Hz at 60 FPS) so singleplayer autopause (frozen GameUpdateCount) never stalls probes.
                uint frame = unchecked(++_uiProbeFrame);
                if ((frame & 7u) == 0u || _lastProbeUiOpen)
                {
                    bool probed = false;
                    for (int i = 0; i < ExternalConfigUiProbes.Count; i++)
                    {
                        try
                        {
                            if (ExternalConfigUiProbes[i]())
                            {
                                probed = true;
                                break;
                            }
                        }
                        catch { }
                    }
                    _lastProbeUiOpen = probed;
                }
                uiOpen = _lastProbeUiOpen;
            }
            else if (fancyUiOpen)
            {
                _lastProbeUiOpen = false;
            }

            if (uiOpen == ExternalConfigUiOpen)
                return;

            ExternalConfigUiOpen = uiOpen;
            if (uiOpen)
                RestoreAllExternalConfigs();
            else
                BumpConfigRevision();
        }

        public static void RestoreAllExternalConfigs()
        {
            for (int i = 0; i < ExternalConfigRestorers.Count; i++)
            {
                try { ExternalConfigRestorers[i](); } catch { }
            }
        }

        public static void NotifyExternalConfigSaved(ModConfig savedConfig)
        {
            if (savedConfig == null)
                return;

            for (int i = 0; i < ExternalConfigSavedListeners.Count; i++)
            {
                try { ExternalConfigSavedListeners[i](savedConfig); } catch { }
            }
        }

        public static void Reset()
        {
            ConfigLoaded = false;
            ConfigRevision = 1u;

            // Reset all 32 config fields cleanly to their exact [DefaultValue] baselines
            DeviceProfile = DeviceProfileMode.Auto;
            ParticleProfile = ParticleProfileMode.Auto;
            HideDust = HideDustMode.Off;
            HideBackground = false;
            HideOtherPlayerProjectiles = false;
            OwnWeaponVisibility = 100;
            MinionVisibility = 100;
            ActiveOwnWeaponDrawAlpha = 1f;
            OwnWeaponEntityDrawHooksActive = false;
            DisableScreenshake = true;
            LightingOverride = LightingOverrideMode.Auto;
            LightingBrightness = 1f;

            DustLightingMode = DustLightingMode.Auto;
            LightingUpdateRate = LightingUpdateRateMode.Auto;
            GoreDetail = GoreDetailMode.Auto;
            EnvironmentDetail = EnvironmentDetailMode.Auto;
            BackgroundParallax = BackgroundParallaxMode.Auto;
            EffectResolutionScale = EffectResolutionScaleMode.Auto;
            NpcDebuffEffects = DebuffFxThrottleMode.Auto;
            ProjectileAfterimages = TrailAfterimageMode.Auto;
            CutCosmeticFiltersAndWeather = true;
            DisableBackgroundDuringBoss = false;
            OffscreenEntityCulling = true;
            ModBossVisualReduction = true;
            ActiveOverhaulSwordFx = OverhaulSwordFxMode.Vanilla;
            WeaponProjectileFxCap = ProjDensityCapMode.Auto;
            UniversalWeaponFx = UniversalWeaponFxMode.Auto;
            ActiveUniversalWeaponFx = UniversalWeaponFxMode.Off;
            OptimizeFargoSouls = true;
            HideCombatText = false;

            BossRenderTargetCadence = BossRtCadenceMode.Off;
            BossSkyMode = BossSkyDetailMode.Full;
            PreloadBossAssets = true;
            LuminanceShaders = LuminanceShaderMode.Keep;
            CullOffscreenBossLighting = true;
            ThrottleBossSoundSpam = true;
            BossProjectileFxCap = ProjDensityCapMode.Auto;
            FargoDirectTrails = true;
            EnableAdaptiveStressMode = true;
            EnableTargetedThrottling = true;
            AdaptiveFpsThreshold = 45;
            FrameSkipOverride = FrameSkipOverrideMode.Unchanged;
            FrameSkipAntiSpiral = false;
            AutoFixHighFpsMobileTileGlitches = false;
            YieldToMobilePerfSuite = true;
            CooperateWithMobilePerfSuite = true;
            ShowCompatibilityHints = true;

            MaxActiveDust = 260;
            MaxVanillaParticles = 60;
            MaxCalamityParticles = 100;
            MaxLuminanceParticles = 160;

            CwrMeleeSwingScopeDepth = 0;
            SuppressOtherPlayerProjFxDepth = 0;
            SuppressOtherPlayerAudioDepth = 0;
            _uiProbeFrame = 0u;
            _lastProbeUiOpen = false;
            _boundsValid = false;
            _hotCullValid = false;
            _lastHotCullHostileReady = false;
            _lastHotCullNpcReady = false;
            ActiveNpcCull = false;
            ActiveWormSegmentCull = false;
            ActiveItemCull = false;
            ActiveFriendlyProjCull = false;
            ActiveHostileProjCull = false;
            ActiveFriendlyProjDensityCap = 0;
            ActiveTotalFriendlyProjBudget = 0;
            ActiveFriendlyProjMinPerType = 0;
            ActiveHostileProjDensityCap = 0;
            ActiveWeaponTrailKeepLen = 0;
            AnyBossAlive = false;
            AdaptiveStressLevel = 0;
            MeasuredFps = 60f;
            MeasuredAllocMbPerSec = 0f;
            Array.Clear(TargetedBucketDelta, 0, TargetedBucketDelta.Length);
            ObservedUncappedFps = false;
            PendingFrameSkipApply = true;
            PendingHighFpsTileFix = true;
            PendingLightingSync = true;
            PendingGraphicsSync = true;
            PlatformDetected = false;
            RuntimeMajorVersion = 0;
            IsAndroid = false;
            IsIOS = false;
            IsMobileLauncher = false;
            IsLauncherUncapped = false;
            LauncherFrameRateCap = 60;
            IsDynamicResScaleEnabled = false;
            IsDecoupledWorldScaleEnabled = false;
            LauncherRenderResolutionPercent = 100;
            GlobalNpcItemSkippedAtLoad = false;
            BossAddLightHookLoaded = false;
            BossAddLightVec2Only = false;
            BossSoundHookLoaded = false;
            HideDustSpawnGuardActive = false;
            ProjPostDrawSkipHookLoaded = false;
            HasFargoSouls = false;
            FargoSoulsHooksInstalled = 0;
            FargoDirectTrailHookLoaded = false;
            HasMobilePerfSuite = false;
            MobilePerfConfigLoaded = false;
            MobilePerfConfigLive = false;
            MobilePerfOffscreenDust = true;
            MobilePerfOffscreenGore = true;
            MobilePerfOffscreenVisuals = true;
            MobilePerfThermalStepDown = true;
            MobilePerfThermalLightingStep = true;
            MobilePerfHotLoopPooling = true;
            MobilePerfTileBatching = true;
            MobilePerfModPackFixes = true;
            MobilePerfInterfaceListPerTick = true;
            MobilePerfBlurLightInBackground = true;
            MobilePerfHideOtherPlayersAttacks = false;
            MobilePerfLightingBudget = 1;
            MobilePerfDustBudget = 2000;
            HasPocketCalamityBossPatch = false;
            HasPocketWrathBossPatch = false;
            HasPocketFargoBossPatch = false;
            _abortedMobilePerfFeatures.Clear();
            _abortedMobilePerfFeaturesCache = Array.Empty<string>();
            AutoDetectedTier = DeviceProfileMode.Mobile;
            DetectedHardwareSummary = "Unknown";
            DetectedGpuFamily = GpuFamilyKind.Unknown;
            DetectedCpuTier = CpuTierKind.Unknown;
            DetectedRendererBackend = RendererBackendKind.Unknown;
            IsFillRateSensitiveGpu = false;
            IsHighDrawCallOverheadRenderer = false;
            IsWeakCpu = false;
            HasPerformanceFixes = false;
            HasHighFpsSupport = false;
            ExternalConfigUiOpen = false;
            _uiProbeFrame = 0u;
            _lastProbeUiOpen = false;
            ExternalConfigRestorers.Clear();
            ExternalConfigSavedListeners.Clear();
            ExternalConfigUiProbes.Clear();
            HasExternalCleanupMod = false;
            HasProjectilesBeGone = false;
            DetectedIncompatibleMods = Array.Empty<string>();
            DetectedRedundantMods = Array.Empty<string>();
            MitigatedHighFpsTileFlags = Array.Empty<string>();
            HighFpsIsEnabledGetter = null;
            HighFpsIsDustSuppressedGetter = null;
            DustMinX = DustMaxX = DustMinY = DustMaxY = 0f;
            NpcMinX = NpcMaxX = NpcMinY = NpcMaxY = 0f;
            ItemMinX = ItemMaxX = ItemMinY = ItemMaxY = 0f;
            ProjMinX = ProjMaxX = ProjMinY = ProjMaxY = 0f;
            HostileProjMinX = HostileProjMaxX = HostileProjMinY = HostileProjMaxY = 0f;
            LightMinTileX = LightMaxTileX = LightMinTileY = LightMaxTileY = 0;
        }
    }
}
