using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Weak-referenced InfernumMode optimizer (zero hard dependency):
    /// - Syncs InfernumConfig.ReducedGraphicsConfig in UltraLow/MaxFPS or during Boss/Heavy Stress (restored on unload).
    /// - Guards ScreenEffectSystem.SetBlurEffect &amp; SetFlashEffect in UltraLow/MaxFPS or Heavy Stress
    ///   to eliminate expensive full-screen Gaussian blur &amp; flash FBO passes while keeping all boss telegraphs intact.
    /// - Auto-discovers &amp; trims standalone InfernumMode static List&lt;T&gt; particle/fog/bloom pools.
    /// </summary>
    public class InfernumOptimizerSystem : ModSystem
    {
        private static object _infernumConfigInstance;
        private static MemberInfo _reducedGraphicsMember;
        private static MemberInfo _flashbangMember;

        private static bool _origReducedGraphics;
        private static bool _hasOrigReducedGraphics;
        private static bool _origFlashbang;
        private static bool _hasOrigFlashbang;

        private static bool _hasAppliedConfig;
        private static bool _lastAppliedReducedState;
        private static bool _lastBossState;

        private static Action _clearInfernumPixelationBridge;
        private static Action _resetInfernumPixelationWorldState;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("InfernumMode");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (!ModLoader.TryGetMod("InfernumMode", out Mod infernum) || infernum.Code == null)
                return;

            Assembly infAsm = infernum.Code;

            SetupInfernumConfig(infAsm);
            AttachScreenEffectGuards(infAsm);
            if (OptimizerCache.ShouldYieldToPF)
            {
                Mod.Logger.Info("InfernumOpt: yielded PixelationRenderTargetManager to PerformanceFixes at load time (0 pixelation hooks registered).");
            }
            else
            {
                AttachInfernumPixelationGuard(infAsm);
            }
        }

        private void SetupInfernumConfig(Assembly infAsm)
        {
            try
            {
                Type cfgType = infAsm.GetType("InfernumMode.Core.InfernumConfig")
                    ?? FindTypeByName(infAsm, "InfernumConfig");

                if (cfgType == null)
                    return;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                _infernumConfigInstance = cfgType.GetProperty("Instance", sFlags)?.GetValue(null)
                    ?? cfgType.GetField("Instance", sFlags)?.GetValue(null);

                if (_infernumConfigInstance == null)
                {
                    MethodInfo getInst = typeof(ModContent).GetMethod("GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                    _infernumConfigInstance = getInst?.MakeGenericMethod(cfgType).Invoke(null, null);
                }

                if (_infernumConfigInstance == null)
                    return;

                _reducedGraphicsMember = FindInstanceMember(cfgType, "ReducedGraphicsConfig");
                _flashbangMember = FindInstanceMember(cfgType, "FlashbangOverlays");

                if (TryGetBool(_reducedGraphicsMember, _infernumConfigInstance, out bool rg))
                {
                    _origReducedGraphics = rg;
                    _hasOrigReducedGraphics = true;
                }

                if (TryGetBool(_flashbangMember, _infernumConfigInstance, out bool fb))
                {
                    _origFlashbang = fb;
                    _hasOrigFlashbang = true;
                }

                OptimizerCache.RegisterExternalConfigGuard(RestoreInfernumConfig, OnExternalConfigSaved);
                Mod.Logger.Info(
                    $"InfernumOpt: bound InfernumConfig (reducedGfx={_reducedGraphicsMember != null}, flashbang={_flashbangMember != null}).");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumOpt config sync skipped: {ex.Message}");
                _infernumConfigInstance = null;
            }
        }

        private void AttachScreenEffectGuards(Assembly infAsm)
        {
            try
            {
                Type fxType = infAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.ScreenEffectSystem")
                    ?? infAsm.GetType("InfernumMode.Core.GlobalInstances.Systems.ScreenEffectSystem")
                    ?? FindTypeByName(infAsm, "ScreenEffectSystem");

                if (fxType == null)
                    return;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                int hooked = 0;

                MethodInfo blurMethod = fxType.GetMethod(
                    "SetBlurEffect",
                    sFlags,
                    null,
                    new[] { typeof(Vector2), typeof(float), typeof(int) },
                    null);
                if (blurMethod != null && blurMethod.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        blurMethod,
                        (Action<Action<Vector2, float, int>, Vector2, float, int>)OnSetBlurOrFlashEffect);
                    hooked++;
                }

                MethodInfo flashMethod = fxType.GetMethod(
                    "SetFlashEffect",
                    sFlags,
                    null,
                    new[] { typeof(Vector2), typeof(float), typeof(int) },
                    null);
                if (flashMethod != null && flashMethod.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        flashMethod,
                        (Action<Action<Vector2, float, int>, Vector2, float, int>)OnSetBlurOrFlashEffect);
                    hooked++;
                }

                MethodInfo anyActiveMethod = fxType.GetMethod("AnyBlurOrFlashActive", sFlags, null, Type.EmptyTypes, null);
                if (anyActiveMethod != null && anyActiveMethod.ReturnType == typeof(bool))
                {
                    MonoModHooks.Add(anyActiveMethod, (Func<Func<bool>, bool>)OnAnyBlurOrFlashActive);
                    hooked++;
                }

                if (hooked > 0)
                    Mod.Logger.Info($"InfernumOpt: ScreenEffectSystem blur/flash guard active ({hooked} hook(s)).");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumOpt ScreenEffectSystem guard skipped: {ex.Message}");
            }
        }

        private static void OnSetBlurOrFlashEffect(
            Action<Vector2, float, int> orig,
            Vector2 center,
            float intensity,
            int lifetime)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.DisableInfernumBlurAndFlash &&
                !OptimizerCache.PreserveVanillaVisuals &&
                !Main.gameMenu &&
                (OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AdaptiveStressHeavy))
            {
                return;
            }

            orig(center, intensity, lifetime);
        }

        private static bool OnAnyBlurOrFlashActive(Func<bool> orig)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.DisableInfernumBlurAndFlash &&
                !OptimizerCache.PreserveVanillaVisuals &&
                !Main.gameMenu &&
                (OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AdaptiveStressHeavy))
            {
                return false;
            }

            return orig();
        }

        private void AttachInfernumPixelationGuard(Assembly infAsm)
        {
            try
            {
                Type mgrType = infAsm.GetType("InfernumMode.Common.Graphics.Primitives.PixelationRenderTargetManager");
                if (mgrType == null)
                    return;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                FieldInfo listMain = mgrType.GetField("pixelPrimDrawersList", sFlags);
                FieldInfo listBefore = mgrType.GetField("pixelPrimDrawersListBeforeNPCs", sFlags);
                if (listMain == null || listBefore == null || !listMain.FieldType.IsGenericType)
                    return;

                Type ifaceType = listMain.FieldType.GetGenericArguments()[0];
                MethodInfo drawTargets = mgrType.GetMethod("DrawToCustomRenderTargets", iFlags, null, new[] { typeof(On_Main.orig_CheckMonoliths) }, null);
                MethodInfo drawScaled = mgrType.GetMethod("DrawScaledTarget", sFlags, null, new[] { typeof(RenderTarget2D) }, null);
                if (ifaceType == null || drawTargets == null || drawScaled == null)
                    return;

                Type bridgeType = typeof(InfernumPixelationBridge<,>).MakeGenericType(mgrType, ifaceType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo resetMethod = bridgeType.GetMethod("ResetWorldState", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawTargets = bridgeType.GetMethod("OnDrawToCustomRenderTargets", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawScaled = bridgeType.GetMethod("OnDrawScaledTarget", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || onDrawTargets == null || onDrawScaled == null)
                    return;

                bool ok = (bool)initMethod.Invoke(null, new object[] { listMain, listBefore });
                if (!ok)
                    return;

                Type origTargetsType = typeof(Action<,>).MakeGenericType(mgrType, typeof(On_Main.orig_CheckMonoliths));
                Type hookTargetsType = typeof(Action<,,>).MakeGenericType(origTargetsType, mgrType, typeof(On_Main.orig_CheckMonoliths));
                Delegate hookTargetsDel = Delegate.CreateDelegate(hookTargetsType, onDrawTargets);

                Delegate hookScaledDel = Delegate.CreateDelegate(typeof(Action<Action<RenderTarget2D>, RenderTarget2D>), onDrawScaled);

                MonoModHooks.Add(drawTargets, hookTargetsDel);
                MonoModHooks.Add(drawScaled, hookScaledDel);

                if (clearMethod != null)
                    _clearInfernumPixelationBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);
                if (resetMethod != null)
                    _resetInfernumPixelationWorldState = (Action)Delegate.CreateDelegate(typeof(Action), resetMethod);

                Mod.Logger.Info("InfernumOpt: PixelationRenderTargetManager lossless empty-layer skip active.");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumOpt PixelationRenderTargetManager guard skipped: {ex.Message}");
            }
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            uint tick = Main.GameUpdateCount;

            bool bossChanged = _lastBossState != OptimizerCache.AnyBossAlive;
            _lastBossState = OptimizerCache.AnyBossAlive;

            if (_infernumConfigInstance != null && !OptimizerCache.ExternalConfigUiOpen && (bossChanged || tick % 30 == 17))
                SyncInfernumConfig();
        }

        private static void SyncInfernumConfig()
        {
            if (OptimizerCache.ExternalConfigUiOpen)
                return;

            bool wantReduced = OptimizerCache.OptimizeInfernumVisuals &&
                !OptimizerCache.PreserveVanillaVisuals &&
                (OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AnyBossAlive);

            if (_hasAppliedConfig && wantReduced == _lastAppliedReducedState)
                return;

            if (_reducedGraphicsMember != null)
            {
                try
                {
                    if (wantReduced)
                        SetBool(_reducedGraphicsMember, _infernumConfigInstance, true);
                    else if (_hasOrigReducedGraphics)
                        SetBool(_reducedGraphicsMember, _infernumConfigInstance, _origReducedGraphics);
                }
                catch
                {
                    _reducedGraphicsMember = null;
                }
            }

            if (_flashbangMember != null)
            {
                try
                {
                    bool disableFlash = wantReduced && OptimizerCache.DisableInfernumBlurAndFlash;
                    if (disableFlash)
                        SetBool(_flashbangMember, _infernumConfigInstance, false);
                    else if (_hasOrigFlashbang)
                        SetBool(_flashbangMember, _infernumConfigInstance, _origFlashbang);
                }
                catch
                {
                    _flashbangMember = null;
                }
            }

            _lastAppliedReducedState = wantReduced;
            _hasAppliedConfig = true;
        }

        private static void RestoreInfernumConfig()
        {
            if (_infernumConfigInstance != null && _hasAppliedConfig && _lastAppliedReducedState)
            {
                if (_hasOrigReducedGraphics && _reducedGraphicsMember != null)
                {
                    try { SetBool(_reducedGraphicsMember, _infernumConfigInstance, _origReducedGraphics); } catch { }
                }
                if (_hasOrigFlashbang && _flashbangMember != null)
                {
                    try { SetBool(_flashbangMember, _infernumConfigInstance, _origFlashbang); } catch { }
                }
            }

            _hasAppliedConfig = false;
            _lastAppliedReducedState = false;
        }

        public override void OnWorldUnload()
        {
            RestoreInfernumConfig();
            _lastBossState = false;
            try { _resetInfernumPixelationWorldState?.Invoke(); } catch { }
        }

        public override void Unload()
        {
            RestoreInfernumConfig();
            try { _clearInfernumPixelationBridge?.Invoke(); } catch { }

            _clearInfernumPixelationBridge = null;
            _resetInfernumPixelationWorldState = null;
            _infernumConfigInstance = null;
            _reducedGraphicsMember = null;
            _flashbangMember = null;
            _hasOrigReducedGraphics = false;
            _hasOrigFlashbang = false;
            _lastBossState = false;
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null || _infernumConfigInstance == null || saved.GetType() != _infernumConfigInstance.GetType())
                return;

            try
            {
                if (TryGetBool(_reducedGraphicsMember, saved, out bool rg)) { _origReducedGraphics = rg; _hasOrigReducedGraphics = true; }
                if (TryGetBool(_flashbangMember, saved, out bool fb)) { _origFlashbang = fb; _hasOrigFlashbang = true; }
            }
            catch { }
        }

        private static Type[] GetTypesSafe(Assembly asm)
        {
            try { return asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                var valid = new List<Type>(ex.Types.Length);
                for (int i = 0; i < ex.Types.Length; i++)
                    if (ex.Types[i] != null) valid.Add(ex.Types[i]);
                return valid.ToArray();
            }
            catch { return Array.Empty<Type>(); }
        }

        private static Type FindTypeByName(Assembly asm, string simpleName)
        {
            Type[] types = GetTypesSafe(asm);
            for (int i = 0; i < types.Length; i++)
            {
                if (types[i] != null && string.Equals(types[i].Name, simpleName, StringComparison.Ordinal))
                    return types[i];
            }
            return null;
        }

        private static MemberInfo FindInstanceMember(Type type, string name)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            return (MemberInfo)type.GetProperty(name, flags) ?? type.GetField(name, flags);
        }

        private static bool TryGetBool(MemberInfo m, object target, out bool val)
        {
            val = false;
            if (m == null || target == null) return false;
            try
            {
                object raw = m is PropertyInfo p && p.CanRead ? p.GetValue(target) : (m is FieldInfo f ? f.GetValue(target) : null);
                if (raw is bool b) { val = b; return true; }
            }
            catch { }
            return false;
        }

        private static void SetBool(MemberInfo m, object target, bool val)
        {
            if (m is PropertyInfo p && p.CanWrite && p.PropertyType == typeof(bool))
                p.SetValue(target, val);
            else if (m is FieldInfo f && !f.IsInitOnly && f.FieldType == typeof(bool))
                f.SetValue(target, val);
        }
    }

    /// <summary>
    /// Visually lossless empty-layer skip for InfernumMode.Common.Graphics.Primitives.PixelationRenderTargetManager.
    /// Eliminates 2 offscreen RT swaps/clears and 2 full-screen SpriteBatch blits per frame whenever zero
    /// Infernum IPixelPrimitiveDrawer NPCs/Projectiles exist (works across all profiles &amp; non-Infernum bosses).
    /// </summary>
    internal static class InfernumPixelationBridge<TMgr, TIface>
        where TMgr : class
        where TIface : class
    {
        private static Func<int> _getMainCount;
        private static Func<int> _getBeforeCount;
        private static ulong _pixProjFlag;
        private static ulong _pixNpcFlag;
        private static bool _hasContent;
        private static bool _needsClear = true;
        private static bool _faulted;

        public static bool Initialize(FieldInfo listMainField, FieldInfo listBeforeField)
        {
            try
            {
                _getMainCount = CompileCountGetter(listMainField);
                _getBeforeCount = CompileCountGetter(listBeforeField);
                if (_getMainCount == null || _getBeforeCount == null)
                    return false;

                _pixProjFlag = EntityCensusSystem.RegisterProjAssignableTo(typeof(TIface));
                _pixNpcFlag = EntityCensusSystem.RegisterNpcAssignableTo(typeof(TIface));
                _hasContent = false;
                _needsClear = true;
                _faulted = false;
                return true;
            }
            catch
            {
                Clear();
                return false;
            }
        }

        private static Func<int> CompileCountGetter(FieldInfo field)
        {
            PropertyInfo countProp = field.FieldType.GetProperty("Count");
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;

            MemberExpression fieldExpr = Expression.Field(null, field);
            ConditionalExpression body = Expression.Condition(
                Expression.NotEqual(fieldExpr, Expression.Constant(null, field.FieldType)),
                Expression.Property(fieldExpr, countProp),
                Expression.Constant(0));
            return Expression.Lambda<Func<int>>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        public static void ResetWorldState()
        {
            _hasContent = false;
            _needsClear = true;
        }

        public static void Clear()
        {
            _getMainCount = null;
            _getBeforeCount = null;
            _pixProjFlag = 0UL;
            _pixNpcFlag = 0UL;
            _hasContent = false;
            _needsClear = true;
            _faulted = false;
        }

        private static bool HasAnyPixelDrawer()
        {
            if (_getMainCount != null && _getMainCount() > 0)
                return true;
            if (_getBeforeCount != null && _getBeforeCount() > 0)
                return true;

            return EntityCensusSystem.HasProjFlag(_pixProjFlag) ||
                   EntityCensusSystem.HasNpcFlag(_pixNpcFlag);
        }

        public static void OnDrawToCustomRenderTargets(
            Action<TMgr, On_Main.orig_CheckMonoliths> origHook,
            TMgr self,
            On_Main.orig_CheckMonoliths origCheckMonoliths)
        {
            if (_faulted || !OptimizerCache.ConfigLoaded || !OptimizerCache.SkipEmptyCalamityRenderTargets)
            {
                _hasContent = true;
                _needsClear = true;
                origHook(self, origCheckMonoliths);
                return;
            }

            if (Main.gameMenu)
            {
                origCheckMonoliths();
                return;
            }

            bool callOrigHook = false;
            try
            {
                if (HasAnyPixelDrawer())
                {
                    _hasContent = true;
                    _needsClear = true;
                    callOrigHook = true;
                }
                else if (_needsClear)
                {
                    // Run Infernum's method one final frame so both RTs clear cleanly to transparent
                    _hasContent = false;
                    _needsClear = false;
                    callOrigHook = true;
                }
                else
                {
                    _hasContent = false;
                }
            }
            catch (Exception ex)
            {
                _faulted = true;
                _hasContent = true;
                PatchHealthRegistry.RecordRuntimeTrip("Infernum.Pixelation", "InfernumMode", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                callOrigHook = true;
            }

            if (callOrigHook)
                origHook(self, origCheckMonoliths);
            else
                origCheckMonoliths();
        }

        public static void OnDrawScaledTarget(Action<RenderTarget2D> orig, RenderTarget2D target)
        {
            if (!_faulted && OptimizerCache.ConfigLoaded && OptimizerCache.SkipEmptyCalamityRenderTargets && !_hasContent)
                return;

            orig(target);
        }
    }
}
