using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.DataStructures;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Client-side optimizer for CalamityFables (zero hard dependency, loaded only when CalamityFables is present):
    /// 1. SpectralPuddleDrawingSystem lossless idle bypass: skips full-screen RT bind/clear + full-screen
    ///    SpectralWaterLayer noise/outline shader pass when spectralDust.Count == 0 and no hidden SirNautilus exists.
    /// 2. NoitaBloomLayer lossless idle bypass: skips RT bind/clear + full-screen additive bloom blit when
    ///    bloomedDust.Count == 0.
    /// 3. VignetteFadeEffects.DrawVignette bug fix: upstream checks `vignetteEffects != null` (always true!),
    ///    drawing a 6.25x full-screen invisible quad every frame; skips SpriteBatch Begin/End/Draw when empty.
    /// 4. CloudMetaballLayer lossless fixes: skips discarded LINQ OrderBy in SortCloudDustCache, skips idle
    ///    SpriteBatch Begin/End in DrawCloudSpriteSunAndTarget, and avoids idle SetRenderTargets(null).
    /// 5. PixelatedDrawingLayer.DrawToRenderTarget lossless idle skip: skips idle SetRenderTargets(null) when
    ///    all 5 draw queues are empty.
    /// 6. ParticleHandler: enforces ParticleLimit / profile cap in SpawnParticle (respecting particle.Important)
    ///    and skips empty foreground SpriteBatch End/Begin in DrawAllParticles(sb, true).
    /// 7. ExtraTileRenderLayers.ResetSpecialPointsCache zero-alloc fix: clears existing List&lt;Point16&gt;s in place
    ///    instead of allocating 10 new Lists every frame.
    /// 8. RTParticleHandler.DrawAutoTargetsAndUndeadTargets zero-alloc skip when no RTs are initialized/undead.
    /// 9. ChromaticAbberationManager: skips shader activation when ChromaticAbberationMultiplier &lt;= 0f.
    /// 10. Save-guarded FablesConfig sync (FluidSimVFXEnabled, ScreenshakeMultiplier, ChromaticAbberationMultiplier).
    /// 100% iOS/Android AOT-safe (PreferInterpretedExpressions).
    /// </summary>
    public class CalamityFablesOptimizerSystem : ModSystem
    {
        private static readonly List<IDisposable> _ownedHooks = new();
        private static bool _active;

        // 1. SpectralPuddleDrawingSystem
        private static Func<List<int>> _getSpectralDust;
        private static int _sirNautilusNpcType = -1;
        private static uint _spectralCheckTick = uint.MaxValue;
        private static bool _spectralActiveThisFrame;

        // 2. NoitaBloomLayer
        private static Func<int> _getBloomedDustCount;
        private static bool _noitaBloomActiveThisFrame;

        // 3. VignetteFadeEffects
        private static Func<int> _getVignetteCount;
        private static Func<float> _getVignetteOverride;
        private static Func<int> _getFadeCount;
        private static Func<float> _getFadeOverride;

        // 4. CloudMetaballLayer
        private static Func<List<int>> _getCloudSuns;
        private static Func<bool> _getDrewNpcCloudDusts;

        // 6. ParticleHandler
        private static Action _clearParticleBridge;

        // 8. RTParticleHandler
        private static Action _clearRtParticleBridge;

        // 9. ChromaticAbberationManager
        private static Func<float> _getChromaMult;
        private static Filter _chromaFilter;
        private static bool _chromaFilterLookedUp;

        // 10. Save-guarded FablesConfig
        private static Type _cfgType;
        private static object _cfgInstance;
        private static PropertyInfo _cfgFluidSimProp;
        private static PropertyInfo _cfgShakeProp;
        private static PropertyInfo _cfgChromaProp;
        private static PropertyInfo _cfgParticleLimitProp;
        private static Func<object, int> _getParticleLimit;
        private static bool _origFluidSim = true;
        private static bool _hasOrigFluidSim;
        private static float _origShake = 1f;
        private static bool _hasOrigShake;
        private static float _origChroma = 1f;
        private static bool _hasOrigChroma;
        private static bool _cfgApplied;
        private static uint _lastCfgRev = uint.MaxValue;
        private static int _lastCfgTier = -1;
        private static bool _lastCfgBoss;
        private static bool _lastCfgStress;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("CalamityFables");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (!ModLoader.TryGetMod("CalamityFables", out Mod fablesMod) || fablesMod.Code == null)
                return;

            Assembly fAsm = fablesMod.Code;
            int hooked = 0;

            hooked += SetupSpectralPuddleSkip(fablesMod, fAsm);
            hooked += SetupNoitaBloomSkip(fAsm);
            hooked += SetupVignetteSkip(fAsm);
            hooked += SetupCloudMetaballFixes(fAsm);
            hooked += SetupParticleHandlerFixes(fAsm);
            hooked += SetupExtraTileLayersZeroAlloc(fAsm);
            hooked += SetupRtParticleZeroAlloc(fAsm);
            hooked += SetupChromaticAbberationFix(fAsm);
            bool cfgBound = BindClientConfig(fAsm);

            if (hooked > 0 || cfgBound)
            {
                _active = true;
                Mod.Logger.Info(
                    $"CalamityFablesOpt: active ({hooked} hook(s), clientConfig={cfgBound}).");
            }
        }

        // =====================================================================
        // 1. SpectralPuddleDrawingSystem lossless idle bypass
        // =====================================================================
        private int SetupSpectralPuddleSkip(Mod fablesMod, Assembly fAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type sysType = fAsm.GetType("CalamityFables.Core.SpectralPuddleDrawingSystem");
                if (sysType == null)
                    return 0;

                FieldInfo dustField = sysType.GetField("spectralDust", sFlags);
                MethodInfo drawRt = sysType.GetMethod("DrawToRenderTarget", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                MethodInfo drawPools = sysType.GetMethod("DrawBatchedSpectralPools", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);

                if (dustField == null || dustField.FieldType != typeof(List<int>) || drawRt == null || drawPools == null)
                    return 0;

                if (fablesMod.TryFind<ModNPC>("SirNautilus", out ModNPC sirNautilus))
                    _sirNautilusNpcType = sirNautilus.Type;

                _getSpectralDust = Expression.Lambda<Func<List<int>>>(Expression.Field(null, dustField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                using var group = new AtomicPatchGroup();
                try
                {
                    group.Add(new Hook(drawRt, (Action<Action<object>, object>)OnSpectralDrawToRt));
                    group.Add(new Hook(drawPools, (Action<Action<object>, object>)OnSpectralDrawPools));
                    return group.Commit("CalamityFables.SpectralPuddle", "CalamityFables", _ownedHooks);
                }
                catch (Exception ex)
                {
                    group.Rollback("CalamityFables.SpectralPuddle", "CalamityFables", ex.Message, Mod);
                    return 0;
                }
            }
            catch (Exception ex)
            {
                PatchHealthRegistry.RecordAutoDisabled("CalamityFables.SpectralPuddle", "CalamityFables", ex.Message, Mod);
                return 0;
            }
        }

        private static bool HasHiddenSirNautilus()
        {
            if (_sirNautilusNpcType < 0)
                return false;

            NPC[] npcs = Main.npc;
            if (npcs == null)
                return false;

            int lim = Math.Min(Main.maxNPCs, npcs.Length);
            int targetType = _sirNautilusNpcType;
            for (int i = 0; i < lim; i++)
            {
                NPC npc = npcs[i];
                if (npc != null && npc.active && npc.hide && npc.type == targetType)
                    return true;
            }

            return false;
        }

        private static void OnSpectralDrawToRt(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getSpectralDust != null)
            {
                List<int> dustList = _getSpectralDust();
                bool active = (dustList != null && dustList.Count > 0) || HasHiddenSirNautilus();
                _spectralActiveThisFrame = active;
                _spectralCheckTick = Main.GameUpdateCount;

                if (!active)
                    return;
            }
            else
            {
                _spectralActiveThisFrame = true;
            }

            orig(self);
        }

        private static void OnSpectralDrawPools(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                _spectralCheckTick == Main.GameUpdateCount && !_spectralActiveThisFrame)
            {
                return;
            }

            orig(self);
        }

        // =====================================================================
        // 2. NoitaBloomLayer lossless idle bypass
        // =====================================================================
        private int SetupNoitaBloomSkip(Assembly fAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type sysType = fAsm.GetType("CalamityFables.Core.NoitaBloomLayer");
                if (sysType == null)
                    return 0;

                FieldInfo dustField = sysType.GetField("bloomedDust", sFlags);
                MethodInfo drawRt = sysType.GetMethod("DrawToRenderTarget", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                MethodInfo drawBlooms = sysType.GetMethod("DrawNoitaBlooms", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);

                if (dustField == null || drawRt == null || drawBlooms == null)
                    return 0;

                _getBloomedDustCount = CompileNullSafeCollectionCountGetter(dustField);
                if (_getBloomedDustCount == null)
                    return 0;

                using var group = new AtomicPatchGroup();
                try
                {
                    group.Add(new Hook(drawRt, (Action<Action<object>, object>)OnNoitaDrawToRt));
                    group.Add(new Hook(drawBlooms, (Action<Action<object>, object>)OnNoitaDrawBlooms));
                    return group.Commit("CalamityFables.NoitaBloom", "CalamityFables", _ownedHooks);
                }
                catch (Exception ex)
                {
                    group.Rollback("CalamityFables.NoitaBloom", "CalamityFables", ex.Message, Mod);
                    return 0;
                }
            }
            catch (Exception ex)
            {
                PatchHealthRegistry.RecordAutoDisabled("CalamityFables.NoitaBloom", "CalamityFables", ex.Message, Mod);
                return 0;
            }
        }

        private static void OnNoitaDrawToRt(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getBloomedDustCount != null)
            {
                if (_getBloomedDustCount() <= 0)
                {
                    _noitaBloomActiveThisFrame = false;
                    return;
                }

                _noitaBloomActiveThisFrame = true;
            }
            else
            {
                _noitaBloomActiveThisFrame = true;
            }

            orig(self);
        }

        private static void OnNoitaDrawBlooms(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && !_noitaBloomActiveThisFrame)
                return;

            orig(self);
        }

        // =====================================================================
        // 3. VignetteFadeEffects.DrawVignette bug fix (vignetteEffects != null)
        // =====================================================================
        private int SetupVignetteSkip(Assembly fAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type vigType = fAsm.GetType("CalamityFables.Core.VignetteFadeEffects");
                if (vigType == null)
                    return 0;

                FieldInfo vigListField = vigType.GetField("vignetteEffects", sFlags);
                FieldInfo vigOvField = vigType.GetField("vignetteOpacityOverride", sFlags);
                FieldInfo fadeListField = vigType.GetField("fadeEffects", sFlags);
                FieldInfo fadeOvField = vigType.GetField("fadeOpacityOverride", sFlags);
                MethodInfo drawMethod = vigType.GetMethod(
                    "DrawVignette",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_DrawInterface), typeof(Main), typeof(GameTime) },
                    null);

                if (vigListField == null || vigOvField == null || fadeListField == null || fadeOvField == null || drawMethod == null)
                    return 0;

                _getVignetteCount = CompileNullSafeCollectionCountGetter(vigListField);
                _getFadeCount = CompileNullSafeCollectionCountGetter(fadeListField);
                _getVignetteOverride = Expression.Lambda<Func<float>>(Expression.Field(null, vigOvField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getFadeOverride = Expression.Lambda<Func<float>>(Expression.Field(null, fadeOvField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                if (_getVignetteCount == null || _getFadeCount == null)
                    return 0;

                MonoModHooks.Add(
                    drawMethod,
                    (Action<Action<object, On_Main.orig_DrawInterface, Main, GameTime>, object, On_Main.orig_DrawInterface, Main, GameTime>)OnDrawVignette);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityFablesOpt VignetteFadeEffects skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnDrawVignette(
            Action<object, On_Main.orig_DrawInterface, Main, GameTime> orig,
            object self,
            On_Main.orig_DrawInterface origDrawInterface,
            Main main,
            GameTime gameTime)
        {
            if (OptimizerCache.ConfigLoaded &&
                _getVignetteOverride != null && _getVignetteCount != null &&
                _getFadeOverride != null && _getFadeCount != null)
            {
                if (_getVignetteOverride() <= 0f && _getVignetteCount() <= 0 &&
                    _getFadeOverride() <= 0f && _getFadeCount() <= 0)
                {
                    origDrawInterface(main, gameTime);
                    return;
                }
            }

            orig(self, origDrawInterface, main, gameTime);
        }

        // =====================================================================
        // 4. CloudMetaballLayer lossless fixes
        // =====================================================================
        private int SetupCloudMetaballFixes(Assembly fAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type cloudType = fAsm.GetType("CalamityFables.Core.CloudMetaballLayer");
                if (cloudType == null)
                    return 0;

                int hooked = 0;

                // SortCloudDustCache() calls discarded LINQ OrderBy() twice every frame - pure GC waste
                MethodInfo sortMethod = cloudType.GetMethod("SortCloudDustCache", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (sortMethod != null && sortMethod.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(sortMethod, (Action<Action<object>, object>)OnSortCloudDustCache);
                    hooked++;
                }

                // DrawCloudSpriteSunAndTarget() unconditionally calls Begin/End even when sunsToDraw is empty & !drewNPCDusts
                FieldInfo sunsField = cloudType.GetField("sunsToDraw", sFlags);
                FieldInfo drewNpcField = cloudType.GetField("drewNPCDusts", sFlags);
                MethodInfo drawSunMethod = cloudType.GetMethod("DrawCloudSpriteSunAndTarget", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (sunsField != null && sunsField.FieldType == typeof(List<int>) &&
                    drewNpcField != null && drewNpcField.FieldType == typeof(bool) &&
                    drawSunMethod != null && drawSunMethod.ReturnType == typeof(void))
                {
                    _getCloudSuns = Expression.Lambda<Func<List<int>>>(Expression.Field(null, sunsField))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    _getDrewNpcCloudDusts = Expression.Lambda<Func<bool>>(Expression.Field(null, drewNpcField))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);

                    MonoModHooks.Add(drawSunMethod, (Action<Action<object>, object>)OnDrawCloudSpriteSunAndTarget);
                    hooked++;
                }

                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityFablesOpt CloudMetaballLayer skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnSortCloudDustCache(Action<object> orig, object self)
        {
            // Upstream method discards both OrderBy() IEnumerables without assigning or iterating
            if (OptimizerCache.ConfigLoaded)
                return;

            orig(self);
        }

        private static void OnDrawCloudSpriteSunAndTarget(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getCloudSuns != null && _getDrewNpcCloudDusts != null)
            {
                if (!_getDrewNpcCloudDusts())
                {
                    List<int> suns = _getCloudSuns();
                    if (suns == null || suns.Count == 0 || suns[0] < 0)
                        return;
                }
            }

            orig(self);
        }

        // =====================================================================
        // 6. ParticleHandler spawn limit + empty front-layer SpriteBatch skip
        // =====================================================================
        private int SetupParticleHandlerFixes(Assembly fAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                Type handlerType = fAsm.GetType("CalamityFables.Core.ParticleHandler");
                Type particleType = fAsm.GetType("CalamityFables.Core.Particle")
                    ?? fAsm.GetType("CalamityFables.Particles.Particle");
                if (handlerType == null || particleType == null)
                    return 0;

                FieldInfo particlesField = handlerType.GetField("particles", sFlags);
                MethodInfo spawnMethod = handlerType.GetMethod("SpawnParticle", sFlags, null, new[] { particleType }, null);
                MethodInfo drawAllMethod = handlerType.GetMethod("DrawAllParticles", sFlags, null, new[] { typeof(SpriteBatch), typeof(bool) }, null);

                if (particlesField == null || spawnMethod == null)
                    return 0;

                Type bridgeType = typeof(FablesParticleBridge<>).MakeGenericType(particleType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onSpawn = bridgeType.GetMethod("OnSpawnParticle", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawAll = bridgeType.GetMethod("OnDrawAllParticles", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || onSpawn == null)
                    return 0;

                bool ok = (bool)initMethod.Invoke(null, new object[] { particlesField });
                if (!ok)
                    return 0;

                if (clearMethod != null)
                    _clearParticleBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                int hooked = 0;

                Type origSpawnType = typeof(Action<>).MakeGenericType(particleType);
                Type hookSpawnType = typeof(Action<,>).MakeGenericType(origSpawnType, particleType);
                MonoModHooks.Add(spawnMethod, Delegate.CreateDelegate(hookSpawnType, onSpawn));
                hooked++;

                if (drawAllMethod != null && onDrawAll != null)
                {
                    MonoModHooks.Add(
                        drawAllMethod,
                        (Action<Action<SpriteBatch, bool>, SpriteBatch, bool>)
                            Delegate.CreateDelegate(typeof(Action<Action<SpriteBatch, bool>, SpriteBatch, bool>), onDrawAll));
                    hooked++;
                }

                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityFablesOpt ParticleHandler skipped: {ex.Message}");
                return 0;
            }
        }

        // =====================================================================
        // 7. ExtraTileRenderLayers.ResetSpecialPointsCache zero-alloc fix
        // =====================================================================
        private int SetupExtraTileLayersZeroAlloc(Assembly fAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                Type extraType = fAsm.GetType("CalamityFables.Core.ExtraTileRenderLayers");
                Type layerEnumType = fAsm.GetType("CalamityFables.Core.TileDrawLayer");
                if (extraType == null || layerEnumType == null)
                    return 0;

                Type dictType = typeof(Dictionary<,>).MakeGenericType(layerEnumType, typeof(List<Point16>));
                MethodInfo resetMethod = extraType.GetMethod("ResetSpecialPointsCache", sFlags, null, new[] { dictType }, null);
                if (resetMethod == null)
                    return 0;

                Type bridgeType = typeof(ExtraTileCacheBridge<>).MakeGenericType(layerEnumType);
                MethodInfo hookMethod = bridgeType.GetMethod("OnResetSpecialPointsCache", BindingFlags.Static | BindingFlags.Public);
                if (hookMethod == null)
                    return 0;

                Type origType = typeof(Action<>).MakeGenericType(dictType);
                Type hookType = typeof(Action<,>).MakeGenericType(origType, dictType);
                MonoModHooks.Add(resetMethod, Delegate.CreateDelegate(hookType, hookMethod));
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityFablesOpt ExtraTileRenderLayers skipped: {ex.Message}");
                return 0;
            }
        }

        // =====================================================================
        // 8. RTParticleHandler.DrawAutoTargetsAndUndeadTargets zero-alloc idle skip
        // =====================================================================
        private int SetupRtParticleZeroAlloc(Assembly fAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                Type rtHandlerType = fAsm.GetType("CalamityFables.Core.RTParticleHandler");
                Type layerEnumType = fAsm.GetType("CalamityFables.Core.DrawhookLayer");
                Type prtType = fAsm.GetType("CalamityFables.Core.ParticleRenderTarget");
                if (rtHandlerType == null || layerEnumType == null || prtType == null)
                    return 0;

                FieldInfo autoTargetsField = rtHandlerType.GetField("AutoTargets", sFlags);
                FieldInfo undeadCountField = rtHandlerType.GetField("UndeadTargetCount", sFlags);
                MethodInfo drawMethod = rtHandlerType.GetMethod(
                    "DrawAutoTargetsAndUndeadTargets",
                    sFlags,
                    null,
                    new[] { layerEnumType, typeof(SpriteBatch) },
                    null);

                if (autoTargetsField == null || undeadCountField == null || drawMethod == null)
                    return 0;

                Type bridgeType = typeof(RtParticleDrawBridge<,>).MakeGenericType(layerEnumType, prtType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo hookMethod = bridgeType.GetMethod("OnDrawAutoTargets", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || hookMethod == null)
                    return 0;

                bool ok = (bool)initMethod.Invoke(null, new object[] { autoTargetsField, undeadCountField });
                if (!ok)
                    return 0;

                if (clearMethod != null)
                    _clearRtParticleBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);

                Type origType = typeof(Action<,>).MakeGenericType(layerEnumType, typeof(SpriteBatch));
                Type hookType = typeof(Action<,,>).MakeGenericType(origType, layerEnumType, typeof(SpriteBatch));
                MonoModHooks.Add(drawMethod, Delegate.CreateDelegate(hookType, hookMethod));
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityFablesOpt RTParticleHandler skipped: {ex.Message}");
                return 0;
            }
        }

        // =====================================================================
        // 9. ChromaticAbberationManager skip when multiplier <= 0
        // =====================================================================
        private int SetupChromaticAbberationFix(Assembly fAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                Type mgrType = fAsm.GetType("CalamityFables.Core.ChromaticAbberationManager");
                Type cfgType = fAsm.GetType("CalamityFables.FablesConfig");
                if (mgrType == null || cfgType == null)
                    return 0;

                FieldInfo instField = cfgType.GetField("Instance", sFlags);
                PropertyInfo chromaProp = cfgType.GetProperty("ChromaticAbberationMultiplier", iFlags);
                MethodInfo postUpdate = mgrType.GetMethod("PostUpdateEverything", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);

                if (instField == null || chromaProp == null || postUpdate == null)
                    return 0;

                Expression instExpr = Expression.Field(null, instField);
                _getChromaMult = Expression.Lambda<Func<float>>(
                    Expression.Condition(
                        Expression.ReferenceNotEqual(instExpr, Expression.Constant(null, cfgType)),
                        Expression.Property(instExpr, chromaProp),
                        Expression.Constant(1f)))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(postUpdate, (Action<Action<object>, object>)OnChromaticPostUpdate);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityFablesOpt ChromaticAbberationManager skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnChromaticPostUpdate(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.dedServ && _getChromaMult != null && _getChromaMult() <= 0f)
            {
                if (!_chromaFilterLookedUp)
                {
                    _chromaFilterLookedUp = true;
                    try { _chromaFilter = Filters.Scene["ChromaticAbberationBasic"]; } catch { }
                }

                Filter f = _chromaFilter;
                if (f != null && f.IsActive())
                    f.Deactivate();
                return;
            }

            orig(self);
        }

        // =====================================================================
        // 10. Save-guarded FablesConfig sync
        // =====================================================================
        private bool BindClientConfig(Assembly fAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type cfgType = fAsm.GetType("CalamityFables.FablesConfig");
                if (cfgType == null)
                    return false;

                _cfgType = cfgType;
                _cfgFluidSimProp = cfgType.GetProperty("FluidSimVFXEnabled", iFlags);
                _cfgShakeProp = cfgType.GetProperty("ScreenshakeMultiplier", iFlags);
                _cfgChromaProp = cfgType.GetProperty("ChromaticAbberationMultiplier", iFlags);
                _cfgParticleLimitProp = cfgType.GetProperty("ParticleLimit", iFlags);

                if (_cfgParticleLimitProp != null && _cfgParticleLimitProp.CanRead && _cfgParticleLimitProp.PropertyType == typeof(int))
                {
                    ParameterExpression cfgParam = Expression.Parameter(typeof(object), "c");
                    _getParticleLimit = Expression.Lambda<Func<object, int>>(
                        Expression.Property(Expression.Convert(cfgParam, cfgType), _cfgParticleLimitProp), cfgParam)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (_cfgFluidSimProp == null && _cfgShakeProp == null && _cfgChromaProp == null && _getParticleLimit == null)
                {
                    _cfgType = null;
                    return false;
                }

                OptimizerCache.RegisterExternalConfigGuard(RestoreClientConfig, OnExternalConfigSaved);
                return true;
            }
            catch (Exception ex)
            {
                _cfgType = null;
                Mod.Logger.Warn($"CalamityFablesOpt FablesConfig bind skipped: {ex.Message}");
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
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                object inst = _cfgType.GetField("Instance", sFlags)?.GetValue(null);
                if (inst == null)
                {
                    MethodInfo getInst = typeof(ModContent).GetMethod(
                        "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                    inst = getInst?.MakeGenericMethod(_cfgType).Invoke(null, null);
                }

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
                if (_cfgFluidSimProp != null && !_hasOrigFluidSim)
                {
                    _origFluidSim = (bool)_cfgFluidSimProp.GetValue(source);
                    _hasOrigFluidSim = true;
                }

                if (_cfgShakeProp != null && !_hasOrigShake)
                {
                    _origShake = (float)_cfgShakeProp.GetValue(source);
                    _hasOrigShake = true;
                }

                if (_cfgChromaProp != null && !_hasOrigChroma)
                {
                    _origChroma = (float)_cfgChromaProp.GetValue(source);
                    _hasOrigChroma = true;
                }
            }
            catch { }
        }

        internal static int GetEffectiveFablesParticleLimit()
        {
            int userLimit = 500;
            object inst = _cfgInstance;
            Func<object, int> getter = _getParticleLimit;
            if (inst != null && getter != null)
            {
                try { userLimit = getter(inst); } catch { }
            }

            if (!OptimizerCache.OptimizeCalamityParticles ||
                OptimizerCache.ShouldBypassParticlesForCalmPC ||
                OptimizerCache.IsMaximumParticles)
            {
                return userLimit;
            }

            int profileCap = OptimizerCache.GetEffectiveCalamityParticleCap();
            return Math.Min(userLimit, profileCap);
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

                // FluidSimVFXEnabled runs 9+ Vector4 float RT switches per frame; disable on mobile/low/stress
                if (_cfgFluidSimProp != null && _hasOrigFluidSim)
                {
                    bool disableFluid = !preserveVanilla && OptimizerCache.ModBossVisualReduction &&
                        (tier <= 2 || boss || stress);
                    bool targetFluid = disableFluid ? false : _origFluidSim;
                    if ((bool)_cfgFluidSimProp.GetValue(_cfgInstance) != targetFluid)
                    {
                        _cfgFluidSimProp.SetValue(_cfgInstance, targetFluid);
                        if (targetFluid != _origFluidSim) _cfgApplied = true;
                    }
                }

                if (_cfgShakeProp != null && _hasOrigShake)
                {
                    bool killShake = OptimizerCache.DisableCalamityScreenshake && !preserveVanilla;
                    float targetShake = killShake ? 0f : _origShake;
                    if (Math.Abs((float)_cfgShakeProp.GetValue(_cfgInstance) - targetShake) > 0.001f)
                    {
                        _cfgShakeProp.SetValue(_cfgInstance, targetShake);
                        if (killShake) _cfgApplied = true;
                    }
                }

                if (_cfgChromaProp != null && _hasOrigChroma)
                {
                    bool killChroma = OptimizerCache.DisableCosmeticScreenFilters && !preserveVanilla &&
                        (tier <= 1 || boss || stress);
                    float targetChroma = killChroma ? 0f : _origChroma;
                    if (Math.Abs((float)_cfgChromaProp.GetValue(_cfgInstance) - targetChroma) > 0.001f)
                    {
                        _cfgChromaProp.SetValue(_cfgInstance, targetChroma);
                        if (killChroma) _cfgApplied = true;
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
                if (_cfgFluidSimProp != null && _hasOrigFluidSim)
                    _cfgFluidSimProp.SetValue(_cfgInstance, _origFluidSim);
                if (_cfgShakeProp != null && _hasOrigShake)
                    _cfgShakeProp.SetValue(_cfgInstance, _origShake);
                if (_cfgChromaProp != null && _hasOrigChroma)
                    _cfgChromaProp.SetValue(_cfgInstance, _origChroma);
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
            _hasOrigFluidSim = false;
            _hasOrigShake = false;
            _hasOrigChroma = false;
            _cfgApplied = false;
            _lastCfgRev = uint.MaxValue;
            SnapshotOriginalsFrom(saved);
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreClientConfig();
            _spectralCheckTick = uint.MaxValue;
            _spectralActiveThisFrame = false;
            _noitaBloomActiveThisFrame = false;
        }

        public override void Unload()
        {
            for (int i = _ownedHooks.Count - 1; i >= 0; i--)
            {
                try { _ownedHooks[i]?.Dispose(); } catch { }
            }
            _ownedHooks.Clear();

            RestoreClientConfig();

            _clearParticleBridge?.Invoke();
            _clearParticleBridge = null;
            _clearRtParticleBridge?.Invoke();
            _clearRtParticleBridge = null;

            _active = false;
            _getSpectralDust = null;
            _sirNautilusNpcType = -1;
            _spectralCheckTick = uint.MaxValue;
            _spectralActiveThisFrame = false;

            _getBloomedDustCount = null;
            _noitaBloomActiveThisFrame = false;

            _getVignetteCount = null;
            _getVignetteOverride = null;
            _getFadeCount = null;
            _getFadeOverride = null;

            _getCloudSuns = null;
            _getDrewNpcCloudDusts = null;
            _getChromaMult = null;
            _chromaFilter = null;
            _chromaFilterLookedUp = false;

            _cfgType = null;
            _cfgInstance = null;
            _cfgFluidSimProp = null;
            _cfgShakeProp = null;
            _cfgChromaProp = null;
            _cfgParticleLimitProp = null;
            _getParticleLimit = null;
            _hasOrigFluidSim = false;
            _hasOrigShake = false;
            _hasOrigChroma = false;
            _cfgApplied = false;
            _lastCfgRev = uint.MaxValue;
            _lastCfgTier = -1;
            _lastCfgBoss = false;
            _lastCfgStress = false;
        }

        private static Func<int> CompileNullSafeCollectionCountGetter(FieldInfo field)
        {
            PropertyInfo countProp = field.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;

            ParameterExpression local = Expression.Variable(field.FieldType, "list");
            Expression body = Expression.Block(
                new[] { local },
                Expression.Assign(local, Expression.Field(null, field)),
                Expression.Condition(
                    Expression.ReferenceEqual(local, Expression.Constant(null, field.FieldType)),
                    Expression.Constant(0),
                    Expression.Property(local, countProp)));

            return Expression.Lambda<Func<int>>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        // =====================================================================
        // Generic Bridges
        // =====================================================================
        private static class FablesParticleBridge<TParticle> where TParticle : class
        {
            private static Func<List<TParticle>> _getParticles;
            private static Func<TParticle, bool> _getImportant;
            private static Func<TParticle, bool> _getFrontLayer;
            private static Func<TParticle, Vector2> _getPosition;

            public static bool Initialize(FieldInfo particlesField)
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type pt = typeof(TParticle);

                _getParticles = Expression.Lambda<Func<List<TParticle>>>(Expression.Field(null, particlesField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression p = Expression.Parameter(pt, "p");

                PropertyInfo impProp = pt.GetProperty("Important", iFlags);
                if (impProp != null && impProp.PropertyType == typeof(bool))
                    _getImportant = Expression.Lambda<Func<TParticle, bool>>(Expression.Property(p, impProp), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);

                FieldInfo frontField = pt.GetField("FrontLayer", iFlags);
                if (frontField != null && frontField.FieldType == typeof(bool))
                {
                    _getFrontLayer = Expression.Lambda<Func<TParticle, bool>>(Expression.Field(p, frontField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }
                else
                {
                    PropertyInfo frontProp = pt.GetProperty("FrontLayer", iFlags);
                    if (frontProp != null && frontProp.PropertyType == typeof(bool))
                        _getFrontLayer = Expression.Lambda<Func<TParticle, bool>>(Expression.Property(p, frontProp), p)
                            .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                FieldInfo posField = pt.GetField("Position", iFlags);
                if (posField != null && posField.FieldType == typeof(Vector2))
                    _getPosition = Expression.Lambda<Func<TParticle, Vector2>>(Expression.Field(p, posField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);

                return true;
            }

            public static void Clear()
            {
                _getParticles = null;
                _getImportant = null;
                _getFrontLayer = null;
                _getPosition = null;
            }

            public static void OnSpawnParticle(Action<TParticle> orig, TParticle particle)
            {
                if (particle == null || Main.dedServ)
                {
                    orig(particle);
                    return;
                }

                if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getParticles != null)
                {
                    bool important = _getImportant != null && _getImportant(particle);
                    if (!important)
                    {
                        if (OptimizerCache.OptimizeCalamityParticles &&
                            !OptimizerCache.ShouldBypassParticlesForCalmPC &&
                            !OptimizerCache.IsMaximumParticles &&
                            OptimizerCache.CullOffscreenCalamityParticles &&
                            OptimizerCache.DustMaxX > OptimizerCache.DustMinX &&
                            _getPosition != null)
                        {
                            Vector2 pos = _getPosition(particle);
                            if ((pos.X != 0f || pos.Y != 0f) &&
                                (pos.X < OptimizerCache.DustMinX - 80f ||
                                 pos.X > OptimizerCache.DustMaxX + 80f ||
                                 pos.Y < OptimizerCache.DustMinY - 80f ||
                                 pos.Y > OptimizerCache.DustMaxY + 80f))
                            {
                                return;
                            }
                        }

                        List<TParticle> list = _getParticles();
                        int cap = GetEffectiveFablesParticleLimit();
                        if (list != null && (cap <= 0 || list.Count >= cap))
                            return;
                    }
                }

                orig(particle);
            }

            public static void OnDrawAllParticles(Action<SpriteBatch, bool> orig, SpriteBatch sb, bool frontLayer)
            {
                if (OptimizerCache.ConfigLoaded && _getParticles != null && _getFrontLayer != null)
                {
                    List<TParticle> list = _getParticles();
                    if (list == null || list.Count == 0)
                        return;

                    // Avoid SpriteBatch.End()/Begin() flush when no particle matches this layer
                    bool anyForLayer = false;
                    int count = list.Count;
                    for (int i = 0; i < count; i++)
                    {
                        TParticle p = list[i];
                        if (p != null && _getFrontLayer(p) == frontLayer)
                        {
                            anyForLayer = true;
                            break;
                        }
                    }

                    if (!anyForLayer)
                        return;
                }

                orig(sb, frontLayer);
            }
        }

        private static class ExtraTileCacheBridge<TLayer>
        {
            public static void OnResetSpecialPointsCache(
                Action<Dictionary<TLayer, List<Point16>>> orig,
                Dictionary<TLayer, List<Point16>> dict)
            {
                if (OptimizerCache.ConfigLoaded && dict != null && dict.Count >= 5)
                {
                    foreach (List<Point16> list in dict.Values)
                        list?.Clear();
                    return;
                }

                orig(dict);
            }
        }

        private static class RtParticleDrawBridge<TLayer, TTarget> where TTarget : class
        {
            private static Func<Dictionary<Type, TTarget>> _getAutoTargets;
            private static Func<int> _getUndeadCount;
            private static Func<TTarget, bool> _getInitialized;

            public static bool Initialize(FieldInfo autoField, FieldInfo undeadField)
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo initField = typeof(TTarget).GetField("Initialized", iFlags);
                if (initField == null || initField.FieldType != typeof(bool))
                    return false;

                _getAutoTargets = Expression.Lambda<Func<Dictionary<Type, TTarget>>>(Expression.Field(null, autoField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getUndeadCount = Expression.Lambda<Func<int>>(Expression.Field(null, undeadField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression t = Expression.Parameter(typeof(TTarget), "t");
                _getInitialized = Expression.Lambda<Func<TTarget, bool>>(Expression.Field(t, initField), t)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                return true;
            }

            public static void Clear()
            {
                _getAutoTargets = null;
                _getUndeadCount = null;
                _getInitialized = null;
            }

            public static void OnDrawAutoTargets(Action<TLayer, SpriteBatch> orig, TLayer layer, SpriteBatch sb)
            {
                if (OptimizerCache.ConfigLoaded && _getAutoTargets != null && _getUndeadCount != null && _getInitialized != null)
                {
                    if (_getUndeadCount() <= 0)
                    {
                        Dictionary<Type, TTarget> auto = _getAutoTargets();
                        if (auto == null || auto.Count == 0)
                            return;

                        bool anyInit = false;
                        foreach (TTarget target in auto.Values)
                        {
                            if (target != null && _getInitialized(target))
                            {
                                anyInit = true;
                                break;
                            }
                        }

                        if (!anyInit)
                            return;
                    }
                }

                orig(layer, sb);
            }
        }
    }
}
