using System;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.UI;
using Terraria.ID;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Lossless vanilla Terraria engine lookup &amp; idle-skip optimizer:
    /// - O(1) generation-stamped NPC.AnyNPCs(int) &amp; NPC.FindFirstNPC(int) cache:
    ///   positive slot hits always self-verify active+type (100% mid-tick and MP safe);
    ///   negative misses invalidate before/after NewNPC, on Transform, and each PreUpdateEntities,
    ///   and are bypassed on MultiplayerClient where SyncNPC can populate slots directly.
    /// - Empty EmoteBubble.UpdateAll / DrawAll fast-skip when 0 emotes exist.
    /// Auto-yields cleanly to tML Pocket Launcher's MobilePerfSuite when YieldToMobilePerfSuite is On,
    /// and activates automatically on PC, iOS, or whenever YieldToMobilePerfSuite is turned Off.
    /// </summary>
    public class EngineMathOptimizerSystem : ModSystem
    {
        // 1. Generation-stamped NPC type lookup & danger cache
        private static int[] _firstNpcSlotByType = Array.Empty<int>();
        private static uint[] _npcCacheGenByType = Array.Empty<uint>();
        private static uint _npcCacheGen = 1u;
        private static uint _anyDangerGen;
        private static uint _anyDangerEventBits;
        private static int _anyDangerValidMask;
        private static int _anyDangerValueMask;
        private static bool _npcCacheHooked;

        // 2. EmoteBubble empty fast-skip
        private static Func<int> _getEmoteCount;
        private static bool _emoteHooked;

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (OptimizerCache.ShouldYieldMobilePerfHotLoop)
            {
                OptimizerCache.RecordMobilePerfAbort("EngineMathCache");
                Mod.Logger.Info("EngineMathOpt: yielded NPC/Emote engine caches to MobilePerfSuite (HotLoopPooling=On).");
                return;
            }

            bool npcOk = SetupNpcLookupCache();
            int emoteHooks = SetupEmoteEmptySkip();

            if (npcOk || emoteHooks > 0)
            {
                Mod.Logger.Info($"EngineMathOpt: active (npcLookupCache={npcOk}, countAndDangerCache={npcOk}, emoteSkip={emoteHooks}).");
            }
        }

        private bool SetupNpcLookupCache()
        {
            try
            {
                int npcCount = Math.Max(NPCLoader.NPCCount, 700);
                _firstNpcSlotByType = new int[npcCount];
                _npcCacheGenByType = new uint[npcCount];
                _npcCacheGen = 1u;
                _anyDangerGen = 0u;
                _anyDangerEventBits = 0u;
                _anyDangerValidMask = 0;
                _anyDangerValueMask = 0;

                _npcCacheHooked = true;
                On_NPC.FindFirstNPC += OnFindFirstNpc;
                On_NPC.AnyNPCs += OnAnyNpcs;
                On_NPC.CountNPCS += OnCountNpcs;
                On_NPC.AnyDanger += OnAnyDanger;
                On_NPC.NewNPC += OnNewNpc;
                On_NPC.Transform += OnTransformNpc;
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"EngineMathOpt NPC cache skipped: {ex.Message}");
                DetachNpcHooks();
                return false;
            }
        }

        private void DetachNpcHooks()
        {
            if (!_npcCacheHooked)
                return;

            try { On_NPC.FindFirstNPC -= OnFindFirstNpc; } catch { }
            try { On_NPC.AnyNPCs -= OnAnyNpcs; } catch { }
            try { On_NPC.CountNPCS -= OnCountNpcs; } catch { }
            try { On_NPC.AnyDanger -= OnAnyDanger; } catch { }
            try { On_NPC.NewNPC -= OnNewNpc; } catch { }
            try { On_NPC.Transform -= OnTransformNpc; } catch { }
            _npcCacheHooked = false;
        }

        private static void InvalidateNpcCache()
        {
            _anyDangerValidMask = 0;
            unchecked
            {
                _npcCacheGen++;
                if (_npcCacheGen == 0u)
                {
                    Array.Clear(_npcCacheGenByType, 0, _npcCacheGenByType.Length);
                    _npcCacheGen = 1u;
                }
            }
        }

        private static int FindFirstNpcCached(int type)
        {
            int[] slots = _firstNpcSlotByType;
            uint[] gens = _npcCacheGenByType;
            NPC[] npcs = Main.npc;
            if (npcs == null)
                return -1;

            int maxNpcs = Math.Min(Main.maxNPCs, npcs.Length);
            bool trackable = (uint)type < (uint)slots.Length;

            if (trackable && gens[type] == _npcCacheGen)
            {
                int cached = slots[type];
                if (cached < 0)
                {
                    // On multiplayer clients, SyncNPC can activate NPCs mid-tick without calling NewNPC/Transform;
                    // only trust cached negative misses outside MultiplayerClient.
                    if (Main.netMode != NetmodeID.MultiplayerClient)
                        return -1;
                }
                else if ((uint)cached < (uint)maxNpcs)
                {
                    NPC c = npcs[cached];
                    if (c != null && c.active && c.type == type)
                        return cached;
                }
            }

            int found = -1;
            for (int i = 0; i < maxNpcs; i++)
            {
                NPC n = npcs[i];
                if (n != null && n.active && n.type == type)
                {
                    found = i;
                    break;
                }
            }

            if (trackable)
            {
                slots[type] = found;
                gens[type] = _npcCacheGen;
            }

            return found;
        }

        private static int OnFindFirstNpc(On_NPC.orig_FindFirstNPC orig, int Type)
        {
            if (!OptimizerCache.ConfigLoaded || Main.gameMenu)
                return orig(Type);

            // On MultiplayerClient, SyncNPC can populate a lower slot mid-tick without calling NewNPC/Transform:
            // only trust slot 0 directly; if cached > 0, check 0..cached for any earlier active match.
            int first = FindFirstNpcCached(Type);
            if (first > 0 && Main.netMode == NetmodeID.MultiplayerClient)
            {
                NPC[] npcs = Main.npc;
                if (npcs != null)
                {
                    int lim = Math.Min(first, npcs.Length);
                    for (int i = 0; i < lim; i++)
                    {
                        NPC n = npcs[i];
                        if (n != null && n.active && n.type == Type)
                        {
                            if ((uint)Type < (uint)_firstNpcSlotByType.Length)
                                _firstNpcSlotByType[Type] = i;
                            return i;
                        }
                    }
                }
            }

            return first;
        }

        private static bool OnAnyNpcs(On_NPC.orig_AnyNPCs orig, int Type)
        {
            if (!OptimizerCache.ConfigLoaded || Main.gameMenu)
                return orig(Type);

            return FindFirstNpcCached(Type) >= 0;
        }

        private static int OnCountNpcs(On_NPC.orig_CountNPCS orig, int Type)
        {
            if (!OptimizerCache.ConfigLoaded || Main.gameMenu)
                return orig(Type);

            int first = FindFirstNpcCached(Type);
            if (first < 0)
                return 0;

            NPC[] npcs = Main.npc;
            if (npcs == null)
                return 0;

            int maxNpcs = Math.Min(Main.maxNPCs, npcs.Length);
            // On MultiplayerClient, SyncNPC may have activated an earlier slot (< first) mid-tick
            int start = Main.netMode == NetmodeID.MultiplayerClient ? 0 : first + 1;
            int count = Main.netMode == NetmodeID.MultiplayerClient ? 0 : 1;
            for (int i = start; i < maxNpcs; i++)
            {
                NPC n = npcs[i];
                if (n != null && n.active && n.type == Type)
                    count++;
            }
            return count;
        }

        private static bool OnAnyDanger(
            On_NPC.orig_AnyDanger orig,
            bool quickBossNPCCheck,
            bool ignorePillarsAndMoonlordCountdown)
        {
            if (!OptimizerCache.ConfigLoaded || Main.gameMenu)
                return orig(quickBossNPCCheck, ignorePillarsAndMoonlordCountdown);

            bool moonLordActive = !ignorePillarsAndMoonlordCountdown && NPC.MoonLordCountdown > 0;
            bool quickBossActive = quickBossNPCCheck && Main.CurrentFrameFlags.AnyActiveBossNPC;
            bool dd2Ongoing = Terraria.GameContent.Events.DD2Event.Ongoing;

            uint eventBits =
                (Main.invasionSize > 0 ? 1u : 0u) |
                (Main.pumpkinMoon ? 2u : 0u) |
                (Main.snowMoon ? 4u : 0u) |
                (NPC.MoonLordCountdown > 0 ? 8u : 0u) |
                (dd2Ongoing ? 16u : 0u) |
                (Main.CurrentFrameFlags.AnyActiveBossNPC ? 32u : 0u);

            int bit = 1 << ((quickBossNPCCheck ? 1 : 0) | (ignorePillarsAndMoonlordCountdown ? 2 : 0));

            if (_anyDangerGen == _npcCacheGen && _anyDangerEventBits == eventBits && (_anyDangerValidMask & bit) != 0)
            {
                bool cached = (_anyDangerValueMask & bit) != 0;
                if (!cached)
                {
                    // Cached false is exact outside MultiplayerClient (NewNPC/Transform/eventBits invalidate on danger spawn)
                    if (Main.netMode != NetmodeID.MultiplayerClient)
                        return false;
                }
                else if (Main.invasionSize > 0 || Main.pumpkinMoon || Main.snowMoon || dd2Ongoing || moonLordActive || quickBossActive)
                {
                    // Event flags themselves guarantee danger is still active; otherwise re-verify in case the boss/pillar died mid-tick
                    return true;
                }
            }

            bool result = orig(quickBossNPCCheck, ignorePillarsAndMoonlordCountdown);

            if (_anyDangerGen != _npcCacheGen || _anyDangerEventBits != eventBits)
            {
                _anyDangerGen = _npcCacheGen;
                _anyDangerEventBits = eventBits;
                _anyDangerValidMask = 0;
                _anyDangerValueMask = 0;
            }

            _anyDangerValidMask |= bit;
            if (result)
                _anyDangerValueMask |= bit;
            else
                _anyDangerValueMask &= ~bit;

            return result;
        }

        private static int OnNewNpc(
            On_NPC.orig_NewNPC orig,
            IEntitySource source,
            int X,
            int Y,
            int Type,
            int Start,
            float ai0,
            float ai1,
            float ai2,
            float ai3,
            int Target)
        {
            // Invalidate BEFORE and AFTER orig so ModNPC/GlobalNPC.OnSpawn hooks inside orig never read stale -1.
            InvalidateNpcCache();
            try
            {
                return orig(source, X, Y, Type, Start, ai0, ai1, ai2, ai3, Target);
            }
            finally
            {
                InvalidateNpcCache();
            }
        }

        private static void OnTransformNpc(On_NPC.orig_Transform orig, NPC self, int newType)
        {
            InvalidateNpcCache();
            try
            {
                orig(self, newType);
            }
            finally
            {
                InvalidateNpcCache();
            }
        }

        private int SetupEmoteEmptySkip()
        {
            int hooked = 0;
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo byIdField = typeof(EmoteBubble).GetField("byID", sFlags);
                if (byIdField == null)
                    return 0;

                PropertyInfo countProp = byIdField.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
                if (countProp == null || countProp.PropertyType != typeof(int))
                    return 0;

                Expression dictExpr = Expression.Field(null, byIdField);
                _getEmoteCount = Expression.Lambda<Func<int>>(
                    Expression.Condition(
                        Expression.Equal(dictExpr, Expression.Constant(null, byIdField.FieldType)),
                        Expression.Constant(0),
                        Expression.Property(dictExpr, countProp)))
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MethodInfo updAll = typeof(EmoteBubble).GetMethod("UpdateAll", sFlags, null, Type.EmptyTypes, null);
                if (updAll != null && updAll.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(updAll, (Action<Action>)OnEmoteUpdateAll);
                    hooked++;
                }

                MethodInfo drawAll = typeof(EmoteBubble).GetMethod("DrawAll", sFlags, null, new[] { typeof(SpriteBatch) }, null);
                if (drawAll != null && drawAll.ReturnType == typeof(void))
                {
                    MonoModHooks.Add(drawAll, (Action<Action<SpriteBatch>, SpriteBatch>)OnEmoteDrawAll);
                    hooked++;
                }

                _emoteHooked = hooked > 0;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"EngineMathOpt EmoteBubble skip failed: {ex.Message}");
                _getEmoteCount = null;
            }

            return hooked;
        }

        private static void OnEmoteUpdateAll(Action orig)
        {
            if (OptimizerCache.ConfigLoaded && _getEmoteCount != null && _getEmoteCount() == 0)
                return;

            orig();
        }

        private static void OnEmoteDrawAll(Action<SpriteBatch> orig, SpriteBatch sb)
        {
            if (OptimizerCache.ConfigLoaded && _getEmoteCount != null && _getEmoteCount() == 0)
                return;

            orig(sb);
        }

        public override void PreUpdateEntities()
        {
            if (Main.dedServ)
                return;

            if (_npcCacheHooked)
                InvalidateNpcCache();
        }

        public override void OnWorldLoad()
        {
            if (Main.dedServ)
                return;

            InvalidateNpcCache();
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            InvalidateNpcCache();
        }

        public override void Unload()
        {
            DetachNpcHooks();
            _firstNpcSlotByType = Array.Empty<int>();
            _npcCacheGenByType = Array.Empty<uint>();
            _npcCacheGen = 1u;
            _anyDangerGen = 0u;
            _anyDangerEventBits = 0u;
            _anyDangerValidMask = 0;
            _anyDangerValueMask = 0;
            _getEmoteCount = null;
            _emoteHooked = false;
        }
    }
}
