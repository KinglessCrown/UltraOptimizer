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
    /// Client-side optimizer for CalamityEntropy ("Call of Void" v4.x):
    /// 1. Lossless CEScreenPipeline.EndCaptureDraw smart dispatcher:
    ///    Eliminates up to 25 idle full-screen RenderTarget swaps, clears, blits, and 7 full-screen
    ///    shaders (cvoid/cabyss/cvoid2/kscreen2/Pixel/kscreen/fscreen) every frame when no Entropy
    ///    entities/particles need them, replaces CEEntityOverlay's 3-RT roundtrip with direct draw,
    ///    and skips DrawBlackMask when blackMaskAlpha <= 0.
    /// 2. Unbounded EclipseMetaball &amp; ShadowMetaball spawn-time culling, capping, trimming, &amp; unload clear.
    /// 3. CEWorldOverlayDraw.DrawAcropolisMechs idle skip (saves 2 empty SpriteBatch flushes/frame).
    /// 4. Save-guarded CalamityEntropy.Common.Config client sync (ScreenShakePower, ChainsawShakeScreen,
    ///    ScreenWarpEffects; cleanly restored on exit/unload/config-UI open, never touches ServerConfig).
    /// Zero hard dependencies, 100% iOS/Android AOT-safe (PreferInterpretedExpressions), zero MobilePerfSuite overlap.
    /// </summary>
    public class CalamityEntropyOptimizerSystem : ModSystem
    {
        private const int PassVoid = 1 << 0;
        private const int PassNonPixVoid = 1 << 1;
        private const int PassAbyssal = 1 << 2;
        private const int PassBlood = 1 << 3;
        private const int PassVoidStarWake = 1 << 4;
        private const int PassPixel = 1 << 5;
        private const int PassEntityOverlay = 1 << 6;
        private const int PassSlashWarp = 1 << 7;
        private const int PassFragWarp = 1 << 8;
        private const int PassLateOverlay = 1 << 9;

        private static bool _active;
        private static bool _pipelineFaulted;
        private static Mod _ceMod;

        // Screen pipeline delegates
        private static Func<bool> _getPixelPassActive;
        private static Action<GraphicsDevice> _drawVoidMasks;
        private static Action<GraphicsDevice> _drawVoidParticles;
        private static Action<GraphicsDevice> _applyVoidBackground;
        private static Action<GraphicsDevice> _drawNonPixVoid;
        private static Action<GraphicsDevice> _drawAbyssal;
        private static Action<GraphicsDevice> _drawBlood;
        private static Action<GraphicsDevice> _drawVoidStarWake;
        private static Action<GraphicsDevice> _preparePixelShader;
        private static Action _drawPixelPassContents;
        private static Action<GraphicsDevice> _applyPixelShaderDefault;
        private static Action _drawScreenOverlayDirect;
        private static Action<GraphicsDevice> _drawSlashWarp;
        private static Action<GraphicsDevice> _drawFragWarp;
        private static Action<GraphicsDevice> _drawFlashBloom;
        private static Action _drawLateOverlay;
        private static Action<GraphicsDevice> _drawCutScreen;
        private static Action _drawBlackMask;

        private static Func<float> _getFlashStrength;
        private static Func<float> _getCutScreen;
        private static Func<float> _getBlackMaskAlpha;
        private static Func<bool> _getScreenWarpConfig;
        private static Func<bool> _getTileEffectConfig;

        // Entity & PRT classification tables (built once at load, O(1) lookup)
        private static int[] _projPassFlags = Array.Empty<int>();
        private static int _cruiserHeadNpcType = -1;
        private static int _cruiserSlashProjType = -1;
        private static int _cruiserShadowProjType = -1;
        private static Func<object, int> _getCruiserSlashCt;
        private static Func<object, float> _getCruiserShadowAlpha;
        private static Func<object, int> _getCruiserHeadPhase;

        private static Type _eModPlayerType;
        private static Func<Player, int> _getMagiShield;
        private static Func<Player, bool> _getVisualMagiShield;
        private static Func<Player, int> _getDaPointsCount;
        private static Func<Player, int> _getVoidOreNearby;

        // InnoVault PRT scanning
        private static Func<IList> _getPrtList;
        private static Func<object, bool> _getPrtActive;
        private static Func<object, Mod> _getPrtMod;
        private static Type _prtVoidType;
        private static Type _prtAbyssalType;
        private static Type _iAdditivePrtType;
        private static Type _iPixelPassPrtType;
        private static Func<object, bool> _getPixelPassFlag;
        private static readonly Dictionary<Type, int> PrtPassFlagsCache = new(32);
        private const int PrtNeedsPixelFlagCheck = 1 << 30;
        private static ulong _cruiserHeadNpcFlag;
        private static uint _lastPassScanTick = uint.MaxValue;
        private static int _cachedPassMask;

        // AcropolisArmorPlayer check
        private static Type _acropolisPlayerType;
        private static Func<Player, int> _getAcropolisMechFrame;

        // Eclipse & Shadow metaballs
        private static Func<int> _getEclipseCount;
        private static Func<int> _getShadowCount;
        private static IParticlePoolTrimmer _eclipseTrimmer;
        private static IParticlePoolTrimmer _shadowTrimmer;
        private static Action _clearEclipse;
        private static Action _clearShadow;

        // Save-guarded ClientConfig sync
        private static Type _cfgType;
        private static object _cfgInstance;
        private static PropertyInfo _cfgScreenShakePowerProp;
        private static PropertyInfo _cfgChainsawShakeProp;
        private static PropertyInfo _cfgScreenWarpProp;
        private static float _origScreenShakePower = 1f;
        private static bool _hasOrigScreenShakePower;
        private static bool _origChainsawShake = true;
        private static bool _hasOrigChainsawShake;
        private static bool _origScreenWarp = true;
        private static bool _hasOrigScreenWarp;
        private static bool _cfgApplied;
        private static bool _cfgGuardRegistered;
        private static uint _lastCfgRev = uint.MaxValue;
        private static bool _lastCfgBoss;
        private static int _lastCfgStress = -1;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("CalamityEntropy");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (!ModLoader.TryGetMod("CalamityEntropy", out Mod ceMod) || ceMod.Code == null)
                return;

            _ceMod = ceMod;
            Assembly ceAsm = ceMod.Code;
            int hooked = 0;

            hooked += SetupScreenPipeline(ceMod, ceAsm);
            hooked += SetupMetaballHooks(ceAsm);
            hooked += SetupAcropolisDrawSkip(ceAsm);
            bool cfgBound = BindClientConfig(ceAsm);

            if (hooked > 0)
                PatchHealthRegistry.RecordActive("CalamityEntropy.Pipeline", "CalamityEntropy", hooked);

            if (hooked > 0 || cfgBound)
            {
                _active = true;
                Mod.Logger.Info(
                    $"CalamityEntropyOpt: active ({hooked} hook(s), clientConfig={cfgBound}).");
            }
        }

        private int SetupScreenPipeline(Mod ceMod, Assembly ceAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type pipeType = ceAsm.GetType("CalamityEntropy.Core.Graphics.Screen.CEScreenPipeline");
                Type voidType = ceAsm.GetType("CalamityEntropy.Core.Graphics.Screen.CEVoidScreen");
                Type abyssType = ceAsm.GetType("CalamityEntropy.Core.Graphics.Screen.CEAbyssScreen");
                Type pixelType = ceAsm.GetType("CalamityEntropy.Core.Graphics.Screen.CEPixelScreen");
                Type overlayType = ceAsm.GetType("CalamityEntropy.Core.Graphics.Screen.CEEntityOverlay");
                Type warpType = ceAsm.GetType("CalamityEntropy.Core.Graphics.Screen.CEWarpScreen");
                Type cineType = ceAsm.GetType("CalamityEntropy.Core.Graphics.Screen.CECinematicScreen");
                Type ceMainType = ceAsm.GetType("CalamityEntropy.CalamityEntropy");
                Type cfgType = ceAsm.GetType("CalamityEntropy.Common.Config");

                if (pipeType == null || voidType == null || abyssType == null || pixelType == null ||
                    overlayType == null || warpType == null || cineType == null || ceMainType == null || cfgType == null)
                {
                    return 0;
                }

                MethodInfo endCapture = pipeType.GetMethod(
                    "EndCaptureDraw",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(SpriteBatch), typeof(GraphicsDevice), typeof(RenderTarget2D) },
                    null);
                if (endCapture == null || endCapture.ReturnType != typeof(void))
                    return 0;

                PropertyInfo pixelPassProp = pipeType.GetProperty("PixelPassActive", sFlags);
                if (pixelPassProp == null || pixelPassProp.PropertyType != typeof(bool))
                    return 0;

                _getPixelPassActive = Expression.Lambda<Func<bool>>(Expression.Property(null, pixelPassProp))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                _drawVoidMasks = BindStaticGd(voidType, "DrawVoidMasks");
                _drawVoidParticles = BindStaticGd(voidType, "DrawVoidParticles");
                _applyVoidBackground = BindStaticGd(voidType, "ApplyVoidBackground");
                _drawNonPixVoid = BindStaticGd(voidType, "DrawNonPixVoid");
                _drawAbyssal = BindStaticGd(abyssType, "DrawAbyssal");
                _drawBlood = BindStaticGd(abyssType, "DrawBlood");
                _drawVoidStarWake = BindStaticGd(voidType, "DrawVoidStarWake");
                _preparePixelShader = BindStaticGd(pixelType, "PreparePixelShader");
                _drawPixelPassContents = BindStaticVoid(pixelType, "DrawPixelPassContents");
                _drawScreenOverlayDirect = BindStaticVoid(overlayType, "DrawScreenOverlayDirect");
                _drawSlashWarp = BindStaticGd(warpType, "DrawSlashWarp");
                _drawFragWarp = BindStaticGd(warpType, "DrawFragWarp");
                _drawFlashBloom = BindStaticGd(cineType, "DrawFlashBloom");
                _drawLateOverlay = BindStaticVoid(overlayType, "DrawLateOverlay");
                _drawCutScreen = BindStaticGd(cineType, "DrawCutScreen");
                _drawBlackMask = BindStaticVoid(cineType, "DrawBlackMask");

                MethodInfo applyPixelMethod = pixelType.GetMethod(
                    "ApplyPixelShader",
                    sFlags,
                    null,
                    new[] { typeof(GraphicsDevice), typeof(int), typeof(Entity), typeof(bool), typeof(BlendState) },
                    null);
                if (applyPixelMethod != null && applyPixelMethod.ReturnType == typeof(void))
                {
                    ParameterExpression gdP = Expression.Parameter(typeof(GraphicsDevice), "gd");
                    _applyPixelShaderDefault = Expression.Lambda<Action<GraphicsDevice>>(
                        Expression.Call(
                            applyPixelMethod,
                            gdP,
                            Expression.Constant(0),
                            Expression.Constant(null, typeof(Entity)),
                            Expression.Constant(false),
                            Expression.Constant(null, typeof(BlendState))),
                        gdP).Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                if (_drawVoidMasks == null || _drawVoidParticles == null || _applyVoidBackground == null ||
                    _drawNonPixVoid == null || _drawAbyssal == null || _drawBlood == null ||
                    _drawVoidStarWake == null || _preparePixelShader == null || _drawPixelPassContents == null ||
                    _applyPixelShaderDefault == null || _drawScreenOverlayDirect == null ||
                    _drawSlashWarp == null || _drawFragWarp == null || _drawFlashBloom == null ||
                    _drawLateOverlay == null || _drawCutScreen == null || _drawBlackMask == null)
                {
                    return 0;
                }

                _getFlashStrength = CompileStaticFloatGetter(ceMainType, "FlashEffectStrength");
                _getCutScreen = CompileStaticFloatGetter(ceMainType, "cutScreen");
                _getBlackMaskAlpha = CompileStaticFloatGetter(ceMainType, "blackMaskAlpha");

                PropertyInfo cfgInstProp = cfgType.GetProperty("Instance", sFlags);
                PropertyInfo warpProp = cfgType.GetProperty("ScreenWarpEffects", iFlags);
                PropertyInfo tileProp = cfgType.GetProperty("TileEffect", iFlags);
                if (cfgInstProp != null && warpProp != null && warpProp.PropertyType == typeof(bool))
                {
                    Expression instExpr = Expression.Property(null, cfgInstProp);
                    _getScreenWarpConfig = Expression.Lambda<Func<bool>>(
                        Expression.Condition(
                            Expression.NotEqual(instExpr, Expression.Constant(null, cfgType)),
                            Expression.Property(instExpr, warpProp),
                            Expression.Constant(true)))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }
                if (cfgInstProp != null && tileProp != null && tileProp.PropertyType == typeof(bool))
                {
                    Expression instExpr = Expression.Property(null, cfgInstProp);
                    _getTileEffectConfig = Expression.Lambda<Func<bool>>(
                        Expression.Condition(
                            Expression.NotEqual(instExpr, Expression.Constant(null, cfgType)),
                            Expression.Property(instExpr, tileProp),
                            Expression.Constant(true)))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                // Build O(1) projectile-type -> pass bitmask table
                int projCount = Math.Max(ProjectileLoader.ProjectileCount, 1);
                int[] passFlags = new int[projCount];

                MarkProj(ceMod, passFlags, "CruiserSlash", PassVoid, out _cruiserSlashProjType);
                MarkProj(ceMod, passFlags, "CruiserBlackholeBullet", PassVoid);
                MarkProj(ceMod, passFlags, "VoidBullet", PassVoid);
                MarkProj(ceMod, passFlags, "VoidMonster", PassVoid);
                MarkProj(ceMod, passFlags, "Pioneer1", PassVoid);

                MarkProj(ceMod, passFlags, "WOHHeld", PassNonPixVoid);

                MarkProj(ceMod, passFlags, "AbyssalCrack", PassAbyssal);
                MarkProj(ceMod, passFlags, "AbyssalRift", PassAbyssal);
                MarkProj(ceMod, passFlags, "AbyssBookmarkCrack", PassAbyssal);
                MarkProj(ceMod, passFlags, "NxCrack", PassAbyssal);
                MarkProj(ceMod, passFlags, "YstralynProj", PassAbyssal);

                MarkProj(ceMod, passFlags, "BloodCrack", PassBlood);

                MarkProj(ceMod, passFlags, "VoidStar", PassVoidStarWake | PassEntityOverlay);
                MarkProj(ceMod, passFlags, "VoidStarF", PassVoidStarWake | PassEntityOverlay);
                MarkProj(ceMod, passFlags, "LightWisperFlame", PassVoidStarWake);
                MarkProj(ceMod, passFlags, "MoonlightShieldBreak", PassVoidStarWake);
                MarkProj(ceMod, passFlags, "CruiserShadow", PassVoidStarWake | PassEntityOverlay, out _cruiserShadowProjType);

                MarkProj(ceMod, passFlags, "CruiserEnergyBall", PassPixel | PassFragWarp);
                MarkProj(ceMod, passFlags, "RuneTorrent", PassPixel);
                MarkProj(ceMod, passFlags, "RuneTorrentRanger", PassPixel);
                MarkProj(ceMod, passFlags, "ProphetVoidSpike", PassPixel);

                MarkProj(ceMod, passFlags, "VoidBottleThrow", PassEntityOverlay);
                MarkProj(ceMod, passFlags, "CrossBorderPursuitProj", PassEntityOverlay);
                MarkProj(ceMod, passFlags, "VoidWraith", PassEntityOverlay);
                MarkProj(ceMod, passFlags, "AbyssPet", PassEntityOverlay);
                MarkProj(ceMod, passFlags, "VoidPalProj", PassEntityOverlay);
                MarkProj(ceMod, passFlags, "ShadewindLanceThrow", PassEntityOverlay);

                MarkProj(ceMod, passFlags, "Slash", PassSlashWarp);
                MarkProj(ceMod, passFlags, "Slash2", PassSlashWarp);
                MarkProj(ceMod, passFlags, "VoidExplode", PassSlashWarp);
                MarkProj(ceMod, passFlags, "VoidRExp", PassSlashWarp);
                MarkProj(ceMod, passFlags, "StarlessNightProj", PassSlashWarp | PassLateOverlay);

                MarkProj(ceMod, passFlags, "VoidResidue", PassFragWarp);
                MarkProj(ceMod, passFlags, "RatzielSentry", PassFragWarp);

                MarkProj(ceMod, passFlags, "CruiserPhantomPet", PassLateOverlay);

                _projPassFlags = passFlags;

                // Optional field getters for CruiserSlash.ct, CruiserShadow.alphaPor, CruiserHead.phase
                Type csType = ceAsm.GetType("CalamityEntropy.Content.Projectiles.CruiserSlash");
                _getCruiserSlashCt = CompileObjIntFieldGetter(csType, "ct");
                Type cshType = ceAsm.GetType("CalamityEntropy.Content.Projectiles.CruiserShadow");
                _getCruiserShadowAlpha = CompileObjFloatFieldGetter(cshType, "alphaPor");

                if (ceMod.TryFind<ModNPC>("CruiserHead", out ModNPC chNpc))
                {
                    _cruiserHeadNpcType = chNpc.Type;
                    _cruiserHeadNpcFlag = EntityCensusSystem.RegisterNpcType(chNpc.Type);
                }
                Type chType = ceAsm.GetType("CalamityEntropy.Content.NPCs.Cruiser.CruiserHead");
                if (chType != null)
                {
                    MemberInfo phaseMem = (MemberInfo)chType.GetProperty("phase", iFlags) ?? chType.GetField("phase", iFlags);
                    if (phaseMem != null)
                    {
                        ParameterExpression pObj = Expression.Parameter(typeof(object), "o");
                        Expression access = phaseMem is PropertyInfo pi
                            ? Expression.Property(Expression.Convert(pObj, chType), pi)
                            : Expression.Field(Expression.Convert(pObj, chType), (FieldInfo)phaseMem);
                        if (access.Type == typeof(int))
                        {
                            _getCruiserHeadPhase = Expression.Lambda<Func<object, int>>(access, pObj)
                                .Compile(OptimizerCache.PreferInterpretedExpressions);
                        }
                    }
                }

                // Bind EModPlayer getters for MagiShield, visualMagiShield, daPoints.Count, voidOreNearby
                _eModPlayerType = ceAsm.GetType("CalamityEntropy.Common.EModPlayer");
                if (_eModPlayerType != null && typeof(ModPlayer).IsAssignableFrom(_eModPlayerType))
                {
                    BindEModPlayerGetters(_eModPlayerType);
                }

                // Bind InnoVault PRTLoader.PRT_InGame_World_Inds scanner
                BindInnoVaultPrtScanner(ceAsm);

                MonoModHooks.Add(
                    endCapture,
                    (Action<Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D>, object, SpriteBatch, GraphicsDevice, RenderTarget2D>)OnEndCaptureDraw);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEntropyOpt CEScreenPipeline hook skipped: {ex.Message}");
                return 0;
            }
        }

        private static void MarkProj(Mod mod, int[] table, string name, int flag)
        {
            MarkProj(mod, table, name, flag, out _);
        }

        private static void MarkProj(Mod mod, int[] table, string name, int flag, out int resolvedType)
        {
            resolvedType = -1;
            if (mod.TryFind<ModProjectile>(name, out ModProjectile mp) && (uint)mp.Type < (uint)table.Length)
            {
                table[mp.Type] |= flag;
                resolvedType = mp.Type;
            }
        }

        private static void BindEModPlayerGetters(Type empType)
        {
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo getMpOpen = typeof(Player).GetMethod("GetModPlayer", Type.EmptyTypes);
            if (getMpOpen == null || !getMpOpen.IsGenericMethodDefinition)
                return;

            MethodInfo getMpClosed = getMpOpen.MakeGenericMethod(empType);
            ParameterExpression pPlayer = Expression.Parameter(typeof(Player), "p");
            Expression mpExpr = Expression.Call(pPlayer, getMpClosed);

            FieldInfo magiField = empType.GetField("MagiShield", iFlags);
            if (magiField != null && magiField.FieldType == typeof(int))
            {
                _getMagiShield = Expression.Lambda<Func<Player, int>>(Expression.Field(mpExpr, magiField), pPlayer)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
            }

            FieldInfo visMagiField = empType.GetField("visualMagiShield", iFlags);
            if (visMagiField != null && visMagiField.FieldType == typeof(bool))
            {
                _getVisualMagiShield = Expression.Lambda<Func<Player, bool>>(Expression.Field(mpExpr, visMagiField), pPlayer)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
            }

            FieldInfo voidOreField = empType.GetField("voidOreNearby", iFlags);
            if (voidOreField != null && voidOreField.FieldType == typeof(int))
            {
                _getVoidOreNearby = Expression.Lambda<Func<Player, int>>(Expression.Field(mpExpr, voidOreField), pPlayer)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
            }

            FieldInfo daPointsField = empType.GetField("daPoints", iFlags);
            if (daPointsField != null && typeof(ICollection).IsAssignableFrom(daPointsField.FieldType))
            {
                PropertyInfo countProp = daPointsField.FieldType.GetProperty("Count");
                if (countProp != null && countProp.PropertyType == typeof(int))
                {
                    ParameterExpression listVar = Expression.Variable(daPointsField.FieldType, "l");
                    Expression body = Expression.Block(
                        new[] { listVar },
                        Expression.Assign(listVar, Expression.Field(mpExpr, daPointsField)),
                        Expression.Condition(
                            Expression.NotEqual(listVar, Expression.Constant(null, daPointsField.FieldType)),
                            Expression.Property(listVar, countProp),
                            Expression.Constant(0)));
                    _getDaPointsCount = Expression.Lambda<Func<Player, int>>(body, pPlayer)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }
            }
        }

        private static void BindInnoVaultPrtScanner(Assembly ceAsm)
        {
            if (!ModLoader.TryGetMod("InnoVault", out Mod ivMod) || ivMod.Code == null)
                return;

            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type prtLoaderType = ivMod.Code.GetType("InnoVault.PRT.PRTLoader");
            Type basePrtType = ivMod.Code.GetType("InnoVault.PRT.BasePRT");
            if (prtLoaderType == null || basePrtType == null)
                return;

            MemberInfo listMem = (MemberInfo)prtLoaderType.GetField("PRT_InGame_World_Inds", sFlags)
                ?? prtLoaderType.GetProperty("PRT_InGame_World_Inds", sFlags);
            if (listMem == null)
                return;

            Expression listExpr = listMem is FieldInfo fi
                ? Expression.Field(null, fi)
                : Expression.Property(null, (PropertyInfo)listMem);
            if (!typeof(IList).IsAssignableFrom(listExpr.Type))
                return;

            _getPrtList = Expression.Lambda<Func<IList>>(Expression.Convert(listExpr, typeof(IList)))
                .Compile(OptimizerCache.PreferInterpretedExpressions);

            ParameterExpression pObj = Expression.Parameter(typeof(object), "o");
            UnaryExpression castPrt = Expression.Convert(pObj, basePrtType);

            MemberInfo activeMem = (MemberInfo)basePrtType.GetField("active", iFlags)
                ?? basePrtType.GetProperty("active", iFlags);
            if (activeMem != null)
            {
                Expression acc = activeMem is FieldInfo afi
                    ? Expression.Field(castPrt, afi)
                    : Expression.Property(castPrt, (PropertyInfo)activeMem);
                if (acc.Type == typeof(bool))
                {
                    _getPrtActive = Expression.Lambda<Func<object, bool>>(acc, pObj)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }
            }

            PropertyInfo modProp = basePrtType.GetProperty("Mod", iFlags);
            if (modProp != null && modProp.PropertyType == typeof(Mod))
            {
                _getPrtMod = Expression.Lambda<Func<object, Mod>>(Expression.Property(castPrt, modProp), pObj)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
            }

            _prtVoidType = ceAsm.GetType("CalamityEntropy.Content.Particles.PRT_Void");
            _prtAbyssalType = ceAsm.GetType("CalamityEntropy.Content.Particles.PRT_Abyssal");
            _iAdditivePrtType = ceAsm.GetType("CalamityEntropy.Content.Particles.IAdditivePRT");
            _iPixelPassPrtType = ceAsm.GetType("CalamityEntropy.Content.Particles.IPixelPassPRT");

            if (_iPixelPassPrtType != null)
            {
                PropertyInfo ppProp = _iPixelPassPrtType.GetProperty("PixelPass", iFlags);
                if (ppProp != null && ppProp.PropertyType == typeof(bool))
                {
                    _getPixelPassFlag = Expression.Lambda<Func<object, bool>>(
                        Expression.Property(Expression.Convert(pObj, _iPixelPassPrtType), ppProp), pObj)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }
            }
        }

        private static void OnEndCaptureDraw(
            Action<object, SpriteBatch, GraphicsDevice, RenderTarget2D> orig,
            object self,
            SpriteBatch spriteBatch,
            GraphicsDevice graphicsDevice,
            RenderTarget2D screenSwap)
        {
            if (_pipelineFaulted || !OptimizerCache.ConfigLoaded || _getPixelPassActive == null)
            {
                orig(self, spriteBatch, graphicsDevice, screenSwap);
                return;
            }

            try
            {
                if (!_getPixelPassActive())
                    return;

                int needed = ScanNeededPasses();

                if ((needed & PassVoid) != 0)
                {
                    _drawVoidMasks(graphicsDevice);
                    _drawVoidParticles(graphicsDevice);
                    _applyVoidBackground(graphicsDevice);
                }

                if ((needed & PassNonPixVoid) != 0)
                    _drawNonPixVoid(graphicsDevice);

                if ((needed & PassAbyssal) != 0)
                    _drawAbyssal(graphicsDevice);

                if ((needed & PassBlood) != 0)
                    _drawBlood(graphicsDevice);

                if ((needed & PassVoidStarWake) != 0)
                    _drawVoidStarWake(graphicsDevice);

                if ((needed & PassPixel) != 0)
                {
                    _preparePixelShader(graphicsDevice);
                    _drawPixelPassContents();
                    _applyPixelShaderDefault(graphicsDevice);
                }

                if ((needed & PassEntityOverlay) != 0)
                    _drawScreenOverlayDirect();

                bool warpEnabled = _getScreenWarpConfig == null || _getScreenWarpConfig();
                if (warpEnabled)
                {
                    if ((needed & PassSlashWarp) != 0)
                        _drawSlashWarp(graphicsDevice);
                    if ((needed & PassFragWarp) != 0)
                        _drawFragWarp(graphicsDevice);
                }

                if (_getFlashStrength == null || _getFlashStrength() > 0f)
                    _drawFlashBloom(graphicsDevice);

                if ((needed & PassLateOverlay) != 0)
                    _drawLateOverlay();

                if (warpEnabled && (_getCutScreen == null || _getCutScreen() > 0f))
                    _drawCutScreen(graphicsDevice);

                if (_getBlackMaskAlpha == null || _getBlackMaskAlpha() > 0f)
                    _drawBlackMask();
            }
            catch (Exception ex)
            {
                _pipelineFaulted = true;
                ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>()?.Logger.Warn(
                    $"CalamityEntropyOpt CEScreenPipeline faulted (falling back to vanilla): {ex.Message}");
                orig(self, spriteBatch, graphicsDevice, screenSwap);
            }
        }

        private static int ScanNeededPasses()
        {
            uint tick = Main.GameUpdateCount;
            if (tick == _lastPassScanTick)
                return _cachedPassMask;

            _lastPassScanTick = tick;
            int mask = 0;

            // 1. Scan active projectiles using dense EntityCensus slot list + O(1) type bitmask table
            Projectile[] projs = Main.projectile;
            int[] table = _projPassFlags;
            if (projs != null && table.Length > 0)
            {
                int activeCount = EntityCensusSystem.GetActiveProjectileSlots(out int[] activeSlots);
                int tLen = table.Length;
                for (int k = 0; k < activeCount; k++)
                {
                    int slot = activeSlots[k];
                    if ((uint)slot >= (uint)projs.Length)
                        continue;

                    Projectile p = projs[slot];
                    if (p == null || !p.active)
                        continue;

                    int pType = p.type;
                    if ((uint)pType >= (uint)tLen)
                        continue;

                    int f = table[pType];
                    if (f == 0)
                        continue;

                    if (pType == _cruiserSlashProjType && _getCruiserSlashCt != null)
                    {
                        if (p.ModProjectile == null || _getCruiserSlashCt(p.ModProjectile) <= 60)
                            continue;
                    }
                    else if (pType == _cruiserShadowProjType && _getCruiserShadowAlpha != null)
                    {
                        if (p.ModProjectile == null || _getCruiserShadowAlpha(p.ModProjectile) <= 0f)
                            f &= ~PassVoidStarWake;
                    }

                    mask |= f;
                }
            }

            // 2. Scan active players for MagiShield, daPoints, and voidOreNearby
            Player[] players = Main.player;
            if (players != null && _eModPlayerType != null)
            {
                bool needShield = (mask & PassVoidStarWake) == 0 && _getMagiShield != null && _getVisualMagiShield != null;
                bool needDa = (mask & PassEntityOverlay) == 0 && _getDaPointsCount != null;

                if (needShield || needDa)
                {
                    int pLim = Math.Min(Main.maxPlayers, players.Length);
                    for (int i = 0; i < pLim; i++)
                    {
                        Player pl = players[i];
                        if (pl == null || !pl.active || pl.dead)
                            continue;

                        if (needShield && _getMagiShield(pl) > 0 && _getVisualMagiShield(pl))
                        {
                            mask |= PassVoidStarWake;
                            needShield = false;
                        }
                        if (needDa && _getDaPointsCount(pl) > 2)
                        {
                            mask |= PassEntityOverlay;
                            needDa = false;
                        }
                        if (!needShield && !needDa)
                            break;
                    }
                }

                if ((mask & PassFragWarp) == 0 &&
                    _getVoidOreNearby != null &&
                    (_getTileEffectConfig == null || _getTileEffectConfig()))
                {
                    Player lp = Main.LocalPlayer;
                    if (lp != null && lp.active && _getVoidOreNearby(lp) > 0)
                        mask |= PassFragWarp;
                }
            }

            // 3. Check CruiserHead phase 2 for LateOverlay (O(1) EntityCensus skip when CruiserHead is absent)
            if ((mask & PassLateOverlay) == 0 && _cruiserHeadNpcType > 0 &&
                (_cruiserHeadNpcFlag == 0UL || EntityCensusSystem.HasNpcFlag(_cruiserHeadNpcFlag)))
            {
                NPC[] npcs = Main.npc;
                if (npcs != null)
                {
                    int activeNpcs = EntityCensusSystem.GetActiveNpcSlots(out int[] activeNpcSlots);
                    for (int k = 0; k < activeNpcs; k++)
                    {
                        int slot = activeNpcSlots[k];
                        if ((uint)slot >= (uint)npcs.Length)
                            continue;

                        NPC n = npcs[slot];
                        if (n != null && n.active && n.type == _cruiserHeadNpcType)
                        {
                            if (_getCruiserHeadPhase == null || (n.ModNPC != null && _getCruiserHeadPhase(n.ModNPC) == 2))
                            {
                                mask |= PassLateOverlay;
                                break;
                            }
                        }
                    }
                }
            }

            // 4. Scan InnoVault PRTs belonging to CalamityEntropy using memoized Type -> pass-flag cache
            if (((mask & (PassVoid | PassAbyssal | PassPixel)) != (PassVoid | PassAbyssal | PassPixel)) &&
                _getPrtList != null && _getPrtActive != null && _getPrtMod != null)
            {
                IList prts = _getPrtList();
                if (prts != null)
                {
                    int count = prts.Count;
                    Mod ceMod = _ceMod;
                    for (int i = 0; i < count; i++)
                    {
                        object pt = prts[i];
                        if (pt == null || !_getPrtActive(pt) || _getPrtMod(pt) != ceMod)
                            continue;

                        Type ptType = pt.GetType();
                        if (!PrtPassFlagsCache.TryGetValue(ptType, out int prtFlags))
                        {
                            prtFlags = 0;
                            if (_prtAbyssalType != null && _prtAbyssalType.IsAssignableFrom(ptType))
                                prtFlags |= PassAbyssal;
                            else if (_prtVoidType != null && _prtVoidType.IsAssignableFrom(ptType))
                                prtFlags |= PassVoid;

                            if (_iAdditivePrtType != null && _iAdditivePrtType.IsAssignableFrom(ptType))
                                prtFlags |= PassPixel;
                            else if (_iPixelPassPrtType != null && _iPixelPassPrtType.IsAssignableFrom(ptType))
                                prtFlags |= (_getPixelPassFlag == null ? PassPixel : PrtNeedsPixelFlagCheck);

                            PrtPassFlagsCache[ptType] = prtFlags;
                        }

                        mask |= (prtFlags & ~PrtNeedsPixelFlagCheck);
                        if ((mask & PassPixel) == 0 && (prtFlags & PrtNeedsPixelFlagCheck) != 0 && _getPixelPassFlag(pt))
                            mask |= PassPixel;

                        if ((mask & (PassVoid | PassAbyssal | PassPixel)) == (PassVoid | PassAbyssal | PassPixel))
                            break;
                    }
                }
            }

            _cachedPassMask = mask;
            return mask;
        }

        private int SetupMetaballHooks(Assembly ceAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type[] spawnSig = { typeof(Vector2), typeof(Vector2), typeof(float) };

            try
            {
                Type eclipseType = ceAsm.GetType("CalamityEntropy.Content.EclipseMetaball");
                if (eclipseType != null)
                {
                    PropertyInfo prop = eclipseType.GetProperty("Particles", sFlags);
                    if (prop != null)
                    {
                        _eclipseTrimmer = ParticlePoolFactory.TryCreateFromStaticMember(eclipseType, prop, "CE.EclipseMetaball");
                        _getEclipseCount = CompileStaticListCount(prop);
                        _clearEclipse = CompileStaticListClear(prop);
                    }
                    MethodInfo spawn = eclipseType.GetMethod("SpawnParticle", sFlags, null, spawnSig, null);
                    if (spawn != null && spawn.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(spawn, (Action<Action<Vector2, Vector2, float>, Vector2, Vector2, float>)OnSpawnEclipseMetaball);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEntropyOpt EclipseMetaball hook skipped: {ex.Message}");
            }

            try
            {
                Type shadowType = ceAsm.GetType("CalamityEntropy.Content.ShadowMetaball");
                if (shadowType != null)
                {
                    PropertyInfo prop = shadowType.GetProperty("Particles", sFlags);
                    if (prop != null)
                    {
                        _shadowTrimmer = ParticlePoolFactory.TryCreateFromStaticMember(shadowType, prop, "CE.ShadowMetaball");
                        _getShadowCount = CompileStaticListCount(prop);
                        _clearShadow = CompileStaticListClear(prop);
                    }
                    MethodInfo spawn = shadowType.GetMethod("SpawnParticle", sFlags, null, spawnSig, null);
                    if (spawn != null && spawn.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(spawn, (Action<Action<Vector2, Vector2, float>, Vector2, Vector2, float>)OnSpawnShadowMetaball);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEntropyOpt ShadowMetaball hook skipped: {ex.Message}");
            }

            return hooked;
        }

        private static bool ShouldAllowMetaballSpawn(Vector2 pos, Func<int> countGetter)
        {
            if (!OptimizerCache.ConfigLoaded || Main.gameMenu ||
                OptimizerCache.ShouldBypassParticlesForCalmPC ||
                OptimizerCache.IsMaximumParticles ||
                OptimizerCache.PreserveVanillaVisuals ||
                OptimizerCache.EffectiveIsFlagshipOrPC)
            {
                return true;
            }

            if ((pos.X != 0f || pos.Y != 0f) &&
                OptimizerCache.DustMaxX > OptimizerCache.DustMinX &&
                (pos.X < OptimizerCache.DustMinX - 180f ||
                 pos.X > OptimizerCache.DustMaxX + 180f ||
                 pos.Y < OptimizerCache.DustMinY - 180f ||
                 pos.Y > OptimizerCache.DustMaxY + 180f))
            {
                return false;
            }

            if (countGetter != null && countGetter() >= OptimizerCache.GetEffectiveCalamityMetaballCap())
                return false;

            return true;
        }

        private static void OnSpawnEclipseMetaball(Action<Vector2, Vector2, float> orig, Vector2 pos, Vector2 vel, float size)
        {
            if (ShouldAllowMetaballSpawn(pos, _getEclipseCount))
                orig(pos, vel, size);
        }

        private static void OnSpawnShadowMetaball(Action<Vector2, Vector2, float> orig, Vector2 pos, Vector2 vel, float size)
        {
            if (ShouldAllowMetaballSpawn(pos, _getShadowCount))
                orig(pos, vel, size);
        }

        private int SetupAcropolisDrawSkip(Assembly ceAsm)
        {
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type overlayDrawType = ceAsm.GetType("CalamityEntropy.Common.DrawLayers.CEWorldOverlayDraw");
                Type acroType = ceAsm.GetType("CalamityEntropy.Content.Items.Armor.AzafureT3.AcropolisArmorPlayer");
                if (overlayDrawType == null || acroType == null || !typeof(ModPlayer).IsAssignableFrom(acroType))
                    return 0;

                MethodInfo drawMechs = overlayDrawType.GetMethod("DrawAcropolisMechs", sFlags, null, Type.EmptyTypes, null);
                FieldInfo mechFrameField = acroType.GetField("MechFrame", iFlags);
                PropertyInfo mechFrameProp = mechFrameField == null ? acroType.GetProperty("MechFrame", iFlags) : null;
                if (drawMechs == null || drawMechs.ReturnType != typeof(void) || (mechFrameField == null && mechFrameProp == null))
                    return 0;

                MethodInfo getMpOpen = typeof(Player).GetMethod("GetModPlayer", Type.EmptyTypes);
                if (getMpOpen == null || !getMpOpen.IsGenericMethodDefinition)
                    return 0;

                MethodInfo getMpClosed = getMpOpen.MakeGenericMethod(acroType);
                ParameterExpression pPlayer = Expression.Parameter(typeof(Player), "p");
                Expression mpExpr = Expression.Call(pPlayer, getMpClosed);
                Expression frameExpr = mechFrameField != null
                    ? Expression.Field(mpExpr, mechFrameField)
                    : Expression.Property(mpExpr, mechFrameProp);
                if (frameExpr.Type != typeof(int))
                    return 0;

                _acropolisPlayerType = acroType;
                _getAcropolisMechFrame = Expression.Lambda<Func<Player, int>>(frameExpr, pPlayer)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(drawMechs, (Action<Action>)OnDrawAcropolisMechs);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityEntropyOpt DrawAcropolisMechs hook skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnDrawAcropolisMechs(Action orig)
        {
            if (OptimizerCache.ConfigLoaded && _getAcropolisMechFrame != null && !Main.gameMenu)
            {
                Player[] players = Main.player;
                if (players != null)
                {
                    bool anyMech = false;
                    int lim = Math.Min(Main.maxPlayers, players.Length);
                    for (int i = 0; i < lim; i++)
                    {
                        Player pl = players[i];
                        if (pl != null && pl.active && _getAcropolisMechFrame(pl) >= 1)
                        {
                            anyMech = true;
                            break;
                        }
                    }
                    if (!anyMech)
                        return;
                }
            }

            orig();
        }

        private bool BindClientConfig(Assembly ceAsm)
        {
            try
            {
                Type cfgType = ceAsm.GetType("CalamityEntropy.Common.Config");
                if (cfgType == null || !typeof(ModConfig).IsAssignableFrom(cfgType))
                    return false;

                PropertyInfo instProp = cfgType.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                object inst = instProp?.GetValue(null);
                if (inst == null)
                    return false;

                if (inst is ModConfig mc && mc.Mode != ConfigScope.ClientSide)
                    return false;

                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _cfgScreenShakePowerProp = cfgType.GetProperty("ScreenShakePower", iFlags);
                _cfgChainsawShakeProp = cfgType.GetProperty("ChainsawShakeScreen", iFlags);
                _cfgScreenWarpProp = cfgType.GetProperty("ScreenWarpEffects", iFlags);

                if (_cfgScreenShakePowerProp != null && _cfgScreenShakePowerProp.CanRead && _cfgScreenShakePowerProp.CanWrite &&
                    _cfgScreenShakePowerProp.PropertyType == typeof(float) && _cfgScreenShakePowerProp.GetValue(inst) is float ssp)
                {
                    _origScreenShakePower = ssp;
                    _hasOrigScreenShakePower = true;
                }
                if (_cfgChainsawShakeProp != null && _cfgChainsawShakeProp.CanRead && _cfgChainsawShakeProp.CanWrite &&
                    _cfgChainsawShakeProp.PropertyType == typeof(bool) && _cfgChainsawShakeProp.GetValue(inst) is bool cs)
                {
                    _origChainsawShake = cs;
                    _hasOrigChainsawShake = true;
                }
                if (_cfgScreenWarpProp != null && _cfgScreenWarpProp.CanRead && _cfgScreenWarpProp.CanWrite &&
                    _cfgScreenWarpProp.PropertyType == typeof(bool) && _cfgScreenWarpProp.GetValue(inst) is bool sw)
                {
                    _origScreenWarp = sw;
                    _hasOrigScreenWarp = true;
                }

                if (!_hasOrigScreenShakePower && !_hasOrigChainsawShake && !_hasOrigScreenWarp)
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
                if (_hasOrigScreenShakePower && _cfgScreenShakePowerProp?.GetValue(saved) is float ssp)
                    _origScreenShakePower = ssp;
                if (_hasOrigChainsawShake && _cfgChainsawShakeProp?.GetValue(saved) is bool cs)
                    _origChainsawShake = cs;
                if (_hasOrigScreenWarp && _cfgScreenWarpProp?.GetValue(saved) is bool sw)
                    _origScreenWarp = sw;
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
                if (_hasOrigScreenShakePower && _cfgScreenShakePowerProp != null)
                    _cfgScreenShakePowerProp.SetValue(_cfgInstance, _origScreenShakePower);
                if (_hasOrigChainsawShake && _cfgChainsawShakeProp != null)
                    _cfgChainsawShakeProp.SetValue(_cfgInstance, _origChainsawShake);
                if (_hasOrigScreenWarp && _cfgScreenWarpProp != null)
                    _cfgScreenWarpProp.SetValue(_cfgInstance, _origScreenWarp);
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
                if (_hasOrigScreenShakePower && _cfgScreenShakePowerProp != null)
                {
                    float target = OptimizerCache.DisableScreenshake ? 0f : _origScreenShakePower;
                    _cfgScreenShakePowerProp.SetValue(_cfgInstance, target);
                    if (target != _origScreenShakePower)
                        changed = true;
                }
                if (_hasOrigChainsawShake && _cfgChainsawShakeProp != null)
                {
                    bool target = OptimizerCache.DisableScreenshake ? false : _origChainsawShake;
                    _cfgChainsawShakeProp.SetValue(_cfgInstance, target);
                    if (target != _origChainsawShake)
                        changed = true;
                }
                if (_hasOrigScreenWarp && _cfgScreenWarpProp != null)
                {
                    bool cutWarp = OptimizerCache.CutCosmeticFiltersAndWeather &&
                        !OptimizerCache.EffectiveIsFlagshipOrPC &&
                        (OptimizerCache.EffectiveIsUltraLow || OptimizerCache.EffectiveProfileQualityTier >= 3);
                    bool target = cutWarp ? false : _origScreenWarp;
                    _cfgScreenWarpProp.SetValue(_cfgInstance, target);
                    if (target != _origScreenWarp)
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

            uint tick = Main.GameUpdateCount;

            if (_cfgInstance != null && !OptimizerCache.ExternalConfigUiOpen &&
                (_lastCfgRev != OptimizerCache.ConfigRevision ||
                 _lastCfgBoss != OptimizerCache.AnyBossAlive ||
                 _lastCfgStress != OptimizerCache.AdaptiveStressLevel))
            {
                _lastCfgRev = OptimizerCache.ConfigRevision;
                _lastCfgBoss = OptimizerCache.AnyBossAlive;
                _lastCfgStress = OptimizerCache.AdaptiveStressLevel;
                SyncClientConfig();
            }

            if ((_eclipseTrimmer != null || _shadowTrimmer != null) &&
                !OptimizerCache.ShouldBypassParticlesForCalmPC &&
                !OptimizerCache.IsMaximumParticles &&
                !OptimizerCache.PreserveVanillaVisuals &&
                !OptimizerCache.EffectiveIsFlagshipOrPC)
            {
                uint cadence = OptimizerCache.AnyBossAlive ? 10u : 20u;
                if (tick % cadence == 6u)
                {
                    int cap = OptimizerCache.GetEffectiveCalamityMetaballCap();
                    float minX = OptimizerCache.DustMinX - 180f;
                    float maxX = OptimizerCache.DustMaxX + 180f;
                    float minY = OptimizerCache.DustMinY - 180f;
                    float maxY = OptimizerCache.DustMaxY + 180f;
                    _eclipseTrimmer?.Trim(cap, true, minX, maxX, minY, maxY);
                    _shadowTrimmer?.Trim(cap, true, minX, maxX, minY, maxY);
                }
            }
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreClientConfig();
            try { _clearEclipse?.Invoke(); } catch { }
            try { _clearShadow?.Invoke(); } catch { }
            _lastCfgRev = uint.MaxValue;
            _lastCfgBoss = false;
            _lastCfgStress = -1;
            _lastPassScanTick = uint.MaxValue;
            _cachedPassMask = 0;
        }

        public override void Unload()
        {
            RestoreClientConfig();
            _active = false;
            _pipelineFaulted = false;
            _ceMod = null;

            _getPixelPassActive = null;
            _drawVoidMasks = null;
            _drawVoidParticles = null;
            _applyVoidBackground = null;
            _drawNonPixVoid = null;
            _drawAbyssal = null;
            _drawBlood = null;
            _drawVoidStarWake = null;
            _preparePixelShader = null;
            _drawPixelPassContents = null;
            _applyPixelShaderDefault = null;
            _drawScreenOverlayDirect = null;
            _drawSlashWarp = null;
            _drawFragWarp = null;
            _drawFlashBloom = null;
            _drawLateOverlay = null;
            _drawCutScreen = null;
            _drawBlackMask = null;

            _getFlashStrength = null;
            _getCutScreen = null;
            _getBlackMaskAlpha = null;
            _getScreenWarpConfig = null;
            _getTileEffectConfig = null;

            _projPassFlags = Array.Empty<int>();
            _cruiserHeadNpcType = -1;
            _cruiserHeadNpcFlag = 0UL;
            _cruiserSlashProjType = -1;
            _cruiserShadowProjType = -1;
            _getCruiserSlashCt = null;
            _getCruiserShadowAlpha = null;
            _getCruiserHeadPhase = null;

            _eModPlayerType = null;
            _getMagiShield = null;
            _getVisualMagiShield = null;
            _getDaPointsCount = null;
            _getVoidOreNearby = null;

            _getPrtList = null;
            _getPrtActive = null;
            _getPrtMod = null;
            _prtVoidType = null;
            _prtAbyssalType = null;
            _iAdditivePrtType = null;
            _iPixelPassPrtType = null;
            _getPixelPassFlag = null;
            PrtPassFlagsCache.Clear();
            _lastPassScanTick = uint.MaxValue;
            _cachedPassMask = 0;

            _acropolisPlayerType = null;
            _getAcropolisMechFrame = null;

            _getEclipseCount = null;
            _getShadowCount = null;
            _eclipseTrimmer = null;
            _shadowTrimmer = null;
            _clearEclipse = null;
            _clearShadow = null;

            _cfgType = null;
            _cfgInstance = null;
            _cfgScreenShakePowerProp = null;
            _cfgChainsawShakeProp = null;
            _cfgScreenWarpProp = null;
            _hasOrigScreenShakePower = false;
            _hasOrigChainsawShake = false;
            _hasOrigScreenWarp = false;
            _cfgApplied = false;
            _cfgGuardRegistered = false;
            _lastCfgRev = uint.MaxValue;
            _lastCfgBoss = false;
            _lastCfgStress = -1;
        }

        private static Action<GraphicsDevice> BindStaticGd(Type t, string name)
        {
            MethodInfo m = t.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(GraphicsDevice) }, null);
            if (m == null || m.ReturnType != typeof(void))
                return null;
            return (Action<GraphicsDevice>)Delegate.CreateDelegate(typeof(Action<GraphicsDevice>), m);
        }

        private static Action BindStaticVoid(Type t, string name)
        {
            MethodInfo m = t.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (m == null || m.ReturnType != typeof(void))
                return null;
            return (Action)Delegate.CreateDelegate(typeof(Action), m);
        }

        private static Func<float> CompileStaticFloatGetter(Type t, string name)
        {
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo fi = t.GetField(name, sFlags);
            if (fi != null && fi.FieldType == typeof(float))
            {
                return Expression.Lambda<Func<float>>(Expression.Field(null, fi))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
            }
            PropertyInfo pi = t.GetProperty(name, sFlags);
            if (pi != null && pi.PropertyType == typeof(float))
            {
                return Expression.Lambda<Func<float>>(Expression.Property(null, pi))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);
            }
            return null;
        }

        private static Func<object, int> CompileObjIntFieldGetter(Type t, string fieldName)
        {
            if (t == null)
                return null;
            FieldInfo fi = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fi == null || fi.FieldType != typeof(int))
                return null;
            ParameterExpression p = Expression.Parameter(typeof(object), "o");
            return Expression.Lambda<Func<object, int>>(Expression.Field(Expression.Convert(p, t), fi), p)
                .Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static Func<object, float> CompileObjFloatFieldGetter(Type t, string fieldName)
        {
            if (t == null)
                return null;
            FieldInfo fi = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fi == null || fi.FieldType != typeof(float))
                return null;
            ParameterExpression p = Expression.Parameter(typeof(object), "o");
            return Expression.Lambda<Func<object, float>>(Expression.Field(Expression.Convert(p, t), fi), p)
                .Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static Func<int> CompileStaticListCount(PropertyInfo listProp)
        {
            PropertyInfo countProp = listProp.PropertyType.GetProperty("Count");
            if (countProp == null || countProp.PropertyType != typeof(int))
                return null;
            ParameterExpression v = Expression.Variable(listProp.PropertyType, "l");
            Expression body = Expression.Block(
                new[] { v },
                Expression.Assign(v, Expression.Property(null, listProp)),
                Expression.Condition(
                    Expression.NotEqual(v, Expression.Constant(null, listProp.PropertyType)),
                    Expression.Property(v, countProp),
                    Expression.Constant(0)));
            return Expression.Lambda<Func<int>>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
        }

        private static Action CompileStaticListClear(PropertyInfo listProp)
        {
            MethodInfo clearM = listProp.PropertyType.GetMethod("Clear", Type.EmptyTypes);
            if (clearM == null)
                return null;
            ParameterExpression v = Expression.Variable(listProp.PropertyType, "l");
            Expression body = Expression.Block(
                new[] { v },
                Expression.Assign(v, Expression.Property(null, listProp)),
                Expression.IfThen(
                    Expression.NotEqual(v, Expression.Constant(null, listProp.PropertyType)),
                    Expression.Call(v, clearM)));
            return Expression.Lambda<Action>(body).Compile(OptimizerCache.PreferInterpretedExpressions);
        }
    }
}
