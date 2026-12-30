using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Weak-referenced InnoVault (v1.9.101 - v1.9.107+) backend &amp; particle optimizer
    /// (zero overlap with MobilePerfSuite's ItemRebuildLoader / TileRebuildLoader.PreDraw ILHooks):
    /// - Pre-filtered, zero-closure RenderHandleLoader.DrawBatch (both legacy 2-arg v1.9.101 and
    ///   v1.9.106+/v1.9.107 6-arg PlayerDrawPass pipeline) &amp; FilterManager_EndCapture dispatch
    ///   (cuts ~87% empty virtual calls, skips empty stages before GetRenderTargets(), and skips
    ///   ActorRender when 0 Actors are active while preserving all upstream error recovery &amp; pass checks).
    /// - Pre-filtered RenderHandleSystem.PostUpdateEverything dispatch (runs only the ~36 handles
    ///   overriding UpdateBySystem while preserving exact index and ignoreBug countdown).
    /// - Direct ActorRender fallback skip if DrawBatch signature ever changes in a future InnoVault update.
    /// - Skips TileRebuildLoader.On_TileDrawing_DrawHook's 2 empty SpriteBatch End/Begin GPU flushes
    ///   when no TileProcessors are active and HookPreTileDraw is empty.
    /// - Spawn-time cap on PRTLoader.AddParticle plus scoped Overhaul sword-swing throttling
    ///   (only applies density stride while CwrMeleeSwingScopeDepth > 0 per EffectiveOverhaulSwordFx,
    ///   leaving boss/magic/world particles at full ParticleProfile fidelity and auto-exempting
    ///   ShouldKillWhenOffScreen == false types).
    /// - Safe BasePRT.Kill() cap trimmer on PRTLoader.PRT_InGame_World_Inds tied to Particle Profile
    ///   (always skips ShouldKillWhenOffScreen == false so cutscenes/talismans/beams stay intact).
    /// </summary>
    public class InnoVaultOptimizerSystem : ModSystem
    {
        private static readonly List<IDisposable> _ownedHooks = new();
        private static Action _clearRenderBridge;
        private static Action _resetRenderBridge;
        private static Action _clearPrtSpawnBridge;
        private static Action _resetPrtSpawnBridge;
        private static IInnoVaultParticleKiller _prtKiller;

        // TileRebuildLoader.On_TileDrawing_DrawHook empty-flush guard
        private static Func<bool> _canRunTileProcessors;
        private static Func<int> _getPreTileDrawHookCount;
        private static bool _tileDrawGuardFaulted;

        // Direct ActorRender zero-actor fallback (if DrawBatch signature changes in a future update)
        private static bool _drawBatchHooked;
        private static Func<int> _directGetActiveActorCount;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("InnoVault");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (!ModLoader.TryGetMod("InnoVault", out Mod innoVault) || innoVault.Code == null)
                return;

            Assembly ivAsm = innoVault.Code;

            _drawBatchHooked = false;
            bool rhOk = SetupRenderHandleOptimization(ivAsm);
            int directActorHooks = _drawBatchHooked ? 0 : SetupDirectActorRenderSkip(ivAsm);
            bool tileFlushYielded = OptimizerCache.ShouldYieldMobilePerfInnoVaultTileFlush;
            bool tileFlushOk = false;
            if (tileFlushYielded)
            {
                OptimizerCache.RecordMobilePerfAbort("InnoVaultTileRebuildEmptyFlush");
                PatchHealthRegistry.RecordYielded("InnoVault.TileFlush", "InnoVault", "MobilePerfSuite");
            }
            else
            {
                tileFlushOk = SetupTileRebuildFlushGuard(ivAsm);
                if (tileFlushOk)
                    PatchHealthRegistry.RecordActive("InnoVault.TileFlush", "InnoVault", 1);
            }
            bool prtOk = SetupPrtTrimmer(ivAsm);
            int prtSpawnHooks = SetupPrtSpawnGate(ivAsm);
            if (prtSpawnHooks > 0)
                PatchHealthRegistry.RecordActive("InnoVault.PrtGate", "InnoVault", prtSpawnHooks);

            if (rhOk || directActorHooks > 0 || tileFlushOk || tileFlushYielded || prtOk || prtSpawnHooks > 0)
            {
                string tileFlushState = tileFlushYielded ? "yielded(MobilePerfSuite)" : tileFlushOk.ToString();
                Mod.Logger.Info(
                    $"InnoVaultOpt: active (renderHandleDispatch={rhOk}, drawBatchHooked={_drawBatchHooked}, directActorSkip={directActorHooks}, emptyTileFlushSkip={tileFlushState}, safePrtTrim={prtOk}, prtSpawnHooks={prtSpawnHooks}).");
            }
        }

        private bool SetupRenderHandleOptimization(Assembly ivAsm)
        {
            using var group = new AtomicPatchGroup();
            try
            {
                Type loaderType = ivAsm.GetType("InnoVault.RenderHandles.RenderHandleLoader");
                Type handleType = ivAsm.GetType("InnoVault.RenderHandles.RenderHandle");
                if (loaderType == null || handleType == null)
                {
                    group.Rollback("InnoVault.RenderHandle", "InnoVault", "RenderHandleLoader/RenderHandle not found", Mod);
                    return false;
                }

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                Type actionOfHandle = typeof(Action<>).MakeGenericType(handleType);
                Type listOfHandle = typeof(List<>).MakeGenericType(handleType);
                MethodInfo drawBatchLegacy = loaderType.GetMethod("DrawBatch", sFlags, null, new[] { typeof(string), actionOfHandle }, null);

                // InnoVault v1.9.106+ / v1.9.107 6-arg DrawBatch(string, bool, PlayerDrawPass, List<RenderHandle>, bool, Action<RenderHandle>)
                MethodInfo drawBatchV2 = null;
                Type drawBatchV2PassType = null;
                if (drawBatchLegacy == null)
                {
                    MethodInfo[] allStatic = loaderType.GetMethods(sFlags);
                    for (int i = 0; i < allStatic.Length; i++)
                    {
                        MethodInfo m = allStatic[i];
                        if (m.Name != "DrawBatch" || m.ReturnType != typeof(void))
                            continue;
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length == 6 &&
                            ps[0].ParameterType == typeof(string) &&
                            ps[1].ParameterType == typeof(bool) &&
                            ps[3].ParameterType == listOfHandle &&
                            ps[4].ParameterType == typeof(bool) &&
                            ps[5].ParameterType == actionOfHandle)
                        {
                            drawBatchV2 = m;
                            drawBatchV2PassType = ps[2].ParameterType;
                            break;
                        }
                    }
                }

                MethodInfo endCapture = loaderType.GetMethod(
                    "FilterManager_EndCapture",
                    sFlags,
                    null,
                    new[]
                    {
                        typeof(On_FilterManager.orig_EndCapture),
                        typeof(FilterManager),
                        typeof(RenderTarget2D),
                        typeof(RenderTarget2D),
                        typeof(RenderTarget2D),
                        typeof(Color)
                    },
                    null);

                if (drawBatchLegacy == null && drawBatchV2 == null && endCapture == null)
                {
                    group.Rollback("InnoVault.RenderHandle", "InnoVault", "DrawBatch & FilterManager_EndCapture not found", Mod);
                    return false;
                }

                Type bridgeType = typeof(InnoVaultRenderHandleBridge<>).MakeGenericType(handleType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo resetMethod = bridgeType.GetMethod("ResetCache", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawBatch = bridgeType.GetMethod("OnDrawBatch", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onEndCapture = bridgeType.GetMethod("OnFilterManagerEndCapture", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onSystemUpdate = bridgeType.GetMethod("OnRenderHandleSystemPostUpdate", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null)
                    return false;

                bool initialized = (bool)initMethod.Invoke(null, new object[] { ivAsm, loaderType });
                if (!initialized)
                {
                    group.Rollback("InnoVault.RenderHandle", "InnoVault", "RenderHandle bridge init failed", Mod);
                    return false;
                }

                string modeLabel = "EndCapture";
                if (drawBatchLegacy != null && drawBatchLegacy.ReturnType == typeof(void) && onDrawBatch != null)
                {
                    Type origType = typeof(Action<,>).MakeGenericType(typeof(string), actionOfHandle);
                    Type hookType = typeof(Action<,,>).MakeGenericType(origType, typeof(string), actionOfHandle);
                    Delegate hookDel = Delegate.CreateDelegate(hookType, onDrawBatch);
                    group.Add(new Hook(drawBatchLegacy, hookDel));
                    _drawBatchHooked = true;
                    modeLabel = "v1.9.101 DrawBatch";
                }
                else if (drawBatchV2 != null && drawBatchV2PassType != null)
                {
                    Type v2BridgeType = typeof(InnoVaultDrawBatchV2Bridge<,>).MakeGenericType(handleType, drawBatchV2PassType);
                    MethodInfo onDrawBatchV2 = v2BridgeType.GetMethod("OnDrawBatchV2", BindingFlags.Static | BindingFlags.Public);
                    if (onDrawBatchV2 != null)
                    {
                        Type origType = typeof(Action<,,,,,>).MakeGenericType(
                            typeof(string), typeof(bool), drawBatchV2PassType, listOfHandle, typeof(bool), actionOfHandle);
                        Type hookType = typeof(Action<,,,,,,>).MakeGenericType(
                            origType, typeof(string), typeof(bool), drawBatchV2PassType, listOfHandle, typeof(bool), actionOfHandle);
                        Delegate hookDel = Delegate.CreateDelegate(hookType, onDrawBatchV2);
                        group.Add(new Hook(drawBatchV2, hookDel));
                        _drawBatchHooked = true;
                        modeLabel = "v1.9.106+ DrawBatch";
                    }
                }

                if (endCapture != null && endCapture.ReturnType == typeof(void) && onEndCapture != null)
                {
                    Delegate hookDel = Delegate.CreateDelegate(
                        typeof(Action<Action<On_FilterManager.orig_EndCapture, FilterManager, RenderTarget2D, RenderTarget2D, RenderTarget2D, Color>, On_FilterManager.orig_EndCapture, FilterManager, RenderTarget2D, RenderTarget2D, RenderTarget2D, Color>),
                        onEndCapture);
                    group.Add(new Hook(endCapture, hookDel));
                }

                Type rhSysType = ivAsm.GetType("InnoVault.RenderHandles.RenderHandleSystem");
                MethodInfo sysPostUpdate = rhSysType?.GetMethod(
                    "PostUpdateEverything",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    null,
                    Type.EmptyTypes,
                    null);
                if (sysPostUpdate != null && sysPostUpdate.ReturnType == typeof(void) && onSystemUpdate != null)
                {
                    Delegate hookDel = Delegate.CreateDelegate(typeof(Action<Action<object>, object>), onSystemUpdate);
                    group.Add(new Hook(sysPostUpdate, hookDel));
                }

                if (group.Count == 0)
                {
                    clearMethod?.Invoke(null, null);
                    group.Rollback("InnoVault.RenderHandle", "InnoVault", "no RenderHandle hooks attached", Mod);
                    return false;
                }

                if (clearMethod != null)
                    _clearRenderBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);
                if (resetMethod != null)
                    _resetRenderBridge = (Action)Delegate.CreateDelegate(typeof(Action), resetMethod);

                group.Commit("InnoVault.RenderHandle", "InnoVault", _ownedHooks, modeLabel);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InnoVaultOpt RenderHandle optimization skipped: {ex.Message}");
                try { _clearRenderBridge?.Invoke(); } catch { }
                _clearRenderBridge = null;
                _resetRenderBridge = null;
                group.Rollback("InnoVault.RenderHandle", "InnoVault", ex.Message, Mod);
                return false;
            }
        }

        private int SetupDirectActorRenderSkip(Assembly ivAsm)
        {
            int hooked = 0;
            try
            {
                Type actorRenderType = ivAsm.GetType("InnoVault.Actors.ActorRender");
                Type actorLoaderType = ivAsm.GetType("InnoVault.Actors.ActorLoader");
                if (actorRenderType == null || actorLoaderType == null)
                    return 0;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

                MethodInfo getActiveCount = actorLoaderType.GetMethod("GetActiveActorCount", sFlags, null, Type.EmptyTypes, null);
                if (getActiveCount == null || getActiveCount.ReturnType != typeof(int))
                    return 0;

                _directGetActiveActorCount = (Func<int>)Delegate.CreateDelegate(typeof(Func<int>), getActiveCount);

                Type[] drawSig = { typeof(SpriteBatch), typeof(GraphicsDevice), typeof(RenderTarget2D) };
                string[] stages =
                {
                    "DrawBeforeTiles",
                    "DrawAfterTiles",
                    "DrawBeforePlayers",
                    "DrawAfterPlayers",
                    "DrawBeforeInfernoRings"
                };

                for (int i = 0; i < stages.Length; i++)
                {
                    MethodInfo m = actorRenderType.GetMethod(stages[i], iDecl, null, drawSig, null);
                    if (m != null && m.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(
                            m,
                            (Action<Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D>, object, SpriteBatch, GraphicsDevice, RenderTarget2D>)OnDirectActorRenderDraw);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InnoVaultOpt direct ActorRender skip failed: {ex.Message}");
                _directGetActiveActorCount = null;
            }

            return hooked;
        }

        private static void OnDirectActorRenderDraw(
            Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig,
            object self,
            SpriteBatch sb,
            GraphicsDevice gd,
            RenderTarget2D screenSwap)
        {
            Func<int> getCount = _directGetActiveActorCount;
            if (getCount != null && OptimizerCache.ConfigLoaded && getCount() == 0)
                return;

            orig(self, sb, gd, screenSwap);
        }

        private bool SetupTileRebuildFlushGuard(Assembly ivAsm)
        {
            try
            {
                Type tileLoaderType = ivAsm.GetType("InnoVault.GameSystem.TileRebuildLoader");
                Type tpLoaderType = ivAsm.GetType("InnoVault.TileProcessors.TileProcessorLoader");
                if (tileLoaderType == null || tpLoaderType == null)
                    return false;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                MethodInfo drawHook = tileLoaderType.GetMethod(
                    "On_TileDrawing_DrawHook",
                    sFlags,
                    null,
                    new[] { typeof(On_Main.orig_DoDraw_WallsAndBlacks), typeof(Main) },
                    null);
                if (drawHook == null || drawHook.ReturnType != typeof(void))
                    return false;

                MethodInfo canRunMethod = tpLoaderType.GetMethod("CanRunByWorld", sFlags, null, Type.EmptyTypes, null);
                if (canRunMethod == null || canRunMethod.ReturnType != typeof(bool))
                    return false;

                _canRunTileProcessors = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), canRunMethod);

                FieldInfo hookPreTileField = tileLoaderType.GetField("HookPreTileDraw", sFlags);
                if (hookPreTileField == null)
                    return false;

                FieldInfo cacheArrField = hookPreTileField.FieldType.GetField(
                    "hookInstanceCache",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (cacheArrField == null || !cacheArrField.FieldType.IsArray)
                    return false;

                MemberExpression cacheHolderExpr = Expression.Field(null, hookPreTileField);
                MemberExpression arrExpr = Expression.Field(cacheHolderExpr, cacheArrField);
                Expression countBody = Expression.Condition(
                    Expression.AndAlso(
                        Expression.NotEqual(cacheHolderExpr, Expression.Constant(null, hookPreTileField.FieldType)),
                        Expression.NotEqual(arrExpr, Expression.Constant(null, cacheArrField.FieldType))),
                    Expression.ArrayLength(arrExpr),
                    Expression.Constant(0));
                _getPreTileDrawHookCount = Expression.Lambda<Func<int>>(countBody).Compile(OptimizerCache.PreferInterpretedExpressions);
                _tileDrawGuardFaulted = false;

                MonoModHooks.Add(
                    drawHook,
                    (Action<Action<On_Main.orig_DoDraw_WallsAndBlacks, Main>, On_Main.orig_DoDraw_WallsAndBlacks, Main>)OnTileDrawingDrawHook);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InnoVaultOpt TileRebuildLoader empty-flush guard skipped: {ex.Message}");
                _canRunTileProcessors = null;
                _getPreTileDrawHookCount = null;
                return false;
            }
        }

        private static void OnTileDrawingDrawHook(
            Action<On_Main.orig_DoDraw_WallsAndBlacks, Main> origHook,
            On_Main.orig_DoDraw_WallsAndBlacks origDoDraw,
            Main self)
        {
            bool skipHook = false;
            if (!_tileDrawGuardFaulted &&
                OptimizerCache.ConfigLoaded &&
                _canRunTileProcessors != null &&
                _getPreTileDrawHookCount != null)
            {
                try
                {
                    skipHook = Main.gameMenu || (!_canRunTileProcessors() && _getPreTileDrawHookCount() == 0);
                }
                catch (Exception ex)
                {
                    _tileDrawGuardFaulted = true;
                    PatchHealthRegistry.RecordRuntimeTrip("InnoVault.TileFlush", "InnoVault", ex.Message,
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }
            }

            if (skipHook)
            {
                origDoDraw(self);
                return;
            }

            origHook(origDoDraw, self);
        }

        private bool SetupPrtTrimmer(Assembly ivAsm)
        {
            try
            {
                Type prtLoaderType = ivAsm.GetType("InnoVault.PRT.PRTLoader");
                if (prtLoaderType == null)
                    return false;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo indsField = prtLoaderType.GetField("PRT_InGame_World_Inds", sFlags);
                if (indsField == null ||
                    !indsField.FieldType.IsGenericType ||
                    indsField.FieldType.GetGenericTypeDefinition() != typeof(List<>))
                {
                    return false;
                }

                Type prtType = indsField.FieldType.GetGenericArguments()[0];
                Type killerType = typeof(SafeInnoVaultParticleKiller<>).MakeGenericType(prtType);
                _prtKiller = (IInnoVaultParticleKiller)Activator.CreateInstance(killerType, indsField);
                return _prtKiller != null;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InnoVaultOpt PRT trimmer skipped: {ex.Message}");
                _prtKiller = null;
                return false;
            }
        }

        private int SetupPrtSpawnGate(Assembly ivAsm)
        {
            try
            {
                Type prtLoaderType = ivAsm.GetType("InnoVault.PRT.PRTLoader");
                if (prtLoaderType == null)
                    return 0;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo indsField = prtLoaderType.GetField("PRT_InGame_World_Inds", sFlags);
                if (indsField == null ||
                    !indsField.FieldType.IsGenericType ||
                    indsField.FieldType.GetGenericTypeDefinition() != typeof(List<>))
                {
                    return 0;
                }

                Type prtType = indsField.FieldType.GetGenericArguments()[0];
                MethodInfo add1 = prtLoaderType.GetMethod("AddParticle", sFlags, null, new[] { prtType }, null);
                MethodInfo add2 = prtLoaderType.GetMethod("AddParticle", sFlags, null, new[] { prtType, typeof(bool) }, null);
                if (add1 == null && add2 == null)
                    return 0;

                Type bridgeType = typeof(InnoVaultPrtSpawnBridge<>).MakeGenericType(prtType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo resetMethod = bridgeType.GetMethod("Reset", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onAdd1 = bridgeType.GetMethod("OnAddParticle1", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onAdd2 = bridgeType.GetMethod("OnAddParticle2", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || !(bool)initMethod.Invoke(null, new object[] { indsField }))
                    return 0;

                if (clearMethod != null)
                    _clearPrtSpawnBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);
                if (resetMethod != null)
                    _resetPrtSpawnBridge = (Action)Delegate.CreateDelegate(typeof(Action), resetMethod);

                int hooked = 0;

                if (add1 != null && add1.ReturnType == typeof(void) && onAdd1 != null)
                {
                    Type origType = typeof(Action<>).MakeGenericType(prtType);
                    Type hookType = typeof(Action<,>).MakeGenericType(origType, prtType);
                    MonoModHooks.Add(add1, Delegate.CreateDelegate(hookType, onAdd1));
                    hooked++;
                }

                if (add2 != null && add2.ReturnType == typeof(void) && onAdd2 != null)
                {
                    Type origType = typeof(Action<,>).MakeGenericType(prtType, typeof(bool));
                    Type hookType = typeof(Action<,,>).MakeGenericType(origType, prtType, typeof(bool));
                    MonoModHooks.Add(add2, Delegate.CreateDelegate(hookType, onAdd2));
                    hooked++;
                }

                if (hooked == 0)
                {
                    try { _clearPrtSpawnBridge?.Invoke(); } catch { }
                    _clearPrtSpawnBridge = null;
                    _resetPrtSpawnBridge = null;
                    return 0;
                }

                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InnoVaultOpt PRT spawn gate skipped: {ex.Message}");
                try { _clearPrtSpawnBridge?.Invoke(); } catch { }
                _clearPrtSpawnBridge = null;
                _resetPrtSpawnBridge = null;
                return 0;
            }
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded || _prtKiller == null)
                return;

            if (OptimizerCache.ShouldBypassParticlesForCalmPC || OptimizerCache.IsMaximumParticles)
                return;

            uint tick = Main.GameUpdateCount;
            bool activeCombat = OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressActive || OptimizerCache.EffectiveIsUltraLow;
            uint period = OptimizerCache.AdaptiveStressActive ? 2u : (activeCombat ? 4u : 12u);

            if (tick % period == 3 % period)
            {
                int cap = OptimizerCache.GetEffectiveInnoVaultPrtCap();
                bool tightOffscreenCull = OptimizerCache.EffectiveIsUltraLow ||
                    OptimizerCache.AdaptiveStressHeavy ||
                    OptimizerCache.EffectiveParticleProfile == ParticleProfileMode.Least ||
                    OptimizerCache.EffectiveParticleProfile == ParticleProfileMode.Low;
                _prtKiller.TrimWithKill(
                    cap,
                    tightOffscreenCull,
                    OptimizerCache.DustMinX - 80f,
                    OptimizerCache.DustMaxX + 80f,
                    OptimizerCache.DustMinY - 80f,
                    OptimizerCache.DustMaxY + 80f);
            }
        }

        public override void OnWorldLoad()
        {
            try { _resetRenderBridge?.Invoke(); } catch { }
            try { _resetPrtSpawnBridge?.Invoke(); } catch { }
        }

        public override void OnWorldUnload()
        {
            try { _resetRenderBridge?.Invoke(); } catch { }
            try { _resetPrtSpawnBridge?.Invoke(); } catch { }
        }

        public override void Unload()
        {
            for (int i = _ownedHooks.Count - 1; i >= 0; i--)
            {
                try { _ownedHooks[i]?.Dispose(); } catch { }
            }
            _ownedHooks.Clear();

            try { _clearRenderBridge?.Invoke(); } catch { }
            try { _clearPrtSpawnBridge?.Invoke(); } catch { }
            _clearRenderBridge = null;
            _resetRenderBridge = null;
            _clearPrtSpawnBridge = null;
            _resetPrtSpawnBridge = null;
            _prtKiller = null;
            _canRunTileProcessors = null;
            _getPreTileDrawHookCount = null;
            _tileDrawGuardFaulted = false;
            _drawBatchHooked = false;
            _directGetActiveActorCount = null;
        }
    }

    internal static class InnoVaultRenderHandleBridge<THandle> where THandle : class
    {
        private static readonly Type HandleBaseType = typeof(THandle);

        private static Func<List<THandle>> _getInstances;
        private static Action _ensureScreenSwap;
        private static Func<RenderTarget2D> _getScreenSwap;

        private static Func<THandle, int> _getIgnoreBug;
        private static Action<THandle, int> _setIgnoreBug;
        private static Action<THandle> _incErrorCount;

        private static Action<THandle, FilterManager, RenderTarget2D, RenderTarget2D, RenderTarget2D> _setEndCaptureContext;
        private static Action<THandle, SpriteBatch, GraphicsDevice, RenderTarget2D> _invokeEndCapture;
        private static Action<THandle, SpriteBatch, GraphicsDevice, RenderTarget2D> _invokePostEndCapture;
        private static Action<THandle, int> _invokeUpdateBySystem;

        // ActorRender zero-actor fast skip (saves 7 empty SpriteBatch flushes/frame)
        private static Type _actorRenderType;
        private static THandle _actorRenderInstance;
        private static Func<int> _getActiveActorCount;
        private static uint _lastActorCheckTick = uint.MaxValue;
        private static bool _cachedSkipActorRender;

        // Per-stage filtered RenderHandle caches
        private static readonly Dictionary<string, MethodInfo> StageMethodMap = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, THandle[]> StageHandleCache = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, List<THandle>> StageListWithActor = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, List<THandle>> StageListWithoutActor = new(StringComparer.Ordinal);
        private static readonly HashSet<string> UnknownStages = new(StringComparer.Ordinal);

        private static List<THandle> _cachedListRef;
        private static int _cachedListCount = -1;
        private static THandle[] _endCaptureHandles = Array.Empty<THandle>();
        private static THandle[] _postEndCaptureHandles = Array.Empty<THandle>();
        private static THandle[] _endCaptureContextHandles = Array.Empty<THandle>();
        private static THandle[] _updateHandles = Array.Empty<THandle>();
        private static int[] _updateHandleIndices = Array.Empty<int>();
        private static bool _anyIgnoreBugPending = true;
        private static bool _faulted;

        public static bool Initialize(Assembly ivAsm, Type loaderType)
        {
            try
            {
                const BindingFlags sDecl = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                // Use DeclaredOnly first because RenderHandle hides VaultType<RenderHandle>.Instances with 'new'
                PropertyInfo instProp = HandleBaseType.GetProperty("Instances", sDecl)
                    ?? HandleBaseType.GetProperty("Instances", sFlags);
                if (instProp == null || instProp.PropertyType != typeof(List<THandle>))
                    return false;

                _getInstances = Expression.Lambda<Func<List<THandle>>>(Expression.Property(null, instProp))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MethodInfo ensureMethod = loaderType.GetMethod("EnsureScreenSwap", sFlags, null, Type.EmptyTypes, null);
                PropertyInfo swapProp = loaderType.GetProperty("ScreenSwap", sFlags);
                if (ensureMethod == null || swapProp == null || swapProp.PropertyType != typeof(RenderTarget2D))
                    return false;

                _ensureScreenSwap = (Action)Delegate.CreateDelegate(typeof(Action), ensureMethod);
                _getScreenSwap = Expression.Lambda<Func<RenderTarget2D>>(Expression.Property(null, swapProp))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                FieldInfo ignoreBugField = FindFieldInHierarchy(HandleBaseType, "ignoreBug");
                FieldInfo errorCountField = FindFieldInHierarchy(HandleBaseType, "errorCount");
                if (ignoreBugField == null || errorCountField == null ||
                    ignoreBugField.FieldType != typeof(int) || errorCountField.FieldType != typeof(int))
                {
                    return false;
                }

                ParameterExpression hParam = Expression.Parameter(HandleBaseType, "h");
                ParameterExpression intParam = Expression.Parameter(typeof(int), "v");
                _getIgnoreBug = Expression.Lambda<Func<THandle, int>>(Expression.Field(hParam, ignoreBugField), hParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _setIgnoreBug = Expression.Lambda<Action<THandle, int>>(
                    Expression.Assign(Expression.Field(hParam, ignoreBugField), intParam), hParam, intParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _incErrorCount = Expression.Lambda<Action<THandle>>(
                    Expression.PostIncrementAssign(Expression.Field(hParam, errorCountField)), hParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                // EndCapture context & direct virtual call delegates
                FieldInfo fmField = HandleBaseType.GetField("filterManager", iFlags);
                FieldInfo ftField = HandleBaseType.GetField("finalTexture", iFlags);
                FieldInfo st1Field = HandleBaseType.GetField("screenTarget1", iFlags);
                FieldInfo st2Field = HandleBaseType.GetField("screenTarget2", iFlags);
                MethodInfo endCapMethod = HandleBaseType.GetMethod(
                    "EndCaptureDraw", iFlags, null, new[] { typeof(SpriteBatch), typeof(GraphicsDevice), typeof(RenderTarget2D) }, null);
                MethodInfo postEndCapMethod = HandleBaseType.GetMethod(
                    "PostEndCaptureDraw", iFlags, null, new[] { typeof(SpriteBatch), typeof(GraphicsDevice), typeof(RenderTarget2D) }, null);

                if (fmField != null && ftField != null && st1Field != null && st2Field != null &&
                    endCapMethod != null && postEndCapMethod != null)
                {
                    ParameterExpression fmP = Expression.Parameter(typeof(FilterManager), "fm");
                    ParameterExpression ftP = Expression.Parameter(typeof(RenderTarget2D), "ft");
                    ParameterExpression st1P = Expression.Parameter(typeof(RenderTarget2D), "st1");
                    ParameterExpression st2P = Expression.Parameter(typeof(RenderTarget2D), "st2");
                    BlockExpression ctxBlock = Expression.Block(
                        typeof(void),
                        Expression.Assign(Expression.Field(hParam, fmField), fmP),
                        Expression.Assign(Expression.Field(hParam, ftField), ftP),
                        Expression.Assign(Expression.Field(hParam, st1Field), st1P),
                        Expression.Assign(Expression.Field(hParam, st2Field), st2P));
                    _setEndCaptureContext = Expression.Lambda<Action<THandle, FilterManager, RenderTarget2D, RenderTarget2D, RenderTarget2D>>(
                        ctxBlock, hParam, fmP, ftP, st1P, st2P).Compile(OptimizerCache.PreferInterpretedExpressions);

                    ParameterExpression sbP = Expression.Parameter(typeof(SpriteBatch), "sb");
                    ParameterExpression gdP = Expression.Parameter(typeof(GraphicsDevice), "gd");
                    ParameterExpression swP = Expression.Parameter(typeof(RenderTarget2D), "sw");
                    _invokeEndCapture = Expression.Lambda<Action<THandle, SpriteBatch, GraphicsDevice, RenderTarget2D>>(
                        Expression.Call(hParam, endCapMethod, sbP, gdP, swP), hParam, sbP, gdP, swP)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    _invokePostEndCapture = Expression.Lambda<Action<THandle, SpriteBatch, GraphicsDevice, RenderTarget2D>>(
                        Expression.Call(hParam, postEndCapMethod, sbP, gdP, swP), hParam, sbP, gdP, swP)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                MethodInfo updBySysMethod = HandleBaseType.GetMethod("UpdateBySystem", iFlags, null, new[] { typeof(int) }, null);
                if (updBySysMethod != null && updBySysMethod.ReturnType == typeof(void))
                {
                    ParameterExpression idxP = Expression.Parameter(typeof(int), "idx");
                    _invokeUpdateBySystem = Expression.Lambda<Action<THandle, int>>(
                        Expression.Call(hParam, updBySysMethod, idxP), hParam, idxP)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                // Bind ActorRender + ActorLoader.GetActiveActorCount() for zero-actor fast skip
                _actorRenderType = ivAsm.GetType("InnoVault.Actors.ActorRender");
                Type actorLoaderType = ivAsm.GetType("InnoVault.Actors.ActorLoader");
                MethodInfo getActorCount = actorLoaderType?.GetMethod("GetActiveActorCount", sFlags, null, Type.EmptyTypes, null);
                if (_actorRenderType != null && getActorCount != null && getActorCount.ReturnType == typeof(int))
                    _getActiveActorCount = (Func<int>)Delegate.CreateDelegate(typeof(Func<int>), getActorCount);

                // Populate verified stage -> virtual method mapping (v1.9.101 + dynamic discovery for v1.9.106+/v1.9.107)
                StageMethodMap.Clear();
                StageHandleCache.Clear();
                StageListWithActor.Clear();
                StageListWithoutActor.Clear();
                UnknownStages.Clear();

                Type[] stdSig = { typeof(SpriteBatch), typeof(GraphicsDevice), typeof(RenderTarget2D) };
                RegisterKnownStage("DrawBeforeTiles", "DrawBeforeTiles", stdSig, iFlags);
                RegisterKnownStage("DrawAfterTiles", "DrawAfterTiles", stdSig, iFlags);
                RegisterKnownStage("DrawNPCsOverTiles", "DrawNPCsOverTiles", stdSig, iFlags);
                RegisterKnownStage("DrawBeforePlayers", "DrawBeforePlayers", stdSig, iFlags);
                RegisterKnownStage("DrawAfterPlayers", "DrawAfterPlayers", stdSig, iFlags);
                RegisterKnownStage("DrawBeforeInfernoRings", "DrawBeforeInfernoRings", stdSig, iFlags);
                RegisterKnownStage("DrawAfterEntities", "DrawAfterEntities", stdSig, iFlags);
                RegisterKnownStage("OldEndEntityDraw", "EndEntityDraw", new[] { typeof(SpriteBatch), typeof(Main) }, iFlags);
                RegisterKnownStage("EndEntityDraw", "EndEntityDraw", new[] { typeof(SpriteBatch), typeof(Main), typeof(GraphicsDevice), typeof(RenderTarget2D) }, iFlags);

                _cachedListRef = null;
                _cachedListCount = -1;
                _faulted = false;
                return true;
            }
            catch
            {
                Clear();
                return false;
            }
        }

        private static void RegisterKnownStage(string stageKey, string methodName, Type[] sig, BindingFlags iFlags)
        {
            MethodInfo m = HandleBaseType.GetMethod(methodName, iFlags, null, sig, null);
            if (m != null && m.IsVirtual)
                StageMethodMap[stageKey] = m;
        }

        private static FieldInfo FindFieldInHierarchy(Type t, string name)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                FieldInfo fi = cur.GetField(name, flags);
                if (fi != null)
                    return fi;
            }
            return null;
        }

        public static void ResetCache()
        {
            _cachedListRef = null;
            _cachedListCount = -1;
            _actorRenderInstance = null;
            _lastActorCheckTick = uint.MaxValue;
            _cachedSkipActorRender = false;
            StageHandleCache.Clear();
            StageListWithActor.Clear();
            StageListWithoutActor.Clear();
            _endCaptureHandles = Array.Empty<THandle>();
            _postEndCaptureHandles = Array.Empty<THandle>();
            _endCaptureContextHandles = Array.Empty<THandle>();
            _updateHandles = Array.Empty<THandle>();
            _updateHandleIndices = Array.Empty<int>();
            _anyIgnoreBugPending = true;
        }

        public static void Clear()
        {
            ResetCache();
            StageMethodMap.Clear();
            UnknownStages.Clear();
            _getInstances = null;
            _ensureScreenSwap = null;
            _getScreenSwap = null;
            _getIgnoreBug = null;
            _setIgnoreBug = null;
            _incErrorCount = null;
            _setEndCaptureContext = null;
            _invokeEndCapture = null;
            _invokePostEndCapture = null;
            _invokeUpdateBySystem = null;
            _actorRenderType = null;
            _actorRenderInstance = null;
            _getActiveActorCount = null;
            _faulted = false;
        }

        private static bool HasOverride(Type concreteType, MethodInfo baseMethod)
        {
            if (concreteType == null || baseMethod == null)
                return false;

            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            ParameterInfo[] ps = baseMethod.GetParameters();
            Type[] sig = new Type[ps.Length];
            for (int i = 0; i < ps.Length; i++)
                sig[i] = ps[i].ParameterType;

            MethodInfo m = concreteType.GetMethod(baseMethod.Name, iFlags, null, sig, null);
            return m != null && m.DeclaringType != HandleBaseType;
        }

        private static void EnsureCacheValid(List<THandle> instances)
        {
            int count = instances.Count;
            if (ReferenceEquals(instances, _cachedListRef) && count == _cachedListCount)
                return;

            _cachedListRef = instances;
            _cachedListCount = count;
            _actorRenderInstance = null;
            StageHandleCache.Clear();
            StageListWithActor.Clear();
            StageListWithoutActor.Clear();

            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type[] stdSig = { typeof(SpriteBatch), typeof(GraphicsDevice), typeof(RenderTarget2D) };
            MethodInfo endCapBase = HandleBaseType.GetMethod("EndCaptureDraw", iFlags, null, stdSig, null);
            MethodInfo postEndCapBase = HandleBaseType.GetMethod("PostEndCaptureDraw", iFlags, null, stdSig, null);
            MethodInfo updSysBase = HandleBaseType.GetMethod("UpdateBySystem", iFlags, null, new[] { typeof(int) }, null);

            var ecList = new List<THandle>(48);
            var pecList = new List<THandle>(8);
            var ctxSet = new HashSet<THandle>();
            var updList = new List<THandle>(40);
            var updIdxList = new List<int>(40);

            for (int i = 0; i < count; i++)
            {
                THandle h = instances[i];
                if (h == null)
                    continue;

                Type ct = h.GetType();
                if (_actorRenderType != null && ct == _actorRenderType)
                    _actorRenderInstance = h;
                if (endCapBase != null && HasOverride(ct, endCapBase))
                {
                    ecList.Add(h);
                    ctxSet.Add(h);
                }
                if (postEndCapBase != null && HasOverride(ct, postEndCapBase))
                {
                    pecList.Add(h);
                    ctxSet.Add(h);
                }
                if (updSysBase != null && HasOverride(ct, updSysBase))
                {
                    updList.Add(h);
                    updIdxList.Add(i);
                }
            }

            _endCaptureHandles = ecList.ToArray();
            _postEndCaptureHandles = pecList.ToArray();
            var ctxArr = new THandle[ctxSet.Count];
            ctxSet.CopyTo(ctxArr);
            _endCaptureContextHandles = ctxArr;
            _updateHandles = updList.ToArray();
            _updateHandleIndices = updIdxList.ToArray();
            _anyIgnoreBugPending = true;
        }

        private static bool TryGetFilteredHandlesForStage(string stage, List<THandle> instances, out THandle[] filtered)
        {
            if (StageHandleCache.TryGetValue(stage, out filtered))
                return true;

            if (UnknownStages.Contains(stage))
                return false;

            if (!StageMethodMap.TryGetValue(stage, out MethodInfo baseMethod))
            {
                // Dynamic discovery for v1.9.106+ stages whose stage name matches a unique virtual method on RenderHandle
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                MethodInfo[] all = HandleBaseType.GetMethods(iFlags);
                MethodInfo match = null;
                int hits = 0;
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].IsVirtual && all[i].ReturnType == typeof(void) &&
                        string.Equals(all[i].Name, stage, StringComparison.Ordinal))
                    {
                        match = all[i];
                        hits++;
                    }
                }

                if (hits == 1 && match != null)
                {
                    baseMethod = match;
                    StageMethodMap[stage] = match;
                }
                else
                {
                    UnknownStages.Add(stage);
                    filtered = null;
                    return false;
                }
            }

            var list = new List<THandle>(16);
            int count = instances.Count;
            for (int i = 0; i < count; i++)
            {
                THandle h = instances[i];
                if (h != null && HasOverride(h.GetType(), baseMethod))
                    list.Add(h);
            }

            filtered = list.ToArray();
            StageHandleCache[stage] = filtered;
            return true;
        }

        public static void OnDrawBatch(
            Action<string, Action<THandle>> orig,
            string stage,
            Action<THandle> drawAction)
        {
            if (_faulted || !OptimizerCache.ConfigLoaded || _getInstances == null || string.IsNullOrEmpty(stage) || drawAction == null)
            {
                orig(stage, drawAction);
                return;
            }

            bool fallbackToOrig = false;
            try
            {
                List<THandle> instances = _getInstances();
                if (instances == null || instances.Count == 0)
                    return;

                EnsureCacheValid(instances);

                if (!TryGetFilteredHandlesForStage(stage, instances, out THandle[] handles))
                {
                    _anyIgnoreBugPending = true;
                    fallbackToOrig = true;
                }
                else
                {
                    int len = handles.Length;
                    if (len == 0)
                        return;

                    bool skipActorRender = false;
                    THandle actorInst = _actorRenderInstance;
                    if (actorInst != null && _getActiveActorCount != null)
                    {
                        uint tick = Main.GameUpdateCount;
                        if (tick != _lastActorCheckTick)
                        {
                            _lastActorCheckTick = tick;
                            _cachedSkipActorRender = _getActiveActorCount() == 0;
                        }
                        skipActorRender = _cachedSkipActorRender;
                    }

                    for (int i = 0; i < len; i++)
                    {
                        THandle render = handles[i];
                        if (skipActorRender && ReferenceEquals(render, actorInst))
                            continue;

                        if (_getIgnoreBug(render) > 0)
                            continue;

                        try
                        {
                            drawAction(render);
                        }
                        catch (Exception ex)
                        {
                            _setIgnoreBug(render, 60);
                            _incErrorCount(render);
                            _anyIgnoreBugPending = true;
                            ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>()?.Logger.Warn(
                                $"InnoVault RenderHandle [{render}] stage [{stage}] failed: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("InnoVault.RenderHandle", "InnoVault", $"OnDrawBatch: {ex.Message}",
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                fallbackToOrig = true;
            }

            if (fallbackToOrig)
                orig(stage, drawAction);
        }

        public static bool TryResolveStageListForV2(string stage, List<THandle> instances, out List<THandle> filtered)
        {
            filtered = instances;
            if (_faulted || !OptimizerCache.ConfigLoaded || _getInstances == null ||
                string.IsNullOrEmpty(stage) || instances == null || instances.Count == 0)
            {
                return false;
            }

            List<THandle> liveInstances = _getInstances();
            if (!ReferenceEquals(instances, liveInstances))
                return false;

            try
            {
                EnsureCacheValid(instances);

                if (!StageListWithActor.TryGetValue(stage, out List<THandle> withActor))
                {
                    if (!TryGetFilteredHandlesForStage(stage, instances, out THandle[] handles))
                        return false;

                    withActor = new List<THandle>(handles.Length);
                    List<THandle> withoutActor = new List<THandle>(handles.Length);
                    THandle actorInst = _actorRenderInstance;
                    for (int i = 0; i < handles.Length; i++)
                    {
                        THandle h = handles[i];
                        withActor.Add(h);
                        if (actorInst == null || !ReferenceEquals(h, actorInst))
                            withoutActor.Add(h);
                    }

                    StageListWithActor[stage] = withActor;
                    StageListWithoutActor[stage] = withoutActor;
                }

                if (withActor.Count == 0)
                {
                    filtered = withActor;
                    return true;
                }

                if (_actorRenderInstance != null && _getActiveActorCount != null &&
                    StageListWithoutActor.TryGetValue(stage, out List<THandle> noActor) &&
                    noActor.Count != withActor.Count)
                {
                    uint tick = Main.GameUpdateCount;
                    if (tick != _lastActorCheckTick)
                    {
                        _lastActorCheckTick = tick;
                        _cachedSkipActorRender = _getActiveActorCount() == 0;
                    }
                    if (_cachedSkipActorRender)
                    {
                        filtered = noActor;
                        return true;
                    }
                }

                filtered = withActor;
                return true;
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("InnoVault.RenderHandle", "InnoVault", $"TryResolveStageListForV2: {ex.Message}",
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                filtered = instances;
                return false;
            }
        }

        public static void OnFilterManagerEndCapture(
            Action<On_FilterManager.orig_EndCapture, FilterManager, RenderTarget2D, RenderTarget2D, RenderTarget2D, Color> origHook,
            On_FilterManager.orig_EndCapture origEndCapture,
            FilterManager filterManager,
            RenderTarget2D finalTexture,
            RenderTarget2D screenTarget1,
            RenderTarget2D screenTarget2,
            Color clearColor)
        {
            if (_faulted ||
                !OptimizerCache.ConfigLoaded ||
                _getInstances == null ||
                _setEndCaptureContext == null ||
                _invokeEndCapture == null ||
                _invokePostEndCapture == null)
            {
                origHook(origEndCapture, filterManager, finalTexture, screenTarget1, screenTarget2, clearColor);
                return;
            }

            bool fallbackToOrigHook = false;
            try
            {
                List<THandle> instances = _getInstances();
                if (instances != null && instances.Count > 0)
                {
                    EnsureCacheValid(instances);

                    THandle[] ctxHandles = _endCaptureContextHandles;
                    THandle[] ecHandles = _endCaptureHandles;
                    THandle[] pecHandles = _postEndCaptureHandles;

                    if (ctxHandles.Length > 0)
                    {
                        _ensureScreenSwap();
                        RenderTarget2D swap = _getScreenSwap();
                        SpriteBatch sb = Main.spriteBatch;
                        GraphicsDevice gd = Main.instance.GraphicsDevice;

                        for (int i = 0; i < ctxHandles.Length; i++)
                            _setEndCaptureContext(ctxHandles[i], filterManager, finalTexture, screenTarget1, screenTarget2);

                        if (!Main.gameMenu)
                        {
                            for (int i = 0; i < ecHandles.Length; i++)
                            {
                                THandle render = ecHandles[i];
                                if (_getIgnoreBug(render) > 0)
                                    continue;

                                try
                                {
                                    _invokeEndCapture(render, sb, gd, swap);
                                }
                                catch (Exception ex)
                                {
                                    _setIgnoreBug(render, 60);
                                    _incErrorCount(render);
                                    _anyIgnoreBugPending = true;
                                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>()?.Logger.Warn(
                                        $"InnoVault RenderHandle [{render}] stage [EndCaptureDraw] failed: {ex.Message}");
                                }
                            }
                        }

                        for (int i = 0; i < pecHandles.Length; i++)
                        {
                            THandle render = pecHandles[i];
                            if (_getIgnoreBug(render) > 0)
                                continue;

                            try
                            {
                                _invokePostEndCapture(render, sb, gd, swap);
                            }
                            catch (Exception ex)
                            {
                                _setIgnoreBug(render, 60);
                                _incErrorCount(render);
                                _anyIgnoreBugPending = true;
                                ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>()?.Logger.Warn(
                                    $"InnoVault RenderHandle [{render}] stage [PostEndCaptureDraw] failed: {ex.Message}");
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("InnoVault.RenderHandle", "InnoVault", $"OnFilterManagerEndCapture: {ex.Message}",
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                fallbackToOrigHook = true;
            }

            if (fallbackToOrigHook)
                origHook(origEndCapture, filterManager, finalTexture, screenTarget1, screenTarget2, clearColor);
            else
                origEndCapture(filterManager, finalTexture, screenTarget1, screenTarget2, clearColor);
        }

        public static void OnRenderHandleSystemPostUpdate(Action<object> orig, object self)
        {
            if (_faulted || !OptimizerCache.ConfigLoaded || _getInstances == null || _invokeUpdateBySystem == null)
            {
                orig(self);
                return;
            }

            if (Main.dedServ)
                return;

            bool ranAnyHandle = false;
            try
            {
                List<THandle> instances = _getInstances();
                if (instances == null || instances.Count == 0)
                    return;

                EnsureCacheValid(instances);

                THandle[] updHandles = _updateHandles;
                int[] updIndices = _updateHandleIndices;
                int uLen = updHandles.Length;
                for (int i = 0; i < uLen; i++)
                {
                    try
                    {
                        _invokeUpdateBySystem(updHandles[i], updIndices[i]);
                        ranAnyHandle = true;
                    }
                    catch (Exception hEx)
                    {
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>()?.Logger.Warn(
                            $"InnoVaultRenderHandleBridge.UpdateBySystem handle #{i} threw: {hEx.Message}");
                    }
                }

                if (_anyIgnoreBugPending)
                {
                    bool anyStillPending = false;
                    int total = instances.Count;
                    for (int i = 0; i < total; i++)
                    {
                        THandle h = instances[i];
                        if (h == null)
                            continue;
                        int ib = _getIgnoreBug(h);
                        if (ib > 0)
                        {
                            int next = ib - 1;
                            _setIgnoreBug(h, next);
                            if (next > 0)
                                anyStillPending = true;
                        }
                    }
                    _anyIgnoreBugPending = anyStillPending;
                }
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("InnoVault.RenderHandle", "InnoVault", $"OnRenderHandleSystemPostUpdate: {ex.Message}",
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                if (!ranAnyHandle)
                    orig(self);
            }
        }
    }

    internal interface IInnoVaultParticleKiller
    {
        int TrimWithKill(int maxCount, bool cullOffscreen, float minX, float maxX, float minY, float maxY);
    }

    /// <summary>
    /// Safe BasePRT.Kill() trimmer on InnoVault.PRT.PRTLoader.PRT_InGame_World_Inds.
    /// Always skips particles with ShouldKillWhenOffScreen == false (protecting cutscenes,
    /// Kikasa talismans, Longinus, and Emblem of Dread) and lets PRTLoader.PostUpdateEverything
    /// return pooled CanPool instances cleanly with zero leaks.
    /// </summary>
    internal sealed class SafeInnoVaultParticleKiller<TPrt> : IInnoVaultParticleKiller where TPrt : class
    {
        private readonly Func<List<TPrt>> _getList;
        private readonly Func<TPrt, bool> _getActive;
        private readonly Func<TPrt, bool> _getShouldKillOffscreen;
        private readonly Func<TPrt, Vector2> _getPos;
        private readonly Action<TPrt> _kill;
        private bool _faulted;

        public SafeInnoVaultParticleKiller(FieldInfo listField)
        {
            try
            {
                Type pType = typeof(TPrt);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                FieldInfo activeField = pType.GetField("active", flags);
                FieldInfo offscreenField = pType.GetField("ShouldKillWhenOffScreen", flags);
                FieldInfo posField = pType.GetField("Position", flags);
                MethodInfo killMethod = pType.GetMethod("Kill", flags, null, Type.EmptyTypes, null);

                if (activeField == null || activeField.FieldType != typeof(bool))
                {
                    _faulted = true;
                    return;
                }

                _getList = Expression.Lambda<Func<List<TPrt>>>(Expression.Field(null, listField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression p = Expression.Parameter(pType, "p");
                _getActive = Expression.Lambda<Func<TPrt, bool>>(Expression.Field(p, activeField), p)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                if (offscreenField != null && offscreenField.FieldType == typeof(bool))
                {
                    _getShouldKillOffscreen = Expression.Lambda<Func<TPrt, bool>>(Expression.Field(p, offscreenField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (posField != null && posField.FieldType == typeof(Vector2))
                {
                    _getPos = Expression.Lambda<Func<TPrt, Vector2>>(Expression.Field(p, posField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (killMethod != null)
                {
                    _kill = Expression.Lambda<Action<TPrt>>(Expression.Call(p, killMethod), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }
                else
                {
                    _kill = Expression.Lambda<Action<TPrt>>(
                        Expression.Assign(Expression.Field(p, activeField), Expression.Constant(false)), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }
            }
            catch
            {
                _faulted = true;
            }
        }

        public int TrimWithKill(int maxCount, bool cullOffscreen, float minX, float maxX, float minY, float maxY)
        {
            if (_faulted)
                return 0;

            try
            {
                List<TPrt> list = _getList();
                if (list == null)
                    return 0;

                int count = list.Count;
                if (count == 0)
                    return 0;

                if (maxCount < 0)
                    maxCount = 0;

                if (!cullOffscreen && count <= maxCount)
                    return 0;

                int alive = 0;
                int killed = 0;

                for (int i = 0; i < count && i < list.Count; i++)
                {
                    TPrt prt = list[i];
                    if (prt == null || !_getActive(prt))
                        continue;

                    // Preserve particles explicitly marked ShouldKillWhenOffScreen = false (cutscenes, talismans, telegraphs)
                    bool expendable = _getShouldKillOffscreen == null || _getShouldKillOffscreen(prt);
                    if (expendable && cullOffscreen && _getPos != null)
                    {
                        Vector2 pos = _getPos(prt);
                        if ((pos.X != 0f || pos.Y != 0f) &&
                            (pos.X < minX || pos.X > maxX || pos.Y < minY || pos.Y > maxY))
                        {
                            _kill(prt);
                            killed++;
                            continue;
                        }
                    }

                    alive++;
                }

                int excess = alive - maxCount;
                if (excess > 0)
                {
                    for (int i = 0; i < count && i < list.Count && excess > 0; i++)
                    {
                        TPrt prt = list[i];
                        if (prt == null || !_getActive(prt))
                            continue;

                        if (_getShouldKillOffscreen != null && !_getShouldKillOffscreen(prt))
                            continue;

                        _kill(prt);
                        killed++;
                        excess--;
                    }
                }

                return killed;
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("InnoVault.ParticleTrim", "InnoVault", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return 0;
            }
        }
    }

    /// <summary>
    /// Spawn-time BasePRT cap &amp; scoped Overhaul sword-swing throttle on InnoVault.PRT.PRTLoader.AddParticle.
    /// - During Calamity Overhaul melee BaseHeldProj swings (CwrMeleeSwingScopeDepth > 0), applies
    ///   EffectiveOverhaulSwordFx throttling independently of ParticleProfile so players can keep full
    ///   boss/magic/world particles while toning down only sword animation spam.
    /// - Outside sword swings, never applies arbitrary density drops (enforces only ParticleProfile cap
    ///   and combat off-screen spawn culling).
    /// - Automatically discovers and permanently exempts any BasePRT subtype that sets
    ///   ShouldKillWhenOffScreen = false in SetProperty() (cutscenes, talismans, ambient wildlife).
    /// </summary>
    internal static class InnoVaultPrtSpawnBridge<TPrt> where TPrt : class
    {
        private static Func<List<TPrt>> _getList;
        private static Func<TPrt, bool> _getShouldKillOffscreen;
        private static Func<TPrt, Vector2> _getPos;

        private static readonly HashSet<Type> SeenTypes = new();
        private static readonly HashSet<Type> ProtectedTypes = new();
        private static uint _swordSpawnCounter;
        private static uint _nonSwordSpawnCounter;
        private static bool _faulted;
        private static bool _inAddParticle;

        public static bool Initialize(FieldInfo listField)
        {
            try
            {
                Type pType = typeof(TPrt);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                FieldInfo offscreenField = pType.GetField("ShouldKillWhenOffScreen", flags);
                FieldInfo posField = pType.GetField("Position", flags);

                _getList = Expression.Lambda<Func<List<TPrt>>>(Expression.Field(null, listField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression p = Expression.Parameter(pType, "p");
                if (offscreenField != null && offscreenField.FieldType == typeof(bool))
                {
                    _getShouldKillOffscreen = Expression.Lambda<Func<TPrt, bool>>(Expression.Field(p, offscreenField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }
                if (posField != null && posField.FieldType == typeof(Vector2))
                {
                    _getPos = Expression.Lambda<Func<TPrt, Vector2>>(Expression.Field(p, posField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                SeenTypes.Clear();
                ProtectedTypes.Clear();
                _swordSpawnCounter = 0;
                _nonSwordSpawnCounter = 0;
                _faulted = false;
                _inAddParticle = false;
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
            _swordSpawnCounter = 0;
            _nonSwordSpawnCounter = 0;
            _inAddParticle = false;
        }

        public static void Clear()
        {
            SeenTypes.Clear();
            ProtectedTypes.Clear();
            _getList = null;
            _getShouldKillOffscreen = null;
            _getPos = null;
            _swordSpawnCounter = 0;
            _nonSwordSpawnCounter = 0;
            _faulted = false;
            _inAddParticle = false;
        }

        private static bool ShouldDropSpawn(TPrt particle, bool willRunSetProperty, out bool trackFirstSeen)
        {
            trackFirstSeen = false;

            if (_faulted ||
                particle == null ||
                Main.dedServ ||
                Main.gameMenu ||
                !OptimizerCache.ConfigLoaded)
            {
                return false;
            }

            bool inSwordSwing = OptimizerCache.CwrMeleeSwingScopeDepth > 0;
            OverhaulSwordFxMode swordFx = inSwordSwing ? OptimizerCache.ActiveOverhaulSwordFx : OverhaulSwordFxMode.Vanilla;
            bool skipNormalCap = OptimizerCache.ShouldBypassParticlesForCalmPC ||
                OptimizerCache.IsMaximumParticles;

            if (swordFx == OverhaulSwordFxMode.Vanilla && skipNormalCap)
                return false;

            if (_getShouldKillOffscreen != null && !_getShouldKillOffscreen(particle))
                return false;

            Type pType = particle.GetType();
            if (ProtectedTypes.Contains(pType))
                return false;

            // Always allow the very first spawn of any unseen BasePRT subtype so SetProperty() runs
            // and we can auto-exempt types that set ShouldKillWhenOffScreen = false inside SetProperty().
            // If this call has setProperty == false, allow it without marking SeenTypes yet so we still
            // observe SetProperty() the first time it actually runs.
            if (!SeenTypes.Contains(pType))
            {
                if (willRunSetProperty)
                {
                    SeenTypes.Add(pType);
                    trackFirstSeen = true;
                }
                return false;
            }

            List<TPrt> list = _getList?.Invoke();

            // Path A: Scoped Calamity Overhaul melee sword-swing throttle (independent of ParticleProfile!)
            if (swordFx != OverhaulSwordFxMode.Vanilla)
            {
                uint n = unchecked(++_swordSpawnCounter);
                if (swordFx == OverhaulSwordFxMode.Minimal)
                {
                    bool ultraLow = OptimizerCache.EffectiveIsUltraLow;
                    if (ultraLow ? (n % 5u) != 0u : (n & 3u) != 0u)
                        return true;
                    int swordCap = ultraLow ? 24 : 36;
                    if (list != null && list.Count >= swordCap)
                        return true;
                }
                else if (swordFx == OverhaulSwordFxMode.Reduced)
                {
                    if ((n & 1u) != 0u)
                        return true;
                }
            }

            // Path B: Non-sword particles (Overhaul guns/magic/boss bursts)
            // Zero stride drops on Balanced/High/Maximum/Custom/Vanilla; low-tier stride on UltraLow/MaxFPS/Low/Least.
            if (skipNormalCap)
                return false;

            if (!inSwordSwing && !OptimizerCache.IsCustomParticles)
            {
                ParticleProfileMode pp = OptimizerCache.EffectiveParticleProfile;
                if (pp == ParticleProfileMode.Least)
                {
                    uint nn = unchecked(++_nonSwordSpawnCounter);
                    if ((nn % 3u) != 0u)
                        return true;
                }
                else if (pp == ParticleProfileMode.Low)
                {
                    uint nn = unchecked(++_nonSwordSpawnCounter);
                    if ((nn & 1u) != 0u)
                        return true;
                }
            }

            bool aggressive = OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressActive;
            if (aggressive && _getPos != null && OptimizerCache.DustMaxX > OptimizerCache.DustMinX)
            {
                Vector2 pos = _getPos(particle);
                if ((pos.X != 0f || pos.Y != 0f) &&
                    (pos.X < OptimizerCache.DustMinX - 100f || pos.X > OptimizerCache.DustMaxX + 100f ||
                     pos.Y < OptimizerCache.DustMinY - 100f || pos.Y > OptimizerCache.DustMaxY + 100f))
                {
                    return true;
                }
            }

            int cap = OptimizerCache.GetEffectiveInnoVaultPrtCap();
            if (list != null && list.Count >= cap)
                return true;

            return false;
        }

        public static void OnAddParticle1(Action<TPrt> orig, TPrt particle)
        {
            if (_inAddParticle)
            {
                orig(particle);
                return;
            }

            bool trackFirstSeen = false;
            try
            {
                if (ShouldDropSpawn(particle, true, out trackFirstSeen))
                    return;
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("InnoVault.PrtGate", "InnoVault", $"OnAddParticle1: {ex.Message}",
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
            }

            _inAddParticle = true;
            try
            {
                orig(particle);
            }
            finally
            {
                _inAddParticle = false;
            }

            if (trackFirstSeen && particle != null && _getShouldKillOffscreen != null)
            {
                try
                {
                    if (!_getShouldKillOffscreen(particle))
                        ProtectedTypes.Add(particle.GetType());
                }
                catch { }
            }
        }

        public static void OnAddParticle2(Action<TPrt, bool> orig, TPrt particle, bool setProperty)
        {
            if (_inAddParticle)
            {
                orig(particle, setProperty);
                return;
            }

            bool trackFirstSeen = false;
            try
            {
                if (ShouldDropSpawn(particle, setProperty, out trackFirstSeen))
                    return;
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("InnoVault.PrtGate", "InnoVault", $"OnAddParticle2: {ex.Message}",
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
            }

            _inAddParticle = true;
            try
            {
                orig(particle, setProperty);
            }
            finally
            {
                _inAddParticle = false;
            }

            if (trackFirstSeen && setProperty && particle != null && _getShouldKillOffscreen != null)
            {
                try
                {
                    if (!_getShouldKillOffscreen(particle))
                        ProtectedTypes.Add(particle.GetType());
                }
                catch { }
            }
        }
    }

    internal static class InnoVaultDrawBatchV2Bridge<THandle, TPass> where THandle : class
    {
        public static void OnDrawBatchV2(
            Action<string, bool, TPass, List<THandle>, bool, Action<THandle>> orig,
            string stage,
            bool activeOnExit,
            TPass pass,
            List<THandle> instances,
            bool verifySpriteBatch,
            Action<THandle> drawAction)
        {
            if (InnoVaultRenderHandleBridge<THandle>.TryResolveStageListForV2(stage, instances, out List<THandle> filtered))
            {
                if (filtered.Count == 0)
                    return;

                orig(stage, activeOnExit, pass, filtered, verifySpriteBatch, drawAction);
                return;
            }

            orig(stage, activeOnExit, pass, instances, verifySpriteBatch, drawAction);
        }
    }
}
