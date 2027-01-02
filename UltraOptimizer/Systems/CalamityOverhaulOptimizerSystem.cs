using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Weak-referenced Calamity Overhaul (v0.9209+) optimizer:
    /// - Live CWRClientConfig sync (ScreenVibration, RarityTextEffects, DomainConciseDisplay, AmbienceDensity)
    ///   protected by ExternalConfigGuard (never saves temporary overrides to disk).
    /// - Tick-cached 1,000-slot Main.projectile scans in ProjectileLayerRender &amp; WarpEffectRender
    ///   (cuts 50%+ redundant scanning on 90-120+ FPS sub-tick frames).
    /// - Low-tier / Boss-Boost 3-RT WarpShader skip in WarpEffectRender.ProcessWarpSets while still
    ///   executing IWarpDrawable.DrawCustom(SpriteBatch) so projectile visuals stay intact.
    /// - Cosmetic full-screen heat haze skip (ThermalHeatHazeRender &amp; AshreignHeatHazeRender)
    ///   under Cut Filters &amp; Weather FX.
    /// - Low-tier / Boss-Boost Brutal boss cosmetic screen ping-pong skip across all 9 safe EndCaptureDraw
    ///   renderers (Prime, Golem, Skeletron, MLordBlackFlash, MLordScreen, BrainScreen, DeerclopsVeil,
    ///   CultistVeil, PlanteraBloom - all virtual overrides immune to JITModsAsync inlining, each keeping
    ///   its companion *Update() ticking; Empress arena &amp; EoC ghosts untouched).
    /// - Overhaul custom boss attack &amp; render guards (Festersand &amp; Bloomsand Serpent storm-dust
    ///   &amp; profile-scaled breach burst throttling, FssSkinFX head/segment ghosts &amp; low-tier glow/AddLight skip,
    ///   and Abyssal Crystal Shrimp 44-part DrawAfterimages &amp; low-tier DrawCrystalGlow GPU-flush skip).
    /// - Scoped Overhaul sword-swing animation optimizer driven by OverhaulSwordFx (Auto follows DeviceProfile,
    ///   or manual Vanilla/Reduced/Minimal independent of ParticleProfile): wraps all ~194 melee BaseHeldProj
    ///   AI/OnHitNPC/OnKill frames to throttle sword-only BasePRT bursts without affecting boss/magic/world
    ///   particles, plus 8 direct hooks on GsBroadswordHeldBase, GsThrustHeldBase, OniSlash, CrimsonRendHitVFX,
    ///   and RTerraBladeHeld.
    /// </summary>
    public class CalamityOverhaulOptimizerSystem : ModSystem
    {
        // Live CWRClientConfig state
        private static Type _cwrConfigType;
        private static object _cwrConfigInstance;
        private static PropertyInfo _screenVibrationProp;
        private static PropertyInfo _domainConciseProp;
        private static PropertyInfo _ambienceDensityProp;
        private static PropertyInfo _rarityTextProp;

        private static bool _origScreenVibration;
        private static bool _hasOrigScreenVibration;
        private static bool _origDomainConcise;
        private static bool _hasOrigDomainConcise;
        private static float _origAmbienceDensity;
        private static bool _hasOrigAmbienceDensity;
        private static bool _origRarityText;
        private static bool _hasOrigRarityText;

        private static bool _hasAppliedVibration;
        private static bool _lastVibrationDisabled;
        private static bool _hasAppliedConcise;
        private static bool _lastConciseForced;
        private static bool _hasAppliedAmbience;
        private static float _lastAppliedAmbience = -1f;
        private static bool _hasAppliedRarityText;
        private static bool _lastRarityTextDisabled;
        private static bool _lastBossState;

        // Tick-cached CollectDrawables() state & scoped melee sword animation state
        private static uint _lastProjLayerTick = uint.MaxValue;
        private static uint _lastWarpCollectTick = uint.MaxValue;
        private static uint _swordHitFxCounter;
        private static bool[] _cwrMeleeHeldProjTypes = Array.Empty<bool>();
        private static readonly int[] _pushedMeleeProjStack = new int[8];
        private static int _pushedMeleeProjTop;
        private static int _meleeHeldTypeCount;

        private delegate void OrigProjOnHitNpc(Projectile projectile, NPC target, in NPC.HitInfo hit, int damageDone);
        private delegate void HookProjOnHitNpc(OrigProjOnHitNpc orig, Projectile projectile, NPC target, in NPC.HitInfo hit, int damageDone);
        private delegate void OrigRainveilModifySun(object self, ref Color tileColor, ref Color backgroundColor);
        private delegate void HookRainveilModifySun(OrigRainveilModifySun orig, object self, ref Color tileColor, ref Color backgroundColor);

        // Generic WarpBridge cleanup, atomic owned hooks & Brutal boss screen-effect Update() slot table (10 zero-closure slots)
        private static Action _clearWarpBridge;
        private static readonly List<IDisposable> _ownedHooks = new(4);
        private static readonly Action[] _brutalScreenUpdates = new Action[10];
        private static bool _rainveilFaulted;

        // 8. Lossless O(1) idle RenderHandle entity-scan guards
        private static bool _projAiHookAttached;
        private static bool _hasIdleNpcRenderHooks;
        private static int _lanternWardenNpcType = -1;
        private static int _drownedTurnkeyNpcType = -1;
        private static bool _hasActiveKingSlime;
        private static bool _hasActiveLanternWarden;
        private static bool _hasActiveDrownedTurnkey;
        private static bool[] _cwrKikasaProjTypes = Array.Empty<bool>();
        private static uint _lastKikasaSeenTick = uint.MaxValue;
        private static Func<int> _getKikasaGroundCount;
        private static Func<int> _getKikasaAttachedCount;
        private static Func<int> _getKikasaSplashCount;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("CalamityOverhaul");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            if (!ModLoader.TryGetMod("CalamityOverhaul", out Mod cwr) || cwr.Code == null)
                return;

            Assembly cwrAsm = cwr.Code;

            bool cfgOk = SetupCwrClientConfig(cwrAsm);
            int scanHooks = SetupCollectDrawablesCaching(cwrAsm);
            bool warpOk = SetupWarpPassGuard(cwrAsm);
            int hazeHooks = SetupCosmeticHeatHazeGuards(cwrAsm);
            int bossFxHooks = SetupBrutalBossScreenFxGuards(cwrAsm);
            int customBossHooks = SetupOverhaulCustomBossGuards(cwrAsm);
            int swordAnimHooks = SetupSwordAnimationGuards(cwrAsm);
            int idleRenderHooks = SetupIdleRenderHandleGuards(cwr, cwrAsm);
            int rainveilHooks = SetupRainveilAmbienceGuard(cwrAsm);

            if (cfgOk || scanHooks > 0 || warpOk || hazeHooks > 0 || bossFxHooks > 0 || customBossHooks > 0 || swordAnimHooks > 0 || idleRenderHooks > 0 || rainveilHooks > 0)
            {
                Mod.Logger.Info(
                    $"CalamityOverhaulOpt: active (configSync={cfgOk}, scanCacheHooks={scanHooks}, warpGuard={warpOk}, heatHazeGuards={hazeHooks}, rainveilGuards={rainveilHooks}, brutalScreenFxGuards={bossFxHooks}, customBossGuards={customBossHooks}, swordAnimHooks={swordAnimHooks}, scopedMeleeSwords={_meleeHeldTypeCount}, idleRenderGuards={idleRenderHooks}).");
            }
        }

        // =====================================================================
        // 1. Live CWRClientConfig Sync (ExternalConfigGuard-Protected)
        // =====================================================================
        private bool SetupCwrClientConfig(Assembly cwrAsm)
        {
            try
            {
                _cwrConfigType = cwrAsm.GetType("CalamityOverhaul.Common.CWRClientConfig");
                if (_cwrConfigType == null)
                    return false;

                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _screenVibrationProp = _cwrConfigType.GetProperty("ScreenVibration", iFlags);
                _domainConciseProp = _cwrConfigType.GetProperty("DomainConciseDisplay", iFlags);
                _ambienceDensityProp = _cwrConfigType.GetProperty("AmbienceDensity", iFlags);
                _rarityTextProp = _cwrConfigType.GetProperty("RarityTextEffects", iFlags);

                TryBindCwrConfigInstance();
                OptimizerCache.RegisterExternalConfigGuard(RestoreCwrClientConfig, OnExternalConfigSaved);

                // Register Overhaul's custom in-game settings panel so opening it restores CWRClientConfig before display/save
                try
                {
                    Type settingsUiType = cwrAsm.GetType("CalamityOverhaul.Content.UIs.OverhaulSettings.OverhaulSettingsUI");
                    MethodInfo onActive = settingsUiType?.GetMethod(
                        "OnActive",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null,
                        Type.EmptyTypes,
                        null);
                    if (onActive != null && onActive.ReturnType == typeof(bool))
                    {
                        var probe = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), onActive);
                        OptimizerCache.RegisterExternalConfigUiProbe(probe);
                    }
                }
                catch { }

                return _cwrConfigInstance != null || _cwrConfigType != null;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt CWRClientConfig bind skipped: {ex.Message}");
                _cwrConfigType = null;
                _cwrConfigInstance = null;
                return false;
            }
        }

        private static bool TryBindCwrConfigInstance()
        {
            if (_cwrConfigInstance != null)
                return true;

            if (_cwrConfigType == null)
                return false;

            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                object inst = _cwrConfigType.GetProperty("Instance", sFlags)?.GetValue(null)
                    ?? _cwrConfigType.GetField("Instance", sFlags)?.GetValue(null);

                if (inst == null)
                {
                    MethodInfo getInst = typeof(ModContent).GetMethod(
                        "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                    inst = getInst?.MakeGenericMethod(_cwrConfigType).Invoke(null, null);
                }

                if (inst == null || (inst is ModConfig mc && mc.Mode != ConfigScope.ClientSide))
                {
                    _cwrConfigInstance = null;
                    _cwrConfigType = null;
                    return false;
                }

                _cwrConfigInstance = inst;
                CaptureOriginalCwrValues(inst);
                return true;
            }
            catch
            {
                _cwrConfigInstance = null;
                _cwrConfigType = null;
                return false;
            }
        }

        private static void CaptureOriginalCwrValues(object inst)
        {
            if (_screenVibrationProp != null && _screenVibrationProp.CanRead && _screenVibrationProp.GetValue(inst) is bool sv)
            {
                _origScreenVibration = sv;
                _hasOrigScreenVibration = true;
            }
            if (_domainConciseProp != null && _domainConciseProp.CanRead && _domainConciseProp.GetValue(inst) is bool dc)
            {
                _origDomainConcise = dc;
                _hasOrigDomainConcise = true;
            }
            if (_ambienceDensityProp != null && _ambienceDensityProp.CanRead && _ambienceDensityProp.GetValue(inst) is float ad)
            {
                _origAmbienceDensity = ad;
                _hasOrigAmbienceDensity = true;
            }
            if (_rarityTextProp != null && _rarityTextProp.CanRead && _rarityTextProp.GetValue(inst) is bool rt)
            {
                _origRarityText = rt;
                _hasOrigRarityText = true;
            }
        }

        private static void SyncCwrClientConfig()
        {
            if (OptimizerCache.ExternalConfigUiOpen || !TryBindCwrConfigInstance())
                return;

            bool preserve = OptimizerCache.PreserveVanillaVisuals;
            bool calmPc = OptimizerCache.IsCalmFlagshipOrPC;

            // 1. ScreenVibration -> unified DisableScreenshake
            bool wantDisableVib = OptimizerCache.DisableScreenshake && !preserve;
            if (_screenVibrationProp != null && _screenVibrationProp.CanWrite &&
                (!_hasAppliedVibration || wantDisableVib != _lastVibrationDisabled))
            {
                try
                {
                    if (wantDisableVib)
                        _screenVibrationProp.SetValue(_cwrConfigInstance, false);
                    else if (_hasOrigScreenVibration)
                        _screenVibrationProp.SetValue(_cwrConfigInstance, _origScreenVibration);

                    _lastVibrationDisabled = wantDisableVib;
                    _hasAppliedVibration = true;
                }
                catch { _screenVibrationProp = null; }
            }

            // 2. DomainConciseDisplay -> lightweight Cyberspace/Sea domain fallback on UltraLow/MaxFPS/Bosses
            bool wantConcise = OptimizerCache.ModBossVisualReduction &&
                !preserve &&
                (OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AnyBossAlive);
            if (_domainConciseProp != null && _domainConciseProp.CanWrite &&
                (!_hasAppliedConcise || wantConcise != _lastConciseForced))
            {
                try
                {
                    if (wantConcise)
                        _domainConciseProp.SetValue(_cwrConfigInstance, true);
                    else if (_hasOrigDomainConcise)
                        _domainConciseProp.SetValue(_cwrConfigInstance, _origDomainConcise);

                    _lastConciseForced = wantConcise;
                    _hasAppliedConcise = true;
                }
                catch { _domainConciseProp = null; }
            }

            // 3. RarityTextEffects -> skip animated rarity text shaders outside calm PC / Vanilla
            bool wantDisableRarity = OptimizerCache.ModBossVisualReduction && !calmPc && !preserve;
            if (_rarityTextProp != null && _rarityTextProp.CanWrite &&
                (!_hasAppliedRarityText || wantDisableRarity != _lastRarityTextDisabled))
            {
                try
                {
                    if (wantDisableRarity)
                        _rarityTextProp.SetValue(_cwrConfigInstance, false);
                    else if (_hasOrigRarityText)
                        _rarityTextProp.SetValue(_cwrConfigInstance, _origRarityText);

                    _lastRarityTextDisabled = wantDisableRarity;
                    _hasAppliedRarityText = true;
                }
                catch { _rarityTextProp = null; }
            }

            // 4. AmbienceDensity -> author-built decorative ambience density throttle (never touches telegraphs/hazards)
            if (_ambienceDensityProp != null && _ambienceDensityProp.CanWrite)
            {
                float userOrig = _hasOrigAmbienceDensity ? _origAmbienceDensity : 1f;
                float targetDensity = userOrig;
                if (OptimizerCache.ModBossVisualReduction && !calmPc && !preserve)
                {
                    if (OptimizerCache.EffectiveIsUltraLow)
                        targetDensity = 0f;
                    else if (OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressHeavy)
                        targetDensity = Math.Min(userOrig, 0.25f);
                    else
                        targetDensity = Math.Min(userOrig, 0.5f);
                }

                if (!_hasAppliedAmbience || Math.Abs(targetDensity - _lastAppliedAmbience) > 0.005f)
                {
                    try
                    {
                        _ambienceDensityProp.SetValue(_cwrConfigInstance, targetDensity);
                        _lastAppliedAmbience = targetDensity;
                        _hasAppliedAmbience = true;
                    }
                    catch { _ambienceDensityProp = null; }
                }
            }
        }

        private static void RestoreCwrClientConfig()
        {
            if (_cwrConfigInstance != null)
            {
                if (_hasAppliedVibration && _lastVibrationDisabled && _hasOrigScreenVibration && _screenVibrationProp != null && _screenVibrationProp.CanWrite)
                {
                    try { _screenVibrationProp.SetValue(_cwrConfigInstance, _origScreenVibration); } catch { }
                }
                if (_hasAppliedConcise && _lastConciseForced && _hasOrigDomainConcise && _domainConciseProp != null && _domainConciseProp.CanWrite)
                {
                    try { _domainConciseProp.SetValue(_cwrConfigInstance, _origDomainConcise); } catch { }
                }
                if (_hasAppliedAmbience && _hasOrigAmbienceDensity && _ambienceDensityProp != null && _ambienceDensityProp.CanWrite &&
                    Math.Abs(_lastAppliedAmbience - _origAmbienceDensity) > 0.005f)
                {
                    try { _ambienceDensityProp.SetValue(_cwrConfigInstance, _origAmbienceDensity); } catch { }
                }
                if (_hasAppliedRarityText && _lastRarityTextDisabled && _hasOrigRarityText && _rarityTextProp != null && _rarityTextProp.CanWrite)
                {
                    try { _rarityTextProp.SetValue(_cwrConfigInstance, _origRarityText); } catch { }
                }
            }

            _hasAppliedVibration = false;
            _lastVibrationDisabled = false;
            _hasAppliedConcise = false;
            _lastConciseForced = false;
            _hasAppliedAmbience = false;
            _lastAppliedAmbience = -1f;
            _hasAppliedRarityText = false;
            _lastRarityTextDisabled = false;
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null || _cwrConfigType == null || saved.GetType() != _cwrConfigType)
                return;

            try
            {
                CaptureOriginalCwrValues(saved);
            }
            catch { }
        }

        // =====================================================================
        // 2. Tick-Cached 1,000-Projectile Scans (ProjectileLayerRender & WarpEffectRender)
        // =====================================================================
        private int SetupCollectDrawablesCaching(Assembly cwrAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                Type projLayerType = cwrAsm.GetType("CalamityOverhaul.Content.Renders.ProjectileLayerRender");
                MethodInfo collectProj = projLayerType?.GetMethod("CollectDrawables", sFlags, null, Type.EmptyTypes, null);
                if (collectProj != null && collectProj.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(collectProj, (Action<Action>)OnProjLayerCollectDrawables);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt ProjectileLayerRender scan cache skipped: {ex.Message}");
            }

            try
            {
                Type warpRenderType = cwrAsm.GetType("CalamityOverhaul.Content.Renders.WarpEffectRender");
                MethodInfo collectWarp = warpRenderType?.GetMethod("CollectDrawables", sFlags, null, Type.EmptyTypes, null);
                if (collectWarp != null && collectWarp.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(collectWarp, (Action<Action>)OnWarpCollectDrawables);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt WarpEffectRender scan cache skipped: {ex.Message}");
            }

            return hooked;
        }

        private static void OnProjLayerCollectDrawables(Action orig)
        {
            uint tick = Main.GameUpdateCount;
            if (!Main.gameMenu && tick == _lastProjLayerTick)
                return;

            _lastProjLayerTick = tick;
            orig();
        }

        private static void OnWarpCollectDrawables(Action orig)
        {
            uint tick = Main.GameUpdateCount;
            if (!Main.gameMenu && tick == _lastWarpCollectTick)
                return;

            _lastWarpCollectTick = tick;
            orig();
        }

        // =====================================================================
        // 3. Safe 3-RT WarpEffectRender.ProcessWarpSets Guard (Preserves DrawCustom)
        // =====================================================================
        private bool SetupWarpPassGuard(Assembly cwrAsm)
        {
            try
            {
                Type warpRenderType = cwrAsm.GetType("CalamityOverhaul.Content.Renders.WarpEffectRender");
                Type warpIfaceType = cwrAsm.GetType("CalamityOverhaul.Common.IWarpDrawable");
                if (warpRenderType == null || warpIfaceType == null)
                    return false;

                Type listOfWarp = typeof(List<>).MakeGenericType(warpIfaceType);
                MethodInfo processMethod = warpRenderType.GetMethod(
                    "ProcessWarpSets",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(GraphicsDevice), typeof(RenderTarget2D), listOfWarp, typeof(bool) },
                    null);

                if (processMethod == null || processMethod.ReturnType != typeof(void))
                    return false;

                Type bridgeType = typeof(CwrWarpBridge<>).MakeGenericType(warpIfaceType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onProcessMethod = bridgeType.GetMethod("OnProcessWarpSets", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || onProcessMethod == null)
                    return false;

                if (!(bool)initMethod.Invoke(null, null))
                    return false;

                Type origType = typeof(Action<,,,>).MakeGenericType(typeof(GraphicsDevice), typeof(RenderTarget2D), listOfWarp, typeof(bool));
                Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, typeof(GraphicsDevice), typeof(RenderTarget2D), listOfWarp, typeof(bool));
                Delegate hookDel = Delegate.CreateDelegate(hookType, onProcessMethod);

                MonoModHooks.Add(processMethod, hookDel);
                if (clearMethod != null)
                    _clearWarpBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt WarpEffectRender guard skipped: {ex.Message}");
                return false;
            }
        }

        // =====================================================================
        // 4. Cosmetic Full-Screen Heat Haze Skip (ThermalHeatHaze & AshreignHeatHaze)
        // =====================================================================
        private int SetupCosmeticHeatHazeGuards(Assembly cwrAsm)
        {
            int hooked = 0;
            string[] hazeTypes =
            {
                "CalamityOverhaul.Content.Industrials.Generator.Thermal.ThermalHeatHazeRender",
                "CalamityOverhaul.Content.GameModes.BrutalMobs.Ambience.Ashreign.AshreignHeatHazeRender",
                "CalamityOverhaul.Content.GameModes.BrutalMobs.Ambience.Frostveil.FrostveilScreenFrostRender"
            };

            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Type[] sig = { typeof(SpriteBatch), typeof(GraphicsDevice), typeof(RenderTarget2D) };

            for (int i = 0; i < hazeTypes.Length; i++)
            {
                try
                {
                    Type t = cwrAsm.GetType(hazeTypes[i]);
                    MethodInfo m = t?.GetMethod("EndCaptureDraw", iFlags, null, sig, null);
                    if (m != null && m.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(
                            m,
                            (Action<Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D>, object, SpriteBatch, GraphicsDevice, RenderTarget2D>)OnCosmeticHeatHazeEndCapture);
                        hooked++;
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"CalamityOverhaulOpt heat haze guard ({hazeTypes[i]}) skipped: {ex.Message}");
                }
            }

            return hooked;
        }

        private static void OnCosmeticHeatHazeEndCapture(
            Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig,
            object self,
            SpriteBatch sb,
            GraphicsDevice gd,
            RenderTarget2D screenSwap)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.CutCosmeticFiltersAndWeather &&
                !OptimizerCache.IsCalmFlagshipOrPC &&
                !OptimizerCache.PreserveVanillaVisuals &&
                !Main.gameMenu)
            {
                return;
            }

            orig(self, sb, gd, screenSwap);
        }

        // =====================================================================
        // 5. Brutal Boss Cosmetic Screen Ping-Pong Cuts (Low Tiers / Boss Boost)
        //    All 10 hooks target virtual EndCaptureDraw overrides (immune to JITModsAsync inlining)
        //    and keep each companion Update() ticking so timers never freeze.
        //    EmpressScreenRender (arena boundary) & EocFogRender (boss ghosts) remain untouched.
        // =====================================================================
        private static readonly (string RenderType, string EffectsType)[] BrutalScreenFxTargets =
        {
            ("CalamityOverhaul.Content.Renders.PrimeScreenEffectRender",
             "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalSkeletronPrime.Core.PrimeScreenEffects"),
            ("CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalGolem.Rendering.GolemScreenEffectRender",
             "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalGolem.Core.GolemScreenEffects"),
            ("CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalSkeletron.Rendering.SkeletronScreenRender",
             "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalSkeletron.Core.SkeletronScreenEffects"),
            ("CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalMoonLord.Rendering.MLordBlackFlashRender",
             "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalMoonLord.Rendering.MLordBlackFlashFX"),
            ("CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalMoonLord.Rendering.MLordScreenRender",
             "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalMoonLord.Core.MLordScreenEffects"),
            ("CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalBrainOfCthulhu.Core.BrainScreenRender",
             "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalBrainOfCthulhu.Core.BrainHeartbeat"),
            ("CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalDeerclops.Rendering.DeerclopsVeilRender",
             "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalDeerclops.Rendering.DeerclopsVeilFX"),
            ("CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalLunaticCultist.Rendering.CultistVeilRender",
             "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalLunaticCultist.Core.CultistScreenFX"),
            ("CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalPlantera.Rendering.PlanteraBloomRender",
             "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalPlantera.Core.PlanteraScreenFX"),
            ("CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalDukeFishron.Rendering.FishronGrabVeilRender",
             "CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalDukeFishron.Rendering.FishronGrabVeilFX")
        };

        private static readonly Action<Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D>, object, SpriteBatch, GraphicsDevice, RenderTarget2D>[] BrutalEndCapHooks =
        {
            OnBrutalEndCap0,
            OnBrutalEndCap1,
            OnBrutalEndCap2,
            OnBrutalEndCap3,
            OnBrutalEndCap4,
            OnBrutalEndCap5,
            OnBrutalEndCap6,
            OnBrutalEndCap7,
            OnBrutalEndCap8,
            OnBrutalEndCap9
        };

        private int SetupBrutalBossScreenFxGuards(Assembly cwrAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Type[] endCapSig = { typeof(SpriteBatch), typeof(GraphicsDevice), typeof(RenderTarget2D) };

            for (int i = 0; i < BrutalScreenFxTargets.Length; i++)
            {
                var target = BrutalScreenFxTargets[i];
                try
                {
                    Type renderType = cwrAsm.GetType(target.RenderType);
                    Type fxType = cwrAsm.GetType(target.EffectsType);
                    MethodInfo endCap = renderType?.GetMethod("EndCaptureDraw", iFlags, null, endCapSig, null);
                    MethodInfo updMethod = fxType?.GetMethod("Update", sFlags, null, Type.EmptyTypes, null);

                    if (endCap != null && endCap.ReturnType == typeof(void) &&
                        updMethod != null && updMethod.ReturnType == typeof(void))
                    {
                        _brutalScreenUpdates[i] = (Action)Delegate.CreateDelegate(typeof(Action), updMethod);
                        MonoModHooks.Add(endCap, BrutalEndCapHooks[i]);
                        hooked++;
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"CalamityOverhaulOpt Brutal screen FX guard ({target.RenderType}) skipped: {ex.Message}");
                    _brutalScreenUpdates[i] = null;
                }
            }

            return hooked;
        }

        internal static bool ShouldCutCwrLowTierScreenFx()
        {
            return OptimizerCache.ConfigLoaded &&
                OptimizerCache.ModBossVisualReduction &&
                !OptimizerCache.PreserveVanillaVisuals &&
                (OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AdaptiveStressHeavy) &&
                !Main.gameMenu;
        }

        private static void HandleBrutalEndCap(
            int slot,
            Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig,
            object self,
            SpriteBatch sb,
            GraphicsDevice gd,
            RenderTarget2D screenSwap)
        {
            if (ShouldCutCwrLowTierScreenFx())
            {
                _brutalScreenUpdates[slot]?.Invoke();
                return;
            }

            orig(self, sb, gd, screenSwap);
        }

        private static void OnBrutalEndCap0(Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig, object self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D swap) => HandleBrutalEndCap(0, orig, self, sb, gd, swap);
        private static void OnBrutalEndCap1(Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig, object self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D swap) => HandleBrutalEndCap(1, orig, self, sb, gd, swap);
        private static void OnBrutalEndCap2(Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig, object self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D swap) => HandleBrutalEndCap(2, orig, self, sb, gd, swap);
        private static void OnBrutalEndCap3(Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig, object self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D swap) => HandleBrutalEndCap(3, orig, self, sb, gd, swap);
        private static void OnBrutalEndCap4(Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig, object self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D swap) => HandleBrutalEndCap(4, orig, self, sb, gd, swap);
        private static void OnBrutalEndCap5(Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig, object self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D swap) => HandleBrutalEndCap(5, orig, self, sb, gd, swap);
        private static void OnBrutalEndCap6(Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig, object self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D swap) => HandleBrutalEndCap(6, orig, self, sb, gd, swap);
        private static void OnBrutalEndCap7(Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig, object self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D swap) => HandleBrutalEndCap(7, orig, self, sb, gd, swap);
        private static void OnBrutalEndCap8(Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig, object self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D swap) => HandleBrutalEndCap(8, orig, self, sb, gd, swap);
        private static void OnBrutalEndCap9(Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig, object self, SpriteBatch sb, GraphicsDevice gd, RenderTarget2D swap) => HandleBrutalEndCap(9, orig, self, sb, gd, swap);

        // =====================================================================
        // 6. Overhaul Custom Boss Presentation & Afterimage Guards
        //    (Festersand Serpent, Bloomsand Serpent, Abyssal Crystal Shrimp)
        // =====================================================================
        private int SetupOverhaulCustomBossGuards(Assembly cwrAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            // 6a. FssHead.UpdateStormPresentation & BssHead.UpdateStormPresentation
            //     Pure client-side storm filter + full-screen wind-sand / glowing IchorTorch dust spam
            string[] stormHeadTypes =
            {
                "CalamityOverhaul.Content.NPCs.FestersandSerpents.FssHead",
                "CalamityOverhaul.Content.NPCs.BloomsandSerpents.BssHead"
            };
            for (int i = 0; i < stormHeadTypes.Length; i++)
            {
                try
                {
                    Type t = cwrAsm.GetType(stormHeadTypes[i]);
                    MethodInfo m = t?.GetMethod("UpdateStormPresentation", iFlags, null, Type.EmptyTypes, null);
                    if (m != null && m.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(m, (Action<Action<object>, object>)OnSerpentStormPresentation);
                        hooked++;
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"CalamityOverhaulOpt storm guard ({stormHeadTypes[i]}) skipped: {ex.Message}");
                }
            }

            // 6b. FssSkinFX.DrawSegmentGhost(SpriteBatch, Vector2, NPC, float) & DrawHeadGhosts(SpriteBatch, Vector2, FssStateContext)
            try
            {
                Type skinFxType = cwrAsm.GetType("CalamityOverhaul.Content.NPCs.FestersandSerpents.Rendering.FssSkinFX");
                if (skinFxType != null)
                {
                    MethodInfo segGhost = skinFxType.GetMethod(
                        "DrawSegmentGhost",
                        sFlags,
                        null,
                        new[] { typeof(SpriteBatch), typeof(Vector2), typeof(NPC), typeof(float) },
                        null);
                    if (segGhost != null && segGhost.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(
                            segGhost,
                            (Action<Action<SpriteBatch, Vector2, NPC, float>, SpriteBatch, Vector2, NPC, float>)OnFssDrawSegmentGhost);
                        hooked++;
                    }

                    Type fssCtxType = cwrAsm.GetType("CalamityOverhaul.Content.NPCs.FestersandSerpents.Core.FssStateContext");
                    if (fssCtxType != null)
                    {
                        MethodInfo headGhosts = skinFxType.GetMethod(
                            "DrawHeadGhosts",
                            sFlags,
                            null,
                            new[] { typeof(SpriteBatch), typeof(Vector2), fssCtxType },
                            null);
                        if (headGhosts != null && headGhosts.ReturnType == typeof(void))
                        {
                            Type bridgeType = typeof(CwrBossGhostBridge3<>).MakeGenericType(fssCtxType);
                            MethodInfo hookMethod = bridgeType.GetMethod("OnDraw", BindingFlags.Static | BindingFlags.Public);
                            if (hookMethod != null)
                            {
                                Type origType = typeof(Action<,,>).MakeGenericType(typeof(SpriteBatch), typeof(Vector2), fssCtxType);
                                Type hookType = typeof(Action<,,,>).MakeGenericType(origType, typeof(SpriteBatch), typeof(Vector2), fssCtxType);
                                MonoModHooks.Add(headGhosts, Delegate.CreateDelegate(hookType, hookMethod));
                                hooked++;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt FssSkinFX ghost guards skipped: {ex.Message}");
            }

            // 6b-2. FssSkinFX.DrawHeadGlowOverlay & DrawSegmentGlowOverlay (cuts 28-35 extra additive draws + AddLights/frame on low tiers)
            try
            {
                Type skinFxType = cwrAsm.GetType("CalamityOverhaul.Content.NPCs.FestersandSerpents.Rendering.FssSkinFX");
                Type fssCtxType = cwrAsm.GetType("CalamityOverhaul.Content.NPCs.FestersandSerpents.Core.FssStateContext");
                if (skinFxType != null && fssCtxType != null)
                {
                    MethodInfo headGlow = skinFxType.GetMethod(
                        "DrawHeadGlowOverlay",
                        sFlags,
                        null,
                        new[] { typeof(SpriteBatch), typeof(Vector2), fssCtxType },
                        null);
                    if (headGlow != null && headGlow.ReturnType == typeof(void))
                    {
                        Type bridgeType = typeof(CwrLowTierDrawBridge3<>).MakeGenericType(fssCtxType);
                        MethodInfo hookMethod = bridgeType.GetMethod("OnDrawVec2", BindingFlags.Static | BindingFlags.Public);
                        if (hookMethod != null)
                        {
                            Type origType = typeof(Action<,,>).MakeGenericType(typeof(SpriteBatch), typeof(Vector2), fssCtxType);
                            Type hookType = typeof(Action<,,,>).MakeGenericType(origType, typeof(SpriteBatch), typeof(Vector2), fssCtxType);
                            MonoModHooks.Add(headGlow, Delegate.CreateDelegate(hookType, hookMethod));
                            hooked++;
                        }
                    }

                    MethodInfo segGlow = skinFxType.GetMethod(
                        "DrawSegmentGlowOverlay",
                        sFlags,
                        null,
                        new[] { typeof(SpriteBatch), typeof(Vector2), fssCtxType, typeof(NPC) },
                        null);
                    if (segGlow != null && segGlow.ReturnType == typeof(void))
                    {
                        Type bridgeType = typeof(CwrLowTierDrawBridge3<>).MakeGenericType(fssCtxType);
                        MethodInfo hookMethod = bridgeType.GetMethod("OnDrawVec2Npc", BindingFlags.Static | BindingFlags.Public);
                        if (hookMethod != null)
                        {
                            Type origType = typeof(Action<,,,>).MakeGenericType(typeof(SpriteBatch), typeof(Vector2), fssCtxType, typeof(NPC));
                            Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, typeof(SpriteBatch), typeof(Vector2), fssCtxType, typeof(NPC));
                            MonoModHooks.Add(segGlow, Delegate.CreateDelegate(hookType, hookMethod));
                            hooked++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt FssSkinFX glow guards skipped: {ex.Message}");
            }

            // 6c. SeaShrimpRenderer.DrawAfterimages & DrawCrystalGlow (saves 44 ghost draws + 2 SpriteBatch GPU flushes/frame)
            try
            {
                Type shrimpRender = cwrAsm.GetType("CalamityOverhaul.Content.NPCs.SeaShrimp.Rendering.SeaShrimpRenderer");
                Type shrimpBoss = cwrAsm.GetType("CalamityOverhaul.Content.NPCs.SeaShrimp.SeaShrimpBoss");
                Type shrimpCtx = cwrAsm.GetType("CalamityOverhaul.Content.NPCs.SeaShrimp.Core.SeaShrimpStateContext");
                Type shrimpSkel = cwrAsm.GetType("CalamityOverhaul.Content.NPCs.SeaShrimp.Kinematics.ShrimpSkeleton");
                if (shrimpRender != null && shrimpBoss != null && shrimpCtx != null)
                {
                    MethodInfo afterimages = shrimpRender.GetMethod(
                        "DrawAfterimages",
                        sFlags,
                        null,
                        new[] { typeof(SpriteBatch), shrimpBoss, shrimpCtx, typeof(float) },
                        null);
                    if (afterimages != null && afterimages.ReturnType == typeof(void))
                    {
                        Type bridgeType = typeof(CwrBossGhostBridge4<,>).MakeGenericType(shrimpBoss, shrimpCtx);
                        MethodInfo hookMethod = bridgeType.GetMethod("OnDraw", BindingFlags.Static | BindingFlags.Public);
                        if (hookMethod != null)
                        {
                            Type origType = typeof(Action<,,,>).MakeGenericType(typeof(SpriteBatch), shrimpBoss, shrimpCtx, typeof(float));
                            Type hookType = typeof(Action<,,,,>).MakeGenericType(origType, typeof(SpriteBatch), shrimpBoss, shrimpCtx, typeof(float));
                            MonoModHooks.Add(afterimages, Delegate.CreateDelegate(hookType, hookMethod));
                            hooked++;
                        }
                    }

                    if (shrimpSkel != null)
                    {
                        MethodInfo crystalGlow = shrimpRender.GetMethod(
                            "DrawCrystalGlow",
                            sFlags,
                            null,
                            new[] { typeof(SpriteBatch), shrimpSkel, shrimpCtx },
                            null);
                        if (crystalGlow != null && crystalGlow.ReturnType == typeof(void))
                        {
                            Type bridgeType = typeof(CwrLowTierDrawBridge2<,>).MakeGenericType(shrimpSkel, shrimpCtx);
                            MethodInfo hookMethod = bridgeType.GetMethod("OnDraw", BindingFlags.Static | BindingFlags.Public);
                            if (hookMethod != null)
                            {
                                Type origType = typeof(Action<,,>).MakeGenericType(typeof(SpriteBatch), shrimpSkel, shrimpCtx);
                                Type hookType = typeof(Action<,,,>).MakeGenericType(origType, typeof(SpriteBatch), shrimpSkel, shrimpCtx);
                                MonoModHooks.Add(crystalGlow, Delegate.CreateDelegate(hookType, hookMethod));
                                hooked++;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt SeaShrimpRenderer guards skipped: {ex.Message}");
            }

            // 6d. Profile-scaled boss breach/burst dust throttles (FssVfx.CorruptSandBurst, FssVfx.IchorBurst, BssVfx.SandBurst)
            //     Cuts 32-66 dust/burst breach spikes seen in Festersand & Bloomsand ModAudit logs while keeping cues visible.
            try
            {
                Type fssVfx = cwrAsm.GetType("CalamityOverhaul.Content.NPCs.FestersandSerpents.FssVfx");
                MethodInfo corruptBurst = fssVfx?.GetMethod("CorruptSandBurst", sFlags, null, new[] { typeof(Vector2), typeof(float) }, null);
                if (corruptBurst != null && corruptBurst.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(corruptBurst, (Action<Action<Vector2, float>, Vector2, float>)OnSerpentDustBurst);
                    hooked++;
                }

                MethodInfo ichorBurst = fssVfx?.GetMethod("IchorBurst", sFlags, null, new[] { typeof(Vector2), typeof(float), typeof(Vector2?) }, null);
                if (ichorBurst != null && ichorBurst.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(ichorBurst, (Action<Action<Vector2, float, Vector2?>, Vector2, float, Vector2?>)OnFssIchorBurst);
                    hooked++;
                }

                Type bssVfx = cwrAsm.GetType("CalamityOverhaul.Content.NPCs.BloomsandSerpents.BssVfx");
                MethodInfo sandBurst = bssVfx?.GetMethod("SandBurst", sFlags, null, new[] { typeof(Vector2), typeof(float) }, null);
                if (sandBurst != null && sandBurst.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(sandBurst, (Action<Action<Vector2, float>, Vector2, float>)OnSerpentDustBurst);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt serpent dust burst throttles skipped: {ex.Message}");
            }

            return hooked;
        }

        internal static bool ShouldCutCwrBossAfterimages()
        {
            return OptimizerCache.ConfigLoaded &&
                OptimizerCache.ModBossVisualReduction &&
                !OptimizerCache.IsCalmFlagshipOrPC &&
                !OptimizerCache.PreserveVanillaVisuals &&
                !Main.gameMenu;
        }

        private static void OnSerpentStormPresentation(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.CutCosmeticFiltersAndWeather &&
                !OptimizerCache.IsCalmFlagshipOrPC &&
                !OptimizerCache.PreserveVanillaVisuals &&
                !Main.gameMenu)
            {
                return;
            }

            orig(self);
        }

        private static void OnFssDrawSegmentGhost(
            Action<SpriteBatch, Vector2, NPC, float> orig,
            SpriteBatch sb,
            Vector2 screenPos,
            NPC seg,
            float scaleMul)
        {
            if (ShouldCutCwrBossAfterimages())
                return;

            orig(sb, screenPos, seg, scaleMul);
        }

        private static float GetCwrBossDustBurstMultiplier()
        {
            if (!OptimizerCache.ConfigLoaded || Main.gameMenu ||
                OptimizerCache.ShouldBypassParticlesForCalmPC ||
                OptimizerCache.IsMaximumParticles)
            {
                return 1f;
            }

            if (OptimizerCache.ShouldHideAllDust)
                return 0f;

            float mul = OptimizerCache.EffectiveParticleProfile switch
            {
                ParticleProfileMode.Least => 0.25f,
                ParticleProfileMode.Low => 0.35f,
                ParticleProfileMode.Balanced => 0.55f,
                ParticleProfileMode.High => 0.8f,
                _ => OptimizerCache.MaxActiveDust <= 0 ? 0f
                    : OptimizerCache.MaxActiveDust >= 500 ? 0.85f
                    : OptimizerCache.MaxActiveDust >= 260 ? 0.6f
                    : OptimizerCache.MaxActiveDust >= 120 ? 0.4f
                    : OptimizerCache.MaxActiveDust >= 40 ? 0.3f
                    : 0.2f
            };

            if (OptimizerCache.IsAutoParticleProfile && OptimizerCache.AdaptiveStressHeavy && mul > 0.2f)
                mul = Math.Max(0.2f, mul * 0.75f);

            return mul;
        }

        private static void OnSerpentDustBurst(Action<Vector2, float> orig, Vector2 pos, float scale)
        {
            float mul = GetCwrBossDustBurstMultiplier();
            if (mul <= 0f)
                return;

            orig(pos, scale * mul);
        }

        private static void OnFssIchorBurst(Action<Vector2, float, Vector2?> orig, Vector2 pos, float power, Vector2? dir)
        {
            float mul = GetCwrBossDustBurstMultiplier();
            if (mul <= 0f)
                return;

            orig(pos, power * mul, dir);
        }

        // =====================================================================
        // 7. Scoped Overhaul Sword-Swing Animation Optimizer (OverhaulSwordFx)
        //    Driven strictly by OptimizerCache.EffectiveOverhaulSwordFx (Auto follows DeviceProfile;
        //    manual Vanilla/Reduced/Minimal works independently of ParticleProfile).
        //    100% pure client visuals - never touches damage, hitboxes, hitstop, buffs, or networking.
        // =====================================================================
        private static readonly string[] CwrMeleeHeldNamespaces =
        {
            "CalamityOverhaul.Content.Items.Melee",
            "CalamityOverhaul.Content.Items.Modifys",
            "CalamityOverhaul.Content.LegendWeapon.OnikiriLegend",
            "CalamityOverhaul.Content.GameModes.GodSmith.Weapons.Broadswords",
            "CalamityOverhaul.Content.GameModes.GodSmith.Weapons.Shortswords",
            "CalamityOverhaul.Content.GameModes.GodSmith.Weapons.Spears",
            "CalamityOverhaul.Content.GameModes.GodSmith.Weapons.MeleeOddities",
            "CalamityOverhaul.Content.Items.Stones.Marbles"
        };

        private static bool IsCwrMeleeHeldNamespace(string ns)
        {
            if (string.IsNullOrEmpty(ns))
                return false;

            for (int i = 0; i < CwrMeleeHeldNamespaces.Length; i++)
            {
                string prefix = CwrMeleeHeldNamespaces[i];
                if (ns.Equals(prefix, StringComparison.Ordinal) ||
                    (ns.Length > prefix.Length && ns[prefix.Length] == '.' && ns.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsCwrMeleeHeldProj(Projectile proj)
        {
            if (proj == null)
                return false;

            bool[] table = _cwrMeleeHeldProjTypes;
            uint t = (uint)proj.type;
            return t < (uint)table.Length && table[t];
        }

        private static bool IsCwrMeleeHeldModProj(object modProjObj)
        {
            if (modProjObj is not ModProjectile mp)
                return false;

            bool[] table = _cwrMeleeHeldProjTypes;
            uint t = (uint)mp.Type;
            return t < (uint)table.Length && table[t];
        }

        private int SetupSwordAnimationGuards(Assembly cwrAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            // 7a. Build O(1) lookup table of all CalamityOverhaul melee BaseHeldProj types + install 4 scope hooks
            try
            {
                if (ModLoader.TryGetMod("InnoVault", out Mod ivMod) && ivMod.Code != null)
                {
                    Type baseHeldProjType = ivMod.Code.GetType("InnoVault.GameContent.BaseEntity.BaseHeldProj");
                    Type baseHeldGunType = cwrAsm.GetType("CalamityOverhaul.Content.Projectiles.BaseHeldGun");

                    if (baseHeldProjType != null)
                    {
                        int projCount = ProjectileLoader.ProjectileCount;
                        bool[] table = new bool[Math.Max(projCount, 1)];
                        int count = 0;

                        foreach (ModProjectile mp in ModContent.GetContent<ModProjectile>())
                        {
                            if (mp == null)
                                continue;

                            Type mt = mp.GetType();
                            if (mt.Assembly != cwrAsm || !baseHeldProjType.IsAssignableFrom(mt))
                                continue;

                            if (baseHeldGunType != null && baseHeldGunType.IsAssignableFrom(mt))
                                continue;

                            if (!IsCwrMeleeHeldNamespace(mt.Namespace))
                                continue;

                            int typeId = mp.Type;
                            if ((uint)typeId < (uint)table.Length)
                            {
                                table[typeId] = true;
                                count++;
                            }
                        }

                        _cwrMeleeHeldProjTypes = table;
                        _meleeHeldTypeCount = count;

                        if (count > 0)
                        {
                            MethodInfo projAi = typeof(ProjectileLoader).GetMethod(
                                "ProjectileAI",
                                sFlags,
                                null,
                                new[] { typeof(Projectile) },
                                null);
                            if (projAi != null && projAi.ReturnType == typeof(void))
                            {
                                MonoModHooks.Add(projAi, (Action<Action<Projectile>, Projectile>)OnProjLoaderProjectileAI);
                                _projAiHookAttached = true;
                                hooked++;
                            }
                            else
                            {
                                MethodInfo preAi = baseHeldProjType.GetMethod("PreAI", iFlags, null, Type.EmptyTypes, null);
                                MethodInfo postAi = baseHeldProjType.GetMethod("PostAI", iFlags, null, Type.EmptyTypes, null);
                                if (preAi != null && preAi.ReturnType == typeof(bool) &&
                                    postAi != null && postAi.ReturnType == typeof(void))
                                {
                                    MonoModHooks.Add(preAi, (Func<Func<object, bool>, object, bool>)OnBaseHeldProjPreAI);
                                    MonoModHooks.Add(postAi, (Action<Action<object>, object>)OnBaseHeldProjPostAI);
                                    hooked += 2;
                                }
                            }

                            MethodInfo onHitNpc = typeof(ProjectileLoader).GetMethod(
                                "OnHitNPC",
                                sFlags,
                                null,
                                new[] { typeof(Projectile), typeof(NPC), typeof(NPC.HitInfo).MakeByRefType(), typeof(int) },
                                null);
                            if (onHitNpc != null && onHitNpc.ReturnType == typeof(void))
                            {
                                MonoModHooks.Add(onHitNpc, (HookProjOnHitNpc)OnProjLoaderOnHitNpc);
                                hooked++;
                            }

                            MethodInfo onKill = typeof(ProjectileLoader).GetMethod(
                                "OnKill",
                                sFlags,
                                null,
                                new[] { typeof(Projectile), typeof(int) },
                                null);
                            if (onKill != null && onKill.ReturnType == typeof(void))
                            {
                                MonoModHooks.Add(onKill, (Action<Action<Projectile, int>, Projectile, int>)OnProjLoaderOnKill);
                                hooked++;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt scoped melee BaseHeldProj hooks skipped: {ex.Message}");
                _cwrMeleeHeldProjTypes = Array.Empty<bool>();
                _meleeHeldTypeCount = 0;
            }

            // 7b. GsBroadswordHeldBase: HandleParticles(int), OnHitFX(NPC, NPC.HitInfo, int), get_GhostCount()
            try
            {
                Type bsType = cwrAsm.GetType("CalamityOverhaul.Content.GameModes.GodSmith.Weapons.Broadswords.GsBroadswordHeldBase");
                if (bsType != null)
                {
                    MethodInfo handlePrt = bsType.GetMethod("HandleParticles", iFlags, null, new[] { typeof(int) }, null);
                    if (handlePrt != null && handlePrt.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(handlePrt, (Action<Action<object, int>, object, int>)OnBroadswordHandleParticles);
                        hooked++;
                    }

                    MethodInfo onHitFx = bsType.GetMethod("OnHitFX", iFlags, null, new[] { typeof(NPC), typeof(NPC.HitInfo), typeof(int) }, null);
                    if (onHitFx != null && onHitFx.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(
                            onHitFx,
                            (Action<Action<object, NPC, NPC.HitInfo, int>, object, NPC, NPC.HitInfo, int>)OnBroadswordHitFx);
                        hooked++;
                    }

                    PropertyInfo ghostProp = bsType.GetProperty("GhostCount", iFlags);
                    MethodInfo ghostGetter = ghostProp?.GetGetMethod(nonPublic: true);
                    if (ghostGetter != null && ghostGetter.ReturnType == typeof(int))
                    {
                        MonoModHooks.Add(ghostGetter, (Func<Func<object, int>, object, int>)OnBroadswordGhostCount);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt GsBroadswordHeldBase guards skipped: {ex.Message}");
            }

            // 7c. GsThrustHeldBase: SpawnHitEffects(NPC, NPC.HitInfo)
            try
            {
                Type thrustType = cwrAsm.GetType("CalamityOverhaul.Content.GameModes.GodSmith.Weapons.Shortswords.GsThrustHeldBase");
                MethodInfo spawnHit = thrustType?.GetMethod("SpawnHitEffects", iFlags, null, new[] { typeof(NPC), typeof(NPC.HitInfo) }, null);
                if (spawnHit != null && spawnHit.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        spawnHit,
                        (Action<Action<object, NPC, NPC.HitInfo>, object, NPC, NPC.HitInfo>)OnThrustSpawnHitEffects);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt GsThrustHeldBase guard skipped: {ex.Message}");
            }

            // 7d. OniSlash: DrawGhosts(SpriteBatch, float)
            try
            {
                Type oniSlashType = cwrAsm.GetType("CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.OniSlashs.OniSlash");
                MethodInfo drawGhosts = oniSlashType?.GetMethod("DrawGhosts", iFlags, null, new[] { typeof(SpriteBatch), typeof(float) }, null);
                if (drawGhosts != null && drawGhosts.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        drawGhosts,
                        (Action<Action<object, SpriteBatch, float>, object, SpriteBatch, float>)OnOniSlashDrawGhosts);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt OniSlash.DrawGhosts guard skipped: {ex.Message}");
            }

            // 7e. CrimsonRendHitVFX: SpawnHitTick(Vector2, Vector2, float, bool)
            try
            {
                Type crHitType = cwrAsm.GetType("CalamityOverhaul.Content.LegendWeapon.OnikiriLegend.CrimsonRendSlashs.CrimsonRendHitVFX");
                MethodInfo hitTick = crHitType?.GetMethod(
                    "SpawnHitTick",
                    sFlags,
                    null,
                    new[] { typeof(Vector2), typeof(Vector2), typeof(float), typeof(bool) },
                    null);
                if (hitTick != null && hitTick.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        hitTick,
                        (Action<Action<Vector2, Vector2, float, bool>, Vector2, Vector2, float, bool>)OnCrimsonRendHitTick);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt CrimsonRendHitVFX guard skipped: {ex.Message}");
            }

            // 7f. RTerraBladeHeld: HandleParticles(float) & SpawnHitBurst(Vector2, Vector2, float, float)
            try
            {
                Type terraType = cwrAsm.GetType("CalamityOverhaul.Content.Items.Modifys.RTerraBlades.RTerraBladeHeld");
                if (terraType != null)
                {
                    MethodInfo handlePrt = terraType.GetMethod("HandleParticles", iFlags, null, new[] { typeof(float) }, null);
                    if (handlePrt != null && handlePrt.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(handlePrt, (Action<Action<object, float>, object, float>)OnTerraBladeHandleParticles);
                        hooked++;
                    }

                    MethodInfo hitBurst = terraType.GetMethod(
                        "SpawnHitBurst",
                        sFlags,
                        null,
                        new[] { typeof(Vector2), typeof(Vector2), typeof(float), typeof(float) },
                        null);
                    if (hitBurst != null && hitBurst.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(
                            hitBurst,
                            (Action<Action<Vector2, Vector2, float, float>, Vector2, Vector2, float, float>)OnTerraBladeHitBurst);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt RTerraBladeHeld guards skipped: {ex.Message}");
            }

            return hooked;
        }

        private static void ClearStaleMeleeAiStack()
        {
            if (_pushedMeleeProjTop <= 0)
                return;

            int popped = _pushedMeleeProjTop;
            _pushedMeleeProjTop = 0;
            OptimizerCache.CwrMeleeSwingScopeDepth = Math.Max(0, OptimizerCache.CwrMeleeSwingScopeDepth - popped);
        }

        private static bool OnBaseHeldProjPreAI(Func<object, bool> orig, object self)
        {
            // Self-heal if a prior BaseHeldProj threw inside AI() and skipped PostAI().
            if (_pushedMeleeProjTop > 0)
            {
                int topWho = _pushedMeleeProjStack[_pushedMeleeProjTop - 1];
                Projectile[] projs = Main.projectile;
                if (projs == null || (uint)topWho >= (uint)projs.Length || projs[topWho] == null || !projs[topWho].active)
                    ClearStaleMeleeAiStack();
            }

            bool pushed = false;
            int pushedWho = -1;
            if (OptimizerCache.ConfigLoaded &&
                !Main.gameMenu &&
                OptimizerCache.ActiveOverhaulSwordFx != OverhaulSwordFxMode.Vanilla &&
                self is ModProjectile mp &&
                IsCwrMeleeHeldModProj(mp) &&
                mp.Projectile != null &&
                _pushedMeleeProjTop < _pushedMeleeProjStack.Length)
            {
                pushedWho = mp.Projectile.whoAmI;
                _pushedMeleeProjStack[_pushedMeleeProjTop++] = pushedWho;
                OptimizerCache.CwrMeleeSwingScopeDepth++;
                pushed = true;
            }

            try
            {
                bool runAi = orig(self);
                if (!runAi && pushed && _pushedMeleeProjTop > 0 && _pushedMeleeProjStack[_pushedMeleeProjTop - 1] == pushedWho)
                {
                    _pushedMeleeProjTop--;
                    if (OptimizerCache.CwrMeleeSwingScopeDepth > 0)
                        OptimizerCache.CwrMeleeSwingScopeDepth--;
                }
                return runAi;
            }
            catch
            {
                if (pushed && _pushedMeleeProjTop > 0 && _pushedMeleeProjStack[_pushedMeleeProjTop - 1] == pushedWho)
                {
                    _pushedMeleeProjTop--;
                    if (OptimizerCache.CwrMeleeSwingScopeDepth > 0)
                        OptimizerCache.CwrMeleeSwingScopeDepth--;
                }
                throw;
            }
        }

        private static void OnBaseHeldProjPostAI(Action<object> orig, object self)
        {
            try
            {
                orig(self);
            }
            finally
            {
                if (_pushedMeleeProjTop > 0 && self is ModProjectile mp && mp.Projectile != null)
                {
                    int who = mp.Projectile.whoAmI;
                    if (_pushedMeleeProjStack[_pushedMeleeProjTop - 1] == who)
                    {
                        _pushedMeleeProjTop--;
                        if (OptimizerCache.CwrMeleeSwingScopeDepth > 0)
                            OptimizerCache.CwrMeleeSwingScopeDepth--;
                    }
                    else
                    {
                        // Recover cleanly if a nested/swallowed exception left stale entries above this projectile.
                        for (int i = _pushedMeleeProjTop - 2; i >= 0; i--)
                        {
                            if (_pushedMeleeProjStack[i] == who)
                            {
                                int drop = _pushedMeleeProjTop - i;
                                _pushedMeleeProjTop = i;
                                OptimizerCache.CwrMeleeSwingScopeDepth = Math.Max(0, OptimizerCache.CwrMeleeSwingScopeDepth - drop);
                                break;
                            }
                        }
                    }
                }
            }
        }

        private static void OnProjLoaderProjectileAI(Action<Projectile> orig, Projectile projectile)
        {
            if (projectile != null)
            {
                bool[] kikasaTypes = _cwrKikasaProjTypes;
                int pType = projectile.type;
                if ((uint)pType < (uint)kikasaTypes.Length && kikasaTypes[pType])
                    _lastKikasaSeenTick = Main.GameUpdateCount;
            }

            if (OptimizerCache.ConfigLoaded &&
                !Main.gameMenu &&
                OptimizerCache.ActiveOverhaulSwordFx != OverhaulSwordFxMode.Vanilla &&
                IsCwrMeleeHeldProj(projectile))
            {
                OptimizerCache.CwrMeleeSwingScopeDepth++;
                try
                {
                    orig(projectile);
                }
                finally
                {
                    if (OptimizerCache.CwrMeleeSwingScopeDepth > 0)
                        OptimizerCache.CwrMeleeSwingScopeDepth--;
                }
                return;
            }

            orig(projectile);
        }

        private static void OnProjLoaderOnHitNpc(
            OrigProjOnHitNpc orig,
            Projectile projectile,
            NPC target,
            in NPC.HitInfo hit,
            int damageDone)
        {
            if (OptimizerCache.ConfigLoaded &&
                !Main.gameMenu &&
                OptimizerCache.ActiveOverhaulSwordFx != OverhaulSwordFxMode.Vanilla &&
                IsCwrMeleeHeldProj(projectile))
            {
                OptimizerCache.CwrMeleeSwingScopeDepth++;
                try
                {
                    orig(projectile, target, in hit, damageDone);
                }
                finally
                {
                    if (OptimizerCache.CwrMeleeSwingScopeDepth > 0)
                        OptimizerCache.CwrMeleeSwingScopeDepth--;
                }
                return;
            }

            orig(projectile, target, in hit, damageDone);
        }

        private static void OnProjLoaderOnKill(Action<Projectile, int> orig, Projectile projectile, int timeLeft)
        {
            if (OptimizerCache.ConfigLoaded &&
                !Main.gameMenu &&
                OptimizerCache.ActiveOverhaulSwordFx != OverhaulSwordFxMode.Vanilla &&
                IsCwrMeleeHeldProj(projectile))
            {
                OptimizerCache.CwrMeleeSwingScopeDepth++;
                try
                {
                    orig(projectile, timeLeft);
                }
                finally
                {
                    if (OptimizerCache.CwrMeleeSwingScopeDepth > 0)
                        OptimizerCache.CwrMeleeSwingScopeDepth--;
                }
                return;
            }

            orig(projectile, timeLeft);
        }

        private static bool ShouldSkipSwordSwingParticleTick()
        {
            if (!OptimizerCache.ConfigLoaded || Main.gameMenu)
                return false;

            OverhaulSwordFxMode mode = OptimizerCache.ActiveOverhaulSwordFx;
            if (mode == OverhaulSwordFxMode.Vanilla)
                return false;

            if (mode == OverhaulSwordFxMode.Minimal)
                return true;

            // On Reduced, if the scoped BaseHeldProj PRT gate is already active, let it do the clean 50% cut
            // without double-halving; otherwise halve ticks directly here.
            if (OptimizerCache.CwrMeleeSwingScopeDepth > 0)
                return false;

            return (Main.GameUpdateCount & 1u) != 0u;
        }

        private static bool ShouldSkipSwordHitFx()
        {
            if (!OptimizerCache.ConfigLoaded || Main.gameMenu)
                return false;

            OverhaulSwordFxMode mode = OptimizerCache.ActiveOverhaulSwordFx;
            if (mode == OverhaulSwordFxMode.Vanilla)
                return false;

            // When inside the scoped melee PRT gate, InnoVaultPrtSpawnBridge already applies the exact
            // Reduced (50%) or Minimal (75-80%) cut - avoid double-throttling hit FX down to 10%.
            if (OptimizerCache.CwrMeleeSwingScopeDepth > 0)
                return false;

            uint n = unchecked(++_swordHitFxCounter);
            return (n & 1u) != 0u;
        }

        private static void OnBroadswordHandleParticles(Action<object, int> orig, object self, int phase)
        {
            if (ShouldSkipSwordSwingParticleTick())
                return;

            orig(self, phase);
        }

        private static void OnBroadswordHitFx(Action<object, NPC, NPC.HitInfo, int> orig, object self, NPC target, NPC.HitInfo hit, int damageDone)
        {
            if (ShouldSkipSwordHitFx())
                return;

            orig(self, target, hit, damageDone);
        }

        private static int OnBroadswordGhostCount(Func<object, int> orig, object self)
        {
            if (!OptimizerCache.ConfigLoaded || Main.gameMenu)
                return orig(self);

            OverhaulSwordFxMode mode = OptimizerCache.ActiveOverhaulSwordFx;
            if (mode == OverhaulSwordFxMode.Minimal)
                return 0;

            int count = orig(self);
            if (mode == OverhaulSwordFxMode.Reduced && count > 1)
                return 1;

            return count;
        }

        private static void OnThrustSpawnHitEffects(Action<object, NPC, NPC.HitInfo> orig, object self, NPC target, NPC.HitInfo hit)
        {
            if (ShouldSkipSwordHitFx())
                return;

            orig(self, target, hit);
        }

        private static void OnOniSlashDrawGhosts(Action<object, SpriteBatch, float> orig, object self, SpriteBatch sb, float layerWeight)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                OptimizerCache.ActiveOverhaulSwordFx == OverhaulSwordFxMode.Minimal)
            {
                return;
            }

            orig(self, sb, layerWeight);
        }

        private static void OnCrimsonRendHitTick(
            Action<Vector2, Vector2, float, bool> orig,
            Vector2 pos,
            Vector2 aimDir,
            float sizeMul,
            bool steel)
        {
            if (ShouldSkipSwordSwingParticleTick())
                return;

            orig(pos, aimDir, sizeMul, steel);
        }

        private static void OnTerraBladeHandleParticles(Action<object, float> orig, object self, float t)
        {
            if (ShouldSkipSwordSwingParticleTick())
                return;

            orig(self, t);
        }

        private static void OnTerraBladeHitBurst(
            Action<Vector2, Vector2, float, float> orig,
            Vector2 pos,
            Vector2 sweepDir,
            float power,
            float soul)
        {
            if (ShouldSkipSwordHitFx())
                return;

            orig(pos, sweepDir, power, soul);
        }

        // =====================================================================
        // 8. Lossless O(1) Idle RenderHandle Entity-Scan Guards
        // =====================================================================
        private int SetupIdleRenderHandleGuards(Mod cwr, Assembly cwrAsm)
        {
            int hooked = 0;
            const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            const BindingFlags sAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type[] drawStageSig = { typeof(SpriteBatch), typeof(GraphicsDevice), typeof(RenderTarget2D) };
            Type[] endEntitySig = { typeof(SpriteBatch), typeof(Main) };

            // 8a. KingSlimeEngulfRender.DrawAfterPlayers
            try
            {
                Type ksType = cwrAsm.GetType("CalamityOverhaul.Content.NPCs.BrutalNPCs.BrutalKingSlime.Rendering.KingSlimeEngulfRender");
                MethodInfo m = ksType?.GetMethod("DrawAfterPlayers", iDecl, null, drawStageSig, null);
                if (m != null && m.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        m,
                        (Action<Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D>, object, SpriteBatch, GraphicsDevice, RenderTarget2D>)OnKingSlimeEngulfDraw);
                    _hasIdleNpcRenderHooks = true;
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt KingSlimeEngulfRender guard skipped: {ex.Message}");
            }

            // 8b. LanternWardenRender.DrawNPCsOverTiles
            try
            {
                if (cwr.TryFind("LanternWarden", out ModNPC lwNpc) && lwNpc.Type > 0)
                {
                    _lanternWardenNpcType = lwNpc.Type;
                    Type lwType = cwrAsm.GetType("CalamityOverhaul.Content.Scenarios.Dungeonworld.NPCs.Elites.LanternWardenRender");
                    MethodInfo m = lwType?.GetMethod("DrawNPCsOverTiles", iDecl, null, drawStageSig, null);
                    if (m != null && m.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(
                            m,
                            (Action<Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D>, object, SpriteBatch, GraphicsDevice, RenderTarget2D>)OnLanternWardenDraw);
                        _hasIdleNpcRenderHooks = true;
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt LanternWardenRender guard skipped: {ex.Message}");
            }

            // 8c. TurnkeyWaterlineRender.EndEntityDraw
            try
            {
                if (cwr.TryFind("DrownedTurnkey", out ModNPC tkNpc) && tkNpc.Type > 0)
                {
                    _drownedTurnkeyNpcType = tkNpc.Type;
                    Type tkType = cwrAsm.GetType("CalamityOverhaul.Content.Scenarios.Dungeonworld.NPCs.Elites.TurnkeyWaterlineRender");
                    MethodInfo m = tkType?.GetMethod("EndEntityDraw", iDecl, null, endEntitySig, null);
                    if (m != null && m.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(
                            m,
                            (Action<Action<object, SpriteBatch, Main>, object, SpriteBatch, Main>)OnTurnkeyEndEntityDraw);
                        _hasIdleNpcRenderHooks = true;
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOverhaulOpt TurnkeyWaterlineRender guard skipped: {ex.Message}");
            }

            // 8d. KikasaRainRender.EndEntityDraw (O(1) via OnProjLoaderProjectileAI stamp + InkFX/SplashFX counts)
            if (_projAiHookAttached)
            {
                try
                {
                    Type kikasaRender = cwrAsm.GetType("CalamityOverhaul.Content.LegendWeapon.KikasaLegend.KikasaRains.KikasaRainRender");
                    Type inkFx = cwrAsm.GetType("CalamityOverhaul.Content.LegendWeapon.KikasaLegend.KikasaRains.KikasaInkFX");
                    Type splashFx = cwrAsm.GetType("CalamityOverhaul.Content.LegendWeapon.KikasaLegend.KikasaRains.KikasaInkSplashFX");
                    MethodInfo endDraw = kikasaRender?.GetMethod("EndEntityDraw", iDecl, null, endEntitySig, null);

                    if (endDraw != null && endDraw.ReturnType == typeof(void) && inkFx != null && splashFx != null)
                    {
                        FieldInfo groundField = inkFx.GetField("ground", sAny);
                        FieldInfo attachedField = inkFx.GetField("attached", sAny);
                        PropertyInfo splashCountProp = splashFx.GetProperty("Count", sAny);

                        Func<int> getGround = CompileStaticListCountGetter(groundField);
                        Func<int> getAttached = CompileStaticListCountGetter(attachedField);
                        Func<int> getSplash = splashCountProp != null && splashCountProp.PropertyType == typeof(int)
                            ? Expression.Lambda<Func<int>>(Expression.Property(null, splashCountProp))
                                .Compile(OptimizerCache.PreferInterpretedExpressions)
                            : null;

                        string[] kikasaNames =
                        {
                            "KikasaInkDrop",
                            "KikasaInkPour",
                            "KikasaRainUmbrella",
                            "KikasaBloodColumn",
                            "KikasaInkGeyser"
                        };

                        int projLen = Math.Max(ProjectileLoader.ProjectileCount, 1024);
                        bool[] kikasaTable = new bool[projLen];
                        int foundTypes = 0;
                        for (int i = 0; i < kikasaNames.Length; i++)
                        {
                            if (cwr.TryFind(kikasaNames[i], out ModProjectile mp) && mp.Type > 0 && mp.Type < kikasaTable.Length)
                            {
                                kikasaTable[mp.Type] = true;
                                foundTypes++;
                            }
                        }

                        if (foundTypes == kikasaNames.Length && getGround != null && getAttached != null && getSplash != null)
                        {
                            _cwrKikasaProjTypes = kikasaTable;
                            _getKikasaGroundCount = getGround;
                            _getKikasaAttachedCount = getAttached;
                            _getKikasaSplashCount = getSplash;
                            _lastKikasaSeenTick = uint.MaxValue;

                            MonoModHooks.Add(
                                endDraw,
                                (Action<Action<object, SpriteBatch, Main>, object, SpriteBatch, Main>)OnKikasaRainEndEntityDraw);
                            hooked++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"CalamityOverhaulOpt KikasaRainRender guard skipped: {ex.Message}");
                    _cwrKikasaProjTypes = Array.Empty<bool>();
                    _getKikasaGroundCount = null;
                    _getKikasaAttachedCount = null;
                    _getKikasaSplashCount = null;
                }
            }

            return hooked;
        }

        private static Func<int> CompileStaticListCountGetter(FieldInfo field)
        {
            if (field == null)
                return null;

            PropertyInfo countProp = field.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;

            MemberExpression listExpr = Expression.Field(null, field);
            ConditionalExpression safeCount = Expression.Condition(
                Expression.Equal(listExpr, Expression.Constant(null, field.FieldType)),
                Expression.Constant(0),
                Expression.Property(listExpr, countProp));
            return Expression.Lambda<Func<int>>(safeCount).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static void RefreshIdleNpcPresence()
        {
            bool ks = false;
            bool lw = false;
            bool tk = false;
            int lwType = _lanternWardenNpcType;
            int tkType = _drownedTurnkeyNpcType;

            NPC[] npcs = Main.npc;
            if (npcs != null)
            {
                int limit = Math.Min(Main.maxNPCs, npcs.Length);
                for (int i = 0; i < limit; i++)
                {
                    NPC n = npcs[i];
                    if (n == null || !n.active)
                        continue;

                    int t = n.type;
                    if (t == Terraria.ID.NPCID.KingSlime)
                        ks = true;
                    else if (t == lwType)
                        lw = true;
                    else if (t == tkType)
                        tk = true;
                }
            }

            _hasActiveKingSlime = ks;
            _hasActiveLanternWarden = lw;
            _hasActiveDrownedTurnkey = tk;
        }

        private static void OnKingSlimeEngulfDraw(
            Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig,
            object self,
            SpriteBatch sb,
            GraphicsDevice gd,
            RenderTarget2D screenSwap)
        {
            if (!Main.gameMenu && OptimizerCache.ConfigLoaded && !_hasActiveKingSlime)
                return;

            orig(self, sb, gd, screenSwap);
        }

        private static void OnLanternWardenDraw(
            Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig,
            object self,
            SpriteBatch sb,
            GraphicsDevice gd,
            RenderTarget2D screenSwap)
        {
            if (!Main.gameMenu && OptimizerCache.ConfigLoaded && !_hasActiveLanternWarden)
                return;

            orig(self, sb, gd, screenSwap);
        }

        private static void OnTurnkeyEndEntityDraw(
            Action<object, SpriteBatch, Main> orig,
            object self,
            SpriteBatch sb,
            Main main)
        {
            if (!Main.gameMenu && OptimizerCache.ConfigLoaded && !_hasActiveDrownedTurnkey)
                return;

            orig(self, sb, main);
        }

        private static void OnKikasaRainEndEntityDraw(
            Action<object, SpriteBatch, Main> orig,
            object self,
            SpriteBatch sb,
            Main main)
        {
            if (!Main.gameMenu && OptimizerCache.ConfigLoaded)
            {
                uint seen = _lastKikasaSeenTick;
                if ((seen == uint.MaxValue || unchecked(Main.GameUpdateCount - seen) > 2u) &&
                    (_getKikasaGroundCount == null || _getKikasaGroundCount() == 0) &&
                    (_getKikasaAttachedCount == null || _getKikasaAttachedCount() == 0) &&
                    (_getKikasaSplashCount == null || _getKikasaSplashCount() == 0))
                {
                    return;
                }
            }

            orig(self, sb, main);
        }

        public override void PreUpdateProjectiles()
        {
            if (Main.dedServ)
                return;

            _pushedMeleeProjTop = 0;
            OptimizerCache.CwrMeleeSwingScopeDepth = 0;
        }

        public override void PostUpdateProjectiles()
        {
            if (Main.dedServ)
                return;

            _pushedMeleeProjTop = 0;
            OptimizerCache.CwrMeleeSwingScopeDepth = 0;
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            if (_hasIdleNpcRenderHooks)
                RefreshIdleNpcPresence();

            bool bossChanged = _lastBossState != OptimizerCache.AnyBossAlive;
            _lastBossState = OptimizerCache.AnyBossAlive;

            if (_cwrConfigType != null && !OptimizerCache.ExternalConfigUiOpen && (bossChanged || Main.GameUpdateCount % 30 == 29))
                SyncCwrClientConfig();
        }

        public override void OnWorldLoad()
        {
            _lastProjLayerTick = uint.MaxValue;
            _lastWarpCollectTick = uint.MaxValue;
            _swordHitFxCounter = 0;
            _pushedMeleeProjTop = 0;
            _hasActiveKingSlime = false;
            _hasActiveLanternWarden = false;
            _hasActiveDrownedTurnkey = false;
            _lastKikasaSeenTick = uint.MaxValue;
            OptimizerCache.CwrMeleeSwingScopeDepth = 0;
        }

        // =====================================================================
        // 9. Calamity Overhaul Rainveil Ambience Guard (PRT Curtain + Storm Tint)
        //    Purely cosmetic client ambience; RainveilStormSystem lightning hazards
        //    are completely untouched. Managed atomically via AtomicPatchGroup.
        // =====================================================================
        private int SetupRainveilAmbienceGuard(Assembly cwrAsm)
        {
            const string patchId = "CalamityOverhaul.RainveilAmbience";
            using var group = new AtomicPatchGroup();
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

                Type ambType = cwrAsm.GetType("CalamityOverhaul.Content.GameModes.BrutalMobs.Ambience.Rainveil.RainveilAmbience");
                Type sysType = cwrAsm.GetType("CalamityOverhaul.Content.GameModes.BrutalMobs.Ambience.Rainveil.RainveilAmbienceSystem");
                MethodInfo updMethod = ambType?.GetMethod("Update", sFlags, null, Type.EmptyTypes, null);
                MethodInfo sunMethod = sysType?.GetMethod(
                    "ModifySunLightColor",
                    iDecl,
                    null,
                    new[] { typeof(Color).MakeByRefType(), typeof(Color).MakeByRefType() },
                    null);

                if (updMethod == null || updMethod.ReturnType != typeof(void) ||
                    sunMethod == null || sunMethod.ReturnType != typeof(void))
                {
                    group.Rollback(patchId, "CalamityOverhaul", "RainveilAmbience signatures missing", Mod);
                    return 0;
                }

                _rainveilFaulted = false;
                group.Add(new Hook(updMethod, (Action<Action>)OnRainveilUpdate));
                group.Add(new Hook(sunMethod, (HookRainveilModifySun)OnRainveilModifySunLightColor));
                return group.Commit(patchId, "CalamityOverhaul", _ownedHooks, "Rainveil curtain + storm tint");
            }
            catch (Exception ex)
            {
                group.Rollback(patchId, "CalamityOverhaul", ex.Message, Mod);
                return 0;
            }
        }

        private static bool ShouldSkipRainveilAmbience()
        {
            if (_rainveilFaulted)
                return false;

            try
            {
                return OptimizerCache.ConfigLoaded &&
                    OptimizerCache.CutCosmeticFiltersAndWeather &&
                    !OptimizerCache.IsCalmFlagshipOrPC &&
                    !OptimizerCache.PreserveVanillaVisuals &&
                    !Main.gameMenu;
            }
            catch (Exception ex)
            {
                _rainveilFaulted = true;
                PatchHealthRegistry.RecordRuntimeTrip(
                    "CalamityOverhaul.RainveilAmbience",
                    "CalamityOverhaul",
                    ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return false;
            }
        }

        private static void OnRainveilUpdate(Action orig)
        {
            if (ShouldSkipRainveilAmbience())
                return;
            orig();
        }

        private static void OnRainveilModifySunLightColor(
            OrigRainveilModifySun orig,
            object self,
            ref Color tileColor,
            ref Color backgroundColor)
        {
            if (ShouldSkipRainveilAmbience())
                return;
            orig(self, ref tileColor, ref backgroundColor);
        }

        public override void OnWorldUnload()
        {
            RestoreCwrClientConfig();
            _lastBossState = false;
            _lastProjLayerTick = uint.MaxValue;
            _lastWarpCollectTick = uint.MaxValue;
            _swordHitFxCounter = 0;
            _pushedMeleeProjTop = 0;
            _hasActiveKingSlime = false;
            _hasActiveLanternWarden = false;
            _hasActiveDrownedTurnkey = false;
            _lastKikasaSeenTick = uint.MaxValue;
            OptimizerCache.CwrMeleeSwingScopeDepth = 0;
        }

        public override void Unload()
        {
            for (int i = _ownedHooks.Count - 1; i >= 0; i--)
            {
                try { _ownedHooks[i]?.Dispose(); } catch { }
            }
            _ownedHooks.Clear();
            _rainveilFaulted = false;

            RestoreCwrClientConfig();
            try { _clearWarpBridge?.Invoke(); } catch { }
            _clearWarpBridge = null;
            Array.Clear(_brutalScreenUpdates, 0, _brutalScreenUpdates.Length);
            _cwrMeleeHeldProjTypes = Array.Empty<bool>();
            _meleeHeldTypeCount = 0;
            _pushedMeleeProjTop = 0;
            OptimizerCache.CwrMeleeSwingScopeDepth = 0;

            _projAiHookAttached = false;
            _hasIdleNpcRenderHooks = false;
            _lanternWardenNpcType = -1;
            _drownedTurnkeyNpcType = -1;
            _hasActiveKingSlime = false;
            _hasActiveLanternWarden = false;
            _hasActiveDrownedTurnkey = false;
            _cwrKikasaProjTypes = Array.Empty<bool>();
            _lastKikasaSeenTick = uint.MaxValue;
            _getKikasaGroundCount = null;
            _getKikasaAttachedCount = null;
            _getKikasaSplashCount = null;

            _cwrConfigType = null;
            _cwrConfigInstance = null;
            _screenVibrationProp = null;
            _domainConciseProp = null;
            _ambienceDensityProp = null;
            _rarityTextProp = null;
            _hasOrigScreenVibration = false;
            _hasOrigDomainConcise = false;
            _hasOrigAmbienceDensity = false;
            _hasOrigRarityText = false;
            _lastBossState = false;
            _lastProjLayerTick = uint.MaxValue;
            _lastWarpCollectTick = uint.MaxValue;
            _swordHitFxCounter = 0;
        }
    }

    internal static class CwrWarpBridge<TWarp> where TWarp : class
    {
        private static Func<TWarp, bool> _canDrawCustom;
        private static Action<TWarp, SpriteBatch> _drawCustom;
        private static bool _faulted;

        public static bool Initialize()
        {
            try
            {
                Type t = typeof(TWarp);
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                MethodInfo canDraw = t.GetMethod("CanDrawCustom", iFlags, null, Type.EmptyTypes, null);
                MethodInfo drawCustom = t.GetMethod("DrawCustom", iFlags, null, new[] { typeof(SpriteBatch) }, null);
                if (canDraw == null || canDraw.ReturnType != typeof(bool) || drawCustom == null)
                    return false;

                ParameterExpression wP = Expression.Parameter(t, "w");
                ParameterExpression sbP = Expression.Parameter(typeof(SpriteBatch), "sb");

                _canDrawCustom = Expression.Lambda<Func<TWarp, bool>>(Expression.Call(wP, canDraw), wP)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _drawCustom = Expression.Lambda<Action<TWarp, SpriteBatch>>(Expression.Call(wP, drawCustom, sbP), wP, sbP)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _faulted = false;
                return true;
            }
            catch
            {
                Clear();
                return false;
            }
        }

        public static void Clear()
        {
            _canDrawCustom = null;
            _drawCustom = null;
            _faulted = false;
        }

        public static void OnProcessWarpSets(
            Action<GraphicsDevice, RenderTarget2D, List<TWarp>, bool> orig,
            GraphicsDevice gd,
            RenderTarget2D screen,
            List<TWarp> warpSets,
            bool noBlueshift)
        {
            if (!_faulted && CalamityOverhaulOptimizerSystem.ShouldCutCwrLowTierScreenFx())
            {
                try
                {
                    if (warpSets == null || warpSets.Count == 0 || _canDrawCustom == null || _drawCustom == null)
                        return;

                    // Skip the 3-RT WarpShader ping-pong while preserving IWarpDrawable.DrawCustom(SpriteBatch) visuals
                    int count = warpSets.Count;
                    bool needCustom = false;
                    for (int i = 0; i < count; i++)
                    {
                        TWarp w = warpSets[i];
                        if (w != null && _canDrawCustom(w))
                        {
                            needCustom = true;
                            break;
                        }
                    }

                    if (!needCustom)
                        return;

                    if (gd != null && Main.screenTarget != null && !Main.screenTarget.IsDisposed)
                        gd.SetRenderTarget(Main.screenTarget);

                    SpriteBatch sb = Main.spriteBatch;
                    sb.Begin(
                        SpriteSortMode.Deferred,
                        BlendState.AlphaBlend,
                        Main.DefaultSamplerState,
                        DepthStencilState.None,
                        RasterizerState.CullNone,
                        null,
                        Main.GameViewMatrix.TransformationMatrix);
                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            TWarp w = warpSets[i];
                            if (w != null && _canDrawCustom(w))
                                _drawCustom(w, sb);
                        }
                    }
                    finally
                    {
                        sb.End();
                    }
                    return;
                }
                catch (Exception ex)
                {
                    _faulted = true;
                    PatchHealthRegistry.RecordRuntimeTrip("CalamityOverhaul.Warp", "CalamityOverhaul", ex.Message,
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }
            }

            orig(gd, screen, warpSets, noBlueshift);
        }
    }

    internal static class CwrBossGhostBridge3<TCtx> where TCtx : class
    {
        public static void OnDraw(
            Action<SpriteBatch, Vector2, TCtx> orig,
            SpriteBatch sb,
            Vector2 screenPos,
            TCtx ctx)
        {
            if (CalamityOverhaulOptimizerSystem.ShouldCutCwrBossAfterimages())
                return;

            orig(sb, screenPos, ctx);
        }
    }

    internal static class CwrBossGhostBridge4<TOwner, TCtx>
        where TOwner : class
        where TCtx : class
    {
        public static void OnDraw(
            Action<SpriteBatch, TOwner, TCtx, float> orig,
            SpriteBatch sb,
            TOwner owner,
            TCtx ctx,
            float alpha)
        {
            if (CalamityOverhaulOptimizerSystem.ShouldCutCwrBossAfterimages())
                return;

            orig(sb, owner, ctx, alpha);
        }
    }

    internal static class CwrLowTierDrawBridge3<TCtx> where TCtx : class
    {
        public static void OnDrawVec2(
            Action<SpriteBatch, Vector2, TCtx> orig,
            SpriteBatch sb,
            Vector2 screenPos,
            TCtx ctx)
        {
            if (CalamityOverhaulOptimizerSystem.ShouldCutCwrLowTierScreenFx())
                return;

            orig(sb, screenPos, ctx);
        }

        public static void OnDrawVec2Npc(
            Action<SpriteBatch, Vector2, TCtx, NPC> orig,
            SpriteBatch sb,
            Vector2 screenPos,
            TCtx ctx,
            NPC npc)
        {
            if (CalamityOverhaulOptimizerSystem.ShouldCutCwrLowTierScreenFx())
                return;

            orig(sb, screenPos, ctx, npc);
        }
    }

    internal static class CwrLowTierDrawBridge2<TSkel, TCtx>
        where TSkel : class
        where TCtx : class
    {
        public static void OnDraw(
            Action<SpriteBatch, TSkel, TCtx> orig,
            SpriteBatch sb,
            TSkel skel,
            TCtx ctx)
        {
            if (CalamityOverhaulOptimizerSystem.ShouldCutCwrLowTierScreenFx())
                return;

            orig(sb, skel, ctx);
        }
    }
}
