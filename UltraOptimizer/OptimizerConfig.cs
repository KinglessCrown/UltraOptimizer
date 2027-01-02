using System;
using System.ComponentModel;
using Terraria.ModLoader.Config;

namespace UltraOptimizer
{
    public enum DeviceProfileMode
    {
        Auto,
        VanillaBackend,
        VanillaBossBoost,
        Mobile,
        UltraLow,
        MaxFPS,
        FlagshipOrPC
    }

    public enum ParticleProfileMode
    {
        Auto,
        Least,
        Low,
        Balanced,
        High,
        Maximum,
        Custom
    }

    public enum HideDustMode
    {
        Off,
        BossOnly,
        Always
    }

    public enum EnvironmentDetailMode
    {
        Vanilla,
        Reduced,
        Minimal,
        Auto
    }

    public enum ProjDensityCapMode
    {
        Auto,
        Off,
        Light,
        Balanced,
        Strong,
        Minimal
    }

    public enum UniversalWeaponFxMode
    {
        Auto,
        Off,
        Light,
        Balanced,
        Strong,
        Minimal
    }

    public enum LuminanceShaderMode
    {
        Keep,
        SkipUnderStress,
        AlwaysSkip
    }

    public enum BackgroundParallaxMode
    {
        Auto,
        Vanilla,
        NoFarLayers,
        NoParallax,
        MinimalWithSun
    }

    public enum TrailAfterimageMode
    {
        Auto,
        Vanilla,
        Half,
        Minimal,
        Off
    }

    public enum DebuffFxThrottleMode
    {
        Auto,
        Vanilla,
        Reduced,
        Minimal
    }

    public enum LightingOverrideMode
    {
        Unchanged,
        Retro,
        Trippy,
        BossRetro,
        BossTrippy,
        Color,
        White,
        Auto,
        BossWhite
    }

    public enum DustLightingMode
    {
        Vanilla,
        DisableInBoss,
        DisableAlways,
        Auto
    }

    public enum BossRtCadenceMode
    {
        Off,
        Auto,
        Every2Frames,
        Every3Frames
    }

    public enum LightingUpdateRateMode
    {
        Auto,
        Full,
        Half,
        Third
    }

    public enum GoreDetailMode
    {
        Auto,
        Vanilla,
        Reduced,
        Off
    }

    public enum BossSkyDetailMode
    {
        Full,
        Reduced,
        Off
    }

    public enum EffectResolutionScaleMode
    {
        Auto,
        Full,
        Half,
        ThreeQuarter
    }

    public enum FrameSkipOverrideMode
    {
        Unchanged,
        On,
        Subtle,
        Off
    }

    public class UltraOptimizerConfig : ModConfig
    {
        public static UltraOptimizerConfig Instance { get; private set; }

        public override ConfigScope Mode => ConfigScope.ClientSide;

        internal static void ClearInstance()
        {
            Instance = null;
        }

        private void EnsureSubPages()
        {
            Visuals ??= new VisualsAndEnvironmentSettings();
            BossesAndAdvanced ??= new BossesAndAdvancedSettings();
            CustomParticles ??= new CustomParticleLimitsSettings();
        }

        public override void OnLoaded()
        {
            Instance = this;
            EnsureSubPages();
            OptimizerCache.SyncFromConfig(this);
            OptimizerCache.PendingFrameSkipApply = true;
            OptimizerCache.PendingHighFpsTileFix = true;
            OptimizerCache.PendingLightingSync = true;
            OptimizerCache.PendingGraphicsSync = true;
        }

