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
using Terraria.Graphics.Renderers;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Client-side optimizer for CatalystMod and CalamityHunt (v1.1.x &amp; v1.2.4+; zero hard dependencies, loaded only when either mod is present):
    /// - CatalystMod:
    ///   1. NebulaManager.DrawToTarget &amp; DrawNebulaLayer 100% lossless idle skip: eliminates 4 full-screen RT swaps,
    ///      3 full-screen Clears, 3 full-screen shaders (GreenScreen + 4-texture NebulaSky), and 2 SpriteBatch breaks
    ///      every frame whenever NebParticles, NebMaskedSprites, Player foamParticleList1, and NebulaSpear/NovaBeam are all empty.
    /// - CalamityHunt (dual-version v1.1.x ParticleSystem + v1.2.4+ DefaultParticleRenderer):
    ///   1. CosmosMetaball.DrawTarget &amp; ShakerSludgeMetaball.DrawTarget 100% lossless idle skip: eliminates 2 full-screen
    ///      RT renders, 2 full-screen shader passes, 6 SpriteBatch flushes, and 2x 1000-proj LINQ scans every frame when empty.
    ///   2. ParticleSystem (v1.1.x) / DefaultParticleRenderer (v1.2.4+) Update &amp; Draw 100% lossless empty skip
    ///      + profile-gated spawn cap (always calling IPooledParticle.RestInPool() on v1.2.4+ drops to prevent pool leaks).
    ///   3. Goozma RenderTargetDrawContent (2000x2000 + 1024x1024 PreserveContents RTs) 2x cadence under BossRenderTargetCadence.
    ///   4. SlimeMonsoonSky zero-opacity filter ("HuntOfTheOldGods:SlimeMonsoon") suppression + GoozmaSystem/CursorSystem alloc skips.
    ///   5. Save-guarded Config sync (case-insensitive for both v1.1 camelCase &amp; v1.2.4+ PascalCase) under ExternalConfigGuard.
    /// 100% iOS/Android AOT-safe (PreferInterpretedExpressions).
    /// </summary>
    public class CatalystAndHuntOptimizerSystem : ModSystem
    {
        private static readonly List<IDisposable> _ownedHooks = new();
        private static bool _active;

        // =====================================================================
        // CatalystMod NebulaManager state
        // =====================================================================
        private static Func<object, object> _catGetNebulaLayer;
        private static Func<object, int> _catGetNebParticlesCount;
        private static Func<object, int> _catGetNebMaskedSpritesCount;
        private static Func<Player, int> _catGetPlayerFoamCount;
        private static ulong _catFoamProjFlag;
        private static uint _catPlayerScanTick = uint.MaxValue;
        private static bool _catAnyPlayerFoam;
        private static bool _catNebulaActiveThisFrame;

        // =====================================================================
        // CalamityHunt state
        // =====================================================================
        private static bool _huntLoaded;
        private static Action _clearHuntParticleBridge;
        private static Action _resetHuntParticleScratch;
        private static Func<int> _huntGetCosmosParticlesCount;
        private static Func<int> _huntGetShakerParticlesCount;
        private static ulong _huntBlackHoleProjFlag;
        private static Filter _huntMonsoonFilter;
        private static bool _huntMonsoonFilterLookedUp;
        private static Filter _huntBlackHoleFilter;
        private static bool _huntBlackHoleFilterLookedUp;
        private static Filter _huntPluripotentFilter;
        private static bool _huntPluripotentFilterLookedUp;

        // Goozma RenderTargetDrawContent cadence
        private static Func<object> _huntGetGoozmaContent;
        private static Func<object> _huntGetCordContent;
        private static Func<object, bool> _huntRtGetReady;
        private static Func<object, bool> _huntRtGetRequestedAny;
        private static Action<object, bool> _huntRtSetRequestedAny;
        private static uint _huntRtWarmupCount;

        // CursorSystem & GoozmaSystem lossless alloc skips
        private static Func<Array> _huntGetCursorRopes;
        private static Func<Player, bool> _huntGetTendrilCursor;

        // DarkSludge.DrawShapes + DrawSludge 100% lossless idle skip (v1.2.4+)
        private static ulong _huntDarkSludgeProjFlag;
        private static Func<bool> _huntHasDarkSludgeChunk;
        private static Action _clearHuntDarkSludgeBridge;
        private static bool _huntDarkSludgeActiveThisFrame;
        private static bool _huntDarkSludgeFaulted;

        // Save-guarded CalamityHunt.Common.Systems.Config (case-insensitive: v1.1 camelCase & v1.2.4+ PascalCase)
        private static Type _huntCfgType;
        private static object _huntCfgInstance;
        private static PropertyInfo _huntMonsoonLightningProp;
        private static PropertyInfo _huntStressShakeProp;
        private static PropertyInfo _huntPhotosensitiveProp;
        private static PropertyInfo _huntMonsoonDistortionProp;
        private static bool _origHuntLightning = true;
        private static float _origHuntShake = 2f;
        private static bool _origHuntPhoto = true;
        private static float _origHuntDistortion = 1f;
        private static bool _hasOrigHuntCfg;
        private static bool _huntCfgApplied;
        private static uint _lastHuntCfgRev = uint.MaxValue;
        private static int _lastHuntCfgTier = -1;
        private static bool _lastHuntCfgBoss;
        private static bool _lastHuntCfgStress;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && (ModLoader.HasMod("CatalystMod") || ModLoader.HasMod("CalamityHunt"));
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            int catHooks = 0;
            int huntHooks = 0;
            bool huntCfg = false;

            if (ModLoader.TryGetMod("CatalystMod", out Mod catMod) && catMod.Code != null)
            {
                catHooks = SetupCatalystNebulaSkip(catMod, catMod.Code);
                if (catHooks > 0)
                    PatchHealthRegistry.RecordActive("Catalyst.NebulaSkip", "CatalystMod", catHooks);
            }

            if (ModLoader.TryGetMod("CalamityHunt", out Mod huntMod) && huntMod.Code != null)
            {
                _huntLoaded = true;
                Assembly huntAsm = huntMod.Code;
                int huntPartHooks = SetupHuntParticleSystem(huntAsm);
                int huntMetaHooks = SetupHuntMetaballSkips(huntMod, huntAsm);
                int huntDarkSludgeHooks = SetupHuntDarkSludgeSkip(huntMod, huntAsm);
                int huntRtHooks = SetupHuntGoozmaRtCadence(huntAsm);
                int huntMiscHooks = SetupHuntMiscSkips(huntAsm);
                huntHooks = huntPartHooks + huntMetaHooks + huntDarkSludgeHooks + huntRtHooks + huntMiscHooks;
                if (huntRtHooks > 0)
                    PatchHealthRegistry.RecordActive("CalamityHunt.GoozmaRt", "CalamityHunt", huntRtHooks);
                if (huntMiscHooks > 0)
                    PatchHealthRegistry.RecordActive("CalamityHunt.MiscIdle", "CalamityHunt", huntMiscHooks);
                huntCfg = BindHuntClientConfig(huntAsm);
            }

            if (catHooks > 0 || huntHooks > 0 || huntCfg)
            {
                _active = true;
                Mod.Logger.Info(
                    $"CatalystAndHuntOpt: active (catalystHooks={catHooks}, huntHooks={huntHooks}, huntConfig={huntCfg}).");
            }
        }

        // =====================================================================
        // 1. CatalystMod NebulaManager 100% lossless idle skip
        // =====================================================================
        private int SetupCatalystNebulaSkip(Mod catMod, Assembly catAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type mgrType = catAsm.GetType("CatalystMod.Graphics.NebulaManager");
                Type layerType = catAsm.GetType("CatalystMod.Graphics.NebulaLayer");
                Type ppType = catAsm.GetType("CatalystMod.ParticlePlayer");
                if (mgrType == null || layerType == null || ppType == null)
                    return 0;

                PropertyInfo layerProp = mgrType.GetProperty("NebulaLayer", iFlags);
                PropertyInfo nebPartProp = layerType.GetProperty("NebParticles", iFlags);
                PropertyInfo nebMaskProp = layerType.GetProperty("NebMaskedSprites", iFlags);
                FieldInfo foamField = ppType.GetField("foamParticleList1", iFlags);
                MethodInfo drawToTarget = mgrType.GetMethod(
                    "DrawToTarget",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(SpriteBatch), typeof(GraphicsDevice) },
                    null);
                MethodInfo drawLayer = mgrType.GetMethod(
                    "DrawNebulaLayer",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(SpriteBatch) },
                    null);

                if (layerProp == null || nebPartProp == null || nebMaskProp == null ||
                    foamField == null || drawToTarget == null || drawLayer == null)
                {
                    return 0;
                }

                // Compile Player -> player.GetModPlayer<ParticlePlayer>().foamParticleList1.Count
                MethodInfo getModPlayerGeneric = typeof(Player).GetMethod(
                    "GetModPlayer", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                PropertyInfo foamCountProp = foamField.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
                if (getModPlayerGeneric == null || foamCountProp == null)
                    return 0;

                MethodInfo getParticlePlayer = getModPlayerGeneric.MakeGenericMethod(ppType);
                ParameterExpression playerParam = Expression.Parameter(typeof(Player), "p");
                ParameterExpression ppVar = Expression.Variable(ppType, "pp");
                ParameterExpression listVar = Expression.Variable(foamField.FieldType, "list");
                Expression foamCountBody = Expression.Block(
                    new[] { ppVar, listVar },
                    Expression.Assign(ppVar, Expression.Call(playerParam, getParticlePlayer)),
                    Expression.Condition(
                        Expression.ReferenceEqual(ppVar, Expression.Constant(null, ppType)),
                        Expression.Constant(0),
                        Expression.Block(
                            Expression.Assign(listVar, Expression.Field(ppVar, foamField)),
                            Expression.Condition(
                                Expression.ReferenceEqual(listVar, Expression.Constant(null, foamField.FieldType)),
                                Expression.Constant(0),
                                Expression.Property(listVar, foamCountProp)))));
                _catGetPlayerFoamCount = Expression.Lambda<Func<Player, int>>(foamCountBody, playerParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression mgrParam = Expression.Parameter(typeof(object), "m");
                _catGetNebulaLayer = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Property(Expression.Convert(mgrParam, mgrType), layerProp), typeof(object)), mgrParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                _catGetNebParticlesCount = CompileInstancePropCollectionCountGetter(layerType, nebPartProp);
                _catGetNebMaskedSpritesCount = CompileInstancePropCollectionCountGetter(layerType, nebMaskProp);
                if (_catGetNebParticlesCount == null || _catGetNebMaskedSpritesCount == null)
                    return 0;

                int spearType = catMod.TryFind<ModProjectile>("NebulaSpear", out ModProjectile spear) ? spear.Type : -1;
                int beamType = catMod.TryFind<ModProjectile>("NovaBeam", out ModProjectile beam) ? beam.Type : -1;
                _catFoamProjFlag = EntityCensusSystem.RegisterProjTypes(spearType, beamType);
                if ((spearType >= 0 || beamType >= 0) && _catFoamProjFlag == 0UL)
                    return 0;

                MonoModHooks.Add(
                    drawToTarget,
                    (Action<Action<object, SpriteBatch, GraphicsDevice>, object, SpriteBatch, GraphicsDevice>)OnCatalystNebulaDrawToTarget);
                MonoModHooks.Add(
                    drawLayer,
                    (Action<Action<object, SpriteBatch>, object, SpriteBatch>)OnCatalystNebulaDrawLayer);

                return 2;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CatalystAndHuntOpt CatalystMod NebulaManager skipped: {ex.Message}");
                return 0;
            }
        }

        private static bool HasAnyCatalystPlayerOrProjFoam()
        {
            if (_catFoamProjFlag != 0UL && EntityCensusSystem.HasProjFlag(_catFoamProjFlag))
                return true;

            uint tick = Main.GameUpdateCount;
            if (tick == _catPlayerScanTick)
                return _catAnyPlayerFoam;

            _catPlayerScanTick = tick;
            bool found = false;

            Player[] players = Main.player;
            if (players != null && _catGetPlayerFoamCount != null)
            {
                int lim = Math.Min(Main.maxPlayers, players.Length);
                for (int i = 0; i < lim; i++)
                {
                    Player p = players[i];
                    if (p != null && p.active && _catGetPlayerFoamCount(p) > 0)
                    {
                        found = true;
                        break;
                    }
                }
            }

            _catAnyPlayerFoam = found;
            return found;
        }

        private static void OnCatalystNebulaDrawToTarget(
            Action<object, SpriteBatch, GraphicsDevice> orig,
            object self,
            SpriteBatch sb,
            GraphicsDevice gd)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && self != null &&
                _catGetNebulaLayer != null && _catGetNebParticlesCount != null && _catGetNebMaskedSpritesCount != null)
            {
                object layer = _catGetNebulaLayer(self);
                bool hasContent = layer != null &&
                    (_catGetNebParticlesCount(layer) > 0 ||
                     _catGetNebMaskedSpritesCount(layer) > 0 ||
                     HasAnyCatalystPlayerOrProjFoam());

                _catNebulaActiveThisFrame = hasContent;
                if (!hasContent)
                    return;
            }
            else
            {
                _catNebulaActiveThisFrame = true;
            }

            orig(self, sb, gd);
        }

        private static void OnCatalystNebulaDrawLayer(
            Action<object, SpriteBatch> orig,
            object self,
            SpriteBatch sb)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && !_catNebulaActiveThisFrame)
                return;

            orig(self, sb);
        }

        // =====================================================================
        // 2. CalamityHunt ParticleSystem (v1.1.x) / DefaultParticleRenderer (v1.2.4+)
        // =====================================================================
        private int SetupHuntParticleSystem(Assembly huntAsm)
        {
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            // First try CalamityHunt v1.2.4+ DefaultParticleRenderer + IGoozParticle
            Type dprType = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.DefaultParticleRenderer");
            Type goozIface = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.IGoozParticle");
            if (dprType != null && goozIface != null && typeof(IPooledParticle).IsAssignableFrom(goozIface))
            {
                using var group = new AtomicPatchGroup();
                try
                {
                    FieldInfo deferredField = dprType.GetField("deferredParticles", iFlags);
                    FieldInfo immediateField = dprType.GetField("immediateParticles", iFlags);
                    MethodInfo updateMethod = dprType.GetMethod("Update", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    MethodInfo drawMethod = dprType.GetMethod("Draw", iFlags | BindingFlags.DeclaredOnly, null, new[] { typeof(SpriteBatch) }, null);
                    MethodInfo addMethod = dprType.GetMethod("Add", iFlags | BindingFlags.DeclaredOnly, null, new[] { goozIface }, null);

                    if (deferredField == null || immediateField == null || updateMethod == null || drawMethod == null)
                    {
                        group.Rollback("CalamityHunt.Particles", "CalamityHunt", "DefaultParticleRenderer fields/methods changed", Mod);
                        return 0;
                    }

                    Type bridgeType = typeof(HuntV2ParticleBridge<,>).MakeGenericType(dprType, goozIface);
                    MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                    MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                    MethodInfo onUpdate = bridgeType.GetMethod("OnUpdate", BindingFlags.Static | BindingFlags.Public);
                    MethodInfo onDraw = bridgeType.GetMethod("OnDraw", BindingFlags.Static | BindingFlags.Public);
                    MethodInfo onAdd = bridgeType.GetMethod("OnAdd", BindingFlags.Static | BindingFlags.Public);

                    if (initMethod == null || onUpdate == null || onDraw == null ||
                        !(bool)initMethod.Invoke(null, new object[] { deferredField, immediateField, huntAsm }))
                    {
                        group.Rollback("CalamityHunt.Particles", "CalamityHunt", "DefaultParticleRenderer bridge init failed", Mod);
                        return 0;
                    }

                    if (clearMethod != null)
                        _clearHuntParticleBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                    Type origUpdateType = typeof(Action<>).MakeGenericType(dprType);
                    Type hookUpdateType = typeof(Action<,>).MakeGenericType(origUpdateType, dprType);
                    group.Add(new Hook(updateMethod, Delegate.CreateDelegate(hookUpdateType, onUpdate)));

                    Type origDrawType = typeof(Action<,>).MakeGenericType(dprType, typeof(SpriteBatch));
                    Type hookDrawType = typeof(Action<,,>).MakeGenericType(origDrawType, dprType, typeof(SpriteBatch));
                    group.Add(new Hook(drawMethod, Delegate.CreateDelegate(hookDrawType, onDraw)));

                    if (addMethod != null && onAdd != null)
                    {
                        Type origAddType = typeof(Action<,>).MakeGenericType(dprType, goozIface);
                        Type hookAddType = typeof(Action<,,>).MakeGenericType(origAddType, dprType, goozIface);
                        group.Add(new Hook(addMethod, Delegate.CreateDelegate(hookAddType, onAdd)));
                    }

                    return group.Commit("CalamityHunt.Particles", "CalamityHunt", _ownedHooks, "v1.2.4+ DefaultParticleRenderer");
                }
                catch (Exception ex)
                {
                    try { _clearHuntParticleBridge?.Invoke(); } catch { }
                    _clearHuntParticleBridge = null;
                    group.Rollback("CalamityHunt.Particles", "CalamityHunt", ex.Message, Mod);
                    return 0;
                }
            }

            // Legacy CalamityHunt v1.1.x ParticleSystem path
            try
            {
                Type psType = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.ParticleSystem");
                Type particleType = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.Particle");
                if (psType == null || particleType == null)
                {
                    PatchHealthRegistry.RecordAutoDisabled("CalamityHunt.Particles", "CalamityHunt", "ParticleRenderer/ParticleSystem not found", Mod);
                    return 0;
                }

                FieldInfo particlesField = psType.GetField("particles", iFlags);
                MethodInfo addMethod = psType.GetMethod("Add", iFlags | BindingFlags.DeclaredOnly, null, new[] { particleType }, null);
                MethodInfo updateMethod = psType.GetMethod("Update", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                MethodInfo drawMethod = psType.GetMethod("Draw", iFlags | BindingFlags.DeclaredOnly, null, new[] { typeof(SpriteBatch), typeof(bool) }, null);

                if (particlesField == null || updateMethod == null || drawMethod == null)
                {
                    PatchHealthRegistry.RecordAutoDisabled("CalamityHunt.Particles", "CalamityHunt", "ParticleSystem signature changed", Mod);
                    return 0;
                }

                Type bridgeType = typeof(HuntParticleBridge<,>).MakeGenericType(psType, particleType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo resetScratchMethod = bridgeType.GetMethod("ResetScratch", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onAdd = bridgeType.GetMethod("OnAdd", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onUpdate = bridgeType.GetMethod("OnUpdate", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDraw = bridgeType.GetMethod("OnDraw", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || onUpdate == null || onDraw == null)
                    return 0;

                bool ok = (bool)initMethod.Invoke(null, new object[] { particlesField, huntAsm });
                if (!ok)
                    return 0;

                if (clearMethod != null)
                    _clearHuntParticleBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);
                if (resetScratchMethod != null)
                    _resetHuntParticleScratch = (Action)Delegate.CreateDelegate(typeof(Action), resetScratchMethod);

                int hooked = 0;

                Type origUpdateType = typeof(Action<>).MakeGenericType(psType);
                Type hookUpdateType = typeof(Action<,>).MakeGenericType(origUpdateType, psType);
                MonoModHooks.Add(updateMethod, Delegate.CreateDelegate(hookUpdateType, onUpdate));
                hooked++;

                Type origDrawType = typeof(Action<,,>).MakeGenericType(psType, typeof(SpriteBatch), typeof(bool));
                Type hookDrawType = typeof(Action<,,,>).MakeGenericType(origDrawType, psType, typeof(SpriteBatch), typeof(bool));
                MonoModHooks.Add(drawMethod, Delegate.CreateDelegate(hookDrawType, onDraw));
                hooked++;

                if (addMethod != null && onAdd != null)
                {
                    Type origAddType = typeof(Action<,>).MakeGenericType(psType, particleType);
                    Type hookAddType = typeof(Action<,,>).MakeGenericType(origAddType, psType, particleType);
                    MonoModHooks.Add(addMethod, Delegate.CreateDelegate(hookAddType, onAdd));
                    hooked++;
                }

                if (hooked > 0)
                    PatchHealthRegistry.RecordActive("CalamityHunt.Particles", "CalamityHunt", hooked, "v1.1.x ParticleSystem");

                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CatalystAndHuntOpt CalamityHunt ParticleSystem skipped: {ex.Message}");
                PatchHealthRegistry.RecordAutoDisabled("CalamityHunt.Particles", "CalamityHunt", ex.Message, Mod);
                return 0;
            }
        }

        // =====================================================================
        // 3. CalamityHunt CosmosMetaball & ShakerSludgeMetaball lossless idle skip
        // =====================================================================
        private int SetupHuntMetaballSkips(Mod huntMod, Assembly huntAsm)
        {
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            if (huntMod.TryFind<ModProjectile>("StellarBlackHole", out ModProjectile blackHole))
                _huntBlackHoleProjFlag = EntityCensusSystem.RegisterProjType(blackHole.Type);

            // First try CalamityHunt v1.2.4+ static ParticleRenderer Particles { get; } backed by DefaultParticleRenderer
            Type dprType = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.DefaultParticleRenderer");
            FieldInfo v2Deferred = dprType?.GetField("deferredParticles", iFlags);
            FieldInfo v2Immediate = dprType?.GetField("immediateParticles", iFlags);
            if (dprType != null && v2Deferred != null && v2Immediate != null)
            {
                using var group = new AtomicPatchGroup();
                try
                {
                    Type cosmosType = huntAsm.GetType("CalamityHunt.Common.Graphics.RenderTargets.CosmosMetaball");
                    if (cosmosType != null && _huntBlackHoleProjFlag != 0UL)
                    {
                        PropertyInfo psProp = cosmosType.GetProperty("Particles", sFlags);
                        MethodInfo drawTarget = cosmosType.GetMethod(
                            "DrawTarget",
                            iFlags | BindingFlags.DeclaredOnly,
                            null,
                            new[] { typeof(On_Main.orig_DoDraw_DrawNPCsOverTiles), typeof(Main) },
                            null);
                        if (psProp != null && drawTarget != null)
                        {
                            _huntGetCosmosParticlesCount = CompileV2MetaballRendererCount(psProp, dprType, v2Deferred, v2Immediate);
                            if (_huntGetCosmosParticlesCount != null)
                            {
                                group.Add(new Hook(
                                    drawTarget,
                                    (Action<Action<object, On_Main.orig_DoDraw_DrawNPCsOverTiles, Main>, object, On_Main.orig_DoDraw_DrawNPCsOverTiles, Main>)OnCosmosDrawTarget));
                            }
                        }
                    }

                    Type shakerType = huntAsm.GetType("CalamityHunt.Common.Graphics.RenderTargets.ShakerSludgeMetaball");
                    if (shakerType != null)
                    {
                        PropertyInfo psProp = shakerType.GetProperty("Particles", sFlags);
                        MethodInfo drawTarget = shakerType.GetMethod(
                            "DrawTarget",
                            iFlags | BindingFlags.DeclaredOnly,
                            null,
                            new[] { typeof(On_Main.orig_DoDraw_DrawNPCsOverTiles), typeof(Main) },
                            null);
                        if (psProp != null && drawTarget != null)
                        {
                            _huntGetShakerParticlesCount = CompileV2MetaballRendererCount(psProp, dprType, v2Deferred, v2Immediate);
                            if (_huntGetShakerParticlesCount != null)
                            {
                                group.Add(new Hook(
                                    drawTarget,
                                    (Action<Action<object, On_Main.orig_DoDraw_DrawNPCsOverTiles, Main>, object, On_Main.orig_DoDraw_DrawNPCsOverTiles, Main>)OnShakerDrawTarget));
                            }
                        }
                    }

                    if (group.Count > 0)
                        return group.Commit("CalamityHunt.Metaballs", "CalamityHunt", _ownedHooks, "v1.2.4+ Particles");

                    group.Rollback("CalamityHunt.Metaballs", "CalamityHunt", "Cosmos/Shaker DrawTarget not found", Mod);
                    return 0;
                }
                catch (Exception ex)
                {
                    group.Rollback("CalamityHunt.Metaballs", "CalamityHunt", ex.Message, Mod);
                    return 0;
                }
            }

            // Legacy CalamityHunt v1.1.x static ParticleSystem particles field
            int hooked = 0;
            try
            {
                Type psType = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.ParticleSystem");
                FieldInfo innerSetField = psType?.GetField("particles", iFlags);
                if (psType == null || innerSetField == null)
                {
                    PatchHealthRegistry.RecordAutoDisabled("CalamityHunt.Metaballs", "CalamityHunt", "ParticleSystem/DefaultParticleRenderer not found", Mod);
                    return 0;
                }

                Type cosmosType = huntAsm.GetType("CalamityHunt.Common.Graphics.RenderTargets.CosmosMetaball");
                if (cosmosType != null && _huntBlackHoleProjFlag != 0UL)
                {
                    FieldInfo psField = cosmosType.GetField("particles", sFlags);
                    MethodInfo drawTarget = cosmosType.GetMethod(
                        "DrawTarget",
                        iFlags | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(On_Main.orig_DoDraw_DrawNPCsOverTiles), typeof(Main) },
                        null);
                    if (psField != null && drawTarget != null)
                    {
                        _huntGetCosmosParticlesCount = CompileNestedStaticSetCount(psField, psType, innerSetField);
                        if (_huntGetCosmosParticlesCount != null)
                        {
                            MonoModHooks.Add(
                                drawTarget,
                                (Action<Action<object, On_Main.orig_DoDraw_DrawNPCsOverTiles, Main>, object, On_Main.orig_DoDraw_DrawNPCsOverTiles, Main>)OnCosmosDrawTarget);
                            hooked++;
                        }
                    }
                }

                Type shakerType = huntAsm.GetType("CalamityHunt.Common.Graphics.RenderTargets.ShakerSludgeMetaball");
                if (shakerType != null)
                {
                    FieldInfo psField = shakerType.GetField("particles", sFlags);
                    MethodInfo drawTarget = shakerType.GetMethod(
                        "DrawTarget",
                        iFlags | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(On_Main.orig_DoDraw_DrawNPCsOverTiles), typeof(Main) },
                        null);
                    if (psField != null && drawTarget != null)
                    {
                        _huntGetShakerParticlesCount = CompileNestedStaticSetCount(psField, psType, innerSetField);
                        if (_huntGetShakerParticlesCount != null)
                        {
                            MonoModHooks.Add(
                                drawTarget,
                                (Action<Action<object, On_Main.orig_DoDraw_DrawNPCsOverTiles, Main>, object, On_Main.orig_DoDraw_DrawNPCsOverTiles, Main>)OnShakerDrawTarget);
                            hooked++;
                        }
                    }
                }

                if (hooked > 0)
                    PatchHealthRegistry.RecordActive("CalamityHunt.Metaballs", "CalamityHunt", hooked, "v1.1.x particles");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CatalystAndHuntOpt CalamityHunt Metaball skips failed: {ex.Message}");
                PatchHealthRegistry.RecordAutoDisabled("CalamityHunt.Metaballs", "CalamityHunt", ex.Message, Mod);
            }

            return hooked;
        }

        private static void OnCosmosDrawTarget(
            Action<object, On_Main.orig_DoDraw_DrawNPCsOverTiles, Main> orig,
            object self,
            On_Main.orig_DoDraw_DrawNPCsOverTiles origDraw,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                _huntGetCosmosParticlesCount != null && _huntGetCosmosParticlesCount() <= 0 &&
                _huntBlackHoleProjFlag != 0UL &&
                !EntityCensusSystem.HasProjFlag(_huntBlackHoleProjFlag))
            {
                origDraw(main);
                return;
            }

            orig(self, origDraw, main);
        }

        private static void OnShakerDrawTarget(
            Action<object, On_Main.orig_DoDraw_DrawNPCsOverTiles, Main> orig,
            object self,
            On_Main.orig_DoDraw_DrawNPCsOverTiles origDraw,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                _huntGetShakerParticlesCount != null && _huntGetShakerParticlesCount() <= 0)
            {
                origDraw(main);
                return;
            }

            orig(self, origDraw, main);
        }

        // =====================================================================
        // 3b. CalamityHunt DarkSludge.DrawShapes + DrawSludge lossless idle skip
        // =====================================================================
        private int SetupHuntDarkSludgeSkip(Mod huntMod, Assembly huntAsm)
        {
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type darkSludgeType = huntAsm.GetType("CalamityHunt.Content.Projectiles.Weapons.Ranged.DarkSludge");
            Type chunkType = huntAsm.GetType("CalamityHunt.Content.Particles.DarkSludgeChunk");
            Type mainModType = huntAsm.GetType("CalamityHunt.CalamityHunt");
            Type dprType = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.DefaultParticleRenderer");
            Type goozIface = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.IGoozParticle");

            if (darkSludgeType == null || chunkType == null || mainModType == null || dprType == null || goozIface == null)
                return 0;

            using var group = new AtomicPatchGroup();
            try
            {
                if (!huntMod.TryFind<ModProjectile>("DarkSludge", out ModProjectile darkSludgeProj))
                {
                    group.Rollback("CalamityHunt.DarkSludgeIdle", "CalamityHunt", "DarkSludge ModProjectile not found", Mod);
                    return 0;
                }

                ulong projFlag = EntityCensusSystem.RegisterProjType(darkSludgeProj.Type);
                if (projFlag == 0UL)
                {
                    group.Rollback("CalamityHunt.DarkSludgeIdle", "CalamityHunt", "EntityCensusSystem proj bit exhausted", Mod);
                    return 0;
                }

                PropertyInfo particlesProp = mainModType.GetProperty("Particles", sFlags);
                FieldInfo deferredField = dprType.GetField("deferredParticles", iFlags);
                FieldInfo immediateField = dprType.GetField("immediateParticles", iFlags);
                MethodInfo drawShapes = darkSludgeType.GetMethod(
                    "DrawShapes",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_CheckMonoliths) },
                    null);
                MethodInfo drawSludge = darkSludgeType.GetMethod(
                    "DrawSludge",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_DoDraw_Tiles_Solid), typeof(Main) },
                    null);

                if (particlesProp == null || !particlesProp.CanRead ||
                    deferredField == null || immediateField == null ||
                    drawShapes == null || drawShapes.ReturnType != typeof(void) ||
                    drawSludge == null || drawSludge.ReturnType != typeof(void))
                {
                    group.Rollback("CalamityHunt.DarkSludgeIdle", "CalamityHunt", "DarkSludge or ParticleRenderer signature changed", Mod);
                    return 0;
                }

                Type bridgeType = typeof(HuntDarkSludgeChunkBridge<,,>).MakeGenericType(dprType, goozIface, chunkType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo hasChunkMethod = bridgeType.GetMethod("HasAnyChunk", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || hasChunkMethod == null ||
                    !(bool)initMethod.Invoke(null, new object[] { particlesProp, deferredField, immediateField }))
                {
                    group.Rollback("CalamityHunt.DarkSludgeIdle", "CalamityHunt", "DarkSludgeChunk bridge init failed", Mod);
                    return 0;
                }

                _huntDarkSludgeProjFlag = projFlag;
                _huntHasDarkSludgeChunk = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), hasChunkMethod);
                if (clearMethod != null)
                    _clearHuntDarkSludgeBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);
                _huntDarkSludgeActiveThisFrame = false;
                _huntDarkSludgeFaulted = false;

                group.Add(new Hook(
                    drawShapes,
                    (Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>)OnHuntDarkSludgeDrawShapes));
                group.Add(new Hook(
                    drawSludge,
                    (Action<Action<object, On_Main.orig_DoDraw_Tiles_Solid, Main>, object, On_Main.orig_DoDraw_Tiles_Solid, Main>)OnHuntDarkSludgeDrawSludge));

                return group.Commit("CalamityHunt.DarkSludgeIdle", "CalamityHunt", _ownedHooks, "DrawShapes+DrawSludge");
            }
            catch (Exception ex)
            {
                try { _clearHuntDarkSludgeBridge?.Invoke(); } catch { }
                _clearHuntDarkSludgeBridge = null;
                _huntHasDarkSludgeChunk = null;
                _huntDarkSludgeProjFlag = 0UL;
                _huntDarkSludgeActiveThisFrame = false;
                _huntDarkSludgeFaulted = false;
                group.Rollback("CalamityHunt.DarkSludgeIdle", "CalamityHunt", ex.Message, Mod);
                return 0;
            }
        }

        private static void OnHuntDarkSludgeDrawShapes(
            Action<object, On_Main.orig_CheckMonoliths> orig,
            object self,
            On_Main.orig_CheckMonoliths origCheckMonoliths)
        {
            bool skip = false;
            if (!_huntDarkSludgeFaulted &&
                OptimizerCache.ConfigLoaded &&
                OptimizerCache.SkipEmptyCalamityRenderTargets &&
                !Main.gameMenu)
            {
                try
                {
                    bool hasActive =
                        (_huntDarkSludgeProjFlag != 0UL && EntityCensusSystem.HasProjFlag(_huntDarkSludgeProjFlag)) ||
                        (_huntHasDarkSludgeChunk != null && _huntHasDarkSludgeChunk());
                    _huntDarkSludgeActiveThisFrame = hasActive;
                    skip = !hasActive;
                }
                catch (Exception ex)
                {
                    _huntDarkSludgeFaulted = true;
                    _huntDarkSludgeActiveThisFrame = true;
                    PatchHealthRegistry.RecordRuntimeTrip("CalamityHunt.DarkSludgeIdle", "CalamityHunt", ex.Message,
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }
            }
            else
            {
                _huntDarkSludgeActiveThisFrame = true;
            }

            if (skip)
            {
                origCheckMonoliths();
                return;
            }

            orig(self, origCheckMonoliths);
        }

        private static void OnHuntDarkSludgeDrawSludge(
            Action<object, On_Main.orig_DoDraw_Tiles_Solid, Main> orig,
            object self,
            On_Main.orig_DoDraw_Tiles_Solid origDoDrawTiles,
            Main main)
        {
            if (!_huntDarkSludgeFaulted &&
                OptimizerCache.ConfigLoaded &&
                OptimizerCache.SkipEmptyCalamityRenderTargets &&
                !Main.gameMenu &&
                !_huntDarkSludgeActiveThisFrame)
            {
                origDoDrawTiles(main);
                return;
            }

            orig(self, origDoDrawTiles, main);
        }

        // =====================================================================
        // 4. Goozma 2000x2000 + 1024x1024 PreserveContents RT 2x cadence
        // =====================================================================
        private int SetupHuntGoozmaRtCadence(Assembly huntAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type rtType = huntAsm.GetType("CalamityHunt.Common.Utilities.RenderTargetDrawContent");
                Type goozmaType = huntAsm.GetType("CalamityHunt.Content.NPCs.Bosses.GoozmaBoss.Goozma");
                if (rtType == null || goozmaType == null)
                    return 0;

                FieldInfo goozmaContentField = goozmaType.GetField("goozmaContent", sFlags);
                FieldInfo cordContentField = goozmaType.GetField("cordContent", sFlags);
                FieldInfo readyField = rtType.GetField("_ready", iFlags);
                FieldInfo reqAnyField = rtType.GetField("_requestedAny", iFlags);
                MethodInfo prepMethod = rtType.GetMethod(
                    "PrepareRenderTarget",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(GraphicsDevice), typeof(SpriteBatch) },
                    null);

                if (goozmaContentField == null || readyField == null || reqAnyField == null || prepMethod == null)
                    return 0;

                _huntGetGoozmaContent = Expression.Lambda<Func<object>>(
                    Expression.Convert(Expression.Field(null, goozmaContentField), typeof(object)))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                if (cordContentField != null)
                {
                    _huntGetCordContent = Expression.Lambda<Func<object>>(
                        Expression.Convert(Expression.Field(null, cordContentField), typeof(object)))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                ParameterExpression s = Expression.Parameter(typeof(object), "s");
                ParameterExpression b = Expression.Parameter(typeof(bool), "b");
                _huntRtGetReady = Expression.Lambda<Func<object, bool>>(
                    Expression.Field(Expression.Convert(s, rtType), readyField), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _huntRtGetRequestedAny = Expression.Lambda<Func<object, bool>>(
                    Expression.Field(Expression.Convert(s, rtType), reqAnyField), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _huntRtSetRequestedAny = Expression.Lambda<Action<object, bool>>(
                    Expression.Assign(Expression.Field(Expression.Convert(s, rtType), reqAnyField), b), s, b)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(
                    prepMethod,
                    (Action<Action<object, GraphicsDevice, SpriteBatch>, object, GraphicsDevice, SpriteBatch>)OnHuntPrepareRenderTarget);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CatalystAndHuntOpt Goozma RT cadence skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnHuntPrepareRenderTarget(
            Action<object, GraphicsDevice, SpriteBatch> orig,
            object self,
            GraphicsDevice device,
            SpriteBatch spriteBatch)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && self != null &&
                OptimizerCache.BossRenderTargetCadence != BossRtCadenceMode.Off &&
                !OptimizerCache.PreserveVanillaVisuals &&
                _huntRtGetReady != null && _huntRtGetRequestedAny != null && _huntRtSetRequestedAny != null)
            {
                bool isGoozmaRt = ReferenceEquals(self, _huntGetGoozmaContent?.Invoke()) ||
                                  ReferenceEquals(self, _huntGetCordContent?.Invoke());

                if (isGoozmaRt && _huntRtGetReady(self) && _huntRtGetRequestedAny(self))
                {
                    _huntRtWarmupCount++;
                    if (_huntRtWarmupCount > 4u)
                    {
                        uint divisor = (uint)Math.Max(2, OptimizerCache.GetEffectiveBossRtCadence());
                        if ((Main.GameUpdateCount % divisor) != 0u)
                        {
                            // RenderTargetUsage.PreserveContents keeps previous frame intact; just clear _requestedAny
                            _huntRtSetRequestedAny(self, false);
                            return;
                        }
                    }
                }
            }

            orig(self, device, spriteBatch);
        }

        // =====================================================================
        // 5. CalamityHunt SlimeMonsoonSky zero-opacity filter + CursorSystem / GoozmaSystem alloc skips
        // =====================================================================
        private int SetupHuntMiscSkips(Assembly huntAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            // CursorSystem.PostUpdateEverything: skip per-tick `ropes = new Rope[1]` alloc when !tendrilCursor
            try
            {
                Type cursorSysType = huntAsm.GetType("CalamityHunt.Common.Systems.CursorSystem");
                Type vanishPlayerType = huntAsm.GetType("CalamityHunt.Common.Players.VanityPlayer");
                if (cursorSysType != null && vanishPlayerType != null)
                {
                    FieldInfo ropesField = cursorSysType.GetField("ropes", sFlags);
                    FieldInfo tendrilField = vanishPlayerType.GetField("tendrilCursor", iFlags);
                    MethodInfo postUpdate = cursorSysType.GetMethod("PostUpdateEverything", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    MethodInfo getModPlayerGeneric = typeof(Player).GetMethod(
                        "GetModPlayer", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);

                    if (ropesField != null && ropesField.FieldType.IsArray &&
                        tendrilField != null && tendrilField.FieldType == typeof(bool) &&
                        postUpdate != null && getModPlayerGeneric != null)
                    {
                        _huntGetCursorRopes = Expression.Lambda<Func<Array>>(
                            Expression.Convert(Expression.Field(null, ropesField), typeof(Array)))
                            .Compile(OptimizerCache.PreferInterpretedExpressions);

                        MethodInfo getVp = getModPlayerGeneric.MakeGenericMethod(vanishPlayerType);
                        ParameterExpression p = Expression.Parameter(typeof(Player), "p");
                        ParameterExpression vpVar = Expression.Variable(vanishPlayerType, "vp");
                        _huntGetTendrilCursor = Expression.Lambda<Func<Player, bool>>(
                            Expression.Block(
                                new[] { vpVar },
                                Expression.Assign(vpVar, Expression.Call(p, getVp)),
                                Expression.Condition(
                                    Expression.ReferenceEqual(vpVar, Expression.Constant(null, vanishPlayerType)),
                                    Expression.Constant(false),
                                    Expression.Field(vpVar, tendrilField))),
                            p).Compile(OptimizerCache.PreferInterpretedExpressions);

                        MonoModHooks.Add(postUpdate, (Action<Action<object>, object>)OnCursorPostUpdate);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CatalystAndHuntOpt CursorSystem skipped: {ex.Message}");
            }

            // GoozmaSystem.PostUpdateNPCs: skip per-tick Main.projectile.Any + Main.npc.Any when both filters inactive & !zenithWorld
            try
            {
                Type goozmaSysType = huntAsm.GetType("CalamityHunt.Common.Systems.GoozmaSystem");
                MethodInfo postUpdateNpcs = goozmaSysType?.GetMethod("PostUpdateNPCs", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (postUpdateNpcs != null)
                {
                    MonoModHooks.Add(postUpdateNpcs, (Action<Action<object>, object>)OnGoozmaSystemPostUpdateNpcs);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CatalystAndHuntOpt GoozmaSystem skipped: {ex.Message}");
            }

            return hooked;
        }

        private static void OnCursorPostUpdate(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                _huntGetTendrilCursor != null && _huntGetCursorRopes != null)
            {
                Player p = Main.LocalPlayer;
                if (p != null && p.active && !_huntGetTendrilCursor(p))
                {
                    Array ropes = _huntGetCursorRopes();
                    if (ropes != null && ropes.Length == 1)
                    {
                        object first = ropes is object[] objRopes ? objRopes[0] : ropes.GetValue(0);
                        if (first == null)
                            return;
                    }
                }
            }

            orig(self);
        }

        private static void OnGoozmaSystemPostUpdateNpcs(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && !Main.zenithWorld)
            {
                if (!_huntBlackHoleFilterLookedUp)
                {
                    _huntBlackHoleFilterLookedUp = true;
                    try { _huntBlackHoleFilter = Filters.Scene["HuntOfTheOldGods:StellarBlackHole"]; } catch { }
                }
                if (!_huntPluripotentFilterLookedUp)
                {
                    _huntPluripotentFilterLookedUp = true;
                    try { _huntPluripotentFilter = Filters.Scene["HuntOfTheOldGods:PluripotentSpawn"]; } catch { }
                }
                // Fail-open if either filter key is missing so we never silently skip GoozmaSystem updates
                if (_huntBlackHoleFilter != null && !_huntBlackHoleFilter.Active &&
                    _huntPluripotentFilter != null && !_huntPluripotentFilter.Active)
                {
                    return;
                }
            }

            orig(self);
        }

        // =====================================================================
        // 6. Save-guarded CalamityHunt Config sync (fixed camelCase names!)
        // =====================================================================
        private bool BindHuntClientConfig(Assembly huntAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase;

                Type cfgType = huntAsm.GetType("CalamityHunt.Common.Systems.Config");
                if (cfgType == null)
                    return false;

                _huntCfgType = cfgType;
                _huntMonsoonLightningProp = cfgType.GetProperty("monsoonLightning", iFlags);
                _huntStressShakeProp = cfgType.GetProperty("stressShake", iFlags);
                _huntPhotosensitiveProp = cfgType.GetProperty("photosensitiveToggle", iFlags);
                _huntMonsoonDistortionProp = cfgType.GetProperty("monsoonDistortion", iFlags);

                if (_huntMonsoonLightningProp == null && _huntStressShakeProp == null &&
                    _huntPhotosensitiveProp == null && _huntMonsoonDistortionProp == null)
                {
                    _huntCfgType = null;
                    return false;
                }

                OptimizerCache.RegisterExternalConfigGuard(RestoreHuntConfig, OnExternalConfigSaved);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CatalystAndHuntOpt CalamityHunt Config bind skipped: {ex.Message}");
                return false;
            }
        }

        private static bool EnsureHuntConfigInstance()
        {
            if (_huntCfgInstance != null)
                return true;
            if (_huntCfgType == null)
                return false;

            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                object inst = _huntCfgType.GetProperty("Instance", sFlags)?.GetValue(null)
                    ?? _huntCfgType.GetField("Instance", sFlags)?.GetValue(null);
                if (inst == null)
                {
                    MethodInfo getInst = typeof(ModContent).GetMethod(
                        "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                    inst = getInst?.MakeGenericMethod(_huntCfgType).Invoke(null, null);
                }

                if (inst == null || (inst is ModConfig mc && mc.Mode != ConfigScope.ClientSide))
                {
                    _huntCfgType = null;
                    return false;
                }

                _huntCfgInstance = inst;
                SnapshotHuntOriginalsFrom(inst);
                return true;
            }
            catch
            {
                _huntCfgType = null;
                return false;
            }
        }

        private static void SnapshotHuntOriginalsFrom(object source)
        {
            if (source == null)
                return;

            try
            {
                if (_huntMonsoonLightningProp != null && _huntMonsoonLightningProp.CanRead)
                    _origHuntLightning = (bool)_huntMonsoonLightningProp.GetValue(source);
                if (_huntStressShakeProp != null && _huntStressShakeProp.CanRead)
                    _origHuntShake = (float)_huntStressShakeProp.GetValue(source);
                if (_huntPhotosensitiveProp != null && _huntPhotosensitiveProp.CanRead)
                    _origHuntPhoto = (bool)_huntPhotosensitiveProp.GetValue(source);
                if (_huntMonsoonDistortionProp != null && _huntMonsoonDistortionProp.CanRead)
                    _origHuntDistortion = (float)_huntMonsoonDistortionProp.GetValue(source);
                _hasOrigHuntCfg = true;
            }
            catch { }
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !_active || !OptimizerCache.ConfigLoaded || Main.gameMenu)
                return;

            // Lossless: deactivate CalamityHunt's zero-opacity "HuntOfTheOldGods:SlimeMonsoon" screen filter
            if (_huntLoaded && (Main.GameUpdateCount & 7u) == 0u)
            {
                if (!_huntMonsoonFilterLookedUp)
                {
                    _huntMonsoonFilterLookedUp = true;
                    try { _huntMonsoonFilter = Filters.Scene["HuntOfTheOldGods:SlimeMonsoon"]; } catch { }
                }
                if (_huntMonsoonFilter != null && _huntMonsoonFilter.IsActive())
                    _huntMonsoonFilter.Deactivate();
            }

            if (OptimizerCache.ExternalConfigUiOpen || _huntCfgType == null)
                return;

            uint rev = OptimizerCache.ConfigRevision;
            int tier = OptimizerCache.EffectiveProfileQualityTier;
            bool boss = OptimizerCache.IsBossStormRuntimeActive;
            bool stress = OptimizerCache.AdaptiveStressHeavy;

            if (rev == _lastHuntCfgRev && tier == _lastHuntCfgTier && boss == _lastHuntCfgBoss && stress == _lastHuntCfgStress && _huntCfgInstance != null)
                return;

            if (!EnsureHuntConfigInstance())
                return;

            _lastHuntCfgRev = rev;
            _lastHuntCfgTier = tier;
            _lastHuntCfgBoss = boss;
            _lastHuntCfgStress = stress;

            SyncHuntConfig(tier, boss, stress);
        }

        private static void SyncHuntConfig(int tier, bool boss, bool stress)
        {
            if (_huntCfgInstance == null || !_hasOrigHuntCfg)
                return;

            try
            {
                bool preserveVanilla = OptimizerCache.PreserveVanillaVisuals;

                if (_huntMonsoonLightningProp != null && _huntMonsoonLightningProp.CanWrite)
                {
                    bool killLightning = OptimizerCache.DisableCosmeticScreenFilters && !preserveVanilla && (tier <= 1 || stress);
                    bool target = killLightning ? false : _origHuntLightning;
                    if ((bool)_huntMonsoonLightningProp.GetValue(_huntCfgInstance) != target)
                    {
                        _huntMonsoonLightningProp.SetValue(_huntCfgInstance, target);
                        if (target != _origHuntLightning) _huntCfgApplied = true;
                    }
                }

                if (_huntStressShakeProp != null && _huntStressShakeProp.CanWrite)
                {
                    bool killShake = OptimizerCache.DisableCalamityScreenshake && !preserveVanilla;
                    float target = killShake ? 0f : _origHuntShake;
                    if (Math.Abs((float)_huntStressShakeProp.GetValue(_huntCfgInstance) - target) > 0.001f)
                    {
                        _huntStressShakeProp.SetValue(_huntCfgInstance, target);
                        if (killShake) _huntCfgApplied = true;
                    }
                }

                if (_huntPhotosensitiveProp != null && _huntPhotosensitiveProp.CanWrite)
                {
                    bool killFlash = OptimizerCache.DisableCosmeticScreenFilters && !preserveVanilla && (tier == 0 || stress || (boss && tier <= 1));
                    bool target = killFlash ? false : _origHuntPhoto;
                    if ((bool)_huntPhotosensitiveProp.GetValue(_huntCfgInstance) != target)
                    {
                        _huntPhotosensitiveProp.SetValue(_huntCfgInstance, target);
                        if (target != _origHuntPhoto) _huntCfgApplied = true;
                    }
                }

                if (_huntMonsoonDistortionProp != null && _huntMonsoonDistortionProp.CanWrite)
                {
                    bool killDistortion = OptimizerCache.DisableCosmeticScreenFilters && !preserveVanilla && (tier <= 2 || boss || stress);
                    float target = killDistortion ? 0f : _origHuntDistortion;
                    if (Math.Abs((float)_huntMonsoonDistortionProp.GetValue(_huntCfgInstance) - target) > 0.001f)
                    {
                        _huntMonsoonDistortionProp.SetValue(_huntCfgInstance, target);
                        if (killDistortion) _huntCfgApplied = true;
                    }
                }
            }
            catch { }
        }

        private static void RestoreHuntConfig()
        {
            if (!_huntCfgApplied || _huntCfgInstance == null || !_hasOrigHuntCfg)
                return;

            try
            {
                if (_huntMonsoonLightningProp != null && _huntMonsoonLightningProp.CanWrite)
                    _huntMonsoonLightningProp.SetValue(_huntCfgInstance, _origHuntLightning);
                if (_huntStressShakeProp != null && _huntStressShakeProp.CanWrite)
                    _huntStressShakeProp.SetValue(_huntCfgInstance, _origHuntShake);
                if (_huntPhotosensitiveProp != null && _huntPhotosensitiveProp.CanWrite)
                    _huntPhotosensitiveProp.SetValue(_huntCfgInstance, _origHuntPhoto);
                if (_huntMonsoonDistortionProp != null && _huntMonsoonDistortionProp.CanWrite)
                    _huntMonsoonDistortionProp.SetValue(_huntCfgInstance, _origHuntDistortion);
            }
            catch { }

            _huntCfgApplied = false;
            _lastHuntCfgRev = uint.MaxValue;
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null || _huntCfgType == null || saved.GetType() != _huntCfgType)
                return;

            // Never overwrite _huntCfgInstance with tML's temporary pendingConfig clone; read updated baselines from saved.
            _huntCfgApplied = false;
            _lastHuntCfgRev = uint.MaxValue;
            SnapshotHuntOriginalsFrom(saved);
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreHuntConfig();
            _resetHuntParticleScratch?.Invoke();
            _catPlayerScanTick = uint.MaxValue;
            _catAnyPlayerFoam = false;
            _catNebulaActiveThisFrame = false;
            _huntDarkSludgeActiveThisFrame = false;
            _huntRtWarmupCount = 0;
        }

        public override void Unload()
        {
            for (int i = _ownedHooks.Count - 1; i >= 0; i--)
            {
                try { _ownedHooks[i]?.Dispose(); } catch { }
            }
            _ownedHooks.Clear();

            RestoreHuntConfig();
            _clearHuntParticleBridge?.Invoke();
            _clearHuntParticleBridge = null;
            _resetHuntParticleScratch = null;
            try { _clearHuntDarkSludgeBridge?.Invoke(); } catch { }
            _clearHuntDarkSludgeBridge = null;

            _active = false;
            _huntLoaded = false;
            _catGetNebulaLayer = null;
            _catGetNebParticlesCount = null;
            _catGetNebMaskedSpritesCount = null;
            _catGetPlayerFoamCount = null;
            _catFoamProjFlag = 0UL;
            _catPlayerScanTick = uint.MaxValue;
            _catAnyPlayerFoam = false;
            _catNebulaActiveThisFrame = false;

            _huntGetCosmosParticlesCount = null;
            _huntGetShakerParticlesCount = null;
            _huntBlackHoleProjFlag = 0UL;
            _huntDarkSludgeProjFlag = 0UL;
            _huntHasDarkSludgeChunk = null;
            _huntDarkSludgeActiveThisFrame = false;
            _huntDarkSludgeFaulted = false;
            _huntMonsoonFilter = null;
            _huntMonsoonFilterLookedUp = false;
            _huntBlackHoleFilter = null;
            _huntBlackHoleFilterLookedUp = false;
            _huntPluripotentFilter = null;
            _huntPluripotentFilterLookedUp = false;

            _huntGetGoozmaContent = null;
            _huntGetCordContent = null;
            _huntRtGetReady = null;
            _huntRtGetRequestedAny = null;
            _huntRtSetRequestedAny = null;
            _huntRtWarmupCount = 0;

            _huntGetCursorRopes = null;
            _huntGetTendrilCursor = null;

            _huntCfgType = null;
            _huntCfgInstance = null;
            _huntMonsoonLightningProp = null;
            _huntStressShakeProp = null;
            _huntPhotosensitiveProp = null;
            _huntMonsoonDistortionProp = null;
            _hasOrigHuntCfg = false;
            _huntCfgApplied = false;
            _lastHuntCfgRev = uint.MaxValue;
            _lastHuntCfgTier = -1;
            _lastHuntCfgBoss = false;
            _lastHuntCfgStress = false;
        }

        // =====================================================================
        // Expression Helpers
        // =====================================================================
        private static Func<object, int> CompileInstancePropCollectionCountGetter(Type ownerType, PropertyInfo prop)
        {
            PropertyInfo countProp = prop.PropertyType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;

            ParameterExpression s = Expression.Parameter(typeof(object), "s");
            ParameterExpression local = Expression.Variable(prop.PropertyType, "col");
            Expression body = Expression.Block(
                new[] { local },
                Expression.Assign(local, Expression.Property(Expression.Convert(s, ownerType), prop)),
                Expression.Condition(
                    Expression.ReferenceEqual(local, Expression.Constant(null, prop.PropertyType)),
                    Expression.Constant(0),
                    Expression.Property(local, countProp)));

            return Expression.Lambda<Func<object, int>>(body, s).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static Func<int> CompileNestedStaticSetCount(FieldInfo staticPsField, Type psType, FieldInfo innerSetField)
        {
            PropertyInfo countProp = innerSetField.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;

            ParameterExpression psVar = Expression.Variable(psType, "ps");
            ParameterExpression setVar = Expression.Variable(innerSetField.FieldType, "set");
            Expression body = Expression.Block(
                new[] { psVar, setVar },
                Expression.Assign(psVar, Expression.Field(null, staticPsField)),
                Expression.Condition(
                    Expression.ReferenceEqual(psVar, Expression.Constant(null, psType)),
                    Expression.Constant(0),
                    Expression.Block(
                        Expression.Assign(setVar, Expression.Field(psVar, innerSetField)),
                        Expression.Condition(
                            Expression.ReferenceEqual(setVar, Expression.Constant(null, innerSetField.FieldType)),
                            Expression.Constant(0),
                            Expression.Property(setVar, countProp)))));

            return Expression.Lambda<Func<int>>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static Func<int> CompileV2MetaballRendererCount(
            PropertyInfo staticRendererProp,
            Type defaultRendererType,
            FieldInfo deferredField,
            FieldInfo immediateField)
        {
            PropertyInfo defCount = deferredField.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            PropertyInfo immCount = immediateField.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            if (defCount == null || defCount.PropertyType != typeof(int) ||
                immCount == null || immCount.PropertyType != typeof(int))
            {
                return null;
            }

            // (DefaultParticleRenderer)(staticRendererProp.GetValue(null) as DefaultParticleRenderer)
            ParameterExpression rawVar = Expression.Variable(staticRendererProp.PropertyType, "raw");
            ParameterExpression dprVar = Expression.Variable(defaultRendererType, "dpr");
            ParameterExpression defVar = Expression.Variable(deferredField.FieldType, "def");
            ParameterExpression immVar = Expression.Variable(immediateField.FieldType, "imm");

            Expression defExpr = Expression.Block(
                new[] { defVar },
                Expression.Assign(defVar, Expression.Field(dprVar, deferredField)),
                Expression.Condition(
                    Expression.ReferenceEqual(defVar, Expression.Constant(null, deferredField.FieldType)),
                    Expression.Constant(0),
                    Expression.Property(defVar, defCount)));

            Expression immExpr = Expression.Block(
                new[] { immVar },
                Expression.Assign(immVar, Expression.Field(dprVar, immediateField)),
                Expression.Condition(
                    Expression.ReferenceEqual(immVar, Expression.Constant(null, immediateField.FieldType)),
                    Expression.Constant(0),
                    Expression.Property(immVar, immCount)));

            Expression body = Expression.Block(
                new[] { rawVar, dprVar },
                Expression.Assign(rawVar, Expression.Property(null, staticRendererProp)),
                Expression.Condition(
                    Expression.ReferenceEqual(rawVar, Expression.Constant(null, staticRendererProp.PropertyType)),
                    Expression.Constant(0),
                    Expression.Block(
                        Expression.Assign(dprVar, Expression.TypeAs(rawVar, defaultRendererType)),
                        Expression.Condition(
                            Expression.ReferenceEqual(dprVar, Expression.Constant(null, defaultRendererType)),
                            // Fail-open (1) if a custom non-DefaultParticleRenderer is swapped in
                            Expression.Constant(1),
                            Expression.Add(defExpr, immExpr)))));

            return Expression.Lambda<Func<int>>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        // =====================================================================
        // Generic Bridge for CalamityHunt.Common.Systems.Particles.ParticleSystem
        // =====================================================================
        private static class HuntParticleBridge<TSystem, TParticle>
            where TSystem : class
            where TParticle : class
        {
            private static Func<TSystem, HashSet<TParticle>> _getSet;
            private static Func<TParticle, Vector2> _getPos;
            private static Action<TParticle, Vector2> _setPos;
            private static Func<TParticle, Vector2> _getVel;
            private static Func<TParticle, float> _getScale;
            private static Func<TParticle, bool> _getShouldRemove;
            private static Action<TParticle> _callUpdate;
            private static Action<TParticle, SpriteBatch> _callDraw;
            private static Func<object> _getCosmosPs;
            private static Func<object> _getShakerPs;
            private static readonly List<TParticle> _updateScratch = new(128);
            private static readonly List<TParticle> _drawScratch = new(128);
            private static bool _inUpdateScratch;
            private static bool _inDrawScratch;
            private static bool _canFastUpdate;
            private static bool _canFastDraw;

            public static bool Initialize(FieldInfo setField, Assembly huntAsm)
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                if (setField.FieldType != typeof(HashSet<TParticle>))
                    return false;

                ParameterExpression s = Expression.Parameter(typeof(TSystem), "s");
                _getSet = Expression.Lambda<Func<TSystem, HashSet<TParticle>>>(Expression.Field(s, setField), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                Type pt = typeof(TParticle);
                ParameterExpression p = Expression.Parameter(pt, "p");

                FieldInfo posField = pt.GetField("position", iFlags);
                FieldInfo velField = pt.GetField("velocity", iFlags);
                FieldInfo scaleField = pt.GetField("scale", iFlags);
                PropertyInfo removeProp = pt.GetProperty("ShouldRemove", iFlags);
                MethodInfo updMethod = pt.GetMethod("Update", iFlags, null, Type.EmptyTypes, null);
                MethodInfo drawMethod = pt.GetMethod("Draw", iFlags, null, new[] { typeof(SpriteBatch) }, null);

                if (posField != null && posField.FieldType == typeof(Vector2))
                {
                    _getPos = Expression.Lambda<Func<TParticle, Vector2>>(Expression.Field(p, posField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    ParameterExpression v = Expression.Parameter(typeof(Vector2), "v");
                    _setPos = Expression.Lambda<Action<TParticle, Vector2>>(Expression.Assign(Expression.Field(p, posField), v), p, v)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (velField != null && velField.FieldType == typeof(Vector2))
                {
                    _getVel = Expression.Lambda<Func<TParticle, Vector2>>(Expression.Field(p, velField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (scaleField != null && scaleField.FieldType == typeof(float))
                {
                    _getScale = Expression.Lambda<Func<TParticle, float>>(Expression.Field(p, scaleField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (removeProp != null && removeProp.CanRead && removeProp.PropertyType == typeof(bool))
                {
                    _getShouldRemove = Expression.Lambda<Func<TParticle, bool>>(Expression.Property(p, removeProp), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (updMethod != null && updMethod.ReturnType == typeof(void))
                {
                    _callUpdate = Expression.Lambda<Action<TParticle>>(Expression.Call(p, updMethod), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (drawMethod != null && drawMethod.ReturnType == typeof(void))
                {
                    ParameterExpression sb = Expression.Parameter(typeof(SpriteBatch), "sb");
                    _callDraw = Expression.Lambda<Action<TParticle, SpriteBatch>>(Expression.Call(p, drawMethod, sb), p, sb)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                _canFastUpdate = _getPos != null && _setPos != null && _getVel != null && _getShouldRemove != null && _callUpdate != null;
                _canFastDraw = _getPos != null && _getScale != null && _callDraw != null;

                FieldInfo cosmosPsField = huntAsm.GetType("CalamityHunt.Common.Graphics.RenderTargets.CosmosMetaball")?.GetField("particles", sFlags);
                if (cosmosPsField != null)
                {
                    _getCosmosPs = Expression.Lambda<Func<object>>(
                        Expression.Convert(Expression.Field(null, cosmosPsField), typeof(object)))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                FieldInfo shakerPsField = huntAsm.GetType("CalamityHunt.Common.Graphics.RenderTargets.ShakerSludgeMetaball")?.GetField("particles", sFlags);
                if (shakerPsField != null)
                {
                    _getShakerPs = Expression.Lambda<Func<object>>(
                        Expression.Convert(Expression.Field(null, shakerPsField), typeof(object)))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                return true;
            }

            public static void ResetScratch()
            {
                _updateScratch.Clear();
                _drawScratch.Clear();
                _inUpdateScratch = false;
                _inDrawScratch = false;
            }

            public static void Clear()
            {
                _getSet = null;
                _getPos = null;
                _setPos = null;
                _getVel = null;
                _getScale = null;
                _getShouldRemove = null;
                _callUpdate = null;
                _callDraw = null;
                _getCosmosPs = null;
                _getShakerPs = null;
                _updateScratch.Clear();
                _drawScratch.Clear();
                _inUpdateScratch = false;
                _inDrawScratch = false;
                _canFastUpdate = false;
                _canFastDraw = false;
            }

            public static void OnUpdate(Action<TSystem> orig, TSystem self)
            {
                if (OptimizerCache.ConfigLoaded && _getSet != null && self != null)
                {
                    HashSet<TParticle> set = _getSet(self);
                    if (set == null || set.Count == 0)
                        return;

                    if (Main.dedServ)
                    {
                        set.Clear();
                        return;
                    }

                    if (_canFastUpdate && !_inUpdateScratch)
                    {
                        _inUpdateScratch = true;
                        try
                        {
                            // Zero-allocation snapshot replacing upstream particles.ToHashSet()
                            _updateScratch.Clear();
                            foreach (TParticle item in set)
                                _updateScratch.Add(item);

                            int n = _updateScratch.Count;
                            for (int i = 0; i < n; i++)
                            {
                                TParticle particle = _updateScratch[i];
                                if (particle != null)
                                {
                                    _callUpdate(particle);
                                    _setPos(particle, _getPos(particle) + _getVel(particle));
                                    if (_getShouldRemove(particle))
                                        set.Remove(particle);
                                }
                            }
                        }
                        finally
                        {
                            _updateScratch.Clear();
                            _inUpdateScratch = false;
                        }
                        return;
                    }
                }

                orig(self);
            }

            public static void OnDraw(Action<TSystem, SpriteBatch, bool> orig, TSystem self, SpriteBatch sb, bool begin)
            {
                if (OptimizerCache.ConfigLoaded && _getSet != null && self != null)
                {
                    HashSet<TParticle> set = _getSet(self);
                    if (set == null || set.Count == 0)
                        return;

                    if (Main.dedServ)
                        return;

                    if (_canFastDraw && !_inDrawScratch)
                    {
                        bool endedCallerBatch = false;
                        bool began = false;
                        _inDrawScratch = true;
                        try
                        {
                            if (!begin)
                            {
                                sb.End();
                                endedCallerBatch = true;
                            }

                            sb.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend, Main.DefaultSamplerState, DepthStencilState.None, Main.Rasterizer, null, Main.Transform);
                            began = true;

                            float screenMinX = Main.screenPosition.X;
                            float screenMinY = Main.screenPosition.Y;
                            float screenMaxX = screenMinX + Main.ScreenSize.X;
                            float screenMaxY = screenMinY + Main.ScreenSize.Y;

                            // Zero-allocation snapshot replacing upstream particles.ToHashSet()
                            _drawScratch.Clear();
                            foreach (TParticle item in set)
                                _drawScratch.Add(item);

                            int n = _drawScratch.Count;
                            for (int i = 0; i < n; i++)
                            {
                                TParticle particle = _drawScratch[i];
                                if (particle != null)
                                {
                                    float halfSize = 200f * Math.Abs(_getScale(particle));
                                    Vector2 pos = _getPos(particle);
                                    if (pos.X + halfSize >= screenMinX && pos.X - halfSize <= screenMaxX &&
                                        pos.Y + halfSize >= screenMinY && pos.Y - halfSize <= screenMaxY)
                                    {
                                        _callDraw(particle, sb);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            _drawScratch.Clear();
                            _inDrawScratch = false;
                            if (began)
                                sb.End();
                            if (endedCallerBatch)
                                sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState, DepthStencilState.None, Main.Rasterizer, null, Main.Transform);
                        }

                        return;
                    }
                }

                orig(self, sb, begin);
            }

            public static void OnAdd(Action<TSystem, TParticle> orig, TSystem self, TParticle particle)
            {
                if (particle == null || Main.dedServ)
                {
                    orig(self, particle);
                    return;
                }

                if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getSet != null && self != null &&
                    !OptimizerCache.ShouldBypassParticlesForCalmPC && !OptimizerCache.IsMaximumParticles)
                {
                    bool isMetaball = ReferenceEquals(self, _getCosmosPs?.Invoke()) ||
                                      ReferenceEquals(self, _getShakerPs?.Invoke());

                    if (isMetaball ? OptimizerCache.OptimizeCalamityMetaballs : OptimizerCache.OptimizeCalamityParticles)
                    {
                        if (OptimizerCache.CullOffscreenCalamityParticles &&
                            OptimizerCache.DustMaxX > OptimizerCache.DustMinX &&
                            _getPos != null)
                        {
                            Vector2 pos = _getPos(particle);
                            float pad = isMetaball ? 180f : 120f;
                            if ((pos.X != 0f || pos.Y != 0f) &&
                                (pos.X < OptimizerCache.DustMinX - pad ||
                                 pos.X > OptimizerCache.DustMaxX + pad ||
                                 pos.Y < OptimizerCache.DustMinY - pad ||
                                 pos.Y > OptimizerCache.DustMaxY + pad))
                            {
                                return;
                            }
                        }

                        HashSet<TParticle> set = _getSet(self);
                        int cap = isMetaball
                            ? OptimizerCache.GetEffectiveCalamityMetaballCap()
                            : OptimizerCache.GetEffectiveCalamityParticleCap();
                        if (set != null && (cap <= 0 || set.Count >= cap))
                            return;
                    }
                }

                orig(self, particle);
            }
        }

        // =====================================================================
        // Generic Bridge for CalamityHunt v1.2.4+ DefaultParticleRenderer
        // =====================================================================
        private static class HuntV2ParticleBridge<TRenderer, TIGooz>
            where TRenderer : class
            where TIGooz : class, IPooledParticle
        {
            private static Func<TRenderer, List<TIGooz>> _getDeferred;
            private static Func<TRenderer, List<TIGooz>> _getImmediate;
            private static Func<object> _getCosmosRenderer;
            private static Func<object> _getShakerRenderer;

            public static bool Initialize(FieldInfo deferredField, FieldInfo immediateField, Assembly huntAsm)
            {
                if (deferredField.FieldType != typeof(List<TIGooz>) ||
                    immediateField.FieldType != typeof(List<TIGooz>))
                {
                    return false;
                }

                ParameterExpression r = Expression.Parameter(typeof(TRenderer), "r");
                _getDeferred = Expression.Lambda<Func<TRenderer, List<TIGooz>>>(
                    Expression.Field(r, deferredField), r)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getImmediate = Expression.Lambda<Func<TRenderer, List<TIGooz>>>(
                    Expression.Field(r, immediateField), r)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                PropertyInfo cosmosProp = huntAsm.GetType("CalamityHunt.Common.Graphics.RenderTargets.CosmosMetaball")?.GetProperty("Particles", sFlags);
                if (cosmosProp != null)
                {
                    _getCosmosRenderer = Expression.Lambda<Func<object>>(
                        Expression.Convert(Expression.Property(null, cosmosProp), typeof(object)))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                PropertyInfo shakerProp = huntAsm.GetType("CalamityHunt.Common.Graphics.RenderTargets.ShakerSludgeMetaball")?.GetProperty("Particles", sFlags);
                if (shakerProp != null)
                {
                    _getShakerRenderer = Expression.Lambda<Func<object>>(
                        Expression.Convert(Expression.Property(null, shakerProp), typeof(object)))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                return true;
            }

            public static void Clear()
            {
                _getDeferred = null;
                _getImmediate = null;
                _getCosmosRenderer = null;
                _getShakerRenderer = null;
            }

            private static int GetActiveCount(TRenderer self)
            {
                int count = 0;
                List<TIGooz> def = _getDeferred?.Invoke(self);
                if (def != null) count += def.Count;
                List<TIGooz> imm = _getImmediate?.Invoke(self);
                if (imm != null) count += imm.Count;
                return count;
            }

            public static void OnUpdate(Action<TRenderer> orig, TRenderer self)
            {
                if (OptimizerCache.ConfigLoaded && self != null && GetActiveCount(self) == 0)
                    return;

                orig(self);
            }

            public static void OnDraw(Action<TRenderer, SpriteBatch> orig, TRenderer self, SpriteBatch sb)
            {
                if (OptimizerCache.ConfigLoaded && self != null && GetActiveCount(self) == 0)
                    return;

                orig(self, sb);
            }

            public static void OnAdd(Action<TRenderer, TIGooz> orig, TRenderer self, TIGooz particle)
            {
                if (particle == null || Main.dedServ)
                {
                    orig(self, particle);
                    return;
                }

                if (OptimizerCache.ConfigLoaded && !Main.gameMenu && self != null &&
                    !OptimizerCache.ShouldBypassParticlesForCalmPC && !OptimizerCache.IsMaximumParticles)
                {
                    bool isMetaball = ReferenceEquals(self, _getCosmosRenderer?.Invoke()) ||
                                      ReferenceEquals(self, _getShakerRenderer?.Invoke());

                    if (isMetaball ? OptimizerCache.OptimizeCalamityMetaballs : OptimizerCache.OptimizeCalamityParticles)
                    {
                        int cap = isMetaball
                            ? OptimizerCache.GetEffectiveCalamityMetaballCap()
                            : OptimizerCache.GetEffectiveCalamityParticleCap();
                        if (cap <= 0 || GetActiveCount(self) >= cap)
                        {
                            // Always return dropped pooled particles to their ParticlePool to prevent pool leaks
                            particle.RestInPool();
                            return;
                        }
                    }
                }

                orig(self, particle);
            }
        }

        // =====================================================================
        // Zero-alloc DarkSludgeChunk presence check for CalamityHunt v1.2.4+
        // =====================================================================
        private static class HuntDarkSludgeChunkBridge<TDpr, TIGooz, TChunk>
            where TDpr : class
            where TIGooz : class
            where TChunk : class
        {
            private static Func<object> _getMainParticles;
            private static Func<TDpr, List<TIGooz>> _getDeferred;
            private static Func<TDpr, List<TIGooz>> _getImmediate;

            public static bool Initialize(PropertyInfo particlesProp, FieldInfo deferredField, FieldInfo immediateField)
            {
                if (particlesProp == null || !particlesProp.CanRead ||
                    deferredField == null || deferredField.FieldType != typeof(List<TIGooz>) ||
                    immediateField == null || immediateField.FieldType != typeof(List<TIGooz>))
                {
                    return false;
                }

                _getMainParticles = Expression.Lambda<Func<object>>(
                    Expression.Convert(Expression.Property(null, particlesProp), typeof(object)))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression r = Expression.Parameter(typeof(TDpr), "r");
                _getDeferred = Expression.Lambda<Func<TDpr, List<TIGooz>>>(
                    Expression.Field(r, deferredField), r)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getImmediate = Expression.Lambda<Func<TDpr, List<TIGooz>>>(
                    Expression.Field(r, immediateField), r)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                return true;
            }

            public static void Clear()
            {
                _getMainParticles = null;
                _getDeferred = null;
                _getImmediate = null;
            }

            public static bool HasAnyChunk()
            {
                if (_getMainParticles == null || _getDeferred == null || _getImmediate == null)
                    return true;

                object raw = _getMainParticles();
                if (raw == null)
                    return false;

                // Fail-open if another mod swapped CalamityHunt.Particles to a custom ParticleRenderer
                if (raw is not TDpr dpr)
                    return true;

                List<TIGooz> def = _getDeferred(dpr);
                if (def != null)
                {
                    int n = def.Count;
                    for (int i = 0; i < n; i++)
                    {
                        if (def[i] is TChunk)
                            return true;
                    }
                }

                List<TIGooz> imm = _getImmediate(dpr);
                if (imm != null)
                {
                    int n = imm.Count;
                    for (int i = 0; i < n; i++)
                    {
                        if (imm[i] is TChunk)
                            return true;
                    }
                }

                return false;
            }
        }
    }
}
