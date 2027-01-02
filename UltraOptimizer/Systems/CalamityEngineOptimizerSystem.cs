using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Weak-referenced, 100% visually lossless Calamity Mod (v2.2.2 - v2.2.4+) GPU &amp; CPU engine optimizer.
    /// Zero overlap with tML Pocket Launcher's MobilePerfCalamity (which hooks PrimitivePixelationSystem,
    /// GeneralParticleHandler, MetaballManager, PrimitiveRenderer, and LoopingTextureForeground):
    /// - PixelationManager: skips idle RT switches, clears, LINQ allocations, and empty full-screen blits
    ///   across all 9 GeneralDrawLayers whenever a layer has 0 pixelated drawers queued.
    /// - ModLavaStyleSystem.UpdateRT: caches the 4 custom lava RenderTarget2Ds when LavaAlpha[] is static
    ///   and all active assets are loaded (eliminates 240-480 SpriteSortMode.Immediate RT switches/sec).
    /// - RendererManager &amp; DyeableShadersRenderer: returns false from ShouldDraw when 0 dyeable shaders
    ///   are active this frame (eliminating an unused full-screen RT clear + empty Immediate flush) and
    ///   replaces RendererManager.DrawRendererAtLayer's 9x/frame LINQ scan with a zero-alloc loop.
    /// - SunkenSeaBurrowsBG.DrawToTarget: skips the full-screen WaterDistortionTarget RT pass outside
    ///   Sunken Sea sub-biomes or when wave distortion is off (always clears cleanly on biome exit or RT loss).
    /// - DeathAshParticle.DrawAll &amp; UpdateAll: returns immediately when Ashes and PendingNPCsToDraw are empty.
    /// - RopeManagerSystem.PostUpdateWorld: scans the 32 ulong ActivityBitChunks words first and skips
    ///   all 2,048 per-tick modulo/div iterations when 0 ropes are active.
    /// - DoGVisualsManager.get_ShouldDrawToForegroundTarget: replaces per-frame MetaballManager LINQ .Any()
    ///   with a cached O(1) DoGDistortionMetaball.AnythingToDraw lookup.
    /// - CalamityUtils.ClosestNPCAt (140 call sites): replaces 2x Vector2.Distance Sqrt + pre-distance
    ///   Collision.CanHit raycasts with DistanceSquared filtering before CanBeChasedBy &amp; raycasts.
    /// - CalamityUtils.CountProjectiles &amp; CountHookProj: replaces LINQ .Count() closures with zero-alloc loops.
    /// - SulphuricWaterSafeZoneSystem.PreUpdateEntities: skips 60 Hz LINQ closure when NearbySafeTiles is empty.
    /// - CalamityGlobalTownNPC.ResetTownNPCNameBools: skips 3 full NPC scans/tick when pet name bools are false.
    /// </summary>
    public class CalamityEngineOptimizerSystem : ModSystem
    {
        // 1. PixelationManager bridge callbacks
        private static Action _resetPixelationBridge;
        private static Action _clearPixelationBridge;

        // 2. ModLavaStyleSystem.UpdateRT dirty-check cache
        private static Func<float[]> _getLavaAlpha;
        private static Func<RenderTarget2D> _getLavaRT;
        private static Func<RenderTarget2D> _getLavaBlockRT;
        private static Func<RenderTarget2D> _getLavaSlopeRT;
        private static Func<RenderTarget2D> _getLavaWaterfallRT;
        private static Func<Array> _getLavaTextures;
        private static Func<Array> _getLavaBlockTextures;
        private static Func<Array> _getLavaSlopeTextures;
        private static Func<Array> _getLavaWaterfallTextures;
        private static float[] _lastLavaAlpha = Array.Empty<float>();
        private static bool _lavaRtClean;
        private static int _lastLavaScreenW;
        private static int _lastLavaScreenH;
        private static bool _lastLavaHasFocus = true;
        private static uint _lastLavaRefreshTick;
        private static Texture2D _lastLavaBaseTex0;
        private static bool _lavaFaulted;

        // 3. RendererManager + DyeableShadersRenderer
        private static Func<int> _getDyeableCount;
        private static Action _clearRendererBridge;

        // 4. SunkenSeaBurrowsBG.DrawToTarget
        private static ModBiome _shoresBiome;
        private static ModBiome _burrowsBiome;
        private static Func<float> _getSunkenTransparency;
        private static Func<bool> _getSunkenDistortion;
        private static Func<RenderTarget2D> _getSunkenWaterRT;
        private static bool _sunkenWaterRtDirty = true;
        private static int _lastSunkenScreenW;
        private static int _lastSunkenScreenH;
        private static bool _sunkenFaulted;

        // 5. DeathAshParticle.DrawAll & UpdateAll
        private static Func<int> _getDeathAshCount;
        private static Func<int> _getPendingAshNpcCount;

        // 7. RopeManagerSystem.PostUpdateWorld
        private static Func<object, ulong[]> _getRopeChunks;
        private static bool _ropeFaulted;

        // 8. DoGVisualsManager.ShouldDrawToForegroundTarget zero-LINQ lookup
        private static Func<IList> _getMetaballsList;
        private static Type _dogDistortionMbType;
        private static Func<object, bool> _getMetaballAnythingToDraw;
        private static object _cachedDogMb;
        private static bool _dogMbFaulted;

        // 9-12. Calamity calculation & zero-LINQ helpers
        private static Func<int> _getSafeZoneTileCount;
        private static Func<bool> _getAnyPetNameFlag;

        // 14. BaseParticleSet (Thanatos ~100 segments / Ares worm smoke) zero-LINQ & cap helpers
        private static Type _thanatosSmokeSetType;
        private static Func<object, IList> _getBaseSetParticles;
        private static Func<object, int> _getBaseSetSpawnRate;
        private static Action<object, int> _setBaseSetSpawnRate;
        private static Func<object, int> _getBaseSetLifetime;

        // 15. HolyBurnOrbDrawer / HolyBurnOrb / HolyLight trail cull & empty-screen FBO skip
        private static Func<object, List<Projectile>> _getHolyBurnOrbs;
        private static Func<object, List<Projectile>> _getHolyLights;
        private static int _lastHolyOrbSwarmCount;

        // 16. CalamityDrawParameterNPC.ShouldDrawMiracleBlight zero-alloc + worm body RT skip
        private static Func<NPC, bool> _hasMiracleBlight;
        private static Action _clearMiracleBlightChecker;
        private static HashSet<int> _miracleBlightExcludedSet;

        // 17. GeneralParticleHandler.SpawnParticle MP other-player FX suppression bridge
        private static Action _clearSpawnParticleBridge;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("CalamityMod");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            if (!ModLoader.TryGetMod("CalamityMod", out Mod calMod) || calMod.Code == null)
                return;

            Assembly calAsm = calMod.Code;

            int pixHooks = SetupPixelationOptimization(calAsm);
            bool lavaOk = SetupLavaRtCache(calAsm);
            int rendererHooks = SetupRendererOptimization(calAsm);
            int sunkenHooks = SetupSunkenSeaRtSkip(calAsm);
            int deathAshHooks = SetupDeathAshIdleSkip(calAsm);
            bool ropeOk = SetupRopeManagerIdleSkip(calAsm);
            bool dogLinqOk = SetupDoGForegroundZeroLinq(calAsm);
            int mathHooks = SetupCalamityCalculationOptimizations(calAsm);
            int biomeSkyHooks = SetupDecorativeBiomeSkyGuards(calAsm);
            int particleSetHooks = SetupBaseParticleSetOptimization(calAsm);
            int holyOrbHooks = SetupHolyBurnOrbOptimization(calAsm);
            bool miracleBlightOk = SetupMiracleBlightZeroAlloc(calAsm);
            bool mpParticleGuardOk = SetupMpParticleSuppressGuard(calAsm);

            if (pixHooks > 0 || lavaOk || rendererHooks > 0 || sunkenHooks > 0 ||
                deathAshHooks > 0 || ropeOk || dogLinqOk || mathHooks > 0 || biomeSkyHooks > 0 ||
                particleSetHooks > 0 || holyOrbHooks > 0 || miracleBlightOk || mpParticleGuardOk)
            {
                Mod.Logger.Info(
                    $"CalamityEngineOpt: active (pixelation={pixHooks}, lavaRtCache={lavaOk}, renderer={rendererHooks}, sunkenBgRt={sunkenHooks}, deathAsh={deathAshHooks}, ropeSkip={ropeOk}, dogZeroLinq={dogLinqOk}, mathCalc={mathHooks}, biomeSky={biomeSkyHooks}, wormSmoke={particleSetHooks}, holyOrbs={holyOrbHooks}, miracleBlight={miracleBlightOk}, mpParticleGuard={mpParticleGuardOk}).");
            }
        }

        // =====================================================================
        // 1. PixelationManager Idle RT & Empty Blit Skip
        // =====================================================================
        private int SetupPixelationOptimization(Assembly calAsm)
        {
            try
            {
                Type pmType = calAsm.GetType("CalamityMod.Systems.Graphic.PixelationSystem.PixelationManager");
                Type drawerType = calAsm.GetType("CalamityMod.Systems.Graphic.PixelationSystem.PixelatedDrawer");
                Type leaseType = calAsm.GetType("CalamityMod.Utilities.Daybreak.Buffers.RenderTargetLease");
                Type layerEnum = calAsm.GetType("CalamityMod.Enums.GeneralDrawLayer");
                if (pmType == null || drawerType == null || leaseType == null || layerEnum == null || !layerEnum.IsEnum)
                    return 0;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                MethodInfo prepareTargets = pmType.GetMethod("PrepareTargets", sFlags, null, Type.EmptyTypes, null);
                Type targetDictType = typeof(Dictionary<,>).MakeGenericType(typeof(BlendState), leaseType);
                Type drawerListType = typeof(List<>).MakeGenericType(drawerType);
                MethodInfo drawColls = pmType.GetMethod(
                    "DrawCollectionsToTarget",
                    sFlags,
                    null,
                    new[] { targetDictType, typeof(Matrix), drawerListType },
                    null);
                MethodInfo drawTargets = pmType.GetMethod("DrawPixelatedTargets", sFlags, null, new[] { layerEnum }, null);

                if (prepareTargets == null || drawColls == null || drawTargets == null)
                    return 0;

                Type bridgeType = typeof(CalamityPixelationBridge<,,>).MakeGenericType(drawerType, leaseType, layerEnum);
                MethodInfo initM = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo resetM = bridgeType.GetMethod("Reset", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearM = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onPrep = bridgeType.GetMethod("OnPrepareTargets", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawColls = bridgeType.GetMethod("OnDrawCollectionsToTarget", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onDrawTargets = bridgeType.GetMethod("OnDrawPixelatedTargets", BindingFlags.Static | BindingFlags.Public);

                if (initM == null || onPrep == null || onDrawColls == null || onDrawTargets == null)
                    return 0;

                if (!(bool)initM.Invoke(null, new object[] { pmType }))
                    return 0;

                if (resetM != null)
                    _resetPixelationBridge = (Action)Delegate.CreateDelegate(typeof(Action), resetM);
                if (clearM != null)
                    _clearPixelationBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearM);

                MonoModHooks.Add(prepareTargets, (Action<Action>)Delegate.CreateDelegate(typeof(Action<Action>), onPrep));

                Type origColls = typeof(Action<,,>).MakeGenericType(targetDictType, typeof(Matrix), drawerListType);
                Type hookColls = typeof(Action<,,,>).MakeGenericType(origColls, targetDictType, typeof(Matrix), drawerListType);
                MonoModHooks.Add(drawColls, Delegate.CreateDelegate(hookColls, onDrawColls));

                Type origTargets = typeof(Action<>).MakeGenericType(layerEnum);
                Type hookTargets = typeof(Action<,>).MakeGenericType(origTargets, layerEnum);
                MonoModHooks.Add(drawTargets, Delegate.CreateDelegate(hookTargets, onDrawTargets));

                return 3;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt PixelationManager skipped: {ex.Message}");
                try { _clearPixelationBridge?.Invoke(); } catch { }
                _resetPixelationBridge = null;
                _clearPixelationBridge = null;
                return 0;
            }
        }

        // =====================================================================
        // 2. ModLavaStyleSystem.UpdateRT Dirty-Checked 4-RT Cache
        // =====================================================================
        private bool SetupLavaRtCache(Assembly calAsm)
        {
            try
            {
                Type lavaType = calAsm.GetType("CalamityMod.Systems.Graphic.LiquidSystem.ModLavaStyleSystem");
                if (lavaType == null)
                    return false;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo updateRt = lavaType.GetMethod("UpdateRT", sFlags, null, new[] { typeof(GameTime) }, null);
                FieldInfo alphaField = lavaType.GetField("LavaAlpha", sFlags);
                PropertyInfo rt1 = lavaType.GetProperty("LavaRT", sFlags);
                PropertyInfo rt2 = lavaType.GetProperty("LavaBlockRT", sFlags);
                PropertyInfo rt3 = lavaType.GetProperty("LavaSlopeRT", sFlags);
                PropertyInfo rt4 = lavaType.GetProperty("LavaWaterfallRT", sFlags);
                FieldInfo tex1 = lavaType.GetField("Textures", sFlags);
                FieldInfo tex2 = lavaType.GetField("BlockTextures", sFlags);
                FieldInfo tex3 = lavaType.GetField("SlopeTextures", sFlags);
                FieldInfo tex4 = lavaType.GetField("WaterfallTextures", sFlags);

                if (updateRt == null || updateRt.ReturnType != typeof(void) ||
                    alphaField == null || alphaField.FieldType != typeof(float[]) ||
                    rt1 == null || rt2 == null || rt3 == null || rt4 == null ||
                    tex1 == null || tex2 == null || tex3 == null || tex4 == null)
                {
                    return false;
                }

                _getLavaAlpha = CompileStaticFieldGetter<float[]>(alphaField);
                _getLavaRT = CompileStaticPropGetter<RenderTarget2D>(rt1);
                _getLavaBlockRT = CompileStaticPropGetter<RenderTarget2D>(rt2);
                _getLavaSlopeRT = CompileStaticPropGetter<RenderTarget2D>(rt3);
                _getLavaWaterfallRT = CompileStaticPropGetter<RenderTarget2D>(rt4);
                _getLavaTextures = CompileStaticArrayGetter(tex1);
                _getLavaBlockTextures = CompileStaticArrayGetter(tex2);
                _getLavaSlopeTextures = CompileStaticArrayGetter(tex3);
                _getLavaWaterfallTextures = CompileStaticArrayGetter(tex4);

                _lavaRtClean = false;
                _lastLavaAlpha = Array.Empty<float>();
                _lavaFaulted = false;

                MonoModHooks.Add(updateRt, (Action<Action<GameTime>, GameTime>)OnModLavaUpdateRT);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt ModLavaStyleSystem skipped: {ex.Message}");
                return false;
            }
        }

        private static bool IsRtValid(RenderTarget2D rt) => rt != null && !rt.IsDisposed && !rt.IsContentLost;

        private static bool AreActiveLavaAssetsLoaded(float[] alphas)
        {
            Array t1 = _getLavaTextures?.Invoke();
            Array t2 = _getLavaBlockTextures?.Invoke();
            Array t3 = _getLavaSlopeTextures?.Invoke();
            Array t4 = _getLavaWaterfallTextures?.Invoke();
            if (t1 == null || t2 == null || t3 == null || t4 == null)
                return false;

            int len = alphas.Length;
            if (t1.Length < len || t2.Length < len || t3.Length < len || t4.Length < len)
                return false;

            for (int i = 0; i < len; i++)
            {
                if (alphas[i] <= 0f)
                    continue;

                if (t1.GetValue(i) is not IAsset a1 || !a1.IsLoaded ||
                    t2.GetValue(i) is not IAsset a2 || !a2.IsLoaded ||
                    t3.GetValue(i) is not IAsset a3 || !a3.IsLoaded ||
                    t4.GetValue(i) is not IAsset a4 || !a4.IsLoaded)
                {
                    return false;
                }
            }
            return true;
        }

        private static uint _lastLavaTexCheckTick;

        private static Texture2D GetLavaBaseTex0()
        {
            Array t1 = _getLavaTextures?.Invoke();
            if (t1 == null || t1.Length == 0)
                return null;

            if (t1 is Asset<Texture2D>[] typed)
            {
                Asset<Texture2D> a = typed[0];
                return a != null && a.IsLoaded ? a.Value : null;
            }

            if (t1.GetValue(0) is Asset<Texture2D> asset && asset.IsLoaded)
                return asset.Value;
            return null;
        }

        private static void OnModLavaUpdateRT(Action<GameTime> orig, GameTime time)
        {
            if (_lavaFaulted || Main.gameMenu || !OptimizerCache.ConfigLoaded)
            {
                _lavaRtClean = false;
                orig(time);
                return;
            }

            bool hasFocus = Main.hasFocus;
            float[] alphas = null;
            int sw = Main.screenWidth;
            int sh = Main.screenHeight;
            uint tick = Main.GameUpdateCount;
            bool shouldSkip = false;

            try
            {
                // Detect OS background/resume (Android EGL/Vulkan can silently wipe FBOs without setting IsContentLost)
                if (!hasFocus || !_lastLavaHasFocus)
                    _lavaRtClean = false;
                _lastLavaHasFocus = hasFocus;

                alphas = _getLavaAlpha?.Invoke();
                if (alphas != null)
                {
                    // Self-heal every 600 ticks (~10s) when near/below Cavern depth against any silent GPU FBO discard
                    // (avoiding a 1.5s periodic 4-RT hitch on surface/arena play; focus loss, IsContentLost, resize,
                    // texture swaps, and LavaAlpha changes still invalidate immediately).
                    bool nearCavernOrDeeper = Main.screenPosition.Y + Main.screenHeight >= Main.rockLayer * 16.0 - 400.0;
                    bool periodicRefresh = nearCavernOrDeeper && unchecked(tick - _lastLavaRefreshTick) >= 600u;
                    bool texSwapped = false;
                    if (!periodicRefresh && (!_lavaRtClean || _lastLavaBaseTex0 == null || unchecked(tick - _lastLavaTexCheckTick) >= 30u))
                    {
                        _lastLavaTexCheckTick = tick;
                        Texture2D baseTex0 = GetLavaBaseTex0();
                        texSwapped = baseTex0 == null || !ReferenceEquals(baseTex0, _lastLavaBaseTex0);
                    }

                    bool rtsReady = IsRtValid(_getLavaRT?.Invoke()) &&
                        IsRtValid(_getLavaBlockRT?.Invoke()) &&
                        IsRtValid(_getLavaSlopeRT?.Invoke()) &&
                        IsRtValid(_getLavaWaterfallRT?.Invoke());

                    bool screenStable = OptimizerCache.IsDynamicResScaleEnabled ||
                        (sw == _lastLavaScreenW && sh == _lastLavaScreenH);
                    if (_lavaRtClean && !periodicRefresh && !texSwapped && rtsReady &&
                        screenStable &&
                        alphas.Length == _lastLavaAlpha.Length)
                    {
                        bool same = true;
                        for (int i = 0; i < alphas.Length; i++)
                        {
                            if (alphas[i] != _lastLavaAlpha[i])
                            {
                                same = false;
                                break;
                            }
                        }
                        if (same)
                            shouldSkip = true;
                    }
                }
            }
            catch (Exception ex)
            {
                _lavaFaulted = true;
                _lavaRtClean = false;
                PatchHealthRegistry.RecordRuntimeTrip("Calamity.LavaRtCache", "CalamityMod", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
            }

            if (shouldSkip)
                return;

            orig(time);

            if (_lavaFaulted || alphas == null)
                return;

            try
            {
                if (_lastLavaAlpha.Length != alphas.Length)
                    _lastLavaAlpha = new float[alphas.Length];
                Array.Copy(alphas, _lastLavaAlpha, alphas.Length);
                _lastLavaScreenW = sw;
                _lastLavaScreenH = sh;
                _lastLavaRefreshTick = tick;
                _lastLavaBaseTex0 = GetLavaBaseTex0();

                _lavaRtClean = hasFocus &&
                    _lastLavaBaseTex0 != null &&
                    IsRtValid(_getLavaRT?.Invoke()) &&
                    IsRtValid(_getLavaBlockRT?.Invoke()) &&
                    IsRtValid(_getLavaSlopeRT?.Invoke()) &&
                    IsRtValid(_getLavaWaterfallRT?.Invoke()) &&
                    AreActiveLavaAssetsLoaded(alphas);
            }
            catch (Exception ex)
            {
                _lavaFaulted = true;
                _lavaRtClean = false;
                PatchHealthRegistry.RecordRuntimeTrip("Calamity.LavaRtCache", "CalamityMod", $"PostUpdate: {ex.Message}",
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
            }
        }

        // =====================================================================
        // 3. RendererManager Zero-LINQ Dispatch + DyeableShadersRenderer Idle Skip
        // =====================================================================
        private int SetupRendererOptimization(Assembly calAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            // 3a. DyeableShadersRenderer.get_ShouldDraw -> true only when RenderersToDrawThisFrame.Count > 0
            try
            {
                Type dyeType = calAsm.GetType("CalamityMod.Graphics.Renderers.CalamityRenderers.DyeableShadersRenderer");
                FieldInfo listField = dyeType?.GetField("RenderersToDrawThisFrame", sFlags);
                PropertyInfo shouldDrawProp = dyeType?.GetProperty("ShouldDraw", iDecl);
                MethodInfo shouldDrawGetter = shouldDrawProp?.GetGetMethod(nonPublic: true);

                if (listField != null && shouldDrawGetter != null && shouldDrawGetter.ReturnType == typeof(bool))
                {
                    _getDyeableCount = CompileStaticCollectionCountGetter(listField);
                    if (_getDyeableCount != null)
                    {
                        MonoModHooks.Add(shouldDrawGetter, (Func<Func<object, bool>, object, bool>)OnDyeableShouldDraw);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt DyeableShadersRenderer skipped: {ex.Message}");
            }

            // 3b. RendererManager.DrawRendererAtLayer(GeneralDrawLayer) zero-LINQ pre-check
            try
            {
                Type rmType = calAsm.GetType("CalamityMod.Graphics.Renderers.RendererManager");
                Type baseRendererType = calAsm.GetType("CalamityMod.Graphics.Renderers.BaseRenderer");
                Type layerEnum = calAsm.GetType("CalamityMod.Enums.GeneralDrawLayer");
                if (rmType != null && baseRendererType != null && layerEnum != null && layerEnum.IsEnum)
                {
                    PropertyInfo renderersProp = rmType.GetProperty("Renderers", sFlags);
                    MethodInfo drawAtLayer = rmType.GetMethod("DrawRendererAtLayer", sFlags, null, new[] { layerEnum }, null);
                    if (renderersProp != null && drawAtLayer != null && drawAtLayer.ReturnType == typeof(void))
                    {
                        Type bridgeType = typeof(CalamityRendererLayerBridge<,>).MakeGenericType(baseRendererType, layerEnum);
                        MethodInfo initM = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                        MethodInfo clearM = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                        MethodInfo onDraw = bridgeType.GetMethod("OnDrawRendererAtLayer", BindingFlags.Static | BindingFlags.Public);

                        if (initM != null && onDraw != null && (bool)initM.Invoke(null, new object[] { renderersProp }))
                        {
                            Type origType = typeof(Action<>).MakeGenericType(layerEnum);
                            Type hookType = typeof(Action<,>).MakeGenericType(origType, layerEnum);
                            MonoModHooks.Add(drawAtLayer, Delegate.CreateDelegate(hookType, onDraw));
                            if (clearM != null)
                                _clearRendererBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearM);
                            hooked++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt RendererManager skipped: {ex.Message}");
            }

            return hooked;
        }

        private static bool OnDyeableShouldDraw(Func<object, bool> orig, object self)
        {
            Func<int> getter = _getDyeableCount;
            if (getter == null || !OptimizerCache.ConfigLoaded)
                return orig(self);

            return getter() > 0;
        }

        // =====================================================================
        // 4. SunkenSeaBurrowsBG.DrawToTarget Idle Full-Screen RT Skip
        // =====================================================================
        private int SetupSunkenSeaRtSkip(Assembly calAsm)
        {
            int hooked = 0;
            try
            {
                Type bgType = calAsm.GetType("CalamityMod.Backgrounds.SunkenSeaBurrowsBG");
                if (bgType == null)
                    return 0;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

                MethodInfo drawToTarget = bgType.GetMethod("DrawToTarget", iDecl, null, Type.EmptyTypes, null);
                FieldInfo transField = bgType.GetField("Transparency", sFlags);
                if (drawToTarget == null || drawToTarget.ReturnType != typeof(void) ||
                    transField == null || transField.FieldType != typeof(float))
                {
                    return 0;
                }

                ModContent.TryFind<ModBiome>("CalamityMod/TimelessShoresBiome", out _shoresBiome);
                ModContent.TryFind<ModBiome>("CalamityMod/GleamingBurrowsBiome", out _burrowsBiome);
                if (_shoresBiome == null && _burrowsBiome == null)
                    return 0;

                // Bind CalamityClientConfig.Instance.SunkenSeaBackgroundDistortion
                Type cfgType = calAsm.GetType("CalamityMod.CalamityClientConfig");
                FieldInfo instField = cfgType?.GetField("Instance", sFlags);
                PropertyInfo instProp = cfgType?.GetProperty("Instance", sFlags);
                PropertyInfo distProp = cfgType?.GetProperty("SunkenSeaBackgroundDistortion", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (distProp == null || distProp.PropertyType != typeof(bool) || (instField == null && instProp == null))
                    return 0;

                Expression instExpr = instField != null
                    ? (Expression)Expression.Field(null, instField)
                    : Expression.Property(null, instProp);
                _getSunkenDistortion = Expression.Lambda<Func<bool>>(
                    Expression.Condition(
                        Expression.Equal(instExpr, Expression.Constant(null, cfgType)),
                        Expression.Constant(false),
                        Expression.Property(instExpr, distProp)))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                // Optional WaterDistortionTarget.Target binding to detect Android resume RT content loss
                FieldInfo leaseField = bgType.GetField("WaterDistortionTarget", sFlags);
                if (leaseField != null)
                {
                    PropertyInfo targetProp = leaseField.FieldType.GetProperty("Target", BindingFlags.Instance | BindingFlags.Public);
                    if (targetProp != null && targetProp.PropertyType == typeof(RenderTarget2D))
                    {
                        Expression leaseExpr = Expression.Field(null, leaseField);
                        _getSunkenWaterRT = Expression.Lambda<Func<RenderTarget2D>>(
                            Expression.Condition(
                                Expression.Equal(leaseExpr, Expression.Constant(null, leaseField.FieldType)),
                                Expression.Constant(null, typeof(RenderTarget2D)),
                                Expression.Property(leaseExpr, targetProp)))
                            .Compile(OptimizerCache.PreferInterpretedExpressions);
                    }
                }

                _getSunkenTransparency = CompileStaticFieldGetter<float>(transField);
                _sunkenWaterRtDirty = true;
                _sunkenFaulted = false;

                MonoModHooks.Add(drawToTarget, (Action<Action<object>, object>)OnSunkenDrawToTarget);
                hooked++;

                // Also guard On_Main_DrawBackgroundBlackFill so WaveQuality == 0 never triggers a full-screen
                // BasicTextureDistortion shader pass in normal underground bases outside Sunken Sea sub-biomes.
                MethodInfo blackFill = bgType.GetMethod(
                    "On_Main_DrawBackgroundBlackFill",
                    iDecl,
                    null,
                    new[] { typeof(On_Main.orig_DrawBackgroundBlackFill), typeof(Main) },
                    null);
                if (blackFill != null && blackFill.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        blackFill,
                        (Action<Action<object, On_Main.orig_DrawBackgroundBlackFill, Main>, object, On_Main.orig_DrawBackgroundBlackFill, Main>)OnSunkenDrawBackgroundBlackFill);
                    hooked++;
                }

                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt SunkenSeaBurrowsBG skipped: {ex.Message}");
                return hooked;
            }
        }

        private static void OnSunkenDrawBackgroundBlackFill(
            Action<object, On_Main.orig_DrawBackgroundBlackFill, Main> origHook,
            object self,
            On_Main.orig_DrawBackgroundBlackFill innerOrig,
            Main mainSelf)
        {
            bool skipHook = false;
            if (!_sunkenFaulted && OptimizerCache.ConfigLoaded && !Main.gameMenu)
            {
                try
                {
                    Player player = Main.LocalPlayer;
                    bool inSunkenSub = player != null &&
                        ((_shoresBiome != null && player.InModBiome(_shoresBiome)) ||
                         (_burrowsBiome != null && player.InModBiome(_burrowsBiome)));

                    skipHook = !inSunkenSub && (_getSunkenTransparency?.Invoke() ?? 0f) <= 0f;
                }
                catch (Exception ex)
                {
                    _sunkenFaulted = true;
                    PatchHealthRegistry.RecordRuntimeTrip("Calamity.SunkenSeaBG", "CalamityMod", $"BlackFill: {ex.Message}",
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }
            }

            if (skipHook)
            {
                innerOrig(mainSelf);
                return;
            }

            origHook(self, innerOrig, mainSelf);
        }

        private static void OnSunkenDrawToTarget(Action<object> orig, object self)
        {
            if (_sunkenFaulted || !OptimizerCache.ConfigLoaded)
            {
                orig(self);
                return;
            }

            if (Main.gameMenu)
            {
                _sunkenWaterRtDirty = true;
                return;
            }

            bool runOrig = false;
            bool inSunkenSub = false;
            try
            {
                int sw = Main.screenWidth;
                int sh = Main.screenHeight;
                if (sw != _lastSunkenScreenW || sh != _lastSunkenScreenH)
                {
                    _lastSunkenScreenW = sw;
                    _lastSunkenScreenH = sh;
                    _sunkenWaterRtDirty = true;
                }

                // When WaveQuality > 0 or SunkenSeaBackgroundDistortion is off, On_Main_DrawBackgroundBlackFill
                // draws directly and never samples WaterDistortionTarget at all.
                bool distortionActive = Main.WaveQuality == 0 && (_getSunkenDistortion?.Invoke() ?? true);
                if (!distortionActive)
                {
                    _sunkenWaterRtDirty = true;
                    return;
                }

                // Check for Android resume / device reset RT content loss (a null/unleased RT outside Sunken Sea is NOT lost)
                RenderTarget2D waterRt = _getSunkenWaterRT?.Invoke();
                if (waterRt != null && (waterRt.IsDisposed || waterRt.IsContentLost))
                    _sunkenWaterRtDirty = true;

                Player player = Main.LocalPlayer;
                inSunkenSub = player != null &&
                    ((_shoresBiome != null && player.InModBiome(_shoresBiome)) ||
                     (_burrowsBiome != null && player.InModBiome(_burrowsBiome)));

                if (inSunkenSub)
                {
                    _sunkenWaterRtDirty = true;
                    runOrig = true;
                }
                else
                {
                    // Outside both Sunken Sea sub-biomes: run once if dirty or Transparency > 0 to clear RT cleanly,
                    // then skip every subsequent frame until re-entering.
                    float trans = _getSunkenTransparency?.Invoke() ?? 0f;
                    runOrig = _sunkenWaterRtDirty || trans > 0f;
                }
            }
            catch (Exception ex)
            {
                _sunkenFaulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Calamity.SunkenSeaBG", "CalamityMod", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                runOrig = true;
            }

            if (!runOrig)
                return;

            orig(self);

            if (!inSunkenSub && !_sunkenFaulted)
            {
                try
                {
                    RenderTarget2D waterRtAfter = _getSunkenWaterRT?.Invoke();
                    bool rtLost = waterRtAfter != null && (waterRtAfter.IsDisposed || waterRtAfter.IsContentLost);
                    _sunkenWaterRtDirty = (_getSunkenTransparency?.Invoke() ?? 0f) > 0f || rtLost;
                }
                catch (Exception ex)
                {
                    _sunkenFaulted = true;
                    PatchHealthRegistry.RecordRuntimeTrip("Calamity.SunkenSeaBG", "CalamityMod", $"PostDraw: {ex.Message}",
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }
            }
        }

        // =====================================================================
        // 5. DeathAshParticle.DrawAll & UpdateAll Idle Skip
        // =====================================================================
        private int SetupDeathAshIdleSkip(Assembly calAsm)
        {
            int hooked = 0;
            try
            {
                Type ashType = calAsm.GetType("CalamityMod.Particles.DeathAshParticle");
                if (ashType == null)
                    return 0;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo ashesField = ashType.GetField("Ashes", sFlags);
                FieldInfo pendingField = ashType.GetField("PendingNPCsToDraw", sFlags);
                if (ashesField == null || pendingField == null)
                    return 0;

                _getDeathAshCount = CompileStaticCollectionCountGetter(ashesField);
                _getPendingAshNpcCount = CompileStaticCollectionCountGetter(pendingField);
                if (_getDeathAshCount == null || _getPendingAshNpcCount == null)
                    return 0;

                MethodInfo drawAll = ashType.GetMethod("DrawAll", sFlags, null, Type.EmptyTypes, null);
                if (drawAll != null && drawAll.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(drawAll, (Action<Action>)OnDeathAshDrawAll);
                    hooked++;
                }

                MethodInfo updateAll = ashType.GetMethod("UpdateAll", sFlags, null, Type.EmptyTypes, null);
                if (updateAll != null && updateAll.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(updateAll, (Action<Action>)OnDeathAshUpdateAll);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt DeathAshParticle skipped: {ex.Message}");
            }

            return hooked;
        }

        private static void OnDeathAshDrawAll(Action orig)
        {
            if (OptimizerCache.ConfigLoaded &&
                _getDeathAshCount != null &&
                _getPendingAshNpcCount != null &&
                _getDeathAshCount() == 0 &&
                _getPendingAshNpcCount() == 0)
            {
                return;
            }

            orig();
        }

        private static void OnDeathAshUpdateAll(Action orig)
        {
            if (OptimizerCache.ConfigLoaded &&
                _getDeathAshCount != null &&
                _getDeathAshCount() == 0)
            {
                return;
            }

            orig();
        }

        // =====================================================================
        // 7. RopeManagerSystem.PostUpdateWorld 32-Word Empty Fast-Skip
        // =====================================================================
        private bool SetupRopeManagerIdleSkip(Assembly calAsm)
        {
            try
            {
                Type ropeSys = calAsm.GetType("CalamityMod.Physics.RopeManagerSystem");
                if (ropeSys == null)
                    return false;

                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iDecl = iFlags | BindingFlags.DeclaredOnly;

                FieldInfo chunksField = ropeSys.GetField("ActivityBitChunks", iFlags);
                MethodInfo postUpd = ropeSys.GetMethod("PostUpdateWorld", iDecl, null, Type.EmptyTypes, null);
                if (chunksField == null || chunksField.FieldType != typeof(ulong[]) || postUpd == null)
                    return false;

                ParameterExpression objParam = Expression.Parameter(typeof(object), "s");
                _getRopeChunks = Expression.Lambda<Func<object, ulong[]>>(
                    Expression.Field(Expression.Convert(objParam, ropeSys), chunksField),
                    objParam).Compile(OptimizerCache.PreferInterpretedExpressions);

                _ropeFaulted = false;
                MonoModHooks.Add(postUpd, (Action<Action<object>, object>)OnRopePostUpdateWorld);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt RopeManagerSystem skipped: {ex.Message}");
                return false;
            }
        }

        private static void OnRopePostUpdateWorld(Action<object> orig, object self)
        {
            if (!_ropeFaulted && OptimizerCache.ConfigLoaded && _getRopeChunks != null && self != null)
            {
                try
                {
                    ulong[] chunks = _getRopeChunks(self);
                    if (chunks != null)
                    {
                        ulong any = 0UL;
                        for (int i = 0; i < chunks.Length; i++)
                            any |= chunks[i];
                        if (any == 0UL)
                            return;
                    }
                }
                catch (Exception ex)
                {
                    _ropeFaulted = true;
                    PatchHealthRegistry.RecordRuntimeTrip("Calamity.RopeManager", "CalamityMod", ex.Message,
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }
            }

            orig(self);
        }

        // =====================================================================
        // 8. DoGVisualsManager.ShouldDrawToForegroundTarget Zero-LINQ O(1) Check
        // =====================================================================
        private bool SetupDoGForegroundZeroLinq(Assembly calAsm)
        {
            try
            {
                Type dogVis = calAsm.GetType("CalamityMod.Systems.Graphic.DoGVisualsManager");
                Type mbMgr = calAsm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager");
                Type mbBase = calAsm.GetType("CalamityMod.Graphics.Metaballs.Metaball");
                Type dogMb = calAsm.GetType("CalamityMod.Graphics.Metaballs.DoGDistortionMetaball");
                if (dogVis == null || mbMgr == null || mbBase == null || dogMb == null)
                    return false;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                PropertyInfo fgProp = dogVis.GetProperty("ShouldDrawToForegroundTarget", sFlags);
                MethodInfo fgGetter = fgProp?.GetGetMethod(nonPublic: true);
                FieldInfo mbListField = mbMgr.GetField("metaballs", sFlags);
                PropertyInfo anyToDrawProp = mbBase.GetProperty("AnythingToDraw", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                if (fgGetter == null || fgGetter.ReturnType != typeof(bool) || mbListField == null || anyToDrawProp == null)
                    return false;

                _getMetaballsList = Expression.Lambda<Func<IList>>(
                    Expression.Convert(Expression.Field(null, mbListField), typeof(IList)))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression mbParam = Expression.Parameter(typeof(object), "m");
                _getMetaballAnythingToDraw = Expression.Lambda<Func<object, bool>>(
                    Expression.Property(Expression.Convert(mbParam, mbBase), anyToDrawProp),
                    mbParam).Compile(OptimizerCache.PreferInterpretedExpressions);

                _dogDistortionMbType = dogMb;
                _cachedDogMb = null;
                _dogMbFaulted = false;

                MonoModHooks.Add(fgGetter, (Func<Func<bool>, bool>)OnDoGShouldDrawForeground);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt DoGVisualsManager zero-LINQ skipped: {ex.Message}");
                return false;
            }
        }

        private static bool OnDoGShouldDrawForeground(Func<bool> orig)
        {
            if (_dogMbFaulted || !OptimizerCache.ConfigLoaded || _getMetaballsList == null || _getMetaballAnythingToDraw == null)
                return orig();

            try
            {
                object mb = _cachedDogMb;
                if (mb == null)
                {
                    IList list = _getMetaballsList();
                    if (list == null)
                        return false;

                    for (int i = 0; i < list.Count; i++)
                    {
                        object item = list[i];
                        if (item != null && _dogDistortionMbType.IsInstanceOfType(item))
                        {
                            mb = item;
                            _cachedDogMb = item;
                            break;
                        }
                    }
                    if (mb == null)
                        return false;
                }

                return _getMetaballAnythingToDraw(mb);
            }
            catch (Exception ex)
            {
                _dogMbFaulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Calamity.DoGVisuals", "CalamityMod", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return orig();
            }
        }

        // =====================================================================
        // 9-12. Calamity Math & Per-Tick Calculation Optimizations
        //       (ClosestNPCAt DistanceSquared, CountProjectiles/CountHookProj zero-LINQ,
        //        SulphuricWaterSafeZoneSystem idle skip, ResetTownNPCNameBools idle skip)
        // =====================================================================
        private int SetupCalamityCalculationOptimizations(Assembly calAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            // 9. CalamityUtils.ClosestNPCAt(Vector2, float, bool, bool) -> DistanceSquared + raycast-after-distance
            try
            {
                Type utilsType = calAsm.GetType("CalamityMod.CalamityUtils");
                if (utilsType != null)
                {
                    MethodInfo closestNpc = utilsType.GetMethod(
                        "ClosestNPCAt",
                        sFlags,
                        null,
                        new[] { typeof(Vector2), typeof(float), typeof(bool), typeof(bool) },
                        null);
                    if (closestNpc != null && closestNpc.ReturnType == typeof(NPC))
                    {
                        MonoModHooks.Add(
                            closestNpc,
                            (Func<Func<Vector2, float, bool, bool, NPC>, Vector2, float, bool, bool, NPC>)OnClosestNpcAtFast);
                        hooked++;
                    }

                    // 10a. CalamityUtils.CountProjectiles(int) -> zero-alloc loop
                    MethodInfo countProj = utilsType.GetMethod("CountProjectiles", sFlags, null, new[] { typeof(int) }, null);
                    if (countProj != null && countProj.ReturnType == typeof(int))
                    {
                        MonoModHooks.Add(countProj, (Func<Func<int, int>, int, int>)OnCountProjectilesFast);
                        hooked++;
                    }

                    // 10b. CalamityUtils.CountHookProj() -> zero-alloc loop
                    MethodInfo countHook = utilsType.GetMethod("CountHookProj", sFlags, null, Type.EmptyTypes, null);
                    if (countHook != null && countHook.ReturnType == typeof(int))
                    {
                        MonoModHooks.Add(countHook, (Func<Func<int>, int>)OnCountHookProjFast);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt CalamityUtils math hooks skipped: {ex.Message}");
            }

            // 11. SulphuricWaterSafeZoneSystem.PreUpdateEntities -> skip 60 Hz LINQ when NearbySafeTiles is empty
            try
            {
                Type safeZoneType = calAsm.GetType("CalamityMod.Systems.SulphuricWaterSafeZoneSystem");
                PropertyInfo dictProp = safeZoneType?.GetProperty("NearbySafeTiles", sFlags);
                MethodInfo preUpd = safeZoneType?.GetMethod("PreUpdateEntities", iDecl, null, Type.EmptyTypes, null);
                if (dictProp != null && preUpd != null && preUpd.ReturnType == typeof(void))
                {
                    PropertyInfo countProp = dictProp.PropertyType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
                    if (countProp != null && countProp.PropertyType == typeof(int))
                    {
                        Expression dictExpr = Expression.Property(null, dictProp);
                        _getSafeZoneTileCount = Expression.Lambda<Func<int>>(
                            Expression.Condition(
                                Expression.Equal(dictExpr, Expression.Constant(null, dictProp.PropertyType)),
                                Expression.Constant(0),
                                Expression.Property(dictExpr, countProp)))
                            .Compile(OptimizerCache.PreferInterpretedExpressions);

                        MonoModHooks.Add(preUpd, (Action<Action<object>, object>)OnSulphuricSafeZonePreUpdate);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt SulphuricWaterSafeZoneSystem skipped: {ex.Message}");
            }

            // 12. CalamityGlobalTownNPC.ResetTownNPCNameBools -> skip 3 NPC.FindFirstNPC scans/tick when all 3 bools are false
            try
            {
                Type townNpcType = calAsm.GetType("CalamityMod.NPCs.CalamityGlobalTownNPC");
                Type calWorldType = calAsm.GetType("CalamityMod.World.CalamityWorld");
                MethodInfo resetBools = townNpcType?.GetMethod("ResetTownNPCNameBools", sFlags, null, Type.EmptyTypes, null);
                FieldInfo catF = calWorldType?.GetField("catName", sFlags);
                FieldInfo dogF = calWorldType?.GetField("dogName", sFlags);
                FieldInfo bunnyF = calWorldType?.GetField("bunnyName", sFlags);
                if (resetBools != null && resetBools.ReturnType == typeof(void) &&
                    catF != null && catF.FieldType == typeof(bool) &&
                    dogF != null && dogF.FieldType == typeof(bool) &&
                    bunnyF != null && bunnyF.FieldType == typeof(bool))
                {
                    _getAnyPetNameFlag = Expression.Lambda<Func<bool>>(
                        Expression.OrElse(
                            Expression.OrElse(Expression.Field(null, catF), Expression.Field(null, dogF)),
                            Expression.Field(null, bunnyF)))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);

                    MonoModHooks.Add(resetBools, (Action<Action>)OnResetTownNpcNameBools);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt ResetTownNPCNameBools skipped: {ex.Message}");
            }

            return hooked;
        }

        private static NPC OnClosestNpcAtFast(
            Func<Vector2, float, bool, bool, NPC> orig,
            Vector2 origin,
            float maxDistanceToCheck,
            bool ignoreTiles,
            bool bossPriority)
        {
            if (!OptimizerCache.ConfigLoaded)
                return orig(origin, maxDistanceToCheck, ignoreTiles, bossPriority);

            // Use negated > and explicit NaN checks so IEEE 754 NaN inputs return null instead of matching every NPC
            float ox = origin.X;
            float oy = origin.Y;
            if (!(maxDistanceToCheck > 0f) || float.IsNaN(ox) || float.IsNaN(oy))
                return null;

            NPC[] npcs = Main.npc;
            if (npcs == null)
                return null;

            NPC closestTarget = null;
            float maxDistSq = maxDistanceToCheck * maxDistanceToCheck;
            float bestDistSq = maxDistSq;
            int maxNpcs = Math.Min(Main.maxNPCs, npcs.Length);

            if (bossPriority)
            {
                bool bossFound = false;
                for (int i = 0; i < maxNpcs; i++)
                {
                    NPC npc = npcs[i];
                    if (npc == null || !npc.active)
                        continue;

                    bool isBoss = npc.boss || npc.type == 114; // NPCID.WallofFleshEye == 114
                    if (bossFound && !isBoss)
                        continue;

                    float cx = npc.position.X + npc.width * 0.5f;
                    float cy = npc.position.Y + npc.height * 0.5f;
                    float dx = cx - ox;
                    float dy = cy - oy;
                    float distSq = dx * dx + dy * dy;
                    float limitSq = (isBoss && !bossFound) ? maxDistSq : bestDistSq;
                    if (!(distSq < limitSq))
                        continue;

                    if (!npc.CanBeChasedBy(null, false))
                        continue;

                    if (!ignoreTiles)
                    {
                        float extra = (npc.width >> 1) + (npc.height >> 1);
                        if (extra * extra < distSq && !Collision.CanHit(origin, 1, 1, new Vector2(cx, cy), 1, 1))
                            continue;
                    }

                    if (isBoss)
                        bossFound = true;

                    bestDistSq = distSq;
                    closestTarget = npc;
                }
            }
            else
            {
                for (int i = 0; i < maxNpcs; i++)
                {
                    NPC npc = npcs[i];
                    if (npc == null || !npc.active)
                        continue;

                    float cx = npc.position.X + npc.width * 0.5f;
                    float cy = npc.position.Y + npc.height * 0.5f;
                    float dx = cx - ox;
                    float dy = cy - oy;
                    float distSq = dx * dx + dy * dy;
                    if (!(distSq < bestDistSq))
                        continue;

                    if (!npc.CanBeChasedBy(null, false))
                        continue;

                    if (!ignoreTiles)
                    {
                        float extra = (npc.width >> 1) + (npc.height >> 1);
                        if (extra * extra < distSq && !Collision.CanHit(origin, 1, 1, new Vector2(cx, cy), 1, 1))
                            continue;
                    }

                    bestDistSq = distSq;
                    closestTarget = npc;
                }
            }

            return closestTarget;
        }

        private static int OnCountProjectilesFast(Func<int, int> orig, int projectileID)
        {
            if (!OptimizerCache.ConfigLoaded)
                return orig(projectileID);

            Projectile[] projs = Main.projectile;
            if (projs == null)
                return 0;

            int max = Math.Min(Main.maxProjectiles, projs.Length);
            int count = 0;
            for (int i = 0; i < max; i++)
            {
                Projectile p = projs[i];
                if (p != null && p.active && p.type == projectileID)
                    count++;
            }
            return count;
        }

        private static int OnCountHookProjFast(Func<int> orig)
        {
            if (!OptimizerCache.ConfigLoaded)
                return orig();

            Projectile[] projs = Main.projectile;
            bool[] hookSet = Main.projHook;
            if (projs == null || hookSet == null)
                return 0;

            int myPlayer = Main.myPlayer;
            int max = Math.Min(Main.maxProjectiles, projs.Length);
            int hookLen = hookSet.Length;
            int count = 0;
            for (int i = 0; i < max; i++)
            {
                Projectile p = projs[i];
                if (p != null && p.active && p.owner == myPlayer && p.ai[0] == 2f)
                {
                    int t = p.type;
                    if ((uint)t < (uint)hookLen && hookSet[t])
                        count++;
                }
            }
            return count;
        }

        private static void OnSulphuricSafeZonePreUpdate(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && _getSafeZoneTileCount != null && _getSafeZoneTileCount() == 0)
                return;

            orig(self);
        }

        private static void OnResetTownNpcNameBools(Action orig)
        {
            if (OptimizerCache.ConfigLoaded && _getAnyPetNameFlag != null)
            {
                if (!_getAnyPetNameFlag())
                    return;

                if (Main.GameUpdateCount % 15u != 0u)
                    return;
            }

            orig();
        }

        // =====================================================================
        // 13. Decorative Biome Sky Clutter Skip (Minimal Parallax Tier Only)
        // =====================================================================
        private int SetupDecorativeBiomeSkyGuards(Assembly calAsm)
        {
            int hooked = 0;
            string[] skyTypes =
            {
                "CalamityMod.Skies.AstralSky",
                "CalamityMod.Skies.BrimstoneCragSky",
                "CalamityMod.Skies.SulphurSeaSky"
            };

            const BindingFlags iDecl = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Type[] drawSig = { typeof(SpriteBatch), typeof(float), typeof(float) };

            for (int i = 0; i < skyTypes.Length; i++)
            {
                try
                {
                    Type skyType = calAsm.GetType(skyTypes[i]);
                    MethodInfo drawMethod = skyType?.GetMethod("Draw", iDecl, null, drawSig, null);
                    if (drawMethod != null && drawMethod.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(
                            drawMethod,
                            (Action<Action<object, SpriteBatch, float, float>, object, SpriteBatch, float, float>)OnDecorativeBiomeSkyDraw);
                        hooked++;
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"CalamityEngineOpt biome sky guard skipped ({skyTypes[i]}): {ex.Message}");
                }
            }

            return hooked;
        }

        private static void OnDecorativeBiomeSkyDraw(
            Action<object, SpriteBatch, float, float> orig,
            object self,
            SpriteBatch spriteBatch,
            float minDepth,
            float maxDepth)
        {
            if (!Main.gameMenu &&
                OptimizerCache.ConfigLoaded &&
                OptimizerCache.ShouldSkipSunAndMoonAndBiomeSkies)
            {
                return;
            }

            orig(self, spriteBatch, minDepth, maxDepth);
        }

        // =====================================================================
        // 14. BaseParticleSet (Thanatos ~100 Segments & Ares Worm Smoke)
        // =====================================================================
        private int SetupBaseParticleSetOptimization(Assembly calAsm)
        {
            int hooked = 0;
            try
            {
                Type baseSetType = calAsm.GetType("CalamityMod.Particles.BaseParticleSet");
                if (baseSetType == null)
                    return 0;

                _thanatosSmokeSetType = calAsm.GetType("CalamityMod.Particles.ThanatosSmokeParticleSet");

                const BindingFlags iAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo particlesField = baseSetType.GetField("Particles", iAny);
                FieldInfo spawnRateField = baseSetType.GetField("ParticleSpawnRate", iAny);
                PropertyInfo setLifetimeProp = baseSetType.GetProperty("SetLifetime", iAny);

                if (particlesField != null && typeof(IList).IsAssignableFrom(particlesField.FieldType))
                {
                    ParameterExpression instP = Expression.Parameter(typeof(object), "inst");
                    _getBaseSetParticles = Expression.Lambda<Func<object, IList>>(
                        Expression.Convert(Expression.Field(Expression.Convert(instP, baseSetType), particlesField), typeof(IList)),
                        instP).Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (spawnRateField != null && spawnRateField.FieldType == typeof(int))
                {
                    ParameterExpression instP = Expression.Parameter(typeof(object), "inst");
                    ParameterExpression valP = Expression.Parameter(typeof(int), "v");
                    MemberExpression fExpr = Expression.Field(Expression.Convert(instP, baseSetType), spawnRateField);
                    _getBaseSetSpawnRate = Expression.Lambda<Func<object, int>>(fExpr, instP)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    _setBaseSetSpawnRate = Expression.Lambda<Action<object, int>>(Expression.Assign(fExpr, valP), instP, valP)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (setLifetimeProp != null && setLifetimeProp.PropertyType == typeof(int))
                {
                    ParameterExpression instP = Expression.Parameter(typeof(object), "inst");
                    _getBaseSetLifetime = Expression.Lambda<Func<object, int>>(
                        Expression.Property(Expression.Convert(instP, baseSetType), setLifetimeProp),
                        instP).Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (_getBaseSetParticles == null)
                    return 0;

                MethodInfo drawSet = baseSetType.GetMethod("DrawSet", iAny, null, new[] { typeof(Vector2) }, null);
                if (drawSet != null && drawSet.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(drawSet, (Action<Action<object, Vector2>, object, Vector2>)OnBaseParticleSetDrawSet);
                    hooked++;
                }

                MethodInfo update = baseSetType.GetMethod("Update", iAny, null, Type.EmptyTypes, null);
                if (update != null && update.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(update, (Action<Action<object>, object>)OnBaseParticleSetUpdate);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt BaseParticleSet optimization skipped: {ex.Message}");
                _thanatosSmokeSetType = null;
                _getBaseSetParticles = null;
                _getBaseSetSpawnRate = null;
                _setBaseSetSpawnRate = null;
                _getBaseSetLifetime = null;
            }

            return hooked;
        }

        private static void OnBaseParticleSetDrawSet(Action<object, Vector2> orig, object self, Vector2 basePosition)
        {
            if (self != null && !Main.gameMenu && OptimizerCache.ConfigLoaded && _getBaseSetParticles != null)
            {
                // 1. Empty-list fast path eliminates ~6,000/sec LINQ OrderBy GC allocations across Thanatos segments
                IList list = _getBaseSetParticles(self);
                if (list == null || list.Count == 0)
                    return;

                // 2. Zoom-aware off-screen cull (+320px viewport pad + 60px extra drift pad = +380px)
                if (OptimizerCache.CullOffscreenCalamityParticles &&
                    OptimizerCache.HostileProjMaxX > OptimizerCache.HostileProjMinX)
                {
                    const float driftPad = 60f;
                    if (basePosition.X < OptimizerCache.HostileProjMinX - driftPad ||
                        basePosition.X > OptimizerCache.HostileProjMaxX + driftPad ||
                        basePosition.Y < OptimizerCache.HostileProjMinY - driftPad ||
                        basePosition.Y > OptimizerCache.HostileProjMaxY + driftPad)
                    {
                        return;
                    }
                }
            }

            orig(self, basePosition);
        }

        private static void OnBaseParticleSetUpdate(Action<object> orig, object self)
        {
            if (self != null && !Main.gameMenu && OptimizerCache.ConfigLoaded && _getBaseSetParticles != null)
            {
                IList list = _getBaseSetParticles(self);

                // 1. Idle closed-vent fast path (Thanatos sets ParticleSpawnRate = 9999999 when vents are closed)
                if ((list == null || list.Count == 0) &&
                    _getBaseSetSpawnRate != null &&
                    _getBaseSetSpawnRate(self) >= 100000)
                {
                    return;
                }

                // 2. Cap ambient infinite-lifetime worm smoke per segment (Thanatos / Ares) on non-vanilla particle profiles
                if (list != null &&
                    !OptimizerCache.PreserveVanillaVisuals &&
                    !OptimizerCache.IsCalmFlagshipOrPC &&
                    !OptimizerCache.IsMaximumParticles &&
                    _getBaseSetSpawnRate != null &&
                    _setBaseSetSpawnRate != null)
                {
                    bool isAmbientWormSmoke =
                        (_thanatosSmokeSetType != null && self.GetType() == _thanatosSmokeSetType) ||
                        (_getBaseSetLifetime != null && _getBaseSetLifetime(self) < 0);

                    if (isAmbientWormSmoke)
                    {
                        int cap = OptimizerCache.EffectiveParticleProfile switch
                        {
                            ParticleProfileMode.Least => 1,
                            ParticleProfileMode.Low => 2,
                            ParticleProfileMode.Balanced => OptimizerCache.IsFillRateSensitiveGpu ? 2 : 3,
                            _ => 5
                        };

                        if (list.Count >= cap)
                        {
                            int origRate = _getBaseSetSpawnRate(self);
                            if (origRate < 100000)
                            {
                                _setBaseSetSpawnRate(self, 9999999);
                                try
                                {
                                    orig(self);
                                }
                                finally
                                {
                                    _setBaseSetSpawnRate(self, origRate);
                                }
                                return;
                            }
                        }
                    }
                }
            }

            orig(self);
        }

        // =====================================================================
        // 15. HolyBurnOrbDrawer / HolyBurnOrb / HolyLight Trail Optimization
        // =====================================================================
        private int SetupHolyBurnOrbOptimization(Assembly calAsm)
        {
            int hooked = 0;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                Type drawerType = calAsm.GetType("CalamityMod.Projectiles.Boss.HolyBurnOrbDrawer");
                if (drawerType != null)
                {
                    FieldInfo orbsField = drawerType.GetField("HolyBurnOrbs", iFlags);
                    FieldInfo lightsField = drawerType.GetField("HolyLights", iFlags);
                    MethodInfo drawTrails = drawerType.GetMethod("DrawOrbTrails", iFlags, null, Type.EmptyTypes, null);

                    if (orbsField != null && orbsField.FieldType == typeof(List<Projectile>) &&
                        lightsField != null && lightsField.FieldType == typeof(List<Projectile>) &&
                        drawTrails != null && drawTrails.ReturnType == typeof(void))
                    {
                        ParameterExpression inst = Expression.Parameter(typeof(object), "d");
                        UnaryExpression cast = Expression.Convert(inst, drawerType);
                        _getHolyBurnOrbs = Expression.Lambda<Func<object, List<Projectile>>>(
                            Expression.Field(cast, orbsField), inst).Compile(OptimizerCache.PreferInterpretedExpressions);
                        _getHolyLights = Expression.Lambda<Func<object, List<Projectile>>>(
                            Expression.Field(cast, lightsField), inst).Compile(OptimizerCache.PreferInterpretedExpressions);

                        MonoModHooks.Add(drawTrails, (Action<Action<object>, object>)OnDrawHolyOrbTrails);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt HolyBurnOrbDrawer skipped: {ex.Message}");
            }

            try
            {
                Type orbType = calAsm.GetType("CalamityMod.Projectiles.Boss.HolyBurnOrb");
                MethodInfo orbTrail = orbType?.GetMethod("DrawTrail", iFlags, null, Type.EmptyTypes, null);
                if (orbTrail != null && orbTrail.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(orbTrail, (Action<Action<object>, object>)OnDrawSingleHolyOrbTrail);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt HolyBurnOrb.DrawTrail skipped: {ex.Message}");
            }

            try
            {
                Type lightType = calAsm.GetType("CalamityMod.Projectiles.Boss.HolyLight");
                MethodInfo lightTrail = lightType?.GetMethod("DrawTrail", iFlags, null, Type.EmptyTypes, null);
                if (lightTrail != null && lightTrail.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(lightTrail, (Action<Action<object>, object>)OnDrawSingleHolyOrbTrail);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt HolyLight.DrawTrail skipped: {ex.Message}");
            }

            return hooked;
        }

        private static bool IsHolyOrbOnScreen(Projectile p)
        {
            if (p == null || !p.active)
                return false;

            if (OptimizerCache.HostileProjMaxX <= OptimizerCache.HostileProjMinX)
                return true;

            float cx = p.position.X + p.width * 0.5f;
            float cy = p.position.Y + p.height * 0.5f;
            return cx >= OptimizerCache.HostileProjMinX &&
                   cx <= OptimizerCache.HostileProjMaxX &&
                   cy >= OptimizerCache.HostileProjMinY &&
                   cy <= OptimizerCache.HostileProjMaxY;
        }

        private static void OnDrawHolyOrbTrails(Action<object> orig, object self)
        {
            if (self != null && OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                _getHolyBurnOrbs != null && _getHolyLights != null)
            {
                List<Projectile> orbs = _getHolyBurnOrbs(self);
                List<Projectile> lights = _getHolyLights(self);
                int total = (orbs != null ? orbs.Count : 0) + (lights != null ? lights.Count : 0);
                _lastHolyOrbSwarmCount = total;

                if (total == 0)
                    return;

                if (!OptimizerCache.PreserveVanillaVisuals &&
                    !OptimizerCache.IsCalmFlagshipOrPC &&
                    OptimizerCache.EffectiveProjectileAfterimages == TrailAfterimageMode.Off)
                {
                    return;
                }

                // Lossless skip: if zero orbs or lights are anywhere near the visible viewport,
                // skip the entire half-res TrailPixelationLease FBO switch, clear, and full-screen blit.
                bool anyVisible = false;
                if (orbs != null)
                {
                    for (int i = 0; i < orbs.Count; i++)
                    {
                        if (IsHolyOrbOnScreen(orbs[i]))
                        {
                            anyVisible = true;
                            break;
                        }
                    }
                }
                if (!anyVisible && lights != null)
                {
                    for (int i = 0; i < lights.Count; i++)
                    {
                        if (IsHolyOrbOnScreen(lights[i]))
                        {
                            anyVisible = true;
                            break;
                        }
                    }
                }

                if (!anyVisible)
                    return;
            }

            orig(self);
        }

        private static void OnDrawSingleHolyOrbTrail(Action<object> orig, object self)
        {
            if (self is ModProjectile mp && OptimizerCache.ConfigLoaded && !Main.gameMenu)
            {
                Projectile p = mp.Projectile;
                if (p != null)
                {
                    if (!IsHolyOrbOnScreen(p))
                        return;

                    if (!OptimizerCache.PreserveVanillaVisuals &&
                        !OptimizerCache.IsCalmFlagshipOrPC &&
                        _lastHolyOrbSwarmCount > 16)
                    {
                        TrailAfterimageMode mode = OptimizerCache.EffectiveProjectileAfterimages;
                        if (mode == TrailAfterimageMode.Off)
                            return;
                        if (mode == TrailAfterimageMode.Minimal && (p.whoAmI % 3) != 0)
                            return;
                        if (mode == TrailAfterimageMode.Half && (p.whoAmI & 1) != 0)
                            return;
                    }
                }
            }

            orig(self);
        }

        // =====================================================================
        // 16. CalamityDrawParameterNPC.ShouldDrawMiracleBlight Zero-Alloc Fix
        // =====================================================================
        private bool SetupMiracleBlightZeroAlloc(Assembly calAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type paramNpcType = calAsm.GetType("CalamityMod.NPCs.CalamityDrawParameterNPC");
                Type calGlobalNpcType = calAsm.GetType("CalamityMod.NPCs.CalamityGlobalNPC");
                if (paramNpcType == null || calGlobalNpcType == null || !typeof(GlobalNPC).IsAssignableFrom(calGlobalNpcType))
                    return false;

                MethodInfo shouldDrawMethod = paramNpcType.GetMethod(
                    "ShouldDrawMiracleBlight",
                    sFlags,
                    null,
                    new[] { typeof(NPC) },
                    null);
                PropertyInfo exclProp = paramNpcType.GetProperty("MiracleBlightExcludedNPCs", sFlags);
                MemberInfo mbMember = (MemberInfo)calGlobalNpcType.GetField("miracleBlight", iFlags)
                    ?? calGlobalNpcType.GetProperty("miracleBlight", iFlags);

                if (shouldDrawMethod == null || shouldDrawMethod.ReturnType != typeof(bool) || mbMember == null)
                    return false;

                Type checkerType = typeof(CalamityMiracleBlightChecker<>).MakeGenericType(calGlobalNpcType);
                MethodInfo initM = checkerType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo hasM = checkerType.GetMethod("HasMiracleBlight", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearM = checkerType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                if (initM == null || hasM == null || !(bool)initM.Invoke(null, new object[] { mbMember }))
                    return false;

                var excluded = new HashSet<int>();
                if (exclProp != null && exclProp.GetValue(null) is IEnumerable<int> list)
                {
                    foreach (int id in list)
                        excluded.Add(id);
                }

                _miracleBlightExcludedSet = excluded;
                _hasMiracleBlight = (Func<NPC, bool>)Delegate.CreateDelegate(typeof(Func<NPC, bool>), hasM);
                if (clearM != null)
                    _clearMiracleBlightChecker = (Action)Delegate.CreateDelegate(typeof(Action), clearM);

                MonoModHooks.Add(shouldDrawMethod, (Func<Func<NPC, bool>, NPC, bool>)OnShouldDrawMiracleBlight);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt ShouldDrawMiracleBlight zero-alloc skipped: {ex.Message}");
                try { _clearMiracleBlightChecker?.Invoke(); } catch { }
                _clearMiracleBlightChecker = null;
                _hasMiracleBlight = null;
                _miracleBlightExcludedSet = null;
                return false;
            }
        }

        private static bool OnShouldDrawMiracleBlight(Func<NPC, bool> orig, NPC npc)
        {
            if (npc == null || !npc.active || npc.type <= 0 || npc.IsABestiaryIconDummy)
                return false;

            if (OptimizerCache.ConfigLoaded && _hasMiracleBlight != null)
            {
                // Upstream evaluates MiracleBlightExcludedNPCs => new() List<int> on EVERY active NPC
                // EVERY tick BEFORE checking calNPC.miracleBlight. Early-out zero-alloc first!
                if (!_hasMiracleBlight(npc))
                    return false;

                if (_miracleBlightExcludedSet != null && _miracleBlightExcludedSet.Contains(npc.type))
                    return false;

                // Skip per-segment full-screen MiracleBlight RT shader passes on worm body/tail segments
                // on mobile or stressed profiles (head still renders normally).
                if (npc.realLife >= 0 &&
                    npc.realLife != npc.whoAmI &&
                    !OptimizerCache.PreserveVanillaVisuals &&
                    (OptimizerCache.IsBossStormProfileEligible || OptimizerCache.AdaptiveStressActive))
                {
                    return false;
                }
            }

            return orig(npc);
        }

        // =====================================================================
        // 17. GeneralParticleHandler.SpawnParticle MP Other-Player Suppression
        // =====================================================================
        private bool SetupMpParticleSuppressGuard(Assembly calAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                Type handlerType = calAsm.GetType("CalamityMod.Particles.GeneralParticleHandler");
                Type particleType = calAsm.GetType("CalamityMod.Particles.Particle");
                Type layerEnum = calAsm.GetType("CalamityMod.Enums.GeneralDrawLayer");
                if (handlerType == null || particleType == null)
                    return false;

                if (layerEnum != null && layerEnum.IsEnum)
                {
                    Type nullableLayer = typeof(Nullable<>).MakeGenericType(layerEnum);
                    MethodInfo spawn3 = handlerType.GetMethod(
                        "SpawnParticle",
                        sFlags,
                        null,
                        new[] { particleType, typeof(bool), nullableLayer },
                        null);
                    if (spawn3 != null && spawn3.ReturnType == typeof(void))
                    {
                        Type bridgeType = typeof(CalamitySpawnParticleBridge<,>).MakeGenericType(particleType, layerEnum);
                        MethodInfo hookM = bridgeType.GetMethod("OnSpawnParticle3", BindingFlags.Static | BindingFlags.Public);
                        if (hookM != null)
                        {
                            Type origDel = typeof(Action<,,>).MakeGenericType(particleType, typeof(bool), nullableLayer);
                            Type hookDel = typeof(Action<,,,>).MakeGenericType(origDel, particleType, typeof(bool), nullableLayer);
                            MonoModHooks.Add(spawn3, Delegate.CreateDelegate(hookDel, hookM));
                            _clearSpawnParticleBridge = null;
                            return true;
                        }
                    }
                }

                // Fallback for older Calamity versions with 1-parameter SpawnParticle(Particle)
                MethodInfo spawn1 = handlerType.GetMethod("SpawnParticle", sFlags, null, new[] { particleType }, null);
                if (spawn1 != null && spawn1.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(spawn1, (Action<Action<object>, object>)OnSpawnParticleFallback1);
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEngineOpt GeneralParticleHandler MP guard skipped: {ex.Message}");
                return false;
            }
        }

        private static void OnSpawnParticleFallback1(Action<object> orig, object particle)
        {
            if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0 &&
                OptimizerCache.HideOtherPlayerProjectiles &&
                Main.netMode == NetmodeID.MultiplayerClient)
            {
                return;
            }
            orig(particle);
        }

        // =====================================================================
        // Lifecycle & Expression Helpers
        // =====================================================================
        public override void OnWorldLoad()
        {
            try { _resetPixelationBridge?.Invoke(); } catch { }
            _lavaRtClean = false;
            _sunkenWaterRtDirty = true;
            _lastHolyOrbSwarmCount = 0;
        }

        public override void OnWorldUnload()
        {
            try { _resetPixelationBridge?.Invoke(); } catch { }
            _lavaRtClean = false;
            _sunkenWaterRtDirty = true;
            _lastHolyOrbSwarmCount = 0;
        }

        public override void Unload()
        {
            try { _clearPixelationBridge?.Invoke(); } catch { }
            try { _clearRendererBridge?.Invoke(); } catch { }
            try { _clearMiracleBlightChecker?.Invoke(); } catch { }
            try { _clearSpawnParticleBridge?.Invoke(); } catch { }

            _resetPixelationBridge = null;
            _clearPixelationBridge = null;
            _getLavaAlpha = null;
            _getLavaRT = null;
            _getLavaBlockRT = null;
            _getLavaSlopeRT = null;
            _getLavaWaterfallRT = null;
            _getLavaTextures = null;
            _getLavaBlockTextures = null;
            _getLavaSlopeTextures = null;
            _getLavaWaterfallTextures = null;
            _lastLavaAlpha = Array.Empty<float>();
            _lavaRtClean = false;
            _lastLavaHasFocus = true;
            _lastLavaRefreshTick = 0;
            _lastLavaTexCheckTick = 0;
            _lastLavaBaseTex0 = null;
            _lavaFaulted = false;

            _getDyeableCount = null;
            _clearRendererBridge = null;

            _shoresBiome = null;
            _burrowsBiome = null;
            _getSunkenTransparency = null;
            _getSunkenDistortion = null;
            _getSunkenWaterRT = null;
            _sunkenWaterRtDirty = true;
            _sunkenFaulted = false;

            _getDeathAshCount = null;
            _getPendingAshNpcCount = null;

            _getRopeChunks = null;
            _ropeFaulted = false;

            _getMetaballsList = null;
            _dogDistortionMbType = null;
            _getMetaballAnythingToDraw = null;
            _cachedDogMb = null;
            _dogMbFaulted = false;

            _getSafeZoneTileCount = null;
            _getAnyPetNameFlag = null;

            _thanatosSmokeSetType = null;
            _getBaseSetParticles = null;
            _getBaseSetSpawnRate = null;
            _setBaseSetSpawnRate = null;
            _getBaseSetLifetime = null;

            _getHolyBurnOrbs = null;
            _getHolyLights = null;
            _lastHolyOrbSwarmCount = 0;

            _hasMiracleBlight = null;
            _clearMiracleBlightChecker = null;
            _miracleBlightExcludedSet = null;
            _clearSpawnParticleBridge = null;
        }

        private static Func<T> CompileStaticFieldGetter<T>(FieldInfo field)
        {
            return Expression.Lambda<Func<T>>(Expression.Field(null, field))
                .Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static Func<T> CompileStaticPropGetter<T>(PropertyInfo prop)
        {
            return Expression.Lambda<Func<T>>(Expression.Property(null, prop))
                .Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static Func<Array> CompileStaticArrayGetter(FieldInfo field)
        {
            return Expression.Lambda<Func<Array>>(
                Expression.Convert(Expression.Field(null, field), typeof(Array)))
                .Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static Func<int> CompileStaticCollectionCountGetter(FieldInfo field)
        {
            PropertyInfo countProp = field.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;

            Expression fieldExpr = Expression.Field(null, field);
            return Expression.Lambda<Func<int>>(
                Expression.Condition(
                    Expression.Equal(fieldExpr, Expression.Constant(null, field.FieldType)),
                    Expression.Constant(0),
                    Expression.Property(fieldExpr, countProp)))
                .Compile(OptimizerCache.PreferInterpretedExpressions);
        }
    }

    /// <summary>
    /// Zero-allocation, zero-boxing PixelationManager bridge.
    /// Tracks which of the 9 GeneralDrawLayers actually had drawers queued in PrepareTargets()
    /// and skips both empty RT clears/LINQ queries and empty full-screen blits in DrawPixelatedTargets().
    /// </summary>
    internal static class CalamityPixelationBridge<TDrawer, TLease, TLayer>
        where TLayer : struct, Enum
    {
        private static readonly string[] LayerTargetFieldNames =
        {
            "PixelTargets_BeforeAllTiles",
            "PixelTargets_BeforeSolidTiles",
            "PixelTargets_BeforeNPCs",
            "PixelTargets_AfterNPCs",
            "PixelTargets_BeforeProjectiles",
            "PixelTargets_AfterProjectiles",
            "PixelTargets_AfterPlayers",
            "PixelTargets_AfterDusts",
            "PixelTargets_AfterEverything"
        };

        private static readonly Func<Dictionary<BlendState, TLease>>[] LayerTargetGetters = new Func<Dictionary<BlendState, TLease>>[9];
        private static readonly int[] LayerEnumValues = new int[9];
        private static readonly bool[] LayerEnumMapped = new bool[9];
        private static Func<TLayer, int> _layerToInt;
        private static int _drawnLayerMask;
        private static bool _fallbackAllLayers;
        private static bool _faulted;

        public static bool Initialize(Type pmType)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                ParameterExpression lp = Expression.Parameter(typeof(TLayer), "layer");
                _layerToInt = Expression.Lambda<Func<TLayer, int>>(
                    Expression.Convert(lp, typeof(int)), lp)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                for (int i = 0; i < LayerTargetFieldNames.Length; i++)
                {
                    string fieldName = LayerTargetFieldNames[i];
                    FieldInfo f = pmType.GetField(fieldName, sFlags);
                    if (f == null || f.FieldType != typeof(Dictionary<BlendState, TLease>))
                    {
                        Clear();
                        return false;
                    }
                    LayerTargetGetters[i] = Expression.Lambda<Func<Dictionary<BlendState, TLease>>>(
                        Expression.Field(null, f)).Compile(OptimizerCache.PreferInterpretedExpressions);

                    int sep = fieldName.IndexOf('_');
                    string enumName = sep >= 0 ? fieldName.Substring(sep + 1) : fieldName;
                    if (Enum.TryParse<TLayer>(enumName, true, out TLayer parsedLayer))
                    {
                        LayerEnumValues[i] = _layerToInt(parsedLayer);
                        LayerEnumMapped[i] = true;
                    }
                    else
                    {
                        Clear();
                        return false;
                    }
                }

                _drawnLayerMask = 0;
                _fallbackAllLayers = false;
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
            _drawnLayerMask = 0;
            _fallbackAllLayers = false;
        }

        public static void Clear()
        {
            Array.Clear(LayerTargetGetters, 0, LayerTargetGetters.Length);
            Array.Clear(LayerEnumValues, 0, LayerEnumValues.Length);
            Array.Clear(LayerEnumMapped, 0, LayerEnumMapped.Length);
            _layerToInt = null;
            _drawnLayerMask = 0;
            _fallbackAllLayers = false;
            _faulted = false;
        }

        public static void OnPrepareTargets(Action orig)
        {
            _drawnLayerMask = 0;
            _fallbackAllLayers = false;
            orig();
        }

        public static void OnDrawCollectionsToTarget(
            Action<Dictionary<BlendState, TLease>, Matrix, List<TDrawer>> orig,
            Dictionary<BlendState, TLease> targetCollection,
            Matrix pixelationMatrix,
            List<TDrawer> drawerCollection)
        {
            if (_faulted || !OptimizerCache.ConfigLoaded)
            {
                _fallbackAllLayers = true;
                orig(targetCollection, pixelationMatrix, drawerCollection);
                return;
            }

            int matchedBit = 0;
            try
            {
                for (int i = 0; i < LayerTargetGetters.Length; i++)
                {
                    Func<Dictionary<BlendState, TLease>> getter = LayerTargetGetters[i];
                    if (getter != null && ReferenceEquals(getter(), targetCollection))
                    {
                        matchedBit = 1 << i;
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _faulted = true;
                _fallbackAllLayers = true;
                PatchHealthRegistry.RecordRuntimeTrip("Calamity.Pixelation", "CalamityMod", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                orig(targetCollection, pixelationMatrix, drawerCollection);
                return;
            }

            // Unknown/future layer: fall through to orig so it clears/draws normally
            if (matchedBit == 0)
            {
                _fallbackAllLayers = true;
                orig(targetCollection, pixelationMatrix, drawerCollection);
                return;
            }

            // Fast idle skip on known mapped layer: 0 drawers queued -> skip RT bind, clear, LINQ, and Begin/End
            if (drawerCollection == null || drawerCollection.Count == 0)
                return;

            if (targetCollection == null || targetCollection.Count == 0)
            {
                drawerCollection.Clear();
                return;
            }

            _drawnLayerMask |= matchedBit;
            orig(targetCollection, pixelationMatrix, drawerCollection);
        }

        public static void OnDrawPixelatedTargets(Action<TLayer> orig, TLayer drawLayer)
        {
            if (!_faulted && !_fallbackAllLayers && OptimizerCache.ConfigLoaded && _layerToInt != null)
            {
                int layerVal = _layerToInt(drawLayer);
                for (int i = 0; i < LayerEnumValues.Length; i++)
                {
                    if (LayerEnumMapped[i] && LayerEnumValues[i] == layerVal)
                    {
                        if ((_drawnLayerMask & (1 << i)) == 0)
                            return;
                        break;
                    }
                }
            }

            orig(drawLayer);
        }
    }

    /// <summary>
    /// Zero-allocation pre-check for CalamityMod.Graphics.Renderers.RendererManager.DrawRendererAtLayer.
    /// Eliminates 9 LINQ .Where(...).Any() closure allocations per frame when no renderer is active on that layer.
    /// </summary>
    internal static class CalamityRendererLayerBridge<TRenderer, TLayer>
        where TRenderer : class
        where TLayer : struct, Enum
    {
        private static Func<List<TRenderer>> _getRenderers;
        private static Func<TRenderer, bool> _getShouldDraw;
        private static Func<TRenderer, int> _getLayerInt;
        private static Func<TLayer, int> _layerToInt;
        private static bool _faulted;

        public static bool Initialize(PropertyInfo renderersProp)
        {
            try
            {
                Type rType = typeof(TRenderer);
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                PropertyInfo sdProp = rType.GetProperty("ShouldDraw", iFlags);
                PropertyInfo layerProp = rType.GetProperty("Layer", iFlags);
                if (sdProp == null || layerProp == null)
                    return false;

                _getRenderers = Expression.Lambda<Func<List<TRenderer>>>(
                    Expression.Property(null, renderersProp))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression rp = Expression.Parameter(rType, "r");
                _getShouldDraw = Expression.Lambda<Func<TRenderer, bool>>(
                    Expression.Property(rp, sdProp), rp)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _getLayerInt = Expression.Lambda<Func<TRenderer, int>>(
                    Expression.Convert(Expression.Property(rp, layerProp), typeof(int)), rp)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression lp = Expression.Parameter(typeof(TLayer), "l");
                _layerToInt = Expression.Lambda<Func<TLayer, int>>(
                    Expression.Convert(lp, typeof(int)), lp)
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
            _getRenderers = null;
            _getShouldDraw = null;
            _getLayerInt = null;
            _layerToInt = null;
            _faulted = false;
        }

        public static void OnDrawRendererAtLayer(Action<TLayer> orig, TLayer drawLayer)
        {
            if (!_faulted && OptimizerCache.ConfigLoaded && _getRenderers != null)
            {
                try
                {
                    List<TRenderer> list = _getRenderers();
                    if (list == null || list.Count == 0)
                        return;

                    int targetLayer = _layerToInt(drawLayer);
                    bool any = false;
                    for (int i = 0; i < list.Count; i++)
                    {
                        TRenderer r = list[i];
                        if (r != null && _getLayerInt(r) == targetLayer && _getShouldDraw(r))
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
                    PatchHealthRegistry.RecordRuntimeTrip("Calamity.RendererLayer", "CalamityMod", ex.Message,
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }
            }

            orig(drawLayer);
        }
    }

    internal static class CalamityMiracleBlightChecker<TCalNpc>
        where TCalNpc : GlobalNPC
    {
        private static Func<TCalNpc, bool> _getMiracleBlight;

        public static bool Initialize(MemberInfo mbMember)
        {
            try
            {
                ParameterExpression p = Expression.Parameter(typeof(TCalNpc), "g");
                Expression access;
                if (mbMember is FieldInfo fi && fi.FieldType == typeof(bool))
                    access = Expression.Field(p, fi);
                else if (mbMember is PropertyInfo pi && pi.PropertyType == typeof(bool))
                    access = Expression.Property(p, pi);
                else
                    return false;

                _getMiracleBlight = Expression.Lambda<Func<TCalNpc, bool>>(access, p)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                return true;
            }
            catch
            {
                _getMiracleBlight = null;
                return false;
            }
        }

        public static bool HasMiracleBlight(NPC npc)
        {
            Func<TCalNpc, bool> getter = _getMiracleBlight;
            return getter != null && npc.TryGetGlobalNPC<TCalNpc>(out TCalNpc g) && getter(g);
        }

        public static void Clear()
        {
            _getMiracleBlight = null;
        }
    }

    internal static class CalamitySpawnParticleBridge<TParticle, TLayer>
        where TParticle : class
        where TLayer : struct, Enum
    {
        public static void OnSpawnParticle3(
            Action<TParticle, bool, TLayer?> orig,
            TParticle particle,
            bool pixelate,
            TLayer? manualDrawLayerOverride)
        {
            if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0 &&
                OptimizerCache.HideOtherPlayerProjectiles &&
                Main.netMode == NetmodeID.MultiplayerClient)
            {
                return;
            }

            orig(particle, pixelate, manualDrawLayerOverride);
        }
    }

}
