using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Deep 100% visually lossless client-side optimizer for InfernumMode (companion to InfernumOptimizerSystem;
    /// zero overlap with tML-Pocket-Patches InfernumPerfPatch: never touches FilterCaptureDetourManager or PrimitiveBatchingSystem):
    /// 1. WaterScene &amp; DrawerManager.PrepareDrawerTargets lossless idle skip: fixes WaterScene inheriting
    ///    ShouldDrawThisFrame => true (eliminates full-screen RT + Voronoi shader + SetRenderTargets(null) x2 every frame!).
    /// 2. DrawCherishedSealocketHook.PrepareSealocketTarget &amp; DrawForcefields lossless idle skip (preserving
    ///    CalShadowHexesPlayer.DrawAllHexes): eliminates full-screen RT + full-screen additive blit every frame when inactive.
    /// 3. ShadowIllusionDrawSystem.PrepareShadowTargets lossless idle skip: eliminates full-screen RT + 2x 1000-proj
    ///    GlobalProjectile enumerations every frame when no ShadowIllusion/EyeOfMadnessProj/ShadowTendril exist.
    /// 4. TileLightingSystem.UpdateUI &amp; LargeLumenylCrystal.DefineCrystalDrawers lossless cache/throttle: eliminates
    ///    32,000 tile lookups/frame (even on Main Menu!) and 7,500-tile scans outside Abyss.
    /// 5. AEWShadowFormDrawSystem.WhatTheFuck &amp; ScreenOverlaysSystem (DrawAboveWaterProjectiles,
    ///    DrawSpecializedProjectileGroups, DrawCulledProjectiles) lossless idle skips: eliminates 5+ idle SpriteBatch
    ///    flushes, shader binds, and per-frame LINQ/List allocations while preserving exact BlendState.AlphaBlend restore.
    /// 6. FluidSimulatorManagementSystem.UpdateFields leak fix: stops permanent 14-RT-swap/frame RGBA32F GPU leak
    ///    after fighting Supreme Calamitas once (FireDrawer.ShouldUpdate is never reset upstream).
    /// 7. HellLavaBackgroundSystem.DrawSpecialLava bug fix: upstream uses `>= 0f` instead of `> 0f`, allocating
    ///    100+ LINQ .ToList()s and drawing invisible double-lava quads every frame in Underworld.
    /// 8. Utilities.DrawBloomLineTelegraph lossless off-screen &amp; zero-opacity cull.
    /// 9. Utilities.CreateMetaballsFromTexture GPU-to-CPU Texture2D.GetData() readback cache (bounded, world-cleared).
    /// 10. PrimitiveTrailCopy.GetTrailPoints O(N^2) lazy-LINQ -> O(N) pooled List buffer fix.
    /// 100% iOS/Android AOT-safe (PreferInterpretedExpressions).
    /// </summary>
    public class InfernumDeepOptimizerSystem : ModSystem
    {
        private static readonly List<IDisposable> _ownedHooks = new();

        // 1. WaterScene & DrawerManager
        private static object _waterSceneInstance;
        private static Type _waterSceneType;
        private static Func<bool> _getWaterMetaballShouldRender;
        private static Action _clearDrawerBridge;

        // 2. DrawCherishedSealocketHook
        private static Func<Player, string, float> _getInfernumPlayerFloat;
        private static Action<Player> _drawCalShadowHexes;
        private static uint _sealocketScanTick = uint.MaxValue;
        private static bool _anyForcefieldActive;

        // 3. ShadowIllusionDrawSystem (EntityCensus bitmask)
        private static ulong _shadowProjFlag;
        private static Action<bool> _setShadowProjsExist;
        private static Func<bool> _getShadowProjsExist;

        // 4. TileLightingSystem & LargeLumenylCrystal
        private static int _lumenylTileType = -1;
        private static int _lastTileScanX = int.MinValue;
        private static int _lastTileScanY = int.MinValue;
        private static uint _lastTileScanTick = uint.MaxValue;
        private static bool _hadLumenylInRange;
        private static Func<int> _getCrystalCacheCount;
        private static int _lastCrystalScanX = int.MinValue;
        private static int _lastCrystalScanY = int.MinValue;
        private static uint _lastCrystalScanTick = uint.MaxValue;

        // 5 & 6. AEWShadowFormDrawSystem & ScreenOverlaysSystem (EntityCensus bitmasks)
        private static ulong _aewHeadNpcFlag;
        private static Func<int> _getTopOfBlurCount;
        private static Func<int> _getTopOfBlurAddCount;
        private static Func<int> _getAewEyesCount;
        private static Func<int> _getColosseumPortalCount;
        private static ulong _aboveWaterProjFlag;
        private static ulong _specializedProjFlag;
        private static ulong _screenCullProjFlag;

        // 7. FluidSimulatorManagementSystem (SCal permanent RGBA32F leak fix)
        private static int _scalNpcType = -1;

        // 8. HellLavaBackgroundSystem (>= 0f bug fix, zero-alloc generic ValueCollection scan)
        private static Func<object, bool> _hasPositiveHellLava;
        private static Action _clearHellLavaBridge;
        private static Func<float> _getSignusBgIntensity;

        // 9. Utilities.DrawBloomLineTelegraph lossless off-screen & zero-opacity cull
        private static Action _clearBloomLineBridge;

        // 10. Utilities.CreateMetaballsFromTexture Texture2D.GetData() readback cache
        private const int MaxMetaballMaskCacheEntries = 256;
        private static readonly Dictionary<Texture2D, Color[]> MetaballMaskCache = new(64);
        private static readonly List<Texture2D> DisposedMaskPruneScratch = new(16);

        // 11. PrimitiveTrailCopy.GetTrailPoints O(N^2) lazy-LINQ -> O(N) pooled List buffer
        private static readonly List<Vector2> TrailPointsScratch = new(64);
        private static bool _trailPointsScratchInUse;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("InfernumMode");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (!ModLoader.TryGetMod("InfernumMode", out Mod infMod) || infMod.Code == null)
                return;

            Assembly infAsm = infMod.Code;
            int idleHooked = 0;

            idleHooked += SetupWaterSceneAndDrawerSkip(infAsm);
            idleHooked += SetupSealocketSkip(infAsm);
            idleHooked += SetupShadowIllusionSkip(infMod, infAsm);
            idleHooked += SetupTileLightingAndCrystalThrottle(infAsm);
            idleHooked += SetupAewAndScreenOverlaySkips(infMod, infAsm);
            idleHooked += SetupFluidSimLeakFix(infAsm);
            idleHooked += SetupHellLavaBugFix(infAsm);
            idleHooked += SetupBloomLineTelegraphCull(infAsm);

            if (idleHooked > 0)
                PatchHealthRegistry.RecordActive("Infernum.DeepIdle", "InfernumMode", idleHooked);

            int maskHooks = SetupMetaballMaskCache(infAsm);
            int trailHooks = SetupTrailPointsBuffer(infAsm);
            int hooked = idleHooked + maskHooks + trailHooks;

            if (hooked > 0)
            {
                Mod.Logger.Info(
                    $"InfernumDeepOpt: active ({hooked} lossless hook(s): idle={idleHooked}, metaballMask={maskHooks}, trailPoints={trailHooks}).");
            }
        }

        // =====================================================================
        // 1. WaterScene & DrawerManager.PrepareDrawerTargets lossless idle skip
        // =====================================================================
        private int SetupWaterSceneAndDrawerSkip(Assembly infAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type waterSceneType = infAsm.GetType("InfernumMode.Common.Graphics.Drawers.SceneDrawers.WaterScene");

            try
            {
                Type baseSceneType = infAsm.GetType("InfernumMode.Common.Graphics.Drawers.SceneDrawers.BaseSceneDrawSystem");
                Type waterMbType = infAsm.GetType("InfernumMode.Common.Graphics.Metaballs.WaterMetaball");
                if (baseSceneType != null && waterSceneType != null && waterMbType != null)
                {
                    MethodInfo getShouldDraw = baseSceneType.GetProperty("ShouldDrawThisFrame", iFlags)?.GetGetMethod(true);
                    PropertyInfo shouldRenderProp = waterMbType.GetProperty("ShouldRender", iFlags);
                    MethodInfo getInst = typeof(ModContent).GetMethod(
                        "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);

                    if (getShouldDraw != null && shouldRenderProp != null && getInst != null)
                    {
                        MethodInfo closedGet = getInst.MakeGenericMethod(waterMbType);
                        ParameterExpression mbVar = Expression.Variable(waterMbType, "mb");
                        _getWaterMetaballShouldRender = Expression.Lambda<Func<bool>>(
                            Expression.Block(
                                new[] { mbVar },
                                Expression.Assign(mbVar, Expression.Call(closedGet)),
                                Expression.Condition(
                                    Expression.ReferenceEqual(mbVar, Expression.Constant(null, waterMbType)),
                                    Expression.Constant(false),
                                    Expression.Property(mbVar, shouldRenderProp))))
                            .Compile(OptimizerCache.PreferInterpretedExpressions);

                        _waterSceneType = waterSceneType;
                        MonoModHooks.Add(getShouldDraw, (Func<Func<object, bool>, object, bool>)OnSceneShouldDrawThisFrame);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumDeepOpt WaterScene skip failed: {ex.Message}");
            }

            try
            {
                Type mgrType = infAsm.GetType("InfernumMode.Common.Graphics.Drawers.DrawerManager");
                Type npcBase = infAsm.GetType("InfernumMode.Common.Graphics.Drawers.BaseNPCDrawerSystem")
                    ?? FindTypeByName(infAsm, "BaseNPCDrawerSystem");
                Type sceneBase = infAsm.GetType("InfernumMode.Common.Graphics.Drawers.SceneDrawers.BaseSceneDrawSystem");
                if (mgrType != null && npcBase != null && sceneBase != null)
                {
                    FieldInfo npcList = mgrType.GetField("NPCDrawers", sFlags);
                    FieldInfo sceneList = mgrType.GetField("SceneDrawers", sFlags);

                    // Resolve the exact WaterScene instance stored inside DrawerManager.SceneDrawers
                    if (waterSceneType != null && sceneList != null && sceneList.GetValue(null) is IList liveScenes)
                    {
                        for (int i = 0; i < liveScenes.Count; i++)
                        {
                            object sd = liveScenes[i];
                            if (sd != null && sd.GetType() == waterSceneType)
                            {
                                _waterSceneInstance = sd;
                                break;
                            }
                        }
                    }

                    MethodInfo prepMethod = mgrType.GetMethod(
                        "PrepareDrawerTargets",
                        iFlags | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(GameTime) },
                        null);

                    if (npcList != null && sceneList != null && prepMethod != null)
                    {
                        Type bridgeType = typeof(DrawerManagerBridge<,>).MakeGenericType(npcBase, sceneBase);
                        MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                        MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                        MethodInfo hookMethod = bridgeType.GetMethod("OnPrepareDrawerTargets", BindingFlags.Static | BindingFlags.Public);

                        if (initMethod != null && hookMethod != null &&
                            (bool)initMethod.Invoke(null, new object[] { npcList, sceneList }))
                        {
                            if (clearMethod != null)
                                _clearDrawerBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                            MonoModHooks.Add(
                                prepMethod,
                                (Action<Action<object, GameTime>, object, GameTime>)
                                    Delegate.CreateDelegate(typeof(Action<Action<object, GameTime>, object, GameTime>), hookMethod));
                            hooked++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumDeepOpt DrawerManager skip failed: {ex.Message}");
            }

            return hooked;
        }

        private static bool OnSceneShouldDrawThisFrame(Func<object, bool> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && self != null && _getWaterMetaballShouldRender != null)
            {
                bool isWaterScene = _waterSceneInstance != null
                    ? ReferenceEquals(self, _waterSceneInstance)
                    : (_waterSceneType != null && self.GetType() == _waterSceneType);
                if (isWaterScene)
                {
                    if (_waterSceneInstance == null)
                        _waterSceneInstance = self;
                    return _getWaterMetaballShouldRender();
                }
            }

            return orig(self);
        }

        // =====================================================================
        // 2. DrawCherishedSealocketHook lossless idle skip
        // =====================================================================
        private int SetupSealocketSkip(Assembly infAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type hookType = infAsm.GetType("InfernumMode.Core.ILEditingStuff.DrawCherishedSealocketHook");
                Type infPlayerType = infAsm.GetType("InfernumMode.Core.GlobalInstances.Players.InfernumPlayer");
                Type hexPlayerType = infAsm.GetType("InfernumMode.Core.GlobalInstances.Players.CalShadowHexesPlayer");
                if (hookType == null || infPlayerType == null || hexPlayerType == null)
                    return 0;

                MethodInfo prepTarget = hookType.GetMethod(
                    "PrepareSealocketTarget", sFlags, null, new[] { typeof(On_Main.orig_CheckMonoliths) }, null);
                MethodInfo drawFields = hookType.GetMethod(
                    "DrawForcefields", iFlags | BindingFlags.DeclaredOnly, null,
                    new[] { typeof(On_Main.orig_DrawInfernoRings), typeof(Main) }, null);
                MethodInfo drawHexes = hexPlayerType.GetMethod("DrawAllHexes", iFlags, null, Type.EmptyTypes, null);

                MethodInfo getValGeneric = null;
                MethodInfo[] ipMethods = infPlayerType.GetMethods(iFlags);
                for (int i = 0; i < ipMethods.Length; i++)
                {
                    if (ipMethods[i].Name == "GetValue" && ipMethods[i].IsGenericMethodDefinition &&
                        ipMethods[i].GetParameters().Length == 1 && ipMethods[i].GetParameters()[0].ParameterType == typeof(string))
                    {
                        getValGeneric = ipMethods[i];
                        break;
                    }
                }

                MethodInfo getModPlayerGeneric = typeof(Player).GetMethod(
                    "GetModPlayer", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);

                if (prepTarget == null || drawFields == null || drawHexes == null || getValGeneric == null || getModPlayerGeneric == null)
                    return 0;

                // Compile (Player p, string key) => p.GetModPlayer<InfernumPlayer>().GetValue<float>(key)
                MethodInfo getInfPlayer = getModPlayerGeneric.MakeGenericMethod(infPlayerType);
                MethodInfo getFloatVal = getValGeneric.MakeGenericMethod(typeof(float));
                ParameterExpression pParam = Expression.Parameter(typeof(Player), "p");
                ParameterExpression keyParam = Expression.Parameter(typeof(string), "k");
                ParameterExpression ipVar = Expression.Variable(infPlayerType, "ip");
                _getInfernumPlayerFloat = Expression.Lambda<Func<Player, string, float>>(
                    Expression.Block(
                        new[] { ipVar },
                        Expression.Assign(ipVar, Expression.Call(pParam, getInfPlayer)),
                        Expression.Condition(
                            Expression.ReferenceEqual(ipVar, Expression.Constant(null, infPlayerType)),
                            Expression.Constant(0f),
                            Expression.Call(ipVar, getFloatVal, keyParam))),
                    pParam, keyParam).Compile(OptimizerCache.PreferInterpretedExpressions);

                // Compile (Player p) => p.GetModPlayer<CalShadowHexesPlayer>()?.DrawAllHexes()
                MethodInfo getHexPlayer = getModPlayerGeneric.MakeGenericMethod(hexPlayerType);
                ParameterExpression hpVar = Expression.Variable(hexPlayerType, "hp");
                _drawCalShadowHexes = Expression.Lambda<Action<Player>>(
                    Expression.Block(
                        new[] { hpVar },
                        Expression.Assign(hpVar, Expression.Call(pParam, getHexPlayer)),
                        Expression.IfThen(
                            Expression.ReferenceNotEqual(hpVar, Expression.Constant(null, hexPlayerType)),
                            Expression.Call(hpVar, drawHexes))),
                    pParam).Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(
                    prepTarget,
                    (Action<Action<On_Main.orig_CheckMonoliths>, On_Main.orig_CheckMonoliths>)OnPrepareSealocketTarget);
                MonoModHooks.Add(
                    drawFields,
                    (Action<Action<object, On_Main.orig_DrawInfernoRings, Main>, object, On_Main.orig_DrawInfernoRings, Main>)OnDrawForcefields);
                return 2;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumDeepOpt Sealocket skip failed: {ex.Message}");
                return 0;
            }
        }

        private static bool HasAnyForcefieldActive()
        {
            uint tick = Main.GameUpdateCount;
            if (tick == _sealocketScanTick)
                return _anyForcefieldActive;

            _sealocketScanTick = tick;
            bool found = false;
            Player[] players = Main.player;
            if (players != null && _getInfernumPlayerFloat != null)
            {
                int lim = Math.Min(Main.maxPlayers, players.Length);
                for (int i = 0; i < lim; i++)
                {
                    Player p = players[i];
                    if (p == null || !p.active || p.outOfRange || p.dead || p.ghost)
                        continue;

                    float seal = _getInfernumPlayerFloat(p, "SealocketForcefieldDissipationInterpolant");
                    float brim = _getInfernumPlayerFloat(p, "BrimstoneCrescentForcefieldStrengthInterpolant");
                    if ((seal > 0f && seal < 0.99f) || brim > 0f)
                    {
                        found = true;
                        break;
                    }
                }
            }

            _anyForcefieldActive = found;
            return found;
        }

        private static void OnPrepareSealocketTarget(
            Action<On_Main.orig_CheckMonoliths> orig,
            On_Main.orig_CheckMonoliths origMonoliths)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && !HasAnyForcefieldActive())
            {
                origMonoliths();
                return;
            }

            orig(origMonoliths);
        }

        private static void OnDrawForcefields(
            Action<object, On_Main.orig_DrawInfernoRings, Main> orig,
            object self,
            On_Main.orig_DrawInfernoRings origDrawRings,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && !HasAnyForcefieldActive())
            {
                Player local = Main.LocalPlayer;
                if (local != null && local.active)
                    _drawCalShadowHexes?.Invoke(local);
                origDrawRings(main);
                return;
            }

            orig(self, origDrawRings, main);
        }

        // =====================================================================
        // 3. ShadowIllusionDrawSystem.PrepareShadowTargets lossless idle skip
        // =====================================================================
        private int SetupShadowIllusionSkip(Mod infMod, Assembly infAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                Type sysType = infAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.ShadowIllusionDrawSystem");
                if (sysType == null)
                    return 0;

                PropertyInfo existProp = sysType.GetProperty("ShadowProjectilesExist", sFlags);
                MethodInfo prepMethod = sysType.GetMethod("PrepareShadowTargets", sFlags, null, new[] { typeof(GameTime) }, null);
                if (existProp == null || prepMethod == null)
                    return 0;

                int t1 = infMod.TryFind<ModProjectile>("ShadowIllusion", out ModProjectile p1) ? p1.Type : -1;
                int t2 = infMod.TryFind<ModProjectile>("EyeOfMadnessProj", out ModProjectile p2) ? p2.Type : -1;
                int t3 = infMod.TryFind<ModProjectile>("ShadowTendril", out ModProjectile p3) ? p3.Type : -1;

                _shadowProjFlag = EntityCensusSystem.RegisterProjTypes(t1, t2, t3);
                if (_shadowProjFlag == 0UL)
                    return 0;

                ParameterExpression b = Expression.Parameter(typeof(bool), "v");
                _setShadowProjsExist = Expression.Lambda<Action<bool>>(
                    Expression.Assign(Expression.Property(null, existProp), b), b)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getShadowProjsExist = Expression.Lambda<Func<bool>>(Expression.Property(null, existProp))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(prepMethod, (Action<Action<GameTime>, GameTime>)OnPrepareShadowTargets);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumDeepOpt ShadowIllusionDrawSystem skip failed: {ex.Message}");
                return 0;
            }
        }

        private static void OnPrepareShadowTargets(Action<GameTime> orig, GameTime gt)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && !EntityCensusSystem.HasProjFlag(_shadowProjFlag))
            {
                _setShadowProjsExist?.Invoke(false);
                return;
            }

            orig(gt);
        }

        // =====================================================================
        // 4. TileLightingSystem.UpdateUI (32,000 tiles/tick!) & LargeLumenylCrystal throttle
        // =====================================================================
        private int SetupTileLightingAndCrystalThrottle(Assembly infAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                if (ModLoader.TryGetMod("CalamityMod", out Mod calMod) &&
                    calMod.TryFind<ModTile>("LumenylCrystals", out ModTile lumTile))
                {
                    _lumenylTileType = lumTile.Type;
                }

                Type tlsType = infAsm.GetType("InfernumMode.Core.GlobalInstances.Systems.TileLightingSystem");
                MethodInfo updateUi = tlsType?.GetMethod("UpdateUI", iFlags | BindingFlags.DeclaredOnly, null, new[] { typeof(GameTime) }, null);
                if (updateUi != null && _lumenylTileType >= 0)
                {
                    MonoModHooks.Add(updateUi, (Action<Action<object, GameTime>, object, GameTime>)OnTileLightingUpdateUi);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumDeepOpt TileLightingSystem throttle skipped: {ex.Message}");
            }

            try
            {
                Type crystalType = infAsm.GetType("InfernumMode.Content.Tiles.Abyss.LargeLumenylCrystal");
                FieldInfo cacheField = crystalType?.GetField("CrystalCache", sFlags);
                MethodInfo defineMethod = crystalType?.GetMethod("DefineCrystalDrawers", sFlags, null, Type.EmptyTypes, null);
                if (cacheField != null && defineMethod != null)
                {
                    _getCrystalCacheCount = CompileStaticCollectionCountGetter(cacheField);
                    if (_getCrystalCacheCount != null)
                    {
                        MonoModHooks.Add(defineMethod, (Action<Action>)OnDefineCrystalDrawers);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumDeepOpt LargeLumenylCrystal throttle skipped: {ex.Message}");
            }

            return hooked;
        }

        private static void OnTileLightingUpdateUi(Action<object, GameTime> orig, object self, GameTime gameTime)
        {
            if (OptimizerCache.ConfigLoaded)
            {
                if (Main.gameMenu || _lumenylTileType < 0)
                    return;

                Player p = Main.LocalPlayer;
                if (p == null || !p.active)
                    return;

                int px = (int)(p.Center.X * 0.0625f);
                int py = (int)(p.Center.Y * 0.0625f);
                uint tick = Main.GameUpdateCount;

                // When last scan found NO LumenylCrystals nearby, only rescan every 45 ticks or >12 tiles moved
                if (!_hadLumenylInRange &&
                    _lastTileScanTick != uint.MaxValue &&
                    (tick - _lastTileScanTick) < 45u &&
                    Math.Abs(px - _lastTileScanX) <= 12 &&
                    Math.Abs(py - _lastTileScanY) <= 12)
                {
                    return;
                }

                // Quick screen-bounds (+16 tile pad) presence probe before letting orig run its 320x100 scan
                if (!_hadLumenylInRange || (tick - _lastTileScanTick) >= 15u ||
                    Math.Abs(px - _lastTileScanX) > 8 || Math.Abs(py - _lastTileScanY) > 8)
                {
                    _lastTileScanTick = tick;
                    _lastTileScanX = px;
                    _lastTileScanY = py;
                    _hadLumenylInRange = ProbeLumenylOnScreen();
                    if (!_hadLumenylInRange)
                        return;
                }
            }

            orig(self, gameTime);
        }

        private static bool ProbeLumenylOnScreen()
        {
            int targetType = _lumenylTileType;
            Vector2 zoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;
            float zx = zoom.X > 0.1f ? Math.Min(zoom.X, 1f) : 1f;
            float zy = zoom.Y > 0.1f ? Math.Min(zoom.Y, 1f) : 1f;
            float cx = Main.screenPosition.X + Main.screenWidth * 0.5f;
            float cy = Main.screenPosition.Y + Main.screenHeight * 0.5f;
            float halfW = (Main.screenWidth * 0.5f) / zx;
            float halfH = (Main.screenHeight * 0.5f) / zy;

            int minX = Math.Max(1, (int)((cx - halfW) * 0.0625f) - 12);
            int maxX = Math.Min(Main.maxTilesX - 2, (int)((cx + halfW) * 0.0625f) + 12);
            int minY = Math.Max(1, (int)((cy - halfH) * 0.0625f) - 12);
            int maxY = Math.Min(Main.maxTilesY - 2, (int)((cy + halfH) * 0.0625f) + 12);

            for (int x = minX; x <= maxX; x++)
            {
                for (int y = minY; y <= maxY; y++)
                {
                    Tile t = Main.tile[x, y];
                    if (t.HasTile && t.TileType == targetType)
                        return true;
                }
            }

            return false;
        }

        private static void OnDefineCrystalDrawers(Action orig)
        {
            if (OptimizerCache.ConfigLoaded)
            {
                if (Main.gameMenu)
                    return;

                if (_getCrystalCacheCount != null && _getCrystalCacheCount() == 0)
                {
                    Player p = Main.LocalPlayer;
                    int px = p != null ? (int)(p.Center.X * 0.0625f) : 0;
                    int py = p != null ? (int)(p.Center.Y * 0.0625f) : 0;
                    uint tick = Main.GameUpdateCount;

                    if (_lastCrystalScanTick != uint.MaxValue &&
                        (tick - _lastCrystalScanTick) < 60u &&
                        Math.Abs(px - _lastCrystalScanX) <= 16 &&
                        Math.Abs(py - _lastCrystalScanY) <= 16)
                    {
                        return;
                    }

                    _lastCrystalScanTick = tick;
                    _lastCrystalScanX = px;
                    _lastCrystalScanY = py;
                }
            }

            orig();
        }

        // =====================================================================
        // 5 & 6. AEWShadowFormDrawSystem & ScreenOverlaysSystem lossless idle skips
        // =====================================================================
        private int SetupAewAndScreenOverlaySkips(Mod infMod, Assembly infAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                if (ModLoader.TryGetMod("CalamityMod", out Mod calMod) &&
                    calMod.TryFind<ModNPC>("PrimordialWyrmHead", out ModNPC aewNpc))
                {
                    _aewHeadNpcFlag = EntityCensusSystem.RegisterNpcType(aewNpc.Type);
                }

                Type overlaysType = infAsm.GetType("InfernumMode.Core.GlobalInstances.Systems.ScreenOverlaysSystem");
                Type aewType = infAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.AEWShadowFormDrawSystem");
                Type portalType = infAsm.GetType("InfernumMode.Content.Tiles.Colosseum.ColosseumPortal");

                Type iAboveWaterType = infAsm.GetType("InfernumMode.Common.Graphics.Interfaces.IAboveWaterProjectileDrawer")
                    ?? FindTypeByName(infAsm, "IAboveWaterProjectileDrawer");
                Type iSpecializedDrawType = infAsm.GetType("InfernumMode.Common.Graphics.Interfaces.ISpecializedDrawRegion")
                    ?? FindTypeByName(infAsm, "ISpecializedDrawRegion");
                Type iScreenCullType = infAsm.GetType("InfernumMode.Common.Graphics.Interfaces.IScreenCullDrawer")
                    ?? FindTypeByName(infAsm, "IScreenCullDrawer");

                if (iAboveWaterType != null) _aboveWaterProjFlag = EntityCensusSystem.RegisterProjAssignableTo(iAboveWaterType);
                if (iSpecializedDrawType != null) _specializedProjFlag = EntityCensusSystem.RegisterProjAssignableTo(iSpecializedDrawType);
                if (iScreenCullType != null) _screenCullProjFlag = EntityCensusSystem.RegisterProjAssignableTo(iScreenCullType);

                if (overlaysType != null)
                {
                    PropertyInfo p1 = overlaysType.GetProperty("ThingsToDrawOnTopOfBlur", sFlags);
                    PropertyInfo p2 = overlaysType.GetProperty("ThingsToDrawOnTopOfBlurAdditive", sFlags);
                    if (p1 != null) _getTopOfBlurCount = CompileStaticPropCollectionCountGetter(p1);
                    if (p2 != null) _getTopOfBlurAddCount = CompileStaticPropCollectionCountGetter(p2);

                    MethodInfo drawAbove = overlaysType.GetMethod("DrawAboveWaterProjectiles", sFlags, null, Type.EmptyTypes, null);
                    if (drawAbove != null && _aboveWaterProjFlag != 0UL)
                    {
                        MonoModHooks.Add(drawAbove, (Action<Action>)OnDrawAboveWaterProjs);
                        hooked++;
                    }

                    MethodInfo drawSpec = overlaysType.GetMethod("DrawSpecializedProjectileGroups", sFlags, null, Type.EmptyTypes, null);
                    if (drawSpec != null && _specializedProjFlag != 0UL)
                    {
                        MonoModHooks.Add(drawSpec, (Action<Action>)OnDrawSpecializedProjs);
                        hooked++;
                    }

                    MethodInfo drawCulled = overlaysType.GetMethod("DrawCulledProjectiles", sFlags, null, Type.EmptyTypes, null);
                    if (drawCulled != null && _screenCullProjFlag != 0UL)
                    {
                        MonoModHooks.Add(drawCulled, (Action<Action>)OnDrawCulledProjs);
                        hooked++;
                    }
                }

                if (aewType != null)
                {
                    PropertyInfo eyesProp = aewType.GetProperty("AEWEyesDrawCache", sFlags);
                    if (eyesProp != null) _getAewEyesCount = CompileStaticPropCollectionCountGetter(eyesProp);

                    FieldInfo portalField = portalType?.GetField("PortalCache", sFlags);
                    if (portalField != null) _getColosseumPortalCount = CompileStaticCollectionCountGetter(portalField);

                    MethodInfo wtfMethod = aewType.GetMethod("WhatTheFuck", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (wtfMethod != null &&
                        _aboveWaterProjFlag != 0UL && _aewHeadNpcFlag != 0UL &&
                        _getShadowProjsExist != null && _getTopOfBlurCount != null &&
                        _getTopOfBlurAddCount != null && _getAewEyesCount != null &&
                        _getCrystalCacheCount != null && _getColosseumPortalCount != null)
                    {
                        MonoModHooks.Add(wtfMethod, (Action<Action<object>, object>)OnAewPostDraw);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumDeepOpt ScreenOverlays/AEW skip failed: {ex.Message}");
            }

            return hooked;
        }

        private static void OnDrawAboveWaterProjs(Action orig)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _aboveWaterProjFlag != 0UL &&
                !EntityCensusSystem.HasProjFlag(_aboveWaterProjFlag))
            {
                return;
            }

            orig();
        }

        private static void OnDrawSpecializedProjs(Action orig)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _specializedProjFlag != 0UL &&
                !EntityCensusSystem.HasProjFlag(_specializedProjFlag))
            {
                return;
            }

            orig();
        }

        private static void OnDrawCulledProjs(Action orig)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _screenCullProjFlag != 0UL &&
                !EntityCensusSystem.HasProjFlag(_screenCullProjFlag))
            {
                // Preserve DrawBlackout's exact SpriteBatch contract: restore AlphaBlend (ExitShaderRegion)
                Main.spriteBatch.End();
                Main.spriteBatch.Begin(
                    SpriteSortMode.Deferred,
                    BlendState.AlphaBlend,
                    Main.DefaultSamplerState,
                    DepthStencilState.None,
                    Main.Rasterizer,
                    null,
                    Main.GameViewMatrix.TransformationMatrix);
                return;
            }

            orig();
        }

        private static void OnAewPostDraw(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                _aboveWaterProjFlag != 0UL && _aewHeadNpcFlag != 0UL &&
                _getShadowProjsExist != null && _getTopOfBlurCount != null &&
                _getTopOfBlurAddCount != null && _getAewEyesCount != null &&
                _getCrystalCacheCount != null && _getColosseumPortalCount != null)
            {
                bool anyWork =
                    EntityCensusSystem.HasProjFlag(_aboveWaterProjFlag) ||
                    _getShadowProjsExist() ||
                    _getTopOfBlurCount() > 0 ||
                    _getTopOfBlurAddCount() > 0 ||
                    _getAewEyesCount() > 0 ||
                    _getCrystalCacheCount() > 0 ||
                    _getColosseumPortalCount() > 0 ||
                    EntityCensusSystem.HasNpcFlag(_aewHeadNpcFlag);

                if (!anyWork)
                    return;
            }

            orig(self);
        }

        // =====================================================================
        // 7. FluidSimulatorManagementSystem permanent 14-RT-swap/frame leak fix
        // =====================================================================
        private int SetupFluidSimLeakFix(Assembly infAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                if (ModLoader.TryGetMod("CalamityMod", out Mod calMod) &&
                    calMod.TryFind<ModNPC>("SupremeCalamitas", out ModNPC scalNpc))
                {
                    _scalNpcType = scalNpc.Type;
                }

                Type fluidMgrType = infAsm.GetType("InfernumMode.Common.Graphics.Fluids.FluidSimulatorManagementSystem");
                MethodInfo updateFields = fluidMgrType?.GetMethod("UpdateFields", sFlags, null, new[] { typeof(GameTime) }, null);
                if (updateFields == null || _scalNpcType < 0)
                    return 0;

                MonoModHooks.Add(updateFields, (Action<Action<GameTime>, GameTime>)OnFluidUpdateFields);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumDeepOpt FluidSimulator leak fix skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnFluidUpdateFields(Action<GameTime> orig, GameTime gt)
        {
            if (OptimizerCache.ConfigLoaded && _scalNpcType >= 0)
            {
                // Stop permanent SCal FireDrawer RGBA32F simulation leak on the Main Menu too
                if (Main.gameMenu)
                    return;

                // FireDrawer is ONLY used by SupremeCalamitas Phase 4 (life < lifeMax * 0.30f)
                bool scalPhase4 = false;
                NPC[] npcs = Main.npc;
                if (npcs != null)
                {
                    int lim = Math.Min(Main.maxNPCs, npcs.Length);
                    int targetType = _scalNpcType;
                    for (int i = 0; i < lim; i++)
                    {
                        NPC n = npcs[i];
                        if (n != null && n.active && n.type == targetType)
                        {
                            if (n.life < n.lifeMax * 0.31f)
                                scalPhase4 = true;
                            break;
                        }
                    }
                }

                if (!scalPhase4)
                    return;
            }

            orig(gt);
        }

        // =====================================================================
        // 8. HellLavaBackgroundSystem.DrawSpecialLava >= 0f bug fix
        // =====================================================================
        private int SetupHellLavaBugFix(Assembly infAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type hellType = infAsm.GetType("InfernumMode.Core.GlobalInstances.Systems.HellLavaBackgroundSystem");
                Type signusType = infAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.SignusBackgroundSystem");
                if (hellType == null)
                    return 0;

                FieldInfo intensitiesField = hellType.GetField("BackgroundIntensities", iFlags);
                MethodInfo drawLava = hellType.GetMethod(
                    "DrawSpecialLava",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_DrawUnderworldBackgroudLayer), typeof(bool), typeof(Vector2), typeof(float), typeof(int) },
                    null);

                if (intensitiesField == null || drawLava == null)
                    return 0;

                Type ft = intensitiesField.FieldType;
                if (!ft.IsGenericType || ft.GetGenericTypeDefinition() != typeof(Dictionary<,>))
                    return 0;

                Type[] genArgs = ft.GetGenericArguments();
                if (genArgs.Length != 2 || genArgs[1] != typeof(float))
                    return 0;

                Type bridgeType = typeof(HellLavaBridge<>).MakeGenericType(genArgs[0]);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo checkMethod = bridgeType.GetMethod("HasPositiveIntensity", BindingFlags.Static | BindingFlags.Public);
                if (initMethod == null || checkMethod == null)
                    return 0;

                if (!(bool)initMethod.Invoke(null, new object[] { hellType, intensitiesField }))
                    return 0;

                _hasPositiveHellLava = (Func<object, bool>)Delegate.CreateDelegate(typeof(Func<object, bool>), checkMethod);
                if (clearMethod != null)
                    _clearHellLavaBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                PropertyInfo signusProp = signusType?.GetProperty("Intensity", sFlags);
                if (signusProp != null && signusProp.PropertyType == typeof(float))
                {
                    _getSignusBgIntensity = Expression.Lambda<Func<float>>(Expression.Property(null, signusProp))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                MonoModHooks.Add(
                    drawLava,
                    (Action<Action<object, On_Main.orig_DrawUnderworldBackgroudLayer, bool, Vector2, float, int>, object, On_Main.orig_DrawUnderworldBackgroudLayer, bool, Vector2, float, int>)OnDrawSpecialLava);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumDeepOpt HellLavaBackgroundSystem fix skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnDrawSpecialLava(
            Action<object, On_Main.orig_DrawUnderworldBackgroudLayer, bool, Vector2, float, int> orig,
            object self,
            On_Main.orig_DrawUnderworldBackgroudLayer origDrawLava,
            bool flat,
            Vector2 screenOffset,
            float pushUp,
            int layerTextureIndex)
        {
            if (OptimizerCache.ConfigLoaded && self != null && _hasPositiveHellLava != null)
            {
                bool anyPositive = (_getSignusBgIntensity != null && _getSignusBgIntensity() > 0f) ||
                    _hasPositiveHellLava(self);

                if (!anyPositive)
                {
                    origDrawLava(flat, screenOffset, pushUp, layerTextureIndex);
                    return;
                }
            }

            orig(self, origDrawLava, flat, screenOffset, pushUp, layerTextureIndex);
        }

        // =====================================================================
        // 9. Utilities.DrawBloomLineTelegraph lossless off-screen cull
        // =====================================================================
        private int SetupBloomLineTelegraphCull(Assembly infAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                Type utilType = infAsm.GetType("InfernumMode.Utilities");
                Type drawInfoType = infAsm.GetType("InfernumMode.Common.Graphics.BloomLineDrawInfo");
                if (utilType == null || drawInfoType == null || !drawInfoType.IsValueType)
                    return 0;

                MethodInfo drawMethod = utilType.GetMethod(
                    "DrawBloomLineTelegraph",
                    sFlags,
                    null,
                    new[] { typeof(Vector2), drawInfoType, typeof(bool), typeof(Vector2?) },
                    null);
                if (drawMethod == null || drawMethod.ReturnType != typeof(void))
                    return 0;

                Type bridgeType = typeof(BloomLineBridge<>).MakeGenericType(drawInfoType);
                MethodInfo initM = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearM = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo hookM = bridgeType.GetMethod("OnDrawBloomLineTelegraph", BindingFlags.Static | BindingFlags.Public);
                if (initM == null || hookM == null || !(bool)initM.Invoke(null, null))
                    return 0;

                if (clearM != null)
                    _clearBloomLineBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearM);

                Type origDel = typeof(Action<,,,>).MakeGenericType(typeof(Vector2), drawInfoType, typeof(bool), typeof(Vector2?));
                Type hookDel = typeof(Action<,,,,>).MakeGenericType(origDel, typeof(Vector2), drawInfoType, typeof(bool), typeof(Vector2?));
                MonoModHooks.Add(drawMethod, Delegate.CreateDelegate(hookDel, hookM));
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InfernumDeepOpt DrawBloomLineTelegraph cull skipped: {ex.Message}");
                try { _clearBloomLineBridge?.Invoke(); } catch { }
                _clearBloomLineBridge = null;
                return 0;
            }
        }

        // =====================================================================
        // 10. Utilities.CreateMetaballsFromTexture GPU-to-CPU GetData() cache
        // =====================================================================
        private int SetupMetaballMaskCache(Assembly infAsm)
        {
            using var group = new AtomicPatchGroup();
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                Type utilType = infAsm.GetType("InfernumMode.Utilities");
                if (utilType == null)
                {
                    group.Rollback("Infernum.MetaballMaskCache", "InfernumMode", "Utilities type not found", Mod);
                    return 0;
                }

                MethodInfo getOrAllocMethod = typeof(InfernumDeepOptimizerSystem).GetMethod(
                    nameof(GetOrAllocMetaballMask),
                    BindingFlags.Static | BindingFlags.Public);
                MethodInfo readOrReuseMethod = typeof(InfernumDeepOptimizerSystem).GetMethod(
                    nameof(ReadOrReuseMetaballMask),
                    BindingFlags.Static | BindingFlags.Public);
                if (getOrAllocMethod == null || readOrReuseMethod == null)
                {
                    group.Rollback("Infernum.MetaballMaskCache", "InfernumMode", "helper methods missing", Mod);
                    return 0;
                }

                MethodInfo[] allMethods = utilType.GetMethods(sFlags);
                int patchedMethods = 0;
                string externalRewriter = null;
                for (int mIdx = 0; mIdx < allMethods.Length; mIdx++)
                {
                    MethodInfo candidate = allMethods[mIdx];
                    if (candidate.Name != "CreateMetaballsFromTexture" || !candidate.IsStatic || candidate.IsGenericMethodDefinition)
                        continue;

                    ParameterInfo[] ps = candidate.GetParameters();
                    if (ps.Length < 1 || ps[0].ParameterType != typeof(Texture2D))
                        continue;

                    bool matched = false;
                    ILHook hook = new ILHook(candidate, il =>
                    {
                        int newarrCount = 0;
                        int getDataCount = 0;
                        int newarrIndex = -1;
                        int getDataIndex = -1;
                        for (int i = 0; i < il.Instrs.Count; i++)
                        {
                            Instruction ins = il.Instrs[i];
                            if (ins.MatchNewarr<Color>())
                            {
                                newarrCount++;
                                newarrIndex = i;
                            }
                            else if (IsSingleArgTexture2DGetDataColor(ins))
                            {
                                getDataCount++;
                                getDataIndex = i;
                            }
                            else if (externalRewriter == null)
                            {
                                externalRewriter = TryIdentifyExternalLazyTexPatch(ins);
                            }
                        }

                        if (newarrCount != 1 || getDataCount != 1 || newarrIndex >= getDataIndex)
                            return;

                        ILCursor c = new(il);
                        if (!c.TryGotoNext(MoveType.Before, ins => ins.MatchNewarr<Color>()))
                            return;

                        // Mutate newarr Color in-place to preserve any incoming branch labels:
                        // [int length] -> [int length, Texture2D arg0] -> call GetOrAllocMetaballMask -> [Color[]]
                        c.Next.OpCode = OpCodes.Ldarg_0;
                        c.Next.Operand = null;
                        c.Index++;
                        c.Emit(OpCodes.Call, il.Import(getOrAllocMethod));

                        if (!c.TryGotoNext(MoveType.Before, IsSingleArgTexture2DGetDataColor))
                            return;

                        // Mutate callvirt Texture2D.GetData<Color>(Color[]) in-place:
                        // [Texture2D, Color[]] -> call ReadOrReuseMetaballMask -> []
                        c.Next.OpCode = OpCodes.Call;
                        c.Next.Operand = il.Import(readOrReuseMethod);
                        matched = true;
                    });

                    if (matched)
                    {
                        group.Add(hook);
                        patchedMethods++;
                    }
                    else
                    {
                        try { hook.Dispose(); } catch { }
                    }
                }

                if (patchedMethods == 0)
                {
                    if (!string.IsNullOrEmpty(externalRewriter))
                    {
                        PatchHealthRegistry.RecordYielded("Infernum.MetaballMaskCache", "InfernumMode", externalRewriter);
                        return 0;
                    }

                    group.Rollback("Infernum.MetaballMaskCache", "InfernumMode", "CreateMetaballsFromTexture IL pattern changed", Mod);
                    return 0;
                }

                return group.Commit("Infernum.MetaballMaskCache", "InfernumMode", _ownedHooks, $"{patchedMethods} overload(s)");
            }
            catch (Exception ex)
            {
                group.Rollback("Infernum.MetaballMaskCache", "InfernumMode", ex.Message, Mod);
                return 0;
            }
        }

        private static string TryIdentifyExternalLazyTexPatch(Instruction ins)
        {
            if (ins == null || (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt))
                return null;
            if (ins.Operand is not MethodReference mr || mr.DeclaringType == null)
                return null;
            string typeName = mr.DeclaringType.FullName ?? string.Empty;
            string scopeName = mr.DeclaringType.Scope?.Name ?? string.Empty;
            if (typeName.Contains("MobileLauncher", StringComparison.OrdinalIgnoreCase) ||
                typeName.Contains("MobilePerf", StringComparison.OrdinalIgnoreCase) ||
                scopeName.Contains("MobileLauncher", StringComparison.OrdinalIgnoreCase))
            {
                return "MobilePerfLazyTex";
            }
            if (typeName.Contains("PerformanceFixes", StringComparison.OrdinalIgnoreCase) ||
                scopeName.Contains("PerformanceFixes", StringComparison.OrdinalIgnoreCase))
            {
                return "PerformanceFixes";
            }
            return null;
        }

        private static bool IsSingleArgTexture2DGetDataColor(Instruction ins)
        {
            if (ins == null || (ins.OpCode != OpCodes.Callvirt && ins.OpCode != OpCodes.Call))
                return false;
            if (ins.Operand is not MethodReference mr || mr.Name != "GetData" || mr.Parameters.Count != 1)
                return false;
            if (mr.DeclaringType == null || mr.DeclaringType.Name != "Texture2D")
                return false;
            if (mr is GenericInstanceMethod gim)
                return gim.GenericArguments.Count == 1 && gim.GenericArguments[0].Name == "Color";
            return true;
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Color[] GetOrAllocMetaballMask(int length, Texture2D texture)
        {
            int safeLen = length > 0 ? length : 0;
            if (OptimizerCache.ConfigLoaded && texture != null && !texture.IsDisposed &&
                MetaballMaskCache.TryGetValue(texture, out Color[] cached) &&
                cached != null && cached.Length == safeLen)
            {
                return cached;
            }

            return new Color[safeLen];
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        public static void ReadOrReuseMetaballMask(Texture2D texture, Color[] data)
        {
            if (texture == null || texture.IsDisposed || data == null)
                return;

            if (OptimizerCache.ConfigLoaded &&
                MetaballMaskCache.TryGetValue(texture, out Color[] cached) &&
                ReferenceEquals(cached, data))
            {
                return;
            }

            texture.GetData(data);

            if (!OptimizerCache.ConfigLoaded)
                return;

            if (MetaballMaskCache.Count >= MaxMetaballMaskCacheEntries)
            {
                DisposedMaskPruneScratch.Clear();
                foreach (KeyValuePair<Texture2D, Color[]> kv in MetaballMaskCache)
                {
                    if (kv.Key == null || kv.Key.IsDisposed)
                        DisposedMaskPruneScratch.Add(kv.Key);
                }
                for (int i = 0; i < DisposedMaskPruneScratch.Count; i++)
                    MetaballMaskCache.Remove(DisposedMaskPruneScratch[i]);
                DisposedMaskPruneScratch.Clear();

                if (MetaballMaskCache.Count >= MaxMetaballMaskCacheEntries)
                    MetaballMaskCache.Clear();
            }

            MetaballMaskCache[texture] = data;
        }

        // =====================================================================
        // 11. PrimitiveTrailCopy.GetTrailPoints O(N^2) lazy-LINQ -> O(N) buffer
        // =====================================================================
        private int SetupTrailPointsBuffer(Assembly infAsm)
        {
            using var group = new AtomicPatchGroup();
            try
            {
                const BindingFlags anyFlags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type trailType = infAsm.GetType("InfernumMode.Common.Graphics.Primitives.PrimitiveTrailCopy");
                MethodInfo getPoints = trailType?.GetMethod(
                    "GetTrailPoints",
                    anyFlags,
                    null,
                    new[] { typeof(IEnumerable<Vector2>), typeof(Vector2), typeof(int) },
                    null);
                if (getPoints == null || getPoints.ReturnType != typeof(List<Vector2>))
                {
                    group.Rollback("Infernum.TrailPointsBuffer", "InfernumMode", "PrimitiveTrailCopy.GetTrailPoints signature not found", Mod);
                    return 0;
                }

                Hook hook = getPoints.IsStatic
                    ? new Hook(
                        getPoints,
                        (Func<Func<IEnumerable<Vector2>, Vector2, int, List<Vector2>>, IEnumerable<Vector2>, Vector2, int, List<Vector2>>)OnGetTrailPointsStatic)
                    : new Hook(
                        getPoints,
                        (Func<Func<object, IEnumerable<Vector2>, Vector2, int, List<Vector2>>, object, IEnumerable<Vector2>, Vector2, int, List<Vector2>>)OnGetTrailPointsInstance);
                group.Add(hook);
                return group.Commit("Infernum.TrailPointsBuffer", "InfernumMode", _ownedHooks);
            }
            catch (Exception ex)
            {
                group.Rollback("Infernum.TrailPointsBuffer", "InfernumMode", ex.Message, Mod);
                return 0;
            }
        }

        private static List<Vector2> OnGetTrailPointsInstance(
            Func<object, IEnumerable<Vector2>, Vector2, int, List<Vector2>> orig,
            object self,
            IEnumerable<Vector2> originalPositions,
            Vector2 generalOffset,
            int totalPoints)
        {
            if (!OptimizerCache.ConfigLoaded || originalPositions == null || originalPositions is IList<Vector2>)
                return orig(self, originalPositions, generalOffset, totalPoints);

            if (!_trailPointsScratchInUse)
            {
                _trailPointsScratchInUse = true;
                try
                {
                    TrailPointsScratch.Clear();
                    foreach (Vector2 pos in originalPositions)
                        TrailPointsScratch.Add(pos);
                    return orig(self, TrailPointsScratch, generalOffset, totalPoints);
                }
                finally
                {
                    TrailPointsScratch.Clear();
                    _trailPointsScratchInUse = false;
                }
            }

            List<Vector2> fallback = new(32);
            foreach (Vector2 pos in originalPositions)
                fallback.Add(pos);
            return orig(self, fallback, generalOffset, totalPoints);
        }

        private static List<Vector2> OnGetTrailPointsStatic(
            Func<IEnumerable<Vector2>, Vector2, int, List<Vector2>> orig,
            IEnumerable<Vector2> originalPositions,
            Vector2 generalOffset,
            int totalPoints)
        {
            if (!OptimizerCache.ConfigLoaded || originalPositions == null || originalPositions is IList<Vector2>)
                return orig(originalPositions, generalOffset, totalPoints);

            if (!_trailPointsScratchInUse)
            {
                _trailPointsScratchInUse = true;
                try
                {
                    TrailPointsScratch.Clear();
                    foreach (Vector2 pos in originalPositions)
                        TrailPointsScratch.Add(pos);
                    return orig(TrailPointsScratch, generalOffset, totalPoints);
                }
                finally
                {
                    TrailPointsScratch.Clear();
                    _trailPointsScratchInUse = false;
                }
            }

            List<Vector2> fallback = new(32);
            foreach (Vector2 pos in originalPositions)
                fallback.Add(pos);
            return orig(fallback, generalOffset, totalPoints);
        }

        // =====================================================================
        // Lifecycle & Cleanup
        // =====================================================================
        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            _sealocketScanTick = uint.MaxValue;
            _anyForcefieldActive = false;
            _lastTileScanX = int.MinValue;
            _lastTileScanY = int.MinValue;
            _lastTileScanTick = uint.MaxValue;
            _hadLumenylInRange = false;
            _lastCrystalScanX = int.MinValue;
            _lastCrystalScanY = int.MinValue;
            _lastCrystalScanTick = uint.MaxValue;
            MetaballMaskCache.Clear();
            DisposedMaskPruneScratch.Clear();
            TrailPointsScratch.Clear();
            _trailPointsScratchInUse = false;
        }

        public override void Unload()
        {
            for (int i = _ownedHooks.Count - 1; i >= 0; i--)
            {
                try { _ownedHooks[i]?.Dispose(); } catch { }
            }
            _ownedHooks.Clear();

            MetaballMaskCache.Clear();
            DisposedMaskPruneScratch.Clear();
            TrailPointsScratch.Clear();
            _trailPointsScratchInUse = false;

            _clearDrawerBridge?.Invoke();
            _clearDrawerBridge = null;
            _clearHellLavaBridge?.Invoke();
            _clearHellLavaBridge = null;
            _clearBloomLineBridge?.Invoke();
            _clearBloomLineBridge = null;

            _waterSceneInstance = null;
            _waterSceneType = null;
            _getWaterMetaballShouldRender = null;

            _getInfernumPlayerFloat = null;
            _drawCalShadowHexes = null;
            _sealocketScanTick = uint.MaxValue;
            _anyForcefieldActive = false;

            _shadowProjFlag = 0UL;
            _setShadowProjsExist = null;
            _getShadowProjsExist = null;

            _lumenylTileType = -1;
            _lastTileScanX = int.MinValue;
            _lastTileScanY = int.MinValue;
            _lastTileScanTick = uint.MaxValue;
            _hadLumenylInRange = false;
            _getCrystalCacheCount = null;
            _lastCrystalScanX = int.MinValue;
            _lastCrystalScanY = int.MinValue;
            _lastCrystalScanTick = uint.MaxValue;

            _aewHeadNpcFlag = 0UL;
            _getTopOfBlurCount = null;
            _getTopOfBlurAddCount = null;
            _getAewEyesCount = null;
            _getColosseumPortalCount = null;
            _aboveWaterProjFlag = 0UL;
            _specializedProjFlag = 0UL;
            _screenCullProjFlag = 0UL;

            _scalNpcType = -1;
            _hasPositiveHellLava = null;
            _getSignusBgIntensity = null;
        }

        // =====================================================================
        // Helpers & Generic Bridges
        // =====================================================================
        private static class HellLavaBridge<TKey>
        {
            private static Func<object, Dictionary<TKey, float>> _getDict;

            public static bool Initialize(Type hellType, FieldInfo field)
            {
                ParameterExpression s = Expression.Parameter(typeof(object), "s");
                _getDict = Expression.Lambda<Func<object, Dictionary<TKey, float>>>(
                    Expression.Field(Expression.Convert(s, hellType), field), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                return true;
            }

            public static void Clear()
            {
                _getDict = null;
            }

            public static bool HasPositiveIntensity(object self)
            {
                Func<object, Dictionary<TKey, float>> getter = _getDict;
                if (getter == null || self == null)
                    return true;

                Dictionary<TKey, float> dict = getter(self);
                if (dict == null || dict.Count == 0)
                    return false;

                // Uses Dictionary<TKey, float>.ValueCollection.Enumerator struct: 0 heap allocs, 0 boxing
                foreach (float val in dict.Values)
                {
                    if (val > 0f)
                        return true;
                }

                return false;
            }
        }

        private static Func<int> CompileStaticCollectionCountGetter(FieldInfo field)
        {
            PropertyInfo countProp = field.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;

            ParameterExpression local = Expression.Variable(field.FieldType, "col");
            Expression body = Expression.Block(
                new[] { local },
                Expression.Assign(local, Expression.Field(null, field)),
                Expression.Condition(
                    Expression.ReferenceEqual(local, Expression.Constant(null, field.FieldType)),
                    Expression.Constant(0),
                    Expression.Property(local, countProp)));

            return Expression.Lambda<Func<int>>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static Func<int> CompileStaticPropCollectionCountGetter(PropertyInfo prop)
        {
            PropertyInfo countProp = prop.PropertyType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;

            ParameterExpression local = Expression.Variable(prop.PropertyType, "col");
            Expression body = Expression.Block(
                new[] { local },
                Expression.Assign(local, Expression.Property(null, prop)),
                Expression.Condition(
                    Expression.ReferenceEqual(local, Expression.Constant(null, prop.PropertyType)),
                    Expression.Constant(0),
                    Expression.Property(local, countProp)));

            return Expression.Lambda<Func<int>>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static Type FindTypeByName(Assembly asm, string shortName)
        {
            try
            {
                Type[] types = asm.GetTypes();
                for (int i = 0; i < types.Length; i++)
                {
                    if (string.Equals(types[i].Name, shortName, StringComparison.Ordinal))
                        return types[i];
                }
            }
            catch { }
            return null;
        }

        private static class DrawerManagerBridge<TNpcDrawer, TSceneDrawer>
            where TNpcDrawer : class
            where TSceneDrawer : class
        {
            private static Func<List<TNpcDrawer>> _getNpcDrawers;
            private static Func<List<TSceneDrawer>> _getSceneDrawers;
            private static Func<TNpcDrawer, bool> _getNpcShouldDraw;
            private static Func<TNpcDrawer, int> _getNpcAssocType;
            private static Func<TSceneDrawer, bool> _getSceneShouldDraw;

            public static bool Initialize(FieldInfo npcField, FieldInfo sceneField)
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                PropertyInfo npcShouldProp = typeof(TNpcDrawer).GetProperty("ShouldDrawThisFrame", iFlags);
                PropertyInfo npcTypeProp = typeof(TNpcDrawer).GetProperty("AssosiatedNPCType", iFlags)
                    ?? typeof(TNpcDrawer).GetProperty("AssociatedNPCType", iFlags);
                PropertyInfo sceneShouldProp = typeof(TSceneDrawer).GetProperty("ShouldDrawThisFrame", iFlags);

                if (npcShouldProp == null || npcTypeProp == null || sceneShouldProp == null)
                    return false;

                _getNpcDrawers = Expression.Lambda<Func<List<TNpcDrawer>>>(Expression.Field(null, npcField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getSceneDrawers = Expression.Lambda<Func<List<TSceneDrawer>>>(Expression.Field(null, sceneField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression n = Expression.Parameter(typeof(TNpcDrawer), "n");
                ParameterExpression s = Expression.Parameter(typeof(TSceneDrawer), "s");
                _getNpcShouldDraw = Expression.Lambda<Func<TNpcDrawer, bool>>(Expression.Property(n, npcShouldProp), n)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getNpcAssocType = Expression.Lambda<Func<TNpcDrawer, int>>(Expression.Property(n, npcTypeProp), n)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getSceneShouldDraw = Expression.Lambda<Func<TSceneDrawer, bool>>(Expression.Property(s, sceneShouldProp), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                return true;
            }

            public static void Clear()
            {
                _getNpcDrawers = null;
                _getSceneDrawers = null;
                _getNpcShouldDraw = null;
                _getNpcAssocType = null;
                _getSceneShouldDraw = null;
            }

            public static void OnPrepareDrawerTargets(Action<object, GameTime> orig, object self, GameTime gt)
            {
                if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                    _getNpcDrawers != null && _getSceneDrawers != null)
                {
                    bool anyActive = false;

                    List<TSceneDrawer> scenes = _getSceneDrawers();
                    if (scenes != null)
                    {
                        int sc = scenes.Count;
                        for (int i = 0; i < sc; i++)
                        {
                            TSceneDrawer sd = scenes[i];
                            if (sd != null && _getSceneShouldDraw(sd))
                            {
                                anyActive = true;
                                break;
                            }
                        }
                    }

                    if (!anyActive)
                    {
                        List<TNpcDrawer> npcs = _getNpcDrawers();
                        if (npcs != null)
                        {
                            int nc = npcs.Count;
                            for (int i = 0; i < nc; i++)
                            {
                                TNpcDrawer nd = npcs[i];
                                if (nd != null && _getNpcShouldDraw(nd) && NPC.AnyNPCs(_getNpcAssocType(nd)))
                                {
                                    anyActive = true;
                                    break;
                                }
                            }
                        }
                    }

                    if (!anyActive)
                        return;
                }

                orig(self, gt);
            }
        }

        private static class BloomLineBridge<TDrawInfo>
            where TDrawInfo : struct
        {
            private static Func<TDrawInfo, float> _getOpacity;
            private static Func<TDrawInfo, Vector2> _getScale;

            public static bool Initialize()
            {
                try
                {
                    const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    Type t = typeof(TDrawInfo);
                    FieldInfo opacityField = t.GetField("Opacity", iFlags);
                    FieldInfo scaleField = t.GetField("Scale", iFlags);
                    if (opacityField == null || opacityField.FieldType != typeof(float) ||
                        scaleField == null || scaleField.FieldType != typeof(Vector2))
                    {
                        return false;
                    }

                    ParameterExpression p = Expression.Parameter(t, "info");
                    _getOpacity = Expression.Lambda<Func<TDrawInfo, float>>(Expression.Field(p, opacityField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    _getScale = Expression.Lambda<Func<TDrawInfo, Vector2>>(Expression.Field(p, scaleField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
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
                _getOpacity = null;
                _getScale = null;
            }

            public static void OnDrawBloomLineTelegraph(
                Action<Vector2, TDrawInfo, bool, Vector2?> orig,
                Vector2 drawPosition,
                TDrawInfo drawInfo,
                bool resetSpritebatch,
                Vector2? resolution)
            {
                if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getOpacity != null && _getScale != null)
                {
                    float opacity = _getOpacity(drawInfo);
                    if (opacity <= 0.005f)
                        return;

                    Vector2 scale = _getScale(drawInfo);
                    if (Math.Abs(scale.X) <= 0.5f || Math.Abs(scale.Y) <= 0.5f)
                        return;

                    // Zoom-aware screen-space quad visibility check (100% lossless: skips off-screen
                    // EnterShaderRegion/ExitShaderRegion SpriteBatch flushes from off-screen Probes/bosses).
                    float zoomX = Main.GameViewMatrix.Zoom.X;
                    float zoomY = Main.GameViewMatrix.Zoom.Y;
                    if (zoomX < 0.25f) zoomX = 0.25f;
                    if (zoomY < 0.25f) zoomY = 0.25f;

                    float halfW = Main.screenWidth * 0.5f;
                    float halfH = Main.screenHeight * 0.5f;
                    float visHalfW = halfW / zoomX;
                    float visHalfH = halfH / zoomY;
                    float padX = Math.Abs(scale.X) * 0.55f + 180f;
                    float padY = Math.Abs(scale.Y) * 0.55f + 180f;

                    if (Math.Abs(drawPosition.X - halfW) > visHalfW + padX ||
                        Math.Abs(drawPosition.Y - halfH) > visHalfH + padY)
                    {
                        return;
                    }
                }

                orig(drawPosition, drawInfo, resetSpritebatch, resolution);
            }
        }
    }
}
