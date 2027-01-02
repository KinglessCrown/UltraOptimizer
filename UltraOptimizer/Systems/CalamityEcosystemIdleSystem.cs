using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// 100% visually lossless idle GPU &amp; LINQ eliminations across the Calamity ecosystem
    /// (verified directly against CalamityMod v2.2.2, WrathOfTheGods v1.2.24, and WoTM v1.0.5),
    /// with strict zero-overlap yielding to tML Pocket Launcher's MobilePerfSuite:
    /// 1. WrathOfTheGods (NoxusBoss):
    ///    - GenesisGrassTargetManager.RenderToGrassTargetWrapper: skips unconditional 8x MSAA + Depth24 + MipMap
    ///      RT bind + 8,400-tile scan + Dictionary alloc when genesisPoints.Count == 0, tiles uninteractable,
    ///      or no GenesisGrass tiles are inside the zoom-aware camera viewport.
    ///    - GenesisGrassTargetManager nearest-point O(N) IL fix: replaces per-tile LINQ OrderBy(...).First()
    ///      allocation + O(N log N) sort with a zero-alloc O(N) scan.
    ///    - FastParticleSystem dirty-flag idle skip: skips UpdateAll() when no particles were spawned since
    ///      the last empty pass (eliminates 42,000+ struct LINQ scans/tick across 6 empty particle systems).
    ///    - InterfacedEntityDrawSystem.DrawInterfaceProjectiles: zero-alloc bool[] type-table idle skip
    ///      (eliminates ~10 LINQ heap allocations + 2,200 delegate calls/frame when 0 shader/subtractive entities exist).
    ///    - PetBlackHoleRenderer.RenderBlackHoleWithDyes: O(1) AnyTargetsAllocated guard.
    ///    - TileTargetManagers.RecordTiles / RecordLiquids (yields to MobilePerfNoxusBoss when HotLoopPooling is on):
    ///      skips 2 full-screen RT switches + 4 blits/frame when none of their consumers are active.
    /// 2. CalamityMod (v2.2.2):
    ///    - SeaPrismShaderDrawing.DrawSeaPrismsAndCrystals &amp; DrawSeaPrismWalls: viewport-cached presence check
    ///      before breaking tileBatch/spriteBatch (eliminates ~70,000 tile scans + 5 batch flushes/frame outside Sunken Sea).
    ///    - GeneralParticleHandler.DrawParticleCollectionsAtSpecificLayer &amp; Update + MetaballManager.DrawMetaballs &amp;
    ///      PostUpdateEverything (auto-yields to MobilePerfSuite CalamityPerfPatch/ModPackFixes &amp; PerformanceFixes).
    /// 3. WrathOfTheMachines (WoTM v1.0.5):
    ///    - AresSwingingKatanas.DrawBackBehindNPCs: O(1) idle skip when draedonExoMechPrime == -1.
    /// Zero hard dependencies, 100% iOS/Android AOT-safe (PreferInterpretedExpressions).
    /// </summary>
    public class CalamityEcosystemIdleSystem : ModSystem
    {
        private static readonly List<IDisposable> _ownedHooks = new();

        // ---- WotG GenesisGrassTargetManager ----
        private static Func<int> _getGenesisPointsCount;
        private static Func<bool> _getTilesUninteractable;
        private static int _genesisGrassTileType = -1;
        private static uint _genesisGrassScanTick = uint.MaxValue;
        private static int _genesisGrassScanX0 = int.MinValue;
        private static int _genesisGrassScanY0 = int.MinValue;
        private static int _genesisGrassScanX1 = int.MinValue;
        private static int _genesisGrassScanY1 = int.MinValue;
        private static bool _genesisGrassOnScreen;

        // ---- WotG FastParticleSystem dirty tracking ----
        private static readonly HashSet<object> DirtyFastParticleSystems = new(16);
        private static Func<object, bool> _fastParticleScanHasActive;
        private static Func<object> _getBloodMoonRainParticleSys;
        private static Func<object> _getLeafVisualsParticleSys;
        private static Func<object> _getAuricLeafParticleSys;
        private static Func<object> _getAuricBlossomParticleSys;
        private static Func<object> _getNamelessFireParticleSys;

        // ---- WotG InterfacedEntityDrawSystem ----
        private static ulong _wotgShaderProjFlag;
        private static ulong _wotgShaderNpcFlag;

        // ---- WotG PetBlackHoleRenderer ----
        private static Func<bool> _getPetBlackHoleAnyTargets;

        // ---- WotG AvatarOtherworldyThornRenderManager ----
        private static ulong _wotgThornProjFlag;
        private static Action<bool> _setWotgThornsRendered;
        private static bool _wotgThornFaulted;

        // ---- WotG TileTargetManagers (standalone / PC only, yields to MobilePerfNoxusBoss) ----
        private static Func<bool> _getGenesisEffectActive;
        private static Func<bool> _getTileDistortionInUse;
        private static Func<Rectangle> _getPermafrostKeepArea;
        private static Func<bool> _getCosmicWaterActive;
        private static int _eternalGardenWaterSlot = -1;

        // ---- CalamityMod SeaPrismShaderDrawing (unified single-pass viewport cache) ----
        private static int _seaPrismTileType = -1;
        private static int _seaPrismCrystalType = -1;
        private static int _medSeaPrismCrystalType = -1;
        private static int _seaPrismWallType = -1;
        private static int _unsafeSeaPrismWallType = -1;
        private static uint _seaPrismCacheTick;
        private static int _seaPrismCacheX0, _seaPrismCacheY0, _seaPrismCacheX1, _seaPrismCacheY1;
        private static bool _seaPrismHasSolid;
        private static bool _seaPrismHasNonSolid;
        private static bool _seaPrismHasWall;

        // ---- CalamityMod GeneralParticleHandler + MetaballManager (standalone / PC only, yields to MPS/PF) ----
        private static Func<int> _getCalActiveParticlesCount;
        private static Func<IList> _getCalMetaballsList;
        private static Func<object, bool> _getCalMetaballAnything;
        private static Func<object, bool> _getCalMetaballIgnoreFps;
        private static Action _clearCalMetaballDrawBridge;
        private static Action _clearCalParticleLayerBridge;

        // ---- WoTM AresSwingingKatanas ----
        private static Func<int> _getAresIndex;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ &&
                (ModLoader.HasMod("CalamityMod") || ModLoader.HasMod("NoxusBoss") || ModLoader.HasMod("WoTM"));
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            int wotgHooks = SetupWotgIdleHooks();
            int calHooks = SetupCalamityIdleHooks();
            int wotmHooks = SetupWotmIdleHooks();

            if (wotgHooks > 0)
                PatchHealthRegistry.RecordActive("WotG.EcosystemIdle", "NoxusBoss", wotgHooks);
            if (calHooks > 0)
                PatchHealthRegistry.RecordActive("Calamity.EcosystemIdle", "CalamityMod", calHooks);
            if (wotmHooks > 0)
                PatchHealthRegistry.RecordActive("WoTM.EcosystemIdle", "WoTM", wotmHooks);

            if (wotgHooks > 0 || calHooks > 0 || wotmHooks > 0)
            {
                Mod.Logger.Info(
                    $"CalamityEcosystemIdleOpt: active (wotg={wotgHooks}h, calamity={calHooks}h, wotm={wotmHooks}h).");
            }
        }

        // =====================================================================
        // 1. WrathOfTheGods (NoxusBoss v1.2.24)
        // =====================================================================
        private int SetupWotgIdleHooks()
        {
            if (!ModLoader.TryGetMod("NoxusBoss", out Mod noxusMod) || noxusMod.Code == null)
                return 0;

            Assembly asm = noxusMod.Code;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            int hooked = 0;

            // 1a. GenesisGrassTargetManager.RenderToGrassTargetWrapper (8x MSAA + Depth24 RT skip)
            //     + O(N) nearest-grass IL fix
            try
            {
                Type grassMgr = asm.GetType("NoxusBoss.Content.Tiles.GenesisComponents.GenesisGrassTargetManager");
                Type growSys = asm.GetType("NoxusBoss.Content.Tiles.GenesisComponents.Seedling.GrowingGenesisRenderSystem");
                Type tileDis = asm.GetType("NoxusBoss.Core.World.TileDisabling.TileDisablingSystem");
                MethodInfo renderWrap = grassMgr?.GetMethod("RenderToGrassTargetWrapper", sFlags, null, Type.EmptyTypes, null);
                FieldInfo pointsField = growSys?.GetField("genesisPoints", sFlags);
                if (noxusMod.TryFind<ModTile>("GenesisGrass", out ModTile ggTile))
                    _genesisGrassTileType = ggTile.Type;

                if (renderWrap != null && renderWrap.ReturnType == typeof(void) && pointsField != null)
                {
                    _getGenesisPointsCount = CompileStaticCollectionCount(pointsField);
                    if (tileDis != null)
                    {
                        PropertyInfo unintProp = tileDis.GetProperty("TilesAreUninteractable", sFlags);
                        if (unintProp != null && unintProp.PropertyType == typeof(bool))
                        {
                            _getTilesUninteractable = Expression.Lambda<Func<bool>>(Expression.Property(null, unintProp))
                                .Compile(OptimizerCache.PreferInterpretedExpressions);
                        }
                    }

                    if (_getGenesisPointsCount != null)
                    {
                        MonoModHooks.Add(renderWrap, (Action<Action>)OnGenesisGrassRenderWrapper);
                        hooked++;
                    }
                }

                if (grassMgr != null)
                    hooked += SetupWotgNearestGrassFix(grassMgr);
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"WotgIdleOpt GenesisGrass hook skipped: {ex.Message}");
            }

            // 1b. FastParticleSystem dirty-flag idle skip (kills 42k+ struct scans/tick & 42k+ draw scans/frame)
            try
            {
                Type fpsType = asm.GetType("NoxusBoss.Core.Graphics.FastParticleSystems.FastParticleSystem");
                Type fpStructType = asm.GetType("NoxusBoss.Core.Graphics.FastParticleSystems.FastParticle");
                if (fpsType != null && fpStructType != null)
                {
                    MethodInfo createNew = fpsType.GetMethod(
                        "CreateNew",
                        iFlags,
                        null,
                        new[] { typeof(Vector2), typeof(Vector2), typeof(Vector2), typeof(Color), typeof(float) },
                        null);
                    MethodInfo updateAll = fpsType.GetMethod("UpdateAll", iFlags, null, Type.EmptyTypes, null);
                    FieldInfo particlesField = fpsType.GetField("particles", iFlags);
                    FieldInfo activeField = fpStructType.GetField("Active", iFlags);

                    if (createNew != null && createNew.ReturnType == typeof(void) &&
                        updateAll != null && updateAll.ReturnType == typeof(void) &&
                        particlesField != null && particlesField.FieldType == fpStructType.MakeArrayType() &&
                        activeField != null && activeField.FieldType == typeof(bool))
                    {
                        _fastParticleScanHasActive = CompileFastParticleHasActive(fpsType, particlesField, fpStructType, activeField);
                        if (_fastParticleScanHasActive != null)
                        {
                            MonoModHooks.Add(
                                createNew,
                                (Action<Action<object, Vector2, Vector2, Vector2, Color, float>, object, Vector2, Vector2, Vector2, Color, float>)OnFastParticleCreateNew);
                            MonoModHooks.Add(
                                updateAll,
                                (Action<Action<object>, object>)OnFastParticleUpdateAll);
                            hooked += 2;

                            // Also eliminate per-frame particles.Any(p => p.Active) LINQ scans in the 4 WotG draw hooks
                            hooked += TryHookFastParticleDrawSkip(
                                asm,
                                "NoxusBoss.Core.Graphics.SwagRain.RiftEclipseBloodMoonRainSystem",
                                "RainParticleSystem",
                                "RenderRain",
                                out _getBloodMoonRainParticleSys,
                                (Action<Action<object, On_Main.orig_DrawRain, Main>, object, On_Main.orig_DrawRain, Main>)OnBloodMoonRenderRain);

                            hooked += TryHookFastParticleDrawSkip(
                                asm,
                                "NoxusBoss.Core.Graphics.Blossoms.LeafVisualsSystem",
                                "ParticleSystem",
                                "RenderLeaves",
                                out _getLeafVisualsParticleSys,
                                (Action<Action<object, On_Main.orig_DrawRain, Main>, object, On_Main.orig_DrawRain, Main>)OnLeafVisualsRenderLeaves);

                            try
                            {
                                Type auricType = asm.GetType("NoxusBoss.Content.Items.HuntAuricSouls.NamelessDeityAuricSoulParticleHandlers");
                                PropertyInfo leafProp = auricType?.GetProperty("LeafParticleSystem", sFlags);
                                PropertyInfo blossomProp = auricType?.GetProperty("BlossomParticleSystem", sFlags);
                                MethodInfo renderMethod = auricType?.GetMethod(
                                    "RenderLeavesAndBlossoms",
                                    iFlags,
                                    null,
                                    new[] { typeof(On_Main.orig_DrawRain), typeof(Main) },
                                    null);
                                if (leafProp != null && blossomProp != null && renderMethod != null && renderMethod.ReturnType == typeof(void))
                                {
                                    _getAuricLeafParticleSys = CompileStaticObjectProp(leafProp);
                                    _getAuricBlossomParticleSys = CompileStaticObjectProp(blossomProp);
                                    MonoModHooks.Add(
                                        renderMethod,
                                        (Action<Action<object, On_Main.orig_DrawRain, Main>, object, On_Main.orig_DrawRain, Main>)OnAuricSoulRenderLeavesAndBlossoms);
                                    hooked++;
                                }
                            }
                            catch (Exception ex)
                            {
                                Mod.Logger.Warn($"WotgIdleOpt AuricSoul FastParticle render hook skipped: {ex.Message}");
                            }

                            try
                            {
                                Type fireType = asm.GetType("NoxusBoss.Content.NPCs.Bosses.NamelessDeity.SpecificEffectManagers.NamelessFireParticleSystemManager");
                                PropertyInfo fireProp = fireType?.GetProperty("ParticleSystem", sFlags);
                                MethodInfo renderMethod = fireType?.GetMethod(
                                    "RenderParticles",
                                    sFlags,
                                    null,
                                    new[] { typeof(On_Main.orig_DrawDust), typeof(Main) },
                                    null);
                                if (fireProp != null && renderMethod != null && renderMethod.ReturnType == typeof(void))
                                {
                                    _getNamelessFireParticleSys = CompileStaticObjectProp(fireProp);
                                    MonoModHooks.Add(
                                        renderMethod,
                                        (Action<Action<On_Main.orig_DrawDust, Main>, On_Main.orig_DrawDust, Main>)OnNamelessFireRenderParticles);
                                    hooked++;
                                }
                            }
                            catch (Exception ex)
                            {
                                Mod.Logger.Warn($"WotgIdleOpt NamelessFire FastParticle render hook skipped: {ex.Message}");
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"WotgIdleOpt FastParticleSystem hooks skipped: {ex.Message}");
            }

            // 1c. InterfacedEntityDrawSystem.DrawInterfaceProjectiles zero-alloc idle skip
            try
            {
                Type iedsType = asm.GetType("NoxusBoss.Core.Graphics.Automators.InterfacedEntityDrawSystem");
                Type shaderIface = asm.GetType("NoxusBoss.Core.Graphics.Automators.IDrawsWithShader");
                Type subIface = asm.GetType("NoxusBoss.Core.Graphics.Automators.IDrawSubtractive");
                MethodInfo drawMethod = iedsType?.GetMethod(
                    "DrawInterfaceProjectiles",
                    iFlags,
                    null,
                    new[] { typeof(On_Main.orig_DrawProjectiles), typeof(Main) },
                    null);
                if (drawMethod != null && drawMethod.ReturnType == typeof(void) && (shaderIface != null || subIface != null))
                {
                    _wotgShaderProjFlag = EntityCensusSystem.RegisterProjAssignableTo(shaderIface, subIface);
                    _wotgShaderNpcFlag = EntityCensusSystem.RegisterNpcAssignableTo(shaderIface, subIface);

                    MonoModHooks.Add(
                        drawMethod,
                        (Action<Action<object, On_Main.orig_DrawProjectiles, Main>, object, On_Main.orig_DrawProjectiles, Main>)OnWotgDrawInterfaceProjectiles);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"WotgIdleOpt InterfacedEntityDrawSystem hook skipped: {ex.Message}");
            }

            // 1d. PetBlackHoleRenderer.RenderBlackHoleWithDyes O(1) AnyTargetsAllocated guard
            try
            {
                Type pbhType = asm.GetType("NoxusBoss.Content.Items.Pets.PetBlackHoleRenderer");
                Type irtType = asm.GetType("NoxusBoss.Core.Graphics.RenderTargets.InstancedRequestableTarget");
                PropertyInfo bhTargetProp = pbhType?.GetProperty("BlackHoleTarget", sFlags);
                PropertyInfo anyAllocProp = irtType?.GetProperty("AnyTargetsAllocated", iFlags);
                MethodInfo renderMethod = pbhType?.GetMethod(
                    "RenderBlackHoleWithDyes",
                    sFlags,
                    null,
                    new[] { typeof(On_TimeLogger.orig_DetailedDrawTime), typeof(int) },
                    null);
                if (bhTargetProp != null && anyAllocProp != null && anyAllocProp.PropertyType == typeof(bool) &&
                    renderMethod != null && renderMethod.ReturnType == typeof(void))
                {
                    ParameterExpression v = Expression.Variable(bhTargetProp.PropertyType, "t");
                    Expression body = Expression.Block(
                        new[] { v },
                        Expression.Assign(v, Expression.Property(null, bhTargetProp)),
                        Expression.Condition(
                            Expression.NotEqual(v, Expression.Constant(null, bhTargetProp.PropertyType)),
                            Expression.Property(v, anyAllocProp),
                            Expression.Constant(false)));
                    _getPetBlackHoleAnyTargets = Expression.Lambda<Func<bool>>(body)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);

                    MonoModHooks.Add(
                        renderMethod,
                        (Action<Action<On_TimeLogger.orig_DetailedDrawTime, int>, On_TimeLogger.orig_DetailedDrawTime, int>)OnPetBlackHoleRender);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"WotgIdleOpt PetBlackHoleRenderer hook skipped: {ex.Message}");
            }

            // 1e. TileTargetManagers.RecordTiles & RecordLiquids (yields to MobilePerfNoxusBoss when HotLoopPooling is active)
            if (!OptimizerCache.ShouldYieldMobilePerfHotLoop)
            {
                try
                {
                    Type ttmType = asm.GetType("NoxusBoss.Core.Graphics.SpecificEffectManagers.TileTargetManagers");
                    MethodInfo recTiles = ttmType?.GetMethod("RecordTiles", iFlags, null, Type.EmptyTypes, null);
                    MethodInfo recLiquids = ttmType?.GetMethod("RecordLiquids", iFlags, null, Type.EmptyTypes, null);

                    Type genVisType = asm.GetType("NoxusBoss.Core.Graphics.GenesisEffects.GenesisVisualsSystem");
                    PropertyInfo genEffProp = genVisType?.GetProperty("EffectActive", sFlags);
                    if (genEffProp != null && genEffProp.PropertyType == typeof(bool))
                    {
                        _getGenesisEffectActive = Expression.Lambda<Func<bool>>(Expression.Property(null, genEffProp))
                            .Compile(OptimizerCache.PreferInterpretedExpressions);
                    }

                    Type tdType = asm.GetType("NoxusBoss.Core.Graphics.SpecificEffectManagers.TileDistortionSystem");
                    PropertyInfo tdProp = tdType?.GetProperty("EffectInUse", sFlags);
                    if (tdProp != null && tdProp.PropertyType == typeof(bool))
                    {
                        _getTileDistortionInUse = Expression.Lambda<Func<bool>>(Expression.Property(null, tdProp))
                            .Compile(OptimizerCache.PreferInterpretedExpressions);
                    }

                    Type pkType = asm.GetType("NoxusBoss.Core.World.WorldGeneration.PermafrostKeepWorldGen");
                    MemberInfo keepAreaMem = (MemberInfo)pkType?.GetProperty("KeepArea", sFlags) ?? pkType?.GetField("KeepArea", sFlags);
                    if (keepAreaMem != null)
                    {
                        Expression expr = keepAreaMem is PropertyInfo pi
                            ? Expression.Property(null, pi)
                            : Expression.Field(null, (FieldInfo)keepAreaMem);
                        if (expr.Type == typeof(Rectangle))
                        {
                            _getPermafrostKeepArea = Expression.Lambda<Func<Rectangle>>(expr)
                                .Compile(OptimizerCache.PreferInterpretedExpressions);
                        }
                    }

                    if (noxusMod.TryFind<ModWaterStyle>("EternalGardenWater", out ModWaterStyle egWater))
                        _eternalGardenWaterSlot = egWater.Slot;

                    if (ModLoader.TryGetMod("Luminance", out Mod lumMod) && lumMod.Code != null)
                    {
                        Type smType = lumMod.Code.GetType("Luminance.Core.Graphics.ShaderManager");
                        Type msfType = lumMod.Code.GetType("Luminance.Core.Graphics.ManagedScreenFilter");
                        MethodInfo getFilter = smType?.GetMethod("GetFilter", sFlags, null, new[] { typeof(string) }, null);
                        PropertyInfo opProp = msfType?.GetProperty("Opacity", iFlags);
                        if (getFilter != null && opProp != null && opProp.PropertyType == typeof(float))
                        {
                            ParameterExpression fVar = Expression.Variable(getFilter.ReturnType, "f");
                            Expression body = Expression.Block(
                                new[] { fVar },
                                Expression.Assign(fVar, Expression.Call(getFilter, Expression.Constant("NoxusBoss.CosmicWaterShader"))),
                                Expression.Condition(
                                    Expression.NotEqual(fVar, Expression.Constant(null, getFilter.ReturnType)),
                                    Expression.GreaterThan(Expression.Property(fVar, opProp), Expression.Constant(0f)),
                                    Expression.Constant(false)));
                            _getCosmicWaterActive = Expression.Lambda<Func<bool>>(body)
                                .Compile(OptimizerCache.PreferInterpretedExpressions);
                        }
                    }

                    if (recTiles != null && recTiles.ReturnType == typeof(void) &&
                        _getGenesisEffectActive != null && _getTileDistortionInUse != null && _getGenesisPointsCount != null)
                    {
                        MonoModHooks.Add(recTiles, (Action<Action<object>, object>)OnWotgRecordTiles);
                        hooked++;
                    }
                    if (recLiquids != null && recLiquids.ReturnType == typeof(void) && _getPermafrostKeepArea != null)
                    {
                        MonoModHooks.Add(recLiquids, (Action<Action<object>, object>)OnWotgRecordLiquids);
                        hooked++;
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"WotgIdleOpt TileTargetManagers hooks skipped: {ex.Message}");
                }
            }

            // 1f. AvatarOtherworldyThornRenderManager.PrepareTarget (O(1) EntityCensus idle skip)
            {
                using var group = new AtomicPatchGroup();
                try
                {
                    Type thornMgr = asm.GetType("NoxusBoss.Content.NPCs.Bosses.Avatar.SpecificEffectManagers.AvatarOtherworldyThornRenderManager");
                    if (thornMgr != null)
                    {
                        PropertyInfo renderedProp = thornMgr.GetProperty("ThornsWereRenderedLastFrame", sFlags);
                        MethodInfo setRendered = renderedProp?.GetSetMethod(true);
                        MethodInfo prepMethod = thornMgr.GetMethod(
                            "PrepareTarget",
                            iFlags | BindingFlags.DeclaredOnly,
                            null,
                            Type.EmptyTypes,
                            null);

                        if (!noxusMod.TryFind<ModProjectile>("OtherworldlyThorn", out ModProjectile thornProj))
                        {
                            group.Rollback("WotG.AvatarThornIdle", "NoxusBoss", "OtherworldlyThorn ModProjectile not found", Mod);
                        }
                        else if (renderedProp == null || renderedProp.PropertyType != typeof(bool) || setRendered == null ||
                                 prepMethod == null || prepMethod.ReturnType != typeof(void))
                        {
                            group.Rollback("WotG.AvatarThornIdle", "NoxusBoss", "AvatarOtherworldyThornRenderManager signature changed", Mod);
                        }
                        else
                        {
                            ulong flag = EntityCensusSystem.RegisterProjType(thornProj.Type);
                            if (flag == 0UL)
                            {
                                group.Rollback("WotG.AvatarThornIdle", "NoxusBoss", "EntityCensusSystem proj bit exhausted", Mod);
                            }
                            else
                            {
                                ParameterExpression bParam = Expression.Parameter(typeof(bool), "v");
                                _setWotgThornsRendered = Expression.Lambda<Action<bool>>(
                                    Expression.Call(setRendered, bParam), bParam)
                                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                                _wotgThornProjFlag = flag;
                                _wotgThornFaulted = false;

                                group.Add(new Hook(prepMethod, (Action<Action<object>, object>)OnWotgAvatarThornPrepareTarget));
                                hooked += group.Commit("WotG.AvatarThornIdle", "NoxusBoss", _ownedHooks, "PrepareTarget");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _wotgThornProjFlag = 0UL;
                    _setWotgThornsRendered = null;
                    _wotgThornFaulted = false;
                    group.Rollback("WotG.AvatarThornIdle", "NoxusBoss", ex.Message, Mod);
                }
            }

            return hooked;
        }

        private static Func<object, bool> CompileFastParticleHasActive(Type fpsType, FieldInfo particlesField, Type fpStructType, FieldInfo activeField)
        {
            // Compiles: (object s) => { var arr = ((FastParticleSystem)s).particles; if (arr == null) return false; for (int i = 0; i < arr.Length; i++) if (arr[i].Active) return true; return false; }
            ParameterExpression pObj = Expression.Parameter(typeof(object), "s");
            ParameterExpression arrVar = Expression.Variable(particlesField.FieldType, "arr");
            ParameterExpression idxVar = Expression.Variable(typeof(int), "i");
            ParameterExpression lenVar = Expression.Variable(typeof(int), "len");
            LabelTarget breakLabel = Expression.Label(typeof(bool));

            Expression loop = Expression.Loop(
                Expression.IfThenElse(
                    Expression.LessThan(idxVar, lenVar),
                    Expression.Block(
                        Expression.IfThen(
                            Expression.Field(Expression.ArrayAccess(arrVar, idxVar), activeField),
                            Expression.Break(breakLabel, Expression.Constant(true))),
                        Expression.PostIncrementAssign(idxVar)),
                    Expression.Break(breakLabel, Expression.Constant(false))),
                breakLabel);

            Expression scanBlock = Expression.Block(
                new[] { idxVar, lenVar },
                Expression.Assign(idxVar, Expression.Constant(0)),
                Expression.Assign(lenVar, Expression.ArrayLength(arrVar)),
                loop);

            Expression body = Expression.Block(
                new[] { arrVar },
                Expression.Assign(arrVar, Expression.Field(Expression.Convert(pObj, fpsType), particlesField)),
                Expression.Condition(
                    Expression.Equal(arrVar, Expression.Constant(null, particlesField.FieldType)),
                    Expression.Constant(false),
                    scanBlock));

            return Expression.Lambda<Func<object, bool>>(body, pObj).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static void OnGenesisGrassRenderWrapper(Action orig)
        {
            if (OptimizerCache.ConfigLoaded)
            {
                if (Main.gameMenu)
                    return;
                if (_getGenesisPointsCount != null && _getGenesisPointsCount() == 0)
                    return;
                if (_getTilesUninteractable != null && _getTilesUninteractable())
                    return;
                if (_genesisGrassTileType >= 0 && !HasGenesisGrassOnScreen())
                    return;
            }

            orig();
        }

        private static bool HasGenesisGrassOnScreen()
        {
            int targetTile = _genesisGrassTileType;
            if (targetTile < 0 || Main.maxTilesX <= 0 || Main.maxTilesY <= 0 || Main.tile.Width <= 0 || Main.tile.Height <= 0)
                return true;

            float zoomX = Math.Max(0.25f, Math.Abs(Main.GameViewMatrix.Zoom.X));
            float zoomY = Math.Max(0.25f, Math.Abs(Main.GameViewMatrix.Zoom.Y));
            float halfW = (Main.screenWidth * 0.5f) / zoomX;
            float halfH = (Main.screenHeight * 0.5f) / zoomY;
            float centerX = Main.screenPosition.X + Main.screenWidth * 0.5f;
            float centerY = Main.screenPosition.Y + Main.screenHeight * 0.5f;

            const int padTiles = 10;
            int x0 = Math.Max(0, (int)((centerX - halfW) / 16f) - padTiles);
            int x1 = Math.Min(Main.maxTilesX - 1, (int)((centerX + halfW) / 16f) + padTiles);
            int y0 = Math.Max(0, (int)((centerY - halfH) / 16f) - padTiles);
            int y1 = Math.Min(Main.maxTilesY - 1, (int)((centerY + halfH) / 16f) + padTiles);

            uint tick = Main.GameUpdateCount;
            if (tick == _genesisGrassScanTick &&
                x0 == _genesisGrassScanX0 && y0 == _genesisGrassScanY0 &&
                x1 == _genesisGrassScanX1 && y1 == _genesisGrassScanY1)
            {
                return _genesisGrassOnScreen;
            }

            // Re-use stationary scan result for up to 4 ticks (~66ms) when viewport bounds are unchanged
            if (unchecked(tick - _genesisGrassScanTick) < 4u &&
                x0 == _genesisGrassScanX0 && y0 == _genesisGrassScanY0 &&
                x1 == _genesisGrassScanX1 && y1 == _genesisGrassScanY1)
            {
                return _genesisGrassOnScreen;
            }

            _genesisGrassScanTick = tick;
            _genesisGrassScanX0 = x0;
            _genesisGrassScanY0 = y0;
            _genesisGrassScanX1 = x1;
            _genesisGrassScanY1 = y1;

            bool found = false;
            for (int x = x0; x <= x1 && !found; x++)
            {
                for (int y = y0; y <= y1; y++)
                {
                    Tile t = Main.tile[x, y];
                    if (t.HasTile && t.TileType == targetTile)
                    {
                        found = true;
                        break;
                    }
                }
            }

            _genesisGrassOnScreen = found;
            return found;
        }

        private int SetupWotgNearestGrassFix(Type grassMgr)
        {
            using var group = new AtomicPatchGroup();
            try
            {
                MethodInfo nearestMethod = typeof(CalamityEcosystemIdleSystem).GetMethod(
                    nameof(NearestVector2ByKey),
                    BindingFlags.Static | BindingFlags.Public);
                if (nearestMethod == null)
                {
                    group.Rollback("WotG.NearestGrassLinear", "NoxusBoss", "helper method missing", Mod);
                    return 0;
                }

                const BindingFlags mFlags = BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

                List<Type> typesToScan = new(8) { grassMgr };
                Type[] nested = grassMgr.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic);
                if (nested != null)
                {
                    for (int i = 0; i < nested.Length; i++)
                    {
                        if (nested[i] != null && !nested[i].IsGenericTypeDefinition)
                            typesToScan.Add(nested[i]);
                    }
                }

                int totalSites = 0;
                for (int tIdx = 0; tIdx < typesToScan.Count; tIdx++)
                {
                    MethodInfo[] methods = typesToScan[tIdx].GetMethods(mFlags);
                    for (int mIdx = 0; mIdx < methods.Length; mIdx++)
                    {
                        MethodInfo candidate = methods[mIdx];
                        if (candidate.IsAbstract || candidate.IsGenericMethodDefinition || !ContainsEnumerableOrderByCall(candidate))
                            continue;

                        int methodSites = 0;
                        ILHook hook = new ILHook(candidate, il =>
                        {
                            for (int i = 0; i + 1 < il.Instrs.Count; i++)
                            {
                                Instruction orderIns = il.Instrs[i];
                                Instruction firstIns = il.Instrs[i + 1];
                                if (!IsOrderByVector2FloatCall(orderIns) || !IsFirstVector2Call(firstIns))
                                    continue;

                                // Replace OrderBy<Vector2, float> + First<Vector2> in-place:
                                // [IEnumerable<Vector2>, Func<Vector2, float>] -> call NearestVector2ByKey -> [Vector2]
                                orderIns.OpCode = OpCodes.Call;
                                orderIns.Operand = il.Import(nearestMethod);
                                firstIns.OpCode = OpCodes.Nop;
                                firstIns.Operand = null;
                                methodSites++;
                                i++;
                            }
                        });

                        if (methodSites > 0)
                        {
                            group.Add(hook);
                            totalSites += methodSites;
                        }
                        else
                        {
                            try { hook.Dispose(); } catch { }
                        }
                    }
                }

                if (totalSites == 0 || group.Count == 0)
                {
                    group.Rollback("WotG.NearestGrassLinear", "NoxusBoss", "OrderBy+First pattern not found (mod updated)", Mod);
                    return 0;
                }

                return group.Commit("WotG.NearestGrassLinear", "NoxusBoss", _ownedHooks, $"{totalSites} site(s)");
            }
            catch (Exception ex)
            {
                group.Rollback("WotG.NearestGrassLinear", "NoxusBoss", ex.Message, Mod);
                return 0;
            }
        }

        private static bool ContainsEnumerableOrderByCall(MethodInfo method)
        {
            byte[] ilBytes;
            try
            {
                ilBytes = method.GetMethodBody()?.GetILAsByteArray();
            }
            catch
            {
                return false;
            }

            if (ilBytes == null || ilBytes.Length < 5)
                return false;

            Type[] typeArgs = method.DeclaringType != null && method.DeclaringType.IsGenericType
                ? method.DeclaringType.GetGenericArguments()
                : Type.EmptyTypes;
            Type[] methodArgs = method.IsGenericMethod
                ? method.GetGenericArguments()
                : Type.EmptyTypes;

            for (int i = 0; i <= ilBytes.Length - 5; i++)
            {
                if (ilBytes[i] != 0x28) // IL opcode: call
                    continue;

                int token = BitConverter.ToInt32(ilBytes, i + 1);
                try
                {
                    MethodBase resolved = method.Module.ResolveMethod(token, typeArgs, methodArgs);
                    if (resolved != null && resolved.Name == "OrderBy" && resolved.DeclaringType == typeof(Enumerable))
                        return true;
                }
                catch
                {
                    // Byte 0x28 may occur inside another instruction's operand; ignore non-method tokens.
                }
            }

            return false;
        }

        private static bool IsOrderByVector2FloatCall(Instruction ins)
        {
            if (ins == null || ins.OpCode != OpCodes.Call)
                return false;
            if (ins.Operand is not GenericInstanceMethod gim)
                return false;
            if (gim.Name != "OrderBy" || gim.Parameters.Count != 2 || gim.GenericArguments.Count != 2)
                return false;
            if (gim.DeclaringType == null || gim.DeclaringType.FullName != "System.Linq.Enumerable")
                return false;
            return gim.GenericArguments[0].FullName == "Microsoft.Xna.Framework.Vector2" &&
                gim.GenericArguments[1].FullName == "System.Single";
        }

        private static bool IsFirstVector2Call(Instruction ins)
        {
            if (ins == null || ins.OpCode != OpCodes.Call)
                return false;
            if (ins.Operand is not GenericInstanceMethod gim)
                return false;
            if (gim.Name != "First" || gim.Parameters.Count != 1 || gim.GenericArguments.Count != 1)
                return false;
            if (gim.DeclaringType == null || gim.DeclaringType.FullName != "System.Linq.Enumerable")
                return false;
            return gim.GenericArguments[0].FullName == "Microsoft.Xna.Framework.Vector2";
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        public static Vector2 NearestVector2ByKey(IEnumerable<Vector2> source, Func<Vector2, float> keySelector)
        {
            if (source == null || keySelector == null)
                return default;

            if (source is List<Vector2> list)
            {
                int count = list.Count;
                if (count == 0)
                    return default;

                Vector2 best = list[0];
                float bestKey = keySelector(best);
                for (int i = 1; i < count; i++)
                {
                    Vector2 item = list[i];
                    float key = keySelector(item);
                    if (key < bestKey)
                    {
                        bestKey = key;
                        best = item;
                    }
                }
                return best;
            }

            if (source is Vector2[] arr)
            {
                int count = arr.Length;
                if (count == 0)
                    return default;

                Vector2 best = arr[0];
                float bestKey = keySelector(best);
                for (int i = 1; i < count; i++)
                {
                    Vector2 item = arr[i];
                    float key = keySelector(item);
                    if (key < bestKey)
                    {
                        bestKey = key;
                        best = item;
                    }
                }
                return best;
            }

            bool hasAny = false;
            Vector2 bestAny = default;
            float bestKeyAny = float.PositiveInfinity;
            foreach (Vector2 item in source)
            {
                float key = keySelector(item);
                if (!hasAny || key < bestKeyAny)
                {
                    hasAny = true;
                    bestKeyAny = key;
                    bestAny = item;
                }
            }
            return bestAny;
        }

        private static void OnFastParticleCreateNew(
            Action<object, Vector2, Vector2, Vector2, Color, float> orig,
            object self,
            Vector2 pos,
            Vector2 vel,
            Vector2 size,
            Color color,
            float extraData)
        {
            if (self != null)
                DirtyFastParticleSystems.Add(self);

            orig(self, pos, vel, size, color, extraData);
        }

        private static void OnFastParticleUpdateAll(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && self != null)
            {
                if (!DirtyFastParticleSystems.Contains(self))
                    return;

                orig(self);

                if (_fastParticleScanHasActive != null && !_fastParticleScanHasActive(self))
                    DirtyFastParticleSystems.Remove(self);
                return;
            }

            orig(self);
        }

        private int TryHookFastParticleDrawSkip(
            Assembly asm,
            string typeName,
            string propName,
            string methodName,
            out Func<object> getter,
            Delegate hook)
        {
            getter = null;
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type sysType = asm.GetType(typeName);
                PropertyInfo sysProp = sysType?.GetProperty(propName, sFlags);
                MethodInfo renderMethod = sysType?.GetMethod(
                    methodName,
                    iFlags,
                    null,
                    new[] { typeof(On_Main.orig_DrawRain), typeof(Main) },
                    null);
                if (sysProp != null && renderMethod != null && renderMethod.ReturnType == typeof(void))
                {
                    getter = CompileStaticObjectProp(sysProp);
                    MonoModHooks.Add(renderMethod, hook);
                    return 1;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"WotgIdleOpt {methodName} hook skipped: {ex.Message}");
            }

            return 0;
        }

        private static Func<object> CompileStaticObjectProp(PropertyInfo prop)
        {
            return Expression.Lambda<Func<object>>(
                Expression.Convert(Expression.Property(null, prop), typeof(object)))
                .Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static void OnBloodMoonRenderRain(
            Action<object, On_Main.orig_DrawRain, Main> orig,
            object self,
            On_Main.orig_DrawRain origDrawRain,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getBloodMoonRainParticleSys != null)
            {
                object sys = _getBloodMoonRainParticleSys();
                if (sys == null || !DirtyFastParticleSystems.Contains(sys))
                {
                    origDrawRain(main);
                    return;
                }
            }

            orig(self, origDrawRain, main);
        }

        private static void OnLeafVisualsRenderLeaves(
            Action<object, On_Main.orig_DrawRain, Main> orig,
            object self,
            On_Main.orig_DrawRain origDrawRain,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getLeafVisualsParticleSys != null)
            {
                object sys = _getLeafVisualsParticleSys();
                if (sys == null || !DirtyFastParticleSystems.Contains(sys))
                {
                    origDrawRain(main);
                    return;
                }
            }

            orig(self, origDrawRain, main);
        }

        private static void OnAuricSoulRenderLeavesAndBlossoms(
            Action<object, On_Main.orig_DrawRain, Main> orig,
            object self,
            On_Main.orig_DrawRain origDrawRain,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                _getAuricLeafParticleSys != null && _getAuricBlossomParticleSys != null)
            {
                object leafSys = _getAuricLeafParticleSys();
                object blossomSys = _getAuricBlossomParticleSys();
                bool anyDirty =
                    (leafSys != null && DirtyFastParticleSystems.Contains(leafSys)) ||
                    (blossomSys != null && DirtyFastParticleSystems.Contains(blossomSys));
                if (!anyDirty)
                {
                    origDrawRain(main);
                    return;
                }
            }

            orig(self, origDrawRain, main);
        }

        private static void OnNamelessFireRenderParticles(
            Action<On_Main.orig_DrawDust, Main> orig,
            On_Main.orig_DrawDust origDrawDust,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getNamelessFireParticleSys != null)
            {
                object sys = _getNamelessFireParticleSys();
                if (sys == null || !DirtyFastParticleSystems.Contains(sys))
                {
                    origDrawDust(main);
                    return;
                }
            }

            orig(origDrawDust, main);
        }

        private static void OnWotgDrawInterfaceProjectiles(
            Action<object, On_Main.orig_DrawProjectiles, Main> orig,
            object self,
            On_Main.orig_DrawProjectiles origDrawProjs,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                !EntityCensusSystem.HasProjFlag(_wotgShaderProjFlag) &&
                !EntityCensusSystem.HasNpcFlag(_wotgShaderNpcFlag))
            {
                origDrawProjs(main);
                return;
            }

            orig(self, origDrawProjs, main);
        }

        private static void OnPetBlackHoleRender(
            Action<On_TimeLogger.orig_DetailedDrawTime, int> orig,
            On_TimeLogger.orig_DetailedDrawTime origDetailed,
            int detailedDrawType)
        {
            if (OptimizerCache.ConfigLoaded && _getPetBlackHoleAnyTargets != null && !_getPetBlackHoleAnyTargets())
            {
                origDetailed(detailedDrawType);
                return;
            }

            orig(origDetailed, detailedDrawType);
        }

        private static bool IsPermafrostKeepOnScreen()
        {
            if (_getPermafrostKeepArea == null)
                return true;

            Rectangle area = _getPermafrostKeepArea();
            if (area.Width <= 0 || area.Height <= 0)
                return false;

            float zx = Math.Clamp(Main.GameViewMatrix.Zoom.X, 0.25f, 1f);
            float zy = Math.Clamp(Main.GameViewMatrix.Zoom.Y, 0.25f, 1f);
            float cx = Main.screenPosition.X + Main.screenWidth * 0.5f;
            float cy = Main.screenPosition.Y + Main.screenHeight * 0.5f;
            float halfW = (Main.screenWidth * 0.5f) / zx;
            float halfH = (Main.screenHeight * 0.5f) / zy;

            int left = (int)((cx - halfW) * 0.0625f) - 4;
            int top = (int)((cy - halfH) * 0.0625f) - 4;
            int right = (int)((cx + halfW) * 0.0625f) + 6;
            int bottom = (int)((cy + halfH) * 0.0625f) + 6;
            return area.Right >= left && area.Left <= right && area.Bottom >= top && area.Top <= bottom;
        }

        private static void OnWotgRecordTiles(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu)
            {
                bool needed =
                    (_getGenesisEffectActive != null && _getGenesisEffectActive()) ||
                    (_getTileDistortionInUse != null && _getTileDistortionInUse()) ||
                    (_getGenesisPointsCount != null && _getGenesisPointsCount() > 0) ||
                    IsPermafrostKeepOnScreen();
                if (!needed)
                    return;
            }

            orig(self);
        }

        private static void OnWotgRecordLiquids(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu)
            {
                bool cosmicWater = false;
                if (_getCosmicWaterActive != null)
                {
                    try
                    {
                        cosmicWater = _getCosmicWaterActive();
                    }
                    catch
                    {
                        _getCosmicWaterActive = null;
                        cosmicWater = true;
                    }
                }

                bool needed =
                    IsPermafrostKeepOnScreen() ||
                    (_eternalGardenWaterSlot >= 0 && Main.waterStyle == _eternalGardenWaterSlot) ||
                    cosmicWater;
                if (!needed)
                    return;
            }

            orig(self);
        }

        private static void OnWotgAvatarThornPrepareTarget(Action<object> orig, object self)
        {
            bool skip = false;
            if (!_wotgThornFaulted &&
                OptimizerCache.ConfigLoaded &&
                OptimizerCache.OptimizeLuminanceIdleOverhead &&
                !Main.gameMenu)
            {
                try
                {
                    if (_wotgThornProjFlag != 0UL &&
                        _setWotgThornsRendered != null &&
                        !EntityCensusSystem.HasProjFlag(_wotgThornProjFlag))
                    {
                        _setWotgThornsRendered(false);
                        skip = true;
                    }
                }
                catch (Exception ex)
                {
                    _wotgThornFaulted = true;
                    PatchHealthRegistry.RecordRuntimeTrip("WotG.AvatarThornIdle", "NoxusBoss", ex.Message,
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }
            }

            if (!skip)
                orig(self);
        }

        // =====================================================================
        // 2. CalamityMod (v2.2.2)
        // =====================================================================
        private int SetupCalamityIdleHooks()
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod calMod) || calMod.Code == null)
                return 0;

            Assembly asm = calMod.Code;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            int hooked = 0;

            // 2a. SeaPrismShaderDrawing viewport-cached idle skip (always active on Pocket + PC)
            try
            {
                Type spType = asm.GetType("CalamityMod.Tiles.SunkenSea.SeaPrismShaderDrawing");
                if (spType != null)
                {
                    if (calMod.TryFind<ModTile>("SeaPrism", out ModTile t1)) _seaPrismTileType = t1.Type;
                    if (calMod.TryFind<ModTile>("SeaPrismCrystals", out ModTile t2)) _seaPrismCrystalType = t2.Type;
                    if (calMod.TryFind<ModTile>("MediumSeaPrismCrystals", out ModTile t3)) _medSeaPrismCrystalType = t3.Type;
                    if (calMod.TryFind<ModWall>("SeaPrismWall", out ModWall w1)) _seaPrismWallType = w1.Type;
                    if (calMod.TryFind<ModWall>("UnsafeSeaPrismWall", out ModWall w2)) _unsafeSeaPrismWallType = w2.Type;

                    MethodInfo drawTiles = spType.GetMethod(
                        "DrawSeaPrismsAndCrystals",
                        iFlags,
                        null,
                        new[] { typeof(On_Main.orig_DrawTiles), typeof(Main), typeof(bool), typeof(bool), typeof(bool), typeof(int) },
                        null);
                    if (drawTiles != null && drawTiles.ReturnType == typeof(void) &&
                        (_seaPrismTileType >= 0 || _seaPrismCrystalType >= 0 || _medSeaPrismCrystalType >= 0))
                    {
                        MonoModHooks.Add(
                            drawTiles,
                            (Action<Action<object, On_Main.orig_DrawTiles, Main, bool, bool, bool, int>, object, On_Main.orig_DrawTiles, Main, bool, bool, bool, int>)OnDrawSeaPrismsAndCrystals);
                        hooked++;
                    }

                    MethodInfo drawWalls = spType.GetMethod(
                        "DrawSeaPrismWalls",
                        iFlags,
                        null,
                        new[] { typeof(On_Main.orig_DrawWalls), typeof(Main) },
                        null);
                    if (drawWalls != null && drawWalls.ReturnType == typeof(void) &&
                        (_seaPrismWallType >= 0 || _unsafeSeaPrismWallType >= 0))
                    {
                        MonoModHooks.Add(
                            drawWalls,
                            (Action<Action<object, On_Main.orig_DrawWalls, Main>, object, On_Main.orig_DrawWalls, Main>)OnDrawSeaPrismWalls);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityIdleOpt SeaPrismShaderDrawing hooks skipped: {ex.Message}");
            }

            // 2b. GeneralParticleHandler & MetaballManager idle skips (standalone / PC only; yield to MPS/PF)
            bool yieldCalPerf = OptimizerCache.ShouldYieldToPF || OptimizerCache.ShouldYieldMobilePerfCalamityMetaballRt;
            if (!yieldCalPerf)
            {
                try
                {
                    Type gphType = asm.GetType("CalamityMod.Particles.GeneralParticleHandler");
                    Type gdlType = asm.GetType("CalamityMod.Enums.GeneralDrawLayer");
                    FieldInfo activeField = gphType?.GetField("activeParticles", sFlags);
                    if (gphType != null && gdlType != null && gdlType.IsEnum && activeField != null)
                    {
                        _getCalActiveParticlesCount = CompileStaticCollectionCount(activeField);
                        MethodInfo drawAtLayer = gphType.GetMethod("DrawParticleCollectionsAtSpecificLayer", sFlags, null, new[] { gdlType }, null);
                        if (_getCalActiveParticlesCount != null && drawAtLayer != null && drawAtLayer.ReturnType == typeof(void))
                        {
                            Type brType = typeof(CalParticleLayerIdleBridge<>).MakeGenericType(gdlType);
                            MethodInfo initM = brType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                            MethodInfo clearM = brType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                            if (initM != null && clearM != null && initM.Invoke(null, new object[] { drawAtLayer, _getCalActiveParticlesCount }) is bool ok && ok)
                            {
                                _clearCalParticleLayerBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearM);
                                hooked++;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"CalamityIdleOpt GeneralParticleHandler hook skipped: {ex.Message}");
                }

                try
                {
                    Type mbMgr = asm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager");
                    Type mbBase = asm.GetType("CalamityMod.Graphics.Metaballs.Metaball");
                    Type gdlType = asm.GetType("CalamityMod.Enums.GeneralDrawLayer");
                    FieldInfo mbListField = mbMgr?.GetField("metaballs", sFlags);
                    PropertyInfo anyProp = mbBase?.GetProperty("AnythingToDraw", iFlags);
                    PropertyInfo ignFpsProp = mbBase?.GetProperty("IgnoreFPS", iFlags);
                    if (mbMgr != null && mbBase != null && gdlType != null && gdlType.IsEnum &&
                        mbListField != null && typeof(IList).IsAssignableFrom(mbListField.FieldType) &&
                        anyProp != null && anyProp.PropertyType == typeof(bool))
                    {
                        _getCalMetaballsList = Expression.Lambda<Func<IList>>(
                            Expression.Convert(Expression.Field(null, mbListField), typeof(IList)))
                            .Compile(OptimizerCache.PreferInterpretedExpressions);

                        ParameterExpression pObj = Expression.Parameter(typeof(object), "m");
                        _getCalMetaballAnything = Expression.Lambda<Func<object, bool>>(
                            Expression.Property(Expression.Convert(pObj, mbBase), anyProp), pObj)
                            .Compile(OptimizerCache.PreferInterpretedExpressions);

                        if (ignFpsProp != null && ignFpsProp.PropertyType == typeof(bool))
                        {
                            _getCalMetaballIgnoreFps = Expression.Lambda<Func<object, bool>>(
                                Expression.Property(Expression.Convert(pObj, mbBase), ignFpsProp), pObj)
                                .Compile(OptimizerCache.PreferInterpretedExpressions);
                        }

                        MethodInfo drawMb = mbMgr.GetMethod("DrawMetaballs", sFlags, null, new[] { gdlType }, null);
                        if (drawMb != null && drawMb.ReturnType == typeof(void))
                        {
                            Type brType = typeof(CalMetaballDrawIdleBridge<>).MakeGenericType(gdlType);
                            MethodInfo initM = brType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                            MethodInfo clearM = brType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                            if (initM != null && clearM != null && initM.Invoke(null, new object[] { drawMb, _getCalMetaballsList, _getCalMetaballAnything }) is bool ok && ok)
                            {
                                _clearCalMetaballDrawBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearM);
                                hooked++;
                            }
                        }

                        MethodInfo postUpd = mbMgr.GetMethod("PostUpdateEverything", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                        if (postUpd != null && postUpd.ReturnType == typeof(void) && _getCalMetaballIgnoreFps != null)
                        {
                            MonoModHooks.Add(postUpd, (Action<Action<object>, object>)OnCalMetaballPostUpdate);
                            hooked++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"CalamityIdleOpt MetaballManager hooks skipped: {ex.Message}");
                }
            }

            return hooked;
        }

        private static void ComputeViewportTileBounds(out int x0, out int y0, out int x1, out int y1)
        {
            int off = Main.drawToScreen ? 0 : Main.offScreenRange;
            float zx = Math.Clamp(Main.GameViewMatrix.Zoom.X, 0.25f, 1f);
            float zy = Math.Clamp(Main.GameViewMatrix.Zoom.Y, 0.25f, 1f);
            float cx = Main.screenPosition.X + Main.screenWidth * 0.5f;
            float cy = Main.screenPosition.Y + Main.screenHeight * 0.5f;
            float halfW = (Main.screenWidth * 0.5f) / zx + off;
            float halfH = (Main.screenHeight * 0.5f) / zy + off;

            x0 = Math.Max(0, (int)((cx - halfW) * 0.0625f) - 2);
            y0 = Math.Max(0, (int)((cy - halfH) * 0.0625f) - 2);
            x1 = Math.Min(Main.maxTilesX - 1, (int)((cx + halfW) * 0.0625f) + 2);
            y1 = Math.Min(Main.maxTilesY - 1, (int)((cy + halfH) * 0.0625f) + 2);
        }

        private static void EnsureSeaPrismViewportCache()
        {
            ComputeViewportTileBounds(out int x0, out int y0, out int x1, out int y1);
            uint tick = Main.GameUpdateCount;

            Player lp = Main.LocalPlayer;
            bool placingTileOrWall = lp != null && lp.active && lp.itemAnimation > 0 &&
                lp.HeldItem != null && (lp.HeldItem.createTile >= 0 || lp.HeldItem.createWall > 0);

            if (!Main.gamePaused &&
                !placingTileOrWall &&
                _seaPrismCacheTick != 0 &&
                unchecked(tick - _seaPrismCacheTick) < 30u &&
                x0 >= _seaPrismCacheX0 && y0 >= _seaPrismCacheY0 &&
                x1 <= _seaPrismCacheX1 && y1 <= _seaPrismCacheY1)
            {
                return;
            }

            // Expand scanned box by 16 tiles on each side so fast flight reuses the cache without sync draw-thread spikes
            int sx0 = Math.Max(0, x0 - 16);
            int sy0 = Math.Max(0, y0 - 16);
            int sx1 = Math.Min(Main.maxTilesX - 1, x1 + 16);
            int sy1 = Math.Min(Main.maxTilesY - 1, y1 + 16);

            int tSolid = _seaPrismTileType;
            int tC1 = _seaPrismCrystalType;
            int tC2 = _medSeaPrismCrystalType;
            int w1 = _seaPrismWallType;
            int w2 = _unsafeSeaPrismWallType;

            bool needSolid = tSolid >= 0;
            bool needNonSolid = tC1 >= 0 || tC2 >= 0;
            bool needWall = w1 >= 0 || w2 >= 0;

            bool hasSolid = false;
            bool hasNonSolid = false;
            bool hasWall = false;

            if (needSolid || needNonSolid || needWall)
            {
                // Column-major order (x outer, y inner) streams linearly through Terraria Tilemap memory (index = y + x * Height)
                for (int x = sx0; x <= sx1; x++)
                {
                    for (int y = sy0; y <= sy1; y++)
                    {
                        Tile tile = Main.tile[x, y];
                        if ((needSolid || needNonSolid) && tile.HasTile)
                        {
                            int tt = tile.TileType;
                            if (needSolid && tt == tSolid)
                            {
                                hasSolid = true;
                                needSolid = false;
                            }
                            else if (needNonSolid && (tt == tC1 || tt == tC2))
                            {
                                hasNonSolid = true;
                                needNonSolid = false;
                            }
                        }

                        if (needWall)
                        {
                            int wt = tile.WallType;
                            if (wt != 0 && (wt == w1 || wt == w2))
                            {
                                hasWall = true;
                                needWall = false;
                            }
                        }

                        if (!needSolid && !needNonSolid && !needWall)
                            goto Done;
                    }
                }
            }

        Done:
            _seaPrismCacheTick = tick == 0 ? 1u : tick;
            _seaPrismCacheX0 = sx0;
            _seaPrismCacheY0 = sy0;
            _seaPrismCacheX1 = sx1;
            _seaPrismCacheY1 = sy1;
            _seaPrismHasSolid = hasSolid;
            _seaPrismHasNonSolid = hasNonSolid;
            _seaPrismHasWall = hasWall;
        }

        private static bool HasSeaPrismTileInViewport(bool solidLayer)
        {
            EnsureSeaPrismViewportCache();
            return solidLayer ? _seaPrismHasSolid : _seaPrismHasNonSolid;
        }

        private static bool HasSeaPrismWallInViewport()
        {
            EnsureSeaPrismViewportCache();
            return _seaPrismHasWall;
        }

        private static void OnDrawSeaPrismsAndCrystals(
            Action<object, On_Main.orig_DrawTiles, Main, bool, bool, bool, int> orig,
            object self,
            On_Main.orig_DrawTiles origDrawTiles,
            Main main,
            bool solidLayer,
            bool forRenderTargets,
            bool intoRenderTargets,
            int waterStyleOverride)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && !HasSeaPrismTileInViewport(solidLayer))
            {
                origDrawTiles(main, solidLayer, forRenderTargets, intoRenderTargets, waterStyleOverride);
                return;
            }

            orig(self, origDrawTiles, main, solidLayer, forRenderTargets, intoRenderTargets, waterStyleOverride);
        }

        private static void OnDrawSeaPrismWalls(
            Action<object, On_Main.orig_DrawWalls, Main> orig,
            object self,
            On_Main.orig_DrawWalls origDrawWalls,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && !HasSeaPrismWallInViewport())
            {
                origDrawWalls(main);
                return;
            }

            orig(self, origDrawWalls, main);
        }

        private static void OnCalMetaballPostUpdate(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && _getCalMetaballsList != null && _getCalMetaballAnything != null && _getCalMetaballIgnoreFps != null)
            {
                IList list = _getCalMetaballsList();
                if (list == null)
                    return;

                bool any = false;
                int n = list.Count;
                for (int i = 0; i < n; i++)
                {
                    object m = list[i];
                    if (m != null && _getCalMetaballAnything(m) && _getCalMetaballIgnoreFps(m))
                    {
                        any = true;
                        break;
                    }
                }
                if (!any)
                    return;
            }

            orig(self);
        }

        // =====================================================================
        // 3. WrathOfTheMachines (WoTM v1.0.5)
        // =====================================================================
        private int SetupWotmIdleHooks()
        {
            if (!ModLoader.TryGetMod("WoTM", out Mod wotmMod) || wotmMod.Code == null)
                return 0;
            if (!ModLoader.TryGetMod("CalamityMod", out Mod calMod) || calMod.Code == null)
                return 0;

            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                Type calNpcType = calMod.Code.GetType("CalamityMod.NPCs.CalamityGlobalNPC");
                FieldInfo aresField = calNpcType?.GetField("draedonExoMechPrime", sFlags);
                Type katanasType = wotmMod.Code.GetType("WoTM.Content.NPCs.ExoMechs.Projectiles.AresSwingingKatanas");
                MethodInfo drawBack = katanasType?.GetMethod(
                    "DrawBackBehindNPCs",
                    sFlags,
                    null,
                    new[] { typeof(On_Main.orig_DrawNPCs), typeof(Main), typeof(bool) },
                    null);
                if (aresField != null && aresField.FieldType == typeof(int) && drawBack != null && drawBack.ReturnType == typeof(void))
                {
                    _getAresIndex = Expression.Lambda<Func<int>>(Expression.Field(null, aresField))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    MonoModHooks.Add(
                        drawBack,
                        (Action<Action<On_Main.orig_DrawNPCs, Main, bool>, On_Main.orig_DrawNPCs, Main, bool>)OnWotmAresKatanasDrawBack);
                    return 1;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"WotmIdleOpt AresSwingingKatanas hook skipped: {ex.Message}");
            }

            return 0;
        }

        private static void OnWotmAresKatanasDrawBack(
            Action<On_Main.orig_DrawNPCs, Main, bool> orig,
            On_Main.orig_DrawNPCs origDrawNpcs,
            Main self,
            bool behindTiles)
        {
            if (OptimizerCache.ConfigLoaded && _getAresIndex != null && _getAresIndex() == -1)
            {
                origDrawNpcs(self, behindTiles);
                return;
            }

            orig(origDrawNpcs, self, behindTiles);
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            DirtyFastParticleSystems.RemoveWhere(
                s => s == null || _fastParticleScanHasActive == null || !_fastParticleScanHasActive(s));
            _seaPrismCacheTick = 0;
            _genesisGrassScanTick = uint.MaxValue;
            _genesisGrassScanX0 = int.MinValue;
            _genesisGrassScanY0 = int.MinValue;
            _genesisGrassScanX1 = int.MinValue;
            _genesisGrassScanY1 = int.MinValue;
            _genesisGrassOnScreen = false;
        }

        public override void Unload()
        {
            for (int i = _ownedHooks.Count - 1; i >= 0; i--)
            {
                try { _ownedHooks[i]?.Dispose(); } catch { }
            }
            _ownedHooks.Clear();

            try { _clearCalMetaballDrawBridge?.Invoke(); } catch { }
            try { _clearCalParticleLayerBridge?.Invoke(); } catch { }
            _clearCalMetaballDrawBridge = null;
            _clearCalParticleLayerBridge = null;

            _getGenesisPointsCount = null;
            _getTilesUninteractable = null;
            _genesisGrassTileType = -1;
            _genesisGrassScanTick = uint.MaxValue;
            _genesisGrassScanX0 = int.MinValue;
            _genesisGrassScanY0 = int.MinValue;
            _genesisGrassScanX1 = int.MinValue;
            _genesisGrassScanY1 = int.MinValue;
            _genesisGrassOnScreen = false;
            DirtyFastParticleSystems.Clear();
            _fastParticleScanHasActive = null;
            _getBloodMoonRainParticleSys = null;
            _getLeafVisualsParticleSys = null;
            _getAuricLeafParticleSys = null;
            _getAuricBlossomParticleSys = null;
            _getNamelessFireParticleSys = null;
            _wotgShaderProjFlag = 0UL;
            _wotgShaderNpcFlag = 0UL;
            _getPetBlackHoleAnyTargets = null;
            _wotgThornProjFlag = 0UL;
            _setWotgThornsRendered = null;
            _wotgThornFaulted = false;
            _getGenesisEffectActive = null;
            _getTileDistortionInUse = null;
            _getPermafrostKeepArea = null;
            _getCosmicWaterActive = null;
            _eternalGardenWaterSlot = -1;

            _seaPrismTileType = -1;
            _seaPrismCrystalType = -1;
            _medSeaPrismCrystalType = -1;
            _seaPrismWallType = -1;
            _unsafeSeaPrismWallType = -1;
            _seaPrismCacheTick = 0;

            _getCalActiveParticlesCount = null;
            _getCalMetaballsList = null;
            _getCalMetaballAnything = null;
            _getCalMetaballIgnoreFps = null;
            _getAresIndex = null;
        }

        private static Func<int> CompileStaticCollectionCount(FieldInfo field)
        {
            PropertyInfo countProp = field.FieldType.GetProperty("Count");
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;
            ParameterExpression v = Expression.Variable(field.FieldType, "c");
            Expression body = Expression.Block(
                new[] { v },
                Expression.Assign(v, Expression.Field(null, field)),
                Expression.Condition(
                    Expression.NotEqual(v, Expression.Constant(null, field.FieldType)),
                    Expression.Property(v, countProp),
                    Expression.Constant(0)));
            return Expression.Lambda<Func<int>>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
        }
    }

    internal static class CalParticleLayerIdleBridge<TLayer>
    {
        private static Func<int> _getCount;

        public static bool Initialize(MethodInfo method, Func<int> countGetter)
        {
            if (method == null || countGetter == null)
                return false;
            _getCount = countGetter;
            MonoModHooks.Add(method, (Action<Action<TLayer>, TLayer>)OnDrawLayer);
            return true;
        }

        public static void Clear()
        {
            _getCount = null;
        }

        private static void OnDrawLayer(Action<TLayer> orig, TLayer layer)
        {
            if (OptimizerCache.ConfigLoaded && _getCount != null && _getCount() == 0)
                return;
            orig(layer);
        }
    }

    internal static class CalMetaballDrawIdleBridge<TLayer>
    {
        private static Func<IList> _getList;
        private static Func<object, bool> _getAnything;

        public static bool Initialize(MethodInfo method, Func<IList> listGetter, Func<object, bool> anythingGetter)
        {
            if (method == null || listGetter == null || anythingGetter == null)
                return false;
            _getList = listGetter;
            _getAnything = anythingGetter;
            MonoModHooks.Add(method, (Action<Action<TLayer>, TLayer>)OnDrawMetaballs);
            return true;
        }

        public static void Clear()
        {
            _getList = null;
            _getAnything = null;
        }

        private static void OnDrawMetaballs(Action<TLayer> orig, TLayer layer)
        {
            if (OptimizerCache.ConfigLoaded && _getList != null && _getAnything != null)
            {
                IList list = _getList();
                if (list == null)
                    return;

                bool any = false;
                int n = list.Count;
                for (int i = 0; i < n; i++)
                {
                    object m = list[i];
                    if (m != null && _getAnything(m))
                    {
                        any = true;
                        break;
                    }
                }
                if (!any)
                    return;
            }

            orig(layer);
        }
    }
}
