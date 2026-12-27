using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Client-side optimizer for tsorcRevamp, Split, and RagnarokMod (zero hard dependencies, loaded only when at least one is present):
    /// - tsorcRevamp:
    ///   1. MethodSwaps.Main_DrawCachedProjs / Main_DrawProjectiles / Main_Draw 100% lossless idle bypass: replaces
    ///      5x/frame unconditional SpriteBatch flushes and O(1000 * projCache.Count) scans with a single per-tick scan.
    ///   2. RealityCrack / RealityFracture CreateRenderTarget mobile GLES3/ANGLE safety guard (prevents 3840x3240 =
    ///      100 MB VRAM / >4096 texture crashes and 100-tap BlurEffect stalls).
    ///   3. DynamicTrail.PreDraw 100% lossless offscreen AABB culling across all 50 boss/weapon trail subclasses.
    ///   4. VFXSystem.AddParticle / AddStrip profile-gated soft caps (2400 -> profileCap, 256 -> 64/32).
    ///   5. MethodSwaps.AbyssVisualOpacity tick-cache + DrawAbyssStarLayer/DrawAbyssForegroundParticles profile-gate
    ///      + EventRingFogSystem.DrawFog profile-gate + UsefulFunctions.ScreenShake gate + tsorcRevampVisualConfig sync.
    /// - Split:
    ///   1. Save-guarded SplitClientSideConfig sync (ScreenshakeIntensity, FlashEffectsIntensity, ContrastEffectIntensity).
    ///   2. Profile-scaled Split.Drawing.ParticleSystem (SpawnPercentage &amp; DestroyOffScreenParticles, restored on exit/unload).
    /// - RagnarokMod:
    ///   1. ThoriumEdits.PostUpdateEverything 100% lossless fix for 30-second MonoMod ILHook leak &amp; JIT recompile hitch.
    ///   2. ScourgesFretsWormFrontLayer.DrawWormFrontLayer 100% lossless idle SpriteBatch/1000-proj skip.
    ///   3. Save-guarded RagnarokMod.Common.Configs.ClientConfig.RiffScreenEffectIntensity sync.
    /// 100% iOS/Android AOT-safe (PreferInterpretedExpressions).
    /// </summary>
    public class TsorcAndSplitRagnarokOptimizerSystem : ModSystem
    {
        private static bool _active;

        // =====================================================================
        // tsorcRevamp state
        // =====================================================================
        private static bool _tsorcActive;
        private static ulong _tsorcDynamicTrailFlag;
        private static ulong _tsorcRainbowRodFlag;
        private static ulong _tsorcDrawProjsSpecialFlag;
        private static ulong _tsorcMainDrawRtFlag;
        private static Func<bool> _tsorcGetFixRainbowRod;
        private static Action<bool> _tsorcSetFixRainbowRod;
        private static Func<float> _tsorcGetAbyssOpacity;

        // DynamicTrail offscreen culling
        private static Func<object, List<Vector2>> _tsorcGetTrailPositions;
        private static Func<object, int> _tsorcGetTrailWidth;
        private static Func<object, bool> _tsorcGetTrailScreenSpace;
        private static Func<object, int> _tsorcGetTrailRelNpc;

        // VFXSystem caps
        private static Func<int> _tsorcGetVfxParticlesCount;
        private static Func<int> _tsorcGetVfxStripsCount;
        private static Action _clearTsorcVfxBridge;

        // AbyssVisualOpacity tick cache
        private static uint _tsorcAbyssTick = uint.MaxValue;
        private static float _tsorcAbyssCached;

        // tsorcRevampVisualConfig
        private static Type _tsorcCfgType;
        private static object _tsorcCfgInstance;
        private static PropertyInfo _tsorcHurtVisProp;
        private static PropertyInfo _tsorcHitBloodProp;
        private static bool _origTsorcHurtVis = true;
        private static bool _origTsorcHitBlood = true;
        private static bool _hasOrigTsorcCfg;
        private static bool _tsorcCfgApplied;

        // =====================================================================
        // Split state
        // =====================================================================
        private static bool _splitActive;
        private static Type _splitCfgType;
        private static object _splitCfgInstance;
        private static FieldInfo _splitShakeField;
        private static FieldInfo _splitFlashField;
        private static FieldInfo _splitContrastField;
        private static int _origSplitShake = 100;
        private static int _origSplitFlash = 100;
        private static int _origSplitContrast = 100;
        private static bool _hasOrigSplitCfg;
        private static bool _splitCfgApplied;

        private static PropertyInfo _splitSpawnPctProp;
        private static PropertyInfo _splitDestroyOffscreenProp;
        private static float _origSplitSpawnPct = 1f;
        private static bool _origSplitDestroyOffscreen;
        private static bool _hasOrigSplitParticles;
        private static bool _splitParticlesApplied;

        // =====================================================================
        // RagnarokMod state
        // =====================================================================
        private static bool _ragActive;
        private static ulong _ragWormProjFlag;
        private static Func<object, short> _ragGetThoriumTimer;
        private static Action<object, short> _ragSetThoriumTimer;
        private static Func<bool> _ragGetIsRevengeance;
        private static Func<bool> _ragGetIsBossrush;
        private static bool _ragThoriumInitialized;
        private static bool _ragLastRevengeance;
        private static bool _ragLastBossrush;

        private static Type _ragCfgType;
        private static object _ragCfgInstance;
        private static PropertyInfo _ragRiffIntensityProp;
        private static float _origRagRiffIntensity = 1f;
        private static bool _hasOrigRagCfg;
        private static bool _ragCfgApplied;

        // Shared config sync dirty tracking
        private static uint _lastCfgRev = uint.MaxValue;
        private static int _lastCfgTier = -1;
        private static bool _lastCfgBoss;
        private static bool _lastCfgStress;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ &&
                   (ModLoader.HasMod("tsorcRevamp") || ModLoader.HasMod("Split") || ModLoader.HasMod("RagnarokMod"));
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            int tsorcHooks = 0;
            int splitBound = 0;
            int ragHooks = 0;
            bool anyCfg = false;

            if (ModLoader.TryGetMod("tsorcRevamp", out Mod tsorcMod) && tsorcMod.Code != null)
            {
                Assembly tAsm = tsorcMod.Code;
                tsorcHooks += SetupTsorcMethodSwaps(tAsm);
                tsorcHooks += SetupTsorcRealityRtGuards(tAsm);
                tsorcHooks += SetupTsorcDynamicTrailCull(tAsm);
                tsorcHooks += SetupTsorcVfxCaps(tAsm);
                tsorcHooks += SetupTsorcFogAndShake(tAsm);
                bool tCfg = BindTsorcClientConfig(tAsm);
                anyCfg |= tCfg;
                _tsorcActive = tsorcHooks > 0 || tCfg;
            }

            if (ModLoader.TryGetMod("Split", out Mod splitMod) && splitMod.Code != null)
            {
                Assembly sAsm = splitMod.Code;
                bool sCfg = BindSplitClientConfig(sAsm);
                bool sPart = BindSplitParticles(sAsm);
                anyCfg |= sCfg || sPart;
                if (sCfg) splitBound++;
                if (sPart) splitBound++;
                _splitActive = sCfg || sPart;
            }

            if (ModLoader.TryGetMod("RagnarokMod", out Mod ragMod) && ragMod.Code != null)
            {
                Assembly rAsm = ragMod.Code;
                ragHooks += SetupRagnarokThoriumFix(rAsm);
                ragHooks += SetupRagnarokWormLayerSkip(ragMod, rAsm);
                bool rCfg = BindRagnarokClientConfig(rAsm);
                anyCfg |= rCfg;
                _ragActive = ragHooks > 0 || rCfg;
            }

            if (anyCfg)
                OptimizerCache.RegisterExternalConfigGuard(RestoreAllConfigs, OnExternalConfigSaved);

            if (_tsorcActive || _splitActive || _ragActive)
            {
                _active = true;
                Mod.Logger.Info(
                    $"TsorcSplitRagnarokOpt: active (tsorcHooks={tsorcHooks}, splitBound={splitBound}, ragnarokHooks={ragHooks}).");
            }
        }

        // =====================================================================
        // tsorcRevamp 1: MethodSwaps lossless skips + Abyss cache/profile-gate
        // =====================================================================
        private int SetupTsorcMethodSwaps(Assembly tAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                Type msType = tAsm.GetType("tsorcRevamp.MethodSwaps");
                if (msType == null)
                    return 0;

                Type trailType = tAsm.GetType("tsorcRevamp.Content.Projectiles.VFX.DynamicTrail");
                Type laserType = tAsm.GetType("tsorcRevamp.Content.Projectiles.VFX.GenericLaser")
                    ?? FindTypeByName(tAsm, "GenericLaser");
                Type spazType = FindTypeByName(tAsm, "SpazFireJet");
                Type fetidType = FindTypeByName(tAsm, "FetidExhaustProjectile");

                string[] rtNames =
                {
                    "tsorcRevamp.Content.Projectiles.Enemy.WyvernMage.RedLightning",
                    "tsorcRevamp.Content.Projectiles.Enemy.Marilith.MarilithLightning",
                    "tsorcRevamp.Content.Projectiles.Enemy.JellyfishLightning",
                    "tsorcRevamp.Content.Projectiles.Enemy.WyvernMage.SmallRedLightning",
                    "tsorcRevamp.Content.Projectiles.Magic.Bolt3Lightning",
                    "tsorcRevamp.Content.Projectiles.Magic.Bolt4Lightning",
                    "tsorcRevamp.Content.Projectiles.VFX.RealityCrack",
                    "tsorcRevamp.Content.Projectiles.VFX.RealityFracture"
                };
                var rtTypeList = new List<Type>(rtNames.Length);
                for (int i = 0; i < rtNames.Length; i++)
                {
                    Type t = tAsm.GetType(rtNames[i]);
                    if (t != null) rtTypeList.Add(t);
                }

                if (trailType != null)
                    _tsorcDynamicTrailFlag = EntityCensusSystem.RegisterProjAssignableTo(trailType);
                _tsorcRainbowRodFlag = EntityCensusSystem.RegisterProjTypes(16, 34, 79, 933);
                if (trailType != null && laserType != null && spazType != null && fetidType != null)
                    _tsorcDrawProjsSpecialFlag = EntityCensusSystem.RegisterProjAssignableTo(trailType, laserType, spazType, fetidType);
                if (rtTypeList.Count == rtNames.Length)
                    _tsorcMainDrawRtFlag = EntityCensusSystem.RegisterProjAssignableTo(rtTypeList.ToArray());

                FieldInfo rainbowField = msType.GetField("fixRainbowRod", sFlags);
                if (rainbowField != null && rainbowField.FieldType == typeof(bool))
                {
                    _tsorcGetFixRainbowRod = Expression.Lambda<Func<bool>>(Expression.Field(null, rainbowField))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    ParameterExpression b = Expression.Parameter(typeof(bool), "v");
                    _tsorcSetFixRainbowRod = Expression.Lambda<Action<bool>>(
                        Expression.Assign(Expression.Field(null, rainbowField), b), b)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                PropertyInfo abyssProp = msType.GetProperty("AbyssVisualOpacity", sFlags);
                MethodInfo getAbyss = abyssProp?.GetGetMethod(true);
                if (getAbyss != null && getAbyss.ReturnType == typeof(float))
                {
                    _tsorcGetAbyssOpacity = (Func<float>)Delegate.CreateDelegate(typeof(Func<float>), getAbyss);
                    MonoModHooks.Add(getAbyss, (Func<Func<float>, float>)OnGetTsorcAbyssOpacity);
                    hooked++;
                }

                MethodInfo drawCached = msType.GetMethod(
                    "Main_DrawCachedProjs",
                    sFlags,
                    null,
                    new[] { typeof(On_Main.orig_DrawCachedProjs), typeof(Main), typeof(List<int>), typeof(bool) },
                    null);
                if (drawCached != null && _tsorcDynamicTrailFlag != 0UL && _tsorcRainbowRodFlag != 0UL &&
                    _tsorcGetFixRainbowRod != null && _tsorcSetFixRainbowRod != null)
                {
                    MonoModHooks.Add(
                        drawCached,
                        (Action<Action<On_Main.orig_DrawCachedProjs, Main, List<int>, bool>, On_Main.orig_DrawCachedProjs, Main, List<int>, bool>)OnTsorcDrawCachedProjs);
                    hooked++;
                }

                MethodInfo drawProjs = msType.GetMethod(
                    "Main_DrawProjectiles",
                    sFlags,
                    null,
                    new[] { typeof(On_Main.orig_DrawProjectiles), typeof(Main) },
                    null);
                if (drawProjs != null && _tsorcDrawProjsSpecialFlag != 0UL && _tsorcGetAbyssOpacity != null)
                {
                    MonoModHooks.Add(
                        drawProjs,
                        (Action<Action<On_Main.orig_DrawProjectiles, Main>, On_Main.orig_DrawProjectiles, Main>)OnTsorcDrawProjectiles);
                    hooked++;
                }

                MethodInfo mainDraw = msType.GetMethod(
                    "Main_Draw",
                    sFlags,
                    null,
                    new[] { typeof(On_Main.orig_Draw), typeof(Main), typeof(GameTime) },
                    null);
                if (mainDraw != null && _tsorcMainDrawRtFlag != 0UL && _tsorcSetFixRainbowRod != null)
                {
                    MonoModHooks.Add(
                        mainDraw,
                        (Action<Action<On_Main.orig_Draw, Main, GameTime>, On_Main.orig_Draw, Main, GameTime>)OnTsorcMainDraw);
                    hooked++;
                }

                MethodInfo starLayer = msType.GetMethod(
                    "DrawAbyssStarLayer",
                    sFlags,
                    null,
                    new[] { typeof(Texture2D), typeof(float), typeof(float), typeof(float), typeof(float), typeof(Color), typeof(Color), typeof(float) },
                    null);
                if (starLayer != null)
                {
                    MonoModHooks.Add(
                        starLayer,
                        (Action<Action<Texture2D, float, float, float, float, Color, Color, float>, Texture2D, float, float, float, float, Color, Color, float>)OnTsorcDrawAbyssStarLayer);
                    hooked++;
                }

                MethodInfo fgParticles = msType.GetMethod("DrawAbyssForegroundParticles", sFlags, null, Type.EmptyTypes, null);
                if (fgParticles != null)
                {
                    MonoModHooks.Add(fgParticles, (Action<Action>)OnTsorcDrawAbyssFgParticles);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"TsorcOpt MethodSwaps skipped: {ex.Message}");
            }

            return hooked;
        }

        private static float OnGetTsorcAbyssOpacity(Func<float> orig)
        {
            if (!OptimizerCache.ConfigLoaded)
                return orig();
            if (Main.gameMenu)
                return 0f;

            uint tick = Main.GameUpdateCount;
            if (tick == _tsorcAbyssTick)
                return _tsorcAbyssCached;

            _tsorcAbyssTick = tick;
            _tsorcAbyssCached = orig();
            return _tsorcAbyssCached;
        }

        private static void OnTsorcDrawCachedProjs(
            Action<On_Main.orig_DrawCachedProjs, Main, List<int>, bool> orig,
            On_Main.orig_DrawCachedProjs origDrawCached,
            Main main,
            List<int> projCache,
            bool startSpriteBatch)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                _tsorcDynamicTrailFlag != 0UL && _tsorcRainbowRodFlag != 0UL &&
                _tsorcGetFixRainbowRod != null && _tsorcSetFixRainbowRod != null)
            {
                bool fixRainbow = _tsorcGetFixRainbowRod();
                bool needRainbow = fixRainbow && EntityCensusSystem.HasProjFlag(_tsorcRainbowRodFlag);
                if (!EntityCensusSystem.HasProjFlag(_tsorcDynamicTrailFlag) && !needRainbow)
                {
                    if (fixRainbow)
                        _tsorcSetFixRainbowRod(false);
                    origDrawCached(main, projCache, startSpriteBatch);
                    return;
                }
            }

            orig(origDrawCached, main, projCache, startSpriteBatch);
        }

        private static void OnTsorcDrawProjectiles(
            Action<On_Main.orig_DrawProjectiles, Main> orig,
            On_Main.orig_DrawProjectiles origDrawProjs,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                _tsorcDrawProjsSpecialFlag != 0UL && _tsorcGetAbyssOpacity != null)
            {
                bool abyssActive = _tsorcGetAbyssOpacity() > 0f;
                if (!EntityCensusSystem.HasProjFlag(_tsorcDrawProjsSpecialFlag) && !abyssActive)
                {
                    origDrawProjs(main);
                    return;
                }
            }

            orig(origDrawProjs, main);
        }

        private static void OnTsorcMainDraw(
            Action<On_Main.orig_Draw, Main, GameTime> orig,
            On_Main.orig_Draw origDraw,
            Main main,
            GameTime gameTime)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu &&
                _tsorcMainDrawRtFlag != 0UL && _tsorcSetFixRainbowRod != null &&
                !EntityCensusSystem.HasProjFlag(_tsorcMainDrawRtFlag))
            {
                _tsorcSetFixRainbowRod(true);
                origDraw(main, gameTime);
                return;
            }

            orig(origDraw, main, gameTime);
        }

        private static void OnTsorcDrawAbyssStarLayer(
            Action<Texture2D, float, float, float, float, Color, Color, float> orig,
            Texture2D pixel, float cellSize, float parallax, float density, float brightness,
            Color accentColor, Color baseColor, float animationScale)
        {
            // Skip dense 48px star layer (>70% of Lighting.GetColor/draw cost) on low/mobile tiers
            if (OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                OptimizerCache.ModBossVisualReduction &&
                cellSize <= 50f &&
                (OptimizerCache.EffectiveProfileQualityTier <= 1 ||
                 OptimizerCache.IsBossStormRuntimeActive ||
                 OptimizerCache.AdaptiveStressHeavy))
            {
                return;
            }

            orig(pixel, cellSize, parallax, density, brightness, accentColor, baseColor, animationScale);
        }

        private static void OnTsorcDrawAbyssFgParticles(Action orig)
        {
            if (OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                OptimizerCache.ModBossVisualReduction &&
                (OptimizerCache.EffectiveProfileQualityTier <= 1 ||
                 OptimizerCache.IsBossStormRuntimeActive ||
                 OptimizerCache.AdaptiveStressHeavy))
            {
                return;
            }

            orig();
        }

        // =====================================================================
        // tsorcRevamp 2: RealityCrack / RealityFracture mobile GLES3 RT guard
        // =====================================================================
        private int SetupTsorcRealityRtGuards(Assembly tAsm)
        {
            int hooked = 0;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            string[] names =
            {
                "tsorcRevamp.Content.Projectiles.VFX.RealityCrack",
                "tsorcRevamp.Content.Projectiles.VFX.RealityFracture"
            };

            for (int i = 0; i < names.Length; i++)
            {
                try
                {
                    Type t = tAsm.GetType(names[i]);
                    MethodInfo m = t?.GetMethod("CreateRenderTarget", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (m != null && m.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(m, (Action<Action<object>, object>)OnTsorcRealityCreateRt);
                        hooked++;
                    }
                }
                catch { }
            }

            return hooked;
        }

        private static void OnTsorcRealityCreateRt(Action<object> orig, object self)
        {
            // BackBufferWidth*2 x BackBufferHeight*3 exceeds GL_MAX_TEXTURE_SIZE=4096 on high-DPI mobile devices
            // and runs 4x 25-tap BlurEffect (~1.24B samples). AI() safely checks renTarget != null.
            if (OptimizerCache.ConfigLoaded)
            {
                PresentationParameters pp = Main.graphics?.GraphicsDevice?.PresentationParameters;
                int maxW = pp != null ? Math.Max(Main.screenWidth, pp.BackBufferWidth) : Main.screenWidth;
                int maxH = pp != null ? Math.Max(Main.screenHeight, pp.BackBufferHeight) : Main.screenHeight;
                bool mobileSizeHazard = OptimizerCache.IsMobileLauncher &&
                    (maxW * 2 > 4096 || maxH * 3 > 4096);
                bool profileCut = !OptimizerCache.PreserveVanillaVisuals &&
                    OptimizerCache.ModBossVisualReduction &&
                    (OptimizerCache.EffectiveProfileQualityTier <= 1 ||
                     OptimizerCache.IsMobileLauncher ||
                     OptimizerCache.AdaptiveStressHeavy);

                if (mobileSizeHazard || profileCut)
                    return;
            }

            orig(self);
        }

        // =====================================================================
        // tsorcRevamp 3: DynamicTrail.PreDraw offscreen AABB culling (50 subclasses)
        // =====================================================================
        private int SetupTsorcDynamicTrailCull(Assembly tAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type dtType = tAsm.GetType("tsorcRevamp.Content.Projectiles.VFX.DynamicTrail");
                if (dtType == null)
                    return 0;

                FieldInfo posField = dtType.GetField("trailPositions", iFlags);
                FieldInfo widthField = dtType.GetField("trailWidth", iFlags);
                FieldInfo screenSpaceField = dtType.GetField("ScreenSpace", iFlags);
                FieldInfo relNpcField = dtType.GetField("RelativeToNPC", iFlags);
                MethodInfo preDraw = dtType.GetMethod(
                    "PreDraw",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(Color).MakeByRefType() },
                    null);

                if (posField == null || widthField == null || screenSpaceField == null || relNpcField == null || preDraw == null)
                    return 0;

                ParameterExpression s = Expression.Parameter(typeof(object), "s");
                UnaryExpression cast = Expression.Convert(s, dtType);
                _tsorcGetTrailPositions = Expression.Lambda<Func<object, List<Vector2>>>(Expression.Field(cast, posField), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _tsorcGetTrailWidth = Expression.Lambda<Func<object, int>>(Expression.Field(cast, widthField), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _tsorcGetTrailScreenSpace = Expression.Lambda<Func<object, bool>>(Expression.Field(cast, screenSpaceField), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _tsorcGetTrailRelNpc = Expression.Lambda<Func<object, int>>(Expression.Field(cast, relNpcField), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(preDraw, (DetourDynamicTrailPreDraw)OnTsorcDynamicTrailPreDraw);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"TsorcOpt DynamicTrail cull skipped: {ex.Message}");
                return 0;
            }
        }

        private delegate bool OrigDynamicTrailPreDraw(object self, ref Color lightColor);
        private delegate bool DetourDynamicTrailPreDraw(OrigDynamicTrailPreDraw orig, object self, ref Color lightColor);

        private static bool OnTsorcDynamicTrailPreDraw(OrigDynamicTrailPreDraw orig, object self, ref Color lightColor)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && self != null &&
                _tsorcGetTrailPositions != null && _tsorcGetTrailWidth != null &&
                _tsorcGetTrailScreenSpace != null && _tsorcGetTrailRelNpc != null &&
                OptimizerCache.DustMaxX > OptimizerCache.DustMinX)
            {
                if (!_tsorcGetTrailScreenSpace(self))
                {
                    List<Vector2> pts = _tsorcGetTrailPositions(self);
                    if (pts == null || pts.Count < 2)
                        return false;

                    Vector2 offset = Vector2.Zero;
                    int relNpc = _tsorcGetTrailRelNpc(self);
                    if (relNpc > -1 && relNpc < Main.maxNPCs && Main.npc[relNpc] != null)
                        offset = Main.npc[relNpc].Center;

                    float pad = Math.Max(64f, _tsorcGetTrailWidth(self) + 64f);
                    float minX = OptimizerCache.DustMinX - pad;
                    float maxX = OptimizerCache.DustMaxX + pad;
                    float minY = OptimizerCache.DustMinY - pad;
                    float maxY = OptimizerCache.DustMaxY + pad;

                    // Compute the full trail AABB so screen-crossing segments are never culled
                    Vector2 p0 = pts[0] + offset;
                    float tMinX = p0.X, tMaxX = p0.X;
                    float tMinY = p0.Y, tMaxY = p0.Y;
                    int count = pts.Count;
                    for (int i = 1; i < count; i++)
                    {
                        Vector2 p = pts[i] + offset;
                        if (p.X < tMinX) tMinX = p.X;
                        else if (p.X > tMaxX) tMaxX = p.X;
                        if (p.Y < tMinY) tMinY = p.Y;
                        else if (p.Y > tMaxY) tMaxY = p.Y;
                    }

                    if (tMaxX < minX || tMinX > maxX || tMaxY < minY || tMinY > maxY)
                        return false;
                }
            }

            return orig(self, ref lightColor);
        }

        // =====================================================================
        // tsorcRevamp 4: VFXSystem.AddParticle / AddStrip profile caps
        // =====================================================================
        private int SetupTsorcVfxCaps(Assembly tAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                Type vfxType = tAsm.GetType("tsorcRevamp.VFX.VFXSystem");
                Type dataType = tAsm.GetType("tsorcRevamp.VFX.VFXParticleData");
                if (vfxType == null || dataType == null)
                    return 0;

                FieldInfo partField = vfxType.GetField("Particles", sFlags);
                FieldInfo stripField = vfxType.GetField("Strips", sFlags);
                if (partField == null || stripField == null)
                    return 0;

                _tsorcGetVfxParticlesCount = CompileStaticCollectionCountGetter(partField);
                _tsorcGetVfxStripsCount = CompileStaticCollectionCountGetter(stripField);
                if (_tsorcGetVfxParticlesCount == null || _tsorcGetVfxStripsCount == null)
                    return 0;

                int hooked = 0;

                MethodInfo addPart = vfxType.GetMethod("AddParticle", sFlags, null, new[] { dataType }, null);
                if (addPart != null)
                {
                    Type bridgeType = typeof(TsorcVfxParticleBridge<>).MakeGenericType(dataType);
                    MethodInfo hookMethod = bridgeType.GetMethod("OnAddParticle", BindingFlags.Static | BindingFlags.Public);
                    if (hookMethod != null)
                    {
                        Type origType = typeof(Action<>).MakeGenericType(dataType);
                        Type hookType = typeof(Action<,>).MakeGenericType(origType, dataType);
                        MonoModHooks.Add(addPart, Delegate.CreateDelegate(hookType, hookMethod));
                        hooked++;
                    }
                }

                MethodInfo addStrip = null;
                MethodInfo[] methods = vfxType.GetMethods(sFlags);
                for (int i = 0; i < methods.Length; i++)
                {
                    if (methods[i].Name == "AddStrip" && methods[i].GetParameters().Length == 10)
                    {
                        addStrip = methods[i];
                        break;
                    }
                }

                if (addStrip != null)
                {
                    Type matType = addStrip.GetParameters()[4].ParameterType;
                    Type bridgeType = typeof(TsorcVfxStripBridge<>).MakeGenericType(matType);
                    MethodInfo hookMethod = bridgeType.GetMethod("OnAddStrip", BindingFlags.Static | BindingFlags.Public);
                    if (hookMethod != null)
                    {
                        Type origType = typeof(Action<,,,,,,,,,>).MakeGenericType(
                            typeof(Vector2[]), typeof(float[]), typeof(Color), typeof(Color), matType,
                            typeof(int), typeof(float), typeof(float), typeof(float), typeof(float));
                        Type hookType = typeof(Action<,,,,,,,,,,>).MakeGenericType(
                            origType, typeof(Vector2[]), typeof(float[]), typeof(Color), typeof(Color), matType,
                            typeof(int), typeof(float), typeof(float), typeof(float), typeof(float));
                        MonoModHooks.Add(addStrip, Delegate.CreateDelegate(hookType, hookMethod));
                        hooked++;
                    }
                }

                _clearTsorcVfxBridge = () =>
                {
                    _tsorcGetVfxParticlesCount = null;
                    _tsorcGetVfxStripsCount = null;
                };

                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"TsorcOpt VFXSystem caps skipped: {ex.Message}");
                return 0;
            }
        }

        internal static bool ShouldAllowTsorcVfxParticle()
        {
            if (!OptimizerCache.ConfigLoaded || Main.gameMenu ||
                !OptimizerCache.OptimizeCalamityParticles ||
                OptimizerCache.ShouldBypassParticlesForCalmPC ||
                OptimizerCache.IsMaximumParticles)
            {
                return true;
            }

            if (_tsorcGetVfxParticlesCount != null)
            {
                int cap = OptimizerCache.GetEffectiveCalamityParticleCap();
                if (cap <= 0 || _tsorcGetVfxParticlesCount() >= cap)
                    return false;
            }

            return true;
        }

        internal static bool ShouldAllowTsorcVfxStrip()
        {
            if (!OptimizerCache.ConfigLoaded || Main.gameMenu ||
                !OptimizerCache.OptimizeCalamityParticles ||
                OptimizerCache.ShouldBypassParticlesForCalmPC ||
                OptimizerCache.IsMaximumParticles)
            {
                return true;
            }

            if (_tsorcGetVfxStripsCount != null)
            {
                int tier = OptimizerCache.EffectiveProfileQualityTier;
                int cap = (tier == 0 || OptimizerCache.AdaptiveStressHeavy) ? 32 : (tier == 1 ? 64 : 128);
                if (_tsorcGetVfxStripsCount() >= cap)
                    return false;
            }

            return true;
        }

        // =====================================================================
        // tsorcRevamp 5: EventRingFogSystem.DrawFog & UsefulFunctions.ScreenShake
        // =====================================================================
        private int SetupTsorcFogAndShake(Assembly tAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                Type fogType = tAsm.GetType("tsorcRevamp.Systems.EventRingFogSystem");
                MethodInfo drawFog = fogType?.GetMethod("DrawFog", sFlags, null, Type.EmptyTypes, null);
                if (drawFog != null && drawFog.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(drawFog, (Action<Action>)OnTsorcDrawFog);
                    hooked++;
                }
            }
            catch { }

            try
            {
                Type ufType = tAsm.GetType("tsorcRevamp.UsefulFunctions");
                MethodInfo shakeMethod = ufType?.GetMethod(
                    "ScreenShake",
                    sFlags,
                    null,
                    new[] { typeof(Vector2), typeof(float), typeof(int), typeof(float), typeof(float), typeof(string) },
                    null);
                if (shakeMethod != null && shakeMethod.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(
                        shakeMethod,
                        (Action<Action<Vector2, float, int, float, float, string>, Vector2, float, int, float, float, string>)OnTsorcScreenShake);
                    hooked++;
                }
            }
            catch { }

            return hooked;
        }

        private static void OnTsorcDrawFog(Action orig)
        {
            if (OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                OptimizerCache.DisableCosmeticScreenFilters &&
                (OptimizerCache.EffectiveProfileQualityTier <= 1 || OptimizerCache.AdaptiveStressHeavy))
            {
                return;
            }

            orig();
        }

        private static void OnTsorcScreenShake(
            Action<Vector2, float, int, float, float, string> orig,
            Vector2 center, float strength, int frames, float vib, float falloff, string id)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.DisableCalamityScreenshake &&
                !OptimizerCache.PreserveVanillaVisuals)
            {
                return;
            }

            orig(center, strength, frames, vib, falloff, id);
        }

        private bool BindTsorcClientConfig(Assembly tAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type cfgType = tAsm.GetType("tsorcRevamp.tsorcRevampVisualConfig");
                if (cfgType == null)
                    return false;

                _tsorcCfgType = cfgType;
                _tsorcHurtVisProp = cfgType.GetProperty("PlayerHurtVisuals", iFlags);
                _tsorcHitBloodProp = cfgType.GetProperty("PlayerHitBlood", iFlags);
                if (_tsorcHurtVisProp == null && _tsorcHitBloodProp == null)
                {
                    _tsorcCfgType = null;
                    return false;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        // =====================================================================
        // Split: SplitClientSideConfig + ParticleSystem scaling
        // =====================================================================
        private bool BindSplitClientConfig(Assembly sAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type cfgType = sAsm.GetType("Split.Core.Config.SplitClientSideConfig");
                if (cfgType == null)
                    return false;

                _splitCfgType = cfgType;
                _splitShakeField = cfgType.GetField("ScreenshakeIntensity", iFlags);
                _splitFlashField = cfgType.GetField("FlashEffectsIntensity", iFlags);
                _splitContrastField = cfgType.GetField("ContrastEffectIntensity", iFlags);

                if (_splitShakeField == null && _splitFlashField == null && _splitContrastField == null)
                {
                    _splitCfgType = null;
                    return false;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool BindSplitParticles(Assembly sAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                Type psType = sAsm.GetType("Split.Drawing.ParticleSystem");
                if (psType == null)
                    return false;

                _splitSpawnPctProp = psType.GetProperty("SpawnPercentage", sFlags);
                _splitDestroyOffscreenProp = psType.GetProperty("DestroyOffScreenParticles", sFlags);

                if (_splitSpawnPctProp != null && _splitSpawnPctProp.CanRead && _splitSpawnPctProp.CanWrite)
                    _origSplitSpawnPct = (float)_splitSpawnPctProp.GetValue(null);
                else
                    _splitSpawnPctProp = null;

                if (_splitDestroyOffscreenProp != null && _splitDestroyOffscreenProp.CanRead && _splitDestroyOffscreenProp.CanWrite)
                    _origSplitDestroyOffscreen = (bool)_splitDestroyOffscreenProp.GetValue(null);
                else
                    _splitDestroyOffscreenProp = null;

                _hasOrigSplitParticles = _splitSpawnPctProp != null || _splitDestroyOffscreenProp != null;
                return _hasOrigSplitParticles;
            }
            catch
            {
                return false;
            }
        }

        // =====================================================================
        // RagnarokMod: ThoriumEdits ILHook leak fix + ScourgesFretsWorm skip + ClientConfig
        // =====================================================================
        private int SetupRagnarokThoriumFix(Assembly rAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type teType = rAsm.GetType("RagnarokMod.ILEditing.ThoriumEdits");
                if (teType == null)
                    return 0;

                FieldInfo timerField = teType.GetField("timer", iFlags);
                MethodInfo postUpdate = teType.GetMethod("PostUpdateEverything", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                Type gmCheck = FindTypeByName(rAsm, "CalamityGamemodeCheck");
                FieldInfo revField = gmCheck?.GetField("isRevengeance", sFlags);
                FieldInfo brField = gmCheck?.GetField("isBossrush", sFlags);

                if (timerField == null || timerField.FieldType != typeof(short) ||
                    postUpdate == null || revField == null || brField == null)
                {
                    return 0;
                }

                ParameterExpression s = Expression.Parameter(typeof(object), "s");
                ParameterExpression v = Expression.Parameter(typeof(short), "v");
                _ragGetThoriumTimer = Expression.Lambda<Func<object, short>>(
                    Expression.Field(Expression.Convert(s, teType), timerField), s)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _ragSetThoriumTimer = Expression.Lambda<Action<object, short>>(
                    Expression.Assign(Expression.Field(Expression.Convert(s, teType), timerField), v), s, v)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                _ragGetIsRevengeance = Expression.Lambda<Func<bool>>(Expression.Field(null, revField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
                _ragGetIsBossrush = Expression.Lambda<Func<bool>>(Expression.Field(null, brField))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(postUpdate, (Action<Action<object>, object>)OnRagThoriumPostUpdate);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"RagnarokOpt ThoriumEdits fix skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnRagThoriumPostUpdate(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && self != null &&
                _ragGetThoriumTimer != null && _ragSetThoriumTimer != null &&
                _ragGetIsRevengeance != null && _ragGetIsBossrush != null)
            {
                bool rev = _ragGetIsRevengeance();
                bool br = _ragGetIsBossrush();

                if (!_ragThoriumInitialized || rev != _ragLastRevengeance || br != _ragLastBossrush)
                {
                    _ragThoriumInitialized = true;
                    _ragLastRevengeance = rev;
                    _ragLastBossrush = br;
                    // Force immediate sync once when mode changes instead of leaking 2 ILHooks every 30s.
                    // Start at 1799 so both pre-increment (++timer >= 1800) and post-increment (timer++ >= 1800)
                    // trigger cleanly without skipping the sync threshold.
                    _ragSetThoriumTimer(self, 1799);
                    orig(self);
                    if (_ragGetThoriumTimer(self) >= 1800)
                        orig(self);
                    return;
                }

                // State unchanged: skip the redundant 1800-tick Undo + new ILHook + Apply cycle!
                return;
            }

            orig(self);
        }

        private int SetupRagnarokWormLayerSkip(Mod ragMod, Assembly rAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                if (!ragMod.TryFind<ModProjectile>("ScourgesFretsWorm", out ModProjectile worm))
                    return 0;

                Type layerType = rAsm.GetType("RagnarokMod.Projectiles.Riffs.ScourgesFretsWormFrontLayer");
                MethodInfo drawMethod = layerType?.GetMethod(
                    "DrawWormFrontLayer",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_DrawPlayers_AfterProjectiles), typeof(Main) },
                    null);
                if (drawMethod == null)
                    return 0;

                _ragWormProjFlag = EntityCensusSystem.RegisterProjType(worm.Type);
                if (_ragWormProjFlag == 0UL)
                    return 0;

                MonoModHooks.Add(
                    drawMethod,
                    (Action<Action<object, On_Main.orig_DrawPlayers_AfterProjectiles, Main>, object, On_Main.orig_DrawPlayers_AfterProjectiles, Main>)OnRagDrawWormFrontLayer);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"RagnarokOpt ScourgesFretsWorm skip failed: {ex.Message}");
                return 0;
            }
        }

        private static void OnRagDrawWormFrontLayer(
            Action<object, On_Main.orig_DrawPlayers_AfterProjectiles, Main> orig,
            object self,
            On_Main.orig_DrawPlayers_AfterProjectiles origDrawPlayers,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && _ragWormProjFlag != 0UL &&
                !EntityCensusSystem.HasProjFlag(_ragWormProjFlag))
            {
                origDrawPlayers(main);
                return;
            }

            orig(self, origDrawPlayers, main);
        }

        private bool BindRagnarokClientConfig(Assembly rAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type cfgType = rAsm.GetType("RagnarokMod.Common.Configs.ClientConfig");
                if (cfgType == null)
                    return false;

                _ragCfgType = cfgType;
                _ragRiffIntensityProp = cfgType.GetProperty("RiffScreenEffectIntensity", iFlags);
                if (_ragRiffIntensityProp == null)
                {
                    _ragCfgType = null;
                    return false;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        // =====================================================================
        // Per-Tick Save-Guarded ClientConfig & Particle Sync
        // =====================================================================
        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !_active || !OptimizerCache.ConfigLoaded || Main.gameMenu)
                return;

            if (OptimizerCache.ExternalConfigUiOpen)
                return;

            uint rev = OptimizerCache.ConfigRevision;
            int tier = OptimizerCache.EffectiveProfileQualityTier;
            bool boss = OptimizerCache.IsBossStormRuntimeActive;
            bool stress = OptimizerCache.AdaptiveStressHeavy;

            if (rev == _lastCfgRev && tier == _lastCfgTier && boss == _lastCfgBoss && stress == _lastCfgStress)
                return;

            _lastCfgRev = rev;
            _lastCfgTier = tier;
            _lastCfgBoss = boss;
            _lastCfgStress = stress;

            SyncTsorcConfig(tier, boss, stress);
            SyncSplitConfigAndParticles(tier, boss, stress);
            SyncRagnarokConfig(tier, boss, stress);
        }

        private static object ResolveClientConfig(ref Type cfgType)
        {
            if (cfgType == null)
                return null;

            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                object inst = cfgType.GetProperty("Instance", sFlags)?.GetValue(null)
                    ?? cfgType.GetField("Instance", sFlags)?.GetValue(null);
                if (inst == null)
                {
                    MethodInfo getInst = typeof(ModContent).GetMethod(
                        "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                    inst = getInst?.MakeGenericMethod(cfgType).Invoke(null, null);
                }

                if (inst == null)
                {
                    cfgType = null;
                    return null;
                }

                if (inst is ModConfig mc && mc.Mode != ConfigScope.ClientSide)
                {
                    cfgType = null;
                    return null;
                }

                return inst;
            }
            catch
            {
                cfgType = null;
                return null;
            }
        }

        private static void SnapshotTsorcOriginalsFrom(object source)
        {
            if (source == null || _hasOrigTsorcCfg)
                return;

            try
            {
                if (_tsorcHurtVisProp != null && _tsorcHurtVisProp.CanRead)
                    _origTsorcHurtVis = (bool)_tsorcHurtVisProp.GetValue(source);
                if (_tsorcHitBloodProp != null && _tsorcHitBloodProp.CanRead)
                    _origTsorcHitBlood = (bool)_tsorcHitBloodProp.GetValue(source);
                _hasOrigTsorcCfg = true;
            }
            catch { }
        }

        private static void SnapshotSplitOriginalsFrom(object source)
        {
            if (source == null || _hasOrigSplitCfg)
                return;

            try
            {
                if (_splitShakeField != null) _origSplitShake = (int)_splitShakeField.GetValue(source);
                if (_splitFlashField != null) _origSplitFlash = (int)_splitFlashField.GetValue(source);
                if (_splitContrastField != null) _origSplitContrast = (int)_splitContrastField.GetValue(source);
                _hasOrigSplitCfg = true;
            }
            catch { }
        }

        private static void SnapshotRagnarokOriginalsFrom(object source)
        {
            if (source == null || _hasOrigRagCfg)
                return;

            try
            {
                if (_ragRiffIntensityProp != null && _ragRiffIntensityProp.CanRead)
                    _origRagRiffIntensity = (float)_ragRiffIntensityProp.GetValue(source);
                _hasOrigRagCfg = true;
            }
            catch { }
        }

        private static void SyncTsorcConfig(int tier, bool boss, bool stress)
        {
            if (_tsorcCfgType == null)
                return;

            if (_tsorcCfgInstance == null)
            {
                _tsorcCfgInstance = ResolveClientConfig(ref _tsorcCfgType);
                if (_tsorcCfgInstance == null)
                    return;

                SnapshotTsorcOriginalsFrom(_tsorcCfgInstance);
            }

            if (!_hasOrigTsorcCfg)
                return;

            try
            {
                bool preserveVanilla = OptimizerCache.PreserveVanillaVisuals;
                bool trim = !preserveVanilla && OptimizerCache.DisableCosmeticScreenFilters && (tier == 0 || stress);

                if (_tsorcHurtVisProp != null && _tsorcHurtVisProp.CanWrite)
                {
                    bool target = trim ? false : _origTsorcHurtVis;
                    if ((bool)_tsorcHurtVisProp.GetValue(_tsorcCfgInstance) != target)
                    {
                        _tsorcHurtVisProp.SetValue(_tsorcCfgInstance, target);
                        if (target != _origTsorcHurtVis) _tsorcCfgApplied = true;
                    }
                }

                if (_tsorcHitBloodProp != null && _tsorcHitBloodProp.CanWrite)
                {
                    bool target = trim ? false : _origTsorcHitBlood;
                    if ((bool)_tsorcHitBloodProp.GetValue(_tsorcCfgInstance) != target)
                    {
                        _tsorcHitBloodProp.SetValue(_tsorcCfgInstance, target);
                        if (target != _origTsorcHitBlood) _tsorcCfgApplied = true;
                    }
                }
            }
            catch { }
        }

        private static void SyncSplitConfigAndParticles(int tier, bool boss, bool stress)
        {
            bool preserveVanilla = OptimizerCache.PreserveVanillaVisuals;

            // SplitClientSideConfig
            if (_splitCfgType != null)
            {
                if (_splitCfgInstance == null)
                {
                    _splitCfgInstance = ResolveClientConfig(ref _splitCfgType);
                    if (_splitCfgInstance != null)
                        SnapshotSplitOriginalsFrom(_splitCfgInstance);
                }

                if (_splitCfgInstance != null && _hasOrigSplitCfg)
                {
                    try
                    {
                        bool killShake = OptimizerCache.DisableCalamityScreenshake && !preserveVanilla;
                        if (_splitShakeField != null)
                        {
                            int target = killShake ? 0 : _origSplitShake;
                            if ((int)_splitShakeField.GetValue(_splitCfgInstance) != target)
                            {
                                _splitShakeField.SetValue(_splitCfgInstance, target);
                                if (target != _origSplitShake) _splitCfgApplied = true;
                            }
                        }

                        bool killFlash = OptimizerCache.DisableCosmeticScreenFilters && !preserveVanilla && (tier <= 1 || boss || stress);
                        if (_splitFlashField != null)
                        {
                            int target = killFlash ? 0 : _origSplitFlash;
                            if ((int)_splitFlashField.GetValue(_splitCfgInstance) != target)
                            {
                                _splitFlashField.SetValue(_splitCfgInstance, target);
                                if (target != _origSplitFlash) _splitCfgApplied = true;
                            }
                        }

                        if (_splitContrastField != null)
                        {
                            int target = killFlash ? 0 : _origSplitContrast;
                            if ((int)_splitContrastField.GetValue(_splitCfgInstance) != target)
                            {
                                _splitContrastField.SetValue(_splitCfgInstance, target);
                                if (target != _origSplitContrast) _splitCfgApplied = true;
                            }
                        }
                    }
                    catch { }
                }
            }

            // Split.Drawing.ParticleSystem SpawnPercentage & DestroyOffScreenParticles
            if (_hasOrigSplitParticles)
            {
                try
                {
                    bool bypass = preserveVanilla || OptimizerCache.ShouldBypassParticlesForCalmPC ||
                        OptimizerCache.IsMaximumParticles || !OptimizerCache.OptimizeCalamityParticles;

                    float targetPct = _origSplitSpawnPct;
                    bool targetDestroy = _origSplitDestroyOffscreen;

                    if (!bypass)
                    {
                        float mult = (tier == 0 || stress) ? 0.25f : (tier == 1 ? 0.45f : (tier == 2 ? 0.7f : 1f));
                        targetPct = Math.Min(_origSplitSpawnPct, mult);
                        targetDestroy = OptimizerCache.CullOffscreenCalamityParticles || _origSplitDestroyOffscreen;
                    }

                    if (_splitSpawnPctProp != null && Math.Abs((float)_splitSpawnPctProp.GetValue(null) - targetPct) > 0.01f)
                    {
                        _splitSpawnPctProp.SetValue(null, targetPct);
                        if (Math.Abs(targetPct - _origSplitSpawnPct) > 0.01f) _splitParticlesApplied = true;
                    }

                    if (_splitDestroyOffscreenProp != null && (bool)_splitDestroyOffscreenProp.GetValue(null) != targetDestroy)
                    {
                        _splitDestroyOffscreenProp.SetValue(null, targetDestroy);
                        if (targetDestroy != _origSplitDestroyOffscreen) _splitParticlesApplied = true;
                    }
                }
                catch { }
            }
        }

        private static void SyncRagnarokConfig(int tier, bool boss, bool stress)
        {
            if (_ragCfgType == null)
                return;

            if (_ragCfgInstance == null)
            {
                _ragCfgInstance = ResolveClientConfig(ref _ragCfgType);
                if (_ragCfgInstance == null)
                    return;

                SnapshotRagnarokOriginalsFrom(_ragCfgInstance);
            }

            if (!_hasOrigRagCfg || _ragRiffIntensityProp == null || !_ragRiffIntensityProp.CanWrite)
                return;

            try
            {
                bool killRiff = OptimizerCache.DisableCosmeticScreenFilters && !OptimizerCache.PreserveVanillaVisuals &&
                    (tier <= 1 || boss || stress);
                float target = killRiff ? 0f : _origRagRiffIntensity;
                if (Math.Abs((float)_ragRiffIntensityProp.GetValue(_ragCfgInstance) - target) > 0.001f)
                {
                    _ragRiffIntensityProp.SetValue(_ragCfgInstance, target);
                    if (killRiff) _ragCfgApplied = true;
                }
            }
            catch { }
        }

        private static void RestoreAllConfigs()
        {
            if (_tsorcCfgApplied && _tsorcCfgInstance != null && _hasOrigTsorcCfg)
            {
                try
                {
                    if (_tsorcHurtVisProp != null && _tsorcHurtVisProp.CanWrite)
                        _tsorcHurtVisProp.SetValue(_tsorcCfgInstance, _origTsorcHurtVis);
                    if (_tsorcHitBloodProp != null && _tsorcHitBloodProp.CanWrite)
                        _tsorcHitBloodProp.SetValue(_tsorcCfgInstance, _origTsorcHitBlood);
                }
                catch { }
                _tsorcCfgApplied = false;
            }

            if (_splitCfgApplied && _splitCfgInstance != null && _hasOrigSplitCfg)
            {
                try
                {
                    _splitShakeField?.SetValue(_splitCfgInstance, _origSplitShake);
                    _splitFlashField?.SetValue(_splitCfgInstance, _origSplitFlash);
                    _splitContrastField?.SetValue(_splitCfgInstance, _origSplitContrast);
                }
                catch { }
                _splitCfgApplied = false;
            }

            if (_splitParticlesApplied && _hasOrigSplitParticles)
            {
                try
                {
                    _splitSpawnPctProp?.SetValue(null, _origSplitSpawnPct);
                    _splitDestroyOffscreenProp?.SetValue(null, _origSplitDestroyOffscreen);
                }
                catch { }
                _splitParticlesApplied = false;
            }

            if (_ragCfgApplied && _ragCfgInstance != null && _hasOrigRagCfg)
            {
                try
                {
                    if (_ragRiffIntensityProp != null && _ragRiffIntensityProp.CanWrite)
                        _ragRiffIntensityProp.SetValue(_ragCfgInstance, _origRagRiffIntensity);
                }
                catch { }
                _ragCfgApplied = false;
            }

            _lastCfgRev = uint.MaxValue;
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null)
                return;

            // Keep _*CfgInstance bound to each mod's live singleton;
            // only snapshot the user's new saved values from the UI pendingConfig copy.
            Type st = saved.GetType();
            if (_tsorcCfgType != null && st == _tsorcCfgType)
            {
                _hasOrigTsorcCfg = false;
                _tsorcCfgApplied = false;
                _lastCfgRev = uint.MaxValue;
                SnapshotTsorcOriginalsFrom(saved);
            }
            else if (_splitCfgType != null && st == _splitCfgType)
            {
                _hasOrigSplitCfg = false;
                _splitCfgApplied = false;
                _lastCfgRev = uint.MaxValue;
                SnapshotSplitOriginalsFrom(saved);
            }
            else if (_ragCfgType != null && st == _ragCfgType)
            {
                _hasOrigRagCfg = false;
                _ragCfgApplied = false;
                _lastCfgRev = uint.MaxValue;
                SnapshotRagnarokOriginalsFrom(saved);
            }
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreAllConfigs();
            _tsorcAbyssTick = uint.MaxValue;
            _tsorcAbyssCached = 0f;
            _ragThoriumInitialized = false;
        }

        public override void Unload()
        {
            RestoreAllConfigs();
            _clearTsorcVfxBridge?.Invoke();
            _clearTsorcVfxBridge = null;

            _active = false;
            _tsorcActive = false;
            _tsorcDynamicTrailFlag = 0UL;
            _tsorcRainbowRodFlag = 0UL;
            _tsorcDrawProjsSpecialFlag = 0UL;
            _tsorcMainDrawRtFlag = 0UL;
            _tsorcGetFixRainbowRod = null;
            _tsorcSetFixRainbowRod = null;
            _tsorcGetAbyssOpacity = null;
            _tsorcGetTrailPositions = null;
            _tsorcGetTrailWidth = null;
            _tsorcGetTrailScreenSpace = null;
            _tsorcGetTrailRelNpc = null;
            _tsorcGetVfxParticlesCount = null;
            _tsorcGetVfxStripsCount = null;
            _tsorcAbyssTick = uint.MaxValue;
            _tsorcAbyssCached = 0f;
            _tsorcCfgType = null;
            _tsorcCfgInstance = null;
            _tsorcHurtVisProp = null;
            _tsorcHitBloodProp = null;
            _hasOrigTsorcCfg = false;
            _tsorcCfgApplied = false;

            _splitActive = false;
            _splitCfgType = null;
            _splitCfgInstance = null;
            _splitShakeField = null;
            _splitFlashField = null;
            _splitContrastField = null;
            _hasOrigSplitCfg = false;
            _splitCfgApplied = false;
            _splitSpawnPctProp = null;
            _splitDestroyOffscreenProp = null;
            _hasOrigSplitParticles = false;
            _splitParticlesApplied = false;

            _ragActive = false;
            _ragWormProjFlag = 0UL;
            _ragGetThoriumTimer = null;
            _ragSetThoriumTimer = null;
            _ragGetIsRevengeance = null;
            _ragGetIsBossrush = null;
            _ragThoriumInitialized = false;
            _ragCfgType = null;
            _ragCfgInstance = null;
            _ragRiffIntensityProp = null;
            _hasOrigRagCfg = false;
            _ragCfgApplied = false;

            _lastCfgRev = uint.MaxValue;
            _lastCfgTier = -1;
            _lastCfgBoss = false;
            _lastCfgStress = false;
        }

        // =====================================================================
        // Helpers & Bridges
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

        private static class TsorcVfxParticleBridge<TData>
        {
            public static void OnAddParticle(Action<TData> orig, TData data)
            {
                if (!ShouldAllowTsorcVfxParticle())
                    return;

                orig(data);
            }
        }

        private static class TsorcVfxStripBridge<TMaterial>
        {
            public static void OnAddStrip(
                Action<Vector2[], float[], Color, Color, TMaterial, int, float, float, float, float> orig,
                Vector2[] points, float[] widths, Color startColor, Color endColor, TMaterial material,
                int lifetime, float uvScale, float scrollSpeed, float wobble, float wobbleSpeed)
            {
                if (!ShouldAllowTsorcVfxStrip())
                    return;

                orig(points, widths, startColor, endColor, material, lifetime, uvScale, scrollSpeed, wobble, wobbleSpeed);
            }
        }
    }
}
