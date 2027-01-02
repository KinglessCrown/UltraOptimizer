using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics;
using Terraria.ID;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Hardware- &amp; profile-connected GPU afterimage reducer, off-screen worm segment culler,
    /// and CPU debuff-effect throttler:
    /// - Throttles purely visual NPCLoader.DrawEffects(NPC, ref Color) on regular non-boss enemies
    ///   (never affects debuff damage or boss visuals). Under MobilePerfSuite, defers hook attach to the
    ///   first Main Thread world tick at priority 950 so EntityHookDispatchPatch (priority 903) keeps
    ///   its full flattened NPC dispatch table with zero conflict.
    /// - Culls strictly off-screen worm boss body/tail segments (including Eater of Worlds, Destroyer,
    ///   Devourer of Gods, Thanatos, etc.) in NPCLoader.PreDraw and skips their NPCLoader.PostDraw
    ///   glowmasks while keeping 100% of on-screen segments, worm heads, and boss limbs visible.
    /// - Reduces redundant projectile afterimage draws in CalamityMod's CalamityUtils.DrawAfterimagesCentered
    ///   and DrawAfterimagesFromEdge while always keeping the main projectile sprite 100% visible.
    /// </summary>
    public class AfterimageAndDebuffOptimizerSystem : ModSystem
    {
        private delegate void OrigNpcDrawEffects(NPC npc, ref Color drawColor);
        private delegate void HookNpcDrawEffects(OrigNpcDrawEffects orig, NPC npc, ref Color drawColor);
        private delegate bool OrigNpcPreDraw(NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);
        private delegate bool HookNpcPreDraw(OrigNpcPreDraw orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);
        private delegate void OrigNpcPostDraw(NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);
        private delegate void HookNpcPostDraw(OrigNpcPostDraw orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor);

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
        private static Hook _npcWormPreDrawHook;
        private static Hook _npcWormPostDrawHook;
        private static bool _wormDirectHookAttached;
        private static bool _wormDirectFaulted;
        private static bool _npcDrawEffectsAttachAttempted;
        private static bool _npcWormFallbackAttachAttempted;

        // 0 = unknown, 1 = cullable off-screen worm body/tail segment, 2 = never cull (head/limb/normal)
        private static byte[] _wormSegmentCullCache = Array.Empty<byte>();
        private static uint[] _npcWormCulledFrame = Array.Empty<uint>();
        private static uint _npcDrawFrameId = 1u;

        private static readonly string[] WormBodyIncludeTokens = { "Body", "Tail", "Segment" };
        private static readonly string[] WormBodyExcludeTokens =
        {
            "Head", "Hand", "Claw", "Arm", "Cannon", "Laser", "Flamethrower",
            "Nuke", "Tesla", "Turret", "Tentacle", "Hook", "Chain", "Probe",
            "Eye", "Core", "Wing", "Foot", "Leg", "Shield", "Portal"
        };

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ;
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();
            _wormSegmentCullCache = NPCLoader.NPCCount > 0 ? new byte[NPCLoader.NPCCount] : Array.Empty<byte>();
            _npcWormCulledFrame = new uint[Math.Max(Main.maxNPCs + 1, 201)];
            _npcDrawFrameId = 1u;
            _wormDirectFaulted = false;
            _npcDrawEffectsAttachAttempted = false;
            _npcWormFallbackAttachAttempted = false;

            if (!_wormDirectHookAttached)
            {
                try
                {
                    On_Main.DrawNPCDirect += OnDrawNPCDirectWormCull;
                    _wormDirectHookAttached = true;
                    PatchHealthRegistry.RecordActive("Vanilla.WormDirectCull", "Terraria", 1);
                }
                catch (Exception ex)
                {
                    _wormDirectHookAttached = false;
                    PatchHealthRegistry.RecordAutoDisabled("Vanilla.WormDirectCull", "Terraria", ex.Message, Mod);
                }
            }

            int afterimageHooks = SetupCalamityAfterimageGuards();

            if (!OptimizerCache.ShouldCooperateWithMobilePerf)
            {
                if (OptimizerCache.EffectiveNpcDebuffEffects != DebuffFxThrottleMode.Vanilla)
                    TryAttachNpcDrawEffectsHook();
                if (!_wormDirectHookAttached)
                    TryAttachNpcWormFallbackHooks();
            }

            if (afterimageHooks > 0 || _wormDirectHookAttached || _npcDrawEffectsHook != null || _npcWormPreDrawHook != null)
            {
                string debuffState = _npcDrawEffectsHook != null ? "active" : "lazy(on-demand)";
                string wormState = _wormDirectHookAttached
                    ? "DrawNPCDirect(early)"
                    : (_npcWormPreDrawHook != null ? "NPCLoader(fallback)" : "deferred-fallback");
                Mod.Logger.Info(
                    $"AfterimageAndDebuffOpt: active (calamityAfterimages={afterimageHooks}, wormCull={wormState}, npcDebuffHook={debuffState}).");
            }
        }

        public override void ModifyTransformMatrix(ref SpriteViewMatrix Transform)
        {
            if (Main.dedServ || _wormDirectHookAttached)
                return;

            unchecked
            {
                _npcDrawFrameId++;
                if (_npcDrawFrameId == 0u)
                {
                    if (_npcWormCulledFrame.Length > 0)
                        Array.Clear(_npcWormCulledFrame, 0, _npcWormCulledFrame.Length);
                    _npcDrawFrameId = 1u;
                }
            }
        }

        public override void PreUpdateEntities()
        {
            if (Main.dedServ || Main.gameMenu)
                return;

            if (!_npcDrawEffectsAttachAttempted &&
                _npcDrawEffectsHook == null &&
                OptimizerCache.ConfigLoaded &&
                OptimizerCache.EffectiveNpcDebuffEffects != DebuffFxThrottleMode.Vanilla)
            {
                TryAttachNpcDrawEffectsHook();
            }

            if (!_wormDirectHookAttached &&
                !_npcWormFallbackAttachAttempted &&
                _npcWormPreDrawHook == null)
            {
                TryAttachNpcWormFallbackHooks();
            }
        }

        private void TryAttachNpcDrawEffectsHook()
        {
            _npcDrawEffectsAttachAttempted = true;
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
                if (drawEffects != null && drawEffects.ReturnType == typeof(void))
                {
                    var order = new DetourConfig("UltraOptimizer.NpcDebuffThrottle", priority: 950);
                    _npcDrawEffectsHook = new Hook(drawEffects, (HookNpcDrawEffects)OnNpcDrawEffects, order);
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"AfterimageAndDebuffOpt NPCLoader.DrawEffects hook skipped: {ex.Message}");
                _npcDrawEffectsHook = null;
            }
        }

        private void TryAttachNpcWormFallbackHooks()
        {
            _npcWormFallbackAttachAttempted = true;
            if (_npcWormPreDrawHook == null)
            {
                try
                {
                    MethodInfo preDraw = typeof(NPCLoader).GetMethod(
                        "PreDraw",
                        BindingFlags.Static | BindingFlags.Public,
                        null,
                        new[] { typeof(NPC), typeof(SpriteBatch), typeof(Vector2), typeof(Color) },
                        null);
                    if (preDraw != null && preDraw.ReturnType == typeof(bool))
                    {
                        var order = new DetourConfig("UltraOptimizer.OffscreenWormSegmentCull", priority: 950);
                        _npcWormPreDrawHook = new Hook(preDraw, (HookNpcPreDraw)OnNpcPreDrawWormCull, order);
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"AfterimageAndDebuffOpt NPCLoader.PreDraw worm-cull hook skipped: {ex.Message}");
                    _npcWormPreDrawHook = null;
                }
            }

            if (_npcWormPostDrawHook == null)
            {
                try
                {
                    MethodInfo postDraw = typeof(NPCLoader).GetMethod(
                        "PostDraw",
                        BindingFlags.Static | BindingFlags.Public,
                        null,
                        new[] { typeof(NPC), typeof(SpriteBatch), typeof(Vector2), typeof(Color) },
                        null);
                    if (postDraw != null && postDraw.ReturnType == typeof(void))
                    {
                        var order = new DetourConfig("UltraOptimizer.OffscreenWormSegmentPostSkip", priority: 950);
                        _npcWormPostDrawHook = new Hook(postDraw, (HookNpcPostDraw)OnNpcPostDrawWormSkip, order);
                    }
                }
                catch (Exception ex)
                {
                    Mod.Logger.Warn($"AfterimageAndDebuffOpt NPCLoader.PostDraw worm-skip hook skipped: {ex.Message}");
                    _npcWormPostDrawHook = null;
                }
            }
        }

        internal static bool IsOffscreenCullableWormBody(NPC npc)
        {
            if (npc == null || npc.boss || npc.IsABestiaryIconDummy)
                return false;

            int type = npc.type;
            if (type == NPCID.EaterofWorldsBody ||
                type == NPCID.EaterofWorldsTail ||
                type == NPCID.TheDestroyerBody ||
                type == NPCID.TheDestroyerTail)
            {
                return true;
            }

            if (npc.realLife < 0 || npc.realLife == npc.whoAmI)
                return false;

            byte[] cache = _wormSegmentCullCache;
            if ((uint)type < (uint)cache.Length)
            {
                byte cached = cache[type];
                if (cached == 1) return true;
                if (cached == 2) return false;
            }

            bool isWormBody = npc.aiStyle == 6;
            if (!isWormBody && npc.ModNPC != null)
            {
                string name = npc.ModNPC.Name ?? string.Empty;
                bool hasInc = false;
                for (int i = 0; i < WormBodyIncludeTokens.Length; i++)
                {
                    if (name.Contains(WormBodyIncludeTokens[i], StringComparison.OrdinalIgnoreCase))
                    {
                        hasInc = true;
                        break;
                    }
                }

                if (hasInc)
                {
                    bool hasExc = false;
                    for (int i = 0; i < WormBodyExcludeTokens.Length; i++)
                    {
                        if (name.Contains(WormBodyExcludeTokens[i], StringComparison.OrdinalIgnoreCase))
                        {
                            hasExc = true;
                            break;
                        }
                    }
                    isWormBody = !hasExc;
                }
            }

            if ((uint)type < (uint)cache.Length)
                cache[type] = isWormBody ? (byte)1 : (byte)2;

            return isWormBody;
        }

        private static bool ShouldSkipOffscreenWormDirect(NPC rCurrentNPC, Vector2 screenPos)
        {
            if (!OptimizerCache.ActiveWormSegmentCull || rCurrentNPC == null || Main.gameMenu)
                return false;

            if (!IsOffscreenCullableWormBody(rCurrentNPC))
                return false;

            // Preserve custom offscreen RT/clone passes (e.g. Odd Mushroom clones, BossChecklist previews, dismemberment RTs)
            Vector2 mainScreen = Main.screenPosition;
            if (Math.Abs(screenPos.X - mainScreen.X) > 4f || Math.Abs(screenPos.Y - mainScreen.Y) > 4f)
                return false;

            float x = rCurrentNPC.position.X;
            float y = rCurrentNPC.position.Y;
            if (x + rCurrentNPC.width < OptimizerCache.NpcMinX ||
                x > OptimizerCache.NpcMaxX ||
                y + rCurrentNPC.height < OptimizerCache.NpcMinY ||
                y > OptimizerCache.NpcMaxY)
            {
                if (rCurrentNPC.nameOver > 0f)
                    rCurrentNPC.nameOver = 0f;
                return true;
            }

            return false;
        }

        private static void OnDrawNPCDirectWormCull(
            On_Main.orig_DrawNPCDirect orig,
            Main self,
            SpriteBatch mySpriteBatch,
            NPC rCurrentNPC,
            bool behindTiles,
            Vector2 screenPos)
        {
            bool skip = false;
            if (!_wormDirectFaulted)
            {
                try
                {
                    skip = ShouldSkipOffscreenWormDirect(rCurrentNPC, screenPos);
                }
                catch (Exception ex)
                {
                    _wormDirectFaulted = true;
                    PatchHealthRegistry.RecordRuntimeTrip(
                        "Vanilla.WormDirectCull",
                        "Terraria",
                        ex.Message,
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }
            }

            if (!skip)
                orig(self, mySpriteBatch, rCurrentNPC, behindTiles, screenPos);
        }

        private static bool OnNpcPreDrawWormCull(OrigNpcPreDraw orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor)
        {
            if (OptimizerCache.ActiveWormSegmentCull &&
                !Main.gameMenu &&
                IsOffscreenCullableWormBody(npc))
            {
                // Generous safety margin outside visible screen so on-screen segments NEVER pop in
                float x = npc.position.X;
                float y = npc.position.Y;
                if (x + npc.width < OptimizerCache.NpcMinX ||
                    x > OptimizerCache.NpcMaxX ||
                    y + npc.height < OptimizerCache.NpcMinY ||
                    y > OptimizerCache.NpcMaxY)
                {
                    int who = npc.whoAmI;
                    uint[] culled = _npcWormCulledFrame;
                    if ((uint)who < (uint)culled.Length)
                        culled[who] = _npcDrawFrameId;
                    return false;
                }
            }

            return orig(npc, spriteBatch, screenPos, drawColor);
        }

        private static void OnNpcPostDrawWormSkip(OrigNpcPostDraw orig, NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor)
        {
            if (npc != null &&
                OptimizerCache.ActiveWormSegmentCull &&
                !Main.gameMenu)
            {
                int who = npc.whoAmI;
                uint[] culled = _npcWormCulledFrame;
                if ((uint)who < (uint)culled.Length && culled[who] == _npcDrawFrameId)
                    return;
            }

            orig(npc, spriteBatch, screenPos, drawColor);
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

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            if (_npcWormCulledFrame.Length > 0)
                Array.Clear(_npcWormCulledFrame, 0, _npcWormCulledFrame.Length);
            _npcDrawFrameId = 1u;
        }

        public override void Unload()
        {
            if (_wormDirectHookAttached)
            {
                On_Main.DrawNPCDirect -= OnDrawNPCDirectWormCull;
                _wormDirectHookAttached = false;
            }
            _wormDirectFaulted = false;
            _npcDrawEffectsAttachAttempted = false;
            _npcWormFallbackAttachAttempted = false;

            if (_npcDrawEffectsHook != null)
            {
                try { _npcDrawEffectsHook.Dispose(); } catch { }
                _npcDrawEffectsHook = null;
            }
            if (_npcWormPreDrawHook != null)
            {
                try { _npcWormPreDrawHook.Dispose(); } catch { }
                _npcWormPreDrawHook = null;
            }
            if (_npcWormPostDrawHook != null)
            {
                try { _npcWormPostDrawHook.Dispose(); } catch { }
                _npcWormPostDrawHook = null;
            }
            _wormSegmentCullCache = Array.Empty<byte>();
            _npcWormCulledFrame = Array.Empty<uint>();
            _npcDrawFrameId = 1u;

            for (int i = 0; i < _hooks.Count; i++)
            {
                try { _hooks[i]?.Dispose(); } catch { }
            }
            _hooks.Clear();
        }
    }
}
