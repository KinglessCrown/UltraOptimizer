using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Renderers;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Dedicated weak-referenced optimizer for FargowiltasSouls (Fargo's Souls: Returnal v2.0+):
    /// 1. Direct-Draw RenderTrail Bypass (FargoSoulsUtil.RenderTrail - 76 weapon &amp; boss deathray/trail callers):
    ///    Eliminates per-call half-res RenderTarget rent, GPU RT switch, full clear, and 2x fullscreen blit
    ///    (saving 96 RT switches/frame during 48 SparklingLoveDeathray2 beams) while keeping every beam 100% visible.
    ///    Profile-gated (auto-disabled on Flagship/PC high-end &amp; Vanilla Backend) and live-toggleable (/uo fargotrails).
    /// 2. BaseDeathray.CutTiles Storm Guard:
    ///    Caps multi-beam PlotTileLine tile checks to 4/tick on mobile profiles without touching damage or hitboxes.
    /// 3. Unified Particle System Hooks (GlobalParticleSystem + BlendingSmoke / Sand / Scream manual handlers):
    ///    - Spawn-time hook on AddParticleToSystem covering all 25+ Fargo particle pools &amp; 6 emitters:
    ///      fixes Fargo's own IPooledParticle.RestInPool() pool leak on rejection, culls off-screen spawns,
    ///      enforces ParticleProfile caps (including same-tick bursts) and low-tier stride, while preserving
    ///      HallowEnchantBarrierParticle &amp; ScreamParticle indicators.
    ///    - Lossless idle &amp; empty-layer skips on PrepareTargets, DrawParticlesToTargets, DrawTargetAtLayer,
    ///      DrawTargets, UpdateParticleSystems, and all 3 manual handlers (eliminates empty RT switches/blits
    ///      and up to 33 empty SpriteBatch flushes/frame across all 11 DrawLayers).
    ///    - Periodic off-screen &amp; over-cap trimming across regular, pixelated, and manual particle pools.
    /// 4. Metaball System Hooks (MetaballSystem + all 8 *MetaballParticle.SpawnParticle methods):
    ///    - Lossless zero-alloc idle skips on PreUpdateEntities, PrepareMetaballs, and DrawMetaballs
    ///      (eliminates 60Hz LINQ + 7 per-frame closures/LINQ allocations when idle).
    ///    - Spawn-time off-screen culling &amp; caps on all 8 metaball particle types + periodic trimming + world-unload clear.
    /// 5. FargowiltasSouls.Core.ClientConfig sync (ParticleLimit &amp; ScreenshakeStrength, cleanly restored).
    /// Zero hard dependencies, 100% iOS/Android AOT-safe (PreferInterpretedExpressions), zero MobilePerfSuite overlap.
    /// </summary>
    public class FargoSoulsOptimizerSystem : ModSystem
    {
        // 1. Direct-Draw RenderTrail state
        private delegate void OrigRenderTrail(
            Vector2[] positions,
            Func<float, float> widthFunction,
            Func<float, Color> colorFunction,
            Vector2 offset,
            Effect shader,
            int smoothingSegments,
            BlendState blendState);

        private delegate void HookRenderTrail(
            OrigRenderTrail orig,
            Vector2[] positions,
            Func<float, float> widthFunction,
            Func<float, Color> colorFunction,
            Vector2 offset,
            Effect shader,
            int smoothingSegments,
            BlendState blendState);

        private static Action<IReadOnlyList<Vector3>, Func<float, float>, Func<float, Color>, Effect, int, BlendState, Matrix> _directDrawTrail;
        private static readonly List<Vector3> _trailScratch = new(32);
        private static Matrix _cachedOrthoProj;
        private static int _cachedOrthoW;
        private static int _cachedOrthoH;
        private static bool _directTrailFaulted;
        private static int _fargoOffscreenRtDepth;

        // 2. BaseDeathray.CutTiles storm guard state
        private static uint _cutTilesTick = uint.MaxValue;
        private static int _cutTilesThisTick;

        // 3. GlobalParticleSystem + Manual Handlers bridge cleanup & trim delegates
        private static Action _clearParticleBridge;
        private static Action<int, bool, float, float, float, float> _trimParticles;
        private static Action _resetParticleHint;

        // 4. MetaballSystem + 8 *MetaballParticle hooks & trimmers
        private static IParticlePoolTrimmer[] _metaballTrimmers = Array.Empty<IParticlePoolTrimmer>();
        private static Action[] _metaballClearers = Array.Empty<Action>();
        private static Func<int>[] _metaballCountGetters = Array.Empty<Func<int>>();
        private static Func<IList> _getMetaballsList;
        private static Func<object, bool> _getMetaballShouldRender;
        private static Action _clearMetaballBridge;
        private static Action _clearDrawAtLayerBridge;

        // 5. FargowiltasSouls.Core.ClientConfig sync state (never touches server-side SoulConfig)
        private static Type _fargoConfigType;
        private static object _fargoConfigInstance;
        private static MemberInfo _fargoParticleLimitMember;
        private static MemberInfo _fargoScreenshakeMember;
        private static int _origFargoParticleLimit;
        private static bool _hasOrigFargoParticleLimit;
        private static int _lastAppliedFargoParticleLimit = -1;
        private static float _origFargoScreenshake;
        private static bool _hasOrigFargoScreenshake;
        private static bool _hasAppliedFargoShake;
        private static bool _lastFargoShakeDisabled;
        private static bool _lastBossState;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("FargowiltasSouls");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.HasFargoSouls = false;
            OptimizerCache.FargoSoulsHooksInstalled = 0;
            OptimizerCache.FargoDirectTrailHookLoaded = false;

            if (!ModLoader.TryGetMod("FargowiltasSouls", out Mod fargoMod) || fargoMod.Code == null)
                return;

            OptimizerCache.HasFargoSouls = true;
            Assembly fargoAsm = fargoMod.Code;
            Assembly daybreakAsm = ModLoader.TryGetMod("Daybreak", out Mod dbMod) ? dbMod.Code : null;

            int totalHooks = 0;
            int trailHooks = SetupRenderTrailDirectDraw(fargoAsm, daybreakAsm);
            totalHooks += trailHooks;
            int offscreenGuards = trailHooks > 0 ? SetupOffscreenRtGuards(fargoAsm) : 0;
            totalHooks += offscreenGuards;
            int cutHooks = SetupBaseDeathrayCutTiles(fargoAsm);
            totalHooks += cutHooks;
            int particleHooks = SetupParticleSystemOptimizations(fargoAsm);
            totalHooks += particleHooks;
            int metaballHooks = SetupMetaballOptimizations(fargoAsm);
            totalHooks += metaballHooks;
            int drawLayerHooks = SetupDrawAtLayerOptimizations(fargoAsm);
            totalHooks += drawLayerHooks;
            SetupClientConfigSync(fargoAsm);

            OptimizerCache.FargoSoulsHooksInstalled = totalHooks;
            OptimizerCache.FargoDirectTrailHookLoaded = trailHooks > 0;

            if (totalHooks > 0)
                PatchHealthRegistry.RecordActive("Fargo.SoulsOpt", "FargowiltasSouls", totalHooks);
            if (trailHooks > 0)
                PatchHealthRegistry.RecordActive("Fargo.DirectTrails", "FargowiltasSouls", trailHooks + offscreenGuards);
            else if (daybreakAsm != null)
                PatchHealthRegistry.RecordAutoDisabled("Fargo.DirectTrails", "FargowiltasSouls", "RenderTrail signature changed", Mod);

            if (_fargoConfigType != null)
                OptimizerCache.RegisterExternalConfigGuard(RestoreFargoClientConfig, OnExternalConfigSaved);

            Mod.Logger.Info(
                $"FargoSoulsOpt: active ({totalHooks} hook(s): directTrail={trailHooks}, offscreenGuard={offscreenGuards}, cutTiles={cutHooks}, " +
                $"particles={particleHooks}, metaballs={metaballHooks}, drawLayers={drawLayerHooks}, metaballTrimmers={_metaballTrimmers.Length}, " +
                $"clientConfig={_fargoConfigInstance != null}).");
        }

        // =====================================================================
        // 1. FargoSoulsUtil.RenderTrail Direct-Draw Bypass (All 76 Callers)
        // =====================================================================
        private int SetupRenderTrailDirectDraw(Assembly fargoAsm, Assembly daybreakAsm)
        {
            if (daybreakAsm == null)
                return 0;

            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type utilType = fargoAsm.GetType("FargowiltasSouls.FargoSoulsUtil");
                MethodInfo renderTrail = utilType?.GetMethod(
                    "RenderTrail",
                    sFlags,
                    null,
                    new[]
                    {
                        typeof(Vector2[]),
                        typeof(Func<float, float>),
                        typeof(Func<float, Color>),
                        typeof(Vector2),
                        typeof(Effect),
                        typeof(int),
                        typeof(BlendState)
                    },
                    null);
                if (renderTrail == null || renderTrail.ReturnType != typeof(void))
                    return 0;

                Type sbExtType = daybreakAsm.GetType("Daybreak.Common.Rendering.SpriteBatchSnapshotExtensions");
                Type sbSnapType = daybreakAsm.GetType("Daybreak.Common.Rendering.SpriteBatchSnapshot");
                if (sbExtType == null || sbSnapType == null)
                {
                    var dbAlc = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(daybreakAsm);
                    IEnumerable<Assembly> searchAsms = dbAlc != null
                        ? dbAlc.Assemblies
                        : AppDomain.CurrentDomain.GetAssemblies();
                    foreach (Assembly asm in searchAsms)
                    {
                        if (asm != null && string.Equals(asm.GetName().Name, "Daybreak.Rendering.V1", StringComparison.Ordinal))
                        {
                            sbExtType ??= asm.GetType("Daybreak.Rendering.V1.SpriteBatchSnapshotExtensions");
                            sbSnapType ??= asm.GetType("Daybreak.Rendering.V1.SpriteBatchSnapshot");
                            break;
                        }
                    }
                }
                Type stripBuilderType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.TriangleStripBuilder");
                Type meshCacheType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.PrimitiveMeshCache");
                Type pooledMeshType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.PooledPrimitiveMesh");
                Type meshViewType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.PrimitiveMeshView");
                Type rendererType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.SanePrimitiveRenderer");
                Type capStyleType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.StripCapStyle");
                Type joinStyleType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.StripJoinStyle");
                Type curveType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.StripCurveType");
                Type attenType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Primitives.StripWidthAttenuation");

                if (sbExtType == null || sbSnapType == null || stripBuilderType == null ||
                    meshCacheType == null || pooledMeshType == null || meshViewType == null ||
                    rendererType == null || capStyleType == null || joinStyleType == null ||
                    curveType == null || attenType == null)
                {
                    return 0;
                }

                MethodInfo endSnap = sbExtType.GetMethod("End", sFlags, null, new[] { typeof(SpriteBatch), sbSnapType.MakeByRefType() }, null);
                MethodInfo beginSnap = sbExtType.GetMethod("Begin", sFlags, null, new[] { typeof(SpriteBatch), sbSnapType.MakeByRefType() }, null);
                PropertyInfo sharedCacheProp = meshCacheType.GetProperty("Shared", sFlags);
                MethodInfo buildStrip = stripBuilderType.GetMethod(
                    "BuildStripPooled",
                    sFlags,
                    null,
                    new[]
                    {
                        typeof(IReadOnlyList<Vector3>),
                        typeof(Func<float, float>),
                        typeof(Func<float, Color>),
                        meshCacheType,
                        typeof(Func<float, float>),
                        typeof(Vector3?),
                        typeof(int),
                        capStyleType,
                        capStyleType,
                        typeof(int),
                        joinStyleType,
                        typeof(bool),
                        curveType,
                        attenType
                    },
                    null);
                PropertyInfo viewProp = pooledMeshType.GetProperty("View", iFlags);
                MethodInfo meshDispose = pooledMeshType.GetMethod("Dispose", iFlags, null, Type.EmptyTypes, null);
                MethodInfo drawMesh = rendererType.GetMethod(
                    "DrawMesh",
                    sFlags,
                    null,
                    new[]
                    {
                        typeof(Matrix).MakeByRefType(),
                        typeof(Matrix).MakeByRefType(),
                        typeof(Matrix).MakeByRefType(),
                        meshViewType.MakeByRefType(),
                        typeof(Effect),
                        typeof(string),
                        typeof(RasterizerState),
                        typeof(DepthStencilState),
                        typeof(BlendState)
                    },
                    null);

                PropertyInfo mainTransformProp = typeof(Main).GetProperty("Transform", sFlags);
                FieldInfo mainSpriteBatchField = typeof(Main).GetField("spriteBatch", sFlags);
                FieldInfo mainGraphicsField = typeof(Main).GetField("graphics", sFlags);
                PropertyInfo gdProp = typeof(GraphicsDeviceManager).GetProperty("GraphicsDevice", iFlags);
                PropertyInfo samplersProp = typeof(GraphicsDevice).GetProperty("SamplerStates", iFlags);
                PropertyInfo samplerItemProp = typeof(SamplerStateCollection).GetProperty("Item", iFlags, null, typeof(SamplerState), new[] { typeof(int) }, null);

                MethodInfo samplerGet = samplerItemProp?.GetGetMethod();
                MethodInfo samplerSet = samplerItemProp?.GetSetMethod();

                if (endSnap == null || beginSnap == null || sharedCacheProp == null || buildStrip == null ||
                    viewProp == null || meshDispose == null || drawMesh == null ||
                    mainTransformProp == null || mainSpriteBatchField == null || mainGraphicsField == null ||
                    gdProp == null || samplersProp == null || samplerGet == null || samplerSet == null)
                {
                    return 0;
                }

                // Compile zero-boxing direct-draw pipeline:
                //   SpriteBatchSnapshotExtensions.End(Main.spriteBatch, out snap);
                //   try {
                //       mesh = TriangleStripBuilder.BuildStripPooled(...);
                //       try {
                //           prevSampler = gd.SamplerStates[0];
                //           gd.SamplerStates[0] = SamplerState.PointWrap;
                //           try { SanePrimitiveRenderer.DrawMesh(in world, in view, in proj, in meshView, shader, "uTransformMatrix", CullNone, None, blendState); }
                //           finally { if (prevSampler != null) gd.SamplerStates[0] = prevSampler; }
                //       } finally { mesh.Dispose(); }
                //   } finally { SpriteBatchSnapshotExtensions.Begin(Main.spriteBatch, in snap); }
                ParameterExpression pPts = Expression.Parameter(typeof(IReadOnlyList<Vector3>), "pts");
                ParameterExpression pWidth = Expression.Parameter(typeof(Func<float, float>), "widthFunc");
                ParameterExpression pColor = Expression.Parameter(typeof(Func<float, Color>), "colorFunc");
                ParameterExpression pShader = Expression.Parameter(typeof(Effect), "shader");
                ParameterExpression pSmooth = Expression.Parameter(typeof(int), "smooth");
                ParameterExpression pBlend = Expression.Parameter(typeof(BlendState), "blend");
                ParameterExpression pProj = Expression.Parameter(typeof(Matrix), "proj");

                ParameterExpression vSnap = Expression.Variable(sbSnapType, "snap");
                ParameterExpression vMesh = Expression.Variable(pooledMeshType, "mesh");
                ParameterExpression vViewMesh = Expression.Variable(meshViewType, "meshView");
                ParameterExpression vWorld = Expression.Variable(typeof(Matrix), "world");
                ParameterExpression vView = Expression.Variable(typeof(Matrix), "view");
                ParameterExpression vSamplers = Expression.Variable(typeof(SamplerStateCollection), "samplers");
                ParameterExpression vPrevSampler = Expression.Variable(typeof(SamplerState), "prevSampler");

                Expression sbExpr = Expression.Field(null, mainSpriteBatchField);
                Expression gdExpr = Expression.Property(Expression.Field(null, mainGraphicsField), gdProp);

                Expression drawBlock = Expression.Block(
                    new[] { vViewMesh, vWorld, vView, vSamplers, vPrevSampler },
                    Expression.Assign(vViewMesh, Expression.Property(vMesh, viewProp)),
                    Expression.Assign(vWorld, Expression.Constant(Matrix.Identity)),
                    Expression.Assign(vView, Expression.Property(null, mainTransformProp)),
                    Expression.Assign(vSamplers, Expression.Property(gdExpr, samplersProp)),
                    Expression.Assign(vPrevSampler, Expression.Call(vSamplers, samplerGet, Expression.Constant(0))),
                    Expression.TryFinally(
                        Expression.Block(
                            Expression.Call(vSamplers, samplerSet, Expression.Constant(0), Expression.Constant(SamplerState.PointWrap, typeof(SamplerState))),
                            Expression.Call(
                                drawMesh,
                                vWorld,
                                vView,
                                pProj,
                                vViewMesh,
                                pShader,
                                Expression.Constant("uTransformMatrix"),
                                Expression.Constant(RasterizerState.CullNone, typeof(RasterizerState)),
                                Expression.Constant(DepthStencilState.None, typeof(DepthStencilState)),
                                pBlend)),
                        Expression.IfThen(
                            Expression.NotEqual(vPrevSampler, Expression.Constant(null, typeof(SamplerState))),
                            Expression.Call(vSamplers, samplerSet, Expression.Constant(0), vPrevSampler))));

                Expression buildMeshCall = Expression.Call(
                    buildStrip,
                    pPts,
                    pWidth,
                    pColor,
                    Expression.Property(null, sharedCacheProp),
                    Expression.Constant(null, typeof(Func<float, float>)),
                    Expression.Constant(null, typeof(Vector3?)),
                    pSmooth,
                    Expression.Constant(Enum.ToObject(capStyleType, 0), capStyleType),
                    Expression.Constant(Enum.ToObject(capStyleType, 0), capStyleType),
                    Expression.Constant(8),
                    Expression.Constant(Enum.ToObject(joinStyleType, 0), joinStyleType),
                    Expression.Constant(true),
                    Expression.Constant(Enum.ToObject(curveType, 1), curveType),
                    Expression.Constant(Enum.ToObject(attenType, 0), attenType));

                Expression fullBody = Expression.Block(
                    new[] { vSnap, vMesh },
                    Expression.Call(endSnap, sbExpr, vSnap),
                    Expression.TryFinally(
                        Expression.Block(
                            Expression.Assign(vMesh, buildMeshCall),
                            Expression.TryFinally(
                                drawBlock,
                                Expression.Call(vMesh, meshDispose))),
                        Expression.Call(beginSnap, sbExpr, vSnap)));

                _directDrawTrail = Expression.Lambda<Action<IReadOnlyList<Vector3>, Func<float, float>, Func<float, Color>, Effect, int, BlendState, Matrix>>(
                    fullBody, pPts, pWidth, pColor, pShader, pSmooth, pBlend, pProj)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(renderTrail, (HookRenderTrail)OnRenderTrail);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"FargoSoulsOpt RenderTrail direct-draw skipped: {ex.Message}");
                _directDrawTrail = null;
                return 0;
            }
        }

        private int SetupOffscreenRtGuards(Assembly fargoAsm)
        {
            int hooked = 0;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            (string TypeName, string MethodName)[] targets =
            {
                ("FargowiltasSouls.Common.Graphics.Renderers.EridanusDeathrayRenderer", "PrepareDeathrayTarget"),
                ("FargowiltasSouls.Common.Graphics.Renderers.FlameFieldRenderer", "PrepareTarget")
            };

            for (int i = 0; i < targets.Length; i++)
            {
                try
                {
                    Type t = fargoAsm.GetType(targets[i].TypeName);
                    MethodInfo m = t?.GetMethod(targets[i].MethodName, iFlags, null, new[] { typeof(GameTime) }, null);
                    if (m != null && m.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(m, (Action<Action<object, GameTime>, object, GameTime>)OnFargoOffscreenRtPass);
                        hooked++;
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"FargoSoulsOpt offscreen guard '{targets[i].MethodName}' skipped: {ex.Message}");
                }
            }

            return hooked;
        }

        private static void OnFargoOffscreenRtPass(Action<object, GameTime> orig, object self, GameTime gameTime)
        {
            _fargoOffscreenRtDepth++;
            try
            {
                orig(self, gameTime);
            }
            finally
            {
                _fargoOffscreenRtDepth--;
            }
        }

        private static void OnRenderTrail(
            OrigRenderTrail orig,
            Vector2[] positions,
            Func<float, float> widthFunction,
            Func<float, Color> colorFunction,
            Vector2 offset,
            Effect shader,
            int smoothingSegments,
            BlendState blendState)
        {
            Player lp = Main.LocalPlayer;
            if (_directTrailFaulted ||
                _directDrawTrail == null ||
                _fargoOffscreenRtDepth > 0 ||
                Main.gameMenu ||
                (lp != null && lp.gravDir == -1f) ||
                !OptimizerCache.ConfigLoaded ||
                !OptimizerCache.ShouldUseFargoDirectTrails ||
                shader == null)
            {
                orig(positions, widthFunction, colorFunction, offset, shader, smoothingSegments, blendState);
                return;
            }

            if (positions == null || positions.Length < 2)
                return;

            // Convert to screen-space Vector3 list (reused static buffer -> 0 GC alloc)
            // while computing trail AABB for safe off-screen culling.
            List<Vector3> pts = _trailScratch;
            pts.Clear();

            float sx = Main.screenPosition.X - offset.X;
            float sy = Main.screenPosition.Y - offset.Y;
            float minX = float.MaxValue;
            float maxX = float.MinValue;
            float minY = float.MaxValue;
            float maxY = float.MinValue;

            for (int i = 0; i < positions.Length; i++)
            {
                Vector2 p = positions[i];
                if (p.X == 0f && p.Y == 0f)
                    continue;

                float vx = p.X - sx;
                float vy = p.Y - sy;
                if (vx < minX) minX = vx;
                if (vx > maxX) maxX = vx;
                if (vy < minY) minY = vy;
                if (vy > maxY) maxY = vy;
                pts.Add(new Vector3(vx, vy, 0f));
            }

            if (pts.Count < 2)
            {
                pts.Clear();
                return;
            }

            // Safe zoom-aware AABB viewport check (expands automatically when zoomed out < 1.0x;
            // long beams that cross the viewport have minX < -padX && maxX > screenW + padX and are NEVER culled).
            Vector2 zoom = Main.GameViewMatrix?.Zoom ?? Vector2.One;
            float zx = zoom.X > 0.1f ? Math.Min(zoom.X, 1f) : 1f;
            float zy = zoom.Y > 0.1f ? Math.Min(zoom.Y, 1f) : 1f;
            float padX = 360f + ((Main.screenWidth / zx) - Main.screenWidth) * 0.5f;
            float padY = 360f + ((Main.screenHeight / zy) - Main.screenHeight) * 0.5f;
            if (maxX < -padX || minX > Main.screenWidth + padX || maxY < -padY || minY > Main.screenHeight + padY)
            {
                pts.Clear();
                return;
            }

            int effSmooth = smoothingSegments;
            int qTier = OptimizerCache.EffectiveProfileQualityTier;
            if (qTier >= 3 && effSmooth > 2)
                effSmooth = 2;
            else if (qTier == 2 && effSmooth > 4)
                effSmooth = 4;

            int sw = Main.screenWidth;
            int sh = Main.screenHeight;
            if (sw <= 0 || sh <= 0)
            {
                orig(positions, widthFunction, colorFunction, offset, shader, smoothingSegments, blendState);
                return;
            }
            if (sw != _cachedOrthoW || sh != _cachedOrthoH)
            {
                _cachedOrthoW = sw;
                _cachedOrthoH = sh;
                _cachedOrthoProj = Matrix.CreateOrthographicOffCenter(0f, sw, sh, 0f, -200f, 200f);
            }

            try
            {
                _directDrawTrail(pts, widthFunction, colorFunction, shader, effSmooth, blendState, _cachedOrthoProj);
            }
            catch (Exception ex)
            {
                _directTrailFaulted = true;
                ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>()?.Logger.Warn(
                    $"FargoSoulsOpt RenderTrail direct-draw faulted (falling back to vanilla RT): {ex.Message}");
                pts.Clear();
                orig(positions, widthFunction, colorFunction, offset, shader, smoothingSegments, blendState);
                return;
            }

            pts.Clear();
        }

        // =====================================================================
        // 2. BaseDeathray.CutTiles Storm Guard (Eliminates 6,000 tile scans/tick)
        // =====================================================================
        private int SetupBaseDeathrayCutTiles(Assembly fargoAsm)
        {
            try
            {
                Type baseRayType = fargoAsm.GetType("FargowiltasSouls.Content.Projectiles.Deathrays.BaseDeathray");
                MethodInfo cutTiles = baseRayType?.GetMethod(
                    "CutTiles",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    null,
                    Type.EmptyTypes,
                    null);

                if (cutTiles == null || cutTiles.ReturnType != typeof(void))
                    return 0;

                MonoModHooks.Add(cutTiles, (Action<Action<object>, object>)OnBaseDeathrayCutTiles);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"FargoSoulsOpt BaseDeathray.CutTiles guard skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnBaseDeathrayCutTiles(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded &&
                !Main.gameMenu &&
                OptimizerCache.ShouldThrottleFargoCutTiles)
            {
                uint tick = Main.GameUpdateCount;
                if (tick != _cutTilesTick)
                {
                    _cutTilesTick = tick;
                    _cutTilesThisTick = 0;
                }

                // Allow up to 4 beam CutTiles calls/tick (normal single beams still cut grass/pots,
                // while 48-beam Sparkling Love storms drop from ~6,000 PlotTileLine checks/tick to ~500).
                if (_cutTilesThisTick >= 4)
                    return;

                _cutTilesThisTick++;
            }

            orig(self);
        }

        // =====================================================================
        // 3. GlobalParticleSystem + Manual Handlers (All 25+ Pools & 6 Emitters)
        // =====================================================================
        private int SetupParticleSystemOptimizations(Assembly fargoAsm)
        {
            try
            {
                Type drawLayerType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Layering.DrawLayer");
                Type gpsType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ParticleCore.GlobalParticleSystem");
                Type baseParticleType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ParticleCore.BaseParticle");
                if (drawLayerType == null || !drawLayerType.IsEnum || gpsType == null || baseParticleType == null)
                    return 0;

                Type bridgeType = typeof(FargoParticleBridge<>).MakeGenericType(drawLayerType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                MethodInfo trimMethod = bridgeType.GetMethod("TrimPools", BindingFlags.Static | BindingFlags.Public);
                MethodInfo resetHintMethod = bridgeType.GetMethod("ResetHint", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || clearMethod == null || trimMethod == null || resetHintMethod == null)
                    return 0;

                object result = initMethod.Invoke(null, new object[] { fargoAsm, gpsType, baseParticleType });
                int hooked = result is int h ? h : 0;
                if (hooked > 0)
                {
                    _clearParticleBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);
                    _trimParticles = (Action<int, bool, float, float, float, float>)Delegate.CreateDelegate(
                        typeof(Action<int, bool, float, float, float, float>), trimMethod);
                    _resetParticleHint = (Action)Delegate.CreateDelegate(typeof(Action), resetHintMethod);
                }
                return hooked;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"FargoSoulsOpt GlobalParticleSystem hooks skipped: {ex.Message}");
                return 0;
            }
        }

        // =====================================================================
        // 4. MetaballSystem + All 8 *MetaballParticle.SpawnParticle Hooks
        // =====================================================================
        private static readonly (string TypeName, string PropName, int SigKind)[] MetaballSpecs =
        {
            ("FargowiltasSouls.Common.Graphics.Metaballs.CoffinMetaballParticle", "CoffinMetaball", 0),       // (Vector2, Vector2, float)
            ("FargowiltasSouls.Common.Graphics.Metaballs.CosmosMetaballParticle", "CosmosMetaball", 1),       // (Vector2, Vector2, float, float, float)
            ("FargowiltasSouls.Common.Graphics.Metaballs.GolemFlameMetaballParticle", "FlameMetaball", 0),    // (Vector2, Vector2, float)
            ("FargowiltasSouls.Common.Graphics.Metaballs.MutantEyeMetaballParticle", "MutantEyeMetaball", 2), // (Vector2, Vector2, float, float)
            ("FargowiltasSouls.Common.Graphics.Metaballs.PlanteraMetaballParticle", "PlanteraMetaball", 3),   // (Vector2, Vector2, float, bool)
            ("FargowiltasSouls.Common.Graphics.Metaballs.SkeletronMetaballParticle", "SkeletronMetaball", 3), // (Vector2, Vector2, float, bool)
            ("FargowiltasSouls.Common.Graphics.Metaballs.SpiritMetaballParticle", "SpiritMetaball", 0),       // (Vector2, Vector2, float)
            ("FargowiltasSouls.Common.Graphics.Metaballs.VortexMetaballParticle", "VortexMetaball", 0),       // (Vector2, Vector2, float)
        };

        private int SetupMetaballOptimizations(Assembly fargoAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            // 4a. MetaballSystem lossless idle skips (PreUpdateEntities, PrepareMetaballs, DrawMetaballs)
            try
            {
                Type mbSysType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.MetaballSystem");
                Type mbBaseType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Metaballs.Metaball");
                Type drawLayerType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Layering.DrawLayer");
                FieldInfo mbListField = mbSysType?.GetField("metaballs", sFlags);
                PropertyInfo shouldRenderProp = mbBaseType?.GetProperty("ShouldRender", iFlags);

                if (mbSysType != null && mbBaseType != null && mbListField != null &&
                    shouldRenderProp != null && shouldRenderProp.PropertyType == typeof(bool))
                {
                    _getMetaballsList = Expression.Lambda<Func<IList>>(
                        Expression.Convert(Expression.Field(null, mbListField), typeof(IList)))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);

                    ParameterExpression objP = Expression.Parameter(typeof(object), "m");
                    _getMetaballShouldRender = Expression.Lambda<Func<object, bool>>(
                        Expression.Property(Expression.Convert(objP, mbBaseType), shouldRenderProp),
                        objP).Compile(OptimizerCache.PreferInterpretedExpressions);

                    MethodInfo preUpd = mbSysType.GetMethod("PreUpdateEntities", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (preUpd != null && preUpd.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(preUpd, (Action<Action<object>, object>)OnMetaballPreUpdateEntities);
                        hooked++;
                    }

                    MethodInfo prepMb = mbSysType.GetMethod("PrepareMetaballs", iFlags | BindingFlags.DeclaredOnly, null, new[] { typeof(On_Main.orig_CheckMonoliths) }, null);
                    if (prepMb != null && prepMb.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(prepMb, (Action<Action<object, On_Main.orig_CheckMonoliths>, object, On_Main.orig_CheckMonoliths>)OnMetaballPrepare);
                        hooked++;
                    }

                    if (drawLayerType != null && drawLayerType.IsEnum)
                    {
                        MethodInfo drawMb = mbSysType.GetMethod("DrawMetaballs", sFlags, null, new[] { drawLayerType }, null);
                        if (drawMb != null && drawMb.ReturnType == typeof(void))
                        {
                            Type mbBridgeType = typeof(FargoMetaballDrawBridge<>).MakeGenericType(drawLayerType);
                            MethodInfo initMb = mbBridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                            MethodInfo clearMb = mbBridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                            if (initMb != null && clearMb != null && initMb.Invoke(null, new object[] { drawMb }) is bool ok && ok)
                            {
                                _clearMetaballBridge = (Action)Delegate.CreateDelegate(typeof(Action), clearMb);
                                hooked++;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"FargoSoulsOpt MetaballSystem idle hooks skipped: {ex.Message}");
            }

            // 4b. Spawn-time hooks + pool trimmers + world-unload clearers for all 8 *MetaballParticle types
            var trimmers = new List<IParticlePoolTrimmer>(MetaballSpecs.Length);
            var clearers = new List<Action>(MetaballSpecs.Length);
            var countGetters = new Func<int>[MetaballSpecs.Length];

            for (int idx = 0; idx < MetaballSpecs.Length; idx++)
            {
                var spec = MetaballSpecs[idx];
                try
                {
                    Type pType = fargoAsm.GetType(spec.TypeName);
                    if (pType == null)
                        continue;

                    PropertyInfo listProp = pType.GetProperty(spec.PropName, sFlags);
                    if (listProp == null)
                        continue;

                    IParticlePoolTrimmer trimmer = ParticlePoolFactory.TryCreateFromStaticMember(pType, listProp, spec.PropName);
                    if (trimmer != null)
                        trimmers.Add(trimmer);

                    Func<int> countGetter = CompileNullSafeStaticListCountGetter(listProp);
                    countGetters[idx] = countGetter;

                    Action clearer = CompileNullSafeStaticListClear(listProp);
                    if (clearer != null)
                        clearers.Add(clearer);

                    // Attach spawn-time gate on SpawnParticle
                    Type[] paramTypes = spec.SigKind switch
                    {
                        0 => new[] { typeof(Vector2), typeof(Vector2), typeof(float) },
                        1 => new[] { typeof(Vector2), typeof(Vector2), typeof(float), typeof(float), typeof(float) },
                        2 => new[] { typeof(Vector2), typeof(Vector2), typeof(float), typeof(float) },
                        _ => new[] { typeof(Vector2), typeof(Vector2), typeof(float), typeof(bool) }
                    };

                    MethodInfo spawnMethod = pType.GetMethod("SpawnParticle", sFlags, null, paramTypes, null);
                    if (spawnMethod != null && spawnMethod.ReturnType == typeof(void))
                    {
                        Delegate hookDel = GetStaticMetaballSpawnHook(idx);
                        if (hookDel != null)
                        {
                            MonoModHooks.Add(spawnMethod, hookDel);
                            hooked++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"FargoSoulsOpt metaball '{spec.PropName}' hook skipped: {ex.Message}");
                }
            }

            _metaballTrimmers = trimmers.ToArray();
            _metaballClearers = clearers.ToArray();
            _metaballCountGetters = countGetters;
            return hooked;
        }

        private static Delegate GetStaticMetaballSpawnHook(int idx)
        {
            return idx switch
            {
                0 => (Action<Action<Vector2, Vector2, float>, Vector2, Vector2, float>)OnSpawnMetaball0,
                1 => (Action<Action<Vector2, Vector2, float, float, float>, Vector2, Vector2, float, float, float>)OnSpawnMetaball1,
                2 => (Action<Action<Vector2, Vector2, float>, Vector2, Vector2, float>)OnSpawnMetaball2,
                3 => (Action<Action<Vector2, Vector2, float, float>, Vector2, Vector2, float, float>)OnSpawnMetaball3,
                4 => (Action<Action<Vector2, Vector2, float, bool>, Vector2, Vector2, float, bool>)OnSpawnMetaball4,
                5 => (Action<Action<Vector2, Vector2, float, bool>, Vector2, Vector2, float, bool>)OnSpawnMetaball5,
                6 => (Action<Action<Vector2, Vector2, float>, Vector2, Vector2, float>)OnSpawnMetaball6,
                7 => (Action<Action<Vector2, Vector2, float>, Vector2, Vector2, float>)OnSpawnMetaball7,
                _ => null
            };
        }

        private static void OnSpawnMetaball0(Action<Vector2, Vector2, float> orig, Vector2 center, Vector2 vel, float size) { if (ShouldAllowMetaballSpawn(0, center)) orig(center, vel, size); }
        private static void OnSpawnMetaball1(Action<Vector2, Vector2, float, float, float> orig, Vector2 center, Vector2 vel, float size, float grow, float rise) { if (ShouldAllowMetaballSpawn(1, center)) orig(center, vel, size, grow, rise); }
        private static void OnSpawnMetaball2(Action<Vector2, Vector2, float> orig, Vector2 center, Vector2 vel, float size) { if (ShouldAllowMetaballSpawn(2, center)) orig(center, vel, size); }
        private static void OnSpawnMetaball3(Action<Vector2, Vector2, float, float> orig, Vector2 center, Vector2 vel, float size, float grow) { if (ShouldAllowMetaballSpawn(3, center)) orig(center, vel, size, grow); }
        private static void OnSpawnMetaball4(Action<Vector2, Vector2, float, bool> orig, Vector2 center, Vector2 vel, float size, bool flag) { if (ShouldAllowMetaballSpawn(4, center)) orig(center, vel, size, flag); }
        private static void OnSpawnMetaball5(Action<Vector2, Vector2, float, bool> orig, Vector2 center, Vector2 vel, float size, bool flag) { if (ShouldAllowMetaballSpawn(5, center)) orig(center, vel, size, flag); }
        private static void OnSpawnMetaball6(Action<Vector2, Vector2, float> orig, Vector2 center, Vector2 vel, float size) { if (ShouldAllowMetaballSpawn(6, center)) orig(center, vel, size); }
        private static void OnSpawnMetaball7(Action<Vector2, Vector2, float> orig, Vector2 center, Vector2 vel, float size) { if (ShouldAllowMetaballSpawn(7, center)) orig(center, vel, size); }

        internal static bool HasAnyActiveMetaball()
        {
            if (_getMetaballsList == null || _getMetaballShouldRender == null)
                return true;

            IList list = _getMetaballsList();
            if (list == null)
                return false;

            int n = list.Count;
            for (int i = 0; i < n; i++)
            {
                object mb = list[i];
                if (mb != null && _getMetaballShouldRender(mb))
                    return true;
            }

            return false;
        }

        private static bool ShouldAllowMetaballSpawn(int specIdx, Vector2 center)
        {
            if (!OptimizerCache.ConfigLoaded ||
                !OptimizerCache.OptimizeFargoSouls ||
                Main.gameMenu)
            {
                return true;
            }

            if (OptimizerCache.ShouldBypassParticlesForCalmPC ||
                OptimizerCache.IsMaximumParticles ||
                OptimizerCache.PreserveVanillaVisuals ||
                OptimizerCache.EffectiveIsFlagshipOrPC)
            {
                return true;
            }

            if (OptimizerCache.CullOffscreenCalamityParticles &&
                (center.X != 0f || center.Y != 0f) &&
                (center.X < OptimizerCache.DustMinX - 180f ||
                 center.X > OptimizerCache.DustMaxX + 180f ||
                 center.Y < OptimizerCache.DustMinY - 180f ||
                 center.Y > OptimizerCache.DustMaxY + 180f))
            {
                return false;
            }

            if ((uint)specIdx < (uint)_metaballCountGetters.Length)
            {
                Func<int> getCount = _metaballCountGetters[specIdx];
                if (getCount != null)
                {
                    int cap = OptimizerCache.GetEffectiveCalamityMetaballCap();
                    if (getCount() >= cap)
                        return false;
                }
            }

            return true;
        }

        private static void OnMetaballPreUpdateEntities(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.OptimizeFargoSouls &&
                !Main.gameMenu &&
                !HasAnyActiveMetaball())
            {
                return;
            }

            orig(self);
        }

        private static void OnMetaballPrepare(
            Action<object, On_Main.orig_CheckMonoliths> orig,
            object self,
            On_Main.orig_CheckMonoliths innerOrig)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.OptimizeFargoSouls &&
                !Main.gameMenu &&
                !HasAnyActiveMetaball())
            {
                innerOrig();
                return;
            }

            orig(self, innerOrig);
        }

        // =====================================================================
        // 5. FargowiltasSouls.Core.ClientConfig Sync (ParticleLimit & Screenshake)
        // =====================================================================
        private void SetupClientConfigSync(Assembly fargoAsm)
        {
            try
            {
                _fargoConfigType = fargoAsm.GetType("FargowiltasSouls.Core.ClientConfig");
                if (_fargoConfigType != null)
                {
                    const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    _fargoParticleLimitMember = (MemberInfo)_fargoConfigType.GetField("ParticleLimit", iFlags)
                        ?? _fargoConfigType.GetProperty("ParticleLimit", iFlags);
                    _fargoScreenshakeMember = (MemberInfo)_fargoConfigType.GetField("ScreenshakeStrength", iFlags)
                        ?? _fargoConfigType.GetProperty("ScreenshakeStrength", iFlags);
                    TryBindFargoConfig();
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"FargoSoulsOpt ClientConfig sync skipped: {ex.Message}");
                _fargoConfigType = null;
            }
        }

        private static bool TryBindFargoConfig()
        {
            if (_fargoConfigInstance != null)
                return true;
            if (_fargoConfigType == null || (_fargoParticleLimitMember == null && _fargoScreenshakeMember == null))
                return false;

            _fargoConfigInstance = ResolveModConfigInstance(_fargoConfigType);
            if (_fargoConfigInstance == null || (_fargoConfigInstance is ModConfig mc && mc.Mode != ConfigScope.ClientSide))
            {
                _fargoConfigInstance = null;
                _fargoConfigType = null;
                return false;
            }

            if (TryGetInt(_fargoParticleLimitMember, _fargoConfigInstance, out int pl))
            {
                _origFargoParticleLimit = pl;
                _hasOrigFargoParticleLimit = true;
            }
            if (TryGetFloat(_fargoScreenshakeMember, _fargoConfigInstance, out float ss))
            {
                _origFargoScreenshake = ss;
                _hasOrigFargoScreenshake = true;
            }
            return true;
        }

        private static void SyncFargoClientConfig()
        {
            if (_fargoConfigType == null || !TryBindFargoConfig())
                return;

            if (!OptimizerCache.OptimizeFargoSouls)
            {
                RestoreFargoClientConfig();
                return;
            }

            if (_fargoParticleLimitMember != null)
            {
                bool restoreOrig = OptimizerCache.ShouldBypassParticlesForCalmPC ||
                    OptimizerCache.IsMaximumParticles ||
                    OptimizerCache.PreserveVanillaVisuals ||
                    OptimizerCache.EffectiveIsFlagshipOrPC;
                int desired = restoreOrig
                    ? (_hasOrigFargoParticleLimit ? _origFargoParticleLimit : 2500)
                    : OptimizerCache.GetEffectiveFargoParticleLimit();

                if (_hasOrigFargoParticleLimit && desired > _origFargoParticleLimit)
                    desired = _origFargoParticleLimit;

                if (desired != _lastAppliedFargoParticleLimit)
                {
                    try
                    {
                        if (!restoreOrig || _lastAppliedFargoParticleLimit != -1)
                            SetInt(_fargoParticleLimitMember, _fargoConfigInstance, desired);
                        _lastAppliedFargoParticleLimit = desired;
                    }
                    catch { _fargoParticleLimitMember = null; }
                }
            }

            if (_fargoScreenshakeMember != null)
            {
                bool wantDisableShake = OptimizerCache.DisableScreenshake && !OptimizerCache.PreserveVanillaVisuals;
                if (!_hasAppliedFargoShake || wantDisableShake != _lastFargoShakeDisabled)
                {
                    try
                    {
                        if (wantDisableShake)
                            SetFloat(_fargoScreenshakeMember, _fargoConfigInstance, 0f);
                        else if (_hasOrigFargoScreenshake)
                            SetFloat(_fargoScreenshakeMember, _fargoConfigInstance, _origFargoScreenshake);

                        _lastFargoShakeDisabled = wantDisableShake;
                        _hasAppliedFargoShake = true;
                    }
                    catch { _fargoScreenshakeMember = null; }
                }
            }
        }

        private static void RestoreFargoClientConfig()
        {
            if (_fargoConfigInstance != null)
            {
                if (_lastAppliedFargoParticleLimit != -1 && _hasOrigFargoParticleLimit &&
                    _lastAppliedFargoParticleLimit != _origFargoParticleLimit && _fargoParticleLimitMember != null)
                {
                    try { SetInt(_fargoParticleLimitMember, _fargoConfigInstance, _origFargoParticleLimit); } catch { }
                }
                if (_hasAppliedFargoShake && _lastFargoShakeDisabled && _hasOrigFargoScreenshake && _fargoScreenshakeMember != null)
                {
                    try { SetFloat(_fargoScreenshakeMember, _fargoConfigInstance, _origFargoScreenshake); } catch { }
                }
            }

            _lastAppliedFargoParticleLimit = -1;
            _hasAppliedFargoShake = false;
            _lastFargoShakeDisabled = false;
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null || _fargoConfigType == null || saved.GetType() != _fargoConfigType)
                return;

            try
            {
                if (TryGetInt(_fargoParticleLimitMember, saved, out int pl))
                {
                    _origFargoParticleLimit = pl;
                    _hasOrigFargoParticleLimit = true;
                    _lastAppliedFargoParticleLimit = -1;
                }
                if (TryGetFloat(_fargoScreenshakeMember, saved, out float ss))
                {
                    _origFargoScreenshake = ss;
                    _hasOrigFargoScreenshake = true;
                    _hasAppliedFargoShake = false;
                }
            }
            catch { }
        }

        // =====================================================================
        // Per-Tick Maintenance & Lifecycle Cleanup
        // =====================================================================
        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded || !OptimizerCache.HasFargoSouls)
                return;

            uint tick = Main.GameUpdateCount;
            bool bossChanged = _lastBossState != OptimizerCache.AnyBossAlive;
            _lastBossState = OptimizerCache.AnyBossAlive;

            if (!OptimizerCache.ExternalConfigUiOpen && (bossChanged || tick % 30 == 19))
                SyncFargoClientConfig();

            if (!OptimizerCache.OptimizeFargoSouls ||
                OptimizerCache.ShouldBypassParticlesForCalmPC ||
                OptimizerCache.IsMaximumParticles ||
                OptimizerCache.PreserveVanillaVisuals ||
                OptimizerCache.EffectiveIsFlagshipOrPC)
            {
                return;
            }

            // Periodic particle pool trim (off-screen & over-cap eviction with proper RestInPool())
            if (_trimParticles != null)
            {
                uint pPeriod = (OptimizerCache.AdaptiveStressActive || OptimizerCache.EffectiveIsUltraLow || (OptimizerCache.EffectiveIsMaxFps && OptimizerCache.AnyBossAlive))
                    ? 4u
                    : ((OptimizerCache.AnyBossAlive || OptimizerCache.EffectiveIsMaxFps) ? 6u : 16u);
                if (tick % pPeriod == 3 % pPeriod)
                {
                    _trimParticles(
                        OptimizerCache.GetEffectiveFargoParticleLimit(),
                        OptimizerCache.CullOffscreenCalamityParticles,
                        OptimizerCache.DustMinX - 80f,
                        OptimizerCache.DustMaxX + 80f,
                        OptimizerCache.DustMinY - 80f,
                        OptimizerCache.DustMaxY + 80f);
                }
            }

            // Periodic metaball pool trim across all 8 metaball particle lists
            if (_metaballTrimmers.Length > 0 && OptimizerCache.OptimizeCalamityMetaballs)
            {
                uint mbPeriod = (OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressActive || OptimizerCache.EffectiveIsUltraLow || OptimizerCache.EffectiveIsMaxFps) ? 6u : 18u;
                if (tick % mbPeriod == 2 % mbPeriod && HasAnyActiveMetaball())
                {
                    int mbCap = OptimizerCache.GetEffectiveCalamityMetaballCap();
                    bool cull = OptimizerCache.CullOffscreenCalamityParticles;
                    float minX = OptimizerCache.DustMinX - 180f;
                    float maxX = OptimizerCache.DustMaxX + 180f;
                    float minY = OptimizerCache.DustMinY - 180f;
                    float maxY = OptimizerCache.DustMaxY + 180f;

                    for (int i = 0; i < _metaballTrimmers.Length; i++)
                        _metaballTrimmers[i].Trim(mbCap, cull, minX, maxX, minY, maxY);
                }
            }
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreFargoClientConfig();
            for (int i = 0; i < _metaballClearers.Length; i++)
            {
                try { _metaballClearers[i]?.Invoke(); } catch { }
            }
            _resetParticleHint?.Invoke();
            _trailScratch.Clear();
            _fargoOffscreenRtDepth = 0;
            _cutTilesTick = uint.MaxValue;
            _cutTilesThisTick = 0;
            _lastBossState = false;
        }

        public override void Unload()
        {
            RestoreFargoClientConfig();
            try { _clearParticleBridge?.Invoke(); } catch { }
            try { _clearMetaballBridge?.Invoke(); } catch { }
            try { _clearDrawAtLayerBridge?.Invoke(); } catch { }

            _directDrawTrail = null;
            _trailScratch.Clear();
            _cachedOrthoProj = default;
            _cachedOrthoW = 0;
            _cachedOrthoH = 0;
            _directTrailFaulted = false;
            _fargoOffscreenRtDepth = 0;
            _cutTilesTick = uint.MaxValue;
            _cutTilesThisTick = 0;

            _clearParticleBridge = null;
            _trimParticles = null;
            _resetParticleHint = null;

            _metaballTrimmers = Array.Empty<IParticlePoolTrimmer>();
            _metaballClearers = Array.Empty<Action>();
            _metaballCountGetters = Array.Empty<Func<int>>();
            _getMetaballsList = null;
            _getMetaballShouldRender = null;
            _clearMetaballBridge = null;
            _clearDrawAtLayerBridge = null;

            _fargoConfigType = null;
            _fargoConfigInstance = null;
            _fargoParticleLimitMember = null;
            _fargoScreenshakeMember = null;
            _hasOrigFargoParticleLimit = false;
            _lastAppliedFargoParticleLimit = -1;
            _hasOrigFargoScreenshake = false;
            _hasAppliedFargoShake = false;
            _lastFargoShakeDisabled = false;
            _lastBossState = false;
        }

        // =====================================================================
        // 5b. DrawAtLayerSystem Empty-Layer Skip (Zero-Alloc Dictionary Check)
        // =====================================================================
        private int SetupDrawAtLayerOptimizations(Assembly fargoAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                Type drawLayerType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Layering.DrawLayer");
                Type layerSysType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Layering.DrawAtLayerSystem");
                if (drawLayerType == null || !drawLayerType.IsValueType || layerSysType == null)
                    return 0;

                // Discover a static Dictionary<DrawLayer, TCollection> queue field (unambiguous single match)
                FieldInfo queueDictField = null;
                Type valType = null;
                foreach (FieldInfo f in layerSysType.GetFields(sFlags))
                {
                    Type ft = f.FieldType;
                    if (!ft.IsGenericType || ft.GetGenericTypeDefinition() != typeof(Dictionary<,>))
                        continue;

                    Type[] args = ft.GetGenericArguments();
                    if (args.Length == 2 && args[0] == drawLayerType && typeof(ICollection).IsAssignableFrom(args[1]) && !args[1].IsValueType)
                    {
                        if (queueDictField != null)
                            return 0; // Ambiguous multiple dictionaries; skip safely
                        queueDictField = f;
                        valType = args[1];
                    }
                }

                if (queueDictField == null || valType == null)
                    return 0;

                // Discover a dedicated static void Draw*(DrawLayer) helper (never hooks On_Main orig_* detours)
                MethodInfo drawLayerMethod = null;
                foreach (MethodInfo m in layerSysType.GetMethods(sFlags))
                {
                    if (m.ReturnType != typeof(void) || !m.Name.Contains("Draw", StringComparison.Ordinal))
                        continue;

                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == drawLayerType)
                    {
                        drawLayerMethod = m;
                        break;
                    }
                }

                if (drawLayerMethod == null)
                    return 0;

                Type bridgeType = typeof(FargoDrawAtLayerBridge<,>).MakeGenericType(drawLayerType, valType);
                MethodInfo init = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clear = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);
                if (init == null || clear == null)
                    return 0;

                if (init.Invoke(null, new object[] { drawLayerMethod, queueDictField }) is bool ok && ok)
                {
                    _clearDrawAtLayerBridge = (Action)Delegate.CreateDelegate(typeof(Action), clear);
                    return 1;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"FargoSoulsOpt DrawAtLayerSystem optimization skipped: {ex.Message}");
            }

            return 0;
        }

        // =====================================================================
        // Reflection Helpers
        // =====================================================================
        private static object ResolveModConfigInstance(Type cfgType)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                object inst = cfgType.GetProperty("Instance", sFlags)?.GetValue(null)
                    ?? cfgType.GetField("Instance", sFlags)?.GetValue(null);
                if (inst != null)
                    return inst;

                MethodInfo getInst = typeof(ModContent).GetMethod("GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                return getInst?.MakeGenericMethod(cfgType).Invoke(null, null);
            }
            catch
            {
                return null;
            }
        }

        private static Func<int> CompileNullSafeStaticListCountGetter(PropertyInfo prop)
        {
            try
            {
                PropertyInfo countProp = prop.PropertyType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
                if (countProp == null || countProp.PropertyType != typeof(int))
                    return null;

                Expression listExpr = Expression.Property(null, prop);
                Expression body = Expression.Condition(
                    Expression.NotEqual(listExpr, Expression.Constant(null, prop.PropertyType)),
                    Expression.Property(listExpr, countProp),
                    Expression.Constant(0));
                return Expression.Lambda<Func<int>>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
            }
            catch
            {
                return null;
            }
        }

        private static Action CompileNullSafeStaticListClear(PropertyInfo prop)
        {
            try
            {
                MethodInfo clearMethod = prop.PropertyType.GetMethod("Clear", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                if (clearMethod == null)
                    return null;

                ParameterExpression v = Expression.Variable(prop.PropertyType, "lst");
                Expression body = Expression.Block(
                    new[] { v },
                    Expression.Assign(v, Expression.Property(null, prop)),
                    Expression.IfThen(
                        Expression.NotEqual(v, Expression.Constant(null, prop.PropertyType)),
                        Expression.Call(v, clearMethod)));
                return Expression.Lambda<Action>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
            }
            catch
            {
                return null;
            }
        }

        private static bool TryGetInt(MemberInfo m, object target, out int val)
        {
            val = 0;
            try
            {
                if (m is PropertyInfo p && p.CanRead && p.PropertyType == typeof(int) && p.GetValue(target) is int iv)
                { val = iv; return true; }
                if (m is FieldInfo f && f.FieldType == typeof(int) && f.GetValue(target) is int fv)
                { val = fv; return true; }
            }
            catch { }
            return false;
        }

        private static void SetInt(MemberInfo m, object target, int val)
        {
            if (m is PropertyInfo p && p.CanWrite && p.PropertyType == typeof(int))
                p.SetValue(target, val);
            else if (m is FieldInfo f && !f.IsInitOnly && f.FieldType == typeof(int))
                f.SetValue(target, val);
        }

        private static bool TryGetFloat(MemberInfo m, object target, out float val)
        {
            val = 0f;
            try
            {
                if (m is PropertyInfo p && p.CanRead && p.PropertyType == typeof(float) && p.GetValue(target) is float fv)
                { val = fv; return true; }
                if (m is FieldInfo f && f.FieldType == typeof(float) && f.GetValue(target) is float ffv)
                { val = ffv; return true; }
            }
            catch { }
            return false;
        }

        private static void SetFloat(MemberInfo m, object target, float val)
        {
            if (m is PropertyInfo p && p.CanWrite && p.PropertyType == typeof(float))
                p.SetValue(target, val);
            else if (m is FieldInfo f && !f.IsInitOnly && f.FieldType == typeof(float))
                f.SetValue(target, val);
        }
    }

    /// <summary>
    /// Typed bridge for FargowiltasSouls.Common.Graphics.Particles.ParticleCore.GlobalParticleSystem
    /// and all 3 manual particle handlers (BlendingSmoke, Sand, Scream), parameterized by DrawLayer.
    /// </summary>
    internal static class FargoParticleBridge<TDrawLayer> where TDrawLayer : struct
    {
        private delegate void OrigManualDraw(object self, SpriteBatch sb, TDrawLayer layer, ref ParticleRendererSettings settings);
        private delegate void HookManualDraw(OrigManualDraw orig, object self, SpriteBatch sb, TDrawLayer layer, ref ParticleRendererSettings settings);

        private static Dictionary<TDrawLayer, ParticleRenderer> _regularRenderers;
        private static Dictionary<TDrawLayer, ParticleRenderer> _pixelatedRenderers;
        private static Func<int> _getTotalActiveCount;
        private static Func<bool> _hasLimitBeenReached;
        private static Func<IParticle, Vector2> _getBasePosition;
        private static Func<object, Dictionary<TDrawLayer, List<IParticle>>> _getManualParticlesByLayer;
        private static IList _manualHandlerValues;
        private static Type _protectedBarrierType;
        private static Type _protectedScreamType;
        private static Type _protectedSwordSlashType;

        private static bool _anyActiveHint = true;
        private static uint _spawnTick = uint.MaxValue;
        private static int _spawnsThisTick;
        private static uint _strideCounter;

        public static int Initialize(Assembly fargoAsm, Type gpsType, Type baseParticleType)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                _regularRenderers = gpsType.GetField("RegularParticleRenderersByLayer", sFlags)?.GetValue(null) as Dictionary<TDrawLayer, ParticleRenderer>;
                _pixelatedRenderers = gpsType.GetField("PixelatedParticleRenderersByLayer", sFlags)?.GetValue(null) as Dictionary<TDrawLayer, ParticleRenderer>;

                FieldInfo totalField = gpsType.GetField("totalActiveParticleCount", sFlags);
                if (totalField != null && totalField.FieldType == typeof(int))
                    _getTotalActiveCount = Expression.Lambda<Func<int>>(Expression.Field(null, totalField)).Compile(OptimizerCache.PreferInterpretedExpressions);

                MethodInfo hasLimitMethod = gpsType.GetMethod("HasLimitBeenReached", sFlags, null, Type.EmptyTypes, null);
                if (hasLimitMethod != null && hasLimitMethod.ReturnType == typeof(bool))
                    _hasLimitBeenReached = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), hasLimitMethod);

                // Compile zero-alloc BaseParticle.Position getter (returns Vector2.Zero for non-BaseParticle types)
                FieldInfo posField = baseParticleType.GetField("Position", iFlags);
                if (posField != null && posField.FieldType == typeof(Vector2))
                {
                    ParameterExpression p = Expression.Parameter(typeof(IParticle), "p");
                    ParameterExpression bp = Expression.Variable(baseParticleType, "bp");
                    Expression body = Expression.Block(
                        new[] { bp },
                        Expression.Assign(bp, Expression.TypeAs(p, baseParticleType)),
                        Expression.Condition(
                            Expression.NotEqual(bp, Expression.Constant(null, baseParticleType)),
                            Expression.Field(bp, posField),
                            Expression.Constant(Vector2.Zero)));
                    _getBasePosition = Expression.Lambda<Func<IParticle, Vector2>>(body, p).Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                // Snapshot ManualParticleHandlers values list & compile ParticlesByDrawLayer getter
                Type manualIface = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ParticleCore.IManualParticleHandler");
                PropertyInfo byLayerProp = manualIface?.GetProperty("ParticlesByDrawLayer", iFlags);
                if (manualIface != null && byLayerProp != null &&
                    byLayerProp.PropertyType == typeof(Dictionary<TDrawLayer, List<IParticle>>))
                {
                    ParameterExpression objP = Expression.Parameter(typeof(object), "h");
                    _getManualParticlesByLayer = Expression.Lambda<Func<object, Dictionary<TDrawLayer, List<IParticle>>>>(
                        Expression.Property(Expression.Convert(objP, manualIface), byLayerProp),
                        objP).Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (gpsType.GetField("ManualParticleHandlers", sFlags)?.GetValue(null) is IDictionary manualDict)
                {
                    var vals = new List<object>(manualDict.Count);
                    foreach (object v in manualDict.Values)
                    {
                        if (v != null)
                            vals.Add(v);
                    }
                    _manualHandlerValues = vals;
                }

                _protectedBarrierType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ParticleTypes.HallowEnchantBarrierParticle");
                _protectedScreamType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ScreamParticle");
                _protectedSwordSlashType = fargoAsm.GetType("FargowiltasSouls.Common.Graphics.Particles.ParticleTypes.BroadswordSlashParticle");

                // 1. AddParticleToSystem(IParticle, DrawLayer, bool) - catches ALL 25+ pools & 6 emitters
                MethodInfo addMethod = gpsType.GetMethod(
                    "AddParticleToSystem",
                    sFlags,
                    null,
                    new[] { typeof(IParticle), typeof(TDrawLayer), typeof(bool) },
                    null);
                if (addMethod != null && addMethod.ReturnType == typeof(void))
                {
                    try
                    {
                        MonoModHooks.Add(
                            addMethod,
                            (Action<Action<IParticle, TDrawLayer, bool>, IParticle, TDrawLayer, bool>)OnAddParticleToSystem);
                        hooked++;
                    }
                    catch { }
                }

                // 2. PrepareTargets() - lossless idle skip
                MethodInfo prepTargets = gpsType.GetMethod("PrepareTargets", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (prepTargets != null && prepTargets.ReturnType == typeof(void))
                {
                    try
                    {
                        MonoModHooks.Add(prepTargets, (Action<Action<object>, object>)OnPrepareTargets);
                        hooked++;
                    }
                    catch { }
                }

                // 3. DrawParticlesToTargets(SpriteBatch, bool) - lossless skip when empty half
                MethodInfo drawToTargets = gpsType.GetMethod("DrawParticlesToTargets", sFlags, null, new[] { typeof(SpriteBatch), typeof(bool) }, null);
                if (drawToTargets != null && drawToTargets.ReturnType == typeof(void))
                {
                    try
                    {
                        MonoModHooks.Add(drawToTargets, (Action<Action<SpriteBatch, bool>, SpriteBatch, bool>)OnDrawParticlesToTargets);
                        hooked++;
                    }
                    catch { }
                }

                // 4. DrawTargetAtLayer(DrawLayer, SpriteBatch, bool) - lossless per-layer empty blit skip
                MethodInfo drawTargetAtLayer = gpsType.GetMethod("DrawTargetAtLayer", sFlags, null, new[] { typeof(TDrawLayer), typeof(SpriteBatch), typeof(bool) }, null);
                if (drawTargetAtLayer != null && drawTargetAtLayer.ReturnType == typeof(void))
                {
                    try
                    {
                        MonoModHooks.Add(drawTargetAtLayer, (Action<Action<TDrawLayer, SpriteBatch, bool>, TDrawLayer, SpriteBatch, bool>)OnDrawTargetAtLayer);
                        hooked++;
                    }
                    catch { }
                }

                // 5. DrawTargets(DrawLayer) - lossless idle skip across all 11 layers
                MethodInfo drawTargets = gpsType.GetMethod("DrawTargets", iFlags | BindingFlags.DeclaredOnly, null, new[] { typeof(TDrawLayer) }, null);
                if (drawTargets != null && drawTargets.ReturnType == typeof(void))
                {
                    try
                    {
                        MonoModHooks.Add(drawTargets, (Action<Action<object, TDrawLayer>, object, TDrawLayer>)OnDrawTargets);
                        hooked++;
                    }
                    catch { }
                }

                // 6. UpdateParticleSystems(orig_UpdateParticleSystems, Main) - lossless idle skip + hint refresh
                MethodInfo updateSys = gpsType.GetMethod(
                    "UpdateParticleSystems",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(On_Main.orig_UpdateParticleSystems), typeof(Main) },
                    null);
                if (updateSys != null && updateSys.ReturnType == typeof(void))
                {
                    try
                    {
                        MonoModHooks.Add(
                            updateSys,
                            (Action<Action<object, On_Main.orig_UpdateParticleSystems, Main>, object, On_Main.orig_UpdateParticleSystems, Main>)OnUpdateParticleSystems);
                        hooked++;
                    }
                    catch { }
                }

                // 7-9. Manual particle handler per-layer empty DrawParticles skips (eliminates empty RT switches & flushes)
                if (_getManualParticlesByLayer != null)
                {
                    string[] manualHandlerTypes =
                    {
                        "FargowiltasSouls.Common.Graphics.Particles.ParticleTypes.BlendingSmokeParticleHandler",
                        "FargowiltasSouls.Common.Graphics.Particles.ParticleTypes.SandParticleRenderer",
                        "FargowiltasSouls.Common.Graphics.Particles.ScreamParticleRenderer"
                    };

                    Type[] drawSig = { typeof(SpriteBatch), typeof(TDrawLayer), typeof(ParticleRendererSettings).MakeByRefType() };
                    for (int i = 0; i < manualHandlerTypes.Length; i++)
                    {
                        try
                        {
                            Type hType = fargoAsm.GetType(manualHandlerTypes[i]);
                            MethodInfo hDraw = hType?.GetMethod("DrawParticles", iFlags | BindingFlags.DeclaredOnly, null, drawSig, null);
                            if (hDraw != null && hDraw.ReturnType == typeof(void))
                            {
                                MonoModHooks.Add(hDraw, (HookManualDraw)OnManualHandlerDrawParticles);
                                hooked++;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch
            {
                if (hooked == 0)
                    Clear();
                return hooked;
            }

            if (hooked == 0)
                Clear();
            else
                _initialized = true;

            return hooked;
        }

        private static bool _initialized;

        public static void ResetHint()
        {
            _anyActiveHint = true;
            _spawnTick = uint.MaxValue;
            _spawnsThisTick = 0;
        }

        public static void Clear()
        {
            _initialized = false;
            _regularRenderers = null;
            _pixelatedRenderers = null;
            _getTotalActiveCount = null;
            _hasLimitBeenReached = null;
            _getBasePosition = null;
            _getManualParticlesByLayer = null;
            _manualHandlerValues = null;
            _protectedBarrierType = null;
            _protectedScreamType = null;
            _protectedSwordSlashType = null;
            _anyActiveHint = true;
            _spawnTick = uint.MaxValue;
            _spawnsThisTick = 0;
            _strideCounter = 0u;
        }

        private static void ReturnToPool(IParticle particle)
        {
            if (particle is IPooledParticle pooled)
                pooled.RestInPool();
        }

        private static bool IsCompletelyIdle()
        {
            return _initialized && !_anyActiveHint && _getTotalActiveCount != null && _getTotalActiveCount() == 0;
        }

        private static bool HasAnyParticlesInDict(Dictionary<TDrawLayer, ParticleRenderer> dict)
        {
            if (dict == null || dict.Count == 0)
                return false;

            foreach (KeyValuePair<TDrawLayer, ParticleRenderer> kv in dict)
            {
                ParticleRenderer r = kv.Value;
                if (r != null && r.Particles != null && r.Particles.Count > 0)
                    return true;
            }
            return false;
        }

        private static void OnAddParticleToSystem(
            Action<IParticle, TDrawLayer, bool> orig,
            IParticle particle,
            TDrawLayer drawLayer,
            bool pixelated)
        {
            if (particle == null)
                return;

            if (!_initialized || !OptimizerCache.ConfigLoaded || !OptimizerCache.OptimizeFargoSouls)
            {
                _anyActiveHint = true;
                orig(particle, drawLayer, pixelated);
                return;
            }

            // Lossless pool-leak fix (active on ALL profiles including High-End):
            // Fargo's AddParticleToSystem returns early when paused/menu/at-limit without calling RestInPool(),
            // permanently leaking ParticlePool<T> slots. Return rejected pooled particles cleanly here.
            if (Main.dedServ || Main.gameMenu || Main.gamePaused ||
                (_hasLimitBeenReached != null && _hasLimitBeenReached()))
            {
                ReturnToPool(particle);
                return;
            }

            // Preserve high-end / vanilla / Maximum particle visuals untouched (only leak-fix runs above)
            bool skipCullAndCap = OptimizerCache.ShouldBypassParticlesForCalmPC ||
                OptimizerCache.IsMaximumParticles ||
                OptimizerCache.PreserveVanillaVisuals ||
                OptimizerCache.EffectiveIsFlagshipOrPC;

            if (!skipCullAndCap)
            {
                Type pt = particle.GetType();
                bool isProtected = pt == _protectedBarrierType || pt == _protectedScreamType || pt == _protectedSwordSlashType;

                if (!isProtected)
                {
                    if (OptimizerCache.CullOffscreenCalamityParticles && _getBasePosition != null)
                    {
                        Vector2 pos = _getBasePosition(particle);
                        if ((pos.X != 0f || pos.Y != 0f) &&
                            (pos.X < OptimizerCache.DustMinX - 80f ||
                             pos.X > OptimizerCache.DustMaxX + 80f ||
                             pos.Y < OptimizerCache.DustMinY - 80f ||
                             pos.Y > OptimizerCache.DustMaxY + 80f))
                        {
                            ReturnToPool(particle);
                            return;
                        }
                    }

                    uint tick = Main.GameUpdateCount;
                    if (tick != _spawnTick)
                    {
                        _spawnTick = tick;
                        _spawnsThisTick = 0;
                    }

                    int active = _getTotalActiveCount != null ? _getTotalActiveCount() : 0;
                    int cap = OptimizerCache.GetEffectiveFargoParticleLimit();
                    if (active + _spawnsThisTick >= cap)
                    {
                        ReturnToPool(particle);
                        return;
                    }

                    // Smooth deterministic stride on low tiers / heavy stress
                    if (!OptimizerCache.IsCustomParticles)
                    {
                        ParticleProfileMode pp = OptimizerCache.EffectiveParticleProfile;
                        if (pp == ParticleProfileMode.Least)
                        {
                            if ((unchecked(++_strideCounter) % 3u) != 0u)
                            {
                                ReturnToPool(particle);
                                return;
                            }
                        }
                        else if (pp == ParticleProfileMode.Low)
                        {
                            if ((unchecked(++_strideCounter) & 1u) != 0u)
                            {
                                ReturnToPool(particle);
                                return;
                            }
                        }
                        else if (OptimizerCache.AdaptiveStressHeavy)
                        {
                            if ((unchecked(++_strideCounter) % 3u) == 0u)
                            {
                                ReturnToPool(particle);
                                return;
                            }
                        }
                    }

                    _spawnsThisTick++;
                }
            }

            _anyActiveHint = true;
            orig(particle, drawLayer, pixelated);
        }

        private static void OnPrepareTargets(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && OptimizerCache.OptimizeFargoSouls && IsCompletelyIdle())
                return;

            orig(self);
        }

        private static void OnDrawParticlesToTargets(Action<SpriteBatch, bool> orig, SpriteBatch spriteBatch, bool pixelated)
        {
            if (OptimizerCache.ConfigLoaded && OptimizerCache.OptimizeFargoSouls)
            {
                Dictionary<TDrawLayer, ParticleRenderer> dict = pixelated ? _pixelatedRenderers : _regularRenderers;
                if (dict != null && !HasAnyParticlesInDict(dict))
                    return;
            }

            orig(spriteBatch, pixelated);
        }

        private static void OnDrawTargetAtLayer(
            Action<TDrawLayer, SpriteBatch, bool> orig,
            TDrawLayer drawLayer,
            SpriteBatch spriteBatch,
            bool pixelated)
        {
            if (OptimizerCache.ConfigLoaded && OptimizerCache.OptimizeFargoSouls)
            {
                Dictionary<TDrawLayer, ParticleRenderer> dict = pixelated ? _pixelatedRenderers : _regularRenderers;
                if (dict != null)
                {
                    if (!dict.TryGetValue(drawLayer, out ParticleRenderer r) ||
                        r == null || r.Particles == null || r.Particles.Count == 0)
                    {
                        return;
                    }
                }
            }

            orig(drawLayer, spriteBatch, pixelated);
        }

        private static void OnDrawTargets(Action<object, TDrawLayer> orig, object self, TDrawLayer drawLayer)
        {
            if (OptimizerCache.ConfigLoaded && OptimizerCache.OptimizeFargoSouls && IsCompletelyIdle())
                return;

            orig(self, drawLayer);
        }

        private static void OnUpdateParticleSystems(
            Action<object, On_Main.orig_UpdateParticleSystems, Main> orig,
            object self,
            On_Main.orig_UpdateParticleSystems innerOrig,
            Main mainSelf)
        {
            if (OptimizerCache.ConfigLoaded && OptimizerCache.OptimizeFargoSouls && IsCompletelyIdle())
            {
                innerOrig(mainSelf);
                return;
            }

            orig(self, innerOrig, mainSelf);

            if (_getTotalActiveCount != null && _getTotalActiveCount() == 0)
                _anyActiveHint = false;
        }

        private static void OnManualHandlerDrawParticles(
            OrigManualDraw orig,
            object self,
            SpriteBatch spriteBatch,
            TDrawLayer layer,
            ref ParticleRendererSettings settings)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.OptimizeFargoSouls &&
                _getManualParticlesByLayer != null &&
                self != null)
            {
                Dictionary<TDrawLayer, List<IParticle>> byLayer = _getManualParticlesByLayer(self);
                if (byLayer == null || !byLayer.TryGetValue(layer, out List<IParticle> list) || list == null || list.Count == 0)
                    return;
            }

            orig(self, spriteBatch, layer, ref settings);
        }

        public static void TrimPools(int totalCap, bool cullOffscreen, float minX, float maxX, float minY, float maxY)
        {
            if (Main.gamePaused || IsCompletelyIdle())
                return;

            int perLayerCap = Math.Max(20, totalCap / 2);
            TrimRendererDict(_regularRenderers, perLayerCap, cullOffscreen, minX, maxX, minY, maxY);
            TrimRendererDict(_pixelatedRenderers, perLayerCap, cullOffscreen, minX, maxX, minY, maxY);

            if (_manualHandlerValues != null && _getManualParticlesByLayer != null)
            {
                int manualCap = Math.Max(16, totalCap / 3);
                for (int h = 0; h < _manualHandlerValues.Count; h++)
                {
                    object handler = _manualHandlerValues[h];
                    if (handler == null)
                        continue;

                    Dictionary<TDrawLayer, List<IParticle>> byLayer = _getManualParticlesByLayer(handler);
                    if (byLayer == null || byLayer.Count == 0)
                        continue;

                    foreach (KeyValuePair<TDrawLayer, List<IParticle>> kv in byLayer)
                    {
                        TrimParticleList(kv.Value, manualCap, cullOffscreen, minX, maxX, minY, maxY);
                    }
                }
            }
        }

        private static void TrimRendererDict(
            Dictionary<TDrawLayer, ParticleRenderer> dict,
            int maxPerLayer,
            bool cullOffscreen,
            float minX,
            float maxX,
            float minY,
            float maxY)
        {
            if (dict == null || dict.Count == 0)
                return;

            foreach (KeyValuePair<TDrawLayer, ParticleRenderer> kv in dict)
            {
                ParticleRenderer r = kv.Value;
                if (r != null && r.Particles != null && r.Particles.Count > 0)
                    TrimParticleList(r.Particles, maxPerLayer, cullOffscreen, minX, maxX, minY, maxY);
            }
        }

        private static void TrimParticleList(
            List<IParticle> list,
            int maxCount,
            bool cullOffscreen,
            float minX,
            float maxX,
            float minY,
            float maxY)
        {
            if (list == null || list.Count == 0)
                return;

            int origCount = list.Count;
            bool doCull = cullOffscreen && _getBasePosition != null;
            if (!doCull && origCount <= maxCount)
                return;

            int surviving = origCount;

            // Step 1: Compact out off-screen non-protected particles while returning pooled instances cleanly
            if (doCull)
            {
                int write = 0;
                for (int i = 0; i < origCount; i++)
                {
                    IParticle p = list[i];
                    if (p == null)
                        continue;

                    Type pt = p.GetType();
                    if (pt != _protectedBarrierType && pt != _protectedScreamType && pt != _protectedSwordSlashType)
                    {
                        Vector2 pos = _getBasePosition(p);
                        if ((pos.X != 0f || pos.Y != 0f) &&
                            (pos.X < minX || pos.X > maxX || pos.Y < minY || pos.Y > maxY))
                        {
                            ReturnToPool(p);
                            continue;
                        }
                    }

                    if (write != i)
                        list[write] = p;
                    write++;
                }

                surviving = write;
            }

            // Step 2: Evict oldest non-protected particles first if still over cap (preserves Hallow barrier, scream, sword slash)
            int excess = surviving - maxCount;
            if (excess > 0)
            {
                int write2 = 0;
                for (int i = 0; i < surviving; i++)
                {
                    IParticle p = list[i];
                    if (p == null)
                    {
                        if (excess > 0)
                            excess--;
                        continue;
                    }

                    if (excess > 0)
                    {
                        Type pt = p.GetType();
                        if (pt != _protectedBarrierType && pt != _protectedScreamType && pt != _protectedSwordSlashType)
                        {
                            ReturnToPool(p);
                            excess--;
                            continue;
                        }
                    }

                    if (write2 != i)
                        list[write2] = p;
                    write2++;
                }

                surviving = write2;
            }

            if (surviving < origCount)
                list.RemoveRange(surviving, origCount - surviving);
        }
    }

    /// <summary>
    /// Typed bridge for FargowiltasSouls.Common.Graphics.Metaballs.MetaballSystem.DrawMetaballs(DrawLayer).
    /// </summary>
    internal static class FargoMetaballDrawBridge<TDrawLayer> where TDrawLayer : struct
    {
        public static bool Initialize(MethodInfo drawMetaballsMethod)
        {
            if (drawMetaballsMethod == null)
                return false;

            MonoModHooks.Add(drawMetaballsMethod, (Action<Action<TDrawLayer>, TDrawLayer>)OnDrawMetaballs);
            return true;
        }

        public static void Clear() { }

        private static void OnDrawMetaballs(Action<TDrawLayer> orig, TDrawLayer targetLayer)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.OptimizeFargoSouls &&
                !Main.gameMenu &&
                !FargoSoulsOptimizerSystem.HasAnyActiveMetaball())
            {
                return;
            }

            orig(targetLayer);
        }
    }

    /// <summary>
    /// Zero-allocation typed bridge for FargowiltasSouls.Common.Graphics.Layering.DrawAtLayerSystem.
    /// Skips SpriteBatch setup/flush when the target DrawLayer queue is empty.
    /// </summary>
    internal static class FargoDrawAtLayerBridge<TDrawLayer, TCollection>
        where TDrawLayer : struct
        where TCollection : class, ICollection
    {
        private static Func<Dictionary<TDrawLayer, TCollection>> _getDict;

        public static bool Initialize(MethodInfo drawLayerMethod, FieldInfo queueDictField)
        {
            if (drawLayerMethod == null || queueDictField == null)
                return false;

            _getDict = Expression.Lambda<Func<Dictionary<TDrawLayer, TCollection>>>(
                Expression.Field(null, queueDictField)).Compile(OptimizerCache.PreferInterpretedExpressions);
            MonoModHooks.Add(drawLayerMethod, (Action<Action<TDrawLayer>, TDrawLayer>)OnDrawLayer);
            return true;
        }

        public static void Clear()
        {
            _getDict = null;
        }

        private static void OnDrawLayer(Action<TDrawLayer> orig, TDrawLayer layer)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.OptimizeFargoSouls &&
                !Main.gameMenu &&
                _getDict != null)
            {
                Dictionary<TDrawLayer, TCollection> dict = _getDict();
                if (dict == null || dict.Count == 0 || !dict.TryGetValue(layer, out TCollection col) || col == null || col.Count == 0)
                    return;
            }

            orig(layer);
        }
    }
}
