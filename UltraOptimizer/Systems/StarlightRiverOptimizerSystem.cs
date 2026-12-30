using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Client-side optimizer for StarlightRiver (zero hard dependency, loaded only when StarlightRiver is present):
    /// 1. BackgroundReflectionSystem lossless idle skip: skips 2 full-screen SetRenderTarget binds/frame in
    ///    SpecialDraww when isDrawReflectablesThisFrame == false, and wraps reflectionNormalMapTarget.activeFunct
    ///    with a tile-cached Glass/StainedGlass wall check (skipping 3,600 Framing.GetTileSafely calls + RT bind/clear
    ///    when no glass wall is within 30 tiles and no extra DrawWallReflectionNormalMapEvent subscribers exist).
    /// 2. PlayerTargetSystem on-demand keepalive: keeps PlayerTargetSystem dormant (keeping canUseTarget = true
    ///    for vanilla lighting/hair) unless a consumer actually queries the target (30-frame keepalive), eliminating
    ///    unconditional duplicate player RT rendering and 2 LINQ scans every frame.
    /// 3. ScreenTargetHandler.RenderScreens lazy GetRenderTargets/SetRenderTargets: only binds/restores targets
    ///    when at least one ScreenTarget actually renders.
    /// 4. MetaballSystem.DrawTargets &amp; PixelationSystem.DrawTargets/DrawDustTargets zero-alloc loops:
    ///    eliminates per-frame LINQ .Where().ToList() allocations.
    /// 5. TempleLensSystem.Active &amp; GrayGooProj.NPCTarget.activeFunct tick-cached zero-alloc scans.
    /// 6. LightingBuffer.RenderLightingQuad unmanaged RasterizerState leak fix (uses RasterizerState.CullNone).
    /// 7. ParticleSystem.Resize VRAM leak fix (disposes old DynamicVertexBuffer / DynamicIndexBuffer).
    /// 8. Save-guarded GraphicsConfig sync (ScreenshakeMult, LightingPollRate, ReflectionConfig).
    /// 100% iOS/Android AOT-safe (PreferInterpretedExpressions).
    /// </summary>
    public class StarlightRiverOptimizerSystem : ModSystem
    {
        private static bool _active;

        // 1. BackgroundReflectionSystem
        private static Func<bool> _getBgDrawReflectables;
        private static Action<bool> _setBgCanUseTarget;
        private static Func<Delegate> _getBgNormalMapEvent;
        private static Delegate _cachedBgNormalMapDel;
        private static bool _cachedBgNormalMapMulti;
        private static object _bgNormalMapTargetObj;
        private static FieldInfo _screenTargetActiveField;
        private static Func<bool> _origBgNormalMapActive;
        private static uint _glassScanTick = uint.MaxValue;
        private static int _glassScanTileX = int.MinValue;
        private static int _glassScanTileY = int.MinValue;
        private static bool _glassWallNearby;

        // 2. PlayerTargetSystem
        private static Func<RenderTarget2D> _getPlayerTarget;
        private static Action<bool> _setPlayerCanUseTarget;
        private static int _playerTargetKeepAliveFrames;
        private static bool _playerTargetInitialized;
        private static bool _playerTargetNeedsClear;
        private static int _lastActivePlayerCount = -1;
        private static bool _inDrawPlayerTarget;

        // 3. ScreenTargetHandler
        private static Action _clearScreenTargetBridge;

        // 4. MetaballSystem & PixelationSystem
        private static Action _clearMetaballBridge;
        private static Action _clearPixelationBridge;

        // 5. TempleLensSystem & GrayGooProj
        private static int _illuminantBuffType = -1;
        private static int _exposedBuffType = -1;
        private static uint _templeLensScanTick = uint.MaxValue;
        private static bool _templeLensActiveCached;

        private static ulong _grayGooProjFlag;
        private static object _grayGooTargetObj;
        private static Func<bool> _origGrayGooActive;

        // 6. LightingBuffer.RenderLightingQuad RasterizerState leak fix
        private static Func<object> _getTileLightingTargetObj;
        private static Func<object, RenderTarget2D> _getScreenTargetRt;
        private static Func<VertexBuffer> _getLightingQuadBuffer;
        private static Action _setupLightingQuadBuffer;
        private static Func<string, Asset<Effect>> _getStarlightShader;
        private static Func<Vector2> _getTileLightingCenter;

        // 7. ParticleSystem.Resize VRAM leak fix
        private static Func<object, DynamicVertexBuffer> _getParticleVb;
        private static Func<object, DynamicIndexBuffer> _getParticleIb;

        // 8. Save-guarded GraphicsConfig
        private static Type _cfgType;
        private static object _cfgInstance;
        private static FieldInfo _cfgShakeField;
        private static FieldInfo _cfgLightingPollField;
        private static FieldInfo _cfgReflectionField;
        private static FieldInfo _reflOnField;
        private static FieldInfo _reflProjOnField;
        private static FieldInfo _reflDustOnField;
        private static float _origShake = 1f;
        private static bool _hasOrigShake;
        private static int _origLightingPoll = 5;
        private static bool _hasOrigLightingPoll;
        private static bool _origReflOn = true;
        private static bool _origReflProjOn = true;
        private static bool _origReflDustOn = true;
        private static bool _hasOrigRefl;
        private static bool _cfgApplied;
        private static uint _lastCfgRev = uint.MaxValue;
        private static int _lastCfgTier = -1;
        private static bool _lastCfgBoss;
        private static bool _lastCfgStress;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("StarlightRiver");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (!ModLoader.TryGetMod("StarlightRiver", out Mod slrMod) || slrMod.Code == null)
                return;

            Assembly slrAsm = slrMod.Code;
            int hooked = 0;

            hooked += SetupScreenTargetHandler(slrAsm);
            hooked += SetupBackgroundReflection(slrAsm);
            hooked += SetupPlayerTarget(slrAsm);
            hooked += SetupMetaballSystem(slrAsm);
            hooked += SetupPixelationSystem(slrAsm);
            hooked += SetupTempleLensAndGrayGoo(slrMod, slrAsm);
            hooked += SetupLightingBufferLeakFix(slrAsm);
            hooked += SetupParticleResizeLeakFix(slrAsm);
            bool cfgBound = BindClientConfig(slrAsm);

            if (hooked > 0 || cfgBound)
            {
                _active = true;
                Mod.Logger.Info(
                    $"StarlightRiverOpt: active ({hooked} hook(s), clientConfig={cfgBound}).");
            }
        }

        // =====================================================================
        // 1. BackgroundReflectionSystem
        // =====================================================================
        private int SetupBackgroundReflection(Assembly slrAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type bgType = slrAsm.GetType("StarlightRiver.Core.Systems.BackgroundReflectionSystem");
                if (bgType == null)
                    return 0;

                int hooked = 0;

                FieldInfo drawReflField = bgType.GetField("isDrawReflectablesThisFrame", sFlags);
                FieldInfo canUseField = bgType.GetField("canUseTarget", sFlags);
                if (drawReflField != null && drawReflField.FieldType == typeof(bool))
                {
                    _getBgDrawReflectables = Expression.Lambda<Func<bool>>(Expression.Field(null, drawReflField))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);

                    MethodInfo specialDraw = bgType.GetMethod(
                        "SpecialDraww",
                        iFlags | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(On_Main.orig_CheckMonoliths) },
                        null);

                    if (specialDraw != null && specialDraw.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(
                            specialDraw,
                            (Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>)OnBgSpecialDraw);
                        hooked++;
                    }
                }

                if (canUseField != null && canUseField.FieldType == typeof(bool))
                {
                    ParameterExpression bParam = Expression.Parameter(typeof(bool), "v");
                    _setBgCanUseTarget = Expression.Lambda<Action<bool>>(
                        Expression.Assign(Expression.Field(null, canUseField), bParam), bParam)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                FieldInfo normalMapTargetField = bgType.GetField("reflectionNormalMapTarget", sFlags);
                FieldInfo eventField = bgType.GetField("DrawWallReflectionNormalMapEvent", sFlags);
                Type stType = slrAsm.GetType("StarlightRiver.Core.Systems.ScreenTargetSystem.ScreenTarget");
                FieldInfo activeFunctField = stType?.GetField("activeFunct", iFlags);

                if (normalMapTargetField != null && activeFunctField != null && activeFunctField.FieldType == typeof(Func<bool>))
                {
                    object targetObj = normalMapTargetField.GetValue(null);
                    if (targetObj != null && activeFunctField.GetValue(targetObj) is Func<bool> origActive)
                    {
                        _bgNormalMapTargetObj = targetObj;
                        _screenTargetActiveField = activeFunctField;
                        if (eventField != null && typeof(Delegate).IsAssignableFrom(eventField.FieldType))
                        {
                            _getBgNormalMapEvent = Expression.Lambda<Func<Delegate>>(
                                Expression.Convert(Expression.Field(null, eventField), typeof(Delegate)))
                                .Compile(OptimizerCache.PreferInterpretedExpressions);
                        }
                        _origBgNormalMapActive = origActive;

                        activeFunctField.SetValue(targetObj, (Func<bool>)WrappedBgNormalMapActive);
                        hooked++;
                    }
                }

                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarlightRiverOpt BackgroundReflectionSystem skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnBgSpecialDraw(
            Action<object, On_Main.orig_CheckMonoliths> orig,
            object self,
            On_Main.orig_CheckMonoliths origMonoliths)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getBgDrawReflectables != null)
            {
                origMonoliths();

                if (!_getBgDrawReflectables())
                    return;

                // isDrawReflectablesThisFrame is true: let orig run the entity pass without double-calling origMonoliths
                orig(self, NoOpCheckMonoliths);
                return;
            }

            orig(self, origMonoliths);
        }

        private static void NoOpCheckMonoliths() { }

        private static bool WrappedBgNormalMapActive()
        {
            Func<bool> origActive = _origBgNormalMapActive;
            if (origActive == null || !origActive())
                return false;

            if (!OptimizerCache.ConfigLoaded || Main.gameMenu)
                return true;

            if (_getBgNormalMapEvent != null)
            {
                Delegate del = _getBgNormalMapEvent();
                if (del == null)
                {
                    _setBgCanUseTarget?.Invoke(true);
                    return false;
                }

                if (!ReferenceEquals(del, _cachedBgNormalMapDel))
                {
                    _cachedBgNormalMapDel = del;
                    _cachedBgNormalMapMulti = del.GetInvocationList().Length > 1;
                }

                if (_cachedBgNormalMapMulti)
                    return true;
            }

            if (HasNearbyGlassWall())
                return true;

            _setBgCanUseTarget?.Invoke(true);
            return false;
        }

        private static bool HasNearbyGlassWall()
        {
            Player player = Main.LocalPlayer;
            if (player == null || !player.active)
                return false;

            int px = (int)(player.position.X * 0.0625f);
            int py = (int)(player.position.Y * 0.0625f);
            uint tick = Main.GameUpdateCount;

            if (_glassScanTick != uint.MaxValue &&
                (tick - _glassScanTick) < 15u &&
                Math.Abs(px - _glassScanTileX) <= 1 &&
                Math.Abs(py - _glassScanTileY) <= 1)
            {
                return _glassWallNearby;
            }

            _glassScanTick = tick;
            _glassScanTileX = px;
            _glassScanTileY = py;

            int minX = Math.Max(1, px - 30);
            int maxX = Math.Min(Main.maxTilesX - 2, px + 30);
            int minY = Math.Max(1, py - 30);
            int maxY = Math.Min(Main.maxTilesY - 2, py + 30);

            bool found = false;
            for (int x = minX; x <= maxX && !found; x++)
            {
                for (int y = minY; y <= maxY; y++)
                {
                    Tile tile = Main.tile[x, y];
                    ushort wt = tile.WallType;
                    if (wt == WallID.Glass ||
                        wt == WallID.BlueStainedGlass ||
                        wt == WallID.GreenStainedGlass ||
                        wt == WallID.PurpleStainedGlass ||
                        wt == WallID.YellowStainedGlass ||
                        wt == WallID.RedStainedGlass)
                    {
                        found = true;
                        break;
                    }
                }
            }

            _glassWallNearby = found;
            return found;
        }

        // =====================================================================
        // 2. PlayerTargetSystem on-demand keepalive
        // =====================================================================
        private int SetupPlayerTarget(Assembly slrAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type ptType = slrAsm.GetType("StarlightRiver.Core.Systems.PlayerTargetSystem");
                if (ptType == null)
                    return 0;

                FieldInfo targetField = ptType.GetField("Target", sFlags);
                FieldInfo canUseField = ptType.GetField("canUseTarget", sFlags);
                if (targetField == null || targetField.FieldType != typeof(RenderTarget2D) ||
                    canUseField == null || canUseField.FieldType != typeof(bool))
                {
                    return 0;
                }

                MethodInfo drawTargets = ptType.GetMethod(
                    "DrawTargets",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_CheckMonoliths) },
                    null);
                MethodInfo getSrcRect = ptType.GetMethod(
                    "getPlayerTargetSourceRectangle",
                    sFlags,
                    null,
                    new[] { typeof(int) },
                    null);
                MethodInfo getPos = ptType.GetMethod(
                    "getPlayerTargetPosition",
                    sFlags,
                    null,
                    new[] { typeof(int) },
                    null);

                if (drawTargets == null || getSrcRect == null)
                    return 0;

                _getPlayerTarget = Expression.Lambda<Func<RenderTarget2D>>(Expression.Field(null, targetField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression bParam = Expression.Parameter(typeof(bool), "v");
                _setPlayerCanUseTarget = Expression.Lambda<Action<bool>>(
                    Expression.Assign(Expression.Field(null, canUseField), bParam), bParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                int hooked = 0;

                MonoModHooks.Add(
                    drawTargets,
                    (Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>)OnPlayerTargetDrawTargets);
                hooked++;

                MonoModHooks.Add(
                    getSrcRect,
                    (Func<Func<int, Rectangle>, int, Rectangle>)OnGetPlayerTargetSourceRect);
                hooked++;

                if (getPos != null && getPos.ReturnType == typeof(Vector2))
                {
                    MonoModHooks.Add(
                        getPos,
                        (Func<Func<int, Vector2>, int, Vector2>)OnGetPlayerTargetPos);
                    hooked++;
                }

                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarlightRiverOpt PlayerTargetSystem skipped: {ex.Message}");
                return 0;
            }
        }

        private static Rectangle OnGetPlayerTargetSourceRect(Func<int, Rectangle> orig, int whoAmI)
        {
            if (!_inDrawPlayerTarget)
                _playerTargetKeepAliveFrames = 30;
            return orig(whoAmI);
        }

        private static Vector2 OnGetPlayerTargetPos(Func<int, Vector2> orig, int whoAmI)
        {
            if (!_inDrawPlayerTarget)
                _playerTargetKeepAliveFrames = 30;
            return orig(whoAmI);
        }

        private static void OnPlayerTargetDrawTargets(
            Action<object, On_Main.orig_CheckMonoliths> orig,
            object self,
            On_Main.orig_CheckMonoliths origMonoliths)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu)
            {
                int activePlayers = 0;
                Player[] players = Main.player;
                if (players != null)
                {
                    int lim = Math.Min(Main.maxPlayers, players.Length);
                    for (int i = 0; i < lim; i++)
                    {
                        Player p = players[i];
                        if (p != null && p.active)
                            activePlayers++;
                    }
                }

                bool needsInit = !_playerTargetInitialized || activePlayers != _lastActivePlayerCount;

                if (activePlayers == 0)
                {
                    origMonoliths();
                    _setPlayerCanUseTarget?.Invoke(true);
                    return;
                }

                if (needsInit || _playerTargetKeepAliveFrames > 0)
                {
                    if (_playerTargetKeepAliveFrames > 0)
                        _playerTargetKeepAliveFrames--;

                    _playerTargetInitialized = true;
                    _lastActivePlayerCount = activePlayers;
                    _playerTargetNeedsClear = true;

                    _inDrawPlayerTarget = true;
                    try
                    {
                        orig(self, origMonoliths);
                    }
                    finally
                    {
                        _inDrawPlayerTarget = false;
                    }
                    return;
                }

                // Dormant: run monolith chain, clear Target once on transition, keep canUseTarget = true
                origMonoliths();

                if (_playerTargetNeedsClear)
                {
                    _playerTargetNeedsClear = false;
                    RenderTarget2D rt = _getPlayerTarget?.Invoke();
                    GraphicsDevice gd = Main.graphics?.GraphicsDevice;
                    if (rt != null && !rt.IsDisposed && gd != null)
                    {
                        RenderTargetBinding[] prev = gd.GetRenderTargets();
                        try
                        {
                            gd.SetRenderTarget(rt);
                            gd.Clear(Color.Transparent);
                        }
                        finally
                        {
                            try { gd.SetRenderTargets(prev); } catch { }
                        }
                    }
                }

                _setPlayerCanUseTarget?.Invoke(true);
                return;
            }

            orig(self, origMonoliths);
        }

        // =====================================================================
        // 3. ScreenTargetHandler lazy GetRenderTargets / SetRenderTargets
        // =====================================================================
        private int SetupScreenTargetHandler(Assembly slrAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type handlerType = slrAsm.GetType("StarlightRiver.Core.Systems.ScreenTargetSystem.ScreenTargetHandler");
                Type targetType = slrAsm.GetType("StarlightRiver.Core.Systems.ScreenTargetSystem.ScreenTarget");
                if (handlerType == null || targetType == null)
                    return 0;

                FieldInfo targetsField = handlerType.GetField("targets", sFlags);
                FieldInfo semField = handlerType.GetField("targetSem", sFlags);
                MethodInfo renderMethod = handlerType.GetMethod(
                    "RenderScreens",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_CheckMonoliths) },
                    null);

                if (targetsField == null || semField == null || renderMethod == null)
                    return 0;

                Type bridgeType = typeof(ScreenTargetRenderBridge<>).MakeGenericType(targetType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo hookMethod = bridgeType.GetMethod("OnRenderScreens", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || hookMethod == null)
                    return 0;

                bool ok = (bool)initMethod.Invoke(null, new object[] { targetsField, semField });
                if (!ok)
                    return 0;

                if (clearMethod != null)
                    _clearScreenTargetBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                MonoModHooks.Add(
                    renderMethod,
                    (Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>)
                        Delegate.CreateDelegate(
                            typeof(Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>),
                            hookMethod));

                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarlightRiverOpt ScreenTargetHandler skipped: {ex.Message}");
                return 0;
            }
        }

        // =====================================================================
        // 4. MetaballSystem & PixelationSystem zero-alloc draw loops
        // =====================================================================
        private int SetupMetaballSystem(Assembly slrAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type sysType = slrAsm.GetType("StarlightRiver.Core.Systems.MetaballSystem.MetaballSystem");
                Type actorType = slrAsm.GetType("StarlightRiver.Core.Systems.MetaballSystem.MetaballActor");
                if (sysType == null || actorType == null)
                    return 0;

                FieldInfo actorsField = sysType.GetField("actors", sFlags);
                FieldInfo semField = sysType.GetField("actorsSem", sFlags);
                MethodInfo drawTargets = sysType.GetMethod(
                    "DrawTargets",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_DrawNPCs), typeof(Main), typeof(bool) },
                    null);

                if (actorsField == null || semField == null || drawTargets == null)
                    return 0;

                Type bridgeType = typeof(MetaballDrawBridge<>).MakeGenericType(actorType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo hookMethod = bridgeType.GetMethod("OnDrawTargets", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || hookMethod == null)
                    return 0;

                bool ok = (bool)initMethod.Invoke(null, new object[] { actorsField, semField });
                if (!ok)
                    return 0;

                if (clearMethod != null)
                    _clearMetaballBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                MonoModHooks.Add(
                    drawTargets,
                    (Action<Action<object, On_Main.orig_DrawNPCs, Main, bool>, object, On_Main.orig_DrawNPCs, Main, bool>)
                        Delegate.CreateDelegate(
                            typeof(Action<Action<object, On_Main.orig_DrawNPCs, Main, bool>, object, On_Main.orig_DrawNPCs, Main, bool>),
                            hookMethod));

                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarlightRiverOpt MetaballSystem skipped: {ex.Message}");
                return 0;
            }
        }

        private int SetupPixelationSystem(Assembly slrAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type sysType = slrAsm.GetType("StarlightRiver.Core.Systems.PixelationSystem.PixelationSystem");
                Type targetType = slrAsm.GetType("StarlightRiver.Core.Systems.PixelationSystem.PixelationTarget");
                if (sysType == null || targetType == null)
                    return 0;

                FieldInfo targetsField = sysType.GetField("pixelationTargets", iFlags);
                MethodInfo drawTargetMethod = sysType.GetMethod(
                    "DrawTarget",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { targetType, typeof(SpriteBatch), typeof(bool) },
                    null);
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

                if (targetsField == null || drawTargetMethod == null || drawTargets == null || drawDust == null)
                    return 0;

                Type bridgeType = typeof(PixelationDrawBridge<,>).MakeGenericType(sysType, targetType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo hookTargets = bridgeType.GetMethod("OnDrawTargets", BindingFlags.Static | BindingFlags.Public);
                MethodInfo hookDust = bridgeType.GetMethod("OnDrawDustTargets", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || hookTargets == null || hookDust == null)
                    return 0;

                bool ok = (bool)initMethod.Invoke(null, new object[] { targetsField, drawTargetMethod });
                if (!ok)
                    return 0;

                if (clearMethod != null)
                    _clearPixelationBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                Type origTargetsType = typeof(Action<,,,,>).MakeGenericType(
                    sysType, typeof(On_Main.orig_DrawCachedProjs), typeof(Main), typeof(List<int>), typeof(bool));
                Type hookTargetsType = typeof(Action<,,,,,>).MakeGenericType(
                    origTargetsType, sysType, typeof(On_Main.orig_DrawCachedProjs), typeof(Main), typeof(List<int>), typeof(bool));
                MonoModHooks.Add(drawTargets, Delegate.CreateDelegate(hookTargetsType, hookTargets));

                Type origDustType = typeof(Action<,,>).MakeGenericType(sysType, typeof(On_Main.orig_DrawDust), typeof(Main));
                Type hookDustType = typeof(Action<,,,>).MakeGenericType(origDustType, sysType, typeof(On_Main.orig_DrawDust), typeof(Main));
                MonoModHooks.Add(drawDust, Delegate.CreateDelegate(hookDustType, hookDust));

                return 2;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarlightRiverOpt PixelationSystem skipped: {ex.Message}");
                return 0;
            }
        }

        // =====================================================================
        // 5. TempleLensSystem.Active & GrayGooProj.NPCTarget.activeFunct
        // =====================================================================
        private int SetupTempleLensAndGrayGoo(Mod slrMod, Assembly slrAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                if (slrMod.TryFind<ModBuff>("Illuminant", out ModBuff illum) &&
                    slrMod.TryFind<ModBuff>("Exposed", out ModBuff exposed))
                {
                    Type lensType = slrAsm.GetType("StarlightRiver.Content.Items.UndergroundTemple.TempleLensSystem");
                    MethodInfo getActive = lensType?.GetProperty("Active", sFlags)?.GetGetMethod(true);
                    if (getActive != null && getActive.ReturnType == typeof(bool))
                    {
                        _illuminantBuffType = illum.Type;
                        _exposedBuffType = exposed.Type;
                        MonoModHooks.Add(getActive, (Func<Func<bool>, bool>)OnGetTempleLensActive);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarlightRiverOpt TempleLensSystem skipped: {ex.Message}");
            }

            try
            {
                if (slrMod.TryFind<ModProjectile>("GrayGooProj", out ModProjectile gooProj))
                {
                    Type gooType = slrAsm.GetType("StarlightRiver.Content.Items.Magnet.GrayGooProj");
                    FieldInfo npcTargetField = gooType?.GetField("NPCTarget", sFlags);
                    Type stType = slrAsm.GetType("StarlightRiver.Core.Systems.ScreenTargetSystem.ScreenTarget");
                    FieldInfo activeField = stType?.GetField("activeFunct", iFlags);
                    object targetObj = npcTargetField?.GetValue(null);

                    if (targetObj != null && activeField != null && activeField.FieldType == typeof(Func<bool>) &&
                        activeField.GetValue(targetObj) is Func<bool> origActive)
                    {
                        _grayGooProjFlag = EntityCensusSystem.RegisterProjType(gooProj.Type);
                        _grayGooTargetObj = targetObj;
                        if (_screenTargetActiveField == null)
                            _screenTargetActiveField = activeField;
                        _origGrayGooActive = origActive;

                        activeField.SetValue(targetObj, (Func<bool>)WrappedGrayGooActive);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarlightRiverOpt GrayGooProj skipped: {ex.Message}");
            }

            return hooked;
        }

        private static bool OnGetTempleLensActive(Func<bool> orig)
        {
            if (!OptimizerCache.ConfigLoaded || _illuminantBuffType < 0 || _exposedBuffType < 0)
                return orig();

            if (Main.gameMenu)
                return false;

            uint tick = Main.GameUpdateCount;
            if (tick == _templeLensScanTick)
                return _templeLensActiveCached;

            _templeLensScanTick = tick;
            bool found = false;
            NPC[] npcs = Main.npc;
            if (npcs != null)
            {
                int lim = Math.Min(Main.maxNPCs, npcs.Length);
                int b1 = _illuminantBuffType;
                int b2 = _exposedBuffType;
                for (int i = 0; i < lim; i++)
                {
                    NPC n = npcs[i];
                    if (n != null && n.active && (n.HasBuff(b1) || n.HasBuff(b2)))
                    {
                        found = true;
                        break;
                    }
                }
            }

            _templeLensActiveCached = found;
            return found;
        }

        private static bool WrappedGrayGooActive()
        {
            if (!OptimizerCache.ConfigLoaded || _grayGooProjFlag == 0UL)
                return _origGrayGooActive != null && _origGrayGooActive();

            if (Main.gameMenu)
                return false;

            return EntityCensusSystem.HasProjFlag(_grayGooProjFlag);
        }

        // =====================================================================
        // 6. LightingBuffer.RenderLightingQuad unmanaged RasterizerState leak fix
        // =====================================================================
        private int SetupLightingBufferLeakFix(Assembly slrAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type lbType = slrAsm.GetType("StarlightRiver.Core.Systems.LightingSystem.LightingBuffer");
                Type stType = slrAsm.GetType("StarlightRiver.Core.Systems.ScreenTargetSystem.ScreenTarget");
                Type loaderType = slrAsm.GetType("StarlightRiver.Core.Loaders.ShaderLoader");
                if (lbType == null || stType == null || loaderType == null)
                    return 0;

                MethodInfo renderQuad = lbType.GetMethod("RenderLightingQuad", sFlags, null, Type.EmptyTypes, null);
                MethodInfo setupQuad = lbType.GetMethod("SetupLightingQuadBuffer", sFlags, null, Type.EmptyTypes, null);
                FieldInfo tileTargetField = lbType.GetField("tileLightingTarget", sFlags);
                FieldInfo quadBufField = lbType.GetField("lightingQuadBuffer", sFlags);
                FieldInfo centerField = lbType.GetField("tileLightingCenter", sFlags);
                PropertyInfo rtProp = stType.GetProperty("RenderTarget", iFlags);
                MethodInfo getShaderMethod = loaderType.GetMethod("GetShader", sFlags, null, new[] { typeof(string) }, null);

                if (renderQuad == null || setupQuad == null || tileTargetField == null ||
                    quadBufField == null || centerField == null || rtProp == null ||
                    getShaderMethod == null || getShaderMethod.ReturnType != typeof(Asset<Effect>))
                {
                    return 0;
                }

                _getTileLightingTargetObj = Expression.Lambda<Func<object>>(
                    Expression.Convert(Expression.Field(null, tileTargetField), typeof(object)))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression objParam = Expression.Parameter(typeof(object), "t");
                _getScreenTargetRt = Expression.Lambda<Func<object, RenderTarget2D>>(
                    Expression.Property(Expression.Convert(objParam, stType), rtProp), objParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                _getLightingQuadBuffer = Expression.Lambda<Func<VertexBuffer>>(Expression.Field(null, quadBufField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                _setupLightingQuadBuffer = (Action)Delegate.CreateDelegate(typeof(Action), setupQuad);
                _getStarlightShader = (Func<string, Asset<Effect>>)Delegate.CreateDelegate(typeof(Func<string, Asset<Effect>>), getShaderMethod);

                _getTileLightingCenter = Expression.Lambda<Func<Vector2>>(Expression.Field(null, centerField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(renderQuad, (Action<Action>)OnRenderLightingQuad);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarlightRiverOpt LightingBuffer leak fix skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnRenderLightingQuad(Action orig)
        {
            if (Main.dedServ)
                return;

            if (!OptimizerCache.ConfigLoaded || _getTileLightingTargetObj == null || _getScreenTargetRt == null ||
                _getLightingQuadBuffer == null || _setupLightingQuadBuffer == null || _getStarlightShader == null ||
                _getTileLightingCenter == null)
            {
                orig();
                return;
            }

            object targetObj = _getTileLightingTargetObj();
            RenderTarget2D tileRt = targetObj != null ? _getScreenTargetRt(targetObj) : null;
            if (tileRt == null || tileRt.IsDisposed)
                return;

            VertexBuffer quadBuf = _getLightingQuadBuffer();
            if (quadBuf == null || quadBuf.IsDisposed)
            {
                _setupLightingQuadBuffer();
                quadBuf = _getLightingQuadBuffer();
                if (quadBuf == null || quadBuf.IsDisposed)
                    return;
            }

            Asset<Effect> asset = _getStarlightShader("LightShader");
            Effect upscaleEffect = asset?.Value;
            if (upscaleEffect == null)
                return;

            GraphicsDevice graphics = Main.instance?.GraphicsDevice;
            if (graphics == null)
                return;

            graphics.SetVertexBuffer(quadBuf);
            // Fix unmanaged GPU object leak: reuse static RasterizerState.CullNone instead of new RasterizerState() every frame
            graphics.RasterizerState = RasterizerState.CullNone;

            Vector2 center = _getTileLightingCenter();
            Vector2 offset = (Main.screenPosition - center) / new Vector2(Main.screenWidth, Main.screenHeight);

            upscaleEffect.Parameters["screenSize"]?.SetValue(new Vector2(Main.screenWidth, Main.screenHeight));
            upscaleEffect.Parameters["fullBufferSize"]?.SetValue(tileRt.Size() * 16f);
            upscaleEffect.Parameters["offset"]?.SetValue(offset);
            upscaleEffect.Parameters["sampleTexture"]?.SetValue(tileRt);
            Matrix transform = Main.LocalPlayer != null && Main.LocalPlayer.gravDir != 1f
                ? new Matrix(1f, 0f, 0f, 0f, 0f, -1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f)
                : Matrix.Identity;
            upscaleEffect.Parameters["transform"]?.SetValue(transform);

            EffectPassCollection passes = upscaleEffect.CurrentTechnique.Passes;
            for (int i = 0; i < passes.Count; i++)
            {
                passes[i].Apply();
                graphics.DrawPrimitives(PrimitiveType.TriangleList, 0, 2);
            }
        }

        // =====================================================================
        // 7. ParticleSystem.Resize VRAM leak fix
        // =====================================================================
        private int SetupParticleResizeLeakFix(Assembly slrAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type psType = slrAsm.GetType("StarlightRiver.Core.ParticleSystem");
                if (psType == null)
                    return 0;

                MethodInfo resizeMethod = psType.GetMethod("Resize", iFlags | BindingFlags.DeclaredOnly, null, new[] { typeof(int) }, null);
                FieldInfo vbField = psType.GetField("vertexBuffer", iFlags);
                FieldInfo ibField = psType.GetField("indexBuffer", iFlags);
                if (resizeMethod == null || vbField == null || ibField == null ||
                    vbField.FieldType != typeof(DynamicVertexBuffer) ||
                    ibField.FieldType != typeof(DynamicIndexBuffer))
                {
                    return 0;
                }

                ParameterExpression selfParam = Expression.Parameter(typeof(object), "s");
                _getParticleVb = Expression.Lambda<Func<object, DynamicVertexBuffer>>(
                    Expression.Field(Expression.Convert(selfParam, psType), vbField), selfParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getParticleIb = Expression.Lambda<Func<object, DynamicIndexBuffer>>(
                    Expression.Field(Expression.Convert(selfParam, psType), ibField), selfParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(resizeMethod, (Action<Action<object, int>, object, int>)OnParticleResize);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarlightRiverOpt ParticleSystem.Resize leak fix skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnParticleResize(Action<object, int> orig, object self, int newBufferSize)
        {
            DynamicVertexBuffer oldVb = null;
            DynamicIndexBuffer oldIb = null;
            if (!Main.dedServ && self != null)
            {
                oldVb = _getParticleVb?.Invoke(self);
                oldIb = _getParticleIb?.Invoke(self);
            }

            orig(self, newBufferSize);

            if ((oldVb != null && !oldVb.IsDisposed) || (oldIb != null && !oldIb.IsDisposed))
            {
                Main.QueueMainThreadAction(() =>
                {
                    try
                    {
                        DynamicVertexBuffer curVb = _getParticleVb?.Invoke(self);
                        if (oldVb != null && !oldVb.IsDisposed && !ReferenceEquals(curVb, oldVb))
                            oldVb.Dispose();
                    }
                    catch { }

                    try
                    {
                        DynamicIndexBuffer curIb = _getParticleIb?.Invoke(self);
                        if (oldIb != null && !oldIb.IsDisposed && !ReferenceEquals(curIb, oldIb))
                            oldIb.Dispose();
                    }
                    catch { }
                });
            }
        }

        // =====================================================================
        // 8. Save-guarded GraphicsConfig sync
        // =====================================================================
        private bool BindClientConfig(Assembly slrAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type cfgType = slrAsm.GetType("StarlightRiver.Content.Configs.GraphicsConfig");
                if (cfgType == null)
                    return false;

                FieldInfo shakeField = cfgType.GetField("ScreenshakeMult", iFlags);
                FieldInfo pollField = cfgType.GetField("LightingPollRate", iFlags);
                FieldInfo reflField = cfgType.GetField("ReflectionConfig", iFlags);

                if (shakeField == null && pollField == null && reflField == null)
                    return false;

                _cfgType = cfgType;
                _cfgShakeField = shakeField != null && shakeField.FieldType == typeof(float) ? shakeField : null;
                _cfgLightingPollField = pollField != null && pollField.FieldType == typeof(int) ? pollField : null;
                _cfgReflectionField = reflField;

                if (reflField != null)
                {
                    Type rt = reflField.FieldType;
                    _reflOnField = rt.GetField("ReflectionsOn", iFlags);
                    _reflProjOnField = rt.GetField("ProjReflectionsOn", iFlags);
                    _reflDustOnField = rt.GetField("DustReflectionsOn", iFlags);
                }

                OptimizerCache.RegisterExternalConfigGuard(RestoreClientConfig, OnExternalConfigSaved);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarlightRiverOpt GraphicsConfig bind skipped: {ex.Message}");
                return false;
            }
        }

        private static bool EnsureConfigInstance()
        {
            if (_cfgInstance != null)
                return true;
            if (_cfgType == null)
                return false;

            try
            {
                MethodInfo getInst = typeof(ModContent).GetMethod(
                    "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                object inst = getInst?.MakeGenericMethod(_cfgType).Invoke(null, null);
                if (inst == null)
                {
                    _cfgType = null;
                    return false;
                }

                if (inst is ModConfig mc && mc.Mode != ConfigScope.ClientSide)
                {
                    _cfgType = null;
                    return false;
                }

                _cfgInstance = inst;
                SnapshotOriginalsFrom(inst);
                return true;
            }
            catch
            {
                _cfgType = null;
                return false;
            }
        }

        private static void SnapshotOriginalsFrom(object source)
        {
            if (source == null)
                return;

            try
            {
                if (_cfgShakeField != null && !_hasOrigShake)
                {
                    _origShake = (float)_cfgShakeField.GetValue(source);
                    _hasOrigShake = true;
                }

                if (_cfgLightingPollField != null && !_hasOrigLightingPoll)
                {
                    _origLightingPoll = (int)_cfgLightingPollField.GetValue(source);
                    _hasOrigLightingPoll = true;
                }

                if (_cfgReflectionField != null && !_hasOrigRefl)
                {
                    object refl = _cfgReflectionField.GetValue(source);
                    if (refl != null)
                    {
                        if (_reflOnField != null) _origReflOn = (bool)_reflOnField.GetValue(refl);
                        if (_reflProjOnField != null) _origReflProjOn = (bool)_reflProjOnField.GetValue(refl);
                        if (_reflDustOnField != null) _origReflDustOn = (bool)_reflDustOnField.GetValue(refl);
                        _hasOrigRefl = true;
                    }
                }
            }
            catch { }
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !_active || !OptimizerCache.ConfigLoaded || Main.gameMenu)
                return;

            if (OptimizerCache.ExternalConfigUiOpen || _cfgType == null)
                return;

            uint rev = OptimizerCache.ConfigRevision;
            int tier = OptimizerCache.EffectiveProfileQualityTier;
            bool boss = OptimizerCache.IsBossStormRuntimeActive;
            bool stress = OptimizerCache.AdaptiveStressHeavy;

            if (rev == _lastCfgRev && tier == _lastCfgTier && boss == _lastCfgBoss && stress == _lastCfgStress && _cfgInstance != null)
                return;

            if (!EnsureConfigInstance())
                return;

            _lastCfgRev = rev;
            _lastCfgTier = tier;
            _lastCfgBoss = boss;
            _lastCfgStress = stress;

            SyncClientConfig(tier, boss, stress);
        }

        private static void SyncClientConfig(int tier, bool boss, bool stress)
        {
            if (_cfgInstance == null)
                return;

            try
            {
                bool preserveVanilla = OptimizerCache.PreserveVanillaVisuals;

                if (_cfgShakeField != null && _hasOrigShake)
                {
                    bool killShake = OptimizerCache.DisableCalamityScreenshake && !preserveVanilla;
                    float targetShake = killShake ? 0f : _origShake;
                    if (Math.Abs((float)_cfgShakeField.GetValue(_cfgInstance) - targetShake) > 0.001f)
                    {
                        _cfgShakeField.SetValue(_cfgInstance, targetShake);
                        if (killShake) _cfgApplied = true;
                    }
                }

                if (_cfgLightingPollField != null && _hasOrigLightingPoll)
                {
                    int targetPoll = _origLightingPoll;
                    if (!preserveVanilla && OptimizerCache.ModBossVisualReduction)
                    {
                        if (tier == 0 || stress)
                            targetPoll = Math.Max(_origLightingPoll, 20);
                        else if (tier == 1 || boss)
                            targetPoll = Math.Max(_origLightingPoll, 15);
                        else if (tier == 2)
                            targetPoll = Math.Max(_origLightingPoll, 10);
                    }

                    if ((int)_cfgLightingPollField.GetValue(_cfgInstance) != targetPoll)
                    {
                        _cfgLightingPollField.SetValue(_cfgInstance, targetPoll);
                        if (targetPoll != _origLightingPoll) _cfgApplied = true;
                    }
                }

                if (_cfgReflectionField != null && _hasOrigRefl)
                {
                    object refl = _cfgReflectionField.GetValue(_cfgInstance);
                    if (refl != null)
                    {
                        bool disableAllRefl = !preserveVanilla && OptimizerCache.ModBossVisualReduction && (tier == 0 || stress);
                        bool trimHeavyRefl = !preserveVanilla && OptimizerCache.ModBossVisualReduction && (tier <= 1 || boss || stress);

                        bool wantReflOn = disableAllRefl ? false : _origReflOn;
                        bool wantProjOn = trimHeavyRefl ? false : _origReflProjOn;
                        bool wantDustOn = trimHeavyRefl ? false : _origReflDustOn;

                        if (_reflOnField != null && (bool)_reflOnField.GetValue(refl) != wantReflOn)
                        {
                            _reflOnField.SetValue(refl, wantReflOn);
                            if (wantReflOn != _origReflOn) _cfgApplied = true;
                        }

                        if (_reflProjOnField != null && (bool)_reflProjOnField.GetValue(refl) != wantProjOn)
                        {
                            _reflProjOnField.SetValue(refl, wantProjOn);
                            if (wantProjOn != _origReflProjOn) _cfgApplied = true;
                        }

                        if (_reflDustOnField != null && (bool)_reflDustOnField.GetValue(refl) != wantDustOn)
                        {
                            _reflDustOnField.SetValue(refl, wantDustOn);
                            if (wantDustOn != _origReflDustOn) _cfgApplied = true;
                        }
                    }
                }
            }
            catch { }
        }

        private static void RestoreClientConfig()
        {
            if (!_cfgApplied || _cfgInstance == null)
                return;

            try
            {
                if (_cfgShakeField != null && _hasOrigShake)
                    _cfgShakeField.SetValue(_cfgInstance, _origShake);
                if (_cfgLightingPollField != null && _hasOrigLightingPoll)
                    _cfgLightingPollField.SetValue(_cfgInstance, _origLightingPoll);
                if (_cfgReflectionField != null && _hasOrigRefl)
                {
                    object refl = _cfgReflectionField.GetValue(_cfgInstance);
                    if (refl != null)
                    {
                        _reflOnField?.SetValue(refl, _origReflOn);
                        _reflProjOnField?.SetValue(refl, _origReflProjOn);
                        _reflDustOnField?.SetValue(refl, _origReflDustOn);
                    }
                }
            }
            catch { }

            _cfgApplied = false;
            _lastCfgRev = uint.MaxValue;
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null || _cfgType == null || saved.GetType() != _cfgType)
                return;

            // Keep _cfgInstance bound to the live ModContent.GetInstance<T>() singleton;
            // only snapshot the user's new saved values from the UI pendingConfig copy.
            _hasOrigShake = false;
            _hasOrigLightingPoll = false;
            _hasOrigRefl = false;
            _cfgApplied = false;
            _lastCfgRev = uint.MaxValue;
            SnapshotOriginalsFrom(saved);
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreClientConfig();
            _glassScanTick = uint.MaxValue;
            _glassScanTileX = int.MinValue;
            _glassScanTileY = int.MinValue;
            _glassWallNearby = false;
            _playerTargetKeepAliveFrames = 0;
            _playerTargetInitialized = false;
            _playerTargetNeedsClear = false;
            _lastActivePlayerCount = -1;
            _templeLensScanTick = uint.MaxValue;
            _templeLensActiveCached = false;
        }

        public override void Unload()
        {
            RestoreClientConfig();

            // Restore wrapped ScreenTarget.activeFunct delegates so StarlightRiver holds no stale references
            try
            {
                if (_bgNormalMapTargetObj != null && _screenTargetActiveField != null && _origBgNormalMapActive != null)
                    _screenTargetActiveField.SetValue(_bgNormalMapTargetObj, _origBgNormalMapActive);
            }
            catch { }

            try
            {
                if (_grayGooTargetObj != null && _screenTargetActiveField != null && _origGrayGooActive != null)
                    _screenTargetActiveField.SetValue(_grayGooTargetObj, _origGrayGooActive);
            }
            catch { }

            _clearScreenTargetBridge?.Invoke();
            _clearScreenTargetBridge = null;
            _clearMetaballBridge?.Invoke();
            _clearMetaballBridge = null;
            _clearPixelationBridge?.Invoke();
            _clearPixelationBridge = null;

            _active = false;
            _getBgDrawReflectables = null;
            _setBgCanUseTarget = null;
            _getBgNormalMapEvent = null;
            _cachedBgNormalMapDel = null;
            _cachedBgNormalMapMulti = false;
            _bgNormalMapTargetObj = null;
            _screenTargetActiveField = null;
            _origBgNormalMapActive = null;
            _glassScanTick = uint.MaxValue;
            _glassScanTileX = int.MinValue;
            _glassScanTileY = int.MinValue;
            _glassWallNearby = false;

            _getPlayerTarget = null;
            _setPlayerCanUseTarget = null;
            _playerTargetKeepAliveFrames = 0;
            _playerTargetInitialized = false;
            _playerTargetNeedsClear = false;
            _lastActivePlayerCount = -1;
            _inDrawPlayerTarget = false;

            _illuminantBuffType = -1;
            _exposedBuffType = -1;
            _templeLensScanTick = uint.MaxValue;
            _templeLensActiveCached = false;

            _grayGooProjFlag = 0UL;
            _grayGooTargetObj = null;
            _origGrayGooActive = null;

            _getTileLightingTargetObj = null;
            _getScreenTargetRt = null;
            _getLightingQuadBuffer = null;
            _setupLightingQuadBuffer = null;
            _getStarlightShader = null;
            _getTileLightingCenter = null;

            _getParticleVb = null;
            _getParticleIb = null;

            _cfgType = null;
            _cfgInstance = null;
            _cfgShakeField = null;
            _cfgLightingPollField = null;
            _cfgReflectionField = null;
            _reflOnField = null;
            _reflProjOnField = null;
            _reflDustOnField = null;
            _hasOrigShake = false;
            _hasOrigLightingPoll = false;
            _hasOrigRefl = false;
            _cfgApplied = false;
            _lastCfgRev = uint.MaxValue;
            _lastCfgTier = -1;
            _lastCfgBoss = false;
            _lastCfgStress = false;
        }

        // =====================================================================
        // Generic Zero-Alloc Bridges
        // =====================================================================
        private static class ScreenTargetRenderBridge<TTarget> where TTarget : class
        {
            private static Func<List<TTarget>> _getTargets;
            private static Func<Semaphore> _getSem;
            private static Func<TTarget, bool> _getAllowOnMenu;
            private static Func<TTarget, Action<SpriteBatch>> _getDrawFunct;
            private static Func<TTarget, Func<bool>> _getActiveFunct;
            private static Func<TTarget, RenderTarget2D> _getRt;

            public static bool Initialize(FieldInfo targetsField, FieldInfo semField)
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type t = typeof(TTarget);

                FieldInfo allowField = t.GetField("allowOnMenu", iFlags);
                FieldInfo drawField = t.GetField("drawFunct", iFlags);
                FieldInfo activeField = t.GetField("activeFunct", iFlags);
                PropertyInfo rtProp = t.GetProperty("RenderTarget", iFlags);

                if (allowField == null || drawField == null || activeField == null || rtProp == null)
                    return false;

                _getTargets = Expression.Lambda<Func<List<TTarget>>>(Expression.Field(null, targetsField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getSem = Expression.Lambda<Func<Semaphore>>(Expression.Field(null, semField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression p = Expression.Parameter(t, "x");
                _getAllowOnMenu = Expression.Lambda<Func<TTarget, bool>>(Expression.Field(p, allowField), p)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getDrawFunct = Expression.Lambda<Func<TTarget, Action<SpriteBatch>>>(Expression.Field(p, drawField), p)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getActiveFunct = Expression.Lambda<Func<TTarget, Func<bool>>>(Expression.Field(p, activeField), p)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getRt = Expression.Lambda<Func<TTarget, RenderTarget2D>>(Expression.Property(p, rtProp), p)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                return true;
            }

            public static void Clear()
            {
                _getTargets = null;
                _getSem = null;
                _getAllowOnMenu = null;
                _getDrawFunct = null;
                _getActiveFunct = null;
                _getRt = null;
            }

            public static void OnRenderScreens(
                Action<object, On_Main.orig_CheckMonoliths> orig,
                object self,
                On_Main.orig_CheckMonoliths origMonoliths)
            {
                if (!OptimizerCache.ConfigLoaded || _getTargets == null || _getSem == null)
                {
                    orig(self, origMonoliths);
                    return;
                }

                origMonoliths();

                if (Main.dedServ)
                    return;

                Semaphore sem = _getSem();
                List<TTarget> list = _getTargets();
                GraphicsDevice gd = Main.graphics?.GraphicsDevice;
                if (sem == null || list == null || gd == null)
                    return;

                RenderTargetBinding[] bindings = null;
                bool anyRendered = false;

                sem.WaitOne();
                try
                {
                    int count = list.Count;
                    for (int i = 0; i < count; i++)
                    {
                        TTarget target = list[i];
                        if (target == null)
                            continue;

                        if (Main.gameMenu && !_getAllowOnMenu(target))
                            continue;

                        Action<SpriteBatch> drawFunct = _getDrawFunct(target);
                        if (drawFunct == null)
                            continue;

                        Func<bool> activeFunct = _getActiveFunct(target);
                        if (activeFunct == null || !activeFunct())
                            continue;

                        RenderTarget2D rt = _getRt(target);
                        if (rt == null || rt.IsDisposed)
                            continue;

                        if (!anyRendered)
                        {
                            bindings = gd.GetRenderTargets();
                            anyRendered = true;
                        }

                        Main.spriteBatch.Begin(default, default, Main.DefaultSamplerState, default, RasterizerState.CullNone, default);
                        try
                        {
                            gd.SetRenderTarget(rt);
                            gd.Clear(Color.Transparent);

                            drawFunct(Main.spriteBatch);
                        }
                        finally
                        {
                            Main.spriteBatch.End();
                        }
                    }
                }
                finally
                {
                    if (anyRendered)
                    {
                        try { gd.SetRenderTargets(bindings); } catch { }
                    }

                    sem.Release();
                }
            }
        }

        private static class MetaballDrawBridge<TActor> where TActor : class
        {
            private static Func<List<TActor>> _getActors;
            private static Func<Semaphore> _getSem;
            private static Func<TActor, bool> _getOverEnemies;
            private static Action<TActor, SpriteBatch> _drawTarget;

            public static bool Initialize(FieldInfo actorsField, FieldInfo semField)
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type t = typeof(TActor);

                PropertyInfo overProp = t.GetProperty("OverEnemies", iFlags);
                MethodInfo drawMethod = t.GetMethod("DrawTarget", iFlags, null, new[] { typeof(SpriteBatch) }, null);
                if (overProp == null || drawMethod == null)
                    return false;

                _getActors = Expression.Lambda<Func<List<TActor>>>(Expression.Field(null, actorsField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getSem = Expression.Lambda<Func<Semaphore>>(Expression.Field(null, semField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression a = Expression.Parameter(t, "a");
                ParameterExpression sb = Expression.Parameter(typeof(SpriteBatch), "sb");
                _getOverEnemies = Expression.Lambda<Func<TActor, bool>>(Expression.Property(a, overProp), a)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _drawTarget = Expression.Lambda<Action<TActor, SpriteBatch>>(Expression.Call(a, drawMethod, sb), a, sb)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                return true;
            }

            public static void Clear()
            {
                _getActors = null;
                _getSem = null;
                _getOverEnemies = null;
                _drawTarget = null;
            }

            public static void OnDrawTargets(
                Action<object, On_Main.orig_DrawNPCs, Main, bool> orig,
                object self,
                On_Main.orig_DrawNPCs origDrawNpcs,
                Main main,
                bool behindTiles)
            {
                if (!OptimizerCache.ConfigLoaded || _getActors == null || _getSem == null)
                {
                    orig(self, origDrawNpcs, main, behindTiles);
                    return;
                }

                if (behindTiles)
                    DrawMatching(false);

                origDrawNpcs(main, behindTiles);

                if (!behindTiles)
                    DrawMatching(true);
            }

            private static void DrawMatching(bool overEnemies)
            {
                Semaphore sem = _getSem();
                List<TActor> actors = _getActors();
                if (sem == null || actors == null)
                    return;

                sem.WaitOne();
                try
                {
                    int count = actors.Count;
                    SpriteBatch sb = Main.spriteBatch;
                    for (int i = 0; i < count; i++)
                    {
                        TActor actor = actors[i];
                        if (actor != null && _getOverEnemies(actor) == overEnemies)
                            _drawTarget(actor, sb);
                    }
                }
                finally
                {
                    sem.Release();
                }
            }
        }

        private static class PixelationDrawBridge<TSystem, TTarget>
            where TSystem : class
            where TTarget : class
        {
            private static Func<TSystem, List<TTarget>> _getTargets;
            private static Func<TTarget, bool> _getActive;
            private static Func<TTarget, int> _getRenderTypeInt;
            private static Action<TSystem, TTarget, SpriteBatch, bool> _drawTarget;
            private static int _layerUnderTiles = int.MinValue;
            private static int _layerUnderNpcs = int.MinValue;
            private static int _layerUnderProjs = int.MinValue;
            private static int _layerOverPlayers = int.MinValue;
            private static int _layerOverWires = int.MinValue;
            private static int _layerDusts = int.MinValue;

            public static bool Initialize(FieldInfo targetsField, MethodInfo drawTargetMethod)
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type st = typeof(TSystem);
                Type tt = typeof(TTarget);

                PropertyInfo activeProp = tt.GetProperty("Active", iFlags);
                FieldInfo renderTypeField = tt.GetField("renderType", iFlags);
                if (activeProp == null || renderTypeField == null || !renderTypeField.FieldType.IsEnum)
                    return false;

                Type enumType = renderTypeField.FieldType;
                if (!TryParseEnumInt(enumType, "UnderTiles", out _layerUnderTiles) ||
                    !TryParseEnumInt(enumType, "UnderNPCs", out _layerUnderNpcs) ||
                    !TryParseEnumInt(enumType, "UnderProjectiles", out _layerUnderProjs) ||
                    !TryParseEnumInt(enumType, "OverPlayers", out _layerOverPlayers) ||
                    !TryParseEnumInt(enumType, "OverWiresUI", out _layerOverWires) ||
                    !TryParseEnumInt(enumType, "Dusts", out _layerDusts))
                {
                    return false;
                }

                ParameterExpression s = Expression.Parameter(st, "s");
                ParameterExpression t = Expression.Parameter(tt, "t");
                ParameterExpression sb = Expression.Parameter(typeof(SpriteBatch), "sb");
                ParameterExpression endSb = Expression.Parameter(typeof(bool), "endSb");

                _getTargets = Expression.Lambda<Func<TSystem, List<TTarget>>>(Expression.Field(s, targetsField), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getActive = Expression.Lambda<Func<TTarget, bool>>(Expression.Property(t, activeProp), t)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getRenderTypeInt = Expression.Lambda<Func<TTarget, int>>(
                    Expression.Convert(Expression.Field(t, renderTypeField), typeof(int)), t)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _drawTarget = Expression.Lambda<Action<TSystem, TTarget, SpriteBatch, bool>>(
                    Expression.Call(s, drawTargetMethod, t, sb, endSb), s, t, sb, endSb)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                return true;
            }

            private static bool TryParseEnumInt(Type enumType, string name, out int value)
            {
                value = int.MinValue;
                if (!Enum.TryParse(enumType, name, false, out object parsed) || parsed == null)
                    return false;

                value = Convert.ToInt32(parsed);
                return true;
            }

            public static void Clear()
            {
                _getTargets = null;
                _getActive = null;
                _getRenderTypeInt = null;
                _drawTarget = null;
                _layerUnderTiles = int.MinValue;
                _layerUnderNpcs = int.MinValue;
                _layerUnderProjs = int.MinValue;
                _layerOverPlayers = int.MinValue;
                _layerOverWires = int.MinValue;
                _layerDusts = int.MinValue;
            }

            public static void OnDrawTargets(
                Action<TSystem, On_Main.orig_DrawCachedProjs, Main, List<int>, bool> orig,
                TSystem self,
                On_Main.orig_DrawCachedProjs origDrawCachedProjs,
                Main main,
                List<int> projCache,
                bool startSpriteBatch)
            {
                if (!OptimizerCache.ConfigLoaded || _getTargets == null)
                {
                    orig(self, origDrawCachedProjs, main, projCache, startSpriteBatch);
                    return;
                }

                origDrawCachedProjs(main, projCache, startSpriteBatch);

                int layer = int.MinValue;
                if (ReferenceEquals(projCache, Main.instance.DrawCacheProjsBehindNPCsAndTiles))
                    layer = _layerUnderTiles;
                else if (ReferenceEquals(projCache, Main.instance.DrawCacheProjsBehindNPCs))
                    layer = _layerUnderNpcs;
                else if (ReferenceEquals(projCache, Main.instance.DrawCacheProjsBehindProjectiles))
                    layer = _layerUnderProjs;
                else if (ReferenceEquals(projCache, Main.instance.DrawCacheProjsOverPlayers))
                    layer = _layerOverPlayers;
                else if (ReferenceEquals(projCache, Main.instance.DrawCacheProjsOverWiresUI))
                    layer = _layerOverWires;

                if (layer == int.MinValue)
                    return;

                DrawMatchingLayer(self, layer, !startSpriteBatch);
            }

            public static void OnDrawDustTargets(
                Action<TSystem, On_Main.orig_DrawDust, Main> orig,
                TSystem self,
                On_Main.orig_DrawDust origDrawDust,
                Main main)
            {
                if (!OptimizerCache.ConfigLoaded || _getTargets == null)
                {
                    orig(self, origDrawDust, main);
                    return;
                }

                origDrawDust(main);
                if (_layerDusts != int.MinValue)
                    DrawMatchingLayer(self, _layerDusts, false);
            }

            private static void DrawMatchingLayer(TSystem self, int layer, bool endSpriteBatch)
            {
                List<TTarget> targets = _getTargets(self);
                if (targets == null)
                    return;

                int count = targets.Count;
                SpriteBatch sb = Main.spriteBatch;
                for (int i = 0; i < count; i++)
                {
                    TTarget target = targets[i];
                    if (target != null && _getActive(target) && _getRenderTypeInt(target) == layer)
                        _drawTarget(self, target, sb, endSpriteBatch);
                }
            }
        }
    }
}
