using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace UltraOptimizer.Globals
{
    /// <summary>
    /// Visual-only culling for off-screen Non-Boss NPCs, Dropped World Items,
    /// friendly off-screen projectiles, safe far-offscreen hostile projectiles (+320px buffer),
    /// and user-configured Projectile Visibility Filtering (All / Hostile &amp; Own / Hostile Only / None).
    /// Zero hooks on Main.DrawProj so MobilePerfSuite's VisualDrawCull stays 100% intact.
    /// </summary>
    public class OptimizerGlobalNPC : GlobalNPC
    {
        public override bool InstancePerEntity => false;

        public override bool IsLoadingEnabled(Mod mod)
        {
            if (Main.dedServ)
                return false;

            OptimizerCache.DetectPlatformAndHardware();
            if (OptimizerCache.ShouldYieldMobilePerfVisuals)
            {
                OptimizerCache.GlobalNpcItemSkippedAtLoad = true;
                return false;
            }
            return true;
        }

        public override bool PreDraw(NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor)
        {
            if (!OptimizerCache.ActiveNpcCull)
                return true;

            if (npc.boss || npc.realLife != -1 || npc.aiStyle == 13)
                return true;

            bool[] countedAsBoss = NPCID.Sets.ShouldBeCountedAsBoss;
            if ((uint)npc.type < (uint)countedAsBoss.Length && countedAsBoss[npc.type])
                return true;

            float x = npc.position.X;
            float y = npc.position.Y;

            if (x + npc.width < OptimizerCache.NpcMinX ||
                x > OptimizerCache.NpcMaxX ||
                y + npc.height < OptimizerCache.NpcMinY ||
                y > OptimizerCache.NpcMaxY)
            {
                return false;
            }

            return true;
        }
    }

    public class OptimizerGlobalItem : GlobalItem
    {
        public override bool InstancePerEntity => false;

        public override bool IsLoadingEnabled(Mod mod)
        {
            if (Main.dedServ)
                return false;

            OptimizerCache.DetectPlatformAndHardware();
            if (OptimizerCache.ShouldYieldMobilePerfVisuals || OptimizerCache.ShouldYieldMobilePerfItemDraw)
            {
                OptimizerCache.GlobalNpcItemSkippedAtLoad = true;
                return false;
            }
            return true;
        }

        public override bool PreDrawInWorld(
            Item item,
            SpriteBatch spriteBatch,
            Color lightColor,
            Color alphaColor,
            ref float rotation,
            ref float scale,
            int whoAmI)
        {
            if (!OptimizerCache.ActiveItemCull)
                return true;

            float x = item.position.X;
            float y = item.position.Y;

            if (x + item.width < OptimizerCache.ItemMinX ||
                x > OptimizerCache.ItemMaxX ||
                y + item.height < OptimizerCache.ItemMinY ||
                y > OptimizerCache.ItemMaxY)
            {
                return false;
            }

            return true;
        }
    }

    public class OptimizerGlobalProjectile : GlobalProjectile
    {
        private static int _reviveAuraType = -1;
        private const float HostileDensityNearProtectSq = 320f * 320f;

        // 0 = unknown, 1 = safe to far-cull when hostile & small, 2 = never cull (beam/telegraph/special)
        private static byte[] _hostileCullEligibility = Array.Empty<byte>();

        // Zero-allocation per-frame stable-rank density cap, total friendly budget, and PostDraw skip tracking.
        // Uses a permanent golden-ratio rank per whoAmI slot (0..1023) so kept projectiles stay 100% solid
        // and never strobe/flicker into half-transparency when other projectiles spawn or despawn.
        private static readonly ushort[] StableSlotRank = BuildStableSlotRankTable(2048);
        private static uint[] _projCountTickByType = Array.Empty<uint>();
        private static int[] _projFriendlyTotalByType = Array.Empty<int>();
        private static int[] _projHostileTotalByType = Array.Empty<int>();
        private static uint[] _projDrawFrameByType = Array.Empty<uint>();
        private static int[] _projDrawnFriendlyByType = Array.Empty<int>();
        private static int[] _projDrawnHostileByType = Array.Empty<int>();
        private static uint[] _projSkippedFrame = Array.Empty<uint>();
        private static int _totalFriendlyDrawnThisFrame;
        private static uint _projDrawFrameId = 1u;
        private static uint _projCountGen = 1u;
        private static uint _lastCountScanTick = uint.MaxValue;
        private static int _lastCountScanMask = -1;
        private static int _lastExtrasWhoAmI = -1;
        private static uint _lastExtrasFrameId;
        private static int _lastExtrasTargetVis = 100;
        private static bool _lastExtrasFriendlyExempt;

        private static ushort[] BuildStableSlotRankTable(int size)
        {
            ushort[] table = new ushort[size];
            for (int i = 0; i < size; i++)
            {
                // Golden-ratio Weyl sequence in [0..1023]: any consecutive slice of slots
                // (e.g. a 48-beam radial burst) maps uniformly across [0..1023] and never shifts!
                table[i] = (ushort)(((uint)i * 633u) & 1023u);
            }
            return table;
        }

        private static readonly string[] ProtectedHostileNameTokens =
        {
            "Laserbeam", "Deathbeam", "Deathray", "ComboLaser", "Superlaser",
            "Beam", "Ray", "Telegraph", "Slice", "Split", "Slash",
            "Vortex", "Portal", "Rift", "BlackHole", "Galaxy", "Sun",
            "ControlledStar", "StarLaser", "Flower", "Rose", "Petal",
            "Censor", "Clock", "Aura", "Arena", "Wall", "Barrier", "Warning",
            "Indicator", "Cutscene", "Afterimage", "Circle", "Pillar", "Chain"
        };

        public override bool InstancePerEntity => false;

        public override void SetStaticDefaults()
        {
            _reviveAuraType = -1;
            if (ModLoader.TryGetMod("ReviveMod", out Mod reviveMod) &&
                reviveMod.TryFind<ModProjectile>("ReviveAura", out ModProjectile aura))
            {
                _reviveAuraType = aura.Type;
            }

            int count = ProjectileLoader.ProjectileCount;
            _hostileCullEligibility = count > 0 ? new byte[count] : Array.Empty<byte>();
            _projCountTickByType = count > 0 ? new uint[count] : Array.Empty<uint>();
            _projFriendlyTotalByType = count > 0 ? new int[count] : Array.Empty<int>();
            _projHostileTotalByType = count > 0 ? new int[count] : Array.Empty<int>();
            _projDrawFrameByType = count > 0 ? new uint[count] : Array.Empty<uint>();
            _projDrawnFriendlyByType = count > 0 ? new int[count] : Array.Empty<int>();
            _projDrawnHostileByType = count > 0 ? new int[count] : Array.Empty<int>();
            _projSkippedFrame = new uint[Math.Max(Main.maxProjectiles + 1, 1001)];
            _totalFriendlyDrawnThisFrame = 0;
            _projDrawFrameId = 1u;
            _projCountGen = 1u;
            _lastCountScanTick = uint.MaxValue;
            _lastCountScanMask = -1;
            _lastExtrasWhoAmI = -1;
            _lastExtrasFrameId = 0u;
            _lastExtrasTargetVis = 100;
            _lastExtrasFriendlyExempt = false;
        }

        public override void Unload()
        {
            _reviveAuraType = -1;
            _hostileCullEligibility = Array.Empty<byte>();
            _projCountTickByType = Array.Empty<uint>();
            _projFriendlyTotalByType = Array.Empty<int>();
            _projHostileTotalByType = Array.Empty<int>();
            _projDrawFrameByType = Array.Empty<uint>();
            _projDrawnFriendlyByType = Array.Empty<int>();
            _projDrawnHostileByType = Array.Empty<int>();
            _projSkippedFrame = Array.Empty<uint>();
            _totalFriendlyDrawnThisFrame = 0;
            _projDrawFrameId = 1u;
            _projCountGen = 1u;
            _lastCountScanTick = uint.MaxValue;
            _lastCountScanMask = -1;
            _lastExtrasWhoAmI = -1;
            _lastExtrasFrameId = 0u;
            _lastExtrasTargetVis = 100;
            _lastExtrasFriendlyExempt = false;
            _fadedOwnProjIndex = -1;
            _fadedOwnProjOrigAlpha = 0;
            OptimizerCache.ActiveOwnWeaponDrawAlpha = 1f;
        }

        private static bool IsFriendlyOffscreenCulled(Projectile projectile)
        {
            if (projectile.hide || projectile.width > 192 || projectile.height > 192)
                return false;

            float px = projectile.position.X;
            float py = projectile.position.Y;
            if (px + projectile.width >= OptimizerCache.ProjMinX &&
                px <= OptimizerCache.ProjMaxX &&
                py + projectile.height >= OptimizerCache.ProjMinY &&
                py <= OptimizerCache.ProjMaxY)
            {
                return false;
            }

            int ai = projectile.aiStyle;
            if (ai == 7 || ai == 13 || ai == 15 || ai == 75 || ai == 99 || ai == 165)
                return false;

            int type = projectile.type;
            int[] fluff = ProjectileID.Sets.DrawScreenCheckFluff;
            if ((uint)type < (uint)fluff.Length && fluff[type] > 480)
                return false;

            int[] trailMode = ProjectileID.Sets.TrailingMode;
            int[] trailLen = ProjectileID.Sets.TrailCacheLength;
            if ((uint)type < (uint)trailMode.Length &&
                trailMode[type] >= 0 &&
                (uint)type < (uint)trailLen.Length &&
                trailLen[type] > 0)
            {
                return false;
            }

            int owner = projectile.owner;
            if ((uint)owner < (uint)Main.maxPlayers &&
                Main.player[owner] != null &&
                Main.player[owner].heldProj == projectile.whoAmI)
            {
                return false;
            }

            return true;
        }

        private static bool IsHostileFarOffscreen(Projectile projectile)
        {
            if (projectile.hide || projectile.width > 160 || projectile.height > 160)
                return false;

            float px = projectile.position.X;
            float py = projectile.position.Y;
            return px + projectile.width < OptimizerCache.HostileProjMinX ||
                   px > OptimizerCache.HostileProjMaxX ||
                   py + projectile.height < OptimizerCache.HostileProjMinY ||
                   py > OptimizerCache.HostileProjMaxY;
        }

        public static void BeginProjectileDrawFrame()
        {
            RestoreOwnWeaponDrawState(null);
            _lastExtrasWhoAmI = -1;
            _lastExtrasFrameId = 0u;
            _lastExtrasTargetVis = 100;
            _lastExtrasFriendlyExempt = false;

            if (_projDrawFrameByType.Length == 0)
                return;

            unchecked
            {
                _projDrawFrameId++;
                if (_projDrawFrameId == 0u)
                {
                    Array.Clear(_projDrawFrameByType, 0, _projDrawFrameByType.Length);
                    if (_projSkippedFrame.Length > 0)
                        Array.Clear(_projSkippedFrame, 0, _projSkippedFrame.Length);
                    _projDrawFrameId = 1u;
                }
            }

            _totalFriendlyDrawnThisFrame = 0;

            bool needFriendly = OptimizerCache.ActiveFriendlyProjDensityCap > 0;
            bool needHostile = OptimizerCache.ActiveHostileProjDensityCap > 0;
            if (!needFriendly && !needHostile)
                return;

            bool cullFriendly = OptimizerCache.ActiveFriendlyProjCull;
            bool cullHostile = OptimizerCache.ActiveHostileProjCull;
            bool hideOther = OptimizerCache.HideOtherPlayerProjectiles;
            int scanMask = (needFriendly ? 1 : 0) | (needHostile ? 2 : 0) | (cullFriendly ? 4 : 0) | (cullHostile ? 8 : 0) | (hideOther ? 16 : 0);
            uint curTick = Main.GameUpdateCount;
            if (curTick == _lastCountScanTick && scanMask == _lastCountScanMask)
                return;

            _lastCountScanTick = curTick;
            _lastCountScanMask = scanMask;

            unchecked
            {
                _projCountGen++;
                if (_projCountGen == 0u)
                {
                    Array.Clear(_projCountTickByType, 0, _projCountTickByType.Length);
                    _projCountGen = 1u;
                }
            }

            Projectile[] projs = Main.projectile;
            if (projs == null)
                return;

            uint cgen = _projCountGen;
            uint[] countGens = _projCountTickByType;
            int[] fTotals = _projFriendlyTotalByType;
            int[] hTotals = _projHostileTotalByType;
            int typeLen = countGens.Length;
            int activeCount = global::UltraOptimizer.Systems.EntityCensusSystem.GetActiveProjectileSlots(out int[] activeSlots);

            for (int k = 0; k < activeCount; k++)
            {
                int slot = activeSlots[k];
                if ((uint)slot >= (uint)projs.Length)
                    continue;

                Projectile p = projs[slot];
                if (p == null || !p.active)
                    continue;

                int t = p.type;
                if ((uint)t >= (uint)typeLen)
                    continue;

                if (!p.hostile)
                {
                    if (!needFriendly || IsFriendlyDensityCapExempt(p))
                        continue;
                    if (hideOther && IsHiddenOtherPlayerProjectile(p))
                        continue;
                    if (cullFriendly && IsFriendlyOffscreenCulled(p))
                        continue;

                    if (countGens[t] != cgen)
                    {
                        countGens[t] = cgen;
                        fTotals[t] = 1;
                        hTotals[t] = 0;
                    }
                    else
                    {
                        fTotals[t]++;
                    }
                }
                else if (needHostile)
                {
                    if (!IsHostileTypeFarCullable(p))
                        continue;
                    if (cullHostile && IsHostileFarOffscreen(p))
                        continue;

                    if (countGens[t] != cgen)
                    {
                        countGens[t] = cgen;
                        fTotals[t] = 0;
                        hTotals[t] = 1;
                    }
                    else
                    {
                        hTotals[t]++;
                    }
                }
            }
        }

        public static void ResetDrawFrameCounters()
        {
            if (_projCountTickByType.Length > 0)
                Array.Clear(_projCountTickByType, 0, _projCountTickByType.Length);
            if (_projDrawFrameByType.Length > 0)
                Array.Clear(_projDrawFrameByType, 0, _projDrawFrameByType.Length);
            if (_projSkippedFrame.Length > 0)
                Array.Clear(_projSkippedFrame, 0, _projSkippedFrame.Length);
            _totalFriendlyDrawnThisFrame = 0;
            _projDrawFrameId = 1u;
            _projCountGen = 1u;
            _lastCountScanTick = uint.MaxValue;
            _lastCountScanMask = -1;
            _lastExtrasWhoAmI = -1;
            _lastExtrasFrameId = 0u;
            _lastExtrasTargetVis = 100;
            _lastExtrasFriendlyExempt = false;
            RestoreOwnWeaponDrawState(null);
        }

        public static bool WasDrawSkippedThisFrame(int whoAmI)
        {
            uint[] skipped = _projSkippedFrame;
            return (uint)whoAmI < (uint)skipped.Length && skipped[whoAmI] == _projDrawFrameId;
        }

        private static bool MarkDrawSkipped(Projectile projectile)
        {
            if (OptimizerCache.ActiveOwnWeaponDrawAlpha < 0.999f)
                RestoreOwnWeaponDrawState(projectile);
            int who = projectile.whoAmI;
            uint[] skipped = _projSkippedFrame;
            if ((uint)who < (uint)skipped.Length)
                skipped[who] = _projDrawFrameId;
            return false;
        }

        private static bool ShouldKeepStableSlot(int whoAmI, int cap, int total)
        {
            if (total <= cap)
                return true;

            int rank = (uint)whoAmI < (uint)StableSlotRank.Length
                ? StableSlotRank[whoAmI]
                : (int)(((uint)whoAmI * 633u) & 1023u);
            int threshold = (cap * 1024 + total - 1) / total;
            return rank < threshold;
        }

        private static bool IsTrailTrimExempt(Projectile projectile)
        {
            if (projectile.bobber || projectile.minion || projectile.sentry)
                return true;

            int ai = projectile.aiStyle;
            return ai == 7 || ai == 13 || ai == 15 || ai == 99 || ai == 165;
        }

        private static bool IsFriendlyDensityCapExempt(Projectile projectile)
        {
            // Note: Do NOT exempt projectile.hide - many beam/laser weapons (e.g. Fargo BaseDeathray /
            // SparklingLoveDeathray2) set hide=true strictly to render via DrawBehind.
            if (projectile.bobber || projectile.minion || projectile.sentry)
                return true;

            int ai = projectile.aiStyle;
            if (ai == 7 || ai == 13 || ai == 15 || ai == 19 || ai == 20 || ai == 61 || ai == 75 || ai == 99 || ai == 165)
                return true;

            int owner = projectile.owner;
            if ((uint)owner < (uint)Main.maxPlayers)
            {
                Player p = Main.player[owner];
                if (p != null && p.heldProj == projectile.whoAmI)
                    return true;
            }

            return false;
        }

        private static bool IsHostileTypeFarCullable(Projectile projectile)
        {
            int type = projectile.type;
            byte[] cache = _hostileCullEligibility;
            if ((uint)type < (uint)cache.Length)
            {
                byte state = cache[type];
                if (state != 0)
                    return state == 1;
            }

            bool eligible = true;
            int[] fluff = ProjectileID.Sets.DrawScreenCheckFluff;
            if ((uint)type < (uint)fluff.Length && fluff[type] > 800)
                eligible = false;

            if (eligible && projectile.ModProjectile != null)
            {
                string name = projectile.ModProjectile.Name ?? string.Empty;
                for (int i = 0; i < ProtectedHostileNameTokens.Length; i++)
                {
                    if (name.Contains(ProtectedHostileNameTokens[i], StringComparison.OrdinalIgnoreCase))
                    {
                        eligible = false;
                        break;
                    }
                }
            }

            if ((uint)type < (uint)cache.Length)
                cache[type] = eligible ? (byte)1 : (byte)2;

            return eligible;
        }

        private static int _fadedOwnProjIndex = -1;
        private static int _fadedOwnProjOrigAlpha;

        internal static bool IsOwnMinionOrSentryProjectile(Projectile projectile)
        {
            if (projectile == null || projectile.hostile || projectile.bobber || projectile.owner != Main.myPlayer)
                return false;

            if (projectile.minion || projectile.sentry)
                return true;

            int type = projectile.type;
            bool[] minionShot = ProjectileID.Sets.MinionShot;
            if ((uint)type < (uint)minionShot.Length && minionShot[type])
                return true;

            bool[] sentryShot = ProjectileID.Sets.SentryShot;
            if ((uint)type < (uint)sentryShot.Length && sentryShot[type])
                return true;

            return false;
        }

        internal static bool IsOwnWeaponProjectile(Projectile projectile)
        {
            if (projectile == null || projectile.hostile || projectile.bobber)
                return false;

            if (projectile.owner != Main.myPlayer)
                return false;

            if (IsOwnMinionOrSentryProjectile(projectile))
                return false;

            int type = projectile.type;
            if ((uint)type < (uint)Main.projPet.Length && Main.projPet[type])
                return false;

            int ai = projectile.aiStyle;
            if (ai == 7 || ai == 156 || ai == 165) // grappling hook, golf ball, kite
                return false;

            return _reviveAuraType == -1 || type != _reviveAuraType;
        }

        internal static int GetOwnProjectileVisibility(Projectile projectile, int ownWeaponVis, int minionVis)
        {
            if (projectile == null || projectile.hostile || projectile.bobber || projectile.owner != Main.myPlayer)
                return 100;

            if (IsOwnMinionOrSentryProjectile(projectile))
                return minionVis;

            if (ownWeaponVis >= 100)
                return 100;

            return IsOwnWeaponProjectile(projectile) ? ownWeaponVis : 100;
        }

        internal static void RestoreOwnWeaponDrawState(Projectile projectile)
        {
            if (_fadedOwnProjIndex >= 0)
            {
                if (projectile != null && projectile.whoAmI == _fadedOwnProjIndex)
                {
                    projectile.alpha = _fadedOwnProjOrigAlpha;
                }
                else if ((uint)_fadedOwnProjIndex < (uint)Main.maxProjectiles)
                {
                    Projectile prev = Main.projectile[_fadedOwnProjIndex];
                    if (prev != null)
                        prev.alpha = _fadedOwnProjOrigAlpha;
                }
                _fadedOwnProjIndex = -1;
            }
            OptimizerCache.ActiveOwnWeaponDrawAlpha = 1f;
        }

        internal static bool IsHiddenOtherPlayerProjectile(Projectile projectile)
        {
            if (!OptimizerCache.HideOtherPlayerProjectiles || projectile.hostile || projectile.bobber)
                return false;

            int owner = projectile.owner;
            if (owner == Main.myPlayer || (uint)owner >= (uint)Main.maxPlayers)
                return false;

            return _reviveAuraType == -1 || projectile.type != _reviveAuraType;
        }

        public override bool PreDrawExtras(Projectile projectile)
        {
            int friendlyCap = OptimizerCache.ActiveFriendlyProjDensityCap;
            int hostileCap = OptimizerCache.ActiveHostileProjDensityCap;
            int ownVis = OptimizerCache.OwnWeaponVisibility;
            int minionVis = OptimizerCache.MinionVisibility;
            bool hideOtherVis = OptimizerCache.HideOtherPlayerProjectiles && !OptimizerCache.ShouldYieldMobilePerfOtherPlayerProjVisuals;
            if (!OptimizerCache.ActiveFriendlyProjCull &&
                !OptimizerCache.ActiveHostileProjCull &&
                !hideOtherVis &&
                ownVis >= 100 &&
                minionVis >= 100 &&
                friendlyCap == 0 &&
                hostileCap == 0)
            {
                return true;
            }

            int targetVis = (ownVis < 100 || minionVis < 100)
                ? GetOwnProjectileVisibility(projectile, ownVis, minionVis)
                : 100;
            if (targetVis == 0)
                return MarkDrawSkipped(projectile);

            if (hideOtherVis && IsHiddenOtherPlayerProjectile(projectile))
                return MarkDrawSkipped(projectile);

            bool friendlyExempt = false;
            if (!projectile.hostile)
            {
                if (OptimizerCache.ActiveFriendlyProjCull && IsFriendlyOffscreenCulled(projectile))
                    return MarkDrawSkipped(projectile);

                if (friendlyCap > 0 && !Main.gameMenu && (_reviveAuraType == -1 || projectile.type != _reviveAuraType))
                {
                    friendlyExempt = IsFriendlyDensityCapExempt(projectile);
                    if (!friendlyExempt)
                    {
                        int type = projectile.type;
                        if ((uint)type < (uint)_projCountTickByType.Length)
                        {
                            int totalOfType = _projCountTickByType[type] == _projCountGen ? _projFriendlyTotalByType[type] : 0;
                            if (totalOfType > friendlyCap && !ShouldKeepStableSlot(projectile.whoAmI, friendlyCap, totalOfType))
                                return MarkDrawSkipped(projectile);
                        }
                    }
                }
            }
            else
            {
                if (OptimizerCache.ActiveHostileProjCull &&
                    IsHostileFarOffscreen(projectile) &&
                    IsHostileTypeFarCullable(projectile))
                {
                    return MarkDrawSkipped(projectile);
                }

                if (hostileCap > 0 &&
                    !Main.gameMenu &&
                    IsHostileTypeFarCullable(projectile))
                {
                    int type = projectile.type;
                    if ((uint)type < (uint)_projCountTickByType.Length)
                    {
                        int totalOfType = _projCountTickByType[type] == _projCountGen ? _projHostileTotalByType[type] : 0;
                        if (totalOfType > hostileCap && !ShouldKeepStableSlot(projectile.whoAmI, hostileCap, totalOfType))
                        {
                            Player lp = Main.LocalPlayer;
                            bool nearPlayer = lp != null && lp.active &&
                                Vector2.DistanceSquared(projectile.Center, lp.Center) <= HostileDensityNearProtectSq;
                            if (!nearPlayer)
                                return MarkDrawSkipped(projectile);
                        }
                    }
                }
            }

            if (targetVis > 0 && targetVis < 100)
            {
                if (OptimizerCache.OwnWeaponEntityDrawHooksActive && OptimizerCache.ProjPostDrawSkipHookLoaded)
                    OptimizerCache.ActiveOwnWeaponDrawAlpha = targetVis * 0.01f;
            }
            else if (OptimizerCache.ActiveOwnWeaponDrawAlpha < 0.999f)
            {
                RestoreOwnWeaponDrawState(null);
            }

            _lastExtrasWhoAmI = projectile.whoAmI;
            _lastExtrasFrameId = _projDrawFrameId;
            _lastExtrasTargetVis = targetVis;
            _lastExtrasFriendlyExempt = friendlyExempt;
            return true;
        }

        public override bool PreDraw(Projectile projectile, ref Color lightColor)
        {
            // Consume single-slot handoff from PreDrawExtras immediately so it never applies to any later projectile
            bool passedExtras = projectile.whoAmI == _lastExtrasWhoAmI && _lastExtrasFrameId == _projDrawFrameId;
            int extrasTargetVis = _lastExtrasTargetVis;
            bool extrasFriendlyExempt = _lastExtrasFriendlyExempt;
            _lastExtrasWhoAmI = -1;

            // Zero-work fast exit when culling, density cap, trail trim, own/minion visibility, and MP hide are all inactive
            int friendlyCap = OptimizerCache.ActiveFriendlyProjDensityCap;
            int hostileCap = OptimizerCache.ActiveHostileProjDensityCap;
            int trailKeepLen = OptimizerCache.ActiveWeaponTrailKeepLen;
            int ownVis = OptimizerCache.OwnWeaponVisibility;
            int minionVis = OptimizerCache.MinionVisibility;
            bool hideOtherVis = OptimizerCache.HideOtherPlayerProjectiles && !OptimizerCache.ShouldYieldMobilePerfOtherPlayerProjVisuals;
            if (!OptimizerCache.ActiveFriendlyProjCull &&
                !OptimizerCache.ActiveHostileProjCull &&
                !hideOtherVis &&
                ownVis >= 100 &&
                minionVis >= 100 &&
                friendlyCap == 0 &&
                hostileCap == 0 &&
                trailKeepLen == 0)
            {
                if (OptimizerCache.ActiveOwnWeaponDrawAlpha < 0.999f)
                    RestoreOwnWeaponDrawState(null);
                return true;
            }

            // Fast exit if PreDrawExtras already skipped this projectile on the current draw frame
            if (!passedExtras && WasDrawSkippedThisFrame(projectile.whoAmI))
                return false;

            int targetVis;
            if (passedExtras)
            {
                targetVis = extrasTargetVis;
            }
            else
            {
                targetVis = (ownVis < 100 || minionVis < 100)
                    ? GetOwnProjectileVisibility(projectile, ownVis, minionVis)
                    : 100;
                if (targetVis == 0)
                    return MarkDrawSkipped(projectile);

                // 0. Dedicated multiplayer toggle: hide other players' projectiles (yields visual hide to MobilePerfSuite mpHideAtk when active)
                if (hideOtherVis && IsHiddenOtherPlayerProjectile(projectile))
                    return MarkDrawSkipped(projectile);

                // 1. Hook-free tight off-screen friendly projectile culling
                if (!projectile.hostile)
                {
                    if (OptimizerCache.ActiveFriendlyProjCull && IsFriendlyOffscreenCulled(projectile))
                        return MarkDrawSkipped(projectile);
                }
                // 1a. Strictly off-screen hostile projectile draw cull (outside visible viewport; never hides on-screen attacks)
                else if (OptimizerCache.ActiveHostileProjCull &&
                    IsHostileFarOffscreen(projectile) &&
                    IsHostileTypeFarCullable(projectile))
                {
                    return MarkDrawSkipped(projectile);
                }
            }

            // 3. Separate flicker-free Weapon & Boss per-type density caps + total friendly budget.
            if (!Main.gameMenu && (_reviveAuraType == -1 || projectile.type != _reviveAuraType))
            {
                int type = projectile.type;
                uint[] frames = _projDrawFrameByType;
                if ((uint)type < (uint)frames.Length)
                {
                    uint fid = _projDrawFrameId;
                    if (!projectile.hostile)
                    {
                        if (friendlyCap > 0 && !(passedExtras ? extrasFriendlyExempt : IsFriendlyDensityCapExempt(projectile)))
                        {
                            int drawnForType;
                            if (frames[type] != fid)
                            {
                                frames[type] = fid;
                                drawnForType = 0;
                                _projDrawnFriendlyByType[type] = 0;
                                _projDrawnHostileByType[type] = 0;
                            }
                            else
                            {
                                drawnForType = _projDrawnFriendlyByType[type];
                            }

                            if (drawnForType >= friendlyCap)
                                return MarkDrawSkipped(projectile);

                            if (!passedExtras)
                            {
                                int totalOfType = _projCountTickByType[type] == _projCountGen ? _projFriendlyTotalByType[type] : 0;
                                if (totalOfType > friendlyCap && !ShouldKeepStableSlot(projectile.whoAmI, friendlyCap, totalOfType))
                                    return MarkDrawSkipped(projectile);
                            }

                            int totalBudget = OptimizerCache.ActiveTotalFriendlyProjBudget;
                            if (totalBudget > 0 &&
                                _totalFriendlyDrawnThisFrame >= totalBudget &&
                                drawnForType >= OptimizerCache.ActiveFriendlyProjMinPerType)
                            {
                                return MarkDrawSkipped(projectile);
                            }

                            _projDrawnFriendlyByType[type] = drawnForType + 1;
                            _totalFriendlyDrawnThisFrame++;
                        }

                        // 4. Universal weapon trail / afterimage tail trimming
                        if (trailKeepLen > 0 && !IsTrailTrimExempt(projectile))
                        {
                            int[] trailModes = ProjectileID.Sets.TrailingMode;
                            bool canTrimTrail = (uint)type < (uint)trailModes.Length &&
                                trailModes[type] >= 0 &&
                                IsHostileTypeFarCullable(projectile);
                            if (canTrimTrail)
                            {
                                Vector2[] oldPos = projectile.oldPos;
                                if (oldPos != null && oldPos.Length > trailKeepLen)
                                {
                                    for (int k = trailKeepLen; k < oldPos.Length; k++)
                                    {
                                        if (oldPos[k].X != 0f || oldPos[k].Y != 0f)
                                            oldPos[k] = Vector2.Zero;
                                    }
                                }
                            }
                        }
                    }
                    else if (hostileCap > 0 && IsHostileTypeFarCullable(projectile))
                    {
                        int drawnForType;
                        if (frames[type] != fid)
                        {
                            frames[type] = fid;
                            drawnForType = 0;
                            _projDrawnFriendlyByType[type] = 0;
                            _projDrawnHostileByType[type] = 0;
                        }
                        else
                        {
                            drawnForType = _projDrawnHostileByType[type];
                        }

                        bool capExceeded = drawnForType >= hostileCap;
                        if (!capExceeded && !passedExtras)
                        {
                            int totalOfType = _projCountTickByType[type] == _projCountGen ? _projHostileTotalByType[type] : 0;
                            capExceeded = totalOfType > hostileCap && !ShouldKeepStableSlot(projectile.whoAmI, hostileCap, totalOfType);
                        }

                        if (capExceeded)
                        {
                            Player lp = Main.LocalPlayer;
                            bool nearPlayer = lp != null && lp.active &&
                                Vector2.DistanceSquared(projectile.Center, lp.Center) <= HostileDensityNearProtectSq;
                            if (!nearPlayer)
                                return MarkDrawSkipped(projectile);
                        }

                        _projDrawnHostileByType[type] = drawnForType + 1;
                    }
                }
            }

            // 5. Player's Own Weapon & Minion Visibility sliders (1..99% exact linear 1x fade)
            if (targetVis > 0 && targetVis < 100)
            {
                float scale = targetVis * 0.01f;
                if (OptimizerCache.OwnWeaponEntityDrawHooksActive && OptimizerCache.ProjPostDrawSkipHookLoaded)
                {
                    // Exact 1x alpha scaling via EntitySpriteDraw hooks (no double/triple lightColor+alpha compounding)
                    OptimizerCache.ActiveOwnWeaponDrawAlpha = scale;
                }
                else
                {
                    // Fallback if EntitySpriteDraw or PostDraw restore hooks are unavailable
                    lightColor *= scale;
                    RestoreOwnWeaponDrawState(null);
                    _fadedOwnProjIndex = projectile.whoAmI;
                    _fadedOwnProjOrigAlpha = projectile.alpha;
                    projectile.alpha = Math.Clamp(255 - (int)((255 - _fadedOwnProjOrigAlpha) * scale), 0, 255);
                }
            }
            else if (OptimizerCache.ActiveOwnWeaponDrawAlpha < 0.999f)
            {
                RestoreOwnWeaponDrawState(null);
            }

            return true;
        }
    }
}
