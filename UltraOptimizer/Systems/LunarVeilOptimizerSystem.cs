using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Client-side optimizer for Lunar Veil (Stellamod, zero hard dependency, loaded only when Stellamod is present):
    /// Because Stellamod's RTUsage forces RenderTargetUsage.PreserveContents on RT swaps, every eliminated idle RT pass
    /// gives massive TBDR mobile GPU savings (Adreno/Mali/ANGLE):
    /// 1. ShockCircleUpdater.RenderPixelatedShockCircles bug fix: upstream checks `_circles.Count >= 0` (always true!),
    ///    queuing a full-screen pixelated RT + shader pass every frame; skips queuing when `_circles.Count == 0`.
    /// 2. ParticleSystem &amp; ParticleSystemV2 DrawMainParticles lossless idle skip: skips queuing 5 PixelationManager
    ///    RT passes every frame when particle lists are completely empty.
    /// 3. ScreenSmearEffectManager.RenderSmearRT lossless idle skip: skips full-screen RT bind/clear every frame when
    ///    `_particles.Count == 0` (with 1-frame clear on active -> idle transition).
    /// 4. MoonWaterSystem lossless skips: skips CopyScreenTarget (3 full-screen RT copies/frame) and
    ///    RenderIntoEdgeShadeMap when LiquidsToggle is off (unless BlackSeaRenderer.drawBlackSea is active), and skips
    ///    64-pass ApplyGradientBlur when `_surfaceLiquidPointsLength <= 0`.
    /// 5. LunarLightingRenderer.DrawShadowsBehindTiles lossless skip when LightingHelper.DayLightEase <= 0.001f;
    ///    profile-gated skip of 16-tap ApplySSAO on Low/UltraLow/MaxFPS/Boss-Storm tiers.
    /// 6. GrassRenderer.Monoliths_Hook lossless idle skip when `_grassBladeIndex <= 0`.
    /// 7. TileOverlayRenderer.ResetDustPoints lossless skip (~12,600 dictionary lookups/frame) when
    ///    TileOverlayUtility.PlacedTileOverlays.Count == 0.
    /// 8. NPCOutlineDrawer.PreDraw lossless skip of SpriteBatch End/Begin(SpriteWhiteShader) when no active NPC
    ///    implements IDrawOutlines; profile-gated skip of OutlineRenderSystem.DrawPlayerOutline (2 full-screen RTs)
    ///    without mutating reload-sensitive config fields.
    /// 9. EndCaptureEdit.ForceCapture lossless guard: only forces FilterManager full-screen capture when
    ///    (BeamingLights &amp;&amp; CanRenderPostProcessingEffects) or a ScreenEffectSystem effect is active.
    /// 10. Save-guarded LunarVeilClientConfig sync (live non-reload fields only: ShakeToggle, SunShadows2,
    ///     BeamingLights, Godrays, LiquidsToggle, DramaticEffects, SkiesToggle, blurSamples, FocusMode).
    /// 100% iOS/Android AOT-safe (PreferInterpretedExpressions).
    /// </summary>
    public class LunarVeilOptimizerSystem : ModSystem
    {
        private static bool _active;

        // 1. ShockCircleUpdater
        private static Func<int> _getShockCircleCount;

        // 2. ParticleSystem & ParticleSystemV2
        private static Func<int> _getLegacyParticlesCount;
        private static Func<int> _getLegacyBlackParticlesCount;
        private static Func<int> _getV2AdditiveCount;
        private static Func<int> _getV2AlphaCount;

        // 3. ScreenSmearEffectManager
        private static Func<object, int> _getSmearParticleCount;
        private static bool _smearNeedsClear;

        // 4. MoonWaterSystem
        private static Func<bool> _getLiquidsToggle;
        private static Func<bool> _getDrawBlackSea;
        private static Func<object, int> _getSurfaceLiquidLen;

        // 5. LunarLightingRenderer
        private static Func<float> _getDayLightEase;

        // 6. GrassRenderer
        private static Func<object, int> _getGrassBladeIndex;

        // 7. TileOverlayRenderer
        private static Func<int> _getPlacedOverlaysCount;
        private static Func<IList> _getOverlayDrawData;

        // 8. NPCOutlineDrawer & OutlineRenderSystem
        private static ulong _outlineNpcFlag;
        private static Func<object> _getOutlineSystemInstance;
        private static Func<object, bool> _getCanDrawNpcOutlines;
        private static Action<object, bool> _setCanDrawNpcOutlines;

        // 9. EndCaptureEdit
        private static Func<bool> _getBeamingLights;
        private static Func<bool> _getCanRenderPostFx;
        private static Func<object> _getScreenEffectSysInstance;
        private static Func<object, Array> _getScreenEffectsArray;
        private static Func<object, bool> _getScreenEffectActive;

        // 10. Save-guarded LunarVeilClientConfig
        private static Type _cfgType;
        private static object _cfgInstance;
        private static FieldInfo _cfgShakeField;
        private static FieldInfo _cfgBeamingLightsField;
        private static FieldInfo _cfgGodraysField;
        private static FieldInfo _cfgSunShadows2Field;
        private static FieldInfo _cfgLiquidsField;
        private static FieldInfo _cfgSkiesField;
        private static FieldInfo _cfgDramaticField;
        private static FieldInfo _cfgFocusModeField;
        private static FieldInfo _cfgBlurSamplesField;
        private static bool _origShake = true;
        private static bool _origBeamingLights = true;
        private static bool _origGodrays = true;
        private static bool _origSunShadows2 = true;
        private static bool _origLiquids = true;
        private static bool _origSkies = true;
        private static bool _origDramatic = true;
        private static bool _origFocusMode;
        private static int _origBlurSamples;
        private static bool _hasOrigCfg;
        private static bool _cfgApplied;
        private static uint _lastCfgRev = uint.MaxValue;
        private static int _lastCfgTier = -1;
        private static bool _lastCfgBoss;
        private static bool _lastCfgStress;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("Stellamod");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (!ModLoader.TryGetMod("Stellamod", out Mod lvMod) || lvMod.Code == null)
                return;

            Assembly lvAsm = lvMod.Code;
            int hooked = 0;

            bool cfgBound = BindClientConfig(lvAsm);
            hooked += SetupShockCircleFix(lvAsm);
            hooked += SetupParticleQueueSkips(lvAsm);
            hooked += SetupScreenSmearSkip(lvAsm);
            hooked += SetupMoonWaterSkips(lvAsm);
            hooked += SetupLunarLightingHooks(lvAsm);
            hooked += SetupGrassSkip(lvAsm);
            hooked += SetupTileOverlaySkip(lvAsm);
            hooked += SetupOutlineHooks(lvAsm);
            hooked += SetupEndCaptureFix(lvAsm);

            if (hooked > 0 || cfgBound)
            {
                _active = true;
                Mod.Logger.Info(
                    $"LunarVeilOpt: active ({hooked} hook(s), clientConfig={cfgBound}).");
            }
        }

        // =====================================================================
        // 1. ShockCircleUpdater (_circles.Count >= 0 bug fix)
        // =====================================================================
        private int SetupShockCircleFix(Assembly lvAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type sysType = lvAsm.GetType("Stellamod.Core.ShockCircleSystem.ShockCircleUpdater");
                if (sysType == null)
                    return 0;

                FieldInfo circlesField = sysType.GetField("_circles", sFlags);
                MethodInfo renderMethod = sysType.GetMethod(
                    "RenderPixelatedShockCircles",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_CheckMonoliths) },
                    null);

                if (circlesField == null || renderMethod == null)
                    return 0;

                _getShockCircleCount = CompileStaticCollectionCountGetter(circlesField);
                if (_getShockCircleCount == null)
                    return 0;

                MonoModHooks.Add(
                    renderMethod,
                    (Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>)OnRenderShockCircles);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LunarVeilOpt ShockCircleUpdater skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnRenderShockCircles(
            Action<object, On_Main.orig_CheckMonoliths> orig,
            object self,
            On_Main.orig_CheckMonoliths origMonoliths)
        {
            if (OptimizerCache.ConfigLoaded && _getShockCircleCount != null && _getShockCircleCount() <= 0)
            {
                origMonoliths();
                return;
            }

            orig(self, origMonoliths);
        }

        // =====================================================================
        // 2. ParticleSystem & ParticleSystemV2 DrawMainParticles idle skip
        // =====================================================================
        private int SetupParticleQueueSkips(Assembly lvAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                Type ps1 = lvAsm.GetType("Stellamod.Core.Particles.ParticleSystem");
                if (ps1 != null)
                {
                    FieldInfo f1 = ps1.GetField("Particles", sFlags);
                    FieldInfo f2 = ps1.GetField("BlackParticles", sFlags);
                    MethodInfo drawMethod = ps1.GetMethod(
                        "DrawMainParticles",
                        iFlags | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(On_Main.orig_DrawDust), typeof(Main) },
                        null);

                    if (f1 != null && f2 != null && drawMethod != null)
                    {
                        _getLegacyParticlesCount = CompileStaticCollectionCountGetter(f1);
                        _getLegacyBlackParticlesCount = CompileStaticCollectionCountGetter(f2);
                        if (_getLegacyParticlesCount != null && _getLegacyBlackParticlesCount != null)
                        {
                            MonoModHooks.Add(
                                drawMethod,
                                (Action<Action<object, On_Main.orig_DrawDust, Main>, object, On_Main.orig_DrawDust, Main>)OnDrawLegacyMainParticles);
                            hooked++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LunarVeilOpt ParticleSystem skipped: {ex.Message}");
            }

            try
            {
                Type ps2 = lvAsm.GetType("Stellamod.Core.Particles.ParticleSystemV2");
                if (ps2 != null)
                {
                    FieldInfo f1 = ps2.GetField("AdditiveParticles", sFlags);
                    FieldInfo f2 = ps2.GetField("AlphaBlendedParticles", sFlags);
                    MethodInfo drawMethod = ps2.GetMethod(
                        "DrawMainParticles",
                        iFlags | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(On_Main.orig_DrawDust), typeof(Main) },
                        null);

                    if (f1 != null && f2 != null && drawMethod != null)
                    {
                        _getV2AdditiveCount = CompileStaticCollectionCountGetter(f1);
                        _getV2AlphaCount = CompileStaticCollectionCountGetter(f2);
                        if (_getV2AdditiveCount != null && _getV2AlphaCount != null)
                        {
                            MonoModHooks.Add(
                                drawMethod,
                                (Action<Action<object, On_Main.orig_DrawDust, Main>, object, On_Main.orig_DrawDust, Main>)OnDrawV2MainParticles);
                            hooked++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LunarVeilOpt ParticleSystemV2 skipped: {ex.Message}");
            }

            return hooked;
        }

        private static void OnDrawLegacyMainParticles(
            Action<object, On_Main.orig_DrawDust, Main> orig,
            object self,
            On_Main.orig_DrawDust origDrawDust,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded &&
                _getLegacyParticlesCount != null && _getLegacyBlackParticlesCount != null &&
                _getLegacyParticlesCount() == 0 && _getLegacyBlackParticlesCount() == 0)
            {
                origDrawDust(main);
                return;
            }

            orig(self, origDrawDust, main);
        }

        private static void OnDrawV2MainParticles(
            Action<object, On_Main.orig_DrawDust, Main> orig,
            object self,
            On_Main.orig_DrawDust origDrawDust,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded &&
                _getV2AdditiveCount != null && _getV2AlphaCount != null &&
                _getV2AdditiveCount() == 0 && _getV2AlphaCount() == 0)
            {
                origDrawDust(main);
                return;
            }

            orig(self, origDrawDust, main);
        }

        // =====================================================================
        // 3. ScreenSmearEffectManager.RenderSmearRT idle skip
        // =====================================================================
        private int SetupScreenSmearSkip(Assembly lvAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type smearType = lvAsm.GetType("Stellamod.Content.Areas.Illuria.BossesIL.EStyr.ScreenSmearEffectManager");
                if (smearType == null)
                    return 0;

                FieldInfo particlesField = smearType.GetField("_particles", iFlags);
                MethodInfo renderMethod = smearType.GetMethod(
                    "RenderSmearRT",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_CheckMonoliths) },
                    null);

                if (particlesField == null || renderMethod == null)
                    return 0;

                _getSmearParticleCount = CompileInstanceCollectionCountGetter(smearType, particlesField);
                if (_getSmearParticleCount == null)
                    return 0;

                MonoModHooks.Add(
                    renderMethod,
                    (Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>)OnRenderSmearRt);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LunarVeilOpt ScreenSmearEffectManager skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnRenderSmearRt(
            Action<object, On_Main.orig_CheckMonoliths> orig,
            object self,
            On_Main.orig_CheckMonoliths origMonoliths)
        {
            if (OptimizerCache.ConfigLoaded && _getSmearParticleCount != null && self != null)
            {
                int count = _getSmearParticleCount(self);
                if (count > 0)
                {
                    _smearNeedsClear = true;
                    orig(self, origMonoliths);
                    return;
                }

                if (_smearNeedsClear)
                {
                    _smearNeedsClear = false;
                    orig(self, origMonoliths);
                    return;
                }

                origMonoliths();
                return;
            }

            orig(self, origMonoliths);
        }

        // =====================================================================
        // 4. MoonWaterSystem lossless skips
        // =====================================================================
        private int SetupMoonWaterSkips(Assembly lvAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type mwsType = lvAsm.GetType("Stellamod.Core.Rendering.MoonWaterSystem");
                if (mwsType == null)
                    return 0;

                int hooked = 0;

                // Optional BlackSeaRenderer.drawBlackSea getter
                Type blackSeaType = FindTypeByName(lvAsm, "BlackSeaRenderer");
                FieldInfo drawBlackSeaField = blackSeaType?.GetField("drawBlackSea", sFlags);
                if (drawBlackSeaField != null && drawBlackSeaField.FieldType == typeof(bool))
                {
                    _getDrawBlackSea = Expression.Lambda<Func<bool>>(Expression.Field(null, drawBlackSeaField))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (_getLiquidsToggle != null)
                {
                    MethodInfo copyScreen = mwsType.GetMethod(
                        "CopyScreenTarget",
                        iFlags | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(On_Main.orig_DrawDust), typeof(Main) },
                        null);
                    if (copyScreen != null)
                    {
                        MonoModHooks.Add(
                            copyScreen,
                            (Action<Action<object, On_Main.orig_DrawDust, Main>, object, On_Main.orig_DrawDust, Main>)OnMoonWaterCopyScreen);
                        hooked++;
                    }

                    MethodInfo edgeShade = mwsType.GetMethod(
                        "RenderIntoEdgeShadeMap",
                        iFlags | BindingFlags.DeclaredOnly,
                        null,
                        Type.EmptyTypes,
                        null);
                    if (edgeShade != null)
                    {
                        MonoModHooks.Add(edgeShade, (Action<Action<object>, object>)OnMoonWaterEdgeShade);
                        hooked++;
                    }
                }

                FieldInfo surfaceLenField = mwsType.GetField("_surfaceLiquidPointsLength", iFlags);
                MethodInfo blurMethod = mwsType.GetMethod(
                    "ApplyGradientBlur",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D) },
                    null);
                if (surfaceLenField != null && surfaceLenField.FieldType == typeof(int) && blurMethod != null)
                {
                    ParameterExpression p = Expression.Parameter(typeof(object), "s");
                    _getSurfaceLiquidLen = Expression.Lambda<Func<object, int>>(
                        Expression.Field(Expression.Convert(p, mwsType), surfaceLenField), p)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);

                    MonoModHooks.Add(
                        blurMethod,
                        (Action<Action<object, RenderTarget2D, RenderTarget2D, RenderTarget2D>, object, RenderTarget2D, RenderTarget2D, RenderTarget2D>)OnMoonWaterGradientBlur);
                    hooked++;
                }

                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LunarVeilOpt MoonWaterSystem skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnMoonWaterCopyScreen(
            Action<object, On_Main.orig_DrawDust, Main> orig,
            object self,
            On_Main.orig_DrawDust origDrawDust,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && _getLiquidsToggle != null && !_getLiquidsToggle())
            {
                bool blackSea = _getDrawBlackSea != null && _getDrawBlackSea();
                if (!blackSea)
                {
                    origDrawDust(main);
                    return;
                }
            }

            orig(self, origDrawDust, main);
        }

        private static void OnMoonWaterEdgeShade(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && _getLiquidsToggle != null && !_getLiquidsToggle())
                return;

            orig(self);
        }

        private static void OnMoonWaterGradientBlur(
            Action<object, RenderTarget2D, RenderTarget2D, RenderTarget2D> orig,
            object self,
            RenderTarget2D target1,
            RenderTarget2D target2,
            RenderTarget2D maskTarget)
        {
            if (OptimizerCache.ConfigLoaded && _getSurfaceLiquidLen != null && self != null &&
                _getSurfaceLiquidLen(self) <= 0)
            {
                return;
            }

            orig(self, target1, target2, maskTarget);
        }

        // =====================================================================
        // 5. LunarLightingRenderer (SSAO profile-gate + DayLightEase skip)
        // =====================================================================
        private int SetupLunarLightingHooks(Assembly lvAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type llrType = lvAsm.GetType("Stellamod.Core.LunarLightingSystem.LunarLightingRenderer");
                Type helperType = lvAsm.GetType("Stellamod.Core.LunarLightingSystem.LightingHelper");
                if (llrType == null)
                    return 0;

                int hooked = 0;

                MethodInfo applySsao = llrType.GetMethod(
                    "ApplySSAO",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_RenderTiles), typeof(Main) },
                    null);
                if (applySsao != null)
                {
                    MonoModHooks.Add(
                        applySsao,
                        (Action<Action<object, On_Main.orig_RenderTiles, Main>, object, On_Main.orig_RenderTiles, Main>)OnApplySsao);
                    hooked++;
                }

                PropertyInfo dayEaseProp = helperType?.GetProperty("DayLightEase", sFlags);
                MethodInfo drawShadows = llrType.GetMethod(
                    "DrawShadowsBehindTiles",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_DrawCachedNPCs), typeof(Main), typeof(List<int>), typeof(bool) },
                    null);
                if (dayEaseProp != null && dayEaseProp.PropertyType == typeof(float) && drawShadows != null)
                {
                    _getDayLightEase = Expression.Lambda<Func<float>>(Expression.Property(null, dayEaseProp))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);

                    MonoModHooks.Add(
                        drawShadows,
                        (Action<Action<object, On_Main.orig_DrawCachedNPCs, Main, List<int>, bool>, object, On_Main.orig_DrawCachedNPCs, Main, List<int>, bool>)OnDrawShadowsBehindTiles);
                    hooked++;
                }

                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LunarVeilOpt LunarLightingRenderer skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnApplySsao(
            Action<object, On_Main.orig_RenderTiles, Main> orig,
            object self,
            On_Main.orig_RenderTiles origRenderTiles,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                OptimizerCache.ModBossVisualReduction &&
                (OptimizerCache.EffectiveProfileQualityTier <= 1 ||
                 OptimizerCache.IsBossStormRuntimeActive ||
                 OptimizerCache.AdaptiveStressHeavy))
            {
                origRenderTiles(main);
                return;
            }

            orig(self, origRenderTiles, main);
        }

        private static void OnDrawShadowsBehindTiles(
            Action<object, On_Main.orig_DrawCachedNPCs, Main, List<int>, bool> orig,
            object self,
            On_Main.orig_DrawCachedNPCs origDrawCachedNpcs,
            Main main,
            List<int> npcCache,
            bool behindTiles)
        {
            if (OptimizerCache.ConfigLoaded && behindTiles && _getDayLightEase != null && _getDayLightEase() <= 0.001f)
            {
                origDrawCachedNpcs(main, npcCache, behindTiles);
                return;
            }

            orig(self, origDrawCachedNpcs, main, npcCache, behindTiles);
        }

        // =====================================================================
        // 6. GrassRenderer.Monoliths_Hook idle skip
        // =====================================================================
        private int SetupGrassSkip(Assembly lvAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type grassType = lvAsm.GetType("Stellamod.Core.Grass.GrassRenderer");
                if (grassType == null)
                    return 0;

                FieldInfo bladeIdxField = grassType.GetField("_grassBladeIndex", iFlags);
                MethodInfo monolithHook = grassType.GetMethod(
                    "Monoliths_Hook",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_CheckMonoliths) },
                    null);

                if (bladeIdxField == null || bladeIdxField.FieldType != typeof(int) || monolithHook == null)
                    return 0;

                ParameterExpression p = Expression.Parameter(typeof(object), "s");
                _getGrassBladeIndex = Expression.Lambda<Func<object, int>>(
                    Expression.Field(Expression.Convert(p, grassType), bladeIdxField), p)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(
                    monolithHook,
                    (Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>)OnGrassMonolithsHook);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LunarVeilOpt GrassRenderer skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnGrassMonolithsHook(
            Action<object, On_Main.orig_CheckMonoliths> orig,
            object self,
            On_Main.orig_CheckMonoliths origMonoliths)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getGrassBladeIndex != null && self != null &&
                _getGrassBladeIndex(self) <= 0)
            {
                origMonoliths();
                return;
            }

            orig(self, origMonoliths);
        }

        // =====================================================================
        // 7. TileOverlayRenderer.ResetDustPoints empty dictionary skip
        // =====================================================================
        private int SetupTileOverlaySkip(Assembly lvAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type rendererType = lvAsm.GetType("Stellamod.Core.TileOverlaySystem.TileOverlayRenderer");
                Type utilType = lvAsm.GetType("Stellamod.Core.TileOverlaySystem.TileOverlayUtility");
                if (rendererType == null || utilType == null)
                    return 0;

                FieldInfo placedField = utilType.GetField("PlacedTileOverlays", sFlags);
                FieldInfo drawDataField = rendererType.GetField("DrawData", sFlags);
                MethodInfo resetMethod = rendererType.GetMethod(
                    "ResetDustPoints",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_RenderTiles), typeof(Main) },
                    null);

                if (placedField == null || resetMethod == null)
                    return 0;

                _getPlacedOverlaysCount = CompileStaticCollectionCountGetter(placedField);
                if (_getPlacedOverlaysCount == null)
                    return 0;

                if (drawDataField != null && typeof(IList).IsAssignableFrom(drawDataField.FieldType))
                {
                    _getOverlayDrawData = Expression.Lambda<Func<IList>>(
                        Expression.Convert(Expression.Field(null, drawDataField), typeof(IList)))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                MonoModHooks.Add(
                    resetMethod,
                    (Action<Action<object, On_Main.orig_RenderTiles, Main>, object, On_Main.orig_RenderTiles, Main>)OnTileOverlayResetDustPoints);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LunarVeilOpt TileOverlayRenderer skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnTileOverlayResetDustPoints(
            Action<object, On_Main.orig_RenderTiles, Main> orig,
            object self,
            On_Main.orig_RenderTiles origRenderTiles,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && _getPlacedOverlaysCount != null && _getPlacedOverlaysCount() == 0)
            {
                origRenderTiles(main);
                IList list = _getOverlayDrawData?.Invoke();
                if (list != null && list.Count > 0)
                    list.Clear();
                return;
            }

            orig(self, origRenderTiles, main);
        }

        // =====================================================================
        // 8. NPCOutlineDrawer.PreDraw idle skip & OutlineRenderSystem.DrawPlayerOutline profile gate
        // =====================================================================
        private int SetupOutlineHooks(Assembly lvAsm)
        {
            int hooked = 0;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                Type outlineSysType = lvAsm.GetType("Stellamod.Core.Shaders.OutlineRenderSystem");
                Type npcDrawerType = lvAsm.GetType("Stellamod.Core.Shaders.NPCOutlineDrawer");
                Type iDrawOutlines = lvAsm.GetType("Stellamod.Core.Shaders.IDrawOutlines") ?? FindTypeByName(lvAsm, "IDrawOutlines");

                if (outlineSysType != null)
                {
                    MethodInfo drawPlayerOutline = outlineSysType.GetMethod(
                        "DrawPlayerOutline",
                        iFlags | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(On_Main.orig_DrawPlayers_AfterProjectiles), typeof(Main) },
                        null);
                    if (drawPlayerOutline != null)
                    {
                        MonoModHooks.Add(
                            drawPlayerOutline,
                            (Action<Action<object, On_Main.orig_DrawPlayers_AfterProjectiles, Main>, object, On_Main.orig_DrawPlayers_AfterProjectiles, Main>)OnDrawPlayerOutline);
                        hooked++;
                    }
                }

                if (npcDrawerType != null && outlineSysType != null && iDrawOutlines != null)
                {
                    FieldInfo canDrawField = outlineSysType.GetField("canDrawNPCOutlines", iFlags);
                    MethodInfo preDraw = npcDrawerType.GetMethod(
                        "PreDraw",
                        iFlags | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(NPC), typeof(SpriteBatch), typeof(Vector2), typeof(Color) },
                        null);

                    if (canDrawField != null && canDrawField.FieldType == typeof(bool) && preDraw != null)
                    {
                        MethodInfo getInst = typeof(ModContent).GetMethod(
                            "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                        if (getInst != null)
                        {
                            MethodInfo closedGetInst = getInst.MakeGenericMethod(outlineSysType);
                            _getOutlineSystemInstance = Expression.Lambda<Func<object>>(
                                Expression.Convert(Expression.Call(closedGetInst), typeof(object)))
                                .Compile(OptimizerCache.PreferInterpretedExpressions);

                            ParameterExpression s = Expression.Parameter(typeof(object), "s");
                            ParameterExpression b = Expression.Parameter(typeof(bool), "b");
                            _getCanDrawNpcOutlines = Expression.Lambda<Func<object, bool>>(
                                Expression.Field(Expression.Convert(s, outlineSysType), canDrawField), s)
                                .Compile(OptimizerCache.PreferInterpretedExpressions);
                            _setCanDrawNpcOutlines = Expression.Lambda<Action<object, bool>>(
                                Expression.Assign(Expression.Field(Expression.Convert(s, outlineSysType), canDrawField), b), s, b)
                                .Compile(OptimizerCache.PreferInterpretedExpressions);
                            _outlineNpcFlag = EntityCensusSystem.RegisterNpcAssignableTo(iDrawOutlines);

                            if (_outlineNpcFlag != 0UL)
                            {
                                MonoModHooks.Add(
                                    preDraw,
                                    (Func<Func<object, NPC, SpriteBatch, Vector2, Color, bool>, object, NPC, SpriteBatch, Vector2, Color, bool>)OnNpcOutlinePreDraw);
                                hooked++;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LunarVeilOpt OutlineRenderSystem skipped: {ex.Message}");
            }

            return hooked;
        }

        private static void OnDrawPlayerOutline(
            Action<object, On_Main.orig_DrawPlayers_AfterProjectiles, Main> orig,
            object self,
            On_Main.orig_DrawPlayers_AfterProjectiles origDrawPlayers,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                OptimizerCache.ModBossVisualReduction &&
                (OptimizerCache.EffectiveProfileQualityTier <= 1 ||
                 OptimizerCache.IsBossStormRuntimeActive ||
                 OptimizerCache.AdaptiveStressHeavy))
            {
                origDrawPlayers(main);
                return;
            }

            orig(self, origDrawPlayers, main);
        }

        private static bool OnNpcOutlinePreDraw(
            Func<object, NPC, SpriteBatch, Vector2, Color, bool> orig,
            object self,
            NPC npc,
            SpriteBatch spriteBatch,
            Vector2 screenPos,
            Color drawColor)
        {
            if (OptimizerCache.ConfigLoaded && _outlineNpcFlag != 0UL &&
                _getOutlineSystemInstance != null && _getCanDrawNpcOutlines != null && _setCanDrawNpcOutlines != null)
            {
                object sys = _getOutlineSystemInstance();
                if (sys != null && _getCanDrawNpcOutlines(sys) && !EntityCensusSystem.HasNpcFlag(_outlineNpcFlag))
                {
                    _setCanDrawNpcOutlines(sys, false);
                    return true;
                }
            }

            return orig(self, npc, spriteBatch, screenPos, drawColor);
        }

        // =====================================================================
        // 9. EndCaptureEdit.ForceCapture lossless guard
        // =====================================================================
        private int SetupEndCaptureFix(Assembly lvAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type eceType = lvAsm.GetType("Stellamod.Core.Rendering.EndCaptureEdit");
                Type helperType = lvAsm.GetType("Stellamod.Core.LunarLightingSystem.LightingHelper");
                Type sesType = lvAsm.GetType("Stellamod.Core.ScreenEffectsSystem.ScreenEffectSystem");
                if (eceType == null || helperType == null)
                    return 0;

                MethodInfo forceCapture = eceType.GetMethod(
                    "ForceCapture",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_FilterManager.orig_CanCapture), typeof(FilterManager) },
                    null);
                PropertyInfo canRenderProp = helperType.GetProperty("CanRenderPostProcessingEffects", sFlags);
                if (forceCapture == null || canRenderProp == null || _getBeamingLights == null)
                    return 0;

                _getCanRenderPostFx = Expression.Lambda<Func<bool>>(Expression.Property(null, canRenderProp))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                if (sesType != null)
                {
                    FieldInfo effectsField = sesType.GetField("_effects", iFlags);
                    MethodInfo getInst = typeof(ModContent).GetMethod(
                        "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);

                    if (effectsField != null && effectsField.FieldType.IsArray && getInst != null)
                    {
                        Type elemType = effectsField.FieldType.GetElementType();
                        FieldInfo activeField = elemType?.GetField("isActive", iFlags);
                        if (activeField != null && activeField.FieldType == typeof(bool))
                        {
                            MethodInfo closedGetInst = getInst.MakeGenericMethod(sesType);
                            _getScreenEffectSysInstance = Expression.Lambda<Func<object>>(
                                Expression.Convert(Expression.Call(closedGetInst), typeof(object)))
                                .Compile(OptimizerCache.PreferInterpretedExpressions);

                            ParameterExpression s = Expression.Parameter(typeof(object), "s");
                            _getScreenEffectsArray = Expression.Lambda<Func<object, Array>>(
                                Expression.Convert(Expression.Field(Expression.Convert(s, sesType), effectsField), typeof(Array)), s)
                                .Compile(OptimizerCache.PreferInterpretedExpressions);

                            ParameterExpression e = Expression.Parameter(typeof(object), "e");
                            _getScreenEffectActive = Expression.Lambda<Func<object, bool>>(
                                Expression.Field(Expression.Convert(e, elemType), activeField), e)
                                .Compile(OptimizerCache.PreferInterpretedExpressions);
                        }
                    }
                }

                MonoModHooks.Add(
                    forceCapture,
                    (Func<Func<object, On_FilterManager.orig_CanCapture, FilterManager, bool>, object, On_FilterManager.orig_CanCapture, FilterManager, bool>)OnForceCapture);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"LunarVeilOpt EndCaptureEdit skipped: {ex.Message}");
                return 0;
            }
        }

        private static bool OnForceCapture(
            Func<object, On_FilterManager.orig_CanCapture, FilterManager, bool> orig,
            object self,
            On_FilterManager.orig_CanCapture origCanCapture,
            FilterManager fm)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _getBeamingLights != null && _getCanRenderPostFx != null)
            {
                bool needsCapture = _getBeamingLights() && _getCanRenderPostFx();

                if (!needsCapture && _getScreenEffectSysInstance != null && _getScreenEffectsArray != null && _getScreenEffectActive != null)
                {
                    object ses = _getScreenEffectSysInstance();
                    Array arr = ses != null ? _getScreenEffectsArray(ses) : null;
                    if (arr is object[] objArr)
                    {
                        for (int i = 0; i < objArr.Length; i++)
                        {
                            object fx = objArr[i];
                            if (fx != null && _getScreenEffectActive(fx))
                            {
                                needsCapture = true;
                                break;
                            }
                        }
                    }
                    else if (arr != null)
                    {
                        int len = arr.Length;
                        for (int i = 0; i < len; i++)
                        {
                            object fx = arr.GetValue(i);
                            if (fx != null && _getScreenEffectActive(fx))
                            {
                                needsCapture = true;
                                break;
                            }
                        }
                    }
                }

                if (!needsCapture)
                    return origCanCapture(fm);
            }

            return orig(self, origCanCapture, fm);
        }

        // =====================================================================
        // 10. Save-guarded LunarVeilClientConfig sync (live non-reload fields ONLY)
        // =====================================================================
        private bool BindClientConfig(Assembly lvAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type cfgType = lvAsm.GetType("Stellamod.LunarVeilClientConfig");
                if (cfgType == null)
                    return false;

                _cfgType = cfgType;
                _cfgShakeField = cfgType.GetField("ShakeToggle", iFlags);
                _cfgBeamingLightsField = cfgType.GetField("BeamingLights", iFlags);
                _cfgGodraysField = cfgType.GetField("Godrays", iFlags);
                _cfgSunShadows2Field = cfgType.GetField("SunShadows2", iFlags);
                _cfgLiquidsField = cfgType.GetField("LiquidsToggle", iFlags);
                _cfgSkiesField = cfgType.GetField("SkiesToggle", iFlags);
                _cfgDramaticField = cfgType.GetField("DramaticEffects", iFlags);
                _cfgFocusModeField = cfgType.GetField("FocusMode", iFlags);
                _cfgBlurSamplesField = cfgType.GetField("blurSamples", iFlags);

                if (_cfgShakeField == null && _cfgBeamingLightsField == null && _cfgGodraysField == null &&
                    _cfgSunShadows2Field == null && _cfgLiquidsField == null && _cfgSkiesField == null &&
                    _cfgDramaticField == null && _cfgFocusModeField == null && _cfgBlurSamplesField == null)
                {
                    _cfgType = null;
                    return false;
                }

                // Compile fast getters for LiquidsToggle & BeamingLights used in per-frame hooks
                PropertyInfo instProp = cfgType.GetProperty("Instance", sFlags);
                if (instProp != null && _cfgLiquidsField != null && _cfgLiquidsField.FieldType == typeof(bool))
                {
                    ParameterExpression local = Expression.Variable(cfgType, "c");
                    _getLiquidsToggle = Expression.Lambda<Func<bool>>(
                        Expression.Block(
                            new[] { local },
                            Expression.Assign(local, Expression.Property(null, instProp)),
                            Expression.Condition(
                                Expression.ReferenceEqual(local, Expression.Constant(null, cfgType)),
                                Expression.Constant(true),
                                Expression.Field(local, _cfgLiquidsField))))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (instProp != null && _cfgBeamingLightsField != null && _cfgBeamingLightsField.FieldType == typeof(bool))
                {
                    ParameterExpression local = Expression.Variable(cfgType, "c");
                    _getBeamingLights = Expression.Lambda<Func<bool>>(
                        Expression.Block(
                            new[] { local },
                            Expression.Assign(local, Expression.Property(null, instProp)),
                            Expression.Condition(
                                Expression.ReferenceEqual(local, Expression.Constant(null, cfgType)),
                                Expression.Constant(true),
                                Expression.Field(local, _cfgBeamingLightsField))))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                OptimizerCache.RegisterExternalConfigGuard(RestoreClientConfig, OnExternalConfigSaved);
                return true;
            }
            catch (Exception ex)
            {
                _cfgType = null;
                Mod.Logger.Warn($"LunarVeilOpt LunarVeilClientConfig bind skipped: {ex.Message}");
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
                object inst = _cfgType.GetProperty("Instance", sFlags)?.GetValue(null);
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
            if (source == null || _hasOrigCfg)
                return;

            try
            {
                if (_cfgShakeField != null) _origShake = (bool)_cfgShakeField.GetValue(source);
                if (_cfgBeamingLightsField != null) _origBeamingLights = (bool)_cfgBeamingLightsField.GetValue(source);
                if (_cfgGodraysField != null) _origGodrays = (bool)_cfgGodraysField.GetValue(source);
                if (_cfgSunShadows2Field != null) _origSunShadows2 = (bool)_cfgSunShadows2Field.GetValue(source);
                if (_cfgLiquidsField != null) _origLiquids = (bool)_cfgLiquidsField.GetValue(source);
                if (_cfgSkiesField != null) _origSkies = (bool)_cfgSkiesField.GetValue(source);
                if (_cfgDramaticField != null) _origDramatic = (bool)_cfgDramaticField.GetValue(source);
                if (_cfgFocusModeField != null) _origFocusMode = (bool)_cfgFocusModeField.GetValue(source);
                if (_cfgBlurSamplesField != null) _origBlurSamples = (int)_cfgBlurSamplesField.GetValue(source);
                _hasOrigCfg = true;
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
            if (_cfgInstance == null || !_hasOrigCfg)
                return;

            try
            {
                bool preserveVanilla = OptimizerCache.PreserveVanillaVisuals;
                bool optVis = !preserveVanilla && OptimizerCache.ModBossVisualReduction;

                bool killShake = OptimizerCache.DisableCalamityScreenshake && !preserveVanilla;
                SetBoolField(_cfgShakeField, killShake ? false : _origShake, _origShake);

                // Tier 2 (Balanced): disable heavy multi-RT SunShadows2 + Godrays + blurSamples
                // Tier 1 (Low) / BossStorm: also disable LiquidsToggle (saves 3+ full-screen PreserveContents RT copies) & DramaticEffects
                // Tier 0 (UltraLow/MaxFPS) / HeavyStress: also disable BeamingLights (allows EndCaptureEdit idle skip!), SkiesToggle, enable FocusMode
                bool trimTier2 = optVis && (tier <= 2 || boss || stress);
                bool trimTier1 = optVis && (tier <= 1 || boss || stress);
                bool trimTier0 = optVis && (tier == 0 || stress);

                SetBoolField(_cfgSunShadows2Field, trimTier2 ? false : _origSunShadows2, _origSunShadows2);
                SetBoolField(_cfgGodraysField, trimTier2 ? false : _origGodrays, _origGodrays);
                SetBoolField(_cfgLiquidsField, trimTier1 ? false : _origLiquids, _origLiquids);
                SetBoolField(_cfgDramaticField, trimTier1 ? false : _origDramatic, _origDramatic);
                SetBoolField(_cfgBeamingLightsField, trimTier0 ? false : _origBeamingLights, _origBeamingLights);
                SetBoolField(_cfgSkiesField, trimTier0 ? false : _origSkies, _origSkies);
                SetBoolField(_cfgFocusModeField, trimTier0 ? true : _origFocusMode, _origFocusMode);

                if (_cfgBlurSamplesField != null)
                {
                    int wantBlur = trimTier2 ? 0 : _origBlurSamples;
                    if ((int)_cfgBlurSamplesField.GetValue(_cfgInstance) != wantBlur)
                    {
                        _cfgBlurSamplesField.SetValue(_cfgInstance, wantBlur);
                        if (wantBlur != _origBlurSamples) _cfgApplied = true;
                    }
                }
            }
            catch { }
        }

        private static void SetBoolField(FieldInfo field, bool target, bool orig)
        {
            if (field == null || _cfgInstance == null)
                return;

            if ((bool)field.GetValue(_cfgInstance) != target)
            {
                field.SetValue(_cfgInstance, target);
                if (target != orig) _cfgApplied = true;
            }
        }

        private static void RestoreClientConfig()
        {
            if (!_cfgApplied || _cfgInstance == null || !_hasOrigCfg)
                return;

            try
            {
                _cfgShakeField?.SetValue(_cfgInstance, _origShake);
                _cfgBeamingLightsField?.SetValue(_cfgInstance, _origBeamingLights);
                _cfgGodraysField?.SetValue(_cfgInstance, _origGodrays);
                _cfgSunShadows2Field?.SetValue(_cfgInstance, _origSunShadows2);
                _cfgLiquidsField?.SetValue(_cfgInstance, _origLiquids);
                _cfgSkiesField?.SetValue(_cfgInstance, _origSkies);
                _cfgDramaticField?.SetValue(_cfgInstance, _origDramatic);
                _cfgFocusModeField?.SetValue(_cfgInstance, _origFocusMode);
                _cfgBlurSamplesField?.SetValue(_cfgInstance, _origBlurSamples);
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
            _hasOrigCfg = false;
            _cfgApplied = false;
            _lastCfgRev = uint.MaxValue;
            SnapshotOriginalsFrom(saved);
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreClientConfig();
            _smearNeedsClear = false;
        }

        public override void Unload()
        {
            RestoreClientConfig();

            _active = false;
            _getShockCircleCount = null;
            _getLegacyParticlesCount = null;
            _getLegacyBlackParticlesCount = null;
            _getV2AdditiveCount = null;
            _getV2AlphaCount = null;
            _getSmearParticleCount = null;
            _smearNeedsClear = false;
            _getLiquidsToggle = null;
            _getDrawBlackSea = null;
            _getSurfaceLiquidLen = null;
            _getDayLightEase = null;
            _getGrassBladeIndex = null;
            _getPlacedOverlaysCount = null;
            _getOverlayDrawData = null;
            _outlineNpcFlag = 0UL;
            _getOutlineSystemInstance = null;
            _getCanDrawNpcOutlines = null;
            _setCanDrawNpcOutlines = null;
            _getBeamingLights = null;
            _getCanRenderPostFx = null;
            _getScreenEffectSysInstance = null;
            _getScreenEffectsArray = null;
            _getScreenEffectActive = null;

            _cfgType = null;
            _cfgInstance = null;
            _cfgShakeField = null;
            _cfgBeamingLightsField = null;
            _cfgGodraysField = null;
            _cfgSunShadows2Field = null;
            _cfgLiquidsField = null;
            _cfgSkiesField = null;
            _cfgDramaticField = null;
            _cfgFocusModeField = null;
            _cfgBlurSamplesField = null;
            _hasOrigCfg = false;
            _cfgApplied = false;
            _lastCfgRev = uint.MaxValue;
            _lastCfgTier = -1;
            _lastCfgBoss = false;
            _lastCfgStress = false;
        }

        // =====================================================================
        // Helpers
        // =====================================================================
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

        private static Func<object, int> CompileInstanceCollectionCountGetter(Type ownerType, FieldInfo field)
        {
            PropertyInfo countProp = field.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;

            ParameterExpression selfParam = Expression.Parameter(typeof(object), "s");
            ParameterExpression local = Expression.Variable(field.FieldType, "col");
            Expression body = Expression.Block(
                new[] { local },
                Expression.Assign(local, Expression.Field(Expression.Convert(selfParam, ownerType), field)),
                Expression.Condition(
                    Expression.ReferenceEqual(local, Expression.Constant(null, field.FieldType)),
                    Expression.Constant(0),
                    Expression.Property(local, countProp)));

            return Expression.Lambda<Func<object, int>>(body, selfParam).Compile(OptimizerCache.PreferInterpretedExpressions);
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
    }
}
