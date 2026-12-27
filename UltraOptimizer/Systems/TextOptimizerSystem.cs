using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;
using Terraria.UI.Chat;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Text &amp; combat-text utilities:
    /// - Fast plain-text bypass for ChatManager.ParseMessage (yields at load time when
    ///   PerformanceFixes or MobilePerfSuite MobilePerfUiText is present so zero duplicate hooks are registered).
    /// - Optional zero-polling Hide Combat Text toggle via CombatText.NewText (off by default, live toggle,
    ///   never conflicts with MobilePerfSuite).
    /// </summary>
    public class TextOptimizerSystem : ModSystem
    {
        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            AttachCombatTextHook();

            if (OptimizerCache.ShouldYieldTextHooks)
            {
                if (OptimizerCache.ShouldYieldMobilePerfText)
                    OptimizerCache.RecordMobilePerfAbort("ChatPlainTextParse");

                string partner = OptimizerCache.ShouldYieldMobilePerfText && OptimizerCache.ShouldYieldToPF
                    ? "PerformanceFixes + MobilePerfSuite (RenderHotPath)"
                    : (OptimizerCache.ShouldYieldMobilePerfText ? "MobilePerfSuite (RenderHotPath)" : "PerformanceFixes");
                Mod.Logger.Info($"TextOptimizer: yielded to {partner} at load time (0 ChatManager hooks registered).");
                return;
            }

            try
            {
                MethodInfo parseMsg = typeof(ChatManager).GetMethod(
                    "ParseMessage",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(string), typeof(Color) },
                    null);

                if (parseMsg == null)
                    return;

                MonoModHooks.Add(
                    parseMsg,
                    (Func<Func<string, Color, List<TextSnippet>>, string, Color, List<TextSnippet>>)OnParseMessage);

                Mod.Logger.Info("TextOptimizer: plain-text ChatManager.ParseMessage fast path active.");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"TextOptimizer hook skipped: {ex.Message}");
            }
        }

        private void AttachCombatTextHook()
        {
            try
            {
                // All CombatText.NewText overloads funnel through (Rectangle, Color, string, bool, bool).
                MethodInfo newText = typeof(CombatText).GetMethod(
                    "NewText",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(Rectangle), typeof(Color), typeof(string), typeof(bool), typeof(bool) },
                    null);

                if (newText == null || newText.ReturnType != typeof(int))
                    return;

                MonoModHooks.Add(
                    newText,
                    (Func<Func<Rectangle, Color, string, bool, bool, int>, Rectangle, Color, string, bool, bool, int>)OnCombatTextNewText);
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"TextOptimizer CombatText hook skipped: {ex.Message}");
            }
        }

        private static int OnCombatTextNewText(
            Func<Rectangle, Color, string, bool, bool, int> orig,
            Rectangle location,
            Color color,
            string text,
            bool dramatic,
            bool dot)
        {
            if (OptimizerCache.ConfigLoaded && OptimizerCache.HideCombatText)
            {
                // Return a valid inactive scratch slot (index Length - 1) instead of 100 so mods that
                // do unchecked Main.combatText[CombatText.NewText(...)].lifeTime = ... never throw IndexOutOfRangeException.
                CombatText[] texts = Main.combatText;
                if (texts != null && texts.Length > 0)
                {
                    int safeIdx = texts.Length - 1;
                    CombatText slot = texts[safeIdx];
                    if (slot == null)
                    {
                        slot = new CombatText();
                        texts[safeIdx] = slot;
                    }
                    slot.active = false;
                    slot.lifeTime = 0;
                    return safeIdx;
                }
                return 0;
            }

            return orig(location, color, text, dramatic, dot);
        }

        private static List<TextSnippet> OnParseMessage(
            Func<string, Color, List<TextSnippet>> orig,
            string text,
            Color baseColor)
        {
            if (!OptimizerCache.ConfigLoaded || !OptimizerCache.FastPlainTextParse)
                return orig(text, baseColor);

            if (string.IsNullOrEmpty(text))
                return new List<TextSnippet>(0);

            if (text.IndexOf('[') < 0 && text.IndexOf('\r') < 0)
            {
                var list = new List<TextSnippet>(1);
                list.Add(new TextSnippet(text, baseColor));
                return list;
            }

            return orig(text, baseColor);
        }
    }
}
