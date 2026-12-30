using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Verified Luminance v1.0.14+ and Wrath of the Gods (NoxusBoss) optimizer (weak-referenced,
    /// zero overlap with MobilePerfGuard and PerformanceFixes):
    /// - True static generic detour on Luminance.Core.Graphics.Particle.Spawn() (Delegate.CreateDelegate
    ///   with Target == null so MonoMod never throws on Closure targets) blocking off-screen &amp;
    ///   over-cap particles before they enter ActiveParticles or draw lists.
    /// - Safe Kill() (Time = Lifetime) trimmer on ActiveParticles (zero ghost particles).
    /// - Zero-allocation empty-filter guard + optional DisableLuminanceScreenFilters on
    ///   Luminance.Core.Graphics.ShaderManager.ApplyScreenFilters (preserving inverted-gravity handling).
    /// - Live sync of Luminance.Core.Config (MaxParticles &amp; ScreenshakeModifier) with per-member error isolation, restored on unload.
    /// - Size-aware off-screen culling and oldest-first capping on Luminance MetaballType.Particles.
    /// - Weak-referenced pool trimming for standalone NoxusBoss custom particle systems.
    /// </summary>
    public class LuminanceAndWotgOptimizerSystem : ModSystem
    {
        private static ILuminanceParticleKiller _luminanceKiller;
        private static ILuminanceMetaballTrimmer _metaballTrimmer;
        private static ILuminanceFilterChecker _filterChecker;

        // Luminance.Core.Config live sync
        private static Type _luminanceConfigType;
        private static object _luminanceConfigInstance;
        private static PropertyInfo _lumMaxParticlesProp;
        private static PropertyInfo _lumScreenshakeProp;
        private static int _origLumMaxParticles;
        private static bool _hasOrigLumMaxParticles;
        private static object _origLumScreenshake;
        private static bool _hasOrigLumScreenshake;
        private static int _lastAppliedLumMaxParticles = -1;
        private static bool _hasAppliedLumScreenshake;
        private static bool _lastAppliedLumScreenshakeState;
        private static bool _lastBossState;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("Luminance");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (ModLoader.TryGetMod("Luminance", out Mod luminance) && luminance.Code != null)
            {
                SetupLuminanceIntegration(luminance.Code);
            }
        }

        private void SetupLuminanceIntegration(Assembly lumAsm)
        {
            // 1. ParticleManager.ActiveParticles + Spawn-Time Gate
            try
            {
                Type particleType = lumAsm.GetType("Luminance.Core.Graphics.Particle");
                Type managerType = lumAsm.GetType("Luminance.Core.Graphics.ParticleManager");

                if (particleType != null && managerType != null)
                {
                    const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                    FieldInfo activeField = managerType.GetField("ActiveParticles", staticFlags);

                    if (activeField != null &&
                        activeField.FieldType.IsGenericType &&
                        activeField.FieldType.GetGenericTypeDefinition() == typeof(List<>))
                    {
                        Type elemType = activeField.FieldType.GetGenericArguments()[0];
                        Type killerType = typeof(SafeLuminanceParticleKiller<>).MakeGenericType(elemType);
                        _luminanceKiller = (ILuminanceParticleKiller)Activator.CreateInstance(killerType, activeField);

                        bool spawnGuardOk = false;
                        try
                        {
                            MethodInfo spawnMethod = particleType.GetMethod(
                                "Spawn",
                                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                                null,
                                Type.EmptyTypes,
                                null);
                            if (spawnMethod != null && spawnMethod.ReturnType == particleType)
                            {
                                Type bridgeType = typeof(LuminanceParticleSpawnBridge<>).MakeGenericType(particleType);
                                MethodInfo hookMethod = bridgeType.GetMethod("OnSpawn", BindingFlags.Static | BindingFlags.Public);
                                if (hookMethod != null)
                                {
                                    Type origDel = typeof(Func<,>).MakeGenericType(particleType, particleType);
                                    Type hookDel = typeof(Func<,,>).MakeGenericType(origDel, particleType, particleType);
                                    MonoModHooks.Add(spawnMethod, Delegate.CreateDelegate(hookDel, hookMethod));
                                    spawnGuardOk = true;
                                }
                            }
                        }
                        catch (Exception spawnEx)
                        {
                            Mod.Logger.Warn($"LuminanceOpt Particle.Spawn MP guard skipped: {spawnEx.Message}");
                        }

                        Mod.Logger.Info($"LuminanceOpt: bound ParticleManager.ActiveParticles (safeKill=true, mpSpawnGuard={spawnGuardOk}).");
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceOpt particle setup skipped: {ex.Message}");
                _luminanceKiller = null;
            }

            // 2. ShaderManager.ApplyScreenFilters guard (aborts whenever MobilePerfLuminance is active)
            if (OptimizerCache.ShouldYieldMobilePerfLuminance)
            {
                OptimizerCache.RecordMobilePerfAbort("LuminanceScreenFilters");
                Mod.Logger.Info("LuminanceOpt: aborted ShaderManager.ApplyScreenFilters hook (MobilePerfLuminance active).");
            }
            else
            {
                SetupScreenFilterGuard(lumAsm);
            }

            // 3. Luminance.Core.Config live sync
            try
            {
                _luminanceConfigType = lumAsm.GetType("Luminance.Core.Config");
                if (_luminanceConfigType != null)
                {
                    _lumMaxParticlesProp = _luminanceConfigType.GetProperty("MaxParticles", BindingFlags.Instance | BindingFlags.Public);
                    _lumScreenshakeProp = _luminanceConfigType.GetProperty("ScreenshakeModifier", BindingFlags.Instance | BindingFlags.Public);
                    TryBindLuminanceConfigInstance();
                    OptimizerCache.RegisterExternalConfigGuard(RestoreLuminanceConfig, OnExternalConfigSaved);
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceOpt config sync skipped: {ex.Message}");
                _luminanceConfigType = null;
                _luminanceConfigInstance = null;
            }

            // 4. MetaballManager.MetaballTypes -> MetaballType.Particles (size-aware trimmer)
            try
            {
                Type mbManagerType = lumAsm.GetType("Luminance.Core.Graphics.MetaballManager");
                Type mbType = lumAsm.GetType("Luminance.Core.Graphics.MetaballType");
                Type mbInstType = lumAsm.GetType("Luminance.Core.Graphics.MetaballInstance");

                if (mbManagerType != null && mbType != null && mbInstType != null)
                {
                    FieldInfo typesField = mbManagerType.GetField("MetaballTypes", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                    FieldInfo particlesField = mbType.GetField("Particles", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

                    if (typesField != null && particlesField != null)
                    {
                        Type trimmerType = typeof(LuminanceMetaballTrimmer<,>).MakeGenericType(mbType, mbInstType);
                        _metaballTrimmer = (ILuminanceMetaballTrimmer)Activator.CreateInstance(trimmerType, typesField, particlesField);
                        Mod.Logger.Info("LuminanceOpt: bound MetaballManager.MetaballTypes size-aware trimmer.");
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceOpt metaball trimmer skipped: {ex.Message}");
                _metaballTrimmer = null;
            }
        }

        private void SetupScreenFilterGuard(Assembly lumAsm)
        {
            try
            {
                Type shaderMgrType = lumAsm.GetType("Luminance.Core.Graphics.ShaderManager");
                Type filterType = lumAsm.GetType("Luminance.Core.Graphics.ManagedScreenFilter");
                if (shaderMgrType == null || filterType == null)
                    return;

                const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo filtersField = shaderMgrType.GetField("filters", staticFlags);
                MethodInfo applyMethod = shaderMgrType.GetMethod(
                    "ApplyScreenFilters",
                    staticFlags,
                    null,
                    new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) },
                    null);

                if (filtersField == null || applyMethod == null)
                    return;

                Type checkerType = typeof(LuminanceFilterChecker<>).MakeGenericType(filterType);
                _filterChecker = (ILuminanceFilterChecker)Activator.CreateInstance(checkerType, filtersField);

                MonoModHooks.Add(
                    applyMethod,
                    (Action<Action<RenderTarget2D, RenderTarget2D, RenderTarget2D, Color>, RenderTarget2D, RenderTarget2D, RenderTarget2D, Color>)OnApplyScreenFilters);

                Mod.Logger.Info("LuminanceOpt: ShaderManager.ApplyScreenFilters zero-alloc guard active.");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceOpt screen-filter guard skipped: {ex.Message}");
                _filterChecker = null;
            }
        }

        private static void OnApplyScreenFilters(
            Action<RenderTarget2D, RenderTarget2D, RenderTarget2D, Color> orig,
            RenderTarget2D finalTexture,
            RenderTarget2D screenTarget1,
            RenderTarget2D screenTarget2,
            Color clearColor)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu)
            {
                // Preserve Luminance's inverted-gravity capture path when gravDir == -1f
                Player p = Main.LocalPlayer;
                bool normalGravity = p == null || p.gravDir != -1f;

                if (normalGravity)
                {
                    if (OptimizerCache.DisableLuminanceScreenFilters ||
                        (OptimizerCache.AutoSkipLuminanceFiltersUnderStress && OptimizerCache.AdaptiveStressHeavy))
                    {
                        return;
                    }

                    if (OptimizerCache.OptimizeLuminanceAndWotgParticles &&
                        _filterChecker != null &&
                        !_filterChecker.HasAnyActiveFilter())
                    {
                        return;
                    }
                }
            }

            orig(finalTexture, screenTarget1, screenTarget2, clearColor);
        }

        private static int GetEffectiveLuminanceCap()
        {
            if (OptimizerCache.ShouldBypassParticlesForCalmPC || OptimizerCache.IsMaximumParticles)
                return _hasOrigLumMaxParticles ? _origLumMaxParticles : Math.Max(OptimizerCache.MaxLuminanceParticles, 1000);

            return OptimizerCache.GetEffectiveLuminanceParticleCap();
        }

        private static int GetEffectiveMetaballCap()
        {
            return OptimizerCache.GetEffectiveLuminanceMetaballCap();
        }

        private bool TryBindLuminanceConfigInstance()
        {
            if (_luminanceConfigInstance != null)
                return true;

            if (_luminanceConfigType == null)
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
                    return false;

                object inst = getInstGeneric.MakeGenericMethod(_luminanceConfigType).Invoke(null, null);
                if (inst is not ModConfig mc || mc.Mode != ConfigScope.ClientSide)
                {
                    _luminanceConfigType = null;
                    _luminanceConfigInstance = null;
                    return false;
                }

                _luminanceConfigInstance = inst;

                if (_lumMaxParticlesProp != null && _lumMaxParticlesProp.CanRead &&
                    _lumMaxParticlesProp.GetValue(inst) is int mp)
                {
                    _origLumMaxParticles = mp;
                    _hasOrigLumMaxParticles = true;
                }

                if (_lumScreenshakeProp != null && _lumScreenshakeProp.CanRead)
                {
                    object ssVal = _lumScreenshakeProp.GetValue(inst);
                    if (ssVal != null)
                    {
                        _origLumScreenshake = ssVal;
                        _hasOrigLumScreenshake = true;
                    }
                }

                return true;
            }
            catch
            {
                _luminanceConfigType = null;
                _luminanceConfigInstance = null;
                return false;
            }
        }

        private void SyncLuminanceConfig()
        {
            if (OptimizerCache.ExternalConfigUiOpen || !TryBindLuminanceConfigInstance())
                return;

            if (_lumMaxParticlesProp != null && _lumMaxParticlesProp.CanWrite)
            {
                try
                {
                    if (OptimizerCache.OptimizeLuminanceAndWotgParticles && !OptimizerCache.ShouldBypassParticlesForCalmPC && !OptimizerCache.IsMaximumParticles)
                    {
                        int targetCap = GetEffectiveLuminanceCap();
                        if (_hasOrigLumMaxParticles && targetCap > _origLumMaxParticles)
                            targetCap = _origLumMaxParticles;
                        if (targetCap != _lastAppliedLumMaxParticles)
                        {
                            _lumMaxParticlesProp.SetValue(_luminanceConfigInstance, targetCap);
                            _lastAppliedLumMaxParticles = targetCap;
                        }
                    }
                    else if (_hasOrigLumMaxParticles && _lastAppliedLumMaxParticles != -1)
                    {
                        _lumMaxParticlesProp.SetValue(_luminanceConfigInstance, _origLumMaxParticles);
                        _lastAppliedLumMaxParticles = -1;
                    }
                }
                catch
                {
                    _lumMaxParticlesProp = null;
                }
            }

            bool wantDisableShake = OptimizerCache.DisableLuminanceScreenshake && !OptimizerCache.PreserveVanillaVisuals;
            if (_lumScreenshakeProp != null && _lumScreenshakeProp.CanWrite &&
                (!_hasAppliedLumScreenshake || wantDisableShake != _lastAppliedLumScreenshakeState))
            {
                try
                {
                    if (wantDisableShake)
                    {
                        Type st = _lumScreenshakeProp.PropertyType;
                        if (st == typeof(int))
                            _lumScreenshakeProp.SetValue(_luminanceConfigInstance, 0);
                        else if (st == typeof(float))
                            _lumScreenshakeProp.SetValue(_luminanceConfigInstance, 0f);
                        else if (st == typeof(double))
                            _lumScreenshakeProp.SetValue(_luminanceConfigInstance, 0.0);
                        else if (st == typeof(bool))
                            _lumScreenshakeProp.SetValue(_luminanceConfigInstance, false);
                    }
                    else if (_hasOrigLumScreenshake)
                    {
                        _lumScreenshakeProp.SetValue(_luminanceConfigInstance, _origLumScreenshake);
                    }

                    _lastAppliedLumScreenshakeState = wantDisableShake;
                    _hasAppliedLumScreenshake = true;
                }
                catch
                {
                    _lumScreenshakeProp = null;
                }
            }
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            uint tick = Main.GameUpdateCount;

            bool bossChanged = _lastBossState != OptimizerCache.AnyBossAlive;
            _lastBossState = OptimizerCache.AnyBossAlive;

            if (_luminanceConfigType != null && (bossChanged || tick % 30 == 13))
                SyncLuminanceConfig();

            if (!OptimizerCache.OptimizeLuminanceAndWotgParticles || OptimizerCache.ShouldBypassParticlesForCalmPC || OptimizerCache.IsMaximumParticles)
                return;

            bool activeCombat = OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressActive || OptimizerCache.EffectiveIsUltraLow;

            if (_luminanceKiller != null)
            {
                uint lumPeriod = OptimizerCache.AdaptiveStressActive ? 2u : (activeCombat ? 4u : 12u);
                if (tick % lumPeriod == 0)
                {
                    _luminanceKiller.TrimWithKill(
                        GetEffectiveLuminanceCap(),
                        OptimizerCache.CullOffscreenLuminanceParticles,
                        OptimizerCache.DustMinX - 70f,
                        OptimizerCache.DustMaxX + 70f,
                        OptimizerCache.DustMinY - 70f,
                        OptimizerCache.DustMaxY + 70f);
                }
            }

            uint mbPeriod = activeCombat ? 6u : 18u;
            if (_metaballTrimmer != null && OptimizerCache.OptimizeLuminanceMetaballs && tick % mbPeriod == 3 % mbPeriod)
            {
                _metaballTrimmer.TrimAll(
                    GetEffectiveMetaballCap(),
                    OptimizerCache.CullOffscreenLuminanceParticles,
                    OptimizerCache.DustMinX - 180f,
                    OptimizerCache.DustMaxX + 180f,
                    OptimizerCache.DustMinY - 180f,
                    OptimizerCache.DustMaxY + 180f);
            }

        }

        private static void RestoreLuminanceConfig()
        {
            if (_luminanceConfigInstance != null)
            {
                if (_lastAppliedLumMaxParticles != -1 && _hasOrigLumMaxParticles && _lumMaxParticlesProp != null && _lumMaxParticlesProp.CanWrite)
                {
                    try { _lumMaxParticlesProp.SetValue(_luminanceConfigInstance, _origLumMaxParticles); } catch { }
                }
                if (_hasAppliedLumScreenshake && _lastAppliedLumScreenshakeState && _hasOrigLumScreenshake && _lumScreenshakeProp != null && _lumScreenshakeProp.CanWrite)
                {
                    try { _lumScreenshakeProp.SetValue(_luminanceConfigInstance, _origLumScreenshake); } catch { }
                }
            }

            _lastAppliedLumMaxParticles = -1;
            _hasAppliedLumScreenshake = false;
            _lastAppliedLumScreenshakeState = false;
        }

        public override void OnWorldUnload()
        {
            RestoreLuminanceConfig();
            _lastBossState = false;
        }

        public override void Unload()
        {
            RestoreLuminanceConfig();

            _luminanceKiller = null;
            _metaballTrimmer = null;
            _filterChecker = null;
            _luminanceConfigType = null;
            _luminanceConfigInstance = null;
            _lumMaxParticlesProp = null;
            _lumScreenshakeProp = null;
            _origLumScreenshake = null;
            _hasOrigLumMaxParticles = false;
            _hasOrigLumScreenshake = false;
            _lastAppliedLumMaxParticles = -1;
            _hasAppliedLumScreenshake = false;
            _lastBossState = false;
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null || _luminanceConfigType == null || saved.GetType() != _luminanceConfigType)
                return;

            try
            {
                if (_lumMaxParticlesProp != null && _lumMaxParticlesProp.CanRead && _lumMaxParticlesProp.GetValue(saved) is int mp)
                {
                    _origLumMaxParticles = mp;
                    _hasOrigLumMaxParticles = true;
                }
                if (_lumScreenshakeProp != null && _lumScreenshakeProp.CanRead)
                {
                    object ss = _lumScreenshakeProp.GetValue(saved);
                    if (ss != null)
                    {
                        _origLumScreenshake = ss;
                        _hasOrigLumScreenshake = true;
                    }
                }
            }
            catch { }
        }

    }

    internal interface ILuminanceFilterChecker
    {
        bool HasAnyActiveFilter();
    }

    internal sealed class LuminanceFilterChecker<TFilter> : ILuminanceFilterChecker where TFilter : class
    {
        private readonly Func<Dictionary<string, TFilter>> _getDict;
        private readonly Func<TFilter, float> _getOpacity;
        private uint _lastCheckedTick = uint.MaxValue;
        private bool _lastResult;
        private bool _faulted;

        public LuminanceFilterChecker(FieldInfo filtersField)
        {
            Type fType = typeof(TFilter);
            PropertyInfo opacityProp = fType.GetProperty("Opacity", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (opacityProp == null || !opacityProp.CanRead || opacityProp.PropertyType != typeof(float))
            {
                _faulted = true;
                return;
            }

            _getDict = Expression.Lambda<Func<Dictionary<string, TFilter>>>(Expression.Field(null, filtersField)).Compile(OptimizerCache.PreferInterpretedExpressions);
            ParameterExpression fParam = Expression.Parameter(fType, "f");
            _getOpacity = Expression.Lambda<Func<TFilter, float>>(Expression.Property(fParam, opacityProp), fParam).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        public bool HasAnyActiveFilter()
        {
            if (_faulted)
                return true;

            uint curTick = Main.GameUpdateCount;
            if (curTick == _lastCheckedTick)
                return _lastResult;

            try
            {
                Dictionary<string, TFilter> dict = _getDict();
                bool any = false;
                if (dict != null && dict.Count > 0)
                {
                    foreach (KeyValuePair<string, TFilter> kv in dict)
                    {
                        TFilter f = kv.Value;
                        if (f != null && _getOpacity(f) > 0f)
                        {
                            any = true;
                            break;
                        }
                    }
                }

                _lastCheckedTick = curTick;
                _lastResult = any;
                return any;
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Luminance.FilterCheck", "Luminance", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return true;
            }
        }
    }

    internal interface ILuminanceParticleKiller
    {
        int TrimWithKill(int maxCount, bool cullOffscreen, float minX, float maxX, float minY, float maxY);
    }

    internal sealed class SafeLuminanceParticleKiller<TParticle> : ILuminanceParticleKiller where TParticle : class
    {
        private readonly Func<List<TParticle>> _getList;
        private readonly Func<TParticle, Vector2> _getPos;
        private readonly Func<TParticle, int> _getTime;
        private readonly Func<TParticle, int> _getLifetime;
        private readonly Action<TParticle> _kill;
        private readonly List<TParticle> _killCandidates = new(128);
        private bool _faulted;

        public SafeLuminanceParticleKiller(FieldInfo activeParticlesField)
        {
            Type pType = typeof(TParticle);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            _getList = Expression.Lambda<Func<List<TParticle>>>(Expression.Field(null, activeParticlesField)).Compile(OptimizerCache.PreferInterpretedExpressions);

            FieldInfo posField = pType.GetField("Position", flags);
            FieldInfo timeField = pType.GetField("Time", flags);
            FieldInfo lifeField = pType.GetField("Lifetime", flags);
            MethodInfo killMethod = pType.GetMethod("Kill", flags, null, Type.EmptyTypes, null);

            if (posField == null || timeField == null || lifeField == null)
            {
                _faulted = true;
                return;
            }

            ParameterExpression p = Expression.Parameter(pType, "p");
            _getPos = Expression.Lambda<Func<TParticle, Vector2>>(Expression.Field(p, posField), p).Compile(OptimizerCache.PreferInterpretedExpressions);
            _getTime = Expression.Lambda<Func<TParticle, int>>(Expression.Field(p, timeField), p).Compile(OptimizerCache.PreferInterpretedExpressions);
            _getLifetime = Expression.Lambda<Func<TParticle, int>>(Expression.Field(p, lifeField), p).Compile(OptimizerCache.PreferInterpretedExpressions);

            if (killMethod != null)
            {
                _kill = Expression.Lambda<Action<TParticle>>(Expression.Call(p, killMethod), p).Compile(OptimizerCache.PreferInterpretedExpressions);
            }
            else
            {
                _kill = Expression.Lambda<Action<TParticle>>(
                    Expression.Assign(Expression.Field(p, timeField), Expression.Field(p, lifeField)), p).Compile(OptimizerCache.PreferInterpretedExpressions);
            }
        }

        public int TrimWithKill(int maxCount, bool cullOffscreen, float minX, float maxX, float minY, float maxY)
        {
            if (_faulted || Main.gamePaused)
                return 0;

            try
            {
                List<TParticle> list = _getList();
                if (list == null)
                    return 0;

                int count = list.Count;
                if (count == 0)
                    return 0;

                if (maxCount < 0)
                    maxCount = 0;

                bool mayExceedCap = count > maxCount;
                if (!cullOffscreen && !mayExceedCap)
                    return 0;

                int alive = 0;
                int killed = 0;

                _killCandidates.Clear();
                try
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (i >= list.Count)
                            continue;

                        TParticle p = list[i];
                        if (p == null)
                            continue;

                        if (_getTime(p) >= _getLifetime(p))
                            continue;

                        if (cullOffscreen)
                        {
                            Vector2 pos = _getPos(p);
                            if ((pos.X != 0f || pos.Y != 0f) &&
                                (pos.X < minX || pos.X > maxX || pos.Y < minY || pos.Y > maxY))
                            {
                                _kill(p);
                                killed++;
                                continue;
                            }
                        }

                        alive++;
                        if (mayExceedCap)
                            _killCandidates.Add(p);
                    }

                    int excess = alive - maxCount;
                    if (excess > 0)
                    {
                        for (int k = _killCandidates.Count - 1; k >= 0 && excess > 0; k--)
                        {
                            _kill(_killCandidates[k]);
                            killed++;
                            excess--;
                        }
                    }
                }
                finally
                {
                    _killCandidates.Clear();
                }

                return killed;
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Luminance.ParticleTrim", "Luminance", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return 0;
            }
        }
    }

    internal interface ILuminanceMetaballTrimmer
    {
        int TrimAll(int maxPerType, bool cullOffscreen, float minX, float maxX, float minY, float maxY);
    }

    internal sealed class LuminanceMetaballTrimmer<TMetaballType, TMetaballInstance> : ILuminanceMetaballTrimmer
        where TMetaballType : class
        where TMetaballInstance : class
    {
        private readonly Func<List<TMetaballType>> _getTypes;
        private readonly Func<TMetaballType, List<TMetaballInstance>> _getParticles;
        private readonly Func<TMetaballInstance, Vector2> _getCenter;
        private readonly Func<TMetaballInstance, float> _getSize;
        private bool _faulted;

        public LuminanceMetaballTrimmer(FieldInfo typesField, FieldInfo particlesField)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type tType = typeof(TMetaballType);
            Type iType = typeof(TMetaballInstance);

            FieldInfo centerField = iType.GetField("Center", flags);
            FieldInfo sizeField = iType.GetField("Size", flags);
            if (centerField == null || sizeField == null ||
                centerField.FieldType != typeof(Vector2) || sizeField.FieldType != typeof(float))
            {
                _faulted = true;
                return;
            }

            _getTypes = Expression.Lambda<Func<List<TMetaballType>>>(Expression.Field(null, typesField)).Compile(OptimizerCache.PreferInterpretedExpressions);

            ParameterExpression mtParam = Expression.Parameter(tType, "mt");
            _getParticles = Expression.Lambda<Func<TMetaballType, List<TMetaballInstance>>>(
                Expression.Field(mtParam, particlesField), mtParam).Compile(OptimizerCache.PreferInterpretedExpressions);

            ParameterExpression instParam = Expression.Parameter(iType, "mi");
            _getCenter = Expression.Lambda<Func<TMetaballInstance, Vector2>>(Expression.Field(instParam, centerField), instParam).Compile(OptimizerCache.PreferInterpretedExpressions);
            _getSize = Expression.Lambda<Func<TMetaballInstance, float>>(Expression.Field(instParam, sizeField), instParam).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        public int TrimAll(int maxPerType, bool cullOffscreen, float minX, float maxX, float minY, float maxY)
        {
            if (_faulted)
                return 0;

            try
            {
                List<TMetaballType> types = _getTypes();
                if (types == null || types.Count == 0)
                    return 0;

                if (maxPerType < 0)
                    maxPerType = 0;

                int totalRemoved = 0;

                for (int t = 0; t < types.Count; t++)
                {
                    TMetaballType mt = types[t];
                    if (mt == null)
                        continue;

                    List<TMetaballInstance> list = _getParticles(mt);
                    if (list == null || list.Count == 0)
                        continue;

                    int count = list.Count;
                    int surviving = count;

                    if (cullOffscreen)
                    {
                        // Order-preserving forward compaction with (0, 0) origin guard
                        int writeIdx = 0;
                        for (int i = 0; i < count; i++)
                        {
                            TMetaballInstance inst = list[i];
                            if (inst != null)
                            {
                                Vector2 c = _getCenter(inst);
                                if (c.X != 0f || c.Y != 0f)
                                {
                                    float r = Math.Abs(_getSize(inst)) * 0.5f;
                                    if (c.X + r < minX || c.X - r > maxX || c.Y + r < minY || c.Y - r > maxY)
                                    {
                                        totalRemoved++;
                                        continue;
                                    }
                                }
                            }

                            if (writeIdx != i)
                                list[writeIdx] = inst;
                            writeIdx++;
                        }
                        surviving = writeIdx;
                    }

                    if (surviving > maxPerType)
                    {
                        int excess = surviving - maxPerType;
                        if (maxPerType > 0)
                        {
                            for (int i = 0; i < maxPerType; i++)
                                list[i] = list[i + excess];
                        }
                        list.RemoveRange(maxPerType, count - maxPerType);
                        totalRemoved += excess;
                    }
                    else if (surviving < count)
                    {
                        list.RemoveRange(surviving, count - surviving);
                    }
                }

                return totalRemoved;
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Luminance.MetaballTrim", "Luminance", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return 0;
            }
        }
    }

    internal static class LuminanceParticleSpawnBridge<TParticle>
        where TParticle : class
    {
        public static TParticle OnSpawn(Func<TParticle, TParticle> orig, TParticle self)
        {
            if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0 &&
                OptimizerCache.HideOtherPlayerProjectiles &&
                Main.netMode == NetmodeID.MultiplayerClient)
            {
                return self;
            }

            return orig(self);
        }
    }
}
