using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameContent.Ambience;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Smart surface parallax, sun/moon glow, background animation, and ambient sky spawner optimizer.
    /// Zero conflict with tML Pocket Launcher MobilePerfSuite:
    /// - Never touches Main.DrawSurfaceBG, Main.RenderBackground, Main.DrawBackground,
    ///   Main.DrawUnderworldBackground, or Main.DrawBackgroundBlackFill, so MobilePerfSuite's
    ///   surfaceBgUgSkip, bgSingleQuad, and RenderTargetCache emptySkip remain 100% active.
    /// - Hooks only the inner parallax layer helpers (none touch SpriteBatch.Begin/End or RenderTargets)
    ///   while preserving SkyManager.DrawToDepth / DrawRemainingDepth so all boss CustomSkies stay intact.
    /// - Strictly profile-connected via OptimizerCache.ShouldSkipFarBackgroundParallax &amp;
    ///   ShouldSkipAllSurfaceParallaxLayers (100% vanilla on Flagship/PC calm, VanillaBackend, and calm VanillaBossBoost).
    /// </summary>
    public class BackgroundParallaxOptimizerSystem : ModSystem
    {
        private static readonly List<Hook> _hooks = new();

        private delegate void OrigBackMountainsInt(Main self, int bgStyle);
        private delegate void HookBackMountainsInt(OrigBackMountainsInt orig, Main self, int bgStyle);

        private delegate void OrigBiomeSurfaceLayer(Main self, double bgTopY, float pushBGTopHack, int pushBGTopHack2, int[] textureSlotsToDraw);
        private delegate void HookBiomeSurfaceLayer(OrigBiomeSurfaceLayer orig, Main self, double bgTopY, float pushBGTopHack, int pushBGTopHack2, int[] textureSlotsToDraw);

        private delegate void OrigGoodEvilDesert(Main self, double bgTopY, float pushBGTopHack, int pushBGTopHack2);
        private delegate void HookGoodEvilDesert(OrigGoodEvilDesert orig, Main self, double bgTopY, float pushBGTopHack, int pushBGTopHack2);

        private delegate void OrigDrawSunAndMoon(Main self, Main.SceneArea sceneArea, Color moonColor, Color sunColor, float tempMushroomInfluence);
        private delegate void HookDrawSunAndMoon(OrigDrawSunAndMoon orig, Main self, Main.SceneArea sceneArea, Color moonColor, Color sunColor, float tempMushroomInfluence);

        private delegate void OrigStaticVoid();
        private delegate void HookStaticVoid(OrigStaticVoid orig);

        private delegate void OrigSurfaceLoaderVoid(SurfaceBackgroundStylesLoader self);
        private delegate void HookSurfaceLoaderVoid(OrigSurfaceLoaderVoid orig, SurfaceBackgroundStylesLoader self);

        private delegate void OrigSurfaceLoaderInt(SurfaceBackgroundStylesLoader self, int style);
        private delegate void HookSurfaceLoaderInt(OrigSurfaceLoaderInt orig, SurfaceBackgroundStylesLoader self, int style);

        private delegate void OrigAmbienceUpdate(AmbienceServer self);
        private delegate void HookAmbienceUpdate(OrigAmbienceUpdate orig, AmbienceServer self);

        private static readonly string[] VanillaBiomeLayerMethods =
        {
            "DrawSurfaceBG_Forest",
            "DrawSurfaceBG_Crimson",
            "DrawSurfaceBG_Corrupt",
            "DrawSurfaceBG_Snow",
            "DrawSurfaceBG_Hallow",
            "DrawSurfaceBG_Jungle",
            "DrawSurfaceBG_Desert",
            "DrawSurfaceBG_Mushroom"
        };

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ;
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            Type mainType = typeof(Main);
            Type sbslType = typeof(SurfaceBackgroundStylesLoader);
            int farHooks = 0;
            int midCloseHooks = 0;
            int miscHooks = 0;

            // 1. Far parallax mountain layers & modded far layer (NoFarLayers + NoParallax tiers)
            // Never skip DrawSurfaceBG_BackMountainsStep1/Step2 directly because they compute bgTopY,
            // bgStartX, bgLoops, bgParallax, ColorOfSurfaceBackgroundsModified, and call SkyManager.DrawToDepth.
            // Skipping only DrawSurfaceBG_DrawBackMountainsLayer + DrawFarTexture eliminates 100% of far-layer
            // sprite draws while keeping all background coordinates and CustomSky depth layers 100% vanilla.
            if (TryAddHook(mainType.GetMethod("DrawSurfaceBG_DrawBackMountainsLayer", iFlags, null, new[] { typeof(int) }, null), (HookBackMountainsInt)OnDrawBackMountainsLayer))
                farHooks++;
            if (TryAddHook(sbslType.GetMethod("DrawFarTexture", iFlags, null, Type.EmptyTypes, null), (HookSurfaceLoaderVoid)OnDrawFarTexture))
                farHooks++;

            // 2. Mid & close surface parallax layers (NoParallax/MinimalWithSun tier; SkyManager preserves all CustomSkies)
            if (TryAddHook(sbslType.GetMethod("DrawMiddleTexture", iFlags, null, Type.EmptyTypes, null), (HookSurfaceLoaderVoid)OnDrawMiddleTexture))
                midCloseHooks++;
            if (TryAddHook(sbslType.GetMethod("DrawCloseBackground", iFlags, null, new[] { typeof(int) }, null), (HookSurfaceLoaderInt)OnDrawCloseBackground))
                midCloseHooks++;

            Type[] biomeSig = { typeof(double), typeof(float), typeof(int), typeof(int[]) };
            for (int i = 0; i < VanillaBiomeLayerMethods.Length; i++)
            {
                if (TryAddHook(mainType.GetMethod(VanillaBiomeLayerMethods[i], iFlags, null, biomeSig, null), (HookBiomeSurfaceLayer)OnVanillaBiomeSurfaceLayer))
                    midCloseHooks++;
            }

            if (TryAddHook(mainType.GetMethod("DrawSurfaceBG_GoodEvilDesert", iFlags, null, new[] { typeof(double), typeof(float), typeof(int) }, null), (HookGoodEvilDesert)OnGoodEvilDesert))
                midCloseHooks++;

            // 3. Sun/moon multi-pass glow skip on MinimalWithSun (never during Eclipse/Moon events)
            if (TryAddHook(mainType.GetMethod("DrawSunAndMoon", iFlags, null, new[] { typeof(Main.SceneArea), typeof(Color), typeof(Color), typeof(float) }, null), (HookDrawSunAndMoon)OnDrawSunAndMoon))
                miscHooks++;

            // 4. Background animation tick throttle & ambient sky spawner skip
            if (TryAddHook(mainType.GetMethod("DoUpdate_AnimateBackgrounds", sFlags, null, Type.EmptyTypes, null), (HookStaticVoid)OnAnimateBackgrounds))
                miscHooks++;
            if (TryAddHook(typeof(AmbienceServer).GetMethod("Update", iFlags, null, Type.EmptyTypes, null), (HookAmbienceUpdate)OnAmbienceServerUpdate))
                miscHooks++;

            int totalHooks = farHooks + midCloseHooks + miscHooks;
            if (totalHooks > 0)
            {
                PatchHealthRegistry.RecordActive("Core.BackgroundParallax", "Terraria", totalHooks);
                Mod.Logger.Info(
                    $"BackgroundParallaxOpt: active (farLayerHooks={farHooks}, midCloseLayerHooks={midCloseHooks}, sunAnimAmbHooks={miscHooks}; zero MobilePerfSuite BG overlap).");
            }
        }

        private bool TryAddHook(MethodInfo target, Delegate hookDelegate)
        {
            if (target == null || target.ReturnType != typeof(void))
                return false;

            try
            {
                _hooks.Add(new Hook(target, hookDelegate));
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"BackgroundParallaxOpt hook skipped ({target.DeclaringType?.Name}.{target.Name}): {ex.Message}");
                return false;
            }
        }

        private static bool ShouldSkipFarLayer()
        {
            return !Main.gameMenu &&
                   OptimizerCache.ConfigLoaded &&
                   OptimizerCache.ShouldSkipFarBackgroundParallax;
        }

        private static bool ShouldSkipMidCloseLayer()
        {
            return !Main.gameMenu &&
                   OptimizerCache.ConfigLoaded &&
                   OptimizerCache.ShouldSkipAllSurfaceParallaxLayers;
        }

        private static void OnDrawBackMountainsLayer(OrigBackMountainsInt orig, Main self, int bgStyle)
        {
            if (ShouldSkipFarLayer())
                return;

            orig(self, bgStyle);
        }

        private static void OnDrawFarTexture(OrigSurfaceLoaderVoid orig, SurfaceBackgroundStylesLoader self)
        {
            if (ShouldSkipFarLayer())
                return;

            orig(self);
        }

        private static void OnDrawMiddleTexture(OrigSurfaceLoaderVoid orig, SurfaceBackgroundStylesLoader self)
        {
            if (ShouldSkipMidCloseLayer())
                return;

            orig(self);
        }

        private static void OnDrawCloseBackground(OrigSurfaceLoaderInt orig, SurfaceBackgroundStylesLoader self, int style)
        {
            if (ShouldSkipMidCloseLayer())
                return;

            orig(self, style);
        }

        private static void OnVanillaBiomeSurfaceLayer(
            OrigBiomeSurfaceLayer orig,
            Main self,
            double bgTopY,
            float pushBGTopHack,
            int pushBGTopHack2,
            int[] textureSlotsToDraw)
        {
            if (ShouldSkipMidCloseLayer())
            {
                // Preserve CustomSky mid-layer draw depth when skipping vanilla biome layers
                SkyManager.Instance?.DrawToDepth(Main.spriteBatch, 1f);
                return;
            }

            orig(self, bgTopY, pushBGTopHack, pushBGTopHack2, textureSlotsToDraw);
        }

        private static void OnGoodEvilDesert(OrigGoodEvilDesert orig, Main self, double bgTopY, float pushBGTopHack, int pushBGTopHack2)
        {
            if (ShouldSkipMidCloseLayer())
            {
                SkyManager.Instance?.DrawToDepth(Main.spriteBatch, 1f);
                return;
            }

            orig(self, bgTopY, pushBGTopHack, pushBGTopHack2);
        }

        private static void OnDrawSunAndMoon(
            OrigDrawSunAndMoon orig,
            Main self,
            Main.SceneArea sceneArea,
            Color moonColor,
            Color sunColor,
            float tempMushroomInfluence)
        {
            if (!Main.gameMenu &&
                OptimizerCache.ConfigLoaded &&
                OptimizerCache.ShouldSkipSunAndMoonAndBiomeSkies &&
                !Main.eclipse &&
                !Main.bloodMoon &&
                !Main.pumpkinMoon &&
                !Main.snowMoon)
            {
                return;
            }

            orig(self, sceneArea, moonColor, sunColor, tempMushroomInfluence);
        }

        private static void OnAnimateBackgrounds(OrigStaticVoid orig)
        {
            if (!Main.gameMenu && OptimizerCache.ConfigLoaded)
            {
                if (OptimizerCache.ShouldSkipAllSurfaceParallaxLayers)
                    return;

                if (OptimizerCache.ShouldSkipFarBackgroundParallax && (Main.GameUpdateCount & 1u) != 0u)
                    return;
            }

            orig();
        }

        private static void OnAmbienceServerUpdate(OrigAmbienceUpdate orig, AmbienceServer self)
        {
            if (!Main.gameMenu &&
                OptimizerCache.ConfigLoaded &&
                OptimizerCache.DisableAmbientSkyEntities &&
                !OptimizerCache.IsCalmFlagshipOrPC &&
                !OptimizerCache.PreserveVanillaVisuals)
            {
                return;
            }

            orig(self);
        }

        public override void Unload()
        {
            for (int i = 0; i < _hooks.Count; i++)
            {
                try
                {
                    _hooks[i]?.Dispose();
                }
                catch { }
            }
            _hooks.Clear();
        }
    }
}