        public override void OnChanged()
        {
            Instance = this;
            EnsureSubPages();

            bool frameSkipChanged = !OptimizerCache.ConfigLoaded ||
                BossesAndAdvanced.FrameSkipOverride != OptimizerCache.FrameSkipOverride ||
                BossesAndAdvanced.FrameSkipAntiSpiral != OptimizerCache.FrameSkipAntiSpiral;
            bool hfsTileFixChanged = !OptimizerCache.ConfigLoaded ||
                BossesAndAdvanced.AutoFixHighFpsMobileTileGlitches != OptimizerCache.AutoFixHighFpsMobileTileGlitches;
            bool lightingChanged = !OptimizerCache.ConfigLoaded ||
                LightingOverride != OptimizerCache.LightingOverride ||
                DeviceProfile != OptimizerCache.DeviceProfile ||
                BossesAndAdvanced.EnableAdaptiveStressMode != OptimizerCache.EnableAdaptiveStressMode ||
                BossesAndAdvanced.AdaptiveFpsThreshold != OptimizerCache.AdaptiveFpsThreshold;
            bool graphicsChanged = !OptimizerCache.ConfigLoaded ||
                HideBackground != OptimizerCache.HideBackground ||
                Visuals.DisableBackgroundDuringBoss != OptimizerCache.DisableBackgroundDuringBoss ||
                Visuals.CutCosmeticFiltersAndWeather != OptimizerCache.CutCosmeticFiltersAndWeather ||
                Visuals.EnvironmentDetail != OptimizerCache.EnvironmentDetail ||
                Visuals.BackgroundParallax != OptimizerCache.BackgroundParallax ||
                Visuals.EffectResolutionScale != OptimizerCache.EffectResolutionScale ||
                BossesAndAdvanced.BossSkyMode != OptimizerCache.BossSkyMode ||
                BossesAndAdvanced.EnableAdaptiveStressMode != OptimizerCache.EnableAdaptiveStressMode ||
                BossesAndAdvanced.EnableTargetedThrottling != OptimizerCache.EnableTargetedThrottling ||
                BossesAndAdvanced.AdaptiveFpsThreshold != OptimizerCache.AdaptiveFpsThreshold ||
                DisableScreenshake != OptimizerCache.DisableScreenshake ||
                DeviceProfile != OptimizerCache.DeviceProfile;

            bool hideCombatTextEnabled = Visuals.HideCombatText &&
                (!OptimizerCache.ConfigLoaded || !OptimizerCache.HideCombatText);

            OptimizerCache.SyncFromConfig(this);

            if (hideCombatTextEnabled)
                OptimizerCache.ClearActiveCombatText();

            if (frameSkipChanged)
                OptimizerCache.PendingFrameSkipApply = true;
            if (hfsTileFixChanged)
                OptimizerCache.PendingHighFpsTileFix = true;
            if (lightingChanged)
                OptimizerCache.PendingLightingSync = true;
            if (graphicsChanged)
                OptimizerCache.PendingGraphicsSync = true;
        }

        public override ModConfig Clone()
        {
            UltraOptimizerConfig clone = (UltraOptimizerConfig)base.Clone();
            EnsureSubPages();
            clone.Visuals = Visuals.Clone();
            clone.BossesAndAdvanced = BossesAndAdvanced.Clone();
            clone.CustomParticles = CustomParticles.Clone();
            return clone;
        }

        public override bool NeedsReload(ModConfig pendingConfig)
        {
            if (pendingConfig is not UltraOptimizerConfig next)
                return false;

            EnsureSubPages();
            next.EnsureSubPages();

            bool nextBossStormEligible = OptimizerCache.IsProfileBossStormEligible(next.DeviceProfile);
            bool profileNeedsBossHooksReload = !OptimizerCache.IsProfileBossStormEligible(DeviceProfile) &&
                nextBossStormEligible &&
                ((next.BossesAndAdvanced.CullOffscreenBossLighting && !OptimizerCache.BossAddLightHookLoaded) ||
                 (next.BossesAndAdvanced.ThrottleBossSoundSpam && !OptimizerCache.BossSoundHookLoaded));

            return profileNeedsBossHooksReload ||
                BossesAndAdvanced.BossRenderTargetCadence != next.BossesAndAdvanced.BossRenderTargetCadence ||
                BossesAndAdvanced.CullOffscreenBossLighting != next.BossesAndAdvanced.CullOffscreenBossLighting ||
                BossesAndAdvanced.ThrottleBossSoundSpam != next.BossesAndAdvanced.ThrottleBossSoundSpam ||
                BossesAndAdvanced.YieldToMobilePerfSuite != next.BossesAndAdvanced.YieldToMobilePerfSuite ||
                BossesAndAdvanced.YieldToPerformanceFixes != next.BossesAndAdvanced.YieldToPerformanceFixes;
        }

        [Header("QuickProfiles")]
        [DefaultValue(DeviceProfileMode.Auto)]
        public DeviceProfileMode DeviceProfile { get; set; } = DeviceProfileMode.Auto;

        [DefaultValue(ParticleProfileMode.Auto)]
        public ParticleProfileMode ParticleProfile { get; set; } = ParticleProfileMode.Auto;

        [DefaultValue(HideDustMode.Off)]
        public HideDustMode HideDust { get; set; } = HideDustMode.Off;

