using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// - Optional rapid non-crit damage number aggregation via a fixed 32-slot ring buffer (off by default).
    /// </summary>
    public class TextOptimizerSystem : ModSystem
    {
        private struct DamageAggSlot
        {
            public long Key;
            public int CombatTextIndex;
            public long Total;
            public uint ExpiryTick;
            public string LastText;
        }

        private static readonly DamageAggSlot[] _aggSlots = new DamageAggSlot[32];
        private static int _aggWriteCursor;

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

        public override void OnWorldUnload()
        {
            Array.Clear(_aggSlots, 0, _aggSlots.Length);
            _aggWriteCursor = 0;
        }

        public override void Unload()
        {
            Array.Clear(_aggSlots, 0, _aggSlots.Length);
            _aggWriteCursor = 0;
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
            if (OptimizerCache.HideCombatText && OptimizerCache.ConfigLoaded)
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

            if (OptimizerCache.AggregateDamageNumbers &&
                OptimizerCache.ConfigLoaded)
            {
                // Normalize negative hitbox extents before passing to vanilla CombatText.NewText, which calls
                // Main.rand.Next(-(int)(dim * 0.5), (int)(dim * 0.5) + 1) and throws ArgumentOutOfRangeException
                // on the main thread (leaking a half-initialized active slot) when Width <= -3 or Height <= -3.
                if (location.Width < 0)
                {
                    int w = location.Width == int.MinValue ? int.MaxValue : -location.Width;
                    location.X = unchecked(location.X - w);
                    location.Width = w;
                }
                if (location.Height < 0)
                {
                    int h = location.Height == int.MinValue ? int.MaxValue : -location.Height;
                    location.Y = unchecked(location.Y - h);
                    location.Height = h;
                }

                if (!dramatic &&
                    !Main.gameMenu &&
                    !string.IsNullOrEmpty(text) &&
                    int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int amount) &&
                    amount != 0)
                {
                    long bx = (location.X + (location.Width >> 1)) >> 6;
                    long by = (location.Y + (location.Height >> 1)) >> 6;
                    long key = (bx * 1000003L) ^ (by * 9176L) ^ ((long)color.PackedValue << 1) ^ (dot ? 1L : 0L);
                    uint now = Main.GameUpdateCount;
                    CombatText[] texts = Main.combatText;

                    if (texts != null)
                    {
                        for (int i = 0; i < _aggSlots.Length; i++)
                        {
                            ref DamageAggSlot slot = ref _aggSlots[i];
                            if (slot.Key != key || slot.LastText == null || unchecked(slot.ExpiryTick - now) > 12u)
                                continue;

                            int idx = slot.CombatTextIndex;
                            if ((uint)idx < (uint)texts.Length)
                            {
                                CombatText ct = texts[idx];
                                if (ct != null && ct.active && ReferenceEquals(ct.text, slot.LastText))
                                {
                                    slot.Total += amount;
                                    slot.ExpiryTick = now + 12u;
                                    string merged = slot.Total.ToString(CultureInfo.InvariantCulture);
                                    slot.LastText = merged;
                                    ct.text = merged;
                                    if (ct.lifeTime < 40)
                                        ct.lifeTime = 40;
                                    return idx;
                                }
                            }

                            slot.LastText = null;
                            break;
                        }
                    }

                    int spawnedIdx = orig(location, color, text, dramatic, dot);
                    if (texts != null && (uint)spawnedIdx < (uint)texts.Length)
                    {
                        CombatText spawned = texts[spawnedIdx];
                        if (spawned != null && spawned.active)
                        {
                            ref DamageAggSlot dst = ref _aggSlots[_aggWriteCursor & 31];
                            _aggWriteCursor++;
                            dst.Key = key;
                            dst.CombatTextIndex = spawnedIdx;
                            dst.Total = amount;
                            dst.ExpiryTick = now + 12u;
                            dst.LastText = spawned.text;
                        }
                    }

                    return spawnedIdx;
                }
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
