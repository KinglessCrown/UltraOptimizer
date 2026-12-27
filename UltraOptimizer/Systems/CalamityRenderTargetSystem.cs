using System;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Guards CalamityMod off-screen GPU RenderTarget overhead (MetaballManager & LoopingTextureForeground).
    /// Yields at load time when PerformanceFixes is loaded so zero duplicate hooks are registered.
    /// </summary>
    public class CalamityRenderTargetSystem : ModSystem
    {
        private static Func<object> _getMetaballsCollection;
        private static Func<object, bool> _getMetaballAnythingToDraw;
        private static Func<object, float> _getForegroundIntensity;
        private static Func<object, bool> _getForegroundShows;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("CalamityMod");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            bool yieldMetaball = OptimizerCache.ShouldYieldToPF || OptimizerCache.ShouldYieldMobilePerfCalamityMetaballRt;
            bool yieldForeground = OptimizerCache.ShouldYieldToPF || OptimizerCache.ShouldYieldMobilePerfCalamityForeground;

            if (yieldMetaball && yieldForeground)
            {
                if (OptimizerCache.ShouldYieldMobilePerfCalamityMetaballRt || OptimizerCache.ShouldYieldMobilePerfCalamityForeground)
                    OptimizerCache.RecordMobilePerfAbort("CalamityRT");

                string partner = OptimizerCache.ShouldYieldToPF ? "PerformanceFixes" : "MobilePerfSuite (CalamityPerf/ModPackFixes)";
                Mod.Logger.Info($"CalamityRT: yielded to {partner} at load time (0 Calamity RT/foreground hooks registered).");
                return;
            }

            if (!ModLoader.TryGetMod("CalamityMod", out Mod calamity) || calamity.Code == null)
                return;

            if (yieldMetaball)
            {
                if (OptimizerCache.ShouldYieldMobilePerfCalamityMetaballRt)
                    OptimizerCache.RecordMobilePerfAbort("CalamityMetaballRT");
                Mod.Logger.Info("CalamityRT: yielded MetaballManager guard to MobilePerfSuite (HotLoopPooling/CalamityPerfPatch).");
            }
            else
            {
                AttachMetaballGuard(calamity.Code);
            }

            if (yieldForeground)
            {
                if (OptimizerCache.ShouldYieldMobilePerfCalamityForeground)
                    OptimizerCache.RecordMobilePerfAbort("CalamityForegroundRT");
            }
            else
            {
                AttachLoopingForegroundGuard(calamity.Code);
            }
        }

        public override void Unload()
        {
            _getMetaballsCollection = null;
            _getMetaballAnythingToDraw = null;
            _getForegroundIntensity = null;
            _getForegroundShows = null;
        }

        private void AttachMetaballGuard(Assembly calamityAsm)
        {
            try
            {
                Type managerType = calamityAsm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager");
                Type metaballType = calamityAsm.GetType("CalamityMod.Graphics.Metaballs.Metaball");
                if (managerType == null || metaballType == null)
                    return;

                const BindingFlags anyFlags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                MemberInfo listMember = (MemberInfo)managerType.GetField("metaballs", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? managerType.GetProperty("metaballs", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (listMember == null)
                    return;

                Expression listExpr = listMember is FieldInfo lfi
                    ? Expression.Field(null, lfi)
                    : Expression.Property(null, (PropertyInfo)listMember);
                _getMetaballsCollection = Expression.Lambda<Func<object>>(Expression.Convert(listExpr, typeof(object))).Compile(OptimizerCache.PreferInterpretedExpressions);

                MemberInfo anythingMember = (MemberInfo)metaballType.GetProperty("AnythingToDraw", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? metaballType.GetField("AnythingToDraw", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (anythingMember == null)
                    return;

                ParameterExpression mbParam = Expression.Parameter(typeof(object), "m");
                UnaryExpression castMb = Expression.Convert(mbParam, metaballType);
                Expression anythingExpr = anythingMember is PropertyInfo api
                    ? Expression.Property(castMb, api)
                    : Expression.Field(castMb, (FieldInfo)anythingMember);
                if (anythingExpr.Type != typeof(bool))
                    return;

                _getMetaballAnythingToDraw = Expression.Lambda<Func<object, bool>>(anythingExpr, mbParam).Compile(OptimizerCache.PreferInterpretedExpressions);

                MethodInfo prepMethod = managerType.GetMethod("PrepareMetaballTargets", anyFlags);
                if (prepMethod == null || prepMethod.ReturnType != typeof(void))
                    return;

                ParameterInfo[] ps = prepMethod.GetParameters();
                bool hooked = false;

                if (prepMethod.IsStatic)
                {
                    if (ps.Length == 0)
                    {
                        MonoModHooks.Add(prepMethod, (Action<Action>)OnPrepareMetaballStatic0);
                        hooked = true;
                    }
                    else if (ps.Length == 1 && ps[0].ParameterType == typeof(GraphicsDevice))
                    {
                        MonoModHooks.Add(prepMethod, (Action<Action<GraphicsDevice>, GraphicsDevice>)OnPrepareMetaballStaticGd);
                        hooked = true;
                    }
                    else if (ps.Length == 1 && ps[0].ParameterType == typeof(SpriteBatch))
                    {
                        MonoModHooks.Add(prepMethod, (Action<Action<SpriteBatch>, SpriteBatch>)OnPrepareMetaballStaticSb);
                        hooked = true;
                    }
                    else if (ps.Length == 1 && ps[0].ParameterType == typeof(GameTime))
                    {
                        MonoModHooks.Add(prepMethod, (Action<Action<GameTime>, GameTime>)OnPrepareMetaballStaticGt);
                        hooked = true;
                    }
                }
                else
                {
                    if (ps.Length == 0)
                    {
                        MonoModHooks.Add(prepMethod, (Action<Action<object>, object>)OnPrepareMetaballInst0);
                        hooked = true;
                    }
                    else if (ps.Length == 1 && ps[0].ParameterType == typeof(GraphicsDevice))
                    {
                        MonoModHooks.Add(prepMethod, (Action<Action<object, GraphicsDevice>, object, GraphicsDevice>)OnPrepareMetaballInstGd);
                        hooked = true;
                    }
                    else if (ps.Length == 1 && ps[0].ParameterType == typeof(SpriteBatch))
                    {
                        MonoModHooks.Add(prepMethod, (Action<Action<object, SpriteBatch>, object, SpriteBatch>)OnPrepareMetaballInstSb);
                        hooked = true;
                    }
                }

                if (hooked)
                    Mod.Logger.Info("CalamityRT: MetaballManager empty-target guard active.");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityRT MetaballManager guard skipped: {ex.Message}");
                _getMetaballsCollection = null;
                _getMetaballAnythingToDraw = null;
            }
        }

        private void AttachLoopingForegroundGuard(Assembly calamityAsm)
        {
            try
            {
                Type fgType = calamityAsm.GetType("CalamityMod.ForegroundDrawing.LoopingTextures.LoopingTextureForeground");
                if (fgType == null)
                    return;

                const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                MemberInfo intensityMember = (MemberInfo)fgType.GetProperty("Intensity", instFlags)
                    ?? fgType.GetField("Intensity", instFlags);
                if (intensityMember == null)
                    return;

                MethodInfo showsMethod = fgType.GetMethod("DoesThisShow", instFlags, null, Type.EmptyTypes, null);
                if (showsMethod == null || showsMethod.IsAbstract || showsMethod.ReturnType != typeof(bool))
                    return;

                ParameterExpression fgParam = Expression.Parameter(typeof(object), "fg");
                UnaryExpression castFg = Expression.Convert(fgParam, fgType);
                Expression intExpr = intensityMember is PropertyInfo pi
                    ? Expression.Property(castFg, pi)
                    : Expression.Field(castFg, (FieldInfo)intensityMember);
                if (intExpr.Type != typeof(float))
                    return;

                MethodInfo postDraw = fgType.GetMethod("PostDrawTiles", instFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (postDraw == null || postDraw.IsAbstract || postDraw.ReturnType != typeof(void))
                    return;

                _getForegroundIntensity = Expression.Lambda<Func<object, float>>(intExpr, fgParam).Compile(OptimizerCache.PreferInterpretedExpressions);
                _getForegroundShows = Expression.Lambda<Func<object, bool>>(
                    Expression.Call(castFg, showsMethod), fgParam).Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(postDraw, (Action<Action<object>, object>)OnLoopingForegroundPostDrawTiles);
                Mod.Logger.Info("CalamityRT: LoopingTextureForeground zero-intensity guard active.");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityRT LoopingTextureForeground guard skipped: {ex.Message}");
                _getForegroundIntensity = null;
                _getForegroundShows = null;
            }
        }

        private static bool ShouldSkipMetaballTargets()
        {
            if (!OptimizerCache.ConfigLoaded ||
                !OptimizerCache.SkipEmptyCalamityRenderTargets ||
                _getMetaballsCollection == null ||
                _getMetaballAnythingToDraw == null)
            {
                return false;
            }

            try
            {
                object col = _getMetaballsCollection();
                if (col == null)
                    return true;

                if (col is IList list)
                {
                    int count = list.Count;
                    for (int i = 0; i < count; i++)
                    {
                        object mb = list[i];
                        if (mb != null && _getMetaballAnythingToDraw(mb))
                            return false;
                    }
                    return true;
                }

                if (col is IEnumerable enumerable)
                {
                    foreach (object mb in enumerable)
                    {
                        if (mb != null && _getMetaballAnythingToDraw(mb))
                            return false;
                    }
                    return true;
                }
            }
            catch
            {
                _getMetaballsCollection = null;
                _getMetaballAnythingToDraw = null;
            }

            return false;
        }

        private static void OnPrepareMetaballStatic0(Action orig)
        {
            if (!ShouldSkipMetaballTargets())
                orig();
        }

        private static void OnPrepareMetaballStaticGd(Action<GraphicsDevice> orig, GraphicsDevice gd)
        {
            if (!ShouldSkipMetaballTargets())
                orig(gd);
        }

        private static void OnPrepareMetaballStaticSb(Action<SpriteBatch> orig, SpriteBatch sb)
        {
            if (!ShouldSkipMetaballTargets())
                orig(sb);
        }

        private static void OnPrepareMetaballStaticGt(Action<GameTime> orig, GameTime gt)
        {
            if (!ShouldSkipMetaballTargets())
                orig(gt);
        }

        private static void OnPrepareMetaballInst0(Action<object> orig, object self)
        {
            if (!ShouldSkipMetaballTargets())
                orig(self);
        }

        private static void OnPrepareMetaballInstGd(Action<object, GraphicsDevice> orig, object self, GraphicsDevice gd)
        {
            if (!ShouldSkipMetaballTargets())
                orig(self, gd);
        }

        private static void OnPrepareMetaballInstSb(Action<object, SpriteBatch> orig, object self, SpriteBatch sb)
        {
            if (!ShouldSkipMetaballTargets())
                orig(self, sb);
        }

        private static void OnLoopingForegroundPostDrawTiles(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded &&
                OptimizerCache.SkipEmptyCalamityRenderTargets &&
                _getForegroundIntensity != null &&
                _getForegroundShows != null &&
                self != null)
            {
                try
                {
                    if (_getForegroundIntensity(self) <= 0.001f && !_getForegroundShows(self))
                        return;
                }
                catch
                {
                    _getForegroundIntensity = null;
                    _getForegroundShows = null;
                }
            }

            orig(self);
        }
    }
}
