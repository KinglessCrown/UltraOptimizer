using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.Graphics.Shaders;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Visually lossless Luminance v1.0.14+ idle &amp; everyday-gameplay optimizer (weak-referenced,
    /// zero hard dependency, active across all profiles including calm Flagship/PC exploration):
    /// 1) PrimitivePixelationSystem empty-layer skip: eliminates 4 RT swaps, 4 clears, 4 full-screen
    ///    SpriteBatch blits, and 4 List allocations per frame when no pixelated primitives are active
    ///    (auto-yields to PerformanceFixes PixelationLayers when PerformanceFixes is loaded).
    /// 2) ParticleManager idle PostUpdateDusts &amp; DrawParticles skip: skips FastParallel.For dispatch,
    ///    empty BlendState SpriteBatches, and the unconditional Immediate metaball SpriteBatch flush when idle.
    /// 3) ScreenShakeSystem.ModifyScreenPosition idle skip: eliminates the per-frame ShakeInfo.None =&gt; new()
    ///    heap allocation bug and LINQ shakes.Sum() call every frame.
    /// 4) InternalBalancingManager empty-rule fast path: skips per-hit NPCHitContext + Dictionary allocation
    ///    on every normal enemy hit when no balancing rules apply.
    /// 5) DyeShaderMappings O(1) dye lookup, LoopedSoundManager idle skip, ShaderManager.PostUpdateEverything idle skip,
    ///    MetaballManager.PrepareMetaballTargets zero-alloc idle skip, and BlockerSystem.UpdateUI idle skip.
    /// 6) PrimitiveRenderer.AssignPointsRectangleTrail O(N) zero-alloc rewrite (eliminates O(N^2) Where/ElementAt
    ///    allocations on non-smoothed trails and per-draw List allocations on smoothed trails; always active).
    /// </summary>
    public class LuminanceIdleOptimizerSystem : ModSystem
    {
        private delegate void OrigApplyFromProjDelegate(NPC npc, ref NPC.HitModifiers modifiers, Projectile proj);
        private delegate void HookApplyFromProjDelegate(OrigApplyFromProjDelegate orig, NPC npc, ref NPC.HitModifiers modifiers, Projectile proj);

        private delegate void OrigDyePassDelegate(On_ArmorShaderData.orig_Apply orig, ArmorShaderData self, Entity entity, DrawData? drawData);
        private delegate void HookDyePassDelegate(OrigDyePassDelegate origHook, On_ArmorShaderData.orig_Apply origApply, ArmorShaderData self, Entity entity, DrawData? drawData);

        private static Action _clearPixelationBridge;
        private static Action _resetPixelationWorldState;
        private static Action _clearParticleDrawBridge;
        private static Action _clearLoopedSoundBridge;
        private static Action _clearMetaballPrepareBridge;
        private static Action _clearPrimitiveTrailBridge;
        private static Action _resetPrimitiveTrailWorldState;

        // BlockerSystem.UpdateUI idle skip
        private static Func<int> _getBlockerCount;
        private static Func<bool> _getAnythingWasBlocked;

        // ParticleManager.PostUpdateDusts fast count
        private static Func<int> _getActiveParticleCount;

        // ScreenShakeSystem fast accessors
        private static Func<int> _getShakesCount;
        private static Action _clearShakesList;
        private static Func<float> _getUniversalRumbleStrength;
        private static Action _zeroUniversalRumbleStrength;

        // InternalBalancingManager compiled zero-reflection accessors
        private static Func<object> _getHitChanges;
        private static Func<ICollection[]> _getHitRulesTable;
        private static Func<object> _getItemChanges;
        private static Func<object> _getHpChanges;

        // DyeShaderMappings O(1) fast cache
        private static Func<Dictionary<string, int>> _getShaderToDyeDict;
        private static readonly HashSet<ArmorShaderData> _luminanceDyeShaders = new();
        private static int _cachedDyeDictCount = -1;

        // ShaderManager.PostUpdateEverything idle check
        private static ILuminanceIdleFilterChecker _idleFilterChecker;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("Luminance");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            if (!ModLoader.TryGetMod("Luminance", out Mod luminance) || luminance.Code == null)
                return;

            OptimizerCache.DetectLoadedMods();
            Assembly lumAsm = luminance.Code;

            if (OptimizerCache.ShouldYieldMobilePerfLuminance)
            {
                OptimizerCache.RecordMobilePerfAbort("LuminanceIdle+PrimTrail");
                Mod.Logger.Info("LuminanceIdleOpt: aborted overlapping Luminance idle & AssignPointsRectangleTrail hooks (MobilePerfLuminance active).");
                return;
            }

            bool primTrailOk = SetupPrimitiveTrailFastPath(lumAsm);

            bool yieldPixMps = OptimizerCache.ShouldYieldMobilePerfLuminancePixelation;
            if (yieldPixMps)
                OptimizerCache.RecordMobilePerfAbort("LuminancePixelation");

            bool pixOk = !OptimizerCache.ShouldYieldToPF && !yieldPixMps && SetupPrimitivePixelationGuard(lumAsm);
            bool pmUpdOk = SetupParticleManagerUpdateGuard(lumAsm);
            bool pmDrawOk = SetupParticleManagerDrawGuard(lumAsm);
            bool mbPrepOk = SetupMetaballPrepareGuard(lumAsm);
            bool shakeOk = SetupScreenShakeGuard(lumAsm);
            bool balOk = SetupBalancingFastPath(lumAsm, skipApplyFromProjectile: false);
            bool dyeOk = SetupDyeShaderFastPath(lumAsm);
            bool loopOk = SetupLoopedSoundGuard(lumAsm);
            bool shdrUpdOk = SetupShaderManagerUpdateGuard(lumAsm);
            bool blockerOk = SetupBlockerSystemGuard(lumAsm);

            string pixLabel = OptimizerCache.ShouldYieldToPF
                ? "yielded-to-PF"
                : (yieldPixMps ? "yielded-to-MPS" : pixOk.ToString());
            Mod.Logger.Info(
                $"LuminanceIdleOpt: active (primTrail={primTrailOk}, pixelation={pixLabel}, pmUpdate={pmUpdOk}, pmDraw={pmDrawOk}, mbPrep={mbPrepOk}, shakeFix={shakeOk}, balancing={balOk}, dye={dyeOk}, loopedSound={loopOk}, filterUpdate={shdrUpdOk}, blocker={blockerOk}).");
        }

        public override void OnWorldUnload()
        {
            try { _resetPixelationWorldState?.Invoke(); } catch { }
            try { _resetPrimitiveTrailWorldState?.Invoke(); } catch { }
            _luminanceDyeShaders.Clear();
            _cachedDyeDictCount = -1;
        }

        public override void Unload()
        {
            try { _clearPixelationBridge?.Invoke(); } catch { }
            try { _clearParticleDrawBridge?.Invoke(); } catch { }
            try { _clearLoopedSoundBridge?.Invoke(); } catch { }
            try { _clearMetaballPrepareBridge?.Invoke(); } catch { }
            try { _clearPrimitiveTrailBridge?.Invoke(); } catch { }

            _clearPixelationBridge = null;
            _resetPixelationWorldState = null;
            _clearParticleDrawBridge = null;
            _clearLoopedSoundBridge = null;
            _clearMetaballPrepareBridge = null;
            _clearPrimitiveTrailBridge = null;
            _resetPrimitiveTrailWorldState = null;
            _getBlockerCount = null;
            _getAnythingWasBlocked = null;
            _getActiveParticleCount = null;
            _getShakesCount = null;
            _clearShakesList = null;
            _getUniversalRumbleStrength = null;
            _zeroUniversalRumbleStrength = null;
            _getHitChanges = null;
            _getHitRulesTable = null;
            _getItemChanges = null;
            _getHpChanges = null;
            _getShaderToDyeDict = null;
            _luminanceDyeShaders.Clear();
            _cachedDyeDictCount = -1;
            _idleFilterChecker = null;
        }

        // =====================================================================
        // 1. PrimitivePixelationSystem Empty-Layer Skip
        // =====================================================================
        private bool SetupPrimitivePixelationGuard(Assembly lumAsm)
        {
            try
            {
                Type sysType = lumAsm.GetType("Luminance.Core.Graphics.PrimitivePixelationSystem");
                Type ifaceType = lumAsm.GetType("Luminance.Core.Graphics.IPixelatedPrimitiveRenderer");
                Type layerType = lumAsm.GetType("Luminance.Core.Graphics.PixelationPrimitiveLayer");
                Type targetType = lumAsm.GetType("Luminance.Core.Graphics.ManagedRenderTarget");

                if (sysType == null || ifaceType == null || layerType == null || targetType == null || !layerType.IsEnum)
                    return false;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                MethodInfo drawToTargets = sysType.GetMethod("DrawToTargets", iFlags, null, new[] { typeof(On_Main.orig_CheckMonoliths) }, null);
                MethodInfo drawTargetScaled = sysType.GetMethod("DrawTargetScaled", sFlags, null, new[] { targetType }, null);
                if (drawToTargets == null || drawTargetScaled == null)
                    return false;

                Type bridgeType = typeof(LuminancePixelationBridge<,,,>).MakeGenericType(sysType, ifaceType, layerType, targetType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo resetWorldMethod = bridgeType.GetMethod("ResetWorldState", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawTargets = bridgeType.GetMethod("OnDrawToTargets", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawScaled = bridgeType.GetMethod("OnDrawTargetScaled", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || onDrawTargets == null || onDrawScaled == null)
                    return false;

                bool initialized = (bool)initMethod.Invoke(null, new object[] { sysType, ifaceType, layerType, targetType });
                if (!initialized)
                    return false;

                Type origDrawTargetsType = typeof(Action<,>).MakeGenericType(sysType, typeof(On_Main.orig_CheckMonoliths));
                Type hookDrawTargetsType = typeof(Action<,,>).MakeGenericType(origDrawTargetsType, sysType, typeof(On_Main.orig_CheckMonoliths));
                Delegate hookDrawTargetsDel = Delegate.CreateDelegate(hookDrawTargetsType, onDrawTargets);

                Type origDrawScaledType = typeof(Action<>).MakeGenericType(targetType);
                Type hookDrawScaledType = typeof(Action<,>).MakeGenericType(origDrawScaledType, targetType);
                Delegate hookDrawScaledDel = Delegate.CreateDelegate(hookDrawScaledType, onDrawScaled);

                MonoModHooks.Add(drawToTargets, hookDrawTargetsDel);
                MonoModHooks.Add(drawTargetScaled, hookDrawScaledDel);

                if (clearMethod != null)
                    _clearPixelationBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);
                if (resetWorldMethod != null)
                    _resetPixelationWorldState = (Action)Delegate.CreateDelegate(typeof(Action), resetWorldMethod);

                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceIdleOpt PrimitivePixelationSystem guard skipped: {ex.Message}");
                return false;
            }
        }

        // =====================================================================
        // 2. ParticleManager Idle PostUpdateDusts & DrawParticles Skip
        // =====================================================================
        private bool SetupParticleManagerUpdateGuard(Assembly lumAsm)
        {
            try
            {
                Type pmType = lumAsm.GetType("Luminance.Core.Graphics.ParticleManager");
                if (pmType == null)
                    return false;

                FieldInfo activeField = pmType.GetField("ActiveParticles", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo postUpdate = pmType.GetMethod("PostUpdateDusts", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (activeField == null || postUpdate == null)
                    return false;

                _getActiveParticleCount = CompileNullSafeCollectionCountGetter(activeField);
                if (_getActiveParticleCount == null)
                    return false;

                MonoModHooks.Add(postUpdate, (Action<Action<object>, object>)OnParticleManagerPostUpdateDusts);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceIdleOpt ParticleManager.PostUpdateDusts guard skipped: {ex.Message}");
                return false;
            }
        }

        private static void OnParticleManagerPostUpdateDusts(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.OptimizeLuminanceIdleOverhead &&
                _getActiveParticleCount != null &&
                _getActiveParticleCount() == 0)
            {
                return;
            }

            orig(self);
        }

        private bool SetupParticleManagerDrawGuard(Assembly lumAsm)
        {
            try
            {
                Type pmType = lumAsm.GetType("Luminance.Core.Graphics.ParticleManager");
                Type particleType = lumAsm.GetType("Luminance.Core.Graphics.Particle");
                Type mbManagerType = lumAsm.GetType("Luminance.Core.Graphics.MetaballManager");
                Type mbType = lumAsm.GetType("Luminance.Core.Graphics.MetaballType");
                if (pmType == null || particleType == null || mbManagerType == null || mbType == null)
                    return false;

                MethodInfo drawMethod = pmType.GetMethod(
                    "DrawParticles",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(On_Main.orig_DrawDust), typeof(Main) },
                    null);
                if (drawMethod == null)
                    return false;

                Type bridgeType = typeof(LuminanceParticleDrawBridge<,,>).MakeGenericType(pmType, particleType, mbType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawMethod = bridgeType.GetMethod("OnDrawParticles", BindingFlags.Static | BindingFlags.Public);
                if (initMethod == null || onDrawMethod == null)
                    return false;

                Type manualIfaceType = lumAsm.GetType("Luminance.Core.Graphics.IManualParticleRenderer");
                bool initialized = (bool)initMethod.Invoke(null, new object[] { pmType, mbManagerType, mbType, manualIfaceType });
                if (!initialized)
                    return false;

                Type origType = typeof(Action<,,>).MakeGenericType(pmType, typeof(On_Main.orig_DrawDust), typeof(Main));
                Type hookType = typeof(Action<,,,>).MakeGenericType(origType, pmType, typeof(On_Main.orig_DrawDust), typeof(Main));
                Delegate hookDel = Delegate.CreateDelegate(hookType, onDrawMethod);

                MonoModHooks.Add(drawMethod, hookDel);
                if (clearMethod != null)
                    _clearParticleDrawBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceIdleOpt ParticleManager.DrawParticles guard skipped: {ex.Message}");
                return false;
            }
        }

        // =====================================================================
        // 3. ScreenShakeSystem Per-Frame Allocation Bug Fix
        // =====================================================================
        private bool SetupScreenShakeGuard(Assembly lumAsm)
        {
            try
            {
                Type ssType = lumAsm.GetType("Luminance.Core.Graphics.ScreenShakeSystem");
                if (ssType == null)
                    return false;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                FieldInfo shakesField = ssType.GetField("shakes", sFlags);
                FieldInfo rumbleField = ssType.GetField("universalRumble", sFlags);
                MethodInfo modifyMethod = ssType.GetMethod("ModifyScreenPosition", iFlags, null, Type.EmptyTypes, null);

                if (shakesField == null || rumbleField == null || modifyMethod == null)
                    return false;

                Type shakeInfoType = rumbleField.FieldType;
                FieldInfo strengthField = shakeInfoType.GetField("ShakeStrength", iFlags);
                if (strengthField == null || strengthField.FieldType != typeof(float))
                    return false;

                _getShakesCount = CompileNullSafeCollectionCountGetter(shakesField);
                MethodInfo clearMethod = shakesField.FieldType.GetMethod("Clear", Type.EmptyTypes);
                if (_getShakesCount == null || clearMethod == null)
                    return false;

                // Compile Clear() delegate for shakes list
                MemberExpression shakesExpr = Expression.Field(null, shakesField);
                _clearShakesList = Expression.Lambda<Action>(
                    Expression.IfThen(
                        Expression.NotEqual(shakesExpr, Expression.Constant(null, shakesField.FieldType)),
                        Expression.Call(shakesExpr, clearMethod))).Compile(OptimizerCache.PreferInterpretedExpressions);

                // Compile null-safe universalRumble.ShakeStrength getter & zeroer
                MemberExpression rumbleExpr = Expression.Field(null, rumbleField);
                _getUniversalRumbleStrength = Expression.Lambda<Func<float>>(
                    Expression.Condition(
                        Expression.NotEqual(rumbleExpr, Expression.Constant(null, shakeInfoType)),
                        Expression.Field(rumbleExpr, strengthField),
                        Expression.Constant(0f))).Compile(OptimizerCache.PreferInterpretedExpressions);

                _zeroUniversalRumbleStrength = Expression.Lambda<Action>(
                    Expression.IfThen(
                        Expression.NotEqual(rumbleExpr, Expression.Constant(null, shakeInfoType)),
                        Expression.Assign(Expression.Field(rumbleExpr, strengthField), Expression.Constant(0f)))).Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(modifyMethod, (Action<Action<object>, object>)OnScreenShakeModify);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceIdleOpt ScreenShakeSystem guard skipped: {ex.Message}");
                return false;
            }
        }

        private static void OnScreenShakeModify(Action<object> orig, object self)
        {
            if (!OptimizerCache.ConfigLoaded || !OptimizerCache.OptimizeLuminanceIdleOverhead)
            {
                orig(self);
                return;
            }

            if (OptimizerCache.DisableLuminanceScreenshake && !OptimizerCache.PreserveVanillaVisuals)
            {
                if (_getShakesCount != null && _getShakesCount() > 0)
                    _clearShakesList?.Invoke();
                if (_getUniversalRumbleStrength != null && _getUniversalRumbleStrength() > 0f)
                    _zeroUniversalRumbleStrength?.Invoke();
                return;
            }

            if (_getShakesCount != null && _getShakesCount() == 0 &&
                _getUniversalRumbleStrength != null && _getUniversalRumbleStrength() <= 0f)
            {
                return;
            }

            orig(self);
        }

        // =====================================================================
        // 4. InternalBalancingManager Empty-Rule Fast Paths
        // =====================================================================
        private bool SetupBalancingFastPath(Assembly lumAsm, bool skipApplyFromProjectile = false)
        {
            try
            {
                Type balType = lumAsm.GetType("Luminance.Core.Balancing.InternalBalancingManager");
                if (balType == null)
                    return false;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                FieldInfo hitChangesField = balType.GetField("npcHitBalancingChanges", sFlags);
                FieldInfo hitRulesTableField = balType.GetField("npcHitRulesTable", sFlags);
                FieldInfo itemChangesField = balType.GetField("itemBalancingChanges", sFlags);
                FieldInfo hpChangesField = balType.GetField("npcHPBalancingChanges", sFlags);

                _getHitChanges = CompileStaticObjectGetter(hitChangesField);
                _getItemChanges = CompileStaticObjectGetter(itemChangesField);
                _getHpChanges = CompileStaticObjectGetter(hpChangesField);

                if (hitRulesTableField != null &&
                    hitRulesTableField.FieldType.IsArray &&
                    typeof(ICollection).IsAssignableFrom(hitRulesTableField.FieldType.GetElementType()))
                {
                    _getHitRulesTable = Expression.Lambda<Func<ICollection[]>>(
                        Expression.Convert(Expression.Field(null, hitRulesTableField), typeof(ICollection[]))).Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                int hooked = 0;

                MethodInfo applyProj = balType.GetMethod(
                    "ApplyFromProjectile",
                    sFlags,
                    null,
                    new[] { typeof(NPC), typeof(NPC.HitModifiers).MakeByRefType(), typeof(Projectile) },
                    null);
                if (!skipApplyFromProjectile && applyProj != null && (_getHitChanges != null || _getHitRulesTable != null))
                {
                    MonoModHooks.Add(applyProj, (HookApplyFromProjDelegate)OnApplyFromProjectile);
                    hooked++;
                }

                MethodInfo balItem = balType.GetMethod("BalanceItem", sFlags, null, new[] { typeof(Item) }, null);
                if (balItem != null && _getItemChanges != null)
                {
                    MonoModHooks.Add(balItem, (Action<Action<Item>, Item>)OnBalanceItem);
                    hooked++;
                }

                MethodInfo balHp = balType.GetMethod("GetBalancedHP", sFlags, null, new[] { typeof(NPC) }, null);
                if (balHp != null && _getHpChanges != null && balHp.ReturnType == typeof(int))
                {
                    MonoModHooks.Add(balHp, (Func<Func<NPC, int>, NPC, int>)OnGetBalancedHP);
                    hooked++;
                }

                return hooked > 0;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceIdleOpt InternalBalancingManager guard skipped: {ex.Message}");
                return false;
            }
        }

        private static Func<object> CompileStaticObjectGetter(FieldInfo field)
        {
            if (field == null)
                return null;

            return Expression.Lambda<Func<object>>(
                Expression.Convert(Expression.Field(null, field), typeof(object))).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static bool IsEmptyEnumerable(Func<object> getter)
        {
            if (getter == null)
                return false;

            object val = getter();
            if (val == null)
                return true;

            return val is ICollection col && col.Count == 0;
        }

        private static void OnApplyFromProjectile(OrigApplyFromProjDelegate orig, NPC npc, ref NPC.HitModifiers modifiers, Projectile proj)
        {
            if (OptimizerCache.ConfigLoaded && OptimizerCache.OptimizeLuminanceIdleOverhead)
            {
                if (IsEmptyEnumerable(_getHitChanges))
                    return;

                if (_getHitRulesTable != null && npc != null)
                {
                    ICollection[] table = _getHitRulesTable();
                    int t = npc.type;
                    if (table != null && (uint)t < (uint)table.Length)
                    {
                        ICollection rules = table[t];
                        if (rules != null && rules.Count == 0)
                            return;
                    }
                }
            }

            orig(npc, ref modifiers, proj);
        }

        private static void OnBalanceItem(Action<Item> orig, Item item)
        {
            if (OptimizerCache.ConfigLoaded && OptimizerCache.OptimizeLuminanceIdleOverhead && IsEmptyEnumerable(_getItemChanges))
                return;

            orig(item);
        }

        private static int OnGetBalancedHP(Func<NPC, int> orig, NPC npc)
        {
            if (OptimizerCache.ConfigLoaded && OptimizerCache.OptimizeLuminanceIdleOverhead && npc != null && IsEmptyEnumerable(_getHpChanges))
                return npc.lifeMax;

            return orig(npc);
        }

        // =====================================================================
        // 5. DyeShaderMappings O(1) Cache, LoopedSoundManager & ShaderManager Update Idle Guards
        // =====================================================================
        private bool SetupDyeShaderFastPath(Assembly lumAsm)
        {
            try
            {
                Type dyeType = lumAsm.GetType("Luminance.Core.Graphics.DyeShaderMappings");
                if (dyeType == null)
                    return false;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo dictField = dyeType.GetField("ShaderToDyeID", sFlags);
                MethodInfo passMethod = dyeType.GetMethod(
                    "PassParametersToShader",
                    sFlags,
                    null,
                    new[] { typeof(On_ArmorShaderData.orig_Apply), typeof(ArmorShaderData), typeof(Entity), typeof(DrawData?) },
                    null);

                if (dictField == null || dictField.FieldType != typeof(Dictionary<string, int>) || passMethod == null)
                    return false;

                _getShaderToDyeDict = Expression.Lambda<Func<Dictionary<string, int>>>(Expression.Field(null, dictField)).Compile(OptimizerCache.PreferInterpretedExpressions);
                _luminanceDyeShaders.Clear();
                _cachedDyeDictCount = -1;

                MonoModHooks.Add(passMethod, (HookDyePassDelegate)OnDyePassParameters);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceIdleOpt DyeShaderMappings guard skipped: {ex.Message}");
                return false;
            }
        }

        private static void OnDyePassParameters(
            OrigDyePassDelegate origHook,
            On_ArmorShaderData.orig_Apply origApply,
            ArmorShaderData self,
            Entity entity,
            DrawData? drawData)
        {
            if (OptimizerCache.ConfigLoaded && OptimizerCache.OptimizeLuminanceIdleOverhead && _getShaderToDyeDict != null)
            {
                Dictionary<string, int> dict = _getShaderToDyeDict();
                int count = dict?.Count ?? 0;
                if (count == 0)
                {
                    origApply(self, entity, drawData);
                    return;
                }

                if (count != _cachedDyeDictCount)
                {
                    _luminanceDyeShaders.Clear();
                    foreach (KeyValuePair<string, int> kv in dict)
                    {
                        ArmorShaderData bound = GameShaders.Armor.GetShaderFromItemId(kv.Value);
                        if (bound != null)
                            _luminanceDyeShaders.Add(bound);
                    }
                    _cachedDyeDictCount = count;
                }

                if (self != null && !_luminanceDyeShaders.Contains(self))
                {
                    origApply(self, entity, drawData);
                    return;
                }
            }

            origHook(origApply, self, entity, drawData);
        }

        private bool SetupLoopedSoundGuard(Assembly lumAsm)
        {
            try
            {
                Type lsmType = lumAsm.GetType("Luminance.Core.Sounds.LoopedSoundManager");
                if (lsmType == null)
                    return false;

                MethodInfo updMethod = lsmType.GetMethod(
                    "UpdateLoopedSounds",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(On_SoundEngine.orig_Update) },
                    null);
                if (updMethod == null)
                    return false;

                Type bridgeType = typeof(LuminanceLoopedSoundBridge<>).MakeGenericType(lsmType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onUpdMethod = bridgeType.GetMethod("OnUpdateLoopedSounds", BindingFlags.Static | BindingFlags.Public);
                if (initMethod == null || onUpdMethod == null)
                    return false;

                bool initialized = (bool)initMethod.Invoke(null, new object[] { lsmType });
                if (!initialized)
                    return false;

                Type origType = typeof(Action<,>).MakeGenericType(lsmType, typeof(On_SoundEngine.orig_Update));
                Type hookType = typeof(Action<,,>).MakeGenericType(origType, lsmType, typeof(On_SoundEngine.orig_Update));
                Delegate hookDel = Delegate.CreateDelegate(hookType, onUpdMethod);

                MonoModHooks.Add(updMethod, hookDel);
                if (clearMethod != null)
                    _clearLoopedSoundBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceIdleOpt LoopedSoundManager guard skipped: {ex.Message}");
                return false;
            }
        }

        private bool SetupShaderManagerUpdateGuard(Assembly lumAsm)
        {
            try
            {
                Type smType = lumAsm.GetType("Luminance.Core.Graphics.ShaderManager");
                Type filterType = lumAsm.GetType("Luminance.Core.Graphics.ManagedScreenFilter");
                if (smType == null || filterType == null)
                    return false;

                FieldInfo filtersField = smType.GetField("filters", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo postUpd = smType.GetMethod("PostUpdateEverything", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (filtersField == null || postUpd == null)
                    return false;

                Type checkerType = typeof(LuminanceIdleFilterChecker<>).MakeGenericType(filterType);
                _idleFilterChecker = (ILuminanceIdleFilterChecker)Activator.CreateInstance(checkerType, filtersField);

                MonoModHooks.Add(postUpd, (Action<Action<object>, object>)OnShaderManagerPostUpdate);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceIdleOpt ShaderManager.PostUpdateEverything guard skipped: {ex.Message}");
                return false;
            }
        }

        private static void OnShaderManagerPostUpdate(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.OptimizeLuminanceIdleOverhead &&
                _idleFilterChecker != null &&
                !_idleFilterChecker.HasAnyActiveOrFadingFilter())
            {
                return;
            }

            orig(self);
        }

        // =====================================================================
        // 6. PrimitiveRenderer.AssignPointsRectangleTrail O(N) Zero-Alloc Rewrite
        //    (Eliminates O(N^2) Where().ElementAt() in non-smoothed trails &
        //     per-draw List<Vector2> + LINQ allocations in smoothed trails)
        // =====================================================================
        private bool SetupPrimitiveTrailFastPath(Assembly lumAsm)
        {
            try
            {
                Type prType = lumAsm.GetType("Luminance.Core.Graphics.PrimitiveRenderer");
                Type settingsType = lumAsm.GetType("Luminance.Core.Graphics.PrimitiveSettings");
                if (prType == null || settingsType == null)
                    return false;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo assignMethod = prType.GetMethod(
                    "AssignPointsRectangleTrail",
                    sFlags,
                    null,
                    new[] { typeof(IEnumerable<Vector2>), settingsType, typeof(int) },
                    null);
                if (assignMethod == null || assignMethod.ReturnType != typeof(bool))
                    return false;

                Type bridgeType = typeof(LuminancePrimitiveTrailBridge<>).MakeGenericType(settingsType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo resetMethod = bridgeType.GetMethod("Reset", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onAssignMethod = bridgeType.GetMethod("OnAssignPointsRectangleTrail", BindingFlags.Static | BindingFlags.Public);
                if (initMethod == null || onAssignMethod == null)
                    return false;

                if (!(bool)initMethod.Invoke(null, new object[] { prType }))
                    return false;

                Type origType = typeof(Func<,,,>).MakeGenericType(typeof(IEnumerable<Vector2>), settingsType, typeof(int), typeof(bool));
                Type hookType = typeof(Func<,,,,>).MakeGenericType(origType, typeof(IEnumerable<Vector2>), settingsType, typeof(int), typeof(bool));
                MonoModHooks.Add(assignMethod, Delegate.CreateDelegate(hookType, onAssignMethod));

                if (resetMethod != null)
                    _resetPrimitiveTrailWorldState = (Action)Delegate.CreateDelegate(typeof(Action), resetMethod);
                if (clearMethod != null)
                    _clearPrimitiveTrailBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceIdleOpt PrimitiveRenderer trail fast-path skipped: {ex.Message}");
                return false;
            }
        }

        // =====================================================================
        // 7. MetaballManager.PrepareMetaballTargets Zero-Alloc Idle Pre-Check
        // =====================================================================
        private bool SetupMetaballPrepareGuard(Assembly lumAsm)
        {
            try
            {
                Type mbMgrType = lumAsm.GetType("Luminance.Core.Graphics.MetaballManager");
                Type mbType = lumAsm.GetType("Luminance.Core.Graphics.MetaballType");
                if (mbMgrType == null || mbType == null)
                    return false;

                const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                MethodInfo prepMethod = mbMgrType.GetMethod("PrepareMetaballTargets", iDecl, null, Type.EmptyTypes, null);
                if (prepMethod == null || prepMethod.ReturnType != typeof(void))
                    return false;

                Type bridgeType = typeof(LuminanceMetaballPrepareBridge<>).MakeGenericType(mbType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onPrepMethod = bridgeType.GetMethod("OnPrepareMetaballTargets", BindingFlags.Static | BindingFlags.Public);
                if (initMethod == null || onPrepMethod == null)
                    return false;

                if (!(bool)initMethod.Invoke(null, new object[] { mbMgrType, mbType }))
                    return false;

                MonoModHooks.Add(prepMethod, (Action<Action<object>, object>)Delegate.CreateDelegate(typeof(Action<Action<object>, object>), onPrepMethod));
                if (clearMethod != null)
                    _clearMetaballPrepareBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceIdleOpt MetaballManager.PrepareMetaballTargets guard skipped: {ex.Message}");
                return false;
            }
        }

        // =====================================================================
        // 8. BlockerSystem.UpdateUI Zero-Alloc Idle Skip
        // =====================================================================
        private bool SetupBlockerSystemGuard(Assembly lumAsm)
        {
            try
            {
                Type blockerType = lumAsm.GetType("Luminance.Core.Graphics.BlockerSystem");
                if (blockerType == null)
                    return false;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

                FieldInfo listField = blockerType.GetField("blockerConditions", sFlags);
                PropertyInfo blockedProp = blockerType.GetProperty("AnythingWasBlockedLastFrame", sFlags);
                MethodInfo updUi = blockerType.GetMethod("UpdateUI", iDecl, null, new[] { typeof(GameTime) }, null);
                if (listField == null || blockedProp == null || blockedProp.PropertyType != typeof(bool) ||
                    updUi == null || updUi.ReturnType != typeof(void))
                {
                    return false;
                }

                _getBlockerCount = CompileNullSafeCollectionCountGetter(listField);
                if (_getBlockerCount == null)
                    return false;

                _getAnythingWasBlocked = Expression.Lambda<Func<bool>>(Expression.Property(null, blockedProp))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(updUi, (Action<Action<object, GameTime>, object, GameTime>)OnBlockerSystemUpdateUI);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LuminanceIdleOpt BlockerSystem.UpdateUI guard skipped: {ex.Message}");
                _getBlockerCount = null;
                _getAnythingWasBlocked = null;
                return false;
            }
        }

        private static void OnBlockerSystemUpdateUI(Action<object, GameTime> orig, object self, GameTime gameTime)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.OptimizeLuminanceIdleOverhead &&
                _getBlockerCount != null &&
                _getAnythingWasBlocked != null &&
                _getBlockerCount() == 0 &&
                !_getAnythingWasBlocked())
            {
                return;
            }

            orig(self, gameTime);
        }

        internal static Func<int> CompileNullSafeCollectionCountGetter(FieldInfo field)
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
    }

    // =========================================================================
    // Static Generic Zero-Alloc Bridges (Target == null for MonoMod safety)
    // =========================================================================
    internal static class LuminancePixelationBridge<TSystem, TIface, TLayer, TTarget>
        where TSystem : class
        where TIface : class
        where TLayer : struct, Enum
        where TTarget : class
    {
        private static readonly List<TIface>[] _lists =
        {
            new List<TIface>(16),
            new List<TIface>(16),
            new List<TIface>(16),
            new List<TIface>(16)
        };

        private static readonly List<TIface>[] _cachedTickLists =
        {
            new List<TIface>(16),
            new List<TIface>(16),
            new List<TIface>(16),
            new List<TIface>(16)
        };

        private static uint _lastEntityScanTick = uint.MaxValue;
        private static bool _cachedTickHasEntities;

        private static readonly TLayer[] _layerEnumValues =
        {
            (TLayer)Enum.ToObject(typeof(TLayer), 0),
            (TLayer)Enum.ToObject(typeof(TLayer), 1),
            (TLayer)Enum.ToObject(typeof(TLayer), 2),
            (TLayer)Enum.ToObject(typeof(TLayer), 3)
        };

        private static readonly bool[] _layerHasContent = new bool[4];
        private static readonly bool[] _layerNeedsClear = { true, true, true, true };

        private static Func<TTarget>[] _getManagedTargets;
        private static Func<TTarget, bool> _isUninitialized;
        private static Func<TTarget, RenderTarget2D> _getRawTarget;
        private static Func<Dictionary<TLayer, Queue<Action>>> _getCustomQueues;
        private static Func<TIface, int> _getLayerIndex;
        private static Action<bool> _setCurrentlyRendering;
        private static Action<RenderTarget2D, List<TIface>, Queue<Action>> _drawPrimsToTarget;
        private static ulong _pixProjFlag;
        private static ulong _pixNpcFlag;
        private static bool _faulted;

        public static bool Initialize(Type sysType, Type ifaceType, Type layerType, Type targetType)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                string[] fieldNames =
                {
                    "PixelationTarget_BeforeNPCs",
                    "PixelationTarget_AfterNPCs",
                    "PixelationTarget_BeforeProjectiles",
                    "PixelationTarget_AfterProjectiles"
                };

                _getManagedTargets = new Func<TTarget>[4];
                for (int i = 0; i < 4; i++)
                {
                    FieldInfo tf = sysType.GetField(fieldNames[i], sFlags);
                    if (tf == null || tf.FieldType != targetType)
                        return false;
                    _getManagedTargets[i] = Expression.Lambda<Func<TTarget>>(Expression.Field(null, tf)).Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                PropertyInfo uninitProp = targetType.GetProperty("IsUninitialized", iFlags);
                PropertyInfo targetProp = targetType.GetProperty("Target", iFlags);
                if (uninitProp == null || targetProp == null || targetProp.PropertyType != typeof(RenderTarget2D))
                    return false;

                ParameterExpression tp = Expression.Parameter(targetType, "t");
                _isUninitialized = Expression.Lambda<Func<TTarget, bool>>(Expression.Property(tp, uninitProp), tp).Compile(OptimizerCache.PreferInterpretedExpressions);
                _getRawTarget = Expression.Lambda<Func<TTarget, RenderTarget2D>>(Expression.Property(tp, targetProp), tp).Compile(OptimizerCache.PreferInterpretedExpressions);

                FieldInfo dictField = sysType.GetField("CustomDrawActionsByLayer", sFlags);
                if (dictField == null || dictField.FieldType != typeof(Dictionary<TLayer, Queue<Action>>))
                    return false;
                _getCustomQueues = Expression.Lambda<Func<Dictionary<TLayer, Queue<Action>>>>(Expression.Field(null, dictField)).Compile(OptimizerCache.PreferInterpretedExpressions);

                // Ensure all 4 keys exist in CustomDrawActionsByLayer so RenderToPrimsNextFrame never throws KeyNotFoundException
                Dictionary<TLayer, Queue<Action>> dict = _getCustomQueues();
                if (dict != null)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        if (!dict.ContainsKey(_layerEnumValues[i]))
                            dict[_layerEnumValues[i]] = new Queue<Action>();
                    }
                }

                PropertyInfo layerProp = ifaceType.GetProperty("LayerToRenderTo", iFlags);
                if (layerProp == null)
                    return false;
                ParameterExpression ip = Expression.Parameter(ifaceType, "r");
                _getLayerIndex = Expression.Lambda<Func<TIface, int>>(
                    Expression.Convert(Expression.Property(ip, layerProp), typeof(int)), ip).Compile(OptimizerCache.PreferInterpretedExpressions);

                PropertyInfo curRendProp = sysType.GetProperty("CurrentlyRendering", sFlags);
                MethodInfo curRendSet = curRendProp?.GetSetMethod(nonPublic: true);
                if (curRendSet == null)
                    return false;
                ParameterExpression bp = Expression.Parameter(typeof(bool), "v");
                _setCurrentlyRendering = Expression.Lambda<Action<bool>>(Expression.Call(curRendSet, bp), bp).Compile(OptimizerCache.PreferInterpretedExpressions);

                MethodInfo drawPrims = sysType.GetMethod(
                    "DrawPrimsToRenderTarget",
                    sFlags,
                    null,
                    new[] { typeof(RenderTarget2D), typeof(List<TIface>), typeof(Queue<Action>) },
                    null);
                if (drawPrims == null)
                    return false;
                _drawPrimsToTarget = (Action<RenderTarget2D, List<TIface>, Queue<Action>>)Delegate.CreateDelegate(
                    typeof(Action<RenderTarget2D, List<TIface>, Queue<Action>>), drawPrims);

                _pixProjFlag = EntityCensusSystem.RegisterProjAssignableTo(ifaceType);
                _pixNpcFlag = EntityCensusSystem.RegisterNpcAssignableTo(ifaceType);
                _faulted = false;
                ResetWorldState();
                return true;
            }
            catch
            {
                Clear();
                return false;
            }
        }

        public static void ResetWorldState()
        {
            _lastEntityScanTick = uint.MaxValue;
            _cachedTickHasEntities = false;
            for (int i = 0; i < 4; i++)
            {
                _layerHasContent[i] = false;
                _layerNeedsClear[i] = true;
                _lists[i].Clear();
                _cachedTickLists[i].Clear();
            }
        }

        public static void Clear()
        {
            _getManagedTargets = null;
            _isUninitialized = null;
            _getRawTarget = null;
            _getCustomQueues = null;
            _getLayerIndex = null;
            _setCurrentlyRendering = null;
            _drawPrimsToTarget = null;
            _pixProjFlag = 0UL;
            _pixNpcFlag = 0UL;
            _faulted = false;
            ResetWorldState();
        }

        public static void OnDrawToTargets(Action<TSystem, On_Main.orig_CheckMonoliths> origHook, TSystem self, On_Main.orig_CheckMonoliths origCheckMonoliths)
        {
            if (_faulted || !OptimizerCache.ConfigLoaded || !OptimizerCache.OptimizeLuminanceIdleOverhead || _getManagedTargets == null)
            {
                origHook(self, origCheckMonoliths);
                return;
            }

            if (Main.gameMenu)
            {
                origCheckMonoliths();
                return;
            }

            try
            {
                uint curTick = Main.GameUpdateCount;
                if (curTick != _lastEntityScanTick)
                {
                    _lastEntityScanTick = curTick;
                    _cachedTickHasEntities = false;
                    _cachedTickLists[0].Clear();
                    _cachedTickLists[1].Clear();
                    _cachedTickLists[2].Clear();
                    _cachedTickLists[3].Clear();

                    if (EntityCensusSystem.HasProjFlag(_pixProjFlag))
                    {
                        Projectile[] projs = Main.projectile;
                        if (projs != null)
                        {
                            int activeCount = EntityCensusSystem.GetActiveProjectileSlots(out int[] activeSlots);
                            for (int k = 0; k < activeCount; k++)
                            {
                                int slot = activeSlots[k];
                                if ((uint)slot >= (uint)projs.Length)
                                    continue;

                                Projectile p = projs[slot];
                                if (p != null && p.active && p.ModProjectile is TIface pp)
                                {
                                    int idx = _getLayerIndex(pp);
                                    if ((uint)idx > 3u) idx = 3;
                                    _cachedTickLists[idx].Add(pp);
                                    _cachedTickHasEntities = true;
                                }
                            }
                        }
                    }

                    if (EntityCensusSystem.HasNpcFlag(_pixNpcFlag))
                    {
                        NPC[] npcs = Main.npc;
                        if (npcs != null)
                        {
                            int activeCount = EntityCensusSystem.GetActiveNpcSlots(out int[] activeSlots);
                            for (int k = 0; k < activeCount; k++)
                            {
                                int slot = activeSlots[k];
                                if ((uint)slot >= (uint)npcs.Length)
                                    continue;

                                NPC n = npcs[slot];
                                if (n != null && n.active && n.ModNPC is TIface pn)
                                {
                                    int idx = _getLayerIndex(pn);
                                    if ((uint)idx > 3u) idx = 3;
                                    _cachedTickLists[idx].Add(pn);
                                    _cachedTickHasEntities = true;
                                }
                            }
                        }
                    }
                }

                _lists[0].Clear();
                _lists[1].Clear();
                _lists[2].Clear();
                _lists[3].Clear();

                if (_cachedTickHasEntities)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        List<TIface> src = _cachedTickLists[i];
                        int c = src.Count;
                        if (c > 0)
                        {
                            List<TIface> dst = _lists[i];
                            for (int j = 0; j < c; j++)
                                dst.Add(src[j]);
                        }
                    }
                }

                Dictionary<TLayer, Queue<Action>> queues = _getCustomQueues();
                bool anyTargetBound = false;
                bool currentlyRenderingSet = false;

                try
                {
                    for (int i = 0; i < 4; i++)
                    {
                        Queue<Action> q = null;
                        if (queues != null)
                        {
                            if (!queues.TryGetValue(_layerEnumValues[i], out q))
                            {
                                q = new Queue<Action>();
                                queues[_layerEnumValues[i]] = q;
                            }
                        }

                        bool hasWork = _lists[i].Count > 0 || (q != null && q.Count > 0);
                        if (hasWork)
                        {
                            TTarget mt = _getManagedTargets[i]();
                            if (mt != null)
                            {
                                if (!currentlyRenderingSet)
                                {
                                    _setCurrentlyRendering(true);
                                    currentlyRenderingSet = true;
                                }

                                anyTargetBound = true;
                                _layerHasContent[i] = true;
                                _layerNeedsClear[i] = true;
                                RenderTarget2D rt = _getRawTarget(mt);
                                _drawPrimsToTarget(rt, _lists[i], q);
                            }
                            else
                            {
                                _layerHasContent[i] = false;
                            }
                        }
                        else if (_layerNeedsClear[i])
                        {
                            _layerHasContent[i] = false;
                            _layerNeedsClear[i] = false;

                            TTarget mt = _getManagedTargets[i]();
                            if (mt != null && !_isUninitialized(mt))
                            {
                                GraphicsDevice gd = Main.instance?.GraphicsDevice;
                                if (gd != null)
                                {
                                    gd.SetRenderTarget(_getRawTarget(mt));
                                    gd.Clear(Color.Transparent);
                                    anyTargetBound = true;
                                }
                            }
                        }
                        else
                        {
                            _layerHasContent[i] = false;
                        }
                    }
                }
                finally
                {
                    if (anyTargetBound)
                        Main.instance?.GraphicsDevice?.SetRenderTarget(null);
                    if (currentlyRenderingSet)
                        _setCurrentlyRendering(false);
                }
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Luminance.Pixelation", "Luminance", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                for (int i = 0; i < 4; i++)
                    _layerHasContent[i] = true;
                origHook(self, origCheckMonoliths);
                return;
            }

            origCheckMonoliths();
        }

        public static void OnDrawTargetScaled(Action<TTarget> orig, TTarget target)
        {
            if (!_faulted && OptimizerCache.ConfigLoaded && OptimizerCache.OptimizeLuminanceIdleOverhead && target != null && _getManagedTargets != null)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (ReferenceEquals(target, _getManagedTargets[i]()))
                    {
                        if (!_layerHasContent[i])
                            return;
                        break;
                    }
                }
            }

            orig(target);
        }
    }

    internal static class LuminanceParticleDrawBridge<TPM, TParticle, TMetaballType>
        where TPM : class
        where TParticle : class
        where TMetaballType : class
    {
        private readonly struct ManualRendererEntry
        {
            public readonly Func<bool> HasParticles;
            public readonly Action Render;

            public ManualRendererEntry(Func<bool> hasParticles, Action render)
            {
                HasParticles = hasParticles;
                Render = render;
            }
        }

        private static Func<int> _getActiveCount;
        private static Func<Dictionary<BlendState, List<TParticle>>> _getBlendDict;
        private static Func<IDictionary> _getManualRenderers;
        private static Func<List<TMetaballType>> _getMetaballTypes;
        private static Func<TMetaballType, bool> _getShouldRender;
        private static Func<TMetaballType, bool> _getDrawnManually;
        private static Action<TParticle, SpriteBatch> _drawParticle;
        private static Action<TMetaballType> _renderMetaballLayer;
        private static Type _manualIfaceType;
        private static MethodInfo _manualRenderMethod;

        private static int _cachedManualRendererCount = -1;
        private static ManualRendererEntry[] _manualEntries = Array.Empty<ManualRendererEntry>();
        private static bool _hasOpaqueManualRenderer;
        private static bool _canRunActiveFastPath;
        private static bool _faulted;

        public static bool Initialize(Type pmType, Type mbManagerType, Type mbType, Type manualIfaceType)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                FieldInfo activeField = pmType.GetField("ActiveParticles", sFlags);
                FieldInfo blendField = pmType.GetField("DrawCollectionsByBlendState", sFlags);
                FieldInfo manualRenderersField = pmType.GetField("ManualRenderers", sFlags);
                if (manualRenderersField != null && typeof(IDictionary).IsAssignableFrom(manualRenderersField.FieldType))
                {
                    _getManualRenderers = Expression.Lambda<Func<IDictionary>>(
                        Expression.Convert(Expression.Field(null, manualRenderersField), typeof(IDictionary))).Compile(OptimizerCache.PreferInterpretedExpressions);
                }
                FieldInfo mbTypesField = mbManagerType.GetField("MetaballTypes", sFlags);

                if (activeField == null || blendField == null || mbTypesField == null)
                    return false;

                _getActiveCount = LuminanceIdleOptimizerSystem.CompileNullSafeCollectionCountGetter(activeField);
                if (_getActiveCount == null)
                    return false;

                if (blendField.FieldType == typeof(Dictionary<BlendState, List<TParticle>>))
                    _getBlendDict = Expression.Lambda<Func<Dictionary<BlendState, List<TParticle>>>>(Expression.Field(null, blendField)).Compile(OptimizerCache.PreferInterpretedExpressions);

                if (mbTypesField.FieldType == typeof(List<TMetaballType>))
                    _getMetaballTypes = Expression.Lambda<Func<List<TMetaballType>>>(Expression.Field(null, mbTypesField)).Compile(OptimizerCache.PreferInterpretedExpressions);

                PropertyInfo shouldRenderProp = mbType.GetProperty("ShouldRender", iFlags);
                PropertyInfo drawnManuallyProp = mbType.GetProperty("DrawnManually", iFlags);
                if (shouldRenderProp == null || drawnManuallyProp == null || _getMetaballTypes == null)
                    return false;

                ParameterExpression mp = Expression.Parameter(mbType, "m");
                _getShouldRender = Expression.Lambda<Func<TMetaballType, bool>>(Expression.Property(mp, shouldRenderProp), mp).Compile(OptimizerCache.PreferInterpretedExpressions);
                _getDrawnManually = Expression.Lambda<Func<TMetaballType, bool>>(Expression.Property(mp, drawnManuallyProp), mp).Compile(OptimizerCache.PreferInterpretedExpressions);

                // Bind active-state direct draw delegates (Particle.Draw & MetaballType.RenderLayerWithShader)
                MethodInfo drawP = typeof(TParticle).GetMethod("Draw", iFlags, null, new[] { typeof(SpriteBatch) }, null);
                MethodInfo renderMb = mbType.GetMethod("RenderLayerWithShader", iFlags, null, Type.EmptyTypes, null);
                if (drawP != null && drawP.ReturnType == typeof(void) &&
                    renderMb != null && renderMb.ReturnType == typeof(void) &&
                    _getBlendDict != null)
                {
                    ParameterExpression pp = Expression.Parameter(typeof(TParticle), "p");
                    ParameterExpression sbp = Expression.Parameter(typeof(SpriteBatch), "sb");
                    _drawParticle = Expression.Lambda<Action<TParticle, SpriteBatch>>(Expression.Call(pp, drawP, sbp), pp, sbp)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    _renderMetaballLayer = Expression.Lambda<Action<TMetaballType>>(Expression.Call(mp, renderMb), mp)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);

                    _manualIfaceType = manualIfaceType;
                    _manualRenderMethod = manualIfaceType?.GetMethod("RenderParticles", iFlags, null, Type.EmptyTypes, null);
                    _canRunActiveFastPath = _getManualRenderers == null || _manualRenderMethod != null;
                }
                else
                {
                    _canRunActiveFastPath = false;
                }

                _cachedManualRendererCount = -1;
                _manualEntries = Array.Empty<ManualRendererEntry>();
                _hasOpaqueManualRenderer = false;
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
            _getActiveCount = null;
            _getBlendDict = null;
            _getManualRenderers = null;
            _getMetaballTypes = null;
            _getShouldRender = null;
            _getDrawnManually = null;
            _drawParticle = null;
            _renderMetaballLayer = null;
            _manualIfaceType = null;
            _manualRenderMethod = null;
            _cachedManualRendererCount = -1;
            _manualEntries = Array.Empty<ManualRendererEntry>();
            _hasOpaqueManualRenderer = false;
            _canRunActiveFastPath = false;
            _faulted = false;
        }

        private static bool HasAnyManualParticles()
        {
            if (_getManualRenderers == null)
                return false;

            IDictionary dict = _getManualRenderers();
            if (dict == null)
                return false;

            int count = dict.Count;
            if (count == 0)
                return false;

            if (count != _cachedManualRendererCount)
                RebuildManualRendererEntries(dict, count);

            if (_hasOpaqueManualRenderer)
                return true;

            for (int i = 0; i < _manualEntries.Length; i++)
            {
                Func<bool> check = _manualEntries[i].HasParticles;
                if (check == null || check())
                    return true;
            }

            return false;
        }

        private static void RebuildManualRendererEntries(IDictionary dict, int count)
        {
            var entries = new List<ManualRendererEntry>(count);
            bool opaque = false;
            bool allRenderBound = true;

            foreach (object val in dict.Values)
            {
                if (val == null)
                    continue;

                Action renderAct = null;
                if (_manualIfaceType != null && _manualRenderMethod != null && _manualIfaceType.IsInstanceOfType(val))
                {
                    try
                    {
                        ConstantExpression ifaceInst = Expression.Constant(val, _manualIfaceType);
                        renderAct = Expression.Lambda<Action>(Expression.Call(ifaceInst, _manualRenderMethod))
                            .Compile(OptimizerCache.PreferInterpretedExpressions);
                    }
                    catch
                    {
                        renderAct = null;
                    }
                }
                if (renderAct == null)
                    allRenderBound = false;

                Func<bool> hasParticles = null;
                FieldInfo pField = FindParticlesField(val.GetType());
                PropertyInfo countProp = pField?.FieldType.GetProperty("Count");
                if (pField != null && countProp != null && countProp.PropertyType == typeof(int))
                {
                    try
                    {
                        ConstantExpression instExpr = Expression.Constant(val, pField.DeclaringType);
                        MemberExpression listExpr = Expression.Field(instExpr, pField);
                        BinaryExpression nonNullAndAny = Expression.AndAlso(
                            Expression.NotEqual(listExpr, Expression.Constant(null, pField.FieldType)),
                            Expression.GreaterThan(Expression.Property(listExpr, countProp), Expression.Constant(0)));
                        hasParticles = Expression.Lambda<Func<bool>>(nonNullAndAny).Compile(OptimizerCache.PreferInterpretedExpressions);
                    }
                    catch
                    {
                        opaque = true;
                    }
                }
                else
                {
                    opaque = true;
                }

                entries.Add(new ManualRendererEntry(hasParticles, renderAct));
            }

            _manualEntries = entries.ToArray();
            _hasOpaqueManualRenderer = opaque;
            if (!allRenderBound)
                _canRunActiveFastPath = false;
            _cachedManualRendererCount = count;
        }

        private static FieldInfo FindParticlesField(Type t)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                FieldInfo fi = cur.GetField("Particles", flags);
                if (fi != null && typeof(ICollection).IsAssignableFrom(fi.FieldType))
                    return fi;
            }
            return null;
        }

        private static bool HasAnyBlendParticles()
        {
            if (_getBlendDict == null)
                return false;

            Dictionary<BlendState, List<TParticle>> dict = _getBlendDict();
            if (dict == null || dict.Count == 0)
                return false;

            foreach (KeyValuePair<BlendState, List<TParticle>> kv in dict)
            {
                if (kv.Value != null && kv.Value.Count > 0)
                    return true;
            }

            return false;
        }

        private static bool HasAnyAutoDrawMetaballs()
        {
            if (_getMetaballTypes == null)
                return false;

            List<TMetaballType> types = _getMetaballTypes();
            if (types == null)
                return false;

            int count = types.Count;
            for (int i = 0; i < count; i++)
            {
                TMetaballType mt = types[i];
                if (mt != null && _getShouldRender(mt) && !_getDrawnManually(mt))
                    return true;
            }

            return false;
        }

        public static void OnDrawParticles(Action<TPM, On_Main.orig_DrawDust, Main> origHook, TPM pmSelf, On_Main.orig_DrawDust origDrawDust, Main mainSelf)
        {
            if (_faulted || !OptimizerCache.ConfigLoaded || !OptimizerCache.OptimizeLuminanceIdleOverhead || _getActiveCount == null)
            {
                origHook(pmSelf, origDrawDust, mainSelf);
                return;
            }

            // Ensure manual renderer table is up-to-date before choosing fast path
            IDictionary manDict = _getManualRenderers?.Invoke();
            if (manDict != null && manDict.Count != _cachedManualRendererCount)
                RebuildManualRendererEntries(manDict, manDict.Count);

            if (!_canRunActiveFastPath)
            {
                bool isIdle = false;
                try
                {
                    isIdle = _getActiveCount() == 0 &&
                        !HasAnyBlendParticles() &&
                        !HasAnyManualParticles() &&
                        !HasAnyAutoDrawMetaballs();
                }
                catch (Exception ex)
                {
                    _faulted = true;
                    PatchHealthRegistry.RecordRuntimeTrip("Luminance.ParticleDraw", "Luminance", ex.Message,
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }

                if (isIdle)
                {
                    origDrawDust(mainSelf);
                    return;
                }

                origHook(pmSelf, origDrawDust, mainSelf);
                return;
            }

            // Active-state zero-empty-flush fast path:
            // Run vanilla DrawDust once up front so exceptions below never double-invoke origDrawDust.
            origDrawDust(mainSelf);

            bool batchOpen = false;
            try
            {
                SpriteBatch sb = Main.spriteBatch;

                // 1. Draw only non-empty BlendState buckets (skips empty SpriteBatch Begin/End GPU flushes)
                Dictionary<BlendState, List<TParticle>> blendDict = _getBlendDict();
                if (blendDict != null && blendDict.Count > 0)
                {
                    foreach (KeyValuePair<BlendState, List<TParticle>> kv in blendDict)
                    {
                        List<TParticle> list = kv.Value;
                        if (list == null || list.Count == 0)
                            continue;

                        sb.Begin(
                            SpriteSortMode.Deferred,
                            kv.Key,
                            Main.DefaultSamplerState,
                            DepthStencilState.None,
                            Main.Rasterizer,
                            null,
                            Main.GameViewMatrix.TransformationMatrix);
                        batchOpen = true;

                        int n = list.Count;
                        for (int i = 0; i < n; i++)
                        {
                            TParticle p = list[i];
                            if (p != null)
                                _drawParticle(p, sb);
                        }

                        sb.End();
                        batchOpen = false;
                    }
                }

                // 2. Render only manual particle renderers that have active particles (or opaque renderers)
                for (int i = 0; i < _manualEntries.Length; i++)
                {
                    ManualRendererEntry entry = _manualEntries[i];
                    if (entry.Render != null && (entry.HasParticles == null || entry.HasParticles()))
                        entry.Render();
                }

                // 3. Only open Immediate SpriteBatch & draw metaballs when >= 1 auto-drawn metaball has ShouldRender == true
                List<TMetaballType> mbTypes = _getMetaballTypes();
                if (mbTypes != null && mbTypes.Count > 0)
                {
                    int mbCount = mbTypes.Count;
                    for (int i = 0; i < mbCount; i++)
                    {
                        TMetaballType mt = mbTypes[i];
                        if (mt == null || !_getShouldRender(mt) || _getDrawnManually(mt))
                            continue;

                        if (!batchOpen)
                        {
                            sb.Begin(
                                SpriteSortMode.Immediate,
                                BlendState.AlphaBlend,
                                Main.DefaultSamplerState,
                                DepthStencilState.None,
                                Main.Rasterizer,
                                null,
                                Main.GameViewMatrix.TransformationMatrix);
                            batchOpen = true;
                        }

                        _renderMetaballLayer(mt);
                    }

                    if (batchOpen)
                    {
                        sb.End();
                        batchOpen = false;
                    }
                }
            }
            catch (Exception ex)
            {
                if (batchOpen)
                {
                    try { Main.spriteBatch.End(); } catch { }
                }
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Luminance.ParticleDraw", "Luminance", $"FastPath: {ex.Message}",
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
            }
        }
    }

    internal static class LuminanceLoopedSoundBridge<TLSM> where TLSM : class
    {
        private static Func<int> _getLoopedCount;

        public static bool Initialize(Type lsmType)
        {
            try
            {
                FieldInfo field = lsmType.GetField("loopedSounds", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null)
                    return false;

                _getLoopedCount = LuminanceIdleOptimizerSystem.CompileNullSafeCollectionCountGetter(field);
                return _getLoopedCount != null;
            }
            catch
            {
                Clear();
                return false;
            }
        }

        public static void Clear()
        {
            _getLoopedCount = null;
        }

        public static void OnUpdateLoopedSounds(Action<TLSM, On_SoundEngine.orig_Update> origHook, TLSM self, On_SoundEngine.orig_Update origUpdate)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.OptimizeLuminanceIdleOverhead &&
                _getLoopedCount != null &&
                _getLoopedCount() == 0)
            {
                if (SoundEngine.IsAudioSupported)
                    origUpdate();
                return;
            }

            origHook(self, origUpdate);
        }
    }

    internal interface ILuminanceIdleFilterChecker
    {
        bool HasAnyActiveOrFadingFilter();
    }

    internal sealed class LuminanceIdleFilterChecker<TFilter> : ILuminanceIdleFilterChecker where TFilter : class
    {
        private readonly Func<Dictionary<string, TFilter>> _getDict;
        private readonly Func<TFilter, bool> _getIsActive;
        private readonly Func<TFilter, float> _getOpacity;
        private bool _faulted;

        public LuminanceIdleFilterChecker(FieldInfo filtersField)
        {
            Type fType = typeof(TFilter);
            PropertyInfo activeProp = fType.GetProperty("IsActive", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            PropertyInfo opacityProp = fType.GetProperty("Opacity", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (activeProp == null || opacityProp == null)
                throw new InvalidOperationException("ManagedScreenFilter IsActive/Opacity not found.");

            _getDict = Expression.Lambda<Func<Dictionary<string, TFilter>>>(Expression.Field(null, filtersField)).Compile(OptimizerCache.PreferInterpretedExpressions);

            ParameterExpression p = Expression.Parameter(fType, "f");
            _getIsActive = Expression.Lambda<Func<TFilter, bool>>(Expression.Property(p, activeProp), p).Compile(OptimizerCache.PreferInterpretedExpressions);
            _getOpacity = Expression.Lambda<Func<TFilter, float>>(Expression.Property(p, opacityProp), p).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        public bool HasAnyActiveOrFadingFilter()
        {
            if (_faulted)
                return true;

            try
            {
                Dictionary<string, TFilter> dict = _getDict();
                if (dict == null || dict.Count == 0)
                    return false;

                foreach (KeyValuePair<string, TFilter> kv in dict)
                {
                    TFilter f = kv.Value;
                    if (f != null && (_getIsActive(f) || _getOpacity(f) > 0f))
                        return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Luminance.IdleFilter", "Luminance", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return true;
            }
        }
    }

    /// <summary>
    /// O(N) zero-allocation rewrite of Luminance.Core.Graphics.PrimitiveRenderer.AssignPointsRectangleTrail.
    /// Eliminates O(N^2) deferred Where().ElementAt() enumeration on non-smoothed trails (~120 enumerator allocs/trail)
    /// and per-draw List&lt;Vector2&gt; + LINQ Count/First/Last allocations on smoothed trails with identical vertex output.
    /// </summary>
    internal static class LuminancePrimitiveTrailBridge<TSettings> where TSettings : class
    {
        private static Func<Vector2[]> _getMainPositions;
        private static Action<short> _setPositionsIndex;
        private static Func<TSettings, bool> _getSmoothen;
        private static Func<TSettings, bool> _hasOffset;
        private static Func<TSettings, float, Vector2> _evalOffset;

        private static readonly List<Vector2> _scratch = new(256);
        private static readonly List<Vector2> _rawScratch = new(256);
        private static bool _inUse;
        private static bool _faulted;

        public static bool Initialize(Type prType)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                FieldInfo mainPosField = prType.GetField("MainPositions", sFlags);
                FieldInfo posIdxField = prType.GetField("PositionsIndex", sFlags);
                if (mainPosField == null || mainPosField.FieldType != typeof(Vector2[]) ||
                    posIdxField == null || posIdxField.FieldType != typeof(short))
                {
                    return false;
                }

                Type sType = typeof(TSettings);
                PropertyInfo smoothProp = sType.GetProperty("Smoothen", iFlags);
                PropertyInfo offsetProp = sType.GetProperty("OffsetFunction", iFlags);
                if (smoothProp == null || smoothProp.PropertyType != typeof(bool) || offsetProp == null)
                    return false;

                MethodInfo offsetInvoke = offsetProp.PropertyType.GetMethod("Invoke", iFlags, null, new[] { typeof(float) }, null);
                if (offsetInvoke == null || offsetInvoke.ReturnType != typeof(Vector2))
                    return false;

                _getMainPositions = Expression.Lambda<Func<Vector2[]>>(Expression.Field(null, mainPosField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression idxVal = Expression.Parameter(typeof(short), "v");
                _setPositionsIndex = Expression.Lambda<Action<short>>(
                    Expression.Assign(Expression.Field(null, posIdxField), idxVal), idxVal)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression sp = Expression.Parameter(sType, "s");
                ParameterExpression fp = Expression.Parameter(typeof(float), "t");
                MemberExpression offsetExpr = Expression.Property(sp, offsetProp);

                _getSmoothen = Expression.Lambda<Func<TSettings, bool>>(Expression.Property(sp, smoothProp), sp)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _hasOffset = Expression.Lambda<Func<TSettings, bool>>(
                    Expression.NotEqual(offsetExpr, Expression.Constant(null, offsetProp.PropertyType)), sp)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _evalOffset = Expression.Lambda<Func<TSettings, float, Vector2>>(
                    Expression.Call(offsetExpr, offsetInvoke, fp), sp, fp)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                _scratch.Clear();
                _rawScratch.Clear();
                _inUse = false;
                _faulted = false;
                return true;
            }
            catch
            {
                Clear();
                return false;
            }
        }

        public static void Reset()
        {
            _scratch.Clear();
            _rawScratch.Clear();
            _inUse = false;
        }

        public static void Clear()
        {
            _getMainPositions = null;
            _setPositionsIndex = null;
            _getSmoothen = null;
            _hasOffset = null;
            _evalOffset = null;
            _scratch.Clear();
            _rawScratch.Clear();
            _inUse = false;
            _faulted = false;
        }

        public static bool OnAssignPointsRectangleTrail(
            Func<IEnumerable<Vector2>, TSettings, int, bool> orig,
            IEnumerable<Vector2> positions,
            TSettings settings,
            int pointsToCreate)
        {
            if (_faulted || _inUse || !OptimizerCache.ConfigLoaded || !OptimizerCache.OptimizeLuminanceIdleOverhead ||
                positions == null || settings == null || _getMainPositions == null)
            {
                return orig(positions, settings, pointsToCreate);
            }

            Vector2[] mainPositions = _getMainPositions();
            if (mainPositions == null || mainPositions.Length < 4)
                return orig(positions, settings, pointsToCreate);

            bool smoothen = _getSmoothen(settings);
            int maxPoints = smoothen ? (mainPositions.Length - 2) : (mainPositions.Length - 1);
            if (pointsToCreate > maxPoints)
                pointsToCreate = maxPoints;

            if ((!smoothen && pointsToCreate <= 1) || (smoothen && pointsToCreate <= 0))
                return orig(positions, settings, pointsToCreate);

            _inUse = true;
            try
            {
                _scratch.Clear();
                Vector2 screenPos = Main.screenPosition;

                if (!smoothen)
                {
                    if (positions is Vector2[] arr)
                    {
                        for (int i = 0; i < arr.Length; i++)
                        {
                            Vector2 p = arr[i];
                            if (p.X != 0f || p.Y != 0f)
                                _scratch.Add(p);
                        }
                    }
                    else if (positions is List<Vector2> list)
                    {
                        int n = list.Count;
                        for (int i = 0; i < n; i++)
                        {
                            Vector2 p = list[i];
                            if (p.X != 0f || p.Y != 0f)
                                _scratch.Add(p);
                        }
                    }
                    else if (positions is IList<Vector2> ilist)
                    {
                        int n = ilist.Count;
                        for (int i = 0; i < n; i++)
                        {
                            Vector2 p = ilist[i];
                            if (p.X != 0f || p.Y != 0f)
                                _scratch.Add(p);
                        }
                    }
                    else
                    {
                        foreach (Vector2 p in positions)
                        {
                            if (p.X != 0f || p.Y != 0f)
                                _scratch.Add(p);
                        }
                    }

                    int positionsCount = _scratch.Count;
                    if (positionsCount <= 2)
                    {
                        _setPositionsIndex(0);
                        return false;
                    }

                    float denom = pointsToCreate - 1f;
                    float lastIdxF = positionsCount - 1;
                    int posIdx = 0;

                    for (int i = 0; i < pointsToCreate; i++)
                    {
                        float completionRatio = i / denom;
                        float scaled = completionRatio * lastIdxF;
                        int currentIndex = (int)scaled;
                        if ((uint)currentIndex >= (uint)positionsCount)
                            currentIndex = positionsCount - 1;

                        int nextIndex = currentIndex + 1;
                        if (nextIndex >= positionsCount)
                            nextIndex = 0;

                        Vector2 currentPoint = _scratch[currentIndex];
                        Vector2 nextPoint = _scratch[nextIndex];
                        mainPositions[posIdx++] = Vector2.Lerp(currentPoint, nextPoint, scaled % 0.99999f) - screenPos;
                    }

                    _setPositionsIndex((short)posIdx);
                    return true;
                }
                else
                {
                    bool hasOffset = _hasOffset(settings);
                    Vector2 negScreen = -screenPos;
                    int index = 0;

                    if (positions is Vector2[] arr)
                    {
                        int total = arr.Length;
                        if (total <= 4)
                        {
                            _setPositionsIndex(1);
                            return false;
                        }
                        float totalF = total;
                        for (int i = 0; i < total; i++)
                        {
                            Vector2 p = arr[i];
                            if (p.X == 0f && p.Y == 0f)
                                continue;

                            Vector2 off = hasOffset ? negScreen + _evalOffset(settings, index / totalF) : negScreen;
                            _scratch.Add(p + off);
                            index++;
                        }
                    }
                    else if (positions is List<Vector2> list)
                    {
                        int total = list.Count;
                        if (total <= 4)
                        {
                            _setPositionsIndex(1);
                            return false;
                        }
                        float totalF = total;
                        for (int i = 0; i < total; i++)
                        {
                            Vector2 p = list[i];
                            if (p.X == 0f && p.Y == 0f)
                                continue;

                            Vector2 off = hasOffset ? negScreen + _evalOffset(settings, index / totalF) : negScreen;
                            _scratch.Add(p + off);
                            index++;
                        }
                    }
                    else if (positions is IList<Vector2> ilist)
                    {
                        int total = ilist.Count;
                        if (total <= 4)
                        {
                            _setPositionsIndex(1);
                            return false;
                        }
                        float totalF = total;
                        for (int i = 0; i < total; i++)
                        {
                            Vector2 p = ilist[i];
                            if (p.X == 0f && p.Y == 0f)
                                continue;

                            Vector2 off = hasOffset ? negScreen + _evalOffset(settings, index / totalF) : negScreen;
                            _scratch.Add(p + off);
                            index++;
                        }
                    }
                    else
                    {
                        _rawScratch.Clear();
                        foreach (Vector2 p in positions)
                            _rawScratch.Add(p);

                        int total = _rawScratch.Count;
                        if (total <= 4)
                        {
                            _setPositionsIndex(1);
                            return false;
                        }
                        float totalF = total;
                        for (int i = 0; i < total; i++)
                        {
                            Vector2 p = _rawScratch[i];
                            if (p.X == 0f && p.Y == 0f)
                                continue;

                            Vector2 off = hasOffset ? negScreen + _evalOffset(settings, index / totalF) : negScreen;
                            _scratch.Add(p + off);
                            index++;
                        }
                    }

                    int ctrlCount = _scratch.Count;
                    if (ctrlCount <= 4)
                    {
                        _setPositionsIndex(1);
                        return false;
                    }

                    int posIdx = 1;
                    float ctrlLastF = ctrlCount - 1f;
                    float pointsF = pointsToCreate;

                    for (int j = 0; j < pointsToCreate; j++)
                    {
                        float splineInterpolant = j / pointsF;
                        float scaled = splineInterpolant * ctrlLastF;
                        float localSplineInterpolant = scaled % 1f;
                        int localSplineIndex = (int)scaled;
                        if (localSplineIndex >= ctrlCount - 1)
                            localSplineIndex = ctrlCount - 2;

                        Vector2 left = _scratch[localSplineIndex];
                        Vector2 right = _scratch[localSplineIndex + 1];
                        Vector2 farLeft = localSplineIndex <= 0 ? (left * 2f - right) : _scratch[localSplineIndex - 1];
                        Vector2 farRight = localSplineIndex >= ctrlCount - 2 ? (right * 2f - left) : _scratch[localSplineIndex + 2];

                        mainPositions[posIdx++] = Vector2.CatmullRom(farLeft, left, right, farRight, localSplineInterpolant);
                    }

                    mainPositions[0] = _scratch[0];
                    mainPositions[posIdx++] = _scratch[ctrlCount - 1];
                    _setPositionsIndex((short)posIdx);
                    return true;
                }
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Luminance.PrimitiveTrail", "Luminance", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return orig(positions, settings, pointsToCreate);
            }
            finally
            {
                _inUse = false;
            }
        }
    }

    internal static class LuminanceMetaballPrepareBridge<TMetaballType> where TMetaballType : class
    {
        private static Func<List<TMetaballType>> _getMetaballTypes;
        private static Func<TMetaballType, bool> _getShouldRender;
        private static bool _faulted;

        public static bool Initialize(Type mbMgrType, Type mbType)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                FieldInfo typesField = mbMgrType.GetField("MetaballTypes", sFlags);
                PropertyInfo shouldRenderProp = mbType.GetProperty("ShouldRender", iFlags);
                if (typesField == null || typesField.FieldType != typeof(List<TMetaballType>) ||
                    shouldRenderProp == null || shouldRenderProp.PropertyType != typeof(bool))
                {
                    return false;
                }

                _getMetaballTypes = Expression.Lambda<Func<List<TMetaballType>>>(Expression.Field(null, typesField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression mp = Expression.Parameter(mbType, "m");
                _getShouldRender = Expression.Lambda<Func<TMetaballType, bool>>(Expression.Property(mp, shouldRenderProp), mp)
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
            _getMetaballTypes = null;
            _getShouldRender = null;
            _faulted = false;
        }

        public static void OnPrepareMetaballTargets(Action<object> orig, object self)
        {
            if (!_faulted && OptimizerCache.ConfigLoaded && OptimizerCache.OptimizeLuminanceIdleOverhead && _getMetaballTypes != null)
            {
                if (Main.gameMenu)
                    return;

                try
                {
                    List<TMetaballType> types = _getMetaballTypes();
                    if (types == null || types.Count == 0)
                        return;

                    bool any = false;
                    int count = types.Count;
                    for (int i = 0; i < count; i++)
                    {
                        TMetaballType mt = types[i];
                        if (mt != null && _getShouldRender(mt))
                        {
                            any = true;
                            break;
                        }
                    }

                    if (!any)
                        return;
                }
                catch (Exception ex)
                {
                    _faulted = true;
                    PatchHealthRegistry.RecordRuntimeTrip("Luminance.MetaballPrepare", "Luminance", ex.Message,
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }
            }

            orig(self);
        }
    }
}
