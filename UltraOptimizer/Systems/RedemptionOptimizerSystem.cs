using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Client-side optimizer for Mod of Redemption (Redemption v0.8.x):
    /// 1. TimeDistortionTarget lossless idle bypass: skips full-screen RT bind/clear/dust scan when 0
    ///    TimeDistortionDust exist, AND stops forced FilterManager full-screen capture when Main.WaveQuality == 0.
    /// 2. GravitationalLens_BlackholeRenderer lossless idle bypass: skips full-screen RT bind/clear when
    ///    0 GravitationalLens_Proj exist.
    /// 3. PlayerTarget lossless idle bypass: skips full RT bind + duplicate player rendering + 2 LINQ scans
    ///    every frame outside Shadow Forest / TimeFrozenDebuff (preserving canUseTarget = true for lighting/hair).
    /// 4. RenderTargetManager lossless idle bypass + VRAM leak fix: skips GetRenderTargets/SetRenderTargets and
    ///    2x DrawNPCs SpriteBatch flushes/frame when BasicLayer.Sprites.Count == 0, and disposes replaced
    ///    RenderTarget2D instances in UpdateRenderTargets() to stop VRAM leaks on resize/zoom/reload.
    /// 5. AdditiveCallManager zero-alloc idle skip: skips per-frame List allocation + 1,000-slot null scan
    ///    when no IDrawAdditive projectile/NPC or manual call is active.
    /// 6. HikariteSky.Draw empty depth-slice skip (saves 4-5 Immediate shader flushes/frame while active).
    /// 7. Save-guarded RedeConfigClient sync (ShakeIntensity, LegacyNebSky; never touches RedeConfigServer).
    /// Zero hard dependencies, 100% iOS/Android AOT-safe (PreferInterpretedExpressions).
    /// </summary>
    public class RedemptionOptimizerSystem : ModSystem
    {
        private static readonly List<IDisposable> _ownedHooks = new();
        private static bool _active;

        // 1. TimeDistortionTarget
        private static int _timeDistortionDustType = -1;
        private static Func<bool> _getTargetDustExist;
        private static Action<bool> _setTargetDustExist;
        private static Action<bool> _setTimeCanUseTarget;
        private static uint _timeDustScanTick = uint.MaxValue;
        private static bool _timeDustPresent;

        // 2. GravitationalLens_BlackholeRenderer
        private static ulong _gravLensProjFlag;

        // 3. PlayerTarget
        private static int _timeFrozenBuffType = -1;
        private static Func<Player, bool> _getInShadowForest;
        private static Action<bool> _setPlayerCanUseTarget;

        // 4. RenderTargetManager (idle skip + replaced RenderTarget2D leak disposal)
        private static Func<object, int> _getBasicLayerSpritesCount;
        private static Func<object, RenderTarget2D>[] _rtTargetGetters;
        private static RenderTarget2D[] _prevTargetsScratch;
        private static bool _inUpdateRenderTargets;

        // 5. AdditiveCallManager
        private static ulong _additiveProjFlag;
        private static ulong _additiveNpcFlag;
        private static Func<Array> _getManualAdditiveCalls;
        private static int _manualAdditiveCallCount;

        // 7. RedeConfigClient
        private static Type _cfgType;
        private static object _cfgInstance;
        private static FieldInfo _cfgShakeField;
        private static FieldInfo _cfgLegacyNebField;
        private static float _origShake = 1f;
        private static bool _hasOrigShake;
        private static bool _origLegacyNeb;
        private static bool _hasOrigLegacyNeb;
        private static bool _cfgApplied;
        private static bool _cfgGuardRegistered;
        private static uint _lastCfgRev = uint.MaxValue;
        private static bool _lastCfgBoss;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("Redemption");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (!ModLoader.TryGetMod("Redemption", out Mod redeMod) || redeMod.Code == null)
                return;

            Assembly redeAsm = redeMod.Code;
            int idleHooked = 0;

            idleHooked += SetupTimeDistortionSkip(redeMod, redeAsm);
            idleHooked += SetupBlackholeSkip(redeMod, redeAsm);
            idleHooked += SetupPlayerTargetSkip(redeMod, redeAsm);
            idleHooked += SetupRenderTargetManagerSkip(redeAsm);
            idleHooked += SetupAdditiveCallSkip(redeAsm);
            idleHooked += SetupHikariteSkySkip(redeAsm);

            if (idleHooked > 0)
                PatchHealthRegistry.RecordActive("Redemption.IdleHooks", "Redemption", idleHooked);

            int rtLeakHooks = SetupFreeReplacedTargets(redeAsm);
            int hooked = idleHooked + rtLeakHooks;
            bool cfgBound = BindClientConfig(redeAsm);

            if (hooked > 0 || cfgBound)
            {
                _active = true;
                Mod.Logger.Info(
                    $"RedemptionOpt: active ({hooked} hook(s): idle={idleHooked}, rtLeakFix={rtLeakHooks}, clientConfig={cfgBound}).");
            }
        }

        private int SetupTimeDistortionSkip(Mod redeMod, Assembly redeAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                if (!redeMod.TryFind<ModDust>("TimeDistortionDust", out ModDust tdDust))
                    return 0;

                Type tdtType = redeAsm.GetType("Redemption.Effects.RenderTargets.TimeDistortionTarget");
                if (tdtType == null)
                    return 0;

                FieldInfo dustExistField = tdtType.GetField("targetDustExist", sFlags);
                FieldInfo canUseField = tdtType.GetField("canUseTarget", sFlags);
                if (dustExistField == null || dustExistField.FieldType != typeof(bool) ||
                    canUseField == null || canUseField.FieldType != typeof(bool))
                {
                    return 0;
                }

                _timeDistortionDustType = tdDust.Type;
                _getTargetDustExist = Expression.Lambda<Func<bool>>(Expression.Field(null, dustExistField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression bParam = Expression.Parameter(typeof(bool), "v");
                _setTargetDustExist = Expression.Lambda<Action<bool>>(Expression.Assign(Expression.Field(null, dustExistField), bParam), bParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _setTimeCanUseTarget = Expression.Lambda<Action<bool>>(Expression.Assign(Expression.Field(null, canUseField), bParam), bParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MethodInfo drawTargets = tdtType.GetMethod("DrawTargets", iFlags, null, new[] { typeof(On_Main.orig_CheckMonoliths) }, null);
                MethodInfo canCapture = tdtType.GetMethod(
                    "On_FilterManager_CanCapture",
                    iFlags,
                    null,
                    new[] { typeof(On_FilterManager.orig_CanCapture), typeof(FilterManager) },
                    null);
                MethodInfo doDraw = tdtType.GetMethod(
                    "On_Main_DoDraw",
                    iFlags,
                    null,
                    new[] { typeof(On_Main.orig_DoDraw), typeof(Main), typeof(GameTime) },
                    null);

                if (drawTargets == null || drawTargets.ReturnType != typeof(void) ||
                    canCapture == null || canCapture.ReturnType != typeof(bool) ||
                    doDraw == null || doDraw.ReturnType != typeof(void))
                {
                    PatchHealthRegistry.RecordAutoDisabled("Redemption.TimeDistortion", "Redemption", "TimeDistortionTarget signature changed", Mod);
                    return 0;
                }

                using var group = new AtomicPatchGroup();
                try
                {
                    group.Add(new Hook(
                        drawTargets,
                        (Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>)OnTimeDistortionDrawTargets));
                    group.Add(new Hook(
                        canCapture,
                        (Func<Func<object, On_FilterManager.orig_CanCapture, FilterManager, bool>, object, On_FilterManager.orig_CanCapture, FilterManager, bool>)OnTimeDistortionCanCapture));
                    group.Add(new Hook(
                        doDraw,
                        (Action<Action<object, On_Main.orig_DoDraw, Main, GameTime>, object, On_Main.orig_DoDraw, Main, GameTime>)OnTimeDistortionDoDraw));
                    return group.Commit("Redemption.TimeDistortion", "Redemption", _ownedHooks);
                }
                catch (Exception ex)
                {
                    group.Rollback("Redemption.TimeDistortion", "Redemption", ex.Message, Mod);
                    return 0;
                }
            }
            catch (Exception ex)
            {
                PatchHealthRegistry.RecordAutoDisabled("Redemption.TimeDistortion", "Redemption", ex.Message, Mod);
                return 0;
            }
        }

        private static bool HasActiveTimeDistortionDust()
        {
            uint tick = Main.GameUpdateCount;
            if (tick == _timeDustScanTick)
                return _timeDustPresent;

            _timeDustScanTick = tick;
            Dust[] dusts = Main.dust;
            bool found = false;
            if (dusts != null && _timeDistortionDustType >= 0)
            {
                int lim = Math.Min(DustAndClutterSystem.ActiveDustHighWaterLimit, dusts.Length);
                int targetType = _timeDistortionDustType;
                for (int i = 0; i < lim; i++)
                {
                    Dust d = dusts[i];
                    if (d != null && d.active && d.type == targetType)
                    {
                        found = true;
                        break;
                    }
                }
            }

            _timeDustPresent = found;
            return found;
        }

        private static void OnTimeDistortionDrawTargets(
            Action<object, On_Main.orig_CheckMonoliths> orig,
            object self,
            On_Main.orig_CheckMonoliths origMonoliths)
        {
            if (OptimizerCache.ConfigLoaded && _timeDistortionDustType >= 0 && !Main.gameMenu)
            {
                if (!HasActiveTimeDistortionDust())
                {
                    origMonoliths();
                    _setTargetDustExist?.Invoke(false);
                    _setTimeCanUseTarget?.Invoke(false);
                    return;
                }
            }

            orig(self, origMonoliths);
        }

        private static bool OnTimeDistortionCanCapture(
            Func<object, On_FilterManager.orig_CanCapture, FilterManager, bool> orig,
            object self,
            On_FilterManager.orig_CanCapture origCanCapture,
            FilterManager fm)
        {
            if (OptimizerCache.ConfigLoaded && _getTargetDustExist != null && !_getTargetDustExist())
                return origCanCapture(fm);

            return orig(self, origCanCapture, fm);
        }

        private static void OnTimeDistortionDoDraw(
            Action<object, On_Main.orig_DoDraw, Main, GameTime> orig,
            object self,
            On_Main.orig_DoDraw origDoDraw,
            Main main,
            GameTime gameTime)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                (_getTargetDustExist == null || !_getTargetDustExist()) &&
                !HasActiveTimeDistortionDust())
            {
                origDoDraw(main, gameTime);
                return;
            }

            orig(self, origDoDraw, main, gameTime);
        }

        private int SetupBlackholeSkip(Mod redeMod, Assembly redeAsm)
        {
            try
            {
                if (!redeMod.TryFind<ModProjectile>("GravitationalLens_Proj", out ModProjectile glProj))
                    return 0;

                Type rendererType = redeAsm.GetType("Redemption.Projectiles.Ritualist.GravitationalLens_BlackholeRenderer");
                MethodInfo drawTargets = rendererType?.GetMethod(
                    "DrawTargets",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(On_Main.orig_CheckMonoliths) },
                    null);
                if (drawTargets == null || drawTargets.ReturnType != typeof(void))
                    return 0;

                _gravLensProjFlag = EntityCensusSystem.RegisterProjType(glProj.Type);
                if (_gravLensProjFlag == 0UL)
                    return 0;

                MonoModHooks.Add(
                    drawTargets,
                    (Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>)OnBlackholeDrawTargets);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"RedemptionOpt BlackholeRenderer hook skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnBlackholeDrawTargets(
            Action<object, On_Main.orig_CheckMonoliths> orig,
            object self,
            On_Main.orig_CheckMonoliths origMonoliths)
        {
            if (OptimizerCache.ConfigLoaded && _gravLensProjFlag != 0UL &&
                (Main.gameMenu || !EntityCensusSystem.HasProjFlag(_gravLensProjFlag)))
            {
                origMonoliths();
                return;
            }

            orig(self, origMonoliths);
        }

        private int SetupPlayerTargetSkip(Mod redeMod, Assembly redeAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type ptType = redeAsm.GetType("Redemption.Globals.Hooks.PlayerTarget");
                Type swPlayerType = redeAsm.GetType("Redemption.Globals.Players.SubworldPlayer");
                if (ptType == null || swPlayerType == null || !typeof(ModPlayer).IsAssignableFrom(swPlayerType))
                    return 0;

                FieldInfo canUseField = ptType.GetField("canUseTarget", sFlags);
                FieldInfo shadowField = swPlayerType.GetField("inShadowForest", iFlags);
                MethodInfo drawTargets = ptType.GetMethod("DrawTargets", iFlags, null, new[] { typeof(On_Main.orig_CheckMonoliths) }, null);
                if (canUseField == null || canUseField.FieldType != typeof(bool) ||
                    shadowField == null || shadowField.FieldType != typeof(bool) ||
                    drawTargets == null || drawTargets.ReturnType != typeof(void))
                {
                    return 0;
                }

                MethodInfo getMpOpen = typeof(Player).GetMethod("GetModPlayer", Type.EmptyTypes);
                if (getMpOpen == null || !getMpOpen.IsGenericMethodDefinition)
                    return 0;

                MethodInfo getMpClosed = getMpOpen.MakeGenericMethod(swPlayerType);
                ParameterExpression pPlayer = Expression.Parameter(typeof(Player), "p");
                _getInShadowForest = Expression.Lambda<Func<Player, bool>>(
                    Expression.Field(Expression.Call(pPlayer, getMpClosed), shadowField), pPlayer)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression bParam = Expression.Parameter(typeof(bool), "v");
                _setPlayerCanUseTarget = Expression.Lambda<Action<bool>>(
                    Expression.Assign(Expression.Field(null, canUseField), bParam), bParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                if (redeMod.TryFind<ModBuff>("TimeFrozenDebuff", out ModBuff tfBuff))
                    _timeFrozenBuffType = tfBuff.Type;

                MonoModHooks.Add(
                    drawTargets,
                    (Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>)OnPlayerTargetDrawTargets);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"RedemptionOpt PlayerTarget hook skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnPlayerTargetDrawTargets(
            Action<object, On_Main.orig_CheckMonoliths> orig,
            object self,
            On_Main.orig_CheckMonoliths origMonoliths)
        {
            if (OptimizerCache.ConfigLoaded && _getInShadowForest != null && _setPlayerCanUseTarget != null)
            {
                if (Main.gameMenu)
                {
                    origMonoliths();
                    _setPlayerCanUseTarget(true);
                    return;
                }

                Player[] players = Main.player;
                bool needed = false;
                if (players != null)
                {
                    int lim = Math.Min(Main.maxPlayers, players.Length);
                    int buffId = _timeFrozenBuffType;
                    for (int i = 0; i < lim; i++)
                    {
                        Player pl = players[i];
                        if (pl == null || !pl.active)
                            continue;

                        if (_getInShadowForest(pl) || (buffId >= 0 && pl.HasBuff(buffId)))
                        {
                            needed = true;
                            break;
                        }
                    }
                }

                if (!needed)
                {
                    origMonoliths();
                    // Critical: WhiteForPlayer & WhiteHair check canUseTarget == true to preserve normal lighting/hair.
                    _setPlayerCanUseTarget(true);
                    return;
                }
            }

            orig(self, origMonoliths);
        }

        private int SetupRenderTargetManagerSkip(Assembly redeAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type rtmType = redeAsm.GetType("Redemption.Effects.RenderTargets.RenderTargetManager");
                Type basicLayerType = redeAsm.GetType("Redemption.Effects.RenderTargets.BasicLayer");
                if (rtmType == null || basicLayerType == null)
                    return 0;

                FieldInfo basicField = rtmType.GetField("BasicLayer", iFlags);
                FieldInfo spritesField = basicLayerType.GetField("Sprites", iFlags);
                if (basicField == null || spritesField == null)
                    return 0;

                PropertyInfo countProp = spritesField.FieldType.GetProperty("Count");
                if (countProp == null || countProp.PropertyType != typeof(int))
                    return 0;

                ParameterExpression pObj = Expression.Parameter(typeof(object), "self");
                ParameterExpression blVar = Expression.Variable(basicLayerType, "bl");
                ParameterExpression spVar = Expression.Variable(spritesField.FieldType, "sp");
                Expression body = Expression.Block(
                    new[] { blVar, spVar },
                    Expression.Assign(blVar, Expression.Field(Expression.Convert(pObj, rtmType), basicField)),
                    Expression.Condition(
                        Expression.Equal(blVar, Expression.Constant(null, basicLayerType)),
                        Expression.Constant(0),
                        Expression.Block(
                            Expression.Assign(spVar, Expression.Field(blVar, spritesField)),
                            Expression.Condition(
                                Expression.Equal(spVar, Expression.Constant(null, spritesField.FieldType)),
                                Expression.Constant(0),
                                Expression.Property(spVar, countProp)))));
                _getBasicLayerSpritesCount = Expression.Lambda<Func<object, int>>(body, pObj)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                int hooked = 0;
                MethodInfo preDraw = rtmType.GetMethod("PreDrawLayers", iFlags, null, new[] { typeof(SpriteBatch), typeof(GraphicsDevice) }, null);
                if (preDraw != null && preDraw.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        preDraw,
                        (Action<Action<object, SpriteBatch, GraphicsDevice>, object, SpriteBatch, GraphicsDevice>)OnPreDrawLayers);
                    hooked++;
                }

                MethodInfo drawLayers = rtmType.GetMethod("DrawLayers", iFlags, null, new[] { typeof(SpriteBatch) }, null);
                if (drawLayers != null && drawLayers.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        drawLayers,
                        (Action<Action<object, SpriteBatch>, object, SpriteBatch>)OnDrawLayers);
                    hooked++;
                }

                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"RedemptionOpt RenderTargetManager hooks skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnPreDrawLayers(Action<object, SpriteBatch, GraphicsDevice> orig, object self, SpriteBatch sb, GraphicsDevice gd)
        {
            if (OptimizerCache.ConfigLoaded && _getBasicLayerSpritesCount != null && self != null && _getBasicLayerSpritesCount(self) == 0)
                return;

            orig(self, sb, gd);
        }

        private static void OnDrawLayers(Action<object, SpriteBatch> orig, object self, SpriteBatch sb)
        {
            if (OptimizerCache.ConfigLoaded && _getBasicLayerSpritesCount != null && self != null && _getBasicLayerSpritesCount(self) == 0)
                return;

            orig(self, sb);
        }

        private int SetupFreeReplacedTargets(Assembly redeAsm)
        {
            using var group = new AtomicPatchGroup();
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type rtmType = redeAsm.GetType("Redemption.Effects.RenderTargets.RenderTargetManager");
                if (rtmType == null)
                {
                    group.Rollback("Redemption.FreeReplacedTargets", "Redemption", "RenderTargetManager type not found", Mod);
                    return 0;
                }

                MethodInfo updateRt = rtmType.GetMethod("UpdateRenderTargets", iFlags, null, Type.EmptyTypes, null);
                if (updateRt == null || updateRt.ReturnType != typeof(void))
                {
                    group.Rollback("Redemption.FreeReplacedTargets", "Redemption", "UpdateRenderTargets() signature not found", Mod);
                    return 0;
                }

                string[] layerFieldNames = { "BasicLayer", "EmberLayer", "ShieldLayer" };
                string[] targetFieldNames = { "Target", "EffectTarget" };
                List<Func<object, RenderTarget2D>> getters = new(6);

                for (int l = 0; l < layerFieldNames.Length; l++)
                {
                    FieldInfo layerField = rtmType.GetField(layerFieldNames[l], iFlags);
                    if (layerField == null)
                        continue;

                    Type layerType = layerField.FieldType;
                    for (int t = 0; t < targetFieldNames.Length; t++)
                    {
                        FieldInfo rtField = layerType.GetField(targetFieldNames[t], iFlags);
                        if (rtField != null && typeof(RenderTarget2D).IsAssignableFrom(rtField.FieldType))
                        {
                            getters.Add(CompileLayerTargetGetter(rtmType, layerField, rtField));
                        }
                    }
                }

                if (getters.Count == 0)
                {
                    group.Rollback("Redemption.FreeReplacedTargets", "Redemption", "layer RenderTarget2D fields not found", Mod);
                    return 0;
                }

                _rtTargetGetters = getters.ToArray();
                _prevTargetsScratch = new RenderTarget2D[_rtTargetGetters.Length];
                _inUpdateRenderTargets = false;

                Hook hook = new Hook(updateRt, (Action<Action<object>, object>)OnUpdateRenderTargets);
                group.Add(hook);
                return group.Commit("Redemption.FreeReplacedTargets", "Redemption", _ownedHooks, $"{_rtTargetGetters.Length} RT slot(s)");
            }
            catch (Exception ex)
            {
                _rtTargetGetters = null;
                _prevTargetsScratch = null;
                _inUpdateRenderTargets = false;
                group.Rollback("Redemption.FreeReplacedTargets", "Redemption", ex.Message, Mod);
                return 0;
            }
        }

        private static Func<object, RenderTarget2D> CompileLayerTargetGetter(Type rtmType, FieldInfo layerField, FieldInfo rtField)
        {
            ParameterExpression pObj = Expression.Parameter(typeof(object), "self");
            ParameterExpression layerVar = Expression.Variable(layerField.FieldType, "layer");
            Expression body = Expression.Block(
                new[] { layerVar },
                Expression.Assign(layerVar, Expression.Field(Expression.Convert(pObj, rtmType), layerField)),
                Expression.Condition(
                    Expression.Equal(layerVar, Expression.Constant(null, layerField.FieldType)),
                    Expression.Constant(null, typeof(RenderTarget2D)),
                    Expression.Convert(Expression.Field(layerVar, rtField), typeof(RenderTarget2D))));
            return Expression.Lambda<Func<object, RenderTarget2D>>(body, pObj)
                .Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static void OnUpdateRenderTargets(Action<object> orig, object self)
        {
            Func<object, RenderTarget2D>[] getters = _rtTargetGetters;
            RenderTarget2D[] scratch = _prevTargetsScratch;
            if (!OptimizerCache.ConfigLoaded || self == null || getters == null || scratch == null ||
                scratch.Length < getters.Length || _inUpdateRenderTargets)
            {
                orig(self);
                return;
            }

            _inUpdateRenderTargets = true;
            try
            {
                for (int i = 0; i < getters.Length; i++)
                    scratch[i] = getters[i](self);

                orig(self);

                for (int i = 0; i < getters.Length; i++)
                {
                    RenderTarget2D oldRt = scratch[i];
                    scratch[i] = null;
                    if (oldRt == null || oldRt.IsDisposed)
                        continue;

                    RenderTarget2D newRt = getters[i](self);
                    if (!ReferenceEquals(oldRt, newRt))
                        DisposeRenderTargetSafe(oldRt);
                }
            }
            finally
            {
                for (int i = 0; i < scratch.Length; i++)
                    scratch[i] = null;
                _inUpdateRenderTargets = false;
            }
        }

        private static void DisposeRenderTargetSafe(RenderTarget2D rt)
        {
            if (rt == null || rt.IsDisposed)
                return;

            if (Program.IsMainThread)
            {
                try { rt.Dispose(); } catch { }
            }
            else
            {
                Main.QueueMainThreadAction(() =>
                {
                    try
                    {
                        if (!rt.IsDisposed)
                            rt.Dispose();
                    }
                    catch { }
                });
            }
        }

        private int SetupAdditiveCallSkip(Assembly redeAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                Type acmType = redeAsm.GetType("Redemption.AdditiveCallManager");
                Type drawAddIface = redeAsm.GetType("Redemption.IDrawAdditive");
                if (acmType == null || drawAddIface == null)
                    return 0;

                MethodInfo drawMethod = acmType.GetMethod("DrawAdditiveCalls", sFlags, null, new[] { typeof(SpriteBatch) }, null);
                FieldInfo callsField = acmType.GetField("AdditiveCalls", sFlags);
                MethodInfo manualAppend = acmType.GetMethod("ManualAppend", sFlags, null, new[] { drawAddIface }, null);
                MethodInfo removeCall = acmType.GetMethod("RemoveCall", sFlags, null, new[] { typeof(int) }, null);
                if (drawMethod == null || drawMethod.ReturnType != typeof(void) ||
                    callsField == null || !callsField.FieldType.IsArray ||
                    manualAppend == null || manualAppend.ReturnType != typeof(int) ||
                    removeCall == null || removeCall.ReturnType != typeof(void))
                {
                    return 0;
                }

                _getManualAdditiveCalls = Expression.Lambda<Func<Array>>(
                    Expression.Convert(Expression.Field(null, callsField), typeof(Array)))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                // Register IDrawAdditive Projectile / NPC types in unified EntityCensusSystem bitmasks
                _additiveProjFlag = EntityCensusSystem.RegisterProjAssignableTo(drawAddIface);
                _additiveNpcFlag = EntityCensusSystem.RegisterNpcAssignableTo(drawAddIface);
                if (_additiveProjFlag == 0UL && _additiveNpcFlag == 0UL)
                    return 0;

                MonoModHooks.Add(manualAppend, (Func<Func<object, int>, object, int>)OnManualAppendAdditive);
                MonoModHooks.Add(removeCall, (Action<Action<int>, int>)OnRemoveAdditiveCall);
                MonoModHooks.Add(drawMethod, (Action<Action<SpriteBatch>, SpriteBatch>)OnDrawAdditiveCalls);
                return 3;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"RedemptionOpt AdditiveCallManager hook skipped: {ex.Message}");
                return 0;
            }
        }

        private static int OnManualAppendAdditive(Func<object, int> orig, object call)
        {
            if (call == null)
                return orig(call);

            int idx = orig(call);
            if (idx >= 0)
            {
                Array arr = _getManualAdditiveCalls?.Invoke();
                if (arr is object[] objArr)
                {
                    int actual = 0;
                    for (int i = 0; i < objArr.Length; i++)
                    {
                        if (objArr[i] != null)
                            actual++;
                    }
                    _manualAdditiveCallCount = actual;
                }
                else if (arr != null)
                {
                    int actual = 0;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (arr.GetValue(i) != null)
                            actual++;
                    }
                    _manualAdditiveCallCount = actual;
                }
                else
                {
                    _manualAdditiveCallCount++;
                }
            }
            return idx;
        }

        private static void OnRemoveAdditiveCall(Action<int> orig, int index)
        {
            Array arr = _getManualAdditiveCalls?.Invoke();
            bool hadEntry = arr is object[] objArr
                ? ((uint)index < (uint)objArr.Length && objArr[index] != null)
                : (arr != null && (uint)index < (uint)arr.Length && arr.GetValue(index) != null);
            orig(index);
            if (hadEntry && _manualAdditiveCallCount > 0)
                _manualAdditiveCallCount--;
        }

        private static void OnDrawAdditiveCalls(Action<SpriteBatch> orig, SpriteBatch sb)
        {
            if (OptimizerCache.ConfigLoaded && _manualAdditiveCallCount <= 0 &&
                !EntityCensusSystem.HasProjFlag(_additiveProjFlag) &&
                !EntityCensusSystem.HasNpcFlag(_additiveNpcFlag))
            {
                return;
            }

            orig(sb);
        }

        private int SetupHikariteSkySkip(Assembly redeAsm)
        {
            try
            {
                Type skyType = redeAsm.GetType("Redemption.Backgrounds.Skies.HikariteSky");
                MethodInfo drawMethod = skyType?.GetMethod(
                    "Draw",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(SpriteBatch), typeof(float), typeof(float) },
                    null);
                if (drawMethod == null || drawMethod.ReturnType != typeof(void))
                    return 0;

                MonoModHooks.Add(
                    drawMethod,
                    (Action<Action<object, SpriteBatch, float, float>, object, SpriteBatch, float, float>)OnHikariteSkyDraw);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"RedemptionOpt HikariteSky hook skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnHikariteSkyDraw(
            Action<object, SpriteBatch, float, float> orig,
            object self,
            SpriteBatch sb,
            float minDepth,
            float maxDepth)
        {
            if (OptimizerCache.ConfigLoaded && !(maxDepth >= 3.40282347E+38f && minDepth < 3.40282347E+38f))
                return;

            orig(self, sb, minDepth, maxDepth);
        }

        private bool BindClientConfig(Assembly redeAsm)
        {
            try
            {
                Type cfgType = redeAsm.GetType("Redemption.RedeConfigClient");
                if (cfgType == null || !typeof(ModConfig).IsAssignableFrom(cfgType))
                    return false;

                FieldInfo instField = cfgType.GetField("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                object inst = instField?.GetValue(null);
                if (inst == null)
                    return false;

                if (inst is ModConfig mc && mc.Mode != ConfigScope.ClientSide)
                    return false;

                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _cfgShakeField = cfgType.GetField("ShakeIntensity", iFlags);
                _cfgLegacyNebField = cfgType.GetField("LegacyNebSky", iFlags);

                if (_cfgShakeField != null && _cfgShakeField.FieldType == typeof(float) && _cfgShakeField.GetValue(inst) is float si)
                {
                    _origShake = si;
                    _hasOrigShake = true;
                }
                if (_cfgLegacyNebField != null && _cfgLegacyNebField.FieldType == typeof(bool) && _cfgLegacyNebField.GetValue(inst) is bool ln)
                {
                    _origLegacyNeb = ln;
                    _hasOrigLegacyNeb = true;
                }

                if (!_hasOrigShake && !_hasOrigLegacyNeb)
                    return false;

                _cfgType = cfgType;
                _cfgInstance = inst;

                if (!_cfgGuardRegistered)
                {
                    OptimizerCache.RegisterExternalConfigGuard(RestoreClientConfig, OnExternalConfigSaved);
                    _cfgGuardRegistered = true;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null || _cfgType == null || saved.GetType() != _cfgType)
                return;

            try
            {
                if (_hasOrigShake && _cfgShakeField?.GetValue(saved) is float si)
                    _origShake = si;
                if (_hasOrigLegacyNeb && _cfgLegacyNebField?.GetValue(saved) is bool ln)
                    _origLegacyNeb = ln;
            }
            catch { }

            _lastCfgRev = uint.MaxValue;
        }

        private static void RestoreClientConfig()
        {
            if (!_cfgApplied || _cfgInstance == null)
                return;

            try
            {
                if (_hasOrigShake && _cfgShakeField != null)
                    _cfgShakeField.SetValue(_cfgInstance, _origShake);
                if (_hasOrigLegacyNeb && _cfgLegacyNebField != null)
                    _cfgLegacyNebField.SetValue(_cfgInstance, _origLegacyNeb);
            }
            catch { }

            _cfgApplied = false;
            _lastCfgRev = uint.MaxValue;
        }

        private static void SyncClientConfig()
        {
            if (_cfgInstance == null || OptimizerCache.ExternalConfigUiOpen)
                return;

            if (OptimizerCache.PreserveVanillaVisuals)
            {
                RestoreClientConfig();
                return;
            }

            try
            {
                bool changed = false;
                if (_hasOrigShake && _cfgShakeField != null)
                {
                    float target = OptimizerCache.DisableScreenshake ? 0f : _origShake;
                    _cfgShakeField.SetValue(_cfgInstance, target);
                    if (target != _origShake)
                        changed = true;
                }
                if (_hasOrigLegacyNeb && _cfgLegacyNebField != null)
                {
                    bool useLegacy = OptimizerCache.ModBossVisualReduction && !OptimizerCache.EffectiveIsFlagshipOrPC;
                    bool target = useLegacy ? true : _origLegacyNeb;
                    _cfgLegacyNebField.SetValue(_cfgInstance, target);
                    if (target != _origLegacyNeb)
                        changed = true;
                }
                _cfgApplied = changed;
            }
            catch { }
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !_active || !OptimizerCache.ConfigLoaded || Main.gameMenu)
                return;

            if (_cfgInstance != null && !OptimizerCache.ExternalConfigUiOpen &&
                (_lastCfgRev != OptimizerCache.ConfigRevision || _lastCfgBoss != OptimizerCache.AnyBossAlive))
            {
                _lastCfgRev = OptimizerCache.ConfigRevision;
                _lastCfgBoss = OptimizerCache.AnyBossAlive;
                SyncClientConfig();
            }
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreClientConfig();
            _manualAdditiveCallCount = 0;
            _timeDustScanTick = uint.MaxValue;
            _timeDustPresent = false;
            _lastCfgRev = uint.MaxValue;
            _lastCfgBoss = false;
        }

        public override void Unload()
        {
            for (int i = _ownedHooks.Count - 1; i >= 0; i--)
            {
                try { _ownedHooks[i]?.Dispose(); } catch { }
            }
            _ownedHooks.Clear();

            RestoreClientConfig();
            _active = false;
            _timeDistortionDustType = -1;
            _getTargetDustExist = null;
            _setTargetDustExist = null;
            _setTimeCanUseTarget = null;
            _timeDustScanTick = uint.MaxValue;
            _timeDustPresent = false;
            _gravLensProjFlag = 0UL;
            _timeFrozenBuffType = -1;
            _getInShadowForest = null;
            _setPlayerCanUseTarget = null;
            _getBasicLayerSpritesCount = null;
            _rtTargetGetters = null;
            _prevTargetsScratch = null;
            _inUpdateRenderTargets = false;
            _additiveProjFlag = 0UL;
            _additiveNpcFlag = 0UL;
            _getManualAdditiveCalls = null;
            _manualAdditiveCallCount = 0;

            _cfgType = null;
            _cfgInstance = null;
            _cfgShakeField = null;
            _cfgLegacyNebField = null;
            _hasOrigShake = false;
            _hasOrigLegacyNeb = false;
            _cfgApplied = false;
            _cfgGuardRegistered = false;
            _lastCfgRev = uint.MaxValue;
            _lastCfgBoss = false;
        }
    }
}
