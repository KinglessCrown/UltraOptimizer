using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.DataStructures;
using Terraria.Graphics.Effects;
using Terraria.Graphics.Renderers;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Client-side lossless &amp; profile-aware optimizer for:
    /// 1. SpiritReforged (v0.2.3+):
    ///    - CompositeRenderer.DrawComposite lossless idle skip (kills 6+ fullscreen 2x overdraw blits + 6 closures/frame).
    ///    - IDrawPixelated.PixelatedDrawLoader.DrawPixelTarget lossless idle skip (kills idle fullscreen 2x blit/frame).
    ///    - Periodic off-screen/cap trimming on world ParticleRenderers (safely preserving UI layers &amp; ShockGlyph DrawQueue).
    ///    - Save-guarded ReforgedClientConfig sync (ScreenshakeStrength, ReflectionDetail capped to 1 on mobile).
    ///    - Optional BoidManager ambient ocean fish skip under EnvironmentDetail == Minimal.
    /// 2. Fargowiltas (Fargo's Mutant Mod v3.4+):
    ///    - EnchantedTreeTileEntity.DrawEnchantedTrees lossless idle skip (kills empty Immediate SpriteBatch flushes).
    ///    - FargoBuffOverlay.ShouldDraw zero-alloc replacement (eliminates per-frame LINQ allocation).
    /// 3. Daybreak (v3.0.0+ assembly-split):
    ///    - ScreenFilterRenderer.RequiresScreenTarget() returns FILTERS_BY_PRIORITY.Count > 0 (stops forced EndCapture).
    ///    - RenderLayerRenderer.Draw_RenderLayers skips empty sb.Scope() flushes.
    ///    - ItemTextureRenderer.PopulateTargets() skips 10,000+ item scan when render_targets.Count == 0.
    /// Zero hard dependencies, 100% iOS/Android AOT-safe (PreferInterpretedExpressions).
    /// </summary>
    public class SpiritAndFargoMutantOptimizerSystem : ModSystem
    {
        // ---- SpiritReforged state ----
        private static bool _spiritActive;
        private static Type _iCompositeType;
        private static Func<object, bool> _isCompositeParticle;
        private static bool _compositeDrewThisFrame;
        private static Func<int> _getCompositeItemsCount;
        private static Func<int> _getPixelElementsCount;
        private static Func<ParticleRenderer[]> _getSpiritRenderers;
        private static ParticleRenderer _spiritOverInventory;
        private static ParticleRenderer _spiritOverHealthBars;
        private static Type _spiritParticleBaseType;
        private static Func<object, Vector2> _getSpiritParticlePos;
        private static Type _shockBoltType;
        private static Func<IList> _getShockDrawQueue;

        // SpiritReforged ClientConfig
        private static Type _spiritCfgType;
        private static object _spiritCfgInstance;
        private static PropertyInfo _spiritShakeProp;
        private static PropertyInfo _spiritReflProp;
        private static float _origSpiritShake = 1f;
        private static bool _hasOrigSpiritShake;
        private static int _origSpiritRefl = 3;
        private static bool _hasOrigSpiritRefl;
        private static bool _spiritCfgApplied;
        private static bool _spiritCfgGuardRegistered;
        private static uint _lastSpiritCfgRev = uint.MaxValue;
        private static bool _lastSpiritCfgBoss;

        // ---- Fargowiltas (Mutant Mod) state ----
        private static Func<List<Point16>> _getEnchantedTrees;
        private static Type _enchantedTreeTeType;
        private static Func<object, int> _getEnchantedTreeFruitCount;
        private static Func<bool[]> _getFargoBuffBlacklist;

        // ---- Daybreak v3.0.0 state ----
        private static Func<int> _getDaybreakFilterCount;
        private static Func<IDictionary> _getDaybreakLayersDict;
        private static Func<int> _getDaybreakItemTargetsCount;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ &&
                (ModLoader.HasMod("SpiritReforged") || ModLoader.HasMod("Fargowiltas") || ModLoader.HasMod("Daybreak"));
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            int spiritHooks = SetupSpiritReforged();
            int mutantHooks = SetupFargosMutant();
            int daybreakHooks = SetupDaybreakV3();

            if (spiritHooks > 0 || _spiritCfgInstance != null || mutantHooks > 0 || daybreakHooks > 0)
            {
                Mod.Logger.Info(
                    $"SpiritFargoDaybreakOpt: active (spirit={spiritHooks}h/cfg={_spiritCfgInstance != null}, fargoMutant={mutantHooks}h, daybreakV3={daybreakHooks}h).");
            }
        }

        // =====================================================================
        // 1. SpiritReforged
        // =====================================================================
        private int SetupSpiritReforged()
        {
            if (!ModLoader.TryGetMod("SpiritReforged", out Mod spiritMod) || spiritMod.Code == null)
                return 0;

            Assembly asm = spiritMod.Code;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            int hooked = 0;

            // 1a. CompositeRenderer.SetupTarget + DrawComposite
            try
            {
                Type compType = asm.GetType("SpiritReforged.Content.Particles.CompositeRenderer");
                if (compType != null)
                {
                    _iCompositeType = compType.GetNestedType("ICompositeRendering", BindingFlags.Public | BindingFlags.NonPublic);
                    if (_iCompositeType != null)
                    {
                        ParameterExpression pObj = Expression.Parameter(typeof(object), "p");
                        _isCompositeParticle = Expression.Lambda<Func<object, bool>>(
                            Expression.TypeIs(pObj, _iCompositeType), pObj)
                            .Compile(OptimizerCache.PreferInterpretedExpressions);
                    }
                    FieldInfo itemsField = compType.GetField("CompositeItems", sFlags);
                    if (itemsField != null)
                        _getCompositeItemsCount = CompileStaticCollectionCount(itemsField);

                    MethodInfo setupM = compType.GetMethod("SetupTarget", sFlags, null, Type.EmptyTypes, null);
                    MethodInfo drawM = compType.GetMethod("DrawComposite", sFlags, null, new[] { typeof(ParticleRenderer) }, null);
                    if (setupM != null && setupM.ReturnType == typeof(void) &&
                        drawM != null && drawM.ReturnType == typeof(void))
                    {
                        MonoModHooks.Add(setupM, (Action<Action>)OnSpiritCompositeSetup);
                        MonoModHooks.Add(drawM, (Action<Action<ParticleRenderer>, ParticleRenderer>)OnSpiritDrawComposite);
                        hooked += 2;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"SpiritReforgedOpt CompositeRenderer hooks skipped: {ex.Message}");
            }

            // 1b. IDrawPixelated+PixelatedDrawLoader.DrawPixelTarget
            try
            {
                Type loaderType = asm.GetType("SpiritReforged.Common.Visuals.IDrawPixelated+PixelatedDrawLoader");
                if (loaderType != null)
                {
                    FieldInfo elemField = loaderType.GetField("_elements", sFlags);
                    MethodInfo drawPix = loaderType.GetMethod("DrawPixelTarget", sFlags, null, new[] { typeof(On_Main.orig_DrawItems), typeof(Main) }, null);
                    if (elemField != null && drawPix != null && drawPix.ReturnType == typeof(void))
                    {
                        _getPixelElementsCount = CompileStaticCollectionCount(elemField);
                        if (_getPixelElementsCount != null)
                        {
                            MonoModHooks.Add(
                                drawPix,
                                (Action<Action<On_Main.orig_DrawItems, Main>, On_Main.orig_DrawItems, Main>)OnSpiritDrawPixelTarget);
                            hooked++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"SpiritReforgedOpt PixelatedDrawLoader hook skipped: {ex.Message}");
            }

            // 1c. BoidManager ambient fish throttle under EnvironmentDetail == Minimal
            try
            {
                Type boidMgr = asm.GetType("SpiritReforged.Content.Ocean.Boids.BoidManager");
                MethodInfo boidUpd = boidMgr?.GetMethod("Update", sFlags, null, Type.EmptyTypes, null);
                MethodInfo boidDraw = boidMgr?.GetMethod("Draw", sFlags, null, new[] { typeof(SpriteBatch) }, null);
                if (boidUpd != null && boidUpd.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(boidUpd, (Action<Action>)OnSpiritBoidUpdate);
                    hooked++;
                }
                if (boidDraw != null && boidDraw.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(boidDraw, (Action<Action<SpriteBatch>, SpriteBatch>)OnSpiritBoidDraw);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"SpiritReforgedOpt BoidManager hooks skipped: {ex.Message}");
            }

            // 1d. ParticleRenderers pool trimmer binding
            try
            {
                Type prType = asm.GetType("SpiritReforged.Common.Visuals.ParticleRenderers");
                PropertyInfo renderersProp = prType?.GetProperty("Renderers", sFlags);
                if (renderersProp != null && renderersProp.PropertyType == typeof(ParticleRenderer[]))
                {
                    _getSpiritRenderers = Expression.Lambda<Func<ParticleRenderer[]>>(Expression.Property(null, renderersProp))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    _spiritOverInventory = prType.GetField("OverInventory", sFlags)?.GetValue(null) as ParticleRenderer;
                    _spiritOverHealthBars = prType.GetField("OverHealthBars", sFlags)?.GetValue(null) as ParticleRenderer;
                }

                Type partBase = asm.GetType("SpiritReforged.Common.Visuals.Particle");
                FieldInfo posField = partBase?.GetField("Position", iFlags);
                if (partBase != null && posField != null && posField.FieldType == typeof(Vector2))
                {
                    _spiritParticleBaseType = partBase;
                    ParameterExpression pObj = Expression.Parameter(typeof(object), "p");
                    _getSpiritParticlePos = Expression.Lambda<Func<object, Vector2>>(
                        Expression.Field(Expression.Convert(pObj, partBase), posField), pObj)
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                Type shockSys = asm.GetType("SpiritReforged.Content.Glyphs.Shock.ShockGlyphLightningSystem");
                FieldInfo queueField = shockSys?.GetField("DrawQueue", sFlags);
                if (queueField != null && typeof(IList).IsAssignableFrom(queueField.FieldType))
                {
                    _getShockDrawQueue = Expression.Lambda<Func<IList>>(
                        Expression.Convert(Expression.Field(null, queueField), typeof(IList)))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    _shockBoltType = asm.GetType("SpiritReforged.Content.Glyphs.Shock.ShockBoltParticle");
                }
            }
            catch { }

            // 1e. ReforgedClientConfig binding (ClientSide only)
            BindSpiritClientConfig(asm);

            if (hooked > 0 || _getSpiritRenderers != null || _spiritCfgInstance != null)
                _spiritActive = true;

            return hooked;
        }

        private static void OnSpiritCompositeSetup(Action orig)
        {
            if (_getCompositeItemsCount != null)
                _compositeDrewThisFrame = _getCompositeItemsCount() > 0;
            else
                _compositeDrewThisFrame = true;

            orig();
        }

        private static void OnSpiritDrawComposite(Action<ParticleRenderer> orig, ParticleRenderer renderer)
        {
            if (OptimizerCache.ConfigLoaded)
            {
                if (!_compositeDrewThisFrame || renderer == null)
                    return;

                List<IParticle> list = renderer.Particles;
                if (list == null || list.Count == 0)
                    return;

                if (_isCompositeParticle != null)
                {
                    bool any = false;
                    int n = list.Count;
                    for (int i = 0; i < n; i++)
                    {
                        IParticle p = list[i];
                        if (p != null && _isCompositeParticle(p))
                        {
                            any = true;
                            break;
                        }
                    }
                    if (!any)
                        return;
                }
            }

            orig(renderer);
        }

        private static void OnSpiritDrawPixelTarget(Action<On_Main.orig_DrawItems, Main> orig, On_Main.orig_DrawItems origDrawItems, Main self)
        {
            if (OptimizerCache.ConfigLoaded && _getPixelElementsCount != null && _getPixelElementsCount() == 0)
            {
                origDrawItems(self);
                return;
            }

            orig(origDrawItems, self);
        }

        private static void OnSpiritBoidUpdate(Action orig)
        {
            if (OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                !OptimizerCache.EffectiveIsFlagshipOrPC &&
                OptimizerCache.EffectiveEnvironmentDetail == EnvironmentDetailMode.Minimal)
            {
                return;
            }

            orig();
        }

        private static void OnSpiritBoidDraw(Action<SpriteBatch> orig, SpriteBatch sb)
        {
            if (OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                !OptimizerCache.EffectiveIsFlagshipOrPC &&
                OptimizerCache.EffectiveEnvironmentDetail == EnvironmentDetailMode.Minimal)
            {
                return;
            }

            orig(sb);
        }

        private void BindSpiritClientConfig(Assembly asm)
        {
            try
            {
                Type cfgType = asm.GetType("SpiritReforged.Common.ConfigurationCommon.ReforgedClientConfig");
                if (cfgType == null || !typeof(ModConfig).IsAssignableFrom(cfgType))
                    return;

                MethodInfo getInstOpen = typeof(ModContent).GetMethod("GetInstance", Type.EmptyTypes);
                if (getInstOpen == null || !getInstOpen.IsGenericMethodDefinition)
                    return;

                object inst = getInstOpen.MakeGenericMethod(cfgType).Invoke(null, null);
                if (inst == null)
                    return;

                if (inst is ModConfig mc && mc.Mode != ConfigScope.ClientSide)
                    return;

                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _spiritCfgType = cfgType;
                _spiritCfgInstance = inst;
                _spiritShakeProp = cfgType.GetProperty("ScreenshakeStrength", iFlags);
                _spiritReflProp = cfgType.GetProperty("ReflectionDetail", iFlags);

                if (_spiritShakeProp != null && _spiritShakeProp.CanRead && _spiritShakeProp.CanWrite &&
                    _spiritShakeProp.PropertyType == typeof(float) && _spiritShakeProp.GetValue(inst) is float sh)
                {
                    _origSpiritShake = sh;
                    _hasOrigSpiritShake = true;
                }
                if (_spiritReflProp != null && _spiritReflProp.CanRead && _spiritReflProp.CanWrite &&
                    _spiritReflProp.PropertyType == typeof(int) && _spiritReflProp.GetValue(inst) is int rd)
                {
                    _origSpiritRefl = rd;
                    _hasOrigSpiritRefl = true;
                }

                if (!_hasOrigSpiritShake && !_hasOrigSpiritRefl)
                {
                    _spiritCfgInstance = null;
                    return;
                }

                if (!_spiritCfgGuardRegistered)
                {
                    OptimizerCache.RegisterExternalConfigGuard(RestoreSpiritClientConfig, OnExternalSpiritConfigSaved);
                    _spiritCfgGuardRegistered = true;
                }
            }
            catch { }
        }

        private static void OnExternalSpiritConfigSaved(ModConfig saved)
        {
            if (saved == null || _spiritCfgType == null || saved.GetType() != _spiritCfgType)
                return;

            try
            {
                if (_hasOrigSpiritShake && _spiritShakeProp?.GetValue(saved) is float sh)
                    _origSpiritShake = sh;
                if (_hasOrigSpiritRefl && _spiritReflProp?.GetValue(saved) is int rd)
                    _origSpiritRefl = rd;
            }
            catch { }

            _lastSpiritCfgRev = uint.MaxValue;
        }

        private static void RestoreSpiritClientConfig()
        {
            if (!_spiritCfgApplied || _spiritCfgInstance == null)
                return;

            try
            {
                if (_hasOrigSpiritShake && _spiritShakeProp != null)
                    _spiritShakeProp.SetValue(_spiritCfgInstance, _origSpiritShake);
                if (_hasOrigSpiritRefl && _spiritReflProp != null)
                    _spiritReflProp.SetValue(_spiritCfgInstance, _origSpiritRefl);
            }
            catch { }

            _spiritCfgApplied = false;
            _lastSpiritCfgRev = uint.MaxValue;
        }

        private static void SyncSpiritClientConfig()
        {
            if (_spiritCfgInstance == null || OptimizerCache.ExternalConfigUiOpen)
                return;

            if (OptimizerCache.PreserveVanillaVisuals)
            {
                RestoreSpiritClientConfig();
                return;
            }

            try
            {
                bool changed = false;
                if (_hasOrigSpiritShake && _spiritShakeProp != null)
                {
                    float target = OptimizerCache.DisableScreenshake ? 0f : _origSpiritShake;
                    _spiritShakeProp.SetValue(_spiritCfgInstance, target);
                    if (target != _origSpiritShake)
                        changed = true;
                }
                if (_hasOrigSpiritRefl && _spiritReflProp != null)
                {
                    // Cap ReflectionDetail from 3 -> 1 on mobile/non-vanilla (keeps NPC/player reflections & tile lighting,
                    // eliminates the full second world-render pass in Salt Flats & Ziggurat).
                    bool capRefl = OptimizerCache.ModBossVisualReduction && !OptimizerCache.EffectiveIsFlagshipOrPC && _origSpiritRefl > 1;
                    int target = capRefl ? 1 : _origSpiritRefl;
                    _spiritReflProp.SetValue(_spiritCfgInstance, target);
                    if (target != _origSpiritRefl)
                        changed = true;
                }
                _spiritCfgApplied = changed;
            }
            catch { }
        }

        private static void TrimSpiritParticles()
        {
            if (_getSpiritRenderers == null || _spiritParticleBaseType == null || _getSpiritParticlePos == null)
                return;

            ParticleRenderer[] renderers = _getSpiritRenderers();
            if (renderers == null || renderers.Length == 0)
                return;

            int capPerLayer = Math.Max(12, OptimizerCache.GetEffectiveCalamityParticleCap() / 2);
            bool boundsValid = OptimizerCache.DustMaxX > OptimizerCache.DustMinX;
            float minX = OptimizerCache.DustMinX - 180f;
            float maxX = OptimizerCache.DustMaxX + 180f;
            float minY = OptimizerCache.DustMinY - 180f;
            float maxY = OptimizerCache.DustMaxY + 180f;
            IList shockQueue = _getShockDrawQueue?.Invoke();

            for (int r = 0; r < renderers.Length; r++)
            {
                ParticleRenderer pr = renderers[r];
                if (pr == null || ReferenceEquals(pr, _spiritOverInventory) || ReferenceEquals(pr, _spiritOverHealthBars))
                    continue;

                List<IParticle> list = pr.Particles;
                if (list == null || list.Count == 0)
                    continue;

                int count = list.Count;
                int writeIdx = 0;

                // 1. O(N) in-place compaction: drop nulls and off-screen SpiritReforged Particle instances
                for (int i = 0; i < count; i++)
                {
                    IParticle p = list[i];
                    if (p == null)
                        continue;

                    if (boundsValid && _spiritParticleBaseType.IsAssignableFrom(p.GetType()))
                    {
                        Vector2 pos = _getSpiritParticlePos(p);
                        if ((pos.X != 0f || pos.Y != 0f) &&
                            (pos.X < minX || pos.X > maxX || pos.Y < minY || pos.Y > maxY))
                        {
                            ReleaseSpiritParticle(p, shockQueue);
                            continue;
                        }
                    }

                    if (writeIdx != i)
                        list[writeIdx] = p;
                    writeIdx++;
                }

                if (writeIdx < count)
                    list.RemoveRange(writeIdx, count - writeIdx);

                // 2. O(N) oldest-overflow cap with single RemoveRange
                int excess = list.Count - capPerLayer;
                if (excess > 0)
                {
                    for (int i = 0; i < excess; i++)
                        ReleaseSpiritParticle(list[i], shockQueue);
                    list.RemoveRange(0, excess);
                }
            }
        }

        private static void ReleaseSpiritParticle(IParticle p, IList shockQueue)
        {
            if (shockQueue != null && _shockBoltType != null && p != null && _shockBoltType.IsAssignableFrom(p.GetType()))
            {
                try { shockQueue.Remove(p); } catch { }
            }
            if (p is IPooledParticle pooled)
            {
                try { pooled.RestInPool(); } catch { }
            }
        }

        // =====================================================================
        // 2. Fargowiltas (Fargo's Mutant Mod v3.4+)
        // =====================================================================
        private int SetupFargosMutant()
        {
            if (!ModLoader.TryGetMod("Fargowiltas", out Mod mutantMod) || mutantMod.Code == null)
                return 0;

            Assembly asm = mutantMod.Code;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            int hooked = 0;

            // 2a. EnchantedTreeTileEntity.DrawEnchantedTrees idle flush skip
            try
            {
                Type teType = asm.GetType("Fargowiltas.Content.Items.Tiles.EnchantedTreeTileEntity");
                Type sheetType = asm.GetType("Fargowiltas.Content.Items.Tiles.EnchantedTreeSheet");
                MethodInfo drawTrees = teType?.GetMethod("DrawEnchantedTrees", sFlags, null, Type.EmptyTypes, null);
                FieldInfo treesField = sheetType?.GetField("EnchantedTrees", sFlags);
                FieldInfo fruitsField = teType?.GetField("Fruits", iFlags);
                if (teType != null && drawTrees != null && drawTrees.ReturnType == typeof(void) &&
                    treesField != null && treesField.FieldType == typeof(List<Point16>) && fruitsField != null)
                {
                    PropertyInfo fCountProp = fruitsField.FieldType.GetProperty("Count");
                    if (fCountProp != null && fCountProp.PropertyType == typeof(int))
                    {
                        _enchantedTreeTeType = teType;
                        _getEnchantedTrees = Expression.Lambda<Func<List<Point16>>>(Expression.Field(null, treesField))
                            .Compile(OptimizerCache.PreferInterpretedExpressions);

                        ParameterExpression pObj = Expression.Parameter(typeof(object), "te");
                        ParameterExpression fVar = Expression.Variable(fruitsField.FieldType, "f");
                        Expression body = Expression.Block(
                            new[] { fVar },
                            Expression.Assign(fVar, Expression.Field(Expression.Convert(pObj, teType), fruitsField)),
                            Expression.Condition(
                                Expression.NotEqual(fVar, Expression.Constant(null, fruitsField.FieldType)),
                                Expression.Property(fVar, fCountProp),
                                Expression.Constant(0)));
                        _getEnchantedTreeFruitCount = Expression.Lambda<Func<object, int>>(body, pObj)
                            .Compile(OptimizerCache.PreferInterpretedExpressions);

                        MonoModHooks.Add(drawTrees, (Action<Action>)OnDrawEnchantedTrees);
                        hooked++;
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"FargoMutantOpt DrawEnchantedTrees hook skipped: {ex.Message}");
            }

            // 2b. FargoBuffOverlay.ShouldDraw zero-alloc replacement
            try
            {
                Type overlayType = asm.GetType("Fargowiltas.Content.UI.FargoBuffOverlay");
                Type setsType = asm.GetType("Fargowiltas.Common.Systems.Collections.FargoBuffSets");
                MethodInfo shouldDraw = overlayType?.GetMethod("ShouldDraw", sFlags, null, new[] { typeof(Player) }, null);
                FieldInfo blacklistField = setsType?.GetField("BuffDisplayBlacklist", sFlags);
                if (shouldDraw != null && shouldDraw.ReturnType == typeof(bool) &&
                    blacklistField != null && blacklistField.FieldType == typeof(bool[]))
                {
                    _getFargoBuffBlacklist = Expression.Lambda<Func<bool[]>>(Expression.Field(null, blacklistField))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    MonoModHooks.Add(shouldDraw, (Func<Func<Player, bool>, Player, bool>)OnFargoBuffOverlayShouldDraw);
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"FargoMutantOpt FargoBuffOverlay hook skipped: {ex.Message}");
            }

            return hooked;
        }

        private static void OnDrawEnchantedTrees(Action orig)
        {
            if (OptimizerCache.ConfigLoaded && _getEnchantedTrees != null && _getEnchantedTreeFruitCount != null && _enchantedTreeTeType != null)
            {
                List<Point16> trees = _getEnchantedTrees();
                if (trees == null || trees.Count == 0)
                    return;

                Player lp = Main.LocalPlayer;
                if (lp != null)
                {
                    Vector2 lpCenter = lp.Center;
                    bool anyVisibleFruit = false;
                    int count = trees.Count;
                    for (int i = 0; i < count; i++)
                    {
                        Point16 pos = trees[i];
                        if (!TileEntity.ByPosition.TryGetValue(pos, out TileEntity te) ||
                            te == null || !_enchantedTreeTeType.IsAssignableFrom(te.GetType()))
                        {
                            continue;
                        }

                        if (_getEnchantedTreeFruitCount(te) <= 0)
                            continue;

                        float dx = pos.X * 16f - lpCenter.X;
                        float dy = pos.Y * 16f - lpCenter.Y;
                        // Generous 1500px check (vanilla checks 1200px per fruit; trees can be ~160px tall)
                        if (dx * dx + dy * dy <= 1500f * 1500f)
                        {
                            anyVisibleFruit = true;
                            break;
                        }
                    }

                    if (!anyVisibleFruit)
                        return;
                }
            }

            orig();
        }

        private static bool OnFargoBuffOverlayShouldDraw(Func<Player, bool> orig, Player player)
        {
            if (!OptimizerCache.ConfigLoaded || _getFargoBuffBlacklist == null || player == null)
                return orig(player);

            int[] buffTypes = player.buffType;
            bool[] debuffs = Main.debuff;
            bool[] blacklist = _getFargoBuffBlacklist();
            if (buffTypes == null || debuffs == null || blacklist == null)
                return orig(player);

            int max = Math.Min(Player.MaxBuffs, buffTypes.Length);
            int dLen = debuffs.Length;
            int bLen = blacklist.Length;
            for (int i = 0; i < max; i++)
            {
                int b = buffTypes[i];
                if (b > 0 && (uint)b < (uint)dLen && debuffs[b] && ((uint)b >= (uint)bLen || !blacklist[b]))
                    return true;
            }

            return false;
        }

        // =====================================================================
        // 3. Daybreak v3.0.0+ (assembly-split) lossless idle skips
        // =====================================================================
        private int SetupDaybreakV3()
        {
            if (!ModLoader.TryGetMod("Daybreak", out Mod dbMod) || dbMod.Code == null)
                return 0;

            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            int hooked = 0;

            var dbAlc = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(dbMod.Code);
            IEnumerable<Assembly> searchAsms = dbAlc != null
                ? dbAlc.Assemblies
                : AppDomain.CurrentDomain.GetAssemblies();

            Assembly filtersAsm = null;
            Assembly hooksAsm = null;
            Assembly entitiesAsm = null;
            foreach (Assembly loadedAsm in searchAsms)
            {
                if (loadedAsm == null)
                    continue;

                string n = loadedAsm.GetName().Name;
                if (string.Equals(n, "Daybreak.Rendering.Filters.Owned.V1", StringComparison.Ordinal))
                    filtersAsm = loadedAsm;
                else if (string.Equals(n, "Daybreak.Hooks.V1", StringComparison.Ordinal))
                    hooksAsm = loadedAsm;
                else if (string.Equals(n, "Daybreak.Rendering.Buffers.Entities.V1", StringComparison.Ordinal))
                    entitiesAsm = loadedAsm;
            }

            static Type[] GetLoadableTypes(Assembly asm)
            {
                try { return asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex)
                {
                    if (ex.Types == null) return Array.Empty<Type>();
                    var list = new List<Type>(ex.Types.Length);
                    for (int i = 0; i < ex.Types.Length; i++)
                        if (ex.Types[i] != null) list.Add(ex.Types[i]);
                    return list.ToArray();
                }
                catch { return Array.Empty<Type>(); }
            }

            // 3a. ScreenFilterRenderer.RequiresScreenTarget()
            if (filtersAsm != null)
            {
                try
                {
                    Type[] types = GetLoadableTypes(filtersAsm);
                    for (int i = 0; i < types.Length; i++)
                    {
                        Type t = types[i];
                        if (!t.Name.EndsWith("ScreenFilterRenderer", StringComparison.Ordinal))
                            continue;

                        FieldInfo dictField = t.GetField("FILTERS_BY_PRIORITY", sFlags);
                        MethodInfo reqMethod = t.GetMethod("RequiresScreenTarget", sFlags, null, Type.EmptyTypes, null);
                        if (dictField != null && reqMethod != null && reqMethod.ReturnType == typeof(bool))
                        {
                            _getDaybreakFilterCount = CompileStaticCollectionCount(dictField);
                            if (_getDaybreakFilterCount != null)
                            {
                                MonoModHooks.Add(reqMethod, (Func<Func<bool>, bool>)OnDaybreakRequiresScreenTarget);
                                hooked++;
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"DaybreakOpt ScreenFilterRenderer hook skipped: {ex.Message}");
                }
            }

            // 3b. RenderLayerRenderer.Draw_RenderLayers
            if (hooksAsm != null)
            {
                try
                {
                    Type[] types = GetLoadableTypes(hooksAsm);
                    for (int i = 0; i < types.Length; i++)
                    {
                        Type t = types[i];
                        if (!t.Name.EndsWith("RenderLayerRenderer", StringComparison.Ordinal))
                            continue;

                        FieldInfo layersField = t.GetField("LAYERS", sFlags);
                        MethodInfo drawMethod = t.GetMethod(
                            "Draw_RenderLayers",
                            sFlags,
                            null,
                            new[] { typeof(On_OverlayManager.orig_Draw), typeof(OverlayManager), typeof(SpriteBatch), typeof(RenderLayers), typeof(bool) },
                            null);
                        if (layersField != null && typeof(IDictionary).IsAssignableFrom(layersField.FieldType) &&
                            drawMethod != null && drawMethod.ReturnType == typeof(void))
                        {
                            _getDaybreakLayersDict = Expression.Lambda<Func<IDictionary>>(
                                Expression.Convert(Expression.Field(null, layersField), typeof(IDictionary)))
                                .Compile(OptimizerCache.PreferInterpretedExpressions);
                            MonoModHooks.Add(
                                drawMethod,
                                (Action<Action<On_OverlayManager.orig_Draw, OverlayManager, SpriteBatch, RenderLayers, bool>, On_OverlayManager.orig_Draw, OverlayManager, SpriteBatch, RenderLayers, bool>)OnDaybreakDrawRenderLayers);
                            hooked++;
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"DaybreakOpt RenderLayerRenderer hook skipped: {ex.Message}");
                }
            }

            // 3c. ItemTextureRenderer.PopulateTargets()
            if (entitiesAsm != null)
            {
                try
                {
                    Type itrType = entitiesAsm.GetType("Daybreak.Rendering.Buffers.Entities.V1.ItemTextureRenderer");
                    FieldInfo targetsField = itrType?.GetField("render_targets", sFlags);
                    MethodInfo popMethod = itrType?.GetMethod("PopulateTargets", sFlags, null, Type.EmptyTypes, null);
                    if (targetsField != null && popMethod != null && popMethod.ReturnType == typeof(void))
                    {
                        _getDaybreakItemTargetsCount = CompileStaticCollectionCount(targetsField);
                        if (_getDaybreakItemTargetsCount != null)
                        {
                            MonoModHooks.Add(popMethod, (Action<Action>)OnDaybreakPopulateItemTargets);
                            hooked++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"DaybreakOpt ItemTextureRenderer hook skipped: {ex.Message}");
                }
            }

            return hooked;
        }

        private static bool OnDaybreakRequiresScreenTarget(Func<bool> orig)
        {
            if (OptimizerCache.ConfigLoaded && _getDaybreakFilterCount != null)
                return _getDaybreakFilterCount() > 0;

            return orig();
        }

        private static void OnDaybreakDrawRenderLayers(
            Action<On_OverlayManager.orig_Draw, OverlayManager, SpriteBatch, RenderLayers, bool> orig,
            On_OverlayManager.orig_Draw origDraw,
            OverlayManager self,
            SpriteBatch sb,
            RenderLayers layer,
            bool beginSpriteBatch)
        {
            if (OptimizerCache.ConfigLoaded && _getDaybreakLayersDict != null)
            {
                IDictionary dict = _getDaybreakLayersDict();
                if (dict == null || dict.Count == 0)
                {
                    origDraw(self, sb, layer, beginSpriteBatch);
                    return;
                }
            }

            orig(origDraw, self, sb, layer, beginSpriteBatch);
        }

        private static void OnDaybreakPopulateItemTargets(Action orig)
        {
            if (OptimizerCache.ConfigLoaded && _getDaybreakItemTargetsCount != null && _getDaybreakItemTargetsCount() == 0)
                return;

            orig();
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !_spiritActive || !OptimizerCache.ConfigLoaded || Main.gameMenu)
                return;

            if (_spiritCfgInstance != null && !OptimizerCache.ExternalConfigUiOpen &&
                (_lastSpiritCfgRev != OptimizerCache.ConfigRevision || _lastSpiritCfgBoss != OptimizerCache.AnyBossAlive))
            {
                _lastSpiritCfgRev = OptimizerCache.ConfigRevision;
                _lastSpiritCfgBoss = OptimizerCache.AnyBossAlive;
                SyncSpiritClientConfig();
            }

            if (_getSpiritRenderers != null &&
                !OptimizerCache.ShouldBypassParticlesForCalmPC &&
                !OptimizerCache.IsMaximumParticles &&
                !OptimizerCache.PreserveVanillaVisuals &&
                !OptimizerCache.EffectiveIsFlagshipOrPC)
            {
                uint cadence = OptimizerCache.AnyBossAlive ? 12u : 24u;
                if (Main.GameUpdateCount % cadence == 9u)
                    TrimSpiritParticles();
            }
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreSpiritClientConfig();
            _compositeDrewThisFrame = false;
            _lastSpiritCfgRev = uint.MaxValue;
            _lastSpiritCfgBoss = false;
        }

        public override void Unload()
        {
            RestoreSpiritClientConfig();
            _spiritActive = false;
            _iCompositeType = null;
            _isCompositeParticle = null;
            _compositeDrewThisFrame = false;
            _getCompositeItemsCount = null;
            _getPixelElementsCount = null;
            _getSpiritRenderers = null;
            _spiritOverInventory = null;
            _spiritOverHealthBars = null;
            _spiritParticleBaseType = null;
            _getSpiritParticlePos = null;
            _shockBoltType = null;
            _getShockDrawQueue = null;

            _spiritCfgType = null;
            _spiritCfgInstance = null;
            _spiritShakeProp = null;
            _spiritReflProp = null;
            _hasOrigSpiritShake = false;
            _hasOrigSpiritRefl = false;
            _spiritCfgApplied = false;
            _spiritCfgGuardRegistered = false;
            _lastSpiritCfgRev = uint.MaxValue;
            _lastSpiritCfgBoss = false;

            _getEnchantedTrees = null;
            _enchantedTreeTeType = null;
            _getEnchantedTreeFruitCount = null;
            _getFargoBuffBlacklist = null;

            _getDaybreakFilterCount = null;
            _getDaybreakLayersDict = null;
            _getDaybreakItemTargetsCount = null;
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
}