        [DefaultValue(false)]
        public bool HideBackground { get; set; } = false;

        [Header("ClarityAndLighting")]
        [DefaultValue(100)]
        [Range(0, 100)]
        [Increment(5)]
        [Slider]
        [SliderColor(120, 225, 255, 255)]
        public int OwnWeaponVisibility { get; set; } = 100;

        [DefaultValue(100)]
        [Range(0, 100)]
        [Increment(5)]
        [Slider]
        [SliderColor(175, 160, 255, 255)]
        public int MinionVisibility { get; set; } = 100;

        [DefaultValue(false)]
        public bool HideOtherPlayerProjectiles { get; set; } = false;

        [DefaultValue(true)]
        public bool DisableScreenshake { get; set; } = true;

        [DefaultValue(LightingOverrideMode.Auto)]
        public LightingOverrideMode LightingOverride { get; set; } = LightingOverrideMode.Auto;

        [DefaultValue(1f)]
        [Range(1f, 1.06f)]
        [Increment(0.01f)]
        [SliderColor(255, 220, 120, 255)]
        public float LightingBrightness { get; set; } = 1f;

        [Header("DetailedPages")]
        [SeparatePage]
        [BackgroundColor(55, 110, 110, 200)]
        public VisualsAndEnvironmentSettings Visuals { get; set; } = new();

        [SeparatePage]
        [BackgroundColor(115, 75, 120, 200)]
        public BossesAndAdvancedSettings BossesAndAdvanced { get; set; } = new();

        [SeparatePage]
        [BackgroundColor(120, 95, 55, 200)]
        public CustomParticleLimitsSettings CustomParticles { get; set; } = new();
    }

    public class VisualsAndEnvironmentSettings
    {
        [Header("$Mods.UltraOptimizer.Configs.Headers.VisualsAndWorld")]
        [DefaultValue(EnvironmentDetailMode.Auto)]
        public EnvironmentDetailMode EnvironmentDetail { get; set; } = EnvironmentDetailMode.Auto;

        [DefaultValue(BackgroundParallaxMode.Auto)]
        public BackgroundParallaxMode BackgroundParallax { get; set; } = BackgroundParallaxMode.Auto;

        [DefaultValue(EffectResolutionScaleMode.Auto)]
        public EffectResolutionScaleMode EffectResolutionScale { get; set; } = EffectResolutionScaleMode.Auto;

        [DefaultValue(LightingUpdateRateMode.Auto)]
        public LightingUpdateRateMode LightingUpdateRate { get; set; } = LightingUpdateRateMode.Auto;

        [DefaultValue(DustLightingMode.Auto)]
        public DustLightingMode DustLightingMode { get; set; } = DustLightingMode.Auto;

        [DefaultValue(GoreDetailMode.Auto)]
        public GoreDetailMode GoreDetail { get; set; } = GoreDetailMode.Auto;

        [DefaultValue(DebuffFxThrottleMode.Auto)]
        public DebuffFxThrottleMode NpcDebuffEffects { get; set; } = DebuffFxThrottleMode.Auto;

        [DefaultValue(true)]
        public bool CutCosmeticFiltersAndWeather { get; set; } = true;

        [DefaultValue(false)]
        public bool DisableBackgroundDuringBoss { get; set; } = false;

        [DefaultValue(true)]
        public bool OffscreenEntityCulling { get; set; } = true;

        [DefaultValue(false)]
        public bool HideCombatText { get; set; } = false;

        [DefaultValue(false)]
        public bool OptimizeStormAndRain { get; set; } = false;

        [DefaultValue(false)]
        public bool AggregateDamageNumbers { get; set; } = false;

        [Header("$Mods.UltraOptimizer.Configs.Headers.WeaponEffects")]
        [DefaultValue(UniversalWeaponFxMode.Auto)]
        public UniversalWeaponFxMode UniversalWeaponFx { get; set; } = UniversalWeaponFxMode.Auto;

        [DefaultValue(ProjDensityCapMode.Auto)]
        public ProjDensityCapMode WeaponProjectileFxCap { get; set; } = ProjDensityCapMode.Auto;

        [DefaultValue(TrailAfterimageMode.Auto)]
        public TrailAfterimageMode ProjectileAfterimages { get; set; } = TrailAfterimageMode.Auto;

        [Header("$Mods.UltraOptimizer.Configs.Headers.ModVisualIntegrations")]
        [DefaultValue(true)]
        public bool ModBossVisualReduction { get; set; } = true;

