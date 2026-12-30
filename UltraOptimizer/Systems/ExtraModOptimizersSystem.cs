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
    /// Weak-referenced optimizers for optional heavy visual/boss mods (zero hard dependencies):
    /// - VFXPlus (VFX+): lossless empty-list skip on ShaderParticleHandler.UpdateParticles &amp; DrawAllParticles,
    ///   spawn-time off-screen/cap gate on SpawnParticle, safe Kill()-based periodic trimming,
    ///   and lossless idle skips on PixelationSystem + AdditivePixelationSystem (eliminating 10 LINQ iterators/frame when idle).
    /// - CatalystMod (Astrageldon): live-syncs CatalystClientConfig.TextSparkles (restored on exit/unload).
    /// </summary>
    public class ExtraModOptimizersSystem : ModSystem
    {
        private static readonly List<IDisposable> _ownedHooks = new();

        // VFXPlus state
        private static Action _clearVfxPlusBridge;
        private static Action _clearVfxPixelBridge;
        private static Action _clearVfxAddPixelBridge;
        private static Func<int> _vfxGetParticleCount;
        private static Func<bool> _vfxIsUpdating;
        private static IVfxPlusSafeKiller _vfxSafeKiller;

        // CatalystMod state
        private static Type _catalystConfigType;
        private static object _catalystConfigInstance;
        private static MemberInfo _catalystTextSparklesMember;
        private static bool _origCatalystTextSparkles;
        private static bool _hasOrigCatalystTextSparkles;
        private static bool _hasAppliedCatalystSparkles;
        private static bool _lastCatalystSparklesDisabled;

        private static bool _lastBossState;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && (ModLoader.HasMod("VFXPlus") || ModLoader.HasMod("CatalystMod"));
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            if (ModLoader.TryGetMod("VFXPlus", out Mod vfxPlus) && vfxPlus.Code != null)
            {
                SetupVfxPlus(vfxPlus.Code);
                SetupVfxPlusPixelation(vfxPlus.Code);
            }

            if (ModLoader.TryGetMod("CatalystMod", out Mod catalyst) && catalyst.Code != null)
                SetupCatalystMod(catalyst.Code);

            if (_catalystConfigType != null)
                OptimizerCache.RegisterExternalConfigGuard(RestoreExternalConfigs, OnExternalConfigSaved);
        }

        // =====================================================================
        // 1. VFXPlus (VFX+)
        // =====================================================================
        private void SetupVfxPlus(Assembly vfxAsm)
        {
            try
            {
                Type handlerType = vfxAsm.GetType("VFXPlus.Common.ShaderParticleHandler");
                Type particleType = vfxAsm.GetType("VFXPlus.Common.ShaderParticle");
                if (handlerType == null || particleType == null)
                    return;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                FieldInfo particlesField = handlerType.GetField("particles", sFlags);
                FieldInfo toSpawnField = handlerType.GetField("particlesToSpawn", sFlags);
                FieldInfo toKillField = handlerType.GetField("particlesToKill", sFlags);
                FieldInfo updatingField = handlerType.GetField("updatingParticles", sFlags);

                if (particlesField == null || !particlesField.FieldType.IsGenericType ||
                    particlesField.FieldType.GetGenericTypeDefinition() != typeof(List<>))
                {
                    return;
                }

                Type elemType = particlesField.FieldType.GetGenericArguments()[0];
                _vfxGetParticleCount = CompileNullSafeListCountGetter(particlesField);
                if (updatingField != null && updatingField.FieldType == typeof(bool))
                    _vfxIsUpdating = Expression.Lambda<Func<bool>>(Expression.Field(null, updatingField)).Compile(OptimizerCache.PreferInterpretedExpressions);

                Type bridgeType = typeof(VfxPlusParticleBridge<>).MakeGenericType(elemType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onSpawnMethod = bridgeType.GetMethod("OnSpawnParticle", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onUpdateMethod = bridgeType.GetMethod("OnUpdateParticles", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawMethod = bridgeType.GetMethod("OnDrawAllParticles", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || onSpawnMethod == null)
                    return;

                bool ok = (bool)initMethod.Invoke(null, new object[] { particlesField, toSpawnField, toKillField });
                if (!ok)
                    return;

                if (clearMethod != null)
                    _clearVfxPlusBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                int hooked = 0;

                MethodInfo spawnMethod = handlerType.GetMethod("SpawnParticle", sFlags, null, new[] { elemType }, null);
                if (spawnMethod != null && spawnMethod.ReturnType == typeof(void))
                {
                    Type origType = typeof(Action<>).MakeGenericType(elemType);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, elemType);
                    MonoModHooks.Add(spawnMethod, Delegate.CreateDelegate(hookType, onSpawnMethod));
                    hooked++;
                }

                MethodInfo updateMethod = handlerType.GetMethod("UpdateParticles", sFlags, null, Type.EmptyTypes, null);
                if (updateMethod != null && updateMethod.ReturnType == typeof(void) && onUpdateMethod != null)
                {
                    MonoModHooks.Add(updateMethod, (Action<Action>)Delegate.CreateDelegate(typeof(Action<Action>), onUpdateMethod));
                    hooked++;
                }

                MethodInfo drawMethod = handlerType.GetMethod("DrawAllParticles", sFlags, null, new[] { typeof(SpriteBatch) }, null);
                if (drawMethod != null && drawMethod.ReturnType == typeof(void) && onDrawMethod != null)
                {
                    MonoModHooks.Add(drawMethod, (Action<Action<SpriteBatch>, SpriteBatch>)Delegate.CreateDelegate(typeof(Action<Action<SpriteBatch>, SpriteBatch>), onDrawMethod));
                    hooked++;
                }

                Type killerType = typeof(SafeVfxPlusParticleKiller<>).MakeGenericType(elemType);
                _vfxSafeKiller = (IVfxPlusSafeKiller)Activator.CreateInstance(killerType, particlesField);

                Mod.Logger.Info($"ExtraModOpt (VFXPlus): ShaderParticleHandler active (hooks={hooked}, safeKill={_vfxSafeKiller != null}).");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"ExtraModOpt (VFXPlus) skipped: {ex.Message}");
            }
        }

        private void SetupVfxPlusPixelation(Assembly vfxAsm)
        {
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type targetType = vfxAsm.GetType("VFXPlus.Common.Drawing.PixelationTarget");
            FieldInfo renderTimerField = targetType?.GetField("renderTimer", iFlags);
            if (targetType == null || renderTimerField == null || renderTimerField.FieldType != typeof(int))
            {
                PatchHealthRegistry.RecordAutoDisabled("VFXPlus.PixelationIdle", "VFXPlus", "PixelationTarget.renderTimer not found", Mod);
                return;
            }

            int h1 = TryHookVfxPixelationSystem(
                vfxAsm,
                "VFXPlus.Common.Drawing.PixelationSystem",
                targetType,
                renderTimerField,
                "VFXPlus.PixelationIdle",
                ref _clearVfxPixelBridge);

            int h2 = TryHookVfxPixelationSystem(
                vfxAsm,
                "VFXPlus.Common.Drawing.AdditivePixelationSystem",
                targetType,
                renderTimerField,
                "VFXPlus.AdditivePixelationIdle",
                ref _clearVfxAddPixelBridge);

            if (h1 > 0 || h2 > 0)
                Mod.Logger.Info($"ExtraModOpt (VFXPlus): Pixelation idle skips active (pixel={h1}h, additive={h2}h).");
        }

        private int TryHookVfxPixelationSystem(
            Assembly vfxAsm,
            string sysTypeName,
            Type targetType,
            FieldInfo renderTimerField,
            string patchId,
            ref Action clearAction)
        {
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type sysType = vfxAsm.GetType(sysTypeName);
            if (sysType == null)
            {
                PatchHealthRegistry.RecordAutoDisabled(patchId, "VFXPlus", $"{sysTypeName} not found", Mod);
                return 0;
            }

            using var group = new AtomicPatchGroup();
            try
            {
                FieldInfo targetsField = sysType.GetField("pixelationTargets", iFlags);
                MethodInfo drawTargets = sysType.GetMethod(
                    "DrawTargets",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_DrawCachedProjs), typeof(Main), typeof(List<int>), typeof(bool) },
                    null);
                MethodInfo drawDust = sysType.GetMethod(
                    "DrawDustTargets",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_DrawDust), typeof(Main) },
                    null);

                if (targetsField == null ||
                    drawTargets == null || drawTargets.ReturnType != typeof(void) ||
                    drawDust == null || drawDust.ReturnType != typeof(void))
                {
                    group.Rollback(patchId, "VFXPlus", "PixelationSystem fields/methods changed", Mod);
                    return 0;
                }

                Type bridgeType = typeof(VfxPlusPixelationBridge<,>).MakeGenericType(sysType, targetType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawTargets = bridgeType.GetMethod("OnDrawTargets", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawDust = bridgeType.GetMethod("OnDrawDustTargets", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || onDrawTargets == null || onDrawDust == null ||
                    !(bool)initMethod.Invoke(null, new object[] { targetsField, renderTimerField, patchId }))
                {
                    group.Rollback(patchId, "VFXPlus", "Pixelation bridge init failed", Mod);
                    return 0;
                }

                if (clearMethod != null)
                    clearAction = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                Type origTargetsType = typeof(Action<,,,,>).MakeGenericType(
                    sysType, typeof(On_Main.orig_DrawCachedProjs), typeof(Main), typeof(List<int>), typeof(bool));
                Type hookTargetsType = typeof(Action<,,,,,>).MakeGenericType(
                    origTargetsType, sysType, typeof(On_Main.orig_DrawCachedProjs), typeof(Main), typeof(List<int>), typeof(bool));
                group.Add(new Hook(drawTargets, Delegate.CreateDelegate(hookTargetsType, onDrawTargets)));

                Type origDustType = typeof(Action<,,>).MakeGenericType(sysType, typeof(On_Main.orig_DrawDust), typeof(Main));
                Type hookDustType = typeof(Action<,,,>).MakeGenericType(origDustType, sysType, typeof(On_Main.orig_DrawDust), typeof(Main));
                group.Add(new Hook(drawDust, Delegate.CreateDelegate(hookDustType, onDrawDust)));

                return group.Commit(patchId, "VFXPlus", _ownedHooks, "DrawTargets+DrawDustTargets");
            }
            catch (Exception ex)
            {
                try { clearAction?.Invoke(); } catch { }
                clearAction = null;
                group.Rollback(patchId, "VFXPlus", ex.Message, Mod);
                return 0;
            }
        }

        internal static bool ShouldAllowVfxPlusSpawn(Vector2 pos)
        {
            if (Main.dedServ || Main.gameMenu || !OptimizerCache.ConfigLoaded ||
                !OptimizerCache.OptimizeCalamityParticles ||
                OptimizerCache.ShouldBypassParticlesForCalmPC ||
                OptimizerCache.IsMaximumParticles)
            {
                return true;
            }

            if (OptimizerCache.CullOffscreenCalamityParticles && (pos.X != 0f || pos.Y != 0f))
            {
                if (pos.X < OptimizerCache.DustMinX - 80f ||
                    pos.X > OptimizerCache.DustMaxX + 80f ||
                    pos.Y < OptimizerCache.DustMinY - 80f ||
                    pos.Y > OptimizerCache.DustMaxY + 80f)
                {
                    return false;
                }
            }

            if (_vfxGetParticleCount != null)
            {
                int cap = OptimizerCache.GetEffectiveCalamityParticleCap();
                if (cap <= 0 || _vfxGetParticleCount() >= cap)
                    return false;
            }

            return true;
        }

        // =====================================================================
        // 2. CatalystMod (Astrageldon)
        // =====================================================================
        private void SetupCatalystMod(Assembly catAsm)
        {
            try
            {
                _catalystConfigType = catAsm.GetType("CatalystMod.Common.Configuration.CatalystClientConfig");
                if (_catalystConfigType != null)
                {
                    const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    _catalystTextSparklesMember = (MemberInfo)_catalystConfigType.GetField("TextSparkles", iFlags)
                        ?? _catalystConfigType.GetProperty("TextSparkles", iFlags);
                    TryBindCatalystConfig();
                    Mod.Logger.Info($"ExtraModOpt (CatalystMod): TextSparkles config sync ready (bound={_catalystConfigInstance != null}).");
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"ExtraModOpt (CatalystMod) config sync skipped: {ex.Message}");
                _catalystConfigType = null;
            }
        }

        private static bool TryBindCatalystConfig()
        {
            if (_catalystConfigInstance != null)
                return true;
            if (_catalystConfigType == null || _catalystTextSparklesMember == null)
                return false;

            _catalystConfigInstance = ResolveModConfigInstance(_catalystConfigType);
            if (_catalystConfigInstance == null || (_catalystConfigInstance is ModConfig catMc && catMc.Mode != ConfigScope.ClientSide))
            {
                _catalystConfigInstance = null;
                _catalystConfigType = null;
                return false;
            }

            if (TryGetBool(_catalystTextSparklesMember, _catalystConfigInstance, out bool ts))
            {
                _origCatalystTextSparkles = ts;
                _hasOrigCatalystTextSparkles = true;
            }
            return true;
        }

        // =====================================================================
        // Per-Tick Maintenance & Config Sync
        // =====================================================================
        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            uint tick = Main.GameUpdateCount;
            bool bossChanged = _lastBossState != OptimizerCache.AnyBossAlive;
            _lastBossState = OptimizerCache.AnyBossAlive;

            if (!OptimizerCache.ExternalConfigUiOpen && (bossChanged || tick % 30 == 23))
                SyncCatalystConfig();

            if (OptimizerCache.ShouldBypassParticlesForCalmPC || OptimizerCache.IsMaximumParticles)
                return;

            // VFXPlus safe-kill trim
            if (_vfxSafeKiller != null && OptimizerCache.OptimizeCalamityParticles)
            {
                uint period = (OptimizerCache.AdaptiveStressActive || OptimizerCache.EffectiveIsUltraLow) ? 2u : (OptimizerCache.AnyBossAlive ? 4u : 12u);
                if (tick % period == 1 && (_vfxIsUpdating == null || !_vfxIsUpdating()))
                {
                    _vfxSafeKiller.TrimWithKill(
                        OptimizerCache.GetEffectiveCalamityParticleCap(),
                        OptimizerCache.CullOffscreenCalamityParticles,
                        OptimizerCache.DustMinX - 80f,
                        OptimizerCache.DustMaxX + 80f,
                        OptimizerCache.DustMinY - 80f,
                        OptimizerCache.DustMaxY + 80f);
                }
            }
        }

        private static void SyncCatalystConfig()
        {
            if (_catalystConfigType == null || _catalystTextSparklesMember == null)
                return;

            if (!TryBindCatalystConfig())
                return;

            bool wantDisableSparkles = OptimizerCache.DisableCalamityExtraVisuals &&
                !OptimizerCache.IsCalmFlagshipOrPC &&
                !OptimizerCache.PreserveVanillaVisuals;

            if (!_hasAppliedCatalystSparkles || wantDisableSparkles != _lastCatalystSparklesDisabled)
            {
                try
                {
                    if (wantDisableSparkles)
                        SetBool(_catalystTextSparklesMember, _catalystConfigInstance, false);
                    else if (_hasOrigCatalystTextSparkles)
                        SetBool(_catalystTextSparklesMember, _catalystConfigInstance, _origCatalystTextSparkles);

                    _lastCatalystSparklesDisabled = wantDisableSparkles;
                    _hasAppliedCatalystSparkles = true;
                }
                catch { _catalystTextSparklesMember = null; }
            }
        }

        private static void RestoreExternalConfigs()
        {
            if (_hasAppliedCatalystSparkles && _lastCatalystSparklesDisabled && _catalystConfigInstance != null && _hasOrigCatalystTextSparkles && _catalystTextSparklesMember != null)
            {
                try { SetBool(_catalystTextSparklesMember, _catalystConfigInstance, _origCatalystTextSparkles); } catch { }
            }

            _hasAppliedCatalystSparkles = false;
            _lastCatalystSparklesDisabled = false;
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null)
                return;

            try
            {
                if (_catalystConfigType != null && saved.GetType() == _catalystConfigType)
                {
                    if (TryGetBool(_catalystTextSparklesMember, saved, out bool ts))
                    {
                        _origCatalystTextSparkles = ts;
                        _hasOrigCatalystTextSparkles = true;
                    }
                }
            }
            catch { }
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreExternalConfigs();
            _lastBossState = false;
        }

        public override void Unload()
        {
            for (int i = _ownedHooks.Count - 1; i >= 0; i--)
            {
                try { _ownedHooks[i]?.Dispose(); } catch { }
            }
            _ownedHooks.Clear();

            RestoreExternalConfigs();
            try { _clearVfxPlusBridge?.Invoke(); } catch { }
            try { _clearVfxPixelBridge?.Invoke(); } catch { }
            try { _clearVfxAddPixelBridge?.Invoke(); } catch { }

            _clearVfxPlusBridge = null;
            _clearVfxPixelBridge = null;
            _clearVfxAddPixelBridge = null;
            _vfxGetParticleCount = null;
            _vfxIsUpdating = null;
            _vfxSafeKiller = null;
            _catalystConfigType = null;
            _catalystConfigInstance = null;
            _catalystTextSparklesMember = null;
            _hasOrigCatalystTextSparkles = false;
            _lastBossState = false;
        }

        // =====================================================================
        // Reflection Helpers
        // =====================================================================
        private static object ResolveModConfigInstance(Type cfgType)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                object inst = cfgType.GetProperty("Instance", sFlags)?.GetValue(null)
                    ?? cfgType.GetField("Instance", sFlags)?.GetValue(null);
                if (inst != null)
                    return inst;

                MethodInfo getInst = typeof(ModContent).GetMethod("GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                return getInst?.MakeGenericMethod(cfgType).Invoke(null, null);
            }
            catch
            {
                return null;
            }
        }

        private static Func<int> CompileNullSafeListCountGetter(FieldInfo listField)
        {
            PropertyInfo countProp = listField.FieldType.GetProperty("Count");
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;

            MemberExpression fieldExpr = Expression.Field(null, listField);
            ConditionalExpression body = Expression.Condition(
                Expression.NotEqual(fieldExpr, Expression.Constant(null, listField.FieldType)),
                Expression.Property(fieldExpr, countProp),
                Expression.Constant(0));
            return Expression.Lambda<Func<int>>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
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

    internal static class VfxPlusParticleBridge<TParticle> where TParticle : class
    {
        private static Func<int> _getCount;
        private static Func<int> _getToSpawnCount;
        private static Func<int> _getToKillCount;
        private static Func<TParticle, Vector2> _getPos;

        public static bool Initialize(FieldInfo particlesField, FieldInfo toSpawnField, FieldInfo toKillField)
        {
            try
            {
                _getCount = CompileCount(particlesField);
                _getToSpawnCount = toSpawnField != null ? CompileCount(toSpawnField) : null;
                _getToKillCount = toKillField != null ? CompileCount(toKillField) : null;
                _getPos = ParticlePoolFactory.CompileTypedPositionGetter<TParticle>();
                return _getCount != null;
            }
            catch
            {
                Clear();
                return false;
            }
        }

        private static Func<int> CompileCount(FieldInfo field)
        {
            PropertyInfo countProp = field.FieldType.GetProperty("Count");
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;

            MemberExpression fExpr = Expression.Field(null, field);
            ConditionalExpression body = Expression.Condition(
                Expression.NotEqual(fExpr, Expression.Constant(null, field.FieldType)),
                Expression.Property(fExpr, countProp),
                Expression.Constant(0));
            return Expression.Lambda<Func<int>>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        public static void Clear()
        {
            _getCount = null;
            _getToSpawnCount = null;
            _getToKillCount = null;
            _getPos = null;
        }

        public static void OnSpawnParticle(Action<TParticle> orig, TParticle particle)
        {
            if (particle == null)
            {
                orig(particle);
                return;
            }

            Vector2 pos = _getPos != null ? _getPos(particle) : Vector2.Zero;
            if (!ExtraModOptimizersSystem.ShouldAllowVfxPlusSpawn(pos))
                return;

            orig(particle);
        }

        public static void OnUpdateParticles(Action orig)
        {
            if (OptimizerCache.ConfigLoaded &&
                _getCount != null && _getToSpawnCount != null && _getToKillCount != null &&
                _getCount() == 0 && _getToSpawnCount() == 0 && _getToKillCount() == 0)
            {
                return;
            }

            orig();
        }

        public static void OnDrawAllParticles(Action<SpriteBatch> orig, SpriteBatch sb)
        {
            if (OptimizerCache.ConfigLoaded && _getCount != null && _getCount() == 0)
                return;

            orig(sb);
        }
    }

    internal interface IVfxPlusSafeKiller
    {
        int TrimWithKill(int maxCount, bool cullOffscreen, float minX, float maxX, float minY, float maxY);
    }

    internal sealed class SafeVfxPlusParticleKiller<TParticle> : IVfxPlusSafeKiller where TParticle : class
    {
        private readonly Func<List<TParticle>> _getList;
        private readonly Func<TParticle, Vector2> _getPos;
        private readonly Action<TParticle> _killAction;
        private readonly List<TParticle> _killCandidates = new(64);
        private bool _faulted;

        public SafeVfxPlusParticleKiller(FieldInfo listField)
        {
            try
            {
                _getList = Expression.Lambda<Func<List<TParticle>>>(Expression.Field(null, listField)).Compile(OptimizerCache.PreferInterpretedExpressions);
                _getPos = ParticlePoolFactory.CompileTypedPositionGetter<TParticle>();

                MethodInfo killMethod = typeof(TParticle).GetMethod("Kill", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (killMethod == null)
                {
                    _faulted = true;
                    return;
                }

                ParameterExpression pParam = Expression.Parameter(typeof(TParticle), "p");
                _killAction = Expression.Lambda<Action<TParticle>>(Expression.Call(pParam, killMethod), pParam).Compile(OptimizerCache.PreferInterpretedExpressions);
            }
            catch
            {
                _faulted = true;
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

                int killed = 0;
                int liveCount = 0;
                bool doCull = cullOffscreen && _getPos != null;

                _killCandidates.Clear();
                try
                {
                    // Backward pass safely handles both immediate-remove and deferred-toKill Kill() implementations
                    // while collecting only surviving on-screen particles (in newest-to-oldest order) to prevent double-kills.
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (i >= list.Count)
                            continue;
                        TParticle p = list[i];
                        if (p == null || (p is Entity e && !e.active))
                            continue;

                        if (doCull)
                        {
                            Vector2 pos = _getPos(p);
                            if ((pos.X != 0f || pos.Y != 0f) &&
                                (pos.X < minX || pos.X > maxX || pos.Y < minY || pos.Y > maxY))
                            {
                                _killAction(p);
                                killed++;
                                continue;
                            }
                        }

                        liveCount++;
                        if (mayExceedCap)
                            _killCandidates.Add(p);
                    }

                    int needKill = liveCount - maxCount;
                    if (needKill > 0)
                    {
                        // Walk _killCandidates backward to evict the oldest surviving on-screen particles first
                        for (int k = _killCandidates.Count - 1; k >= 0 && needKill > 0; k--)
                        {
                            _killAction(_killCandidates[k]);
                            killed++;
                            needKill--;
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
                PatchHealthRegistry.RecordRuntimeTrip("VFXPlus.ParticleTrim", "VFXPlus", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return 0;
            }
        }
    }

    internal static class VfxPlusPixelationBridge<TSystem, TTarget>
        where TSystem : class
        where TTarget : class
    {
        private static readonly On_Main.orig_DrawCachedProjs NoOpDrawCachedProjs = NoOpCachedProjs;
        private static readonly On_Main.orig_DrawDust NoOpDrawDust = NoOpDust;

        private static Func<TSystem, List<TTarget>> _getTargets;
        private static Func<TTarget, int> _getRenderTimer;
        private static string _patchId;
        private static bool _faulted;

        private static void NoOpCachedProjs(Main self, List<int> projCache, bool startSpriteBatch) { }
        private static void NoOpDust(Main self) { }

        public static bool Initialize(FieldInfo targetsField, FieldInfo renderTimerField, string patchId)
        {
            if (targetsField == null || targetsField.FieldType != typeof(List<TTarget>) ||
                renderTimerField == null || renderTimerField.FieldType != typeof(int))
            {
                return false;
            }

            try
            {
                ParameterExpression s = Expression.Parameter(typeof(TSystem), "s");
                ParameterExpression t = Expression.Parameter(typeof(TTarget), "t");

                _getTargets = Expression.Lambda<Func<TSystem, List<TTarget>>>(
                    Expression.Field(s, targetsField), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getRenderTimer = Expression.Lambda<Func<TTarget, int>>(
                    Expression.Field(t, renderTimerField), t)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _patchId = patchId;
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
            _getTargets = null;
            _getRenderTimer = null;
            _patchId = null;
            _faulted = false;
        }

        private static bool HasAnyActiveTarget(TSystem self)
        {
            List<TTarget> list = _getTargets(self);
            if (list == null)
                return false;

            int count = list.Count;
            for (int i = 0; i < count; i++)
            {
                TTarget t = list[i];
                if (t != null && _getRenderTimer(t) > 0)
                    return true;
            }

            return false;
        }

        public static void OnDrawTargets(
            Action<TSystem, On_Main.orig_DrawCachedProjs, Main, List<int>, bool> orig,
            TSystem self,
            On_Main.orig_DrawCachedProjs origDraw,
            Main main,
            List<int> projCache,
            bool startSpriteBatch)
        {
            if (_faulted ||
                !OptimizerCache.ConfigLoaded ||
                !OptimizerCache.SkipEmptyCalamityRenderTargets ||
                Main.gameMenu ||
                self == null ||
                _getTargets == null ||
                _getRenderTimer == null)
            {
                orig(self, origDraw, main, projCache, startSpriteBatch);
                return;
            }

            origDraw(main, projCache, startSpriteBatch);

            bool hasAny = true;
            try
            {
                hasAny = HasAnyActiveTarget(self);
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip(_patchId ?? "VFXPlus.PixelationIdle", "VFXPlus", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
            }

            if (hasAny)
                orig(self, NoOpDrawCachedProjs, main, projCache, startSpriteBatch);
        }

        public static void OnDrawDustTargets(
            Action<TSystem, On_Main.orig_DrawDust, Main> orig,
            TSystem self,
            On_Main.orig_DrawDust origDraw,
            Main main)
        {
            if (_faulted ||
                !OptimizerCache.ConfigLoaded ||
                !OptimizerCache.SkipEmptyCalamityRenderTargets ||
                Main.gameMenu ||
                self == null ||
                _getTargets == null ||
                _getRenderTimer == null)
            {
                orig(self, origDraw, main);
                return;
            }

            origDraw(main);

            bool hasAny = true;
            try
            {
                hasAny = HasAnyActiveTarget(self);
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip(_patchId ?? "VFXPlus.PixelationIdle", "VFXPlus", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
            }

            if (hasAny)
                orig(self, NoOpDrawDust, main);
        }
    }
}
