using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Hardware- &amp; profile-connected GPU afterimage reducer and CPU debuff-effect throttler:
    /// - Throttles purely visual NPCLoader.DrawEffects(NPC, ref Color) on regular non-boss enemies
    ///   (never affects debuff damage or boss visuals). Under MobilePerfSuite, defers hook attach to the
    ///   first Main Thread world tick at priority 950 so EntityHookDispatchPatch (priority 903) keeps
    ///   its full flattened NPC dispatch table with zero conflict.
    /// - Reduces redundant projectile afterimage draws in CalamityMod's CalamityUtils.DrawAfterimagesCentered
    ///   and DrawAfterimagesFromEdge while always keeping the main projectile sprite 100% visible.
    /// </summary>
    public class AfterimageAndDebuffOptimizerSystem : ModSystem
    {
        private delegate void OrigNpcDrawEffects(NPC npc, ref Color drawColor);
        private delegate void HookNpcDrawEffects(OrigNpcDrawEffects orig, NPC npc, ref Color drawColor);

        private delegate void OrigDrawAfterimagesCentered(
            Projectile proj,
            int mode,
            Color lightColor,
            int typeOneIncrement,
            Texture2D texture,
            bool drawCentered,
            bool shrink,
            int armorShaderToUse);

        private delegate void HookDrawAfterimagesCentered(
            OrigDrawAfterimagesCentered orig,
            Projectile proj,
            int mode,
            Color lightColor,
            int typeOneIncrement,
            Texture2D texture,
            bool drawCentered,
            bool shrink,
            int armorShaderToUse);

        private delegate void OrigDrawAfterimagesFromEdge(
            Projectile proj,
            int mode,
            Color lightColor,
            Texture2D texture);

        private delegate void HookDrawAfterimagesFromEdge(
            OrigDrawAfterimagesFromEdge orig,
            Projectile proj,
            int mode,
            Color lightColor,
            Texture2D texture);

        private static readonly List<Hook> _hooks = new();
        private static Hook _npcDrawEffectsHook;
        private static bool _pendingNpcDrawEffectsAttach;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ;
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            int afterimageHooks = SetupCalamityAfterimageGuards();

            if (OptimizerCache.ShouldCooperateWithMobilePerf)
            {
                // Defer to first Main Thread world tick at priority 950 so MobilePerfSuite's
                // EntityHookDispatchPatch (priority 903) keeps its full flattened NPCLoader.DrawEffects table.
                _pendingNpcDrawEffectsAttach = true;
            }
            else
            {
                _pendingNpcDrawEffectsAttach = false;
                AttachNpcDrawEffectsHook();
            }

            if (afterimageHooks > 0 || _npcDrawEffectsHook != null || _pendingNpcDrawEffectsAttach)
            {
                string debuffState = _pendingNpcDrawEffectsAttach ? "deferred(priority950)" : (_npcDrawEffectsHook != null).ToString();
                Mod.Logger.Info(
                    $"AfterimageAndDebuffOpt: active (calamityAfterimages={afterimageHooks}, npcDebuffThrottle={debuffState}).");
            }
        }

        public override void PreUpdateEntities()
        {
            if (Main.dedServ || Main.gameMenu)
                return;

            if (_pendingNpcDrawEffectsAttach)
            {
                _pendingNpcDrawEffectsAttach = false;
                AttachNpcDrawEffectsHook();
            }
        }

        private void AttachNpcDrawEffectsHook()
        {
            if (_npcDrawEffectsHook != null)
                return;

            try
            {
                MethodInfo drawEffects = typeof(NPCLoader).GetMethod(
                    "DrawEffects",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(NPC), typeof(Color).MakeByRefType() },
                    null);
                if (drawEffects == null || drawEffects.ReturnType != typeof(void))
                    return;

                var order = new DetourConfig("UltraOptimizer.NpcDebuffThrottle", priority: 950);
                _npcDrawEffectsHook = new Hook(drawEffects, (HookNpcDrawEffects)OnNpcDrawEffects, order);
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"AfterimageAndDebuffOpt NPCLoader.DrawEffects hook skipped: {ex.Message}");
                _npcDrawEffectsHook = null;
            }
        }

        private static void OnNpcDrawEffects(OrigNpcDrawEffects orig, NPC npc, ref Color drawColor)
        {
            if (npc != null &&
                !Main.gameMenu &&
                OptimizerCache.ConfigLoaded &&
                !npc.boss &&
                npc.realLife < 0)
            {
                DebuffFxThrottleMode mode = OptimizerCache.EffectiveNpcDebuffEffects;
                if (mode == DebuffFxThrottleMode.Minimal)
                {
                    if (((Main.GameUpdateCount + (uint)npc.whoAmI) & 3u) != 0u)
                        return;
                }
                else if (mode == DebuffFxThrottleMode.Reduced)
                {
                    if (((Main.GameUpdateCount + (uint)npc.whoAmI) & 1u) != 0u)
                        return;
                }
            }

            orig(npc, ref drawColor);
        }

        private int SetupCalamityAfterimageGuards()
        {
            if (!ModLoader.TryGetMod("CalamityMod", out Mod calMod) || calMod.Code == null)
                return 0;

            int hooked = 0;
            try
            {
                Type utilsType = calMod.Code.GetType("CalamityMod.CalamityUtils");
                if (utilsType == null)
                    return 0;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                MethodInfo centered = utilsType.GetMethod(
                    "DrawAfterimagesCentered",
                    sFlags,
                    null,
                    new[]
                    {
                        typeof(Projectile),
                        typeof(int),
                        typeof(Color),
                        typeof(int),
                        typeof(Texture2D),
                        typeof(bool),
                        typeof(bool),
                        typeof(int)
                    },
                    null);
                if (centered != null && centered.ReturnType == typeof(void))
                {
                    _hooks.Add(new Hook(centered, (HookDrawAfterimagesCentered)OnDrawAfterimagesCentered));
                    hooked++;
                }

                MethodInfo fromEdge = utilsType.GetMethod(
                    "DrawAfterimagesFromEdge",
                    sFlags,
                    null,
                    new[]
                    {
                        typeof(Projectile),
                        typeof(int),
                        typeof(Color),
                        typeof(Texture2D)
                    },
                    null);
                if (fromEdge != null && fromEdge.ReturnType == typeof(void))
                {
                    _hooks.Add(new Hook(fromEdge, (HookDrawAfterimagesFromEdge)OnDrawAfterimagesFromEdge));
                    hooked++;
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"AfterimageAndDebuffOpt Calamity afterimage hooks skipped: {ex.Message}");
            }

            return hooked;
        }

        private static void OnDrawAfterimagesCentered(
            OrigDrawAfterimagesCentered orig,
            Projectile proj,
            int mode,
            Color lightColor,
            int typeOneIncrement,
            Texture2D texture,
            bool drawCentered,
            bool shrink,
            int armorShaderToUse)
        {
            if (proj != null && !Main.gameMenu && OptimizerCache.ConfigLoaded)
            {
                TrailAfterimageMode setting = OptimizerCache.EffectiveProjectileAfterimages;
                if (setting == TrailAfterimageMode.Off)
                {
                    // Triggers Calamity's built-in fallback that draws ONLY the main projectile sprite at full visibility.
                    orig(proj, -1, lightColor, typeOneIncrement, texture, drawCentered, shrink, armorShaderToUse);
                    return;
                }

                if (setting == TrailAfterimageMode.Minimal)
                {
                    int inc = Math.Max(3, typeOneIncrement * 3);
                    if (mode == 0 || mode == 1 || mode == 2)
                    {
                        orig(proj, 1, lightColor, inc, texture, drawCentered, shrink, armorShaderToUse);
                        return;
                    }
                }
                else if (setting == TrailAfterimageMode.Half)
                {
                    int inc = Math.Max(2, typeOneIncrement * 2);
                    if (mode == 0 || mode == 1 || mode == 2)
                    {
                        orig(proj, 1, lightColor, inc, texture, drawCentered, shrink, armorShaderToUse);
                        return;
                    }
                }
            }

            orig(proj, mode, lightColor, typeOneIncrement, texture, drawCentered, shrink, armorShaderToUse);
        }

        private static void OnDrawAfterimagesFromEdge(
            OrigDrawAfterimagesFromEdge orig,
            Projectile proj,
            int mode,
            Color lightColor,
            Texture2D texture)
        {
            if (proj != null && !Main.gameMenu && OptimizerCache.ConfigLoaded)
            {
                TrailAfterimageMode setting = OptimizerCache.EffectiveProjectileAfterimages;
                if (setting == TrailAfterimageMode.Off ||
                    (setting == TrailAfterimageMode.Minimal && (OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressHeavy)))
                {
                    // Triggers Calamity's built-in fallback that draws ONLY the main projectile sprite.
                    orig(proj, -1, lightColor, texture);
                    return;
                }
            }

            orig(proj, mode, lightColor, texture);
        }

        public override void Unload()
        {
            _pendingNpcDrawEffectsAttach = false;
            if (_npcDrawEffectsHook != null)
            {
                try { _npcDrawEffectsHook.Dispose(); } catch { }
                _npcDrawEffectsHook = null;
            }

            for (int i = 0; i < _hooks.Count; i++)
            {
                try { _hooks[i]?.Dispose(); } catch { }
            }
            _hooks.Clear();
        }
    }
}