        [DefaultValue(true)]
        public bool OptimizeFargoSouls { get; set; } = true;

        internal VisualsAndEnvironmentSettings Clone() => (VisualsAndEnvironmentSettings)MemberwiseClone();

        public override bool Equals(object obj)
        {
            return obj is VisualsAndEnvironmentSettings o &&
                DustLightingMode == o.DustLightingMode &&
                LightingUpdateRate == o.LightingUpdateRate &&
                GoreDetail == o.GoreDetail &&
                EnvironmentDetail == o.EnvironmentDetail &&
                BackgroundParallax == o.BackgroundParallax &&
                EffectResolutionScale == o.EffectResolutionScale &&
                NpcDebuffEffects == o.NpcDebuffEffects &&
                CutCosmeticFiltersAndWeather == o.CutCosmeticFiltersAndWeather &&
                DisableBackgroundDuringBoss == o.DisableBackgroundDuringBoss &&
                OffscreenEntityCulling == o.OffscreenEntityCulling &&
                ModBossVisualReduction == o.ModBossVisualReduction &&
                WeaponProjectileFxCap == o.WeaponProjectileFxCap &&
                ProjectileAfterimages == o.ProjectileAfterimages &&
                UniversalWeaponFx == o.UniversalWeaponFx &&
                OptimizeFargoSouls == o.OptimizeFargoSouls &&
                HideCombatText == o.HideCombatText &&
                OptimizeStormAndRain == o.OptimizeStormAndRain &&
                AggregateDamageNumbers == o.AggregateDamageNumbers;
        }

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(DustLightingMode);
            hc.Add(LightingUpdateRate);
            hc.Add(GoreDetail);
            hc.Add(EnvironmentDetail);
            hc.Add(BackgroundParallax);
            hc.Add(EffectResolutionScale);
            hc.Add(NpcDebuffEffects);
            hc.Add(CutCosmeticFiltersAndWeather);
            hc.Add(DisableBackgroundDuringBoss);
            hc.Add(OffscreenEntityCulling);
            hc.Add(ModBossVisualReduction);
            hc.Add(WeaponProjectileFxCap);
            hc.Add(ProjectileAfterimages);
            hc.Add(UniversalWeaponFx);
            hc.Add(OptimizeFargoSouls);
            hc.Add(HideCombatText);
            hc.Add(OptimizeStormAndRain);
            hc.Add(AggregateDamageNumbers);
            return hc.ToHashCode();
        }
    }

    public class BossesAndAdvancedSettings
    {
        [Header("$Mods.UltraOptimizer.Configs.Headers.BossOptimizations")]
        [DefaultValue(ProjDensityCapMode.Auto)]
        public ProjDensityCapMode BossProjectileFxCap { get; set; } = ProjDensityCapMode.Auto;

        [DefaultValue(BossSkyDetailMode.Full)]
        public BossSkyDetailMode BossSkyMode { get; set; } = BossSkyDetailMode.Full;

        [DefaultValue(true)]
        public bool PreloadBossAssets { get; set; } = true;

        [DefaultValue(true)]
        public bool FargoDirectTrails { get; set; } = true;

        [DefaultValue(LuminanceShaderMode.Keep)]
        public LuminanceShaderMode LuminanceShaders { get; set; } = LuminanceShaderMode.Keep;

        [Header("$Mods.UltraOptimizer.Configs.Headers.BossHooksReload")]
        [DefaultValue(true)]
        [ReloadRequired]
        public bool CullOffscreenBossLighting { get; set; } = true;

        [DefaultValue(true)]
        [ReloadRequired]
        public bool ThrottleBossSoundSpam { get; set; } = true;

        [DefaultValue(BossRtCadenceMode.Off)]
        [ReloadRequired]
        public BossRtCadenceMode BossRenderTargetCadence { get; set; } = BossRtCadenceMode.Off;

        [Header("$Mods.UltraOptimizer.Configs.Headers.AdaptiveFpsSettings")]
        [DefaultValue(true)]
        public bool EnableAdaptiveStressMode { get; set; } = true;

        [DefaultValue(true)]
        public bool EnableTargetedThrottling { get; set; } = true;

        [DefaultValue(45)]
        [Range(20, 120)]
        public int AdaptiveFpsThreshold { get; set; } = 45;

        [Header("$Mods.UltraOptimizer.Configs.Headers.FramePacingAndCompat")]
        [DefaultValue(FrameSkipOverrideMode.Unchanged)]
        public FrameSkipOverrideMode FrameSkipOverride { get; set; } = FrameSkipOverrideMode.Unchanged;

        [DefaultValue(false)]
        public bool FrameSkipAntiSpiral { get; set; } = false;

        [DefaultValue(false)]
        public bool AutoFixHighFpsMobileTileGlitches { get; set; } = false;

        [DefaultValue(true)]
        [ReloadRequired]
        public bool YieldToMobilePerfSuite { get; set; } = true;

        [DefaultValue(true)]
        [ReloadRequired]
        public bool YieldToPerformanceFixes { get; set; } = true;

        [DefaultValue(true)]
        public bool ShowCompatibilityHints { get; set; } = true;

        internal BossesAndAdvancedSettings Clone() => (BossesAndAdvancedSettings)MemberwiseClone();

        public override bool Equals(object obj)
        {
            return obj is BossesAndAdvancedSettings o &&
                BossRenderTargetCadence == o.BossRenderTargetCadence &&
                BossSkyMode == o.BossSkyMode &&
                PreloadBossAssets == o.PreloadBossAssets &&
                LuminanceShaders == o.LuminanceShaders &&
                CullOffscreenBossLighting == o.CullOffscreenBossLighting &&
                ThrottleBossSoundSpam == o.ThrottleBossSoundSpam &&
                BossProjectileFxCap == o.BossProjectileFxCap &&
                FargoDirectTrails == o.FargoDirectTrails &&
                EnableAdaptiveStressMode == o.EnableAdaptiveStressMode &&
                EnableTargetedThrottling == o.EnableTargetedThrottling &&
                AdaptiveFpsThreshold == o.AdaptiveFpsThreshold &&
                FrameSkipOverride == o.FrameSkipOverride &&
                FrameSkipAntiSpiral == o.FrameSkipAntiSpiral &&
                AutoFixHighFpsMobileTileGlitches == o.AutoFixHighFpsMobileTileGlitches &&
                YieldToMobilePerfSuite == o.YieldToMobilePerfSuite &&
                YieldToPerformanceFixes == o.YieldToPerformanceFixes &&
                ShowCompatibilityHints == o.ShowCompatibilityHints;
        }

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(BossRenderTargetCadence);
            hc.Add(BossSkyMode);
            hc.Add(PreloadBossAssets);
            hc.Add(LuminanceShaders);
            hc.Add(CullOffscreenBossLighting);
            hc.Add(ThrottleBossSoundSpam);
            hc.Add(BossProjectileFxCap);
            hc.Add(FargoDirectTrails);
            hc.Add(EnableAdaptiveStressMode);
            hc.Add(EnableTargetedThrottling);
            hc.Add(AdaptiveFpsThreshold);
            hc.Add(FrameSkipOverride);
            hc.Add(FrameSkipAntiSpiral);
            hc.Add(AutoFixHighFpsMobileTileGlitches);
            hc.Add(YieldToMobilePerfSuite);
            hc.Add(YieldToPerformanceFixes);
            hc.Add(ShowCompatibilityHints);
            return hc.ToHashCode();
        }
    }

    public class CustomParticleLimitsSettings
    {
        [Header("$Mods.UltraOptimizer.Configs.Headers.CustomParticleLimits")]
        [DefaultValue(260)]
        [Range(0, 2000)]
        public int MaxActiveDust { get; set; } = 260;

        [DefaultValue(60)]
        [Range(0, 300)]
        public int MaxVanillaParticles { get; set; } = 60;

        [DefaultValue(100)]
        [Range(10, 500)]
        public int MaxCalamityParticles { get; set; } = 100;

        [DefaultValue(160)]
        [Range(20, 800)]
        public int MaxLuminanceParticles { get; set; } = 160;

        internal CustomParticleLimitsSettings Clone() => (CustomParticleLimitsSettings)MemberwiseClone();

        public override bool Equals(object obj)
        {
            return obj is CustomParticleLimitsSettings o &&
                MaxActiveDust == o.MaxActiveDust &&
                MaxVanillaParticles == o.MaxVanillaParticles &&
                MaxCalamityParticles == o.MaxCalamityParticles &&
                MaxLuminanceParticles == o.MaxLuminanceParticles;
        }

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(MaxActiveDust);
            hc.Add(MaxVanillaParticles);
            hc.Add(MaxCalamityParticles);
            hc.Add(MaxLuminanceParticles);
            return hc.ToHashCode();
        }
    }
}
