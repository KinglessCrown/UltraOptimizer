using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.Graphics.Renderers;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Lightweight Dust, Gore &amp; Vanilla Particle optimizer:
    /// - Spawn-time Dust gate (auto-yielded at load time to MobilePerfSuite / LagRemover / ClientsideLagPrevention)
    /// - Direct HideDust modes (Off / BossOnly / Always) with O(1) 24-ID Essential Weapon Dust Whitelist
    /// - Multiplayer dust suppression for hidden other-player projectiles
    /// - Standalone Gore off-screen culling &amp; active gore capping (auto-yielded to MobilePerfSuite)
    /// - Clean Main.maxDustToDraw save &amp; restore on world unload, mod unload, and calm bypass
    /// - Hook-free vanilla 1.4.4 ParticleRenderer pool capping (OverPlayers &amp; BehindPlayers) with RestInPool() release
    /// - HighFPSSupport DustFixes interop and Flagship/PC calm-exploration bypass
    /// </summary>
    public class DustAndClutterSystem : ModSystem
    {
        private const int WhitelistDustCap = 64;

        private static readonly bool[] EssentialDustLookup = BuildEssentialDustLookup();

        private static int _activeDustCount;
        private static int _highWaterDustLimit = -1;
        private static uint _dustSpawnCounter;
        private static uint _weaponSwingDustCounter;
        private static uint _lastDustRecountTick = uint.MaxValue;
        private static bool _dustHookAttached;
        private static bool _hideOnlyDustHookAttached;
        private static bool _hideOnlyDustAttachAttempted;
        private static bool _goreHookAttached;
        private static bool _wasHidingDust;
        private static bool _wasStrippingDustLight;
        private static int _originalMaxDustToDraw = -1;
        private static int _lastWrittenMaxDustToDraw = -1;

        // Per-tick dust settings snapshot (eliminates ~10 chained property switches + HFS delegate per Dust.NewDust)
        private static uint _snapshotTick = uint.MaxValue;
        private static uint _snapshotConfigRev;
        private static bool _snapHideAll;
        private static int _snapWlCap = WhitelistDustCap;
        private static bool _snapBypassCalmOrMax;
        private static bool _snapStripLight;
        private static int _snapDustCap;
        private static int _snapSpawnPct = 100;

        private static bool[] BuildEssentialDustLookup()
        {
            int[] ids =
            {
                0,   // Dirt
                6,   // Torch
                27,  // GoblinSorcerer
                43,  // TintableDustLighted
                45,  // ManaRegeneration
                55,  // Pixie
                75,  // CursedTorch
                86,  // GemAmethyst
                87,  // GemTopaz
                88,  // GemSapphire
                89,  // GemEmerald
                90,  // GemRuby
                91,  // GemDiamond
                135, // IceTorch
                138, // GemAmber
                162, // HeatRay
                170, // Ichor
                172, // DungeonWater
                173, // ShadowbeamStaff
                174, // InfernoFork
                175, // SpectreStaff
                229, // InfluxWaver
                254, // CrystalPulse
                262  // AmberBolt
            };

            bool[] table = new bool[320];
            for (int i = 0; i < ids.Length; i++)
            {
                int id = ids[i];
                if (id >= 0 && id < table.Length)
                    table[id] = true;
            }
            return table;
        }

        private static bool IsEssentialWeaponDust(int dustType)
        {
            return (uint)dustType < (uint)EssentialDustLookup.Length && EssentialDustLookup[dustType];
        }

        private static bool TryAttachHideOnlyDustHook()
        {
            if (_hideOnlyDustHookAttached)
                return true;
            if (_hideOnlyDustAttachAttempted || _dustHookAttached)
                return false;

            _hideOnlyDustAttachAttempted = true;
            try
            {
                On_Dust.NewDust += OnNewDustHideOnly;
                _hideOnlyDustHookAttached = true;
                OptimizerCache.HideDustSpawnGuardActive = true;
                _highWaterDustLimit = -1;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void TryAttachGoreHook()
        {
            if (_goreHookAttached || Main.dedServ || OptimizerCache.ShouldYieldMobilePerfGore)
                return;

            try
            {
                On_Gore.NewGore_IEntitySource_Vector2_Vector2_int_float += OnNewGore;
                _goreHookAttached = true;
                Mod.Logger.Info($"DustOptimizer: standalone GoreDetail spawn guard active (mode={OptimizerCache.GoreDetail}).");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"On_Gore.NewGore hook skipped: {ex.Message}");
            }
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            // Standalone Gore culling & capping (auto-yielded to MobilePerfSuite when OffscreenGoreCulling is active;
            // lazy-attaches live if GoreDetail is changed to Reduced/Off without requiring a reload).
            if (OptimizerCache.ShouldYieldMobilePerfGore)
            {
                OptimizerCache.RecordMobilePerfAbort("GoreSpawnHook");
            }
            else if (OptimizerCache.IsBossStormProfileEligible ||
                OptimizerCache.GoreDetail == GoreDetailMode.Reduced ||
                OptimizerCache.GoreDetail == GoreDetailMode.Off)
            {
                TryAttachGoreHook();
            }

            if (OptimizerCache.ShouldYieldDustHooks)
            {
                if (OptimizerCache.ShouldYieldMobilePerfDust)
                {
                    OptimizerCache.RecordMobilePerfAbort("DustSpawnHook");
                    OptimizerCache.RecordMobilePerfAbort("DustDrawCap");
                }

                string partner = OptimizerCache.ShouldYieldMobilePerfDust && OptimizerCache.ShouldYieldExternalCleanup
                    ? "MobilePerfSuite + external cleanup mod"
                    : (OptimizerCache.ShouldYieldMobilePerfDust ? "MobilePerfSuite (OffscreenDustCulling)" : "external cleanup mod");

                // Under MobilePerfSuite on non-high-end profiles, attach a thin spawn guard when HideDust
                // or UniversalWeaponFx is enabled (passes straight through in 2 bool checks when neither is active;
                // 0 hooks on Flagship/PC & Vanilla Backend).
                if (OptimizerCache.ShouldUseMobileDustGuard && TryAttachHideOnlyDustHook())
                {
                    Mod.Logger.Info($"DustOptimizer: yielded general dust culling to {partner}; active thin mobile spawn guard (HideDust={OptimizerCache.HideDust}, SwingFX={OptimizerCache.EffectiveUniversalWeaponFx}).");
                    return;
                }

                Mod.Logger.Info($"DustOptimizer: yielded On_Dust.NewDust hook to {partner} at load time (0 dust spawn hooks registered).");
                return;
            }

            try
            {
                On_Dust.NewDust += OnNewDust;
                _dustHookAttached = true;
                OptimizerCache.HideDustSpawnGuardActive = true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"On_Dust.NewDust hook skipped; using cap fallback: {ex.Message}");
            }
        }

        internal static int ActiveDustHighWaterLimit =>
            (_dustHookAttached || _hideOnlyDustHookAttached) && _highWaterDustLimit >= 0 && _highWaterDustLimit < Main.maxDust
                ? _highWaterDustLimit
                : Main.maxDust;

        private static void InvalidateDustSnapshot()
        {
            _snapshotTick = uint.MaxValue;
            _snapshotConfigRev = 0u;
        }

        private static void RefreshDustTickSnapshot(uint tick, uint rev)
        {
            _snapshotTick = tick;
            _snapshotConfigRev = rev;
            _snapHideAll = OptimizerCache.ShouldHideAllDust;
            _snapWlCap = OptimizerCache.GetEffectiveHideDustWhitelistCap();
            _snapBypassCalmOrMax = OptimizerCache.ShouldBypassParticlesForCalmPC || OptimizerCache.IsMaximumParticles;
            _snapStripLight = OptimizerCache.ShouldStripDustLight;
            _snapDustCap = OptimizerCache.GetEffectiveDustCap();
            _snapSpawnPct = OptimizerCache.GetEffectiveDustSpawnPercent();
        }

        private static int RecordDustSpawnIndex(int idx)
        {
            if (_highWaterDustLimit >= 0 && idx >= _highWaterDustLimit && idx < Main.maxDust)
                _highWaterDustLimit = idx + 1;
            return idx;
        }

        public override void OnWorldLoad()
        {
            if (Main.dedServ)
                return;

            _activeDustCount = 0;
            _highWaterDustLimit = -1;
            _lastDustRecountTick = uint.MaxValue;
            _wasHidingDust = false;
            _wasStrippingDustLight = false;
            _lastWrittenMaxDustToDraw = -1;
            InvalidateDustSnapshot();
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreDustCap();
            _activeDustCount = 0;
            _highWaterDustLimit = -1;
            _lastDustRecountTick = uint.MaxValue;
            _wasHidingDust = false;
            _wasStrippingDustLight = false;
            InvalidateDustSnapshot();
        }

        public override void Unload()
        {
            if (_dustHookAttached)
            {
                On_Dust.NewDust -= OnNewDust;
                _dustHookAttached = false;
            }

            if (_hideOnlyDustHookAttached)
            {
                On_Dust.NewDust -= OnNewDustHideOnly;
                _hideOnlyDustHookAttached = false;
            }
            _hideOnlyDustAttachAttempted = false;
            OptimizerCache.HideDustSpawnGuardActive = false;

            if (_goreHookAttached)
            {
                On_Gore.NewGore_IEntitySource_Vector2_Vector2_int_float -= OnNewGore;
                _goreHookAttached = false;
            }

            RestoreDustCap();
            _activeDustCount = 0;
            _highWaterDustLimit = -1;
            _dustSpawnCounter = 0;
            _weaponSwingDustCounter = 0;
            _lastDustRecountTick = uint.MaxValue;
            _wasHidingDust = false;
            _wasStrippingDustLight = false;
            InvalidateDustSnapshot();
        }

        private static void RestoreDustCap()
        {
            if (_originalMaxDustToDraw >= 0)
            {
                Main.maxDustToDraw = _originalMaxDustToDraw;
                _originalMaxDustToDraw = -1;
            }
            _lastWrittenMaxDustToDraw = -1;
        }

        /// <summary>
        /// Rate-limited (max once per 3 ticks) early-exit recount when _activeDustCount hits cap,
        /// preventing burst-then-starve dust dropouts between periodic PreUpdateDusts sweeps.
        /// </summary>
        private static int TryRefreshActiveDustCount(int cap)
        {
            uint tick = Main.GameUpdateCount;
            if (_lastDustRecountTick != uint.MaxValue && unchecked(tick - _lastDustRecountTick) < 3u)
                return _activeDustCount;

            _lastDustRecountTick = tick;
            Dust[] dusts = Main.dust;
            if (dusts == null)
            {
                _activeDustCount = 0;
                return 0;
            }

            int limit = Math.Min(Main.maxDust, dusts.Length);
            if ((_dustHookAttached || _hideOnlyDustHookAttached) && _highWaterDustLimit >= 0 && _highWaterDustLimit < limit)
                limit = _highWaterDustLimit;

            int count = 0;
            for (int i = 0; i < limit; i++)
            {
                if (dusts[i].active)
                {
                    count++;
                    if (count >= cap)
                        break;
                }
            }

            _activeDustCount = count;
            return count;
        }

        private static int GetEffectiveDustCap()
        {
            return OptimizerCache.GetEffectiveDustCap();
        }

        private static bool ShouldThrottleWeaponSwingDust(Vector2 position, int type)
        {
            UniversalWeaponFxMode ufx = OptimizerCache.ActiveUniversalWeaponFx;
            if (ufx == UniversalWeaponFxMode.Off || IsEssentialWeaponDust(type))
                return false;

            Player lp = Main.LocalPlayer;
            if (lp == null || !lp.active || (lp.itemAnimation <= 0 && lp.heldProj < 0))
                return false;

            float dx = position.X - lp.Center.X;
            float dy = position.Y - lp.Center.Y;
            if (dx * dx + dy * dy > 420f * 420f)
                return false;

            uint c = unchecked(++_weaponSwingDustCounter);
            return ufx switch
            {
                UniversalWeaponFxMode.Light => (c % 5u) == 0u,       // -20%
                UniversalWeaponFxMode.Balanced => (c % 3u) == 0u,    // -33%
                UniversalWeaponFxMode.Strong => (c % 9u) < 5u,       // -55%
                UniversalWeaponFxMode.Minimal => (c & 3u) != 0u,     // -75%
                _ => false
            };
        }

        private static int OnNewDustHideOnly(
            On_Dust.orig_NewDust orig,
            Vector2 Position,
            int Width,
            int Height,
            int Type,
            float SpeedX,
            float SpeedY,
            int Alpha,
            Color newColor,
            float Scale)
        {
            if (Main.dedServ ||
                Main.gameMenu ||
                !OptimizerCache.ConfigLoaded ||
                OptimizerCache.IsHighFpsSuppressingDust())
            {
                return RecordDustSpawnIndex(orig(Position, Width, Height, Type, SpeedX, SpeedY, Alpha, newColor, Scale));
            }

            if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0)
            {
                Main.dust[Main.maxDust].active = false;
                return Main.maxDust;
            }

            if (OptimizerCache.ShouldHideAllDust)
            {
                uint tick = Main.GameUpdateCount;
                uint rev = OptimizerCache.ConfigRevision;
                if (tick != _snapshotTick || rev != _snapshotConfigRev)
                    RefreshDustTickSnapshot(tick, rev);

                int wlCap = _snapWlCap;
                if (!IsEssentialWeaponDust(Type) ||
                    Position.X < OptimizerCache.DustMinX ||
                    Position.X > OptimizerCache.DustMaxX ||
                    Position.Y < OptimizerCache.DustMinY ||
                    Position.Y > OptimizerCache.DustMaxY)
                {
                    Main.dust[Main.maxDust].active = false;
                    return Main.maxDust;
                }

                if (_activeDustCount >= wlCap && TryRefreshActiveDustCount(wlCap) >= wlCap)
                {
                    Main.dust[Main.maxDust].active = false;
                    return Main.maxDust;
                }

                int wIdx = RecordDustSpawnIndex(orig(Position, Width, Height, Type, SpeedX, SpeedY, Alpha, newColor, Scale));
                if (wIdx >= 0 && wIdx < Main.maxDust)
                {
                    _activeDustCount++;
                    if (_snapStripLight)
                    {
                        Dust wd = Main.dust[wIdx];
                        wd.noLight = true;
                        wd.noLightEmittence = true;
                    }
                }
                return wIdx;
            }

            if (!OptimizerCache.IsBossStormRuntimeActive)
                return RecordDustSpawnIndex(orig(Position, Width, Height, Type, SpeedX, SpeedY, Alpha, newColor, Scale));

            if (ShouldThrottleWeaponSwingDust(Position, Type))
            {
                Main.dust[Main.maxDust].active = false;
                return Main.maxDust;
            }

            uint lightTick = Main.GameUpdateCount;
            uint lightRev = OptimizerCache.ConfigRevision;
            if (lightTick != _snapshotTick || lightRev != _snapshotConfigRev)
                RefreshDustTickSnapshot(lightTick, lightRev);

            int idx = RecordDustSpawnIndex(orig(Position, Width, Height, Type, SpeedX, SpeedY, Alpha, newColor, Scale));
            if (_snapStripLight && idx >= 0 && idx < Main.maxDust)
            {
                Dust d = Main.dust[idx];
                d.noLight = true;
                d.noLightEmittence = true;
            }
            return idx;
        }

        private static int OnNewDust(
            On_Dust.orig_NewDust orig,
            Vector2 Position,
            int Width,
            int Height,
            int Type,
            float SpeedX,
            float SpeedY,
            int Alpha,
            Color newColor,
            float Scale)
        {
            if (Main.dedServ || Main.gameMenu || !OptimizerCache.ConfigLoaded)
                return RecordDustSpawnIndex(orig(Position, Width, Height, Type, SpeedX, SpeedY, Alpha, newColor, Scale));

            // Read HighFPSSupport suppression live (flips mid-tick around sub-tick interpolation; 1 null check when HFS is absent)
            if (OptimizerCache.IsHighFpsSuppressingDust())
                return RecordDustSpawnIndex(orig(Position, Width, Height, Type, SpeedX, SpeedY, Alpha, newColor, Scale));

            if (OptimizerCache.SuppressOtherPlayerProjFxDepth > 0)
            {
                Main.dust[Main.maxDust].active = false;
                return Main.maxDust;
            }

            uint tick = Main.GameUpdateCount;
            uint rev = OptimizerCache.ConfigRevision;
            if (tick != _snapshotTick || rev != _snapshotConfigRev)
                RefreshDustTickSnapshot(tick, rev);

            // Direct zero-allocation HideDust (always preserves 24 essential weapon dusts)
            if (_snapHideAll)
            {
                int wlCap = _snapWlCap;
                if (!IsEssentialWeaponDust(Type) ||
                    Position.X < OptimizerCache.DustMinX ||
                    Position.X > OptimizerCache.DustMaxX ||
                    Position.Y < OptimizerCache.DustMinY ||
                    Position.Y > OptimizerCache.DustMaxY)
                {
                    Main.dust[Main.maxDust].active = false;
                    return Main.maxDust;
                }
                if (_activeDustCount >= wlCap && TryRefreshActiveDustCount(wlCap) >= wlCap)
                {
                    Main.dust[Main.maxDust].active = false;
                    return Main.maxDust;
                }

                int wIdx = RecordDustSpawnIndex(orig(Position, Width, Height, Type, SpeedX, SpeedY, Alpha, newColor, Scale));
                if (wIdx >= 0 && wIdx < Main.maxDust)
                {
                    _activeDustCount++;
                    if (_snapStripLight)
                    {
                        Dust wd = Main.dust[wIdx];
                        wd.noLight = true;
                        wd.noLightEmittence = true;
                    }
                }
                return wIdx;
            }

            if (ShouldThrottleWeaponSwingDust(Position, Type))
            {
                Main.dust[Main.maxDust].active = false;
                return Main.maxDust;
            }

            if (_snapBypassCalmOrMax)
            {
                int passthroughIdx = RecordDustSpawnIndex(orig(Position, Width, Height, Type, SpeedX, SpeedY, Alpha, newColor, Scale));
                if (passthroughIdx >= 0 && passthroughIdx < Main.maxDust && _snapStripLight)
                {
                    Dust pd = Main.dust[passthroughIdx];
                    pd.noLight = true;
                    pd.noLightEmittence = true;
                }
                return passthroughIdx;
            }

            if (Position.X < OptimizerCache.DustMinX ||
                Position.X > OptimizerCache.DustMaxX ||
                Position.Y < OptimizerCache.DustMinY ||
                Position.Y > OptimizerCache.DustMaxY)
            {
                Main.dust[Main.maxDust].active = false;
                return Main.maxDust;
            }

            int cap = _snapDustCap;
            if (cap <= 0 || (_activeDustCount >= cap && TryRefreshActiveDustCount(cap) >= cap))
            {
                Main.dust[Main.maxDust].active = false;
                return Main.maxDust;
            }

            int spawnPct = _snapSpawnPct;
            if (spawnPct < 100)
            {
                _dustSpawnCounter++;
                if (spawnPct <= 0 || (_dustSpawnCounter * 37u) % 100u >= (uint)spawnPct)
                {
                    Main.dust[Main.maxDust].active = false;
                    return Main.maxDust;
                }
            }

            int idx = RecordDustSpawnIndex(orig(Position, Width, Height, Type, SpeedX, SpeedY, Alpha, newColor, Scale));
            if (idx >= 0 && idx < Main.maxDust)
            {
                _activeDustCount++;
                if (_snapStripLight)
                {
                    Dust d = Main.dust[idx];
                    d.noLight = true;
                    d.noLightEmittence = true;
                }
            }

            return idx;
        }

        public override void PreUpdateDusts()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            // Lazy-attach thin mobile dust guard if HideDust or UniversalWeaponFx was toggled ON live after load
            if (!_dustHookAttached &&
                !_hideOnlyDustHookAttached &&
                !_hideOnlyDustAttachAttempted &&
                OptimizerCache.ShouldYieldDustHooks &&
                OptimizerCache.ShouldUseMobileDustGuard)
            {
                TryAttachHideOnlyDustHook();
            }

            uint tick = Main.GameUpdateCount;
            RefreshDustTickSnapshot(tick, OptimizerCache.ConfigRevision);

            bool hidingNow = _snapHideAll;
            bool justEnabledHide = hidingNow && !_wasHidingDust;
            _wasHidingDust = hidingNow;
            bool hasSpawnTracker = _dustHookAttached || _hideOnlyDustHookAttached;
            bool periodicFullResync = (tick % 120u) == 1u;

            if (!hidingNow && (OptimizerCache.ShouldYieldDustHooks || OptimizerCache.ShouldBypassParticlesForCalmPC || OptimizerCache.IsMaximumParticles))
            {
                ParticleProfileMode effPart = OptimizerCache.EffectiveParticleProfile;
                bool enforceLowTierDrawCap = OptimizerCache.ShouldYieldExternalCleanup &&
                    !OptimizerCache.ShouldYieldMobilePerfDust &&
                    !OptimizerCache.ShouldBypassParticlesForCalmPC &&
                    !OptimizerCache.IsMaximumParticles &&
                    (effPart == ParticleProfileMode.Least ||
                     effPart == ParticleProfileMode.Low ||
                     effPart == ParticleProfileMode.Custom);

                if (enforceLowTierDrawCap)
                {
                    int clampedLowCap = Math.Clamp(_snapDustCap, 0, Main.maxDust);
                    if (_originalMaxDustToDraw < 0)
                        _originalMaxDustToDraw = Main.maxDustToDraw;
                    Main.maxDustToDraw = clampedLowCap;
                    _lastWrittenMaxDustToDraw = clampedLowCap;
                }
                else if (_lastWrittenMaxDustToDraw != -1)
                {
                    RestoreDustCap();
                }

                if (tick % 30 == 1)
                    _activeDustCount = 0;

                // Even when dust spawn/culling is yielded to MobilePerfSuite (or particles are uncapped),
                // honor DustLightingMode (noLight-only strip) to prevent 20k-80k/s boss & low-end AddLight storms.
                bool stripLight = OptimizerCache.ShouldStripDustLight;
                bool justStartedStrip = stripLight && !_wasStrippingDustLight;
                _wasStrippingDustLight = stripLight;
                if (stripLight)
                {
                    // Keep a tight sweep even with spawn hooks attached: callers like Fargo's Souls and vanilla
                    // weapons often set d.noLight = false right after Dust.NewDust returns.
                    uint lightPeriod = OptimizerCache.AnyBossAlive ? 6u : 10u;
                    if (justStartedStrip || tick % lightPeriod == 1)
                    {
                        Dust[] lightDusts = Main.dust;
                        if (lightDusts != null)
                        {
                            int lightLimit = Math.Min(Main.maxDust, lightDusts.Length);
                            if (hasSpawnTracker && !justStartedStrip && !periodicFullResync &&
                                _highWaterDustLimit >= 0 && _highWaterDustLimit < lightLimit)
                            {
                                lightLimit = _highWaterDustLimit;
                            }

                            int lastActive = -1;
                            for (int i = 0; i < lightLimit; i++)
                            {
                                Dust d = lightDusts[i];
                                if (d != null && d.active)
                                {
                                    lastActive = i;
                                    if (!d.noLight || !d.noLightEmittence)
                                    {
                                        d.noLight = true;
                                        d.noLightEmittence = true;
                                    }
                                }
                            }
                            if (hasSpawnTracker)
                                _highWaterDustLimit = lastActive >= 0 ? Math.Min(Main.maxDust, lastActive + 65) : 64;
                        }
                    }
                }
                return;
            }

            int cap = GetEffectiveDustCap();
            int clampedCap = Math.Clamp(cap, 0, Main.maxDust);
            if (_originalMaxDustToDraw < 0)
                _originalMaxDustToDraw = Main.maxDustToDraw;
            Main.maxDustToDraw = clampedCap;
            _lastWrittenMaxDustToDraw = clampedCap;

            if (hidingNow)
            {
                bool stripHideLight = _snapStripLight;
                _wasStrippingDustLight = stripHideLight;
                uint fallbackPeriod = OptimizerCache.AnyBossAlive ? 4u : 10u;
                if (justEnabledHide || (!hasSpawnTracker && tick % fallbackPeriod == 0) || tick % 20 == 1)
                {
                    int wlCap = _snapWlCap;
                    Dust[] dusts = Main.dust;
                    if (dusts != null)
                    {
                        int maxDust = Math.Min(Main.maxDust, dusts.Length);
                        if (hasSpawnTracker && !justEnabledHide && !periodicFullResync &&
                            _highWaterDustLimit >= 0 && _highWaterDustLimit < maxDust)
                        {
                            maxDust = _highWaterDustLimit;
                        }

                        int kept = 0;
                        int lastActive = -1;
                        for (int i = 0; i < maxDust; i++)
                        {
                            Dust d = dusts[i];
                            if (!d.active)
                                continue;

                            if (kept < wlCap && IsEssentialWeaponDust(d.type))
                            {
                                if (stripHideLight)
                                {
                                    d.noLight = true;
                                    d.noLightEmittence = true;
                                }
                                kept++;
                                lastActive = i;
                            }
                            else
                            {
                                d.active = false;
                            }
                        }
                        _activeDustCount = kept;
                        if (hasSpawnTracker)
                            _highWaterDustLimit = lastActive >= 0 ? Math.Min(Main.maxDust, lastActive + 65) : 64;
                    }
                }
                return;
            }

            // Cap full Main.dust sweeps to 4 Hz (15 ticks) when busy/saturated and 2 Hz (30 ticks) when calm
            uint period = (_activeDustCount >= cap || OptimizerCache.AdaptiveStressActive || OptimizerCache.EffectiveIsUltraLow)
                ? 15u
                : 30u;

            if (tick % period != 1)
                return;

            bool noLight = OptimizerCache.ShouldStripDustLight;
            float minX = OptimizerCache.DustMinX;
            float maxX = OptimizerCache.DustMaxX;
            float minY = OptimizerCache.DustMinY;
            float maxY = OptimizerCache.DustMaxY;

            Dust[] allDusts = Main.dust;
            if (allDusts == null)
                return;

            int limit = Math.Min(Main.maxDust, allDusts.Length);
            if (hasSpawnTracker && !periodicFullResync && _highWaterDustLimit >= 0 && _highWaterDustLimit < limit)
                limit = _highWaterDustLimit;

            int count = 0;
            int lastActiveIdx = -1;
            for (int i = 0; i < limit; i++)
            {
                Dust d = allDusts[i];
                if (!d.active)
                    continue;

                if (count >= cap ||
                    d.position.X < minX || d.position.X > maxX ||
                    d.position.Y < minY || d.position.Y > maxY)
                {
                    d.active = false;
                }
                else
                {
                    if (noLight)
                    {
                        d.noLight = true;
                        d.noLightEmittence = true;
                    }
                    count++;
                    lastActiveIdx = i;
                }
            }

            _activeDustCount = count;
            if (hasSpawnTracker)
                _highWaterDustLimit = lastActiveIdx >= 0 ? Math.Min(Main.maxDust, lastActiveIdx + 65) : 64;
            _lastDustRecountTick = tick;
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            // Hook-free vanilla 1.4.4 ParticleRenderer pool capping (Zenith/melee/whip/modded sparkles)
            if (!OptimizerCache.ShouldBypassParticlesForCalmPC && !OptimizerCache.IsMaximumParticles)
            {
                uint pPeriod = (OptimizerCache.EffectiveIsUltraLow || OptimizerCache.AdaptiveStressActive) ? 4u : 8u;
                if (Main.GameUpdateCount % pPeriod == 2 % pPeriod)
                    TrimVanillaParticleRenderers();
            }

            GoreDetailMode goreMode = OptimizerCache.EffectiveGoreDetail;
            if (goreMode != GoreDetailMode.Vanilla)
            {
                if (!_goreHookAttached && !OptimizerCache.ShouldYieldMobilePerfGore)
                    TryAttachGoreHook();

                // Hook-free TrimActiveGore runs safely even alongside MobilePerfSuite's OffscreenGoreCulling
                // (MobilePerfSuite only culls off-screen gore; Reduced/Off caps or clears on-screen gore too).
                uint gorePeriod = goreMode == GoreDetailMode.Off ? 4u : 12u;
                if (Main.GameUpdateCount % gorePeriod == 6 % gorePeriod)
                    TrimActiveGore(goreMode);
            }
        }

        private static int GetEffectiveGoreCap()
        {
            if (OptimizerCache.EffectiveIsUltraLow || OptimizerCache.EffectiveIsMaxFps)
                return OptimizerCache.AnyBossAlive ? 12 : 24;
            if (OptimizerCache.AdaptiveStressHeavy)
                return 18;
            return OptimizerCache.AnyBossAlive ? 28 : 48;
        }

        private static int OnNewGore(
            On_Gore.orig_NewGore_IEntitySource_Vector2_Vector2_int_float orig,
            IEntitySource source,
            Vector2 Position,
            Vector2 Velocity,
            int Type,
            float Scale)
        {
            if (!Main.dedServ &&
                !Main.gameMenu &&
                OptimizerCache.ConfigLoaded &&
                !OptimizerCache.ShouldYieldMobilePerfGore)
            {
                GoreDetailMode goreMode = OptimizerCache.EffectiveGoreDetail;
                if (goreMode == GoreDetailMode.Off)
                    return Main.maxGore;

                if (goreMode == GoreDetailMode.Reduced)
                {
                    // Drop off-screen gore immediately (saves Gore.Update & Main.DrawGore loops)
                    if (OptimizerCache.DustMaxX > OptimizerCache.DustMinX &&
                        (Position.X < OptimizerCache.DustMinX ||
                         Position.X > OptimizerCache.DustMaxX ||
                         Position.Y < OptimizerCache.DustMinY ||
                         Position.Y > OptimizerCache.DustMaxY))
                    {
                        return Main.maxGore;
                    }
                }
            }

            return orig(source, Position, Velocity, Type, Scale);
        }

        private static void TrimActiveGore(GoreDetailMode goreMode)
        {
            Gore[] gores = Main.gore;
            if (gores == null)
                return;

            int limit = Math.Min(Main.maxGore, gores.Length);
            if (goreMode == GoreDetailMode.Off)
            {
                for (int i = 0; i < limit; i++)
                {
                    Gore g = gores[i];
                    if (g != null && g.active)
                        g.active = false;
                }
                return;
            }

            int cap = GetEffectiveGoreCap();
            bool hasBounds = OptimizerCache.DustMaxX > OptimizerCache.DustMinX;
            float minX = OptimizerCache.DustMinX;
            float maxX = OptimizerCache.DustMaxX;
            float minY = OptimizerCache.DustMinY;
            float maxY = OptimizerCache.DustMaxY;

            int active = 0;
            for (int i = 0; i < limit; i++)
            {
                Gore g = gores[i];
                if (g == null || !g.active)
                    continue;

                if (hasBounds &&
                    (g.position.X < minX || g.position.X > maxX || g.position.Y < minY || g.position.Y > maxY))
                {
                    g.active = false;
                    continue;
                }

                active++;
                if (active > cap)
                {
                    g.active = false;
                }
                else if (g.timeLeft < 180 && g.alpha < 250)
                {
                    // Gently speed up fadeout on aging gibs under Reduced mode so combat stays crisp
                    g.alpha = Math.Min(255, g.alpha + 4);
                }
            }
        }

        private static void TrimVanillaParticleRenderers()
        {
            int cap = OptimizerCache.GetEffectiveVanillaParticleCap();
            if (cap == int.MaxValue)
                return;

            TrimRendererPool(Main.ParticleSystem_World_OverPlayers, cap);
            TrimRendererPool(Main.ParticleSystem_World_BehindPlayers, cap <= 0 ? 0 : Math.Max(4, cap / 2));
        }

        private static void TrimRendererPool(ParticleRenderer renderer, int cap)
        {
            if (renderer == null)
                return;

            List<IParticle> list = renderer.Particles;
            if (list == null)
                return;

            if (cap < 0)
                cap = 0;

            int excess = list.Count - cap;
            if (excess > 0)
            {
                // Return evicted pooled particles to their ParticlePool<T> so pools do not leak/grow endlessly
                for (int i = 0; i < excess; i++)
                {
                    if (list[i] is IPooledParticle pooled)
                        pooled.RestInPool();
                }

                list.RemoveRange(0, excess);
            }
        }
    }
}
