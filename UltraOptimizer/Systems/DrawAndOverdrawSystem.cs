using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Utilities;
using Terraria;
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.Enums;
using Terraria.Graphics;
using Terraria.Graphics.Effects;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Targets GPU draw and present stalls with zero MonoMod hooks:
    /// - Deactivates cosmetic full-screen Filters.Scene FBO blits, weather Overlays.Scene, and ambient sky entities
    /// - Caps sky stars, sky clouds, rain, and WaterfallManager.maxWaterfallCount (restored on unload)
    /// - Saves and restores Terraria video settings overridden by DisableHeavyVisuals
    /// - Opt-in parallax background hiding (always Off by default; yields to HighFPSSupport & active WotG skies)
    /// - Updates cached viewport bounds and active boss state (including multi-segment bosses like Eater of Worlds)
    /// </summary>
    public class DrawAndOverdrawSystem : ModSystem
    {
        private delegate SlotId OrigPlayInnerDelegate(SoundPlayer self, in SoundStyle style, Vector2? position, SoundUpdateCallback updateCallback);
        private delegate SlotId HookPlayInnerDelegate(OrigPlayInnerDelegate orig, SoundPlayer self, in SoundStyle style, Vector2? position, SoundUpdateCallback updateCallback);
        private delegate void OrigEntitySpriteDrawFloat(Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, float scale, SpriteEffects effects, float worthless);
        private delegate void HookEntitySpriteDrawFloat(OrigEntitySpriteDrawFloat orig, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, float scale, SpriteEffects effects, float worthless);
        private delegate void OrigEntitySpriteDrawVec(Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, Vector2 scale, SpriteEffects effects, float worthless);
        private delegate void HookEntitySpriteDrawVec(OrigEntitySpriteDrawVec orig, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, Vector2 scale, SpriteEffects effects, float worthless);
        private delegate void OrigEntitySpriteDrawData(DrawData data);
        private delegate void HookEntitySpriteDrawData(OrigEntitySpriteDrawData orig, DrawData data);
        private delegate void OrigSkyManagerUpdate(SkyManager self, GameTime gameTime);
        private delegate void HookSkyManagerUpdate(OrigSkyManagerUpdate orig, SkyManager self, GameTime gameTime);

        private static readonly string[] CosmeticFilterKeys =
        {
            "HeatDistortion",
            "WaterDistortion",
            "Blizzard",
            "Sandstorm",
            "Graveyard",
            "Sepia",
            "CrystalVortex",
            "MoonLordShake"
        };

        private static readonly string[] WeatherOverlayKeys =
        {
            "Blizzard",
            "Sandstorm",
            "Slime"
        };

        // Verified cosmetic distortion/blur/shake screen filters in CalamityMod & InfernumMode (never touches gameplay telegraphs!)
        private static readonly string[] CosmeticModFilterKeys =
        {
            "CalamityMod:RadialBlurShader",
            "CalamityMod:LightBurst",
            "CalamityMod:DrunkCrabulon",
            "InfernumMode:ScreenDistortion",
            "InfernumMode:Raindrops",
            "InfernumMode:SandstormShader",
            "InfernumMode:WaterOverlayShader",
            "InfernumMode:Bloom",
            "InfernumMode:CRTShader",
            "CatalystMod:RadialBlurThing",
            "CWRMod:SeaShrimpAbyss",
            "CWRMod:ScrapSiege",
            "CalamityOverhaul:BssSandstorm",
            "CalamityOverhaul:FssFesterStorm",
            "CalamityOverhaul:EowMiasma",
            "CWRWofBloodline"
        };

        // Mod screen-shake filters routed to DisableScreenshake instead of CutCosmeticFiltersAndWeather
        private static readonly string[] ScreenShakeModFilterKeys =
        {
            "InfernumMode:ScreenShake",
            "InfernumMode:ScreenShake2"
        };

        private static readonly HashSet<Filter> BlockedFilterInstances = new();
        private static readonly HashSet<Filter> BlockedShakeFilterInstances = new();
        private static readonly HashSet<Overlay> BlockedOverlayInstances = new();
        private static string[] _validFilterKeys = Array.Empty<string>();
        private static Filter[] _validFilters = Array.Empty<Filter>();
        private static string[] _validModFilterKeys = Array.Empty<string>();
        private static Filter[] _validModFilters = Array.Empty<Filter>();
        private static string[] _validShakeFilterKeys = Array.Empty<string>();
        private static Filter[] _validShakeFilters = Array.Empty<Filter>();
        private static CustomSky[] _protectedBossSkies = Array.Empty<CustomSky>();
        private static string[] _protectedBossSkyKeys = Array.Empty<string>();
        private static CustomSky[] _bossActiveProtectedSkies = Array.Empty<CustomSky>();
        private static string[] _bossActiveProtectedSkyKeys = Array.Empty<string>();
        private static readonly HashSet<string> AlwaysBossSkyKeySet = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<CustomSky> AlwaysBossSkySet = new();
        private static readonly HashSet<string> BossActiveSkyKeySet = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<CustomSky> BossActiveSkySet = new();

        private static readonly string[] AlwaysProtectedBossSkyTokens =
        {
            "DoG", "Devourer", "Yharon", "SCal", "Calamitas", "Exo", "Draedon",
            "Providence", "Polter", "Astrageldon", "Cosmic", "Rift", "Boss"
        };
        private static string[] _validOverlayKeys = Array.Empty<string>();
        private static Overlay[] _validOverlays = Array.Empty<Overlay>();
        private static CustomSky _ambienceSky;
        private static CustomSky _lanternSky;
        private static bool _activateHooksAttached;
        private static bool _pendingOneTimeEffectSweep = true;
        private static bool _wasBlockingCosmeticFilters;
        private static bool _wasBlockingWeatherOverlays;
        private static bool _wasBlockingShakeFilters;
        private static bool _wasBlockingBossSkies;
        private static Hook _bossSkyUpdateHook;
        private static bool _bossSkyUpdateAttachAttempted;

        private static Func<WaterfallManager, int> _getWaterfallCurrentMax;
        private static Action<WaterfallManager, int> _setWaterfallCurrentMax;

        private static int _savedMaxWaterfallCount;
        private static bool _waterfallsWereCappedByMod;

        private static bool _heavyVisualsOverriddenByMod;
        private static bool _savedHeatDistortion;
        private static bool _savedTilesSwayInWind;
        private static int _savedWaveQuality;
        private static bool _savedStormEffects;
        private static bool _savedMinersWobble;

        private static LightMode _savedLightingMode;
        private static LightMode _appliedLightingMode;
        private static bool _lightingOverriddenByMod;
        private static bool _saveSettingsHookAttached;
        private static bool _projAiScopeHookAttached;
        private static bool _projKillScopeHookAttached;
        private static bool _playerItemCheckAudioHookAttached;
        private static Hook _otherPlayerAudioHook;
        private static bool _otherPlayerAudioAttachAttempted;
        private static Hook _mpMeleeEffectsHook;
        private static Hook _mpUseStyleHook;
        private static Hook _mpHoldItemHook;
        private static Hook _mpProjOnSpawnHook;
        private static bool _heldItemDrawHookAttached;
        private static bool _ownWeaponEntityDrawAttachAttempted;
        private static Hook _entitySpriteDrawFloatHook;
        private static Hook _entitySpriteDrawVecHook;
        private static Hook _entitySpriteDrawDataHook;
        private static Hook _projPostDrawSkipHook;
        private static bool _pendingProjPostDrawSkipAttach;

        private static bool _savedBgState;
        private static bool _bgWasDisabledByMod;
        private static int _savedNumStars;
        private static bool _starsWereCappedByMod;
        private static int _savedNumClouds;
        private static bool _cloudsWereCappedByMod;
        private static int _savedMaxRain;
        private static bool _rainWasCappedByMod;
        private static bool _lastBossState;

        public override void Load()
        {
            if (Main.dedServ)
                return;

            try
            {
                On_Main.SaveSettings += OnSaveSettings;
                _saveSettingsHookAttached = true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"On_Main.SaveSettings guard skipped: {ex.Message}");
            }

            AttachConfigSaveGuard();
            AttachEffectActivateGuards();
        }

        private void AttachConfigSaveGuard()
        {
            try
            {
                Type cfgMgr = typeof(ModConfig).Assembly.GetType("Terraria.ModLoader.Config.ConfigManager");
                MethodInfo saveMethod = cfgMgr?.GetMethod(
                    "Save",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                    null,
                    new[] { typeof(ModConfig) },
                    null);

                if (saveMethod != null && saveMethod.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(saveMethod, (Action<Action<ModConfig>, ModConfig>)OnModConfigSave);
                    Mod.Logger.Info("DrawAndOverdraw: external ModConfig save guard active.");
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawAndOverdraw ConfigManager.Save guard skipped: {ex.Message}");
            }
        }

        private static void OnModConfigSave(Action<ModConfig> orig, ModConfig config)
        {
            if (config == null || config is UltraOptimizerConfig)
            {
                orig(config);
                return;
            }

            // Restore temporary in-memory overrides before any external ModConfig is saved to disk
            OptimizerCache.RestoreAllExternalConfigs();
            try
            {
                orig(config);
            }
            finally
            {
                OptimizerCache.NotifyExternalConfigSaved(config);
            }
        }

        private void AttachEffectActivateGuards()
        {
            int hooked = 0;
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

                // Hook concrete non-generic subclass overrides (FilterManager / OverlayManager / SkyManager)
                // to avoid CoreCLR/Mono generic __Canon detour collisions on EffectManager<T>.Activate.
                MethodInfo filterOnAct = typeof(FilterManager).GetMethod("OnActivate", iFlags, null, new[] { typeof(Filter), typeof(Vector2) }, null);
                if (filterOnAct != null && filterOnAct.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        filterOnAct,
                        (Action<Action<FilterManager, Filter, Vector2>, FilterManager, Filter, Vector2>)OnFilterManagerActivate);
                    hooked++;
                }

                MethodInfo overlayOnAct = typeof(OverlayManager).GetMethod("OnActivate", iFlags, null, new[] { typeof(Overlay), typeof(Vector2) }, null);
                if (overlayOnAct != null && overlayOnAct.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        overlayOnAct,
                        (Action<Action<OverlayManager, Overlay, Vector2>, OverlayManager, Overlay, Vector2>)OnOverlayManagerActivate);
                    hooked++;
                }

                MethodInfo skyAct = typeof(SkyManager).GetMethod("Activate", iFlags, null, new[] { typeof(string), typeof(Vector2), typeof(object[]) }, null);
                if (skyAct != null && skyAct.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        skyAct,
                        (Action<Action<SkyManager, string, Vector2, object[]>, SkyManager, string, Vector2, object[]>)OnSkyManagerActivateByName);
                    hooked++;
                }
                else
                {
                    MethodInfo skyOnAct = typeof(SkyManager).GetMethod("OnActivate", iFlags, null, new[] { typeof(CustomSky), typeof(Vector2) }, null);
                    if (skyOnAct != null && skyOnAct.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(
                            skyOnAct,
                            (Action<Action<SkyManager, CustomSky, Vector2>, SkyManager, CustomSky, Vector2>)OnSkyManagerOnActivate);
                        hooked++;
                    }
                }

                _activateHooksAttached = hooked > 0;
                if (_activateHooksAttached)
                    Mod.Logger.Info($"DrawAndOverdraw: concrete OnActivate/Activate guards active ({hooked}/3; zero filter/sky tug-of-war).");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawAndOverdraw Activate guards skipped: {ex.Message}");
                _activateHooksAttached = false;
            }
        }

        private static bool ShouldBlockCosmeticFilterInstance(Filter effect)
        {
            if (effect == null || Main.gameMenu || !OptimizerCache.ConfigLoaded)
                return false;
            if (!OptimizerCache.DisableCosmeticScreenFilters || OptimizerCache.IsCalmFlagshipOrPC || OptimizerCache.PreserveVanillaVisuals)
                return false;
            return BlockedFilterInstances.Contains(effect);
        }

        private static bool ShouldBlockShakeFilterInstance(Filter effect)
        {
            if (effect == null || Main.gameMenu || !OptimizerCache.ConfigLoaded)
                return false;
            if (!OptimizerCache.DisableScreenshake || OptimizerCache.PreserveVanillaVisuals)
                return false;
            return BlockedShakeFilterInstances.Contains(effect);
        }

        private static bool ShouldBlockWeatherOverlayInstance(Overlay overlay)
        {
            if (overlay == null || Main.gameMenu || !OptimizerCache.ConfigLoaded)
                return false;
            if (!OptimizerCache.DisableWeatherOverlays || OptimizerCache.IsCalmFlagshipOrPC || OptimizerCache.PreserveVanillaVisuals)
                return false;
            return BlockedOverlayInstances.Contains(overlay);
        }

        private static bool ShouldBlockAmbientSkyName(string name)
        {
            if (string.IsNullOrEmpty(name) || Main.gameMenu || !OptimizerCache.ConfigLoaded)
                return false;
            if (!OptimizerCache.DisableAmbientSkyEntities || OptimizerCache.IsCalmFlagshipOrPC || OptimizerCache.PreserveVanillaVisuals)
                return false;
            if (string.Equals(name, "Ambience", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(name, "Lantern", StringComparison.OrdinalIgnoreCase) &&
                (OptimizerCache.AnyBossAlive || OptimizerCache.EffectiveIsUltraLow))
                return true;
            return false;
        }

        private static bool ShouldBlockAmbientSkyInstance(CustomSky sky)
        {
            if (sky == null || Main.gameMenu || !OptimizerCache.ConfigLoaded)
                return false;
            if (!OptimizerCache.DisableAmbientSkyEntities || OptimizerCache.IsCalmFlagshipOrPC || OptimizerCache.PreserveVanillaVisuals)
                return false;
            if (ReferenceEquals(sky, _ambienceSky))
                return true;
            if (ReferenceEquals(sky, _lanternSky) &&
                (OptimizerCache.AnyBossAlive || OptimizerCache.EffectiveIsUltraLow))
                return true;
            return false;
        }

        private static bool ShouldBlockModdedBossSkyName(string name)
        {
            if (string.IsNullOrEmpty(name) || Main.gameMenu || !OptimizerCache.ConfigLoaded)
                return false;
            if (OptimizerCache.EffectiveBossSkyMode != BossSkyDetailMode.Off)
                return false;
            if (AlwaysBossSkyKeySet.Contains(name))
                return true;
            if (OptimizerCache.AnyBossAlive && BossActiveSkyKeySet.Contains(name))
                return true;
            return false;
        }

        private static bool ShouldBlockModdedBossSkyInstance(CustomSky sky)
        {
            if (sky == null || Main.gameMenu || !OptimizerCache.ConfigLoaded)
                return false;
            if (OptimizerCache.EffectiveBossSkyMode != BossSkyDetailMode.Off)
                return false;
            if (AlwaysBossSkySet.Contains(sky))
                return true;
            if (OptimizerCache.AnyBossAlive && BossActiveSkySet.Contains(sky))
                return true;
            return false;
        }

        private static void OnFilterManagerActivate(
            Action<FilterManager, Filter, Vector2> orig,
            FilterManager self,
            Filter effect,
            Vector2 position)
        {
            if (ShouldBlockCosmeticFilterInstance(effect) || ShouldBlockShakeFilterInstance(effect))
                return;
            orig(self, effect, position);
        }

        private static void OnOverlayManagerActivate(
            Action<OverlayManager, Overlay, Vector2> orig,
            OverlayManager self,
            Overlay overlay,
            Vector2 position)
        {
            if (ShouldBlockWeatherOverlayInstance(overlay))
                return;
            orig(self, overlay, position);
        }

        private static void OnSkyManagerActivateByName(
            Action<SkyManager, string, Vector2, object[]> orig,
            SkyManager self,
            string name,
            Vector2 position,
            object[] args)
        {
            if (ShouldBlockAmbientSkyName(name) || ShouldBlockModdedBossSkyName(name))
                return;
            orig(self, name, position, args);
        }

        private static void OnSkyManagerOnActivate(
            Action<SkyManager, CustomSky, Vector2> orig,
            SkyManager self,
            CustomSky effect,
            Vector2 position)
        {
            if (ShouldBlockAmbientSkyInstance(effect) || ShouldBlockModdedBossSkyInstance(effect))
                return;
            orig(self, effect, position);
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();
            CacheValidEffects();
            CacheWaterfallAccessors();

            if (OptimizerCache.ShouldCooperateWithMobilePerf)
            {
                // MobilePerfSuite's EntityHookDispatchPatch installs right after ModContent.Load finishes
                // and skips ProjectileLoader.PostDraw if an external detour is already present.
                // Defer our priority-950 outer hook to the first Main Thread world tick so MPS gets proj=6/6
                // and our skip hook wraps cleanly outside EntityHookDispatchPatch (priority 903).
                _pendingProjPostDrawSkipAttach = true;
            }
            else
            {
                _pendingProjPostDrawSkipAttach = false;
                AttachProjectilePostDrawSkipHook();
            }
        }

        private void AttachProjectilePostDrawSkipHook()
        {
            if (_projPostDrawSkipHook != null)
                return;

            OptimizerCache.ProjPostDrawSkipHookLoaded = false;
            try
            {
                MethodInfo postDraw = typeof(ProjectileLoader).GetMethod(
                    "PostDraw",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(Projectile), typeof(Color) },
                    null);
                if (postDraw == null || postDraw.ReturnType != typeof(void))
                    return;

                // Priority 950 sits OUTSIDE MobilePerfSuite's EntityHookDispatchPatch (priority 903)
                // so skipped friendly/far-clutter projectiles bypass both ModProjectile.PostDraw and GlobalProjectile.PostDraw.
                var order = new DetourConfig("UltraOptimizer.ProjPostDrawSkip", priority: 950);
                _projPostDrawSkipHook = new Hook(
                    postDraw,
                    (Action<Action<Projectile, Color>, Projectile, Color>)OnProjectilePostDraw,
                    order);
                OptimizerCache.ProjPostDrawSkipHookLoaded = true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawAndOverdraw ProjectileLoader.PostDraw skip hook skipped: {ex.Message}");
                _projPostDrawSkipHook = null;
            }
        }

        private static void OnProjectilePostDraw(Action<Projectile, Color> orig, Projectile projectile, Color lightColor)
        {
            if (projectile != null &&
                OptimizerCache.ConfigLoaded &&
                !Main.gameMenu &&
                (OptimizerCache.ActiveFriendlyProjDensityCap > 0 ||
                 OptimizerCache.ActiveHostileProjDensityCap > 0 ||
                 OptimizerCache.ActiveFriendlyProjCull ||
                 OptimizerCache.ActiveHostileProjCull ||
                 OptimizerCache.HideOtherPlayerProjectiles ||
                 OptimizerCache.OwnWeaponVisibility == 0 ||
                 OptimizerCache.MinionVisibility == 0) &&
                global::UltraOptimizer.Globals.OptimizerGlobalProjectile.WasDrawSkippedThisFrame(projectile.whoAmI))
            {
                if (OptimizerCache.ActiveOwnWeaponDrawAlpha < 0.999f)
                    global::UltraOptimizer.Globals.OptimizerGlobalProjectile.RestoreOwnWeaponDrawState(projectile);
                return;
            }

            if (OptimizerCache.ActiveOwnWeaponDrawAlpha < 0.999f)
            {
                try
                {
                    Color postColor = OptimizerCache.OwnWeaponEntityDrawHooksActive
                        ? lightColor
                        : lightColor * OptimizerCache.ActiveOwnWeaponDrawAlpha;
                    orig(projectile, postColor);
                }
                finally
                {
                    global::UltraOptimizer.Globals.OptimizerGlobalProjectile.RestoreOwnWeaponDrawState(projectile);
                }
                return;
            }

            orig(projectile, lightColor);
        }

        private static void CacheValidEffects()
        {
            BlockedFilterInstances.Clear();
            BlockedShakeFilterInstances.Clear();
            BlockedOverlayInstances.Clear();

            var fKeys = new List<string>(CosmeticFilterKeys.Length);
            var fRefs = new List<Filter>(CosmeticFilterKeys.Length);
            for (int i = 0; i < CosmeticFilterKeys.Length; i++)
            {
                string key = CosmeticFilterKeys[i];
                try
                {
                    Filter f = Filters.Scene[key];
                    if (f != null)
                    {
                        fKeys.Add(key);
                        fRefs.Add(f);
                        BlockedFilterInstances.Add(f);
                    }
                }
                catch { }
            }
            _validFilterKeys = fKeys.ToArray();
            _validFilters = fRefs.ToArray();

            var oKeys = new List<string>(WeatherOverlayKeys.Length);
            var oRefs = new List<Overlay>(WeatherOverlayKeys.Length);
            for (int i = 0; i < WeatherOverlayKeys.Length; i++)
            {
                string key = WeatherOverlayKeys[i];
                try
                {
                    Overlay o = Overlays.Scene[key];
                    if (o != null)
                    {
                        oKeys.Add(key);
                        oRefs.Add(o);
                        BlockedOverlayInstances.Add(o);
                    }
                }
                catch { }
            }
            _validOverlayKeys = oKeys.ToArray();
            _validOverlays = oRefs.ToArray();

            var mfKeys = new List<string>(CosmeticModFilterKeys.Length);
            var mfRefs = new List<Filter>(CosmeticModFilterKeys.Length);
            for (int i = 0; i < CosmeticModFilterKeys.Length; i++)
            {
                string key = CosmeticModFilterKeys[i];
                try
                {
                    Filter f = Filters.Scene[key];
                    if (f != null)
                    {
                        mfKeys.Add(key);
                        mfRefs.Add(f);
                        BlockedFilterInstances.Add(f);
                    }
                }
                catch { }
            }
            _validModFilterKeys = mfKeys.ToArray();
            _validModFilters = mfRefs.ToArray();

            var sfKeys = new List<string>(ScreenShakeModFilterKeys.Length);
            var sfRefs = new List<Filter>(ScreenShakeModFilterKeys.Length);
            for (int i = 0; i < ScreenShakeModFilterKeys.Length; i++)
            {
                string key = ScreenShakeModFilterKeys[i];
                try
                {
                    Filter f = Filters.Scene[key];
                    if (f != null)
                    {
                        sfKeys.Add(key);
                        sfRefs.Add(f);
                        BlockedShakeFilterInstances.Add(f);
                    }
                }
                catch { }
            }
            _validShakeFilterKeys = sfKeys.ToArray();
            _validShakeFilters = sfRefs.ToArray();

            // Protect all boss & dimension CustomSky layers (Calamity DoG/Yharon/SCal/Exo, Infernum, WotG,
            // WoTM, Catalyst, CalamityHunt, Overhaul) from HideBackground / DisableBackgroundDuringBoss so
            // boss backgrounds never go black regardless of settings (unless user opts into BossSkyMode = Off).
            var pbRefs = new List<CustomSky>(48);
            var pbKeys = new List<string>(48);
            var bossRefs = new List<CustomSky>(32);
            var bossKeys = new List<string>(32);
            AlwaysBossSkyKeySet.Clear();
            AlwaysBossSkySet.Clear();
            BossActiveSkyKeySet.Clear();
            BossActiveSkySet.Clear();
            try
            {
                if (SkyManager.Instance != null)
                {
                    FieldInfo effectsField = FindFieldInHierarchy(SkyManager.Instance.GetType(), "_effects");
                    if (effectsField?.GetValue(SkyManager.Instance) is System.Collections.IDictionary skyDict)
                    {
                        foreach (System.Collections.DictionaryEntry de in skyDict)
                        {
                            string key = de.Key as string;
                            if (string.IsNullOrEmpty(key) || de.Value is not CustomSky sky)
                                continue;

                            string ns = sky.GetType().Namespace ?? string.Empty;
                            string typeName = sky.GetType().Name ?? string.Empty;

                            bool alwaysProtected =
                                key.StartsWith("NoxusBoss:", StringComparison.OrdinalIgnoreCase) ||
                                key.StartsWith("CWRMod:", StringComparison.OrdinalIgnoreCase) ||
                                key.StartsWith("InfernumMode:", StringComparison.OrdinalIgnoreCase) ||
                                key.StartsWith("WoTM:", StringComparison.OrdinalIgnoreCase) ||
                                key.StartsWith("CatalystMod:", StringComparison.OrdinalIgnoreCase) ||
                                key.StartsWith("CalamityHunt:", StringComparison.OrdinalIgnoreCase) ||
                                key.StartsWith("HuntOfTheOldGods:", StringComparison.OrdinalIgnoreCase) ||
                                ns.StartsWith("NoxusBoss", StringComparison.OrdinalIgnoreCase) ||
                                ns.StartsWith("CalamityOverhaul", StringComparison.OrdinalIgnoreCase) ||
                                ns.StartsWith("InfernumMode", StringComparison.OrdinalIgnoreCase) ||
                                ns.StartsWith("WoTM", StringComparison.OrdinalIgnoreCase) ||
                                ns.StartsWith("CatalystMod", StringComparison.OrdinalIgnoreCase) ||
                                ns.StartsWith("CalamityHunt", StringComparison.OrdinalIgnoreCase);

                            if (!alwaysProtected &&
                                (key.StartsWith("CalamityMod:", StringComparison.OrdinalIgnoreCase) ||
                                 ns.StartsWith("CalamityMod", StringComparison.OrdinalIgnoreCase)))
                            {
                                for (int t = 0; t < AlwaysProtectedBossSkyTokens.Length; t++)
                                {
                                    string tok = AlwaysProtectedBossSkyTokens[t];
                                    if (key.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                                        typeName.Contains(tok, StringComparison.OrdinalIgnoreCase))
                                    {
                                        alwaysProtected = true;
                                        break;
                                    }
                                }
                            }

                            if (alwaysProtected)
                            {
                                pbRefs.Add(sky);
                                pbKeys.Add(key);
                                AlwaysBossSkyKeySet.Add(key);
                                AlwaysBossSkySet.Add(sky);
                            }
                            else if (!ns.StartsWith("Terraria.", StringComparison.Ordinal))
                            {
                                // Protect any other modded CustomSky while a boss is alive (catches renamed/new boss skies)
                                bossRefs.Add(sky);
                                bossKeys.Add(key);
                                BossActiveSkyKeySet.Add(key);
                                BossActiveSkySet.Add(sky);
                            }
                        }
                    }
                }
            }
            catch { }
            _protectedBossSkies = pbRefs.ToArray();
            _protectedBossSkyKeys = pbKeys.ToArray();
            _bossActiveProtectedSkies = bossRefs.ToArray();
            _bossActiveProtectedSkyKeys = bossKeys.ToArray();

            _ambienceSky = null;
            _lanternSky = null;
            try
            {
                _ambienceSky = SkyManager.Instance?["Ambience"];
            }
            catch { }
            try
            {
                _lanternSky = SkyManager.Instance?["Lantern"];
            }
            catch { }
        }

        private static FieldInfo FindFieldInHierarchy(Type t, string fieldName)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly;
            for (Type cur = t; cur != null; cur = cur.BaseType)
            {
                FieldInfo fi = cur.GetField(fieldName, flags);
                if (fi != null)
                    return fi;
            }
            return null;
        }

        private static void CacheWaterfallAccessors()
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                Type wfType = typeof(WaterfallManager);

                FieldInfo currentMaxField = wfType.GetField("currentMax", flags);
                if (currentMaxField != null && currentMaxField.FieldType == typeof(int) && !currentMaxField.IsInitOnly)
                {
                    ParameterExpression instParam = Expression.Parameter(wfType, "wf");
                    ParameterExpression valParam = Expression.Parameter(typeof(int), "val");
                    MemberExpression fieldExpr = Expression.Field(instParam, currentMaxField);

                    _getWaterfallCurrentMax = Expression.Lambda<Func<WaterfallManager, int>>(fieldExpr, instParam).Compile(OptimizerCache.PreferInterpretedExpressions);
                    _setWaterfallCurrentMax = Expression.Lambda<Action<WaterfallManager, int>>(
                        Expression.Assign(fieldExpr, valParam), instParam, valParam).Compile(OptimizerCache.PreferInterpretedExpressions);
                }
            }
            catch
            {
                _getWaterfallCurrentMax = null;
                _setWaterfallCurrentMax = null;
            }
        }

        public override void OnWorldLoad()
        {
            if (Main.dedServ)
                return;

            _pendingOneTimeEffectSweep = true;
            _wasBlockingCosmeticFilters = false;
            _wasBlockingWeatherOverlays = false;
            _wasBlockingShakeFilters = false;
            _wasBlockingBossSkies = false;
        }

        public override void ModifyTransformMatrix(ref SpriteViewMatrix Transform)
        {
            if (Main.dedServ)
                return;

            OptimizerCache.SyncExternalConfigUiState(Main.inFancyUI);
            OptimizerCache.UpdateViewportBounds();

            // Always advance the projectile draw frame ID (1 uint increment when caps are off)
            // so _projSkippedFrame can never stay stale when Adaptive FPS returns to Full Quality.
            global::UltraOptimizer.Globals.OptimizerGlobalProjectile.BeginProjectileDrawFrame();
        }

        public override void PreUpdateEntities()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            if (_pendingProjPostDrawSkipAttach)
            {
                _pendingProjPostDrawSkipAttach = false;
                AttachProjectilePostDrawSkipHook();
            }

            if (Main.GameUpdateCount % 15 == 0)
            {
                bool bossFound = false;
                NPC[] npcs = Main.npc;
                int maxNpcs = Main.maxNPCs;
                bool[] countedAsBoss = NPCID.Sets.ShouldBeCountedAsBoss;

                for (int i = 0; i < maxNpcs; i++)
                {
                    NPC npc = npcs[i];
                    if (!npc.active)
                        continue;

                    if (npc.boss || ((uint)npc.type < (uint)countedAsBoss.Length && countedAsBoss[npc.type]))
                    {
                        bossFound = true;
                        break;
                    }
                }
                if (OptimizerCache.AnyBossAlive != bossFound)
                {
                    OptimizerCache.AnyBossAlive = bossFound;
                    OptimizerCache.BumpConfigRevision();
                }
            }

            // Update bounds & RefreshHotCullFlags AFTER AnyBossAlive so ActiveOverhaulSwordFx & Active*Cull react same-tick
            OptimizerCache.UpdateViewportBounds();
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            uint tick = Main.GameUpdateCount;
            bool skipVisualCuts = OptimizerCache.IsCalmFlagshipOrPC || OptimizerCache.PreserveVanillaVisuals;
            bool bossStateChanged = _lastBossState != OptimizerCache.AnyBossAlive;
            _lastBossState = OptimizerCache.AnyBossAlive;

            bool graphicsSyncNow = OptimizerCache.PendingGraphicsSync;
            if (graphicsSyncNow)
            {
                OptimizerCache.PendingGraphicsSync = false;
                _pendingOneTimeEffectSweep = true;
                ApplyGraphicsOverrides();
            }

            BossSkyDetailMode bossSkyMode = OptimizerCache.EffectiveBossSkyMode;
            bool blockCosmeticFilters = !skipVisualCuts && OptimizerCache.DisableCosmeticScreenFilters;
            bool blockWeatherOverlays = !skipVisualCuts && OptimizerCache.DisableWeatherOverlays;
            bool blockAmbientSkies = !skipVisualCuts && OptimizerCache.DisableAmbientSkyEntities;
            bool blockShakeFilters = !OptimizerCache.PreserveVanillaVisuals && OptimizerCache.DisableScreenshake;
            bool blockBossSkies = bossSkyMode == BossSkyDetailMode.Off;

            bool reenableCosmeticFilters = _wasBlockingCosmeticFilters && !blockCosmeticFilters;
            bool reenableWeatherOverlays = _wasBlockingWeatherOverlays && !blockWeatherOverlays;
            bool reenableShakeFilters = _wasBlockingShakeFilters && !blockShakeFilters;
            bool reenableBossSkies = _wasBlockingBossSkies && !blockBossSkies;
            bool blockingStateChanged = reenableCosmeticFilters || reenableWeatherOverlays || reenableShakeFilters || reenableBossSkies ||
                blockCosmeticFilters != _wasBlockingCosmeticFilters ||
                blockWeatherOverlays != _wasBlockingWeatherOverlays ||
                blockShakeFilters != _wasBlockingShakeFilters ||
                blockBossSkies != _wasBlockingBossSkies;

            // Source OnActivate/Activate hooks prevent blocked effects from entering active draw lists;
            // run a one-time cleanup sweep on world/config/boss/toggle transitions so newly blocked effects clear
            // and newly re-enabled effects (e.g. turning Cut Filters & Weather FX Off on Mobile/UltraLow or boss-end)
            // deactivate once so Terraria's next biome tick re-adds them to _activeFilters/_activeOverlays cleanly.
            if (_pendingOneTimeEffectSweep ||
                bossStateChanged ||
                blockingStateChanged ||
                ((blockCosmeticFilters || blockWeatherOverlays || blockShakeFilters || blockBossSkies) && !_activateHooksAttached && tick % 30 == 4))
            {
                _pendingOneTimeEffectSweep = false;
                DeactivateBlockedEffectsOnce(
                    blockCosmeticFilters || reenableCosmeticFilters,
                    blockWeatherOverlays || reenableWeatherOverlays,
                    blockShakeFilters || reenableShakeFilters,
                    blockAmbientSkies,
                    blockBossSkies || reenableBossSkies);
                _wasBlockingCosmeticFilters = blockCosmeticFilters;
                _wasBlockingWeatherOverlays = blockWeatherOverlays;
                _wasBlockingShakeFilters = blockShakeFilters;
                _wasBlockingBossSkies = blockBossSkies;
            }

            if (bossSkyMode == BossSkyDetailMode.Reduced && !_bossSkyUpdateAttachAttempted)
            {
                EnsureBossSkyUpdateHookAttached();
            }

            if (graphicsSyncNow || bossStateChanged || tick % 20 == 2)
            {
                SyncClouds();
                SyncRainCap();
                SyncSkyStars();
                SyncWaterfalls();
            }

            if (OptimizerCache.PendingLightingSync)
            {
                OptimizerCache.PendingLightingSync = false;
                SyncLightingMode();
            }

            if (Main.netMode == NetmodeID.MultiplayerClient &&
                OptimizerCache.HideOtherPlayerProjectiles &&
                !_otherPlayerAudioAttachAttempted)
            {
                EnsureOtherPlayerAudioHooksAttached();
            }

            if (!_heldItemDrawHookAttached &&
                (OptimizerCache.OwnWeaponVisibility < 100 ||
                 (Main.netMode == NetmodeID.MultiplayerClient && OptimizerCache.HideOtherPlayerProjectiles)))
            {
                EnsureHeldItemDrawHookAttached();
            }

            if (!_ownWeaponEntityDrawAttachAttempted &&
                ((OptimizerCache.OwnWeaponVisibility > 0 && OptimizerCache.OwnWeaponVisibility < 100) ||
                 (OptimizerCache.MinionVisibility > 0 && OptimizerCache.MinionVisibility < 100)))
            {
                EnsureOwnWeaponEntityDrawHooksAttached();
            }

            bool bgPollTick = (_bgWasDisabledByMod || OptimizerCache.HideBackground || OptimizerCache.DisableBackgroundDuringBoss) && tick % 10 == 3;
            if (bossStateChanged || bgPollTick || tick % 30 == 7)
            {
                ApplyGraphicsOverrides();
                SyncLightingMode();
            }
        }

        private void EnsureBossSkyUpdateHookAttached()
        {
            if (_bossSkyUpdateAttachAttempted || Main.dedServ)
                return;

            _bossSkyUpdateAttachAttempted = true;
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                MethodInfo skyUpdate = typeof(SkyManager).GetMethod("Update", iFlags, null, new[] { typeof(GameTime) }, null);
                if (skyUpdate != null && skyUpdate.ReturnType == typeof(void))
                {
                    _bossSkyUpdateHook = new Hook(skyUpdate, (HookSkyManagerUpdate)OnSkyManagerUpdate);
                    Mod.Logger.Info("DrawAndOverdraw: BossSkyMode Reduced SkyManager.Update half-rate throttle active.");
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawAndOverdraw BossSkyMode SkyManager.Update hook skipped: {ex.Message}");
                _bossSkyUpdateHook = null;
            }
        }

        private static void OnSkyManagerUpdate(OrigSkyManagerUpdate orig, SkyManager self, GameTime gameTime)
        {
            if (!Main.gameMenu &&
                OptimizerCache.ConfigLoaded &&
                OptimizerCache.EffectiveBossSkyMode == BossSkyDetailMode.Reduced &&
                (Main.GameUpdateCount & 1u) != 0u &&
                IsProtectedBossSkyActive())
            {
                return;
            }

            orig(self, gameTime);
        }

        private static bool IsWeaponItem(Item item)
        {
            if (item == null || item.IsAir)
                return false;
            if (item.pick > 0 || item.axe > 0 || item.hammer > 0 || item.fishingPole > 0 ||
                item.createTile >= 0 || item.createWall >= 0)
                return false;
            return item.damage > 0;
        }

        private void EnsureHeldItemDrawHookAttached()
        {
            if (_heldItemDrawHookAttached || Main.dedServ)
                return;

            try
            {
                On_PlayerDrawLayers.DrawPlayer_27_HeldItem += OnDrawPlayerHeldItem;
                _heldItemDrawHookAttached = true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"On_PlayerDrawLayers.DrawPlayer_27_HeldItem hook skipped: {ex.Message}");
            }
        }

        private static void OnDrawPlayerHeldItem(On_PlayerDrawLayers.orig_DrawPlayer_27_HeldItem orig, ref PlayerDrawSet drawinfo)
        {
            Player player = drawinfo.drawPlayer;
            if (player != null && !Main.gameMenu && OptimizerCache.ConfigLoaded && IsWeaponItem(drawinfo.heldItem))
            {
                if (player.whoAmI == Main.myPlayer)
                {
                    int ownVis = OptimizerCache.OwnWeaponVisibility;
                    if (ownVis <= 0)
                        return;

                    if (ownVis < 100)
                    {
                        List<DrawData> cache = drawinfo.DrawDataCache;
                        int beforeCount = cache != null ? cache.Count : 0;
                        orig(ref drawinfo);
                        if (cache != null)
                        {
                            float scale = ownVis * 0.01f;
                            for (int i = beforeCount; i < cache.Count; i++)
                            {
                                DrawData d = cache[i];
                                d.color *= scale;
                                cache[i] = d;
                            }
                        }
                        return;
                    }
                }
                else if (OptimizerCache.HideOtherPlayerProjectiles &&
                    Main.netMode == NetmodeID.MultiplayerClient &&
                    (uint)player.whoAmI < (uint)Main.maxPlayers &&
                    (player.itemAnimation > 0 || player.itemTime > 0 || player.channel))
                {
                    return;
                }
            }

            orig(ref drawinfo);
        }

        private void EnsureOwnWeaponEntityDrawHooksAttached()
        {
            if (_ownWeaponEntityDrawAttachAttempted || Main.dedServ)
                return;

            _ownWeaponEntityDrawAttachAttempted = true;
            int hooked = 0;

            try
            {
                MethodInfo mFloat = typeof(Main).GetMethod(
                    "EntitySpriteDraw",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2), typeof(float), typeof(SpriteEffects), typeof(float) },
                    null);
                if (mFloat != null && mFloat.ReturnType == typeof(void))
                {
                    _entitySpriteDrawFloatHook = new Hook(mFloat, (HookEntitySpriteDrawFloat)OnEntitySpriteDrawFloat);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawOpt EntitySpriteDraw(float) own-weapon fade hook skipped: {ex.Message}");
            }

            try
            {
                MethodInfo mVec = typeof(Main).GetMethod(
                    "EntitySpriteDraw",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2), typeof(SpriteEffects), typeof(float) },
                    null);
                if (mVec != null && mVec.ReturnType == typeof(void))
                {
                    _entitySpriteDrawVecHook = new Hook(mVec, (HookEntitySpriteDrawVec)OnEntitySpriteDrawVec);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawOpt EntitySpriteDraw(Vector2) own-weapon fade hook skipped: {ex.Message}");
            }

            try
            {
                MethodInfo mData = typeof(Main).GetMethod(
                    "EntitySpriteDraw",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(DrawData) },
                    null);
                if (mData != null && mData.ReturnType == typeof(void))
                {
                    _entitySpriteDrawDataHook = new Hook(mData, (HookEntitySpriteDrawData)OnEntitySpriteDrawData);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawOpt EntitySpriteDraw(DrawData) own-weapon fade hook skipped: {ex.Message}");
            }

            OptimizerCache.OwnWeaponEntityDrawHooksActive = hooked > 0;
            if (hooked > 0)
                Mod.Logger.Info($"DrawOpt: OwnWeaponVisibility EntitySpriteDraw hooks active ({hooked}/3).");
        }

        private static void OnEntitySpriteDrawFloat(
            OrigEntitySpriteDrawFloat orig,
            Texture2D texture,
            Vector2 position,
            Rectangle? sourceRectangle,
            Color color,
            float rotation,
            Vector2 origin,
            float scale,
            SpriteEffects effects,
            float worthless)
        {
            float alpha = OptimizerCache.ActiveOwnWeaponDrawAlpha;
            if (alpha < 0.999f)
                color *= alpha;
            orig(texture, position, sourceRectangle, color, rotation, origin, scale, effects, worthless);
        }

        private static void OnEntitySpriteDrawVec(
            OrigEntitySpriteDrawVec orig,
            Texture2D texture,
            Vector2 position,
            Rectangle? sourceRectangle,
            Color color,
            float rotation,
            Vector2 origin,
            Vector2 scale,
            SpriteEffects effects,
            float worthless)
        {
            float alpha = OptimizerCache.ActiveOwnWeaponDrawAlpha;
            if (alpha < 0.999f)
                color *= alpha;
            orig(texture, position, sourceRectangle, color, rotation, origin, scale, effects, worthless);
        }

        private static void OnEntitySpriteDrawData(OrigEntitySpriteDrawData orig, DrawData data)
        {
            float alpha = OptimizerCache.ActiveOwnWeaponDrawAlpha;
            if (alpha < 0.999f)
                data.color *= alpha;
            orig(data);
        }

        private void EnsureOtherPlayerAudioHooksAttached()
        {
            if (_otherPlayerAudioAttachAttempted || Main.dedServ)
                return;

            _otherPlayerAudioAttachAttempted = true;

            try
            {
                On_Projectile.AI += OnProjectileAI;
                _projAiScopeHookAttached = true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"On_Projectile.AI multiplayer FX scope skipped: {ex.Message}");
            }

            try
            {
                On_Projectile.Kill += OnProjectileKill;
                _projKillScopeHookAttached = true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"On_Projectile.Kill multiplayer audio scope skipped: {ex.Message}");
            }

            try
            {
                On_Player.ItemCheck += OnPlayerItemCheck;
                _playerItemCheckAudioHookAttached = true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"On_Player.ItemCheck multiplayer audio scope skipped: {ex.Message}");
            }

            try
            {
                MethodInfo meleeFx = typeof(ItemLoader).GetMethod(
                    "MeleeEffects",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(Item), typeof(Player), typeof(Rectangle) },
                    null);
                if (meleeFx != null && meleeFx.ReturnType == typeof(void))
                {
                    _mpMeleeEffectsHook = new Hook(
                        meleeFx,
                        (Action<Action<Item, Player, Rectangle>, Item, Player, Rectangle>)OnItemLoaderMeleeEffects);
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawOpt ItemLoader.MeleeEffects MP guard skipped: {ex.Message}");
            }

            try
            {
                MethodInfo useStyle = typeof(ItemLoader).GetMethod(
                    "UseStyle",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(Item), typeof(Player), typeof(Rectangle) },
                    null);
                if (useStyle != null && useStyle.ReturnType == typeof(void))
                {
                    _mpUseStyleHook = new Hook(
                        useStyle,
                        (Action<Action<Item, Player, Rectangle>, Item, Player, Rectangle>)OnItemLoaderUseStyle);
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawOpt ItemLoader.UseStyle MP guard skipped: {ex.Message}");
            }

            try
            {
                MethodInfo holdItem = typeof(ItemLoader).GetMethod(
                    "HoldItem",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(Item), typeof(Player) },
                    null);
                if (holdItem != null && holdItem.ReturnType == typeof(void))
                {
                    _mpHoldItemHook = new Hook(
                        holdItem,
                        (Action<Action<Item, Player>, Item, Player>)OnItemLoaderHoldItem);
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawOpt ItemLoader.HoldItem MP guard skipped: {ex.Message}");
            }

            try
            {
                MethodInfo projOnSpawn = typeof(ProjectileLoader).GetMethod(
                    "OnSpawn",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(Projectile), typeof(IEntitySource) },
                    null);
                if (projOnSpawn != null && projOnSpawn.ReturnType == typeof(void))
                {
                    _mpProjOnSpawnHook = new Hook(
                        projOnSpawn,
                        (Action<Action<Projectile, IEntitySource>, Projectile, IEntitySource>)OnProjectileLoaderOnSpawn);
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawOpt ProjectileLoader.OnSpawn MP guard skipped: {ex.Message}");
            }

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
                    _otherPlayerAudioHook = new Hook(playInner, (HookPlayInnerDelegate)OnOtherPlayerAudioPlayInner);
                    Mod.Logger.Info("DrawOpt: multiplayer other-player attack FX, animation & audio muting active.");
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"DrawOpt SoundPlayer multiplayer audio guard skipped: {ex.Message}");
            }
        }

        private static bool IsRemoteOtherPlayer(Player player)
        {
            return OptimizerCache.HideOtherPlayerProjectiles &&
                Main.netMode == NetmodeID.MultiplayerClient &&
                player != null &&
                player.whoAmI != Main.myPlayer &&
                (uint)player.whoAmI < (uint)Main.maxPlayers;
        }

        private static void OnItemLoaderMeleeEffects(Action<Item, Player, Rectangle> orig, Item item, Player player, Rectangle hitbox)
        {
            if (IsRemoteOtherPlayer(player))
                return;
            orig(item, player, hitbox);
        }

        private static void OnItemLoaderUseStyle(Action<Item, Player, Rectangle> orig, Item item, Player player, Rectangle heldItemFrame)
        {
            if (IsRemoteOtherPlayer(player) && IsWeaponItem(item))
            {
                OptimizerCache.SuppressOtherPlayerAudioDepth++;
                OptimizerCache.SuppressOtherPlayerProjFxDepth++;
                try
                {
                    orig(item, player, heldItemFrame);
                }
                finally
                {
                    if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0)
                        OptimizerCache.SuppressOtherPlayerProjFxDepth--;
                    if (OptimizerCache.SuppressOtherPlayerAudioDepth > 0)
                        OptimizerCache.SuppressOtherPlayerAudioDepth--;
                }
                return;
            }
            orig(item, player, heldItemFrame);
        }

        private static void OnItemLoaderHoldItem(Action<Item, Player> orig, Item item, Player player)
        {
            if (IsRemoteOtherPlayer(player) && IsWeaponItem(item))
            {
                OptimizerCache.SuppressOtherPlayerAudioDepth++;
                OptimizerCache.SuppressOtherPlayerProjFxDepth++;
                try
                {
                    orig(item, player);
                }
                finally
                {
                    if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0)
                        OptimizerCache.SuppressOtherPlayerProjFxDepth--;
                    if (OptimizerCache.SuppressOtherPlayerAudioDepth > 0)
                        OptimizerCache.SuppressOtherPlayerAudioDepth--;
                }
                return;
            }
            orig(item, player);
        }

        private static void OnProjectileLoaderOnSpawn(Action<Projectile, IEntitySource> orig, Projectile projectile, IEntitySource source)
        {
            if (Main.netMode == NetmodeID.MultiplayerClient &&
                projectile != null &&
                global::UltraOptimizer.Globals.OptimizerGlobalProjectile.IsHiddenOtherPlayerProjectile(projectile))
            {
                OptimizerCache.SuppressOtherPlayerAudioDepth++;
                OptimizerCache.SuppressOtherPlayerProjFxDepth++;
                try
                {
                    orig(projectile, source);
                }
                finally
                {
                    if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0)
                        OptimizerCache.SuppressOtherPlayerProjFxDepth--;
                    if (OptimizerCache.SuppressOtherPlayerAudioDepth > 0)
                        OptimizerCache.SuppressOtherPlayerAudioDepth--;
                }
                return;
            }
            orig(projectile, source);
        }

        private static void OnProjectileAI(On_Projectile.orig_AI orig, Projectile self)
        {
            if (Main.netMode == NetmodeID.MultiplayerClient &&
                self != null &&
                global::UltraOptimizer.Globals.OptimizerGlobalProjectile.IsHiddenOtherPlayerProjectile(self))
            {
                OptimizerCache.SuppressOtherPlayerProjFxDepth++;
                try
                {
                    orig(self);
                }
                finally
                {
                    if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0)
                        OptimizerCache.SuppressOtherPlayerProjFxDepth--;
                }
                return;
            }

            orig(self);
        }

        private static void OnProjectileKill(On_Projectile.orig_Kill orig, Projectile self)
        {
            if (Main.netMode == NetmodeID.MultiplayerClient &&
                self != null &&
                global::UltraOptimizer.Globals.OptimizerGlobalProjectile.IsHiddenOtherPlayerProjectile(self))
            {
                OptimizerCache.SuppressOtherPlayerProjFxDepth++;
                try
                {
                    orig(self);
                }
                finally
                {
                    if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0)
                        OptimizerCache.SuppressOtherPlayerProjFxDepth--;
                }
                return;
            }

            orig(self);
        }

        private static void OnPlayerItemCheck(On_Player.orig_ItemCheck orig, Player self)
        {
            if (IsRemoteOtherPlayer(self))
            {
                OptimizerCache.SuppressOtherPlayerAudioDepth++;
                OptimizerCache.SuppressOtherPlayerProjFxDepth++;
                try
                {
                    orig(self);
                }
                finally
                {
                    if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0)
                        OptimizerCache.SuppressOtherPlayerProjFxDepth--;
                    if (OptimizerCache.SuppressOtherPlayerAudioDepth > 0)
                        OptimizerCache.SuppressOtherPlayerAudioDepth--;
                }
                return;
            }

            orig(self);
        }

        private static SlotId OnOtherPlayerAudioPlayInner(
            OrigPlayInnerDelegate orig,
            SoundPlayer self,
            in SoundStyle style,
            Vector2? position,
            SoundUpdateCallback updateCallback)
        {
            if ((OptimizerCache.SuppressOtherPlayerProjFxDepth > 0 || OptimizerCache.SuppressOtherPlayerAudioDepth > 0) &&
                OptimizerCache.HideOtherPlayerProjectiles &&
                Main.netMode == NetmodeID.MultiplayerClient &&
                !Main.gameMenu)
            {
                return SlotId.Invalid;
            }

            return orig(self, in style, position, updateCallback);
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreAllOverrides();
            global::UltraOptimizer.Globals.OptimizerGlobalProjectile.ResetDrawFrameCounters();
            OptimizerCache.ActiveOwnWeaponDrawAlpha = 1f;
            OptimizerCache.SuppressOtherPlayerProjFxDepth = 0;
            OptimizerCache.SuppressOtherPlayerAudioDepth = 0;
            _lastBossState = false;
            _wasBlockingCosmeticFilters = false;
            _wasBlockingWeatherOverlays = false;
            _wasBlockingShakeFilters = false;
            _wasBlockingBossSkies = false;
            OptimizerCache.AnyBossAlive = false;
            OptimizerCache.RefreshHotCullFlags();
        }

        public override void Unload()
        {
            if (_saveSettingsHookAttached)
            {
                On_Main.SaveSettings -= OnSaveSettings;
                _saveSettingsHookAttached = false;
            }

            if (_projAiScopeHookAttached)
            {
                On_Projectile.AI -= OnProjectileAI;
                _projAiScopeHookAttached = false;
            }

            if (_projKillScopeHookAttached)
            {
                On_Projectile.Kill -= OnProjectileKill;
                _projKillScopeHookAttached = false;
            }

            if (_playerItemCheckAudioHookAttached)
            {
                On_Player.ItemCheck -= OnPlayerItemCheck;
                _playerItemCheckAudioHookAttached = false;
            }

            if (_heldItemDrawHookAttached)
            {
                On_PlayerDrawLayers.DrawPlayer_27_HeldItem -= OnDrawPlayerHeldItem;
                _heldItemDrawHookAttached = false;
            }

            if (_mpMeleeEffectsHook != null)
            {
                try { _mpMeleeEffectsHook.Dispose(); } catch { }
                _mpMeleeEffectsHook = null;
            }
            if (_mpUseStyleHook != null)
            {
                try { _mpUseStyleHook.Dispose(); } catch { }
                _mpUseStyleHook = null;
            }
            if (_mpHoldItemHook != null)
            {
                try { _mpHoldItemHook.Dispose(); } catch { }
                _mpHoldItemHook = null;
            }
            if (_mpProjOnSpawnHook != null)
            {
                try { _mpProjOnSpawnHook.Dispose(); } catch { }
                _mpProjOnSpawnHook = null;
            }
            if (_entitySpriteDrawFloatHook != null)
            {
                try { _entitySpriteDrawFloatHook.Dispose(); } catch { }
                _entitySpriteDrawFloatHook = null;
            }
            if (_entitySpriteDrawVecHook != null)
            {
                try { _entitySpriteDrawVecHook.Dispose(); } catch { }
                _entitySpriteDrawVecHook = null;
            }
            if (_entitySpriteDrawDataHook != null)
            {
                try { _entitySpriteDrawDataHook.Dispose(); } catch { }
                _entitySpriteDrawDataHook = null;
            }
            _ownWeaponEntityDrawAttachAttempted = false;
            OptimizerCache.ActiveOwnWeaponDrawAlpha = 1f;
            OptimizerCache.OwnWeaponEntityDrawHooksActive = false;

            if (_otherPlayerAudioHook != null)
            {
                try { _otherPlayerAudioHook.Dispose(); } catch { }
                _otherPlayerAudioHook = null;
            }
            _otherPlayerAudioAttachAttempted = false;

            if (_bossSkyUpdateHook != null)
            {
                try { _bossSkyUpdateHook.Dispose(); } catch { }
                _bossSkyUpdateHook = null;
            }
            _bossSkyUpdateAttachAttempted = false;

            OptimizerCache.SuppressOtherPlayerProjFxDepth = 0;
            OptimizerCache.SuppressOtherPlayerAudioDepth = 0;

            _pendingProjPostDrawSkipAttach = false;
            if (_projPostDrawSkipHook != null)
            {
                try { _projPostDrawSkipHook.Dispose(); } catch { }
                _projPostDrawSkipHook = null;
            }
            OptimizerCache.ProjPostDrawSkipHookLoaded = false;

            RestoreAllOverrides();
            _lastBossState = false;
            OptimizerCache.AnyBossAlive = false;
            _validFilterKeys = Array.Empty<string>();
            _validFilters = Array.Empty<Filter>();
            _validModFilterKeys = Array.Empty<string>();
            _validModFilters = Array.Empty<Filter>();
            _validShakeFilterKeys = Array.Empty<string>();
            _validShakeFilters = Array.Empty<Filter>();
            BlockedFilterInstances.Clear();
            BlockedShakeFilterInstances.Clear();
            BlockedOverlayInstances.Clear();
            _wasBlockingCosmeticFilters = false;
            _wasBlockingWeatherOverlays = false;
            _wasBlockingShakeFilters = false;
            _wasBlockingBossSkies = false;
            _protectedBossSkies = Array.Empty<CustomSky>();
            _protectedBossSkyKeys = Array.Empty<string>();
            _bossActiveProtectedSkies = Array.Empty<CustomSky>();
            _bossActiveProtectedSkyKeys = Array.Empty<string>();
            AlwaysBossSkyKeySet.Clear();
            AlwaysBossSkySet.Clear();
            BossActiveSkyKeySet.Clear();
            BossActiveSkySet.Clear();
            _activateHooksAttached = false;
            _pendingOneTimeEffectSweep = true;
            _validOverlayKeys = Array.Empty<string>();
            _validOverlays = Array.Empty<Overlay>();
            _ambienceSky = null;
            _lanternSky = null;
            _getWaterfallCurrentMax = null;
            _setWaterfallCurrentMax = null;
        }

        private static bool OnSaveSettings(On_Main.orig_SaveSettings orig)
        {
            bool restoreHeavy = false;
            bool restoreBg = false;
            bool restoreLight = false;
            LightMode prevAppliedLight = _appliedLightingMode;
            bool restoreFrameSkip = FrameSkipAndAdaptiveSystem.PrepareFrameSkipForSaveSettings(out FrameSkipMode prevAppliedFrameSkip);

            if (_heavyVisualsOverriddenByMod)
            {
                // Preserve any setting the user manually re-enabled in Terraria's Video Settings
                if (Main.UseHeatDistortion) _savedHeatDistortion = true;
                if (Main.SettingsEnabled_TilesSwayInWind) _savedTilesSwayInWind = true;
                if (Main.WaveQuality != 0) _savedWaveQuality = Main.WaveQuality;
                if (Main.UseStormEffects) _savedStormEffects = true;
                if (Main.SettingsEnabled_MinersWobble) _savedMinersWobble = true;

                Main.UseHeatDistortion = _savedHeatDistortion;
                Main.SettingsEnabled_TilesSwayInWind = _savedTilesSwayInWind;
                Main.WaveQuality = _savedWaveQuality;
                Main.UseStormEffects = _savedStormEffects;
                Main.SettingsEnabled_MinersWobble = _savedMinersWobble;
                restoreHeavy = true;
            }

            if (_bgWasDisabledByMod)
            {
                if (Main.BackgroundEnabled)
                    _savedBgState = true;
                else
                {
                    Main.BackgroundEnabled = _savedBgState;
                    restoreBg = true;
                }
            }

            if (_lightingOverriddenByMod)
            {
                if (Lighting.Mode != _appliedLightingMode)
                    _savedLightingMode = Lighting.Mode;
                else
                {
                    try
                    {
                        Lighting.Mode = _savedLightingMode;
                        restoreLight = true;
                    }
                    catch { }
                }
            }

            try
            {
                return orig();
            }
            finally
            {
                if (restoreHeavy && _heavyVisualsOverriddenByMod)
                {
                    Main.UseHeatDistortion = false;
                    Main.SettingsEnabled_TilesSwayInWind = false;
                    Main.WaveQuality = 0;
                    Main.UseStormEffects = false;
                    Main.SettingsEnabled_MinersWobble = false;
                }

                if (restoreBg && _bgWasDisabledByMod)
                {
                    Main.BackgroundEnabled = false;
                }

                if (restoreLight && _lightingOverriddenByMod)
                {
                    try
                    {
                        Lighting.Mode = prevAppliedLight;
                    }
                    catch { }
                }

                if (restoreFrameSkip)
                {
                    FrameSkipAndAdaptiveSystem.RestoreFrameSkipAfterSaveSettings(prevAppliedFrameSkip);
                }
            }
        }

        private static void RestoreAllOverrides()
        {
            RestoreBackground();
            RestoreSkyStars();
            RestoreClouds();
            RestoreRainCap();
            RestoreHeavyVisuals();
            RestoreWaterfalls();
            RestoreLightingMode();
        }

        private static void SyncWaterfalls()
        {
            WaterfallManager wf = Main.instance?.waterfallManager;
            if (wf == null)
                return;

            if (!OptimizerCache.CapEnvironment || OptimizerCache.IsCalmFlagshipOrPC || OptimizerCache.PreserveVanillaVisuals)
            {
                if (_waterfallsWereCappedByMod)
                    RestoreWaterfalls();
                return;
            }

            if (!_waterfallsWereCappedByMod)
            {
                _savedMaxWaterfallCount = wf.maxWaterfallCount;
                _waterfallsWereCappedByMod = true;
            }

            bool tight = OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressHeavy;
            int cap = OptimizerCache.GetEnvWaterfallCap(tight);

            int clampedCap = Math.Clamp(cap, 0, Math.Max(0, _savedMaxWaterfallCount));

            // Lowering maxWaterfallCount stops FindWaterfalls() from scanning and repopulating above cap
            if (wf.maxWaterfallCount != clampedCap)
                wf.maxWaterfallCount = clampedCap;

            // Immediately trim already-discovered waterfalls before the next FindWaterfalls() pass
            if (_getWaterfallCurrentMax != null && _getWaterfallCurrentMax(wf) > clampedCap)
                _setWaterfallCurrentMax(wf, clampedCap);
        }

        private static void RestoreWaterfalls()
        {
            if (!_waterfallsWereCappedByMod)
                return;

            WaterfallManager wf = Main.instance?.waterfallManager;
            if (wf != null)
                wf.maxWaterfallCount = _savedMaxWaterfallCount;

            _waterfallsWereCappedByMod = false;
        }

        private static void SyncClouds()
        {
            if (!OptimizerCache.CapEnvironment || OptimizerCache.IsCalmFlagshipOrPC || OptimizerCache.PreserveVanillaVisuals)
            {
                if (_cloudsWereCappedByMod)
                    RestoreClouds();
                return;
            }

            Cloud[] clouds = Main.cloud;
            if (clouds == null || clouds.Length == 0)
                return;

            int maxLen = clouds.Length;
            if (!_cloudsWereCappedByMod)
            {
                _savedNumClouds = Math.Clamp(Main.numClouds, 0, maxLen);
                _cloudsWereCappedByMod = true;
            }

            bool tight = OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressHeavy;
            int cloudCap = OptimizerCache.GetEnvCloudCap(tight);
            int targetClouds = Math.Clamp(Math.Min(_savedNumClouds, cloudCap), 0, maxLen);

            bool lowered = Main.numClouds > targetClouds;
            if (Main.numClouds != targetClouds)
                Main.numClouds = targetClouds;

            if (lowered || (targetClouds == 0 && Main.GameUpdateCount % 60 == 2))
            {
                int activeClouds = 0;
                for (int i = 0; i < maxLen; i++)
                {
                    Cloud c = clouds[i];
                    if (c == null || !c.active)
                        continue;

                    if (activeClouds >= targetClouds)
                        c.active = false;
                    else
                        activeClouds++;
                }
            }
        }

        private static void RestoreClouds()
        {
            if (!_cloudsWereCappedByMod)
                return;

            int maxLen = Main.cloud != null ? Main.cloud.Length : 200;
            Main.numClouds = Math.Clamp(_savedNumClouds, 0, maxLen);
            _cloudsWereCappedByMod = false;
        }

        private static void SyncRainCap()
        {
            if (!OptimizerCache.CapEnvironment || OptimizerCache.IsCalmFlagshipOrPC || OptimizerCache.PreserveVanillaVisuals)
            {
                if (_rainWasCappedByMod)
                    RestoreRainCap();
                return;
            }

            Rain[] rains = Main.rain;
            if (rains == null || rains.Length == 0)
                return;

            int maxSafe = Math.Max(0, rains.Length - 1);
            if (!_rainWasCappedByMod)
            {
                _savedMaxRain = Math.Clamp(Main.maxRain, 0, maxSafe);
                _rainWasCappedByMod = true;
            }

            bool tight = OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressHeavy;
            int rainCap = OptimizerCache.GetEnvRainCap(tight);
            int targetRain = Math.Clamp(Math.Min(_savedMaxRain, rainCap), 0, maxSafe);

            bool lowered = Main.maxRain > targetRain;
            if (Main.maxRain != targetRain)
                Main.maxRain = targetRain;

            // Deactivate raindrops above targetRain so Main.UpdateRain/DrawRain & Rain.NewRain stay capped without sawtooth
            if (lowered || targetRain == 0)
            {
                for (int i = targetRain; i < rains.Length; i++)
                {
                    Rain r = rains[i];
                    if (r != null && r.active)
                        r.active = false;
                }
            }
        }

        private static void RestoreRainCap()
        {
            if (!_rainWasCappedByMod)
                return;

            Rain[] rains = Main.rain;
            int maxSafe = rains != null && rains.Length > 0 ? Math.Max(0, rains.Length - 1) : 140;
            Main.maxRain = Math.Clamp(_savedMaxRain, 0, maxSafe);
            _rainWasCappedByMod = false;
        }

        private static void SyncSkyStars()
        {
            if (!OptimizerCache.CapEnvironment || OptimizerCache.IsCalmFlagshipOrPC || OptimizerCache.PreserveVanillaVisuals)
            {
                if (_starsWereCappedByMod)
                    RestoreSkyStars();
                return;
            }

            bool tight = OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressHeavy;
            int starCap = OptimizerCache.GetEnvSkyStarCap(tight);
            int maxLen = Main.star != null ? Main.star.Length : 130;
            starCap = Math.Clamp(starCap, 0, maxLen);

            if (!_starsWereCappedByMod)
            {
                _savedNumStars = Main.numStars;
                _starsWereCappedByMod = true;
            }

            int targetStars = Math.Clamp(Math.Min(_savedNumStars, starCap), 0, maxLen);
            if (Main.numStars != targetStars)
                Main.numStars = targetStars;
        }

        private static void RestoreSkyStars()
        {
            if (!_starsWereCappedByMod)
                return;

            int maxLen = Main.star != null ? Main.star.Length : 130;
            Main.numStars = Math.Clamp(_savedNumStars, 0, maxLen);
            _starsWereCappedByMod = false;
        }

        private static void ApplyGraphicsOverrides()
        {
            if (Main.gameMenu)
                return;

            bool shouldDisableHeavy = OptimizerCache.DisableHeavyVisuals && !OptimizerCache.IsCalmFlagshipOrPC && !OptimizerCache.PreserveVanillaVisuals;

            if (shouldDisableHeavy)
            {
                if (!_heavyVisualsOverriddenByMod)
                {
                    _savedHeatDistortion = Main.UseHeatDistortion;
                    _savedTilesSwayInWind = Main.SettingsEnabled_TilesSwayInWind;
                    _savedWaveQuality = Main.WaveQuality;
                    _savedStormEffects = Main.UseStormEffects;
                    _savedMinersWobble = Main.SettingsEnabled_MinersWobble;
                    _heavyVisualsOverriddenByMod = true;
                }

                Main.UseHeatDistortion = false;
                Main.SettingsEnabled_TilesSwayInWind = false;
                Main.WaveQuality = 0;
                Main.UseStormEffects = false;
                Main.SettingsEnabled_MinersWobble = false;
            }
            else if (_heavyVisualsOverriddenByMod)
            {
                RestoreHeavyVisuals();
            }

            // Strictly opt-in parallax background hiding (always off by default, never forced by any DeviceProfile).
            // Yields to HighFPSSupport and active Wrath of the Gods skies (Nameless Deity / Avatar of Emptiness),
            // because Terraria draws CustomSky layers inside Main.DrawSurfaceBG() which skips when BackgroundEnabled == false.
            bool wantDisableBg = OptimizerCache.HideBackground ||
                (!OptimizerCache.PreserveVanillaVisuals && OptimizerCache.DisableBackgroundDuringBoss && OptimizerCache.AnyBossAlive);
            bool shouldDisableBg = wantDisableBg &&
                !OptimizerCache.ShouldYieldBackgroundDisable &&
                (OptimizerCache.EffectiveBossSkyMode == BossSkyDetailMode.Off || !IsProtectedBossSkyActive());

            if (shouldDisableBg)
            {
                if (!_bgWasDisabledByMod)
                {
                    _savedBgState = Main.BackgroundEnabled;
                    _bgWasDisabledByMod = true;
                }
                if (Main.BackgroundEnabled)
                {
                    Main.BackgroundEnabled = false;
                    Main.renderNow = true;
                }
            }
            else if (_bgWasDisabledByMod)
            {
                RestoreBackground();
            }
        }

        private static bool IsProtectedBossSkyActive()
        {
            for (int i = 0; i < _protectedBossSkies.Length; i++)
            {
                try
                {
                    if (_protectedBossSkies[i].IsActive())
                        return true;
                }
                catch { }
            }

            if (OptimizerCache.AnyBossAlive)
            {
                for (int i = 0; i < _bossActiveProtectedSkies.Length; i++)
                {
                    try
                    {
                        if (_bossActiveProtectedSkies[i].IsActive())
                            return true;
                    }
                    catch { }
                }
            }

            return false;
        }

        private static void RestoreHeavyVisuals()
        {
            if (!_heavyVisualsOverriddenByMod)
                return;

            Main.UseHeatDistortion = _savedHeatDistortion;
            Main.SettingsEnabled_TilesSwayInWind = _savedTilesSwayInWind;
            Main.WaveQuality = _savedWaveQuality;
            Main.UseStormEffects = _savedStormEffects;
            Main.SettingsEnabled_MinersWobble = _savedMinersWobble;
            _heavyVisualsOverriddenByMod = false;
        }

        private static void SyncLightingMode()
        {
            if (Main.gameMenu)
                return;

            LightingOverrideMode mode = OptimizerCache.EffectiveLightingOverride;
            if (mode == LightingOverrideMode.Unchanged)
            {
                if (_lightingOverriddenByMod)
                    RestoreLightingMode();
                return;
            }

            bool bossOrHeavy = OptimizerCache.AnyBossAlive;
            LightMode? desired = mode switch
            {
                LightingOverrideMode.Color => LightMode.Color,
                LightingOverrideMode.White => LightMode.White,
                LightingOverrideMode.Retro => LightMode.Retro,
                LightingOverrideMode.Trippy => LightMode.Trippy,
                LightingOverrideMode.BossWhite => bossOrHeavy ? LightMode.White : null,
                LightingOverrideMode.BossRetro => bossOrHeavy ? LightMode.Retro : null,
                LightingOverrideMode.BossTrippy => bossOrHeavy ? LightMode.Trippy : null,
                _ => null
            };

            if (desired.HasValue)
            {
                if (!_lightingOverriddenByMod)
                {
                    _savedLightingMode = Lighting.Mode;
                    _lightingOverriddenByMod = true;
                }

                if (Lighting.Mode != desired.Value)
                    Lighting.Mode = desired.Value;

                _appliedLightingMode = desired.Value;
            }
            else if (_lightingOverriddenByMod)
            {
                RestoreLightingMode();
            }
        }

        private static void RestoreLightingMode()
        {
            if (!_lightingOverriddenByMod)
                return;

            try
            {
                Lighting.Mode = _savedLightingMode;
            }
            catch { }

            _lightingOverriddenByMod = false;
        }

        private static void DeactivateBlockedEffectsOnce(
            bool sweepCosmeticFilters,
            bool sweepWeatherOverlays,
            bool sweepShakeFilters,
            bool sweepAmbientSkies,
            bool sweepBossSkies)
        {
            // When blocked, deactivate any effect already in _activeFilters/_activeOverlays;
            // when re-enabled via config/profile change, deactivate once so Terraria's next biome tick re-adds it cleanly.
            if (sweepCosmeticFilters)
            {
                for (int i = 0; i < _validFilters.Length; i++)
                {
                    if (_validFilters[i].IsActive())
                        Filters.Scene.Deactivate(_validFilterKeys[i]);
                }

                for (int i = 0; i < _validModFilters.Length; i++)
                {
                    if (_validModFilters[i].IsActive())
                        Filters.Scene.Deactivate(_validModFilterKeys[i]);
                }
            }

            if (sweepShakeFilters)
            {
                for (int i = 0; i < _validShakeFilters.Length; i++)
                {
                    if (_validShakeFilters[i].IsActive())
                        Filters.Scene.Deactivate(_validShakeFilterKeys[i]);
                }
            }

            if (sweepWeatherOverlays)
            {
                for (int i = 0; i < _validOverlays.Length; i++)
                {
                    OverlayMode mode = _validOverlays[i].Mode;
                    if (mode == OverlayMode.Active || mode == OverlayMode.FadeIn)
                        Overlays.Scene.Deactivate(_validOverlayKeys[i]);
                }
            }

            if (sweepAmbientSkies)
            {
                if (_ambienceSky != null)
                {
                    try
                    {
                        if (_ambienceSky.IsActive())
                            SkyManager.Instance.Deactivate("Ambience");
                    }
                    catch { }
                }

                if (_lanternSky != null && (OptimizerCache.AnyBossAlive || OptimizerCache.EffectiveIsUltraLow))
                {
                    try
                    {
                        if (_lanternSky.IsActive())
                            SkyManager.Instance.Deactivate("Lantern");
                    }
                    catch { }
                }
            }

            if (sweepBossSkies && SkyManager.Instance != null)
            {
                for (int i = 0; i < _protectedBossSkies.Length; i++)
                {
                    try
                    {
                        if (_protectedBossSkies[i].IsActive())
                            SkyManager.Instance.Deactivate(_protectedBossSkyKeys[i]);
                    }
                    catch { }
                }

                if (OptimizerCache.AnyBossAlive)
                {
                    for (int i = 0; i < _bossActiveProtectedSkies.Length; i++)
                    {
                        try
                        {
                            if (_bossActiveProtectedSkies[i].IsActive())
                                SkyManager.Instance.Deactivate(_bossActiveProtectedSkyKeys[i]);
                        }
                        catch { }
                    }
                }
            }
        }

        private static void RestoreBackground()
        {
            if (!_bgWasDisabledByMod)
                return;

            if (Main.BackgroundEnabled != _savedBgState)
            {
                Main.BackgroundEnabled = _savedBgState;
                Main.renderNow = true;
            }
            _bgWasDisabledByMod = false;
        }

    }
}
