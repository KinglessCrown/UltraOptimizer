using System;
using System.Globalization;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace UltraOptimizer.Commands
{
    /// <summary>
    /// Client-side quick toggle command (/uo and /ou) for instant profile switching,
    /// particle density, Hide Dust (with 24-ID weapon whitelist), background toggle,
    /// screenshake toggle, projectile visibility, lighting/brightness, and live status.
    /// </summary>
    public class UltraOptimizerCommand : ModCommand
    {
        public override CommandType Type => CommandType.Chat;
        public override string Command => "uo";
        public override string Usage => "/uo <help | profile | particles | swingfx | weaponcap | bosscap | bosssky | effectres | preload | targeted | hotspots | patches | ab <feature|suite|stop> | fargo | fargotrails | dust | bossdust | gore | bg | shake | combattext | dmgmerge | storm | light | lightrate | bright | bosslight | bosssound | antispiral | ownvis <0-100> | minionvis <0-100> | otherproj | status>";
        public override string Description => $"Quick runtime toggles and help for UltraOptimizer {GetVersionTag()}.";

        internal static string GetVersionTag()
        {
            Mod mod = ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>();
            Version v = mod?.Version;
            if (v == null)
                return "v5.1.1.1";
            bool isBeta = mod.DisplayName != null && mod.DisplayName.Contains("Beta", StringComparison.OrdinalIgnoreCase);
            return isBeta ? $"v{v} Beta" : $"v{v}";
        }

        private static readonly Color AccentColor = new(110, 235, 200);
        private static readonly Color HelpLineColor = new(220, 240, 235);
        private static readonly Color HintColor = new(165, 195, 210);
        private static readonly Color WarnColor = new(255, 120, 85);

        public override void Action(CommandCaller caller, string input, string[] args)
        {
            Execute(caller, "uo", args);
        }

        internal static void Execute(CommandCaller caller, string prefix, string[] args)
        {
            if (args == null || args.Length == 0)
            {
                ReplyHelp(caller, prefix);
                return;
            }

            string sub = args[0].ToLowerInvariant();

            switch (sub)
            {
                case "help":
                case "?":
                case "h":
                case "commands":
                case "list":
                {
                    ReplyHelp(caller, prefix);
                    break;
                }

                case "light":
                case "lighting":
                {
                    LightingOverrideMode next;
                    if (args.Length < 2)
                    {
                        next = CycleLightingMode(OptimizerCache.LightingOverride);
                    }
                    else if (!TryParseLightingMode(args[1], out next))
                    {
                        caller.Reply("[UltraOptimizer] Invalid lighting mode. Use auto, off (unchanged), color, white, retro, trippy, bosswhite, bossretro, or bosstrippy.", Color.OrangeRed);
                        return;
                    }

                    OptimizerCache.LightingOverride = next;
                    OptimizerCache.BumpConfigRevision();
                    OptimizerCache.PendingLightingSync = true;

                    caller.Reply(
                        $"[UltraOptimizer] Lighting override set to {next} (effective: {OptimizerCache.EffectiveLightingOverride}; restores your original lighting automatically on world exit/unload).",
                        AccentColor);
                    break;
                }

                case "bright":
                case "brightness":
                case "gamma":
                {
                    if (args.Length < 2)
                    {
                        float nextBright = OptimizerCache.LightingBrightness switch
                        {
                            < 1.015f => 1.02f,
                            < 1.025f => 1.03f,
                            < 1.045f => 1.05f,
                            < 1.055f => 1.06f,
                            _ => 1.00f
                        };
                        OptimizerCache.LightingBrightness = nextBright;
                        caller.Reply($"[UltraOptimizer] Ambient lighting brightness set to {nextBright:0.00}x (1.00 = vanilla, 1.03 = Night Vision, 1.06 = max safe).", AccentColor);
                        break;
                    }

                    if (float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedBright) && float.IsFinite(parsedBright))
                    {
                        float clamped = Math.Clamp(parsedBright, 1f, 1.06f);
                        OptimizerCache.LightingBrightness = clamped;
                        caller.Reply($"[UltraOptimizer] Ambient lighting brightness set to {clamped:0.00}x.", AccentColor);
                    }
                    else
                    {
                        caller.Reply("[UltraOptimizer] Invalid brightness. Use a number from 1.00 to 1.06 (e.g. /uo bright 1.03).", Color.OrangeRed);
                    }
                    break;
                }

                case "particles":
                case "particle":
                case "p":
                {
                    if (args.Length < 2)
                    {
                        ParticleProfileMode nextP = OptimizerCache.ParticleProfile switch
                        {
                            ParticleProfileMode.Auto => ParticleProfileMode.Least,
                            ParticleProfileMode.Least => ParticleProfileMode.Low,
                            ParticleProfileMode.Low => ParticleProfileMode.Balanced,
                            ParticleProfileMode.Balanced => ParticleProfileMode.High,
                            ParticleProfileMode.High => ParticleProfileMode.Maximum,
                            ParticleProfileMode.Maximum => ParticleProfileMode.Custom,
                            _ => ParticleProfileMode.Auto
                        };
                        OptimizerCache.ParticleProfile = nextP;
                        OptimizerCache.BumpConfigRevision();
                        caller.Reply($"[UltraOptimizer] Particle profile set to {nextP} (Effective: {OptimizerCache.EffectiveParticleProfile}).", AccentColor);
                        break;
                    }

                    if (!TryParseParticleProfile(args[1], out ParticleProfileMode ppMode))
                    {
                        caller.Reply("[UltraOptimizer] Invalid particle profile. Use auto, least, low, balanced, high, max (maximum), or custom.", Color.OrangeRed);
                        return;
                    }

                    OptimizerCache.ParticleProfile = ppMode;
                    OptimizerCache.BumpConfigRevision();
                    caller.Reply($"[UltraOptimizer] Particle profile set to {ppMode} (Effective: {OptimizerCache.EffectiveParticleProfile}).", AccentColor);
                    break;
                }

                case "bg":
                case "background":
                {
                    bool next = !OptimizerCache.HideBackground;
                    OptimizerCache.HideBackground = next;
                    OptimizerCache.PendingGraphicsSync = true;
                    string hfsNote = (next && OptimizerCache.ShouldYieldBackgroundDisable)
                        ? " (yielded while HighFPSSupport Motion Smoothing is active)"
                        : string.Empty;
                    caller.Reply(
                        next
                            ? $"[UltraOptimizer] Hide Background set to ON{hfsNote}."
                            : "[UltraOptimizer] Hide Background turned OFF (background restored).",
                        AccentColor);
                    break;
                }

                case "combattext":
                case "ct":
                case "numbers":
                case "dmgtext":
                {
                    if (args.Length >= 2)
                    {
                        string v = args[1].Trim().ToLowerInvariant();
                        if (v == "on" || v == "hide" || v == "true" || v == "1")
                            OptimizerCache.HideCombatText = true;
                        else if (v == "off" || v == "show" || v == "false" || v == "0")
                            OptimizerCache.HideCombatText = false;
                        else
                        {
                            caller.Reply("[UltraOptimizer] Use /uo combattext [on|off] (or no arg to toggle).", Color.OrangeRed);
                            return;
                        }
                    }
                    else
                    {
                        OptimizerCache.HideCombatText = !OptimizerCache.HideCombatText;
                    }

                    if (OptimizerCache.HideCombatText)
                        OptimizerCache.ClearActiveCombatText();

                    caller.Reply(
                        $"[UltraOptimizer] Hide Combat Text is now {(OptimizerCache.HideCombatText ? "ON (damage numbers hidden)" : "OFF (normal combat text)")}.",
                        Color.LightGreen);
                    break;
                }

                case "dmgmerge":
                case "mergetext":
                case "aggregatedmg":
                case "aggdmg":
                {
                    if (args.Length >= 2)
                    {
                        string v = args[1].Trim().ToLowerInvariant();
                        if (v == "on" || v == "true" || v == "1")
                            OptimizerCache.AggregateDamageNumbers = true;
                        else if (v == "off" || v == "false" || v == "0")
                            OptimizerCache.AggregateDamageNumbers = false;
                        else
                        {
                            caller.Reply($"[UltraOptimizer] Use /{prefix} dmgmerge [on|off] (or no arg to toggle).", Color.OrangeRed);
                            return;
                        }
                    }
                    else
                    {
                        OptimizerCache.AggregateDamageNumbers = !OptimizerCache.AggregateDamageNumbers;
                    }

                    OptimizerCache.BumpConfigRevision();
                    caller.Reply(
                        $"[UltraOptimizer] Merge Rapid Damage Numbers is now {(OptimizerCache.AggregateDamageNumbers ? "ON (bucketed non-crit sum)" : "OFF (normal damage popups)")}.",
                        Color.LightGreen);
                    break;
                }

                case "storm":
                case "rain":
                case "lightning":
                {
                    if (args.Length >= 2)
                    {
                        string v = args[1].Trim().ToLowerInvariant();
                        if (v == "on" || v == "true" || v == "1")
                            OptimizerCache.OptimizeStormAndRain = true;
                        else if (v == "off" || v == "false" || v == "0")
                            OptimizerCache.OptimizeStormAndRain = false;
                        else
                        {
                            caller.Reply($"[UltraOptimizer] Use /{prefix} storm [on|off] (or no arg to toggle).", Color.OrangeRed);
                            return;
                        }
                    }
                    else
                    {
                        OptimizerCache.OptimizeStormAndRain = !OptimizerCache.OptimizeStormAndRain;
                    }

                    OptimizerCache.BumpConfigRevision();
                    caller.Reply(
                        $"[UltraOptimizer] Smooth Lightning & Trim Off-Screen Rain is now {(OptimizerCache.OptimizeStormAndRain ? "ON" : "OFF (vanilla rain & lightning)")}.",
                        Color.LightGreen);
                    break;
                }

                case "shake":
                case "screenshake":
                {
                    bool next = !OptimizerCache.DisableScreenshake;
                    OptimizerCache.DisableScreenshake = next;
                    OptimizerCache.BumpConfigRevision();
                    OptimizerCache.PendingGraphicsSync = true;
                    caller.Reply(
                        next
                            ? "[UltraOptimizer] Mod Screenshake disabled across supported mods."
                            : "[UltraOptimizer] Mod Screenshake restored to your mod settings.",
                        AccentColor);
                    break;
                }

                case "dust":
                {
                    HideDustMode next;
                    if (args.Length < 2)
                    {
                        next = OptimizerCache.HideDust switch
                        {
                            HideDustMode.Off => HideDustMode.BossOnly,
                            HideDustMode.BossOnly => HideDustMode.Always,
                            _ => HideDustMode.Off
                        };
                    }
                    else if (!TryParseHideDustMode(args[1], out next))
                    {
                        caller.Reply("[UltraOptimizer] Invalid dust mode. Use off, boss (bossonly), or always.", Color.OrangeRed);
                        return;
                    }

                    OptimizerCache.HideDust = next;
                    OptimizerCache.BumpConfigRevision();
                    caller.Reply(
                        next == HideDustMode.Off
                            ? "[UltraOptimizer] Hide Dust turned OFF (normal caps restored)."
                            : $"[UltraOptimizer] Hide Dust set to {next} (24 essential weapon dusts preserved).",
                        AccentColor);
                    break;
                }

                case "bossdust":
                {
                    HideDustMode next = OptimizerCache.HideDust == HideDustMode.BossOnly
                        ? HideDustMode.Off
                        : HideDustMode.BossOnly;
                    OptimizerCache.HideDust = next;
                    OptimizerCache.BumpConfigRevision();

                    caller.Reply(
                        next == HideDustMode.BossOnly
                            ? "[UltraOptimizer] Hide Dust set to BossOnly (24 essential weapon dusts preserved)."
                            : "[UltraOptimizer] Hide Dust turned OFF.",
                        AccentColor);
                    break;
                }

                case "proj":
                case "projmode":
                {
                    if (args.Length < 2)
                    {
                        caller.Reply($"[UltraOptimizer] Use /{prefix} ownvis <0-100> for your own weapons and /{prefix} otherproj [on|off] for other players' weapons (or /{prefix} proj <0|1|2>).", AccentColor);
                        return;
                    }

                    string pArg = args[1].Trim().ToLowerInvariant();
                    if (pArg is "0" or "all")
                    {
                        OptimizerCache.OwnWeaponVisibility = 100;
                        OptimizerCache.HideOtherPlayerProjectiles = false;
                        OptimizerCache.BumpConfigRevision();
                        caller.Reply("[UltraOptimizer] All player weapons visible (OwnVis=100%, HideOtherProj=OFF).", AccentColor);
                    }
                    else if (pArg is "1" or "own" or "hostileandown")
                    {
                        OptimizerCache.OwnWeaponVisibility = 100;
                        OptimizerCache.HideOtherPlayerProjectiles = true;
                        OptimizerCache.BumpConfigRevision();
                        caller.Reply("[UltraOptimizer] Hiding other players' weapons/FX/audio (OwnVis=100%, HideOtherProj=ON).", AccentColor);
                    }
                    else if (pArg is "2" or "hostile" or "hostileonly")
                    {
                        OptimizerCache.OwnWeaponVisibility = 0;
                        OptimizerCache.HideOtherPlayerProjectiles = true;
                        OptimizerCache.BumpConfigRevision();
                        caller.Reply("[UltraOptimizer] Hiding all player weapons while keeping boss attacks visible (OwnVis=0%, HideOtherProj=ON).", AccentColor);
                    }
                    else
                    {
                        caller.Reply($"[UltraOptimizer] Use /{prefix} ownvis <0-100> or /{prefix} otherproj [on|off] (or /{prefix} proj 0|1|2).", Color.OrangeRed);
                    }
                    break;
                }

                case "ownvis":
                case "ownweapon":
                case "myvis":
                case "wpnvis":
                {
                    int nextVis;
                    if (args.Length < 2)
                    {
                        nextVis = OptimizerCache.OwnWeaponVisibility switch
                        {
                            >= 100 => 50,
                            >= 50 => 25,
                            >= 25 => 0,
                            _ => 100
                        };
                    }
                    else
                    {
                        string raw = args[1].Trim().TrimEnd('%');
                        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                        {
                            caller.Reply($"[UltraOptimizer] Invalid visibility. Use /{prefix} ownvis <0-100> (e.g. 100 = normal, 50 = half fade, 0 = hidden).", Color.OrangeRed);
                            return;
                        }
                        nextVis = Math.Clamp(parsed, 0, 100);
                    }

                    OptimizerCache.OwnWeaponVisibility = nextVis;
                    OptimizerCache.BumpConfigRevision();
                    string visDesc = nextVis >= 100 ? "full normal visibility" : (nextVis == 0 ? "hidden" : $"{nextVis}% faded");
                    caller.Reply($"[UltraOptimizer] Own Weapon Visibility set to {nextVis}% ({visDesc}; minions have /{prefix} minionvis; pets, hooks & revive auras stay visible).", AccentColor);
                    break;
                }

                case "minionvis":
                case "minions":
                case "summonvis":
                case "sentryvis":
                {
                    int nextVis;
                    if (args.Length < 2)
                    {
                        nextVis = OptimizerCache.MinionVisibility switch
                        {
                            >= 100 => 50,
                            >= 50 => 25,
                            >= 25 => 0,
                            _ => 100
                        };
                    }
                    else
                    {
                        string raw = args[1].Trim().TrimEnd('%');
                        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                        {
                            caller.Reply($"[UltraOptimizer] Invalid visibility. Use /{prefix} minionvis <0-100> (e.g. 100 = normal, 50 = half fade, 0 = hidden).", Color.OrangeRed);
                            return;
                        }
                        nextVis = Math.Clamp(parsed, 0, 100);
                    }

                    OptimizerCache.MinionVisibility = nextVis;
                    OptimizerCache.BumpConfigRevision();
                    string visDesc = nextVis >= 100 ? "full normal visibility" : (nextVis == 0 ? "hidden" : $"{nextVis}% faded");
                    caller.Reply($"[UltraOptimizer] Minion & Sentry Visibility set to {nextVis}% ({visDesc}; weapons stay at {OptimizerCache.OwnWeaponVisibility}%).", AccentColor);
                    break;
                }

                case "lightrate":
                case "lightingrate":
                case "tilelight":
                {
                    LightingUpdateRateMode nextRate;
                    if (args.Length < 2)
                    {
                        nextRate = OptimizerCache.LightingUpdateRate switch
                        {
                            LightingUpdateRateMode.Auto => LightingUpdateRateMode.Full,
                            LightingUpdateRateMode.Full => LightingUpdateRateMode.Half,
                            LightingUpdateRateMode.Half => LightingUpdateRateMode.Third,
                            _ => LightingUpdateRateMode.Auto
                        };
                    }
                    else if (!TryParseLightingUpdateRate(args[1], out nextRate))
                    {
                        caller.Reply($"[UltraOptimizer] Invalid lighting update rate. Use /{prefix} lightrate <auto|full|half|third>.", Color.OrangeRed);
                        return;
                    }

                    OptimizerCache.LightingUpdateRate = nextRate;
                    OptimizerCache.BumpConfigRevision();
                    string mpsNote = OptimizerCache.ShouldYieldMobilePerfLightingCadence
                        ? " (yielded to MobilePerfSuite)"
                        : string.Empty;
                    caller.Reply(
                        $"[UltraOptimizer] Tile Lighting Update Rate set to {nextRate} (effective: {OptimizerCache.EffectiveLightingUpdateRate}{mpsNote}).",
                        AccentColor);
                    break;
                }

                case "gore":
                case "gibs":
                case "goredetail":
                {
                    GoreDetailMode nextGore;
                    if (args.Length < 2)
                    {
                        nextGore = OptimizerCache.GoreDetail switch
                        {
                            GoreDetailMode.Auto => GoreDetailMode.Vanilla,
                            GoreDetailMode.Vanilla => GoreDetailMode.Reduced,
                            GoreDetailMode.Reduced => GoreDetailMode.Off,
                            _ => GoreDetailMode.Auto
                        };
                    }
                    else if (!TryParseGoreDetail(args[1], out nextGore))
                    {
                        caller.Reply($"[UltraOptimizer] Invalid gore detail. Use /{prefix} gore <auto|vanilla|reduced|off>.", Color.OrangeRed);
                        return;
                    }

                    OptimizerCache.GoreDetail = nextGore;
                    OptimizerCache.BumpConfigRevision();
                    caller.Reply(
                        $"[UltraOptimizer] Gore & Gibs Detail set to {nextGore} (effective: {OptimizerCache.EffectiveGoreDetail}).",
                        AccentColor);
                    break;
                }

                case "bosssky":
                case "bossskies":
                case "sky":
                {
                    BossSkyDetailMode nextSky;
                    if (args.Length < 2)
                    {
                        nextSky = OptimizerCache.BossSkyMode switch
                        {
                            BossSkyDetailMode.Full => BossSkyDetailMode.Reduced,
                            BossSkyDetailMode.Reduced => BossSkyDetailMode.Off,
                            _ => BossSkyDetailMode.Full
                        };
                    }
                    else if (!TryParseBossSkyMode(args[1], out nextSky))
                    {
                        caller.Reply($"[UltraOptimizer] Invalid boss sky mode. Use /{prefix} bosssky <full|reduced|off>.", Color.OrangeRed);
                        return;
                    }

                    OptimizerCache.BossSkyMode = nextSky;
                    OptimizerCache.BumpConfigRevision();
                    OptimizerCache.PendingGraphicsSync = true;
                    string skyDesc = nextSky switch
                    {
                        BossSkyDetailMode.Reduced => "half-rate SkyManager.Update (zero flicker)",
                        BossSkyDetailMode.Off => "modded boss CustomSkies disabled (calm biome skies kept)",
                        _ => "all boss skies untouched"
                    };
                    caller.Reply(
                        $"[UltraOptimizer] Modded Boss Sky Shaders set to {nextSky} ({skyDesc}).",
                        AccentColor);
                    break;
                }

                case "effectres":
                case "halfres":
                case "rtscale":
                {
                    EffectResolutionScaleMode nextRes;
                    if (args.Length < 2)
                    {
                        nextRes = OptimizerCache.EffectResolutionScale switch
                        {
                            EffectResolutionScaleMode.Auto => EffectResolutionScaleMode.ThreeQuarter,
                            EffectResolutionScaleMode.ThreeQuarter => EffectResolutionScaleMode.Half,
                            EffectResolutionScaleMode.Half => EffectResolutionScaleMode.Full,
                            _ => EffectResolutionScaleMode.Auto
                        };
                    }
                    else if (!TryParseEffectResScale(args[1], out nextRes))
                    {
                        caller.Reply($"[UltraOptimizer] Invalid effect resolution. Use /{prefix} effectres <auto|full|75|half>.", Color.OrangeRed);
                        return;
                    }

                    OptimizerCache.EffectResolutionScale = nextRes;
                    OptimizerCache.BumpConfigRevision();
                    OptimizerCache.PendingGraphicsSync = true;
                    string drsNote = (OptimizerCache.IsDynamicResScaleEnabled || OptimizerCache.IsDecoupledWorldScaleEnabled)
                        ? " (yielded to tML Pocket DRS/DecoupledWorldScale)"
                        : string.Empty;
                    caller.Reply(
                        $"[UltraOptimizer] Screen Shader Effect Resolution set to {nextRes} (effective: {OptimizerCache.EffectiveEffectResolutionScale}{drsNote}).",
                        AccentColor);
                    break;
                }

                case "preload":
                case "bosspreload":
                {
                    bool next;
                    if (args.Length >= 2)
                    {
                        string v = args[1].Trim().ToLowerInvariant();
                        if (v is "on" or "true" or "1") next = true;
                        else if (v is "off" or "false" or "0") next = false;
                        else
                        {
                            caller.Reply($"[UltraOptimizer] Use: /{prefix} preload [on|off]", Color.OrangeRed);
                            return;
                        }
                    }
                    else
                    {
                        next = !OptimizerCache.PreloadBossAssets;
                    }

                    OptimizerCache.PreloadBossAssets = next;
                    OptimizerCache.BumpConfigRevision();
                    int preloadedTexCount = global::UltraOptimizer.Systems.BossPreloadSystem.PreloadedTexturesCount;
                    int warmedShaderCount = global::UltraOptimizer.Systems.BossPreloadSystem.WarmedShadersCount;
                    caller.Reply(
                        $"[UltraOptimizer] Boss Texture & Shader Preloading: {(next ? "ON" : "OFF")} (preloaded tex={preloadedTexCount}, shaders={warmedShaderCount}).",
                        next ? Color.LightGreen : Color.Yellow);
                    break;
                }

                case "targeted":
                case "smartthrottle":
                case "throttle":
                {
                    bool next;
                    if (args.Length >= 2)
                    {
                        string v = args[1].Trim().ToLowerInvariant();
                        if (v is "on" or "true" or "1") next = true;
                        else if (v is "off" or "false" or "0") next = false;
                        else
                        {
                            caller.Reply($"[UltraOptimizer] Use: /{prefix} targeted [on|off]", Color.OrangeRed);
                            return;
                        }
                    }
                    else
                    {
                        next = !OptimizerCache.EnableTargetedThrottling;
                    }

                    OptimizerCache.EnableTargetedThrottling = next;
                    OptimizerCache.BumpConfigRevision();
                    OptimizerCache.RefreshHotCullFlags();
                    caller.Reply(
                        $"[UltraOptimizer] Targeted Bottleneck Throttling: {(next ? "ON (slowest cosmetic bucket throttled first)" : "OFF (uniform Adaptive FPS scaling)")}.",
                        next ? Color.LightGreen : Color.Yellow);
                    break;
                }

                case "hotspots":
                case "hotspot":
                case "buckets":
                case "churn":
                {
                    caller.Reply(global::UltraOptimizer.Systems.TargetedThrottleSystem.FormatHotspotsSummary(), AccentColor);
                    break;
                }

                case "patches":
                case "patchhealth":
                case "health":
                {
                    caller.Reply(PatchHealthRegistry.FormatSummary(), AccentColor);
                    break;
                }

                case "ab":
                case "bench":
                case "abtest":
                {
                    if (args.Length < 2)
                    {
                        caller.Reply(
                            $"[UltraOptimizer AB] Usage: /{prefix} ab <feature|suite|stop> [secsPerPhase] (features: parallax, afterimages, debuff, lightrate, gore, bosssky, effectres, dustlight, hidedust, swingfx, weaponcap, fargotrails, lumshaders, storm, dmgmerge, cull).",
                            AccentColor);
                        return;
                    }

                    string target = args[1].Trim().ToLowerInvariant();
                    if (target is "stop" or "cancel" or "off")
                    {
                        caller.Reply(global::UltraOptimizer.Systems.BenchmarkAndAbSystem.StopUser(), AccentColor);
                        return;
                    }

                    double secs = 5.0;
                    if (args.Length >= 3 && double.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedSecs) && double.IsFinite(parsedSecs))
                        secs = parsedSecs;

                    string abReply;
                    bool ok = target is "suite" or "all"
                        ? global::UltraOptimizer.Systems.BenchmarkAndAbSystem.StartSuite(secs, out abReply)
                        : global::UltraOptimizer.Systems.BenchmarkAndAbSystem.StartSingle(target, secs, out abReply);
                    caller.Reply(abReply, ok ? Color.LightGreen : Color.OrangeRed);
                    break;
                }

                case "otherproj":
                case "otherplayers":
                case "teammateproj":
                {
                    bool next;
                    if (args.Length >= 2)
                    {
                        string v = args[1].ToLowerInvariant();
                        if (v is "on" or "hide" or "true" or "1") next = true;
                        else if (v is "off" or "show" or "false" or "0") next = false;
                        else
                        {
                            caller.Reply($"[UltraOptimizer] Use: /{prefix} otherproj [on|off]", Color.OrangeRed);
                            return;
                        }
                    }
                    else
                    {
                        next = !OptimizerCache.HideOtherPlayerProjectiles;
                    }

                    OptimizerCache.HideOtherPlayerProjectiles = next;
                    OptimizerCache.BumpConfigRevision();
                    caller.Reply(
                        next
                            ? "[UltraOptimizer] Hide Other Players' Weapons, Particles & Audio: ON (your own, hostile, world projectiles, bobbers & revive auras stay untouched)."
                            : "[UltraOptimizer] Hide Other Players' Weapons, Particles & Audio: OFF.",
                        next ? Color.LightGreen : Color.Yellow);
                    break;
                }

                case "swordfx":
                case "sword":
                case "swords":
                {
                    caller.Reply(
                        $"[UltraOptimizer] Calamity Overhaul Sword FX now activates automatically with your Performance Profile and Weapon Trail & Swing FX (effective: {OptimizerCache.EffectiveOverhaulSwordFx}). Use /{prefix} swingfx to adjust.",
                        AccentColor);
                    break;
                }

                case "swingfx":
                case "weaponfx":
                {
                    UniversalWeaponFxMode next;
                    if (args.Length < 2)
                    {
                        next = OptimizerCache.UniversalWeaponFx switch
                        {
                            UniversalWeaponFxMode.Auto => UniversalWeaponFxMode.Off,
                            UniversalWeaponFxMode.Off => UniversalWeaponFxMode.Light,
                            UniversalWeaponFxMode.Light => UniversalWeaponFxMode.Balanced,
                            UniversalWeaponFxMode.Balanced => UniversalWeaponFxMode.Strong,
                            UniversalWeaponFxMode.Strong => UniversalWeaponFxMode.Minimal,
                            _ => UniversalWeaponFxMode.Auto
                        };
                    }
                    else if (!TryParseUniversalWeaponFx(args[1], out next))
                    {
                        caller.Reply($"[UltraOptimizer] Use: /{prefix} swingfx <auto|off|light|balanced|strong|minimal>", Color.OrangeRed);
                        return;
                    }

                    OptimizerCache.UniversalWeaponFx = next;
                    OptimizerCache.BumpConfigRevision();
                    OptimizerCache.RefreshHotCullFlags();
                    string dustCut = OptimizerCache.ActiveUniversalWeaponFx switch
                    {
                        UniversalWeaponFxMode.Light => "-20%",
                        UniversalWeaponFxMode.Balanced => "-35%",
                        UniversalWeaponFxMode.Strong => "-55%",
                        UniversalWeaponFxMode.Minimal => "-75%",
                        _ => "0%"
                    };
                    string note = OptimizerCache.ActiveUniversalWeaponFx != UniversalWeaponFxMode.Off
                        ? $"trailLen={OptimizerCache.ActiveWeaponTrailKeepLen}, swingDust={dustCut}"
                        : "full quality (Off)";
                    caller.Reply(
                        $"[UltraOptimizer] Weapon Trail & Swing FX set to {next} (effective: {OptimizerCache.ActiveUniversalWeaponFx}; {note}).",
                        Color.LightGreen);
                    break;
                }

                case "weaponcap":
                case "projcap":
                case "fxcap":
                {
                    ProjDensityCapMode next;
                    if (args.Length < 2)
                    {
                        next = OptimizerCache.WeaponProjectileFxCap switch
                        {
                            ProjDensityCapMode.Auto => ProjDensityCapMode.Off,
                            ProjDensityCapMode.Off => ProjDensityCapMode.Light,
                            ProjDensityCapMode.Light => ProjDensityCapMode.Balanced,
                            ProjDensityCapMode.Balanced => ProjDensityCapMode.Strong,
                            ProjDensityCapMode.Strong => ProjDensityCapMode.Minimal,
                            _ => ProjDensityCapMode.Auto
                        };
                    }
                    else if (!TryParseProjDensityCap(args[1], out next))
                    {
                        caller.Reply($"[UltraOptimizer] Use: /{prefix} weaponcap <auto|off|light|balanced|strong|minimal>", Color.OrangeRed);
                        return;
                    }

                    OptimizerCache.WeaponProjectileFxCap = next;
                    OptimizerCache.BumpConfigRevision();
                    OptimizerCache.RefreshHotCullFlags();
                    string capsText = OptimizerCache.ActiveFriendlyProjDensityCap > 0
                        ? $"{OptimizerCache.ActiveFriendlyProjDensityCap}/type, {OptimizerCache.ActiveTotalFriendlyProjBudget} total, min {OptimizerCache.ActiveFriendlyProjMinPerType}/type (stable rank + PostDrawSkip)"
                        : "uncapped";
                    caller.Reply(
                        $"[UltraOptimizer] Friendly Projectile Draw Cap set to {next} (effective: {OptimizerCache.EffectiveWeaponProjectileFxCap}; {capsText}).",
                        Color.LightGreen);
                    break;
                }

                case "bosscap":
                case "bossprojcap":
                {
                    ProjDensityCapMode next;
                    if (args.Length < 2)
                    {
                        next = OptimizerCache.BossProjectileFxCap switch
                        {
                            ProjDensityCapMode.Auto => ProjDensityCapMode.Off,
                            ProjDensityCapMode.Off => ProjDensityCapMode.Light,
                            ProjDensityCapMode.Light => ProjDensityCapMode.Balanced,
                            ProjDensityCapMode.Balanced => ProjDensityCapMode.Strong,
                            ProjDensityCapMode.Strong => ProjDensityCapMode.Minimal,
                            _ => ProjDensityCapMode.Auto
                        };
                    }
                    else if (!TryParseProjDensityCap(args[1], out next))
                    {
                        caller.Reply($"[UltraOptimizer] Use: /{prefix} bosscap <auto|off|light|balanced|strong|minimal>", Color.OrangeRed);
                        return;
                    }

                    OptimizerCache.BossProjectileFxCap = next;
                    OptimizerCache.BumpConfigRevision();
                    OptimizerCache.RefreshHotCullFlags();
                    ProjDensityCapMode effBoss = OptimizerCache.EffectiveBossProjectileFxCap;
                    string bossNote = effBoss == ProjDensityCapMode.Off
                        ? "uncapped"
                        : (OptimizerCache.AnyBossAlive
                            ? $"{OptimizerCache.ActiveHostileProjDensityCap}/type far clutter (>320px; beams & close threats protected)"
                            : $"armed ({effBoss} when boss spawns)");
                    caller.Reply(
                        $"[UltraOptimizer] Boss Projectile Draw Cap set to {next} (effective: {effBoss}; {bossNote}).",
                        Color.LightGreen);
                    break;
                }

                case "fargo":
                case "fargosouls":
                {
                    bool next;
                    if (args.Length >= 2)
                    {
                        string v = args[1].ToLowerInvariant();
                        if (v is "on" or "true" or "1") next = true;
                        else if (v is "off" or "false" or "0") next = false;
                        else
                        {
                            caller.Reply($"[UltraOptimizer] Use: /{prefix} fargo [on|off]", Color.OrangeRed);
                            return;
                        }
                    }
                    else
                    {
                        next = !OptimizerCache.OptimizeFargoSouls;
                    }

                    OptimizerCache.OptimizeFargoSouls = next;
                    OptimizerCache.BumpConfigRevision();
                    string fargoNote = !OptimizerCache.HasFargoSouls
                        ? " (FargowiltasSouls is not loaded)"
                        : (next ? $" ({OptimizerCache.FargoSoulsHooksInstalled} hooks active)" : " (all Fargo hooks bypassed live)");
                    caller.Reply(
                        $"[UltraOptimizer] Optimize Fargo's Souls FX: {(next ? "ON" : "OFF")}{fargoNote}.",
                        next ? Color.LightGreen : Color.Yellow);
                    break;
                }

                case "fargotrails":
                case "fargobeams":
                {
                    bool next;
                    if (args.Length >= 2)
                    {
                        string v = args[1].ToLowerInvariant();
                        if (v is "on" or "true" or "1") next = true;
                        else if (v is "off" or "false" or "0") next = false;
                        else
                        {
                            caller.Reply($"[UltraOptimizer] Use: /{prefix} fargotrails [on|off]", Color.OrangeRed);
                            return;
                        }
                    }
                    else
                    {
                        next = !OptimizerCache.FargoDirectTrails;
                    }

                    OptimizerCache.FargoDirectTrails = next;
                    OptimizerCache.BumpConfigRevision();
                    string trailNote = !OptimizerCache.HasFargoSouls
                        ? " (FargowiltasSouls not loaded)"
                        : (next && !OptimizerCache.IsBossStormProfileEligible
                            ? $" (bypassed on {OptimizerCache.EffectiveProfileLabel} profile)"
                            : (next ? " (direct draw active - 0 per-beam RT switches)" : " (using vanilla pixelated RT trails)"));
                    caller.Reply(
                        $"[UltraOptimizer] Fargo's Souls Direct Deathrays: {(next ? "ON" : "OFF")}{trailNote}.",
                        next && OptimizerCache.IsBossStormProfileEligible ? Color.LightGreen : Color.Yellow);
                    break;
                }

                case "profile":
                case "mode":
                {
                    if (args.Length < 2)
                    {
                        caller.Reply(
                            $"[UltraOptimizer] Profile={OptimizerCache.DeviceProfile} (Effective={OptimizerCache.EffectiveProfileLabel}, Detected={OptimizerCache.DetectedHardwareSummary}). Use: /{prefix} profile <auto|vanilla|bossboost|mobile|low|max|pc>",
                            AccentColor);
                        return;
                    }

                    if (!TryParseProfile(args[1], out DeviceProfileMode pMode))
                    {
                        caller.Reply("[UltraOptimizer] Invalid profile. Use auto, vanilla, bossboost, mobile, low (ultralow), max (maxfps), or pc (flagship).", Color.OrangeRed);
                        return;
                    }

                    OptimizerCache.DeviceProfile = pMode;
                    OptimizerCache.BumpConfigRevision();
                    OptimizerCache.PendingGraphicsSync = true;
                    OptimizerCache.PendingLightingSync = true;
                    OptimizerCache.PendingFrameSkipApply = true;
                    OptimizerCache.RefreshHotCullFlags();
                    caller.Reply(
                        $"[UltraOptimizer] Device profile set to {pMode} (Effective: {OptimizerCache.EffectiveProfileLabel}).",
                        AccentColor);
                    break;
                }

                case "bosslight":
                case "addlight":
                {
                    bool next;
                    if (args.Length >= 2)
                    {
                        string v = args[1].ToLowerInvariant();
                        if (v is "on" or "true" or "1") next = true;
                        else if (v is "off" or "false" or "0") next = false;
                        else
                        {
                            caller.Reply($"[UltraOptimizer] Use: /{prefix} bosslight [on|off]", Color.OrangeRed);
                            return;
                        }
                    }
                    else
                    {
                        next = !OptimizerCache.CullOffscreenBossLighting;
                    }

                    OptimizerCache.CullOffscreenBossLighting = next;
                    OptimizerCache.BumpConfigRevision();
                    if (next && !OptimizerCache.IsBossStormProfileEligible)
                    {
                        caller.Reply(
                            $"[UltraOptimizer] Boss Lighting Guard is automatically skipped on {OptimizerCache.EffectiveProfileLabel} profile (high-end/vanilla stays untouched).",
                            Color.Yellow);
                    }
                    else if (next && !OptimizerCache.BossAddLightHookLoaded)
                    {
                        caller.Reply(
                            "[UltraOptimizer] Boss Lighting Guard set to ON, but its hook was skipped at load time. Switch to a Mobile/UltraLow/MaxFPS/BossBoost profile in Mod Config and reload mods to attach it.",
                            WarnColor);
                    }
                    else
                    {
                        string modeLabel = OptimizerCache.BossAddLightVec2Only ? "Vector2 MPS-safe" : "Tile";
                        caller.Reply(
                            $"[UltraOptimizer] Boss Lighting Guard: {(next ? $"ON ({modeLabel})" : "OFF (bypassed live; disable in Mod Config + reload to unhook)")}.",
                            next ? Color.LightGreen : Color.Yellow);
                    }
                    break;
                }

                case "bosssound":
                case "sound":
                {
                    bool next;
                    if (args.Length >= 2)
                    {
                        string v = args[1].ToLowerInvariant();
                        if (v is "on" or "true" or "1") next = true;
                        else if (v is "off" or "false" or "0") next = false;
                        else
                        {
                            caller.Reply($"[UltraOptimizer] Use: /{prefix} bosssound [on|off]", Color.OrangeRed);
                            return;
                        }
                    }
                    else
                    {
                        next = !OptimizerCache.ThrottleBossSoundSpam;
                    }

                    OptimizerCache.ThrottleBossSoundSpam = next;
                    OptimizerCache.BumpConfigRevision();
                    if (next && !OptimizerCache.IsBossStormProfileEligible)
                    {
                        caller.Reply(
                            $"[UltraOptimizer] Boss Sound Spam Throttle is automatically skipped on {OptimizerCache.EffectiveProfileLabel} profile (high-end/vanilla stays untouched).",
                            Color.Yellow);
                    }
                    else if (next && !OptimizerCache.BossSoundHookLoaded)
                    {
                        caller.Reply(
                            "[UltraOptimizer] Boss Sound Spam Throttle set to ON, but its hook was skipped at load time. Switch to a Mobile/UltraLow/MaxFPS/BossBoost profile in Mod Config and reload mods to attach it.",
                            WarnColor);
                    }
                    else
                    {
                        caller.Reply(
                            $"[UltraOptimizer] Boss Sound Spam Throttle: {(next ? "ON" : "OFF (bypassed live; disable in Mod Config + reload to unhook)")}.",
                            next ? Color.LightGreen : Color.Yellow);
                    }
                    break;
                }

                case "antispiral":
                case "frameskipspiral":
                {
                    bool next;
                    if (args.Length >= 2)
                    {
                        string v = args[1].ToLowerInvariant();
                        if (v is "on" or "true" or "1") next = true;
                        else if (v is "off" or "false" or "0") next = false;
                        else
                        {
                            caller.Reply($"[UltraOptimizer] Use: /{prefix} antispiral [on|off]", Color.OrangeRed);
                            return;
                        }
                    }
                    else
                    {
                        next = !OptimizerCache.FrameSkipAntiSpiral;
                    }

                    OptimizerCache.FrameSkipAntiSpiral = next;
                    OptimizerCache.PendingFrameSkipApply = true;
                    OptimizerCache.BumpConfigRevision();
                    bool yieldedHfs = OptimizerCache.AutoYieldToOtherOptimizers &&
                        OptimizerCache.HasHighFpsSupport &&
                        OptimizerCache.IsHighFpsMotionSmoothingActive();
                    bool yieldedUncap = OptimizerCache.IsLauncherUncapped;
                    string spiralNote = !next
                        ? "OFF"
                        : (yieldedHfs
                            ? "ON (yielded to High FPS Support - already seamless)"
                            : (yieldedUncap
                                ? "ON (yielded to launcher high-FPS pacing - already seamless)"
                                : "ON (seamless low-FPS slowdown active; no back-and-forth Frame Skip switching)"));
                    caller.Reply(
                        $"[UltraOptimizer] Smooth Low-FPS Slowdown: {spiralNote}.",
                        next ? Color.LightGreen : Color.Yellow);
                    break;
                }

                case "status":
                {
                    string dustState = OptimizerCache.ShouldHideAllDust
                        ? $"HIDDEN ({OptimizerCache.HideDust})"
                        : (OptimizerCache.ShouldYieldMobilePerfDust
                            ? "Yielded(MPS)"
                            : ((OptimizerCache.ShouldBypassParticlesForCalmPC || OptimizerCache.IsMaximumParticles) ? "Vanilla (Uncapped)" : $"{Main.maxDustToDraw} cap"));
                    string hfsState = OptimizerCache.HasHighFpsSupport
                        ? (OptimizerCache.IsHighFpsMotionSmoothingActive() ? "ON" : "Loaded")
                        : (OptimizerCache.IsLauncherUncapped ? "LauncherUncap" : "No");
                    string rtState = OptimizerCache.RuntimeMajorVersion > 0 ? $" | .NET{OptimizerCache.RuntimeMajorVersion}" : string.Empty;
                    string mpsState = OptimizerCache.HasMobilePerfSuite
                        ? (OptimizerCache.ShouldCooperateWithMobilePerf ? " | MPS=Coop" : " | MPS=Override")
                        : string.Empty;
                    int statusPreloadedTex = global::UltraOptimizer.Systems.BossPreloadSystem.PreloadedTexturesCount;
                    int statusWarmedShaders = global::UltraOptimizer.Systems.BossPreloadSystem.WarmedShadersCount;
                    string cpuMhzTag = OptimizerCache.DetectedCpuMaxMhz > 0 ? $"@{OptimizerCache.DetectedCpuMaxMhz}MHz" : string.Empty;
                    string ramTag = OptimizerCache.DetectedPhysicalRamGiB > 0.1f ? $"/{OptimizerCache.DetectedPhysicalRamGiB:0.0}GiB" : string.Empty;
                    string modsTag = OptimizerCache.DetectedTotalModCount > 0
                        ? $" | Mods={OptimizerCache.DetectedTotalModCount}(heavy={OptimizerCache.DetectedHeavyModCount})"
                        : string.Empty;
                    caller.Reply(
                        $"[UltraOptimizer] Profile={OptimizerCache.EffectiveProfileLabel} ({OptimizerCache.DeviceProfile}, {OptimizerCache.DetectedHardwareSummary}) | HW={OptimizerCache.DetectedGpuFamily}/{OptimizerCache.DetectedCpuTier}{cpuMhzTag}{ramTag}/{OptimizerCache.DetectedRendererBackend}{modsTag} | Particles={OptimizerCache.EffectiveParticleProfile}({OptimizerCache.ParticleProfile}) | FPS~{OptimizerCache.MeasuredFps:0} | Alloc~{OptimizerCache.MeasuredAllocMbPerSec:0.1}MB/s | Stress={OptimizerCache.AdaptiveStressLabel}/Tier={OptimizerCache.EffectiveProfileQualityTier} | Targeted={(OptimizerCache.EnableTargetedThrottling ? "ON" : "OFF")} | Boss={(OptimizerCache.AnyBossAlive ? "YES" : "NO")} | Light={Lighting.Mode}({OptimizerCache.EffectiveLightingOverride}/{OptimizerCache.LightingOverride}, Rate={OptimizerCache.EffectiveLightingUpdateRate}({OptimizerCache.LightingUpdateRate}), {OptimizerCache.LightingBrightness:0.00}x, DustLight={OptimizerCache.EffectiveDustLightingMode}({OptimizerCache.DustLightingMode}), Env={OptimizerCache.EffectiveEnvironmentDetail}, Gore={OptimizerCache.EffectiveGoreDetail}({OptimizerCache.GoreDetail})) | BGParallax={OptimizerCache.EffectiveBackgroundParallax}({OptimizerCache.BackgroundParallax}) | EffectRes={OptimizerCache.EffectiveEffectResolutionScale}({OptimizerCache.EffectResolutionScale}) | BossSky={OptimizerCache.EffectiveBossSkyMode} | Preload={(OptimizerCache.PreloadBossAssets ? "ON" : "OFF")}({statusPreloadedTex}t/{statusWarmedShaders}s) | Afterimages={OptimizerCache.EffectiveProjectileAfterimages}({OptimizerCache.ProjectileAfterimages}) | DebuffFX={OptimizerCache.EffectiveNpcDebuffEffects}({OptimizerCache.NpcDebuffEffects}) | HideDust={OptimizerCache.HideDust} ({dustState}) | HideBG={(OptimizerCache.HideBackground ? "ON" : "OFF")} | HideCT={(OptimizerCache.HideCombatText ? "ON" : "OFF")} | DmgMerge={(OptimizerCache.AggregateDamageNumbers ? "ON" : "OFF")} | Storm={(OptimizerCache.OptimizeStormAndRain ? "ON" : "OFF")} | BossRT={OptimizerCache.GetEffectiveBossRtCadence()}x | OwnVis={OptimizerCache.OwnWeaponVisibility}% | MinionVis={OptimizerCache.MinionVisibility}% | HideOtherProj={(OptimizerCache.HideOtherPlayerProjectiles ? "ON" : "OFF")} | WormCull={(OptimizerCache.ActiveWormSegmentCull ? "ON" : "OFF")} | HFS={hfsState}{rtState}{mpsState}",
                        AccentColor);

                    string mpsDetected = OptimizerCache.HasMobilePerfSuite ? "YES" : "NO";
                    string mpsAbort = OptimizerCache.IsMobilePerfAbortActive ? "YES" : "NO";
                    string mpsOverride = OptimizerCache.IsMobilePerfOverrideEnabled ? "ON" : "OFF";
                    string drsState = OptimizerCache.IsDynamicResScaleEnabled ? "ON" : "OFF";
                    string decoupledState = OptimizerCache.IsDecoupledWorldScaleEnabled ? "ON" : "OFF";
                    string globalsState = OptimizerCache.GlobalNpcItemSkippedAtLoad ? "Skipped(NPC,Item)" : "Active";
                    string skippedProfileTag = OptimizerCache.EffectiveIsFlagshipOrPC ? "Off(HighEnd)" : "Off(Vanilla)";
                    string bossLightState = !OptimizerCache.CullOffscreenBossLighting
                        ? "OFF"
                        : (!OptimizerCache.IsBossStormProfileEligible
                            ? skippedProfileTag
                            : (OptimizerCache.BossAddLightHookLoaded ? (OptimizerCache.BossAddLightVec2Only ? "ON(Vec2)" : "ON(Tile)") : "ReloadReq"));
                    string bossSoundState = !OptimizerCache.ThrottleBossSoundSpam
                        ? "OFF"
                        : (!OptimizerCache.IsBossStormProfileEligible
                            ? skippedProfileTag
                            : (OptimizerCache.BossSoundHookLoaded ? "ON" : "ReloadReq"));
                    string hideDustGuardState = !OptimizerCache.IsBossStormProfileEligible
                        ? skippedProfileTag
                        : (OptimizerCache.HideDustSpawnGuardActive ? "SpawnGuard" : "SweepOnly");
                    string antiSpiralState = !OptimizerCache.FrameSkipAntiSpiral
                        ? "OFF"
                        : ((OptimizerCache.AutoYieldToOtherOptimizers && OptimizerCache.HasHighFpsSupport && OptimizerCache.IsHighFpsMotionSmoothingActive())
                            ? "Yielded(HFS)"
                            : (OptimizerCache.IsLauncherUncapped ? "Yielded(Uncap)" : "ON(Smooth)"));
                    string wpnCapState = OptimizerCache.ActiveFriendlyProjDensityCap > 0
                        ? $"{OptimizerCache.EffectiveWeaponProjectileFxCap}({OptimizerCache.ActiveFriendlyProjDensityCap}/{OptimizerCache.ActiveTotalFriendlyProjBudget})"
                        : "OFF";
                    ProjDensityCapMode effBossCap = OptimizerCache.EffectiveBossProjectileFxCap;
                    string bossCapState = effBossCap == ProjDensityCapMode.Off
                        ? "OFF"
                        : (OptimizerCache.AnyBossAlive ? $"{effBossCap}({OptimizerCache.ActiveHostileProjDensityCap})" : $"{effBossCap}(Boss)");
                    string swingFxState = OptimizerCache.ActiveUniversalWeaponFx != UniversalWeaponFxMode.Off
                        ? $"{OptimizerCache.ActiveUniversalWeaponFx}(Trail:{OptimizerCache.ActiveWeaponTrailKeepLen})"
                        : "OFF";
                    string fargoState = !OptimizerCache.HasFargoSouls
                        ? "NoMod"
                        : (!OptimizerCache.OptimizeFargoSouls
                            ? "OFF"
                            : $"ON({OptimizerCache.FargoSoulsHooksInstalled}h,Trails={(OptimizerCache.ShouldUseFargoDirectTrails && OptimizerCache.FargoDirectTrailHookLoaded ? "Direct" : "VanillaRT")})");
                    string[] abortedList = OptimizerCache.AbortedMobilePerfFeatures;
                    string abortedText = abortedList.Length > 0 ? string.Join(", ", abortedList) : "None";
                    caller.Reply(
                        $"[UltraOptimizer {GetVersionTag()}] MobilePerfSuite: Detected={mpsDetected} | Abort={mpsAbort} | Override={mpsOverride} | DRS={drsState} | Decoupled={decoupledState} | Globals={globalsState} | BossLight={bossLightState} | BossSound={bossSoundState} | HideDustGuard={hideDustGuardState} | AntiSpiral={antiSpiralState} | WpnCap={wpnCapState} | BossCap={bossCapState} | SwingFX={swingFxState} | PostSkip={(OptimizerCache.ProjPostDrawSkipHookLoaded ? "ON" : "OFF")} | Fargo={fargoState} | Aborted=[{abortedText}]",
                        AccentColor);

                    if (OptimizerCache.HasMobilePerfSuite && OptimizerCache.IsMobilePerfOverrideEnabled)
                    {
                        caller.Reply(
                            "[UltraOptimizer] WARNING - MobilePerfSuite override is ON (YieldToMobilePerfSuite=Off): running both optimizers can cause double optimization, visual glitches, or conflicts.",
                            WarnColor);
                    }

                    if (OptimizerCache.HasPerformanceFixes && !OptimizerCache.YieldToPerformanceFixes)
                    {
                        caller.Reply(
                            "[UltraOptimizer] WARNING - PerformanceFixes override is ON (YieldToPerformanceFixes=Off): running both optimizers can cause double optimization, visual glitches, or conflicts.",
                            WarnColor);
                    }

                    if (OptimizerCache.DetectedIncompatibleMods.Length > 0)
                    {
                        caller.Reply(
                            $"[UltraOptimizer] WARNING - Incompatible mod(s) active: {string.Join(", ", OptimizerCache.DetectedIncompatibleMods)} (disable for best FPS).",
                            WarnColor);
                    }
                    break;
                }

                default:
                    caller.Reply($"[UltraOptimizer] Unknown option '{args[0]}'. Type /{prefix} help to list all commands.", Color.OrangeRed);
                    break;
            }
        }

        private static void ReplyHelp(CommandCaller caller, string prefix)
        {
            string other = prefix == "uo" ? "ou" : "uo";
            string header = $"[UltraOptimizer {GetVersionTag()}] Commands (both /{prefix} and /{other} work):";
            caller.Reply(header, AccentColor);
            caller.Reply($"  /{prefix} help - Show this command list", HelpLineColor);
            caller.Reply($"  /{prefix} profile <auto|vanilla|bossboost|mobile|low|max|pc> - Switch Performance Profile", HelpLineColor);
            caller.Reply($"  /{prefix} particles [auto|least|low|balanced|high|max|custom] - Switch Particle Quality", HelpLineColor);
            caller.Reply($"  /{prefix} swingfx [auto|off|light|balanced|strong|minimal] - Weapon Trail & Swing FX (6 tiers)", HelpLineColor);
            caller.Reply($"  /{prefix} weaponcap [auto|off|light|balanced|strong|minimal] - Friendly Projectile Draw Cap (separate from boss)", HelpLineColor);
            caller.Reply($"  /{prefix} bosscap [auto|off|light|balanced|strong|minimal] - Boss Projectile Draw Cap (>320px clutter only)", HelpLineColor);
            caller.Reply($"  /{prefix} bosssky [full|reduced|off] - Modded Boss Sky Shaders (full=normal, reduced=half-rate, off=disable)", HelpLineColor);
            caller.Reply($"  /{prefix} effectres [auto|full|75|half] - Screen Shader Effect Resolution (Auto=100% sharp, 75%, or 50%)", HelpLineColor);
            caller.Reply($"  /{prefix} preload [on|off] - Toggle budgeted Boss Texture & Shader Preloading", HelpLineColor);
            caller.Reply($"  /{prefix} targeted [on|off] - Toggle Targeted Bottleneck Throttling (slowest cosmetic bucket first)", HelpLineColor);
            caller.Reply($"  /{prefix} hotspots - Show live 6-bucket cosmetic pressure, active targeted deltas & Alloc MB/s", HelpLineColor);
            caller.Reply($"  /{prefix} patches - Show self-disabling mod patch health (Active / Yielded / AutoDisabled / Tripped)", HelpLineColor);
            caller.Reply($"  /{prefix} ab <feature|suite|stop> [secs] - Built-in ABBA A/B benchmark (1% Low FPS & Alloc MB/s diff)", HelpLineColor);
            caller.Reply($"  /{prefix} fargo [on|off] - Live toggle Optimize Fargo's Souls FX", HelpLineColor);
            caller.Reply($"  /{prefix} fargotrails [on|off] - Live toggle Fargo's Souls Direct Deathrays (0 RT switches)", HelpLineColor);
            caller.Reply($"  /{prefix} dust [off|boss|always] - Cycle or set Hide Dust (preserves 24 essential weapon dusts)", HelpLineColor);
            caller.Reply($"  /{prefix} bossdust - Quick toggle Hide Dust during boss fights", HelpLineColor);
            caller.Reply($"  /{prefix} gore [auto|vanilla|reduced|off] - Set Gore & Gibs Detail", HelpLineColor);
            caller.Reply($"  /{prefix} bg - Toggle Hide Parallax Background ON/OFF (off by default)", HelpLineColor);
            caller.Reply($"  /{prefix} shake - Toggle Disable Mod Screenshake ON/OFF", HelpLineColor);
            caller.Reply($"  /{prefix} combattext [on|off] - Toggle Hide Damage & Combat Text", HelpLineColor);
            caller.Reply($"  /{prefix} dmgmerge [on|off] - Toggle Merge Rapid Damage Numbers (non-crit bucketed sum)", HelpLineColor);
            caller.Reply($"  /{prefix} storm [on|off] - Toggle Smooth Lightning & Trim Off-Screen Rain", HelpLineColor);
            caller.Reply($"  /{prefix} light [auto|off|color|white|retro|trippy|bosswhite|bossretro|bosstrippy] - Set Lighting Style Override", HelpLineColor);
            caller.Reply($"  /{prefix} lightrate [auto|full|half|third] - Set Tile Lighting Update Rate (60Hz/30Hz/20Hz)", HelpLineColor);
            caller.Reply($"  /{prefix} bright [1.00-1.06] - Cycle or set Ambient Brightness Boost (1.03 = Night Vision)", HelpLineColor);
            caller.Reply($"  /{prefix} bosslight [on|off] - Toggle Boss Lighting Guard (culls off-screen & caps boss light storms)", HelpLineColor);
            caller.Reply($"  /{prefix} bosssound [on|off] - Toggle Boss Sound Spam Throttle (caps one-shot boss audio bursts)", HelpLineColor);
            caller.Reply($"  /{prefix} antispiral [on|off] - Toggle Smooth Low-FPS Slowdown (seamless slowdown below 60 FPS, no mode ping-pong)", HelpLineColor);
            caller.Reply($"  /{prefix} ownvis [0-100] - Set your own weapon visibility percentage (100=normal, 0=hidden)", HelpLineColor);
            caller.Reply($"  /{prefix} minionvis [0-100] - Set your own minion & sentry visibility percentage (100=normal, 0=hidden)", HelpLineColor);
            caller.Reply($"  /{prefix} otherproj [on|off] - Toggle Hide Other Players' Weapons, Particles & Audio", HelpLineColor);
            caller.Reply($"  /{prefix} status - Show live FPS, Alloc MB/s, profile, hardware, targeted throttling, MobilePerfSuite & HFS status", HelpLineColor);
            caller.Reply("  Tip: Chat commands apply live for this session; open Mod Config -> UltraOptimizer Settings to save permanently.", HintColor);
        }

        private static LightingOverrideMode CycleLightingMode(LightingOverrideMode current)
        {
            return current switch
            {
                LightingOverrideMode.Auto => LightingOverrideMode.Unchanged,
                LightingOverrideMode.Unchanged => LightingOverrideMode.Color,
                LightingOverrideMode.Color => LightingOverrideMode.White,
                LightingOverrideMode.White => LightingOverrideMode.Retro,
                LightingOverrideMode.Retro => LightingOverrideMode.Trippy,
                LightingOverrideMode.Trippy => LightingOverrideMode.BossWhite,
                LightingOverrideMode.BossWhite => LightingOverrideMode.BossRetro,
                LightingOverrideMode.BossRetro => LightingOverrideMode.BossTrippy,
                _ => LightingOverrideMode.Auto
            };
        }

        private static bool TryParseLightingMode(string arg, out LightingOverrideMode mode)
        {
            switch (arg.ToLowerInvariant())
            {
                case "0":
                case "off":
                case "none":
                case "unchanged":
                case "vanilla":
                    mode = LightingOverrideMode.Unchanged;
                    return true;
                case "auto":
                case "default":
                case "7":
                    mode = LightingOverrideMode.Auto;
                    return true;
                case "1":
                case "retro":
                    mode = LightingOverrideMode.Retro;
                    return true;
                case "2":
                case "trippy":
                    mode = LightingOverrideMode.Trippy;
                    return true;
                case "3":
                case "bossretro":
                case "boss-retro":
                case "boss_retro":
                    mode = LightingOverrideMode.BossRetro;
                    return true;
                case "4":
                case "bosstrippy":
                case "boss-trippy":
                case "boss_trippy":
                    mode = LightingOverrideMode.BossTrippy;
                    return true;
                case "5":
                case "color":
                case "colour":
                    mode = LightingOverrideMode.Color;
                    return true;
                case "6":
                case "white":
                    mode = LightingOverrideMode.White;
                    return true;
                case "8":
                case "bosswhite":
                case "boss-white":
                case "boss_white":
                    mode = LightingOverrideMode.BossWhite;
                    return true;
                default:
                    mode = LightingOverrideMode.Unchanged;
                    return false;
            }
        }

        private static bool TryParseHideDustMode(string arg, out HideDustMode mode)
        {
            switch (arg.ToLowerInvariant())
            {
                case "0":
                case "off":
                case "none":
                case "false":
                    mode = HideDustMode.Off;
                    return true;
                case "1":
                case "boss":
                case "bossonly":
                case "boss-only":
                    mode = HideDustMode.BossOnly;
                    return true;
                case "2":
                case "always":
                case "on":
                case "all":
                case "hide":
                case "true":
                    mode = HideDustMode.Always;
                    return true;
                default:
                    mode = HideDustMode.Off;
                    return false;
            }
        }

        private static bool TryParseProfile(string arg, out DeviceProfileMode mode)
        {
            switch (arg.ToLowerInvariant())
            {
                case "auto":
                    mode = DeviceProfileMode.Auto;
                    return true;
                case "max":
                case "maxfps":
                case "max-fps":
                case "x9d":
                case "honorx9d":
                    mode = DeviceProfileMode.MaxFPS;
                    return true;
                case "low":
                case "ultralow":
                case "ultra-low":
                case "potato":
                case "weak":
                    mode = DeviceProfileMode.UltraLow;
                    return true;
                case "mobile":
                case "mid":
                    mode = DeviceProfileMode.Mobile;
                    return true;
                case "pc":
                case "flagship":
                case "flagshiporpc":
                case "desktop":
                    mode = DeviceProfileMode.FlagshipOrPC;
                    return true;
                case "vanilla":
                case "backend":
                case "vanillabackend":
                case "vanilla-backend":
                case "lossless":
                    mode = DeviceProfileMode.VanillaBackend;
                    return true;
                case "bossboost":
                case "vanillaboss":
                case "vanillabossboost":
                case "vanilla-boss":
                case "boss-boost":
                    mode = DeviceProfileMode.VanillaBossBoost;
                    return true;
                default:
                    mode = DeviceProfileMode.Auto;
                    return false;
            }
        }

        private static bool TryParseUniversalWeaponFx(string arg, out UniversalWeaponFxMode mode)
        {
            switch (arg.Trim().ToLowerInvariant())
            {
                case "auto":
                case "default":
                    mode = UniversalWeaponFxMode.Auto;
                    return true;
                case "off":
                case "vanilla":
                case "full":
                case "0":
                    mode = UniversalWeaponFxMode.Off;
                    return true;
                case "light":
                case "high":
                case "subtle":
                case "1":
                    mode = UniversalWeaponFxMode.Light;
                    return true;
                case "balanced":
                case "med":
                case "medium":
                case "reduced":
                case "2":
                    mode = UniversalWeaponFxMode.Balanced;
                    return true;
                case "strong":
                case "low":
                case "heavy":
                case "3":
                    mode = UniversalWeaponFxMode.Strong;
                    return true;
                case "minimal":
                case "min":
                case "strict":
                case "maxfps":
                case "4":
                    mode = UniversalWeaponFxMode.Minimal;
                    return true;
                default:
                    mode = UniversalWeaponFxMode.Auto;
                    return false;
            }
        }

        private static bool TryParseProjDensityCap(string arg, out ProjDensityCapMode mode)
        {
            switch (arg.Trim().ToLowerInvariant())
            {
                case "auto":
                case "default":
                    mode = ProjDensityCapMode.Auto;
                    return true;
                case "off":
                case "vanilla":
                case "full":
                case "0":
                    mode = ProjDensityCapMode.Off;
                    return true;
                case "light":
                case "high":
                case "1":
                    mode = ProjDensityCapMode.Light;
                    return true;
                case "balanced":
                case "med":
                case "medium":
                case "2":
                    mode = ProjDensityCapMode.Balanced;
                    return true;
                case "strong":
                case "low":
                case "3":
                    mode = ProjDensityCapMode.Strong;
                    return true;
                case "minimal":
                case "min":
                case "strict":
                case "maxfps":
                case "4":
                    mode = ProjDensityCapMode.Minimal;
                    return true;
                default:
                    mode = ProjDensityCapMode.Auto;
                    return false;
            }
        }

        private static bool TryParseParticleProfile(string arg, out ParticleProfileMode mode)
        {
            switch (arg.ToLowerInvariant())
            {
                case "auto":
                    mode = ParticleProfileMode.Auto;
                    return true;
                case "least":
                case "min":
                case "minimum":
                case "tiny":
                    mode = ParticleProfileMode.Least;
                    return true;
                case "low":
                    mode = ParticleProfileMode.Low;
                    return true;
                case "balanced":
                case "mid":
                case "med":
                case "medium":
                case "default":
                    mode = ParticleProfileMode.Balanced;
                    return true;
                case "high":
                    mode = ParticleProfileMode.High;
                    return true;
                case "max":
                case "maximum":
                case "full":
                case "uncapped":
                case "vanilla":
                    mode = ParticleProfileMode.Maximum;
                    return true;
                case "custom":
                case "manual":
                    mode = ParticleProfileMode.Custom;
                    return true;
                default:
                    mode = ParticleProfileMode.Auto;
                    return false;
            }
        }

        private static bool TryParseLightingUpdateRate(string arg, out LightingUpdateRateMode mode)
        {
            switch (arg.Trim().ToLowerInvariant())
            {
                case "auto":
                case "default":
                    mode = LightingUpdateRateMode.Auto;
                    return true;
                case "full":
                case "vanilla":
                case "60":
                case "60hz":
                case "1":
                    mode = LightingUpdateRateMode.Full;
                    return true;
                case "half":
                case "30":
                case "30hz":
                case "2":
                    mode = LightingUpdateRateMode.Half;
                    return true;
                case "third":
                case "20":
                case "20hz":
                case "3":
                    mode = LightingUpdateRateMode.Third;
                    return true;
                default:
                    mode = LightingUpdateRateMode.Auto;
                    return false;
            }
        }

        private static bool TryParseGoreDetail(string arg, out GoreDetailMode mode)
        {
            switch (arg.Trim().ToLowerInvariant())
            {
                case "auto":
                case "default":
                    mode = GoreDetailMode.Auto;
                    return true;
                case "vanilla":
                case "full":
                case "on":
                case "1":
                    mode = GoreDetailMode.Vanilla;
                    return true;
                case "reduced":
                case "low":
                case "half":
                case "2":
                    mode = GoreDetailMode.Reduced;
                    return true;
                case "off":
                case "none":
                case "0":
                case "disable":
                    mode = GoreDetailMode.Off;
                    return true;
                default:
                    mode = GoreDetailMode.Auto;
                    return false;
            }
        }

        private static bool TryParseBossSkyMode(string arg, out BossSkyDetailMode mode)
        {
            switch (arg.Trim().ToLowerInvariant())
            {
                case "full":
                case "vanilla":
                case "on":
                case "all":
                case "0":
                    mode = BossSkyDetailMode.Full;
                    return true;
                case "reduced":
                case "half":
                case "low":
                case "1":
                    mode = BossSkyDetailMode.Reduced;
                    return true;
                case "off":
                case "none":
                case "disable":
                case "2":
                    mode = BossSkyDetailMode.Off;
                    return true;
                default:
                    mode = BossSkyDetailMode.Full;
                    return false;
            }
        }

        private static bool TryParseEffectResScale(string arg, out EffectResolutionScaleMode mode)
        {
            switch (arg.Trim().ToLowerInvariant())
            {
                case "auto":
                case "default":
                    mode = EffectResolutionScaleMode.Auto;
                    return true;
                case "full":
                case "native":
                case "100":
                case "off":
                case "1":
                    mode = EffectResolutionScaleMode.Full;
                    return true;
                case "75":
                case "75%":
                case "threequarter":
                case "3/4":
                case "balanced":
                case "high":
                case "3":
                    mode = EffectResolutionScaleMode.ThreeQuarter;
                    return true;
                case "half":
                case "50":
                case "50%":
                case "low":
                case "on":
                case "2":
                    mode = EffectResolutionScaleMode.Half;
                    return true;
                default:
                    mode = EffectResolutionScaleMode.Auto;
                    return false;
            }
        }
    }

    public class UltraOptimizerAliasCommand : ModCommand
    {
        public override CommandType Type => CommandType.Chat;
        public override string Command => "ou";
        public override string Usage => "/ou <help | profile | particles | swingfx | weaponcap | bosscap | bosssky | effectres | preload | targeted | hotspots | patches | ab <feature|suite|stop> | fargo | fargotrails | dust | bossdust | gore | bg | shake | combattext | dmgmerge | storm | light | lightrate | bright | bosslight | bosssound | antispiral | ownvis <0-100> | minionvis <0-100> | otherproj | status>";
        public override string Description => $"Typo-friendly alias for /uo (UltraOptimizer {UltraOptimizerCommand.GetVersionTag()}).";

        public override void Action(CommandCaller caller, string input, string[] args)
        {
            UltraOptimizerCommand.Execute(caller, "ou", args);
        }
    }
}
