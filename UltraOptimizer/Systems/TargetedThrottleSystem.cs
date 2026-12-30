using System;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Live Targeted Throttling engine (zero MonoMod hooks, zero per-tick allocations):
    /// - Evaluates 6 coarse cosmetic buckets at 4 Hz combining live entity/particle/trail/fill-rate pressure
    ///   with optional CPU timing EMA samples.
    /// - When FPS dips (AdaptiveStressActive) and EnableTargetedThrottling is On, boosts throttling ONLY
    ///   on the #1/#2 slowest cosmetic bucket(s) while shielding cool/idle buckets (-1 tier delta) so
    ///   unrelated visuals stay crisp instead of degrading everything at once.
    /// - Exposes live bucket breakdown via /uo hotspots.
    /// </summary>
    public class TargetedThrottleSystem : ModSystem
    {
        private const uint RebalanceHoldTicks = 120u; // 2s hysteresis prevents bucket flapping

        private static readonly string[] BucketNames =
        {
            "Dust",
            "ModParticles",
            "Parallax",
            "Afterimages",
            "DebuffFx",
            "Gore"
        };

        private static readonly float[] _bucketScoreEma = new float[OptimizerCache.CosmeticBucketCount];
        private static readonly float[] _bucketCpuMsEma = new float[OptimizerCache.CosmeticBucketCount];
        private static readonly int[] _proposedDelta = new int[OptimizerCache.CosmeticBucketCount];
        private static uint _lastDeltaCommitTick;

        internal static void RecordBucketCpuMs(int bucket, float ms)
        {
            if ((uint)bucket >= (uint)_bucketCpuMsEma.Length || !float.IsFinite(ms) || ms < 0f)
                return;

            float prev = _bucketCpuMsEma[bucket];
            _bucketCpuMsEma[bucket] = prev <= 0.0001f ? ms : prev * 0.75f + ms * 0.25f;
        }

        public override void OnWorldLoad()
        {
            if (Main.dedServ)
                return;
            ResetState();
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;
            ResetState();
        }

        public override void Unload()
        {
            ResetState();
        }

        private static void ResetState()
        {
            Array.Clear(_bucketScoreEma, 0, _bucketScoreEma.Length);
            Array.Clear(_bucketCpuMsEma, 0, _bucketCpuMsEma.Length);
            Array.Clear(_proposedDelta, 0, _proposedDelta.Length);
            Array.Clear(OptimizerCache.TargetedBucketDelta, 0, OptimizerCache.TargetedBucketDelta.Length);
            _lastDeltaCommitTick = 0u;
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded || Main.gameMenu)
                return;

            uint tick = Main.GameUpdateCount;
            if ((tick % 15u) != 9u)
                return;

            if (OptimizerCache.PreserveVanillaVisuals ||
                OptimizerCache.IsCalmFlagshipOrPC ||
                !OptimizerCache.EnableTargetedThrottling)
            {
                ClearDeltasIfActive();
                return;
            }

            SampleBuckets();

            if (!OptimizerCache.AdaptiveStressActive ||
                BenchmarkAndAbSystem.IsRunning)
            {
                ClearDeltasIfActive();
                return;
            }

            RecomputeTargetedDeltas(tick);
        }

        private static void SampleBuckets()
        {
            // 0: Dust & dynamic dust lighting load (uses high-watermark limit when available)
            float dustScore = 0f;
            Dust[] dusts = Main.dust;
            if (dusts != null)
            {
                int limit = Math.Min(DustAndClutterSystem.ActiveDustHighWaterLimit, dusts.Length);
                int activeDust = 0;
                int litDust = 0;
                // Stride by 2 when limit > 600 to stay ultra-lightweight (<5 us)
                int step = limit > 600 ? 2 : 1;
                for (int i = 0; i < limit; i += step)
                {
                    Dust d = dusts[i];
                    if (d != null && d.active)
                    {
                        activeDust += step;
                        if (!d.noLight && !d.noLightEmittence)
                            litDust += step;
                    }
                }
                dustScore = activeDust * 0.16f + litDust * 0.24f;
            }
            dustScore += _bucketCpuMsEma[OptimizerCache.BucketDust] * 25f;

            // 1: Mod particles, vanilla particles, metaballs & GC churn proxy
            int vanP = (Main.ParticleSystem_World_OverPlayers?.Particles?.Count ?? 0) +
                (Main.ParticleSystem_World_BehindPlayers?.Particles?.Count ?? 0);
            float modPScore = vanP * 0.8f +
                (OptimizerCache.AnyBossAlive ? 22f : 0f) +
                Math.Min(60f, OptimizerCache.MeasuredAllocMbPerSec * 2.5f) +
                _bucketCpuMsEma[OptimizerCache.BucketModParticles] * 25f;

            // 2: Surface background parallax overdraw (weighted by screen pixels & fill-rate-sensitive GPUs)
            float parallaxScore = 0f;
            if (Main.BackgroundEnabled && Main.screenPosition.Y < Main.worldSurface * 16.0 + 400.0)
            {
                float megapixels = (Main.screenWidth * (float)Main.screenHeight) / 1000000f;
                float gpuWeight = (OptimizerCache.IsFillRateSensitiveGpu || OptimizerCache.IsHighDrawCallOverheadRenderer) ? 1.65f : 1.0f;
                parallaxScore = 24f * Math.Clamp(megapixels, 0.5f, 4.0f) * gpuWeight;
            }
            parallaxScore += _bucketCpuMsEma[OptimizerCache.BucketParallax] * 25f;

            // 3: Projectile afterimages & trail weights (dense active slots only)
            float trailScore = 0f;
            Projectile[] projs = Main.projectile;
            int activeProjCount = EntityCensusSystem.GetActiveProjectileSlots(out int[] projSlots);
            int[] trailModes = ProjectileID.Sets.TrailingMode;
            int[] trailLens = ProjectileID.Sets.TrailCacheLength;
            if (projs != null)
            {
                for (int k = 0; k < activeProjCount; k++)
                {
                    int slot = projSlots[k];
                    if ((uint)slot >= (uint)projs.Length)
                        continue;
                    Projectile p = projs[slot];
                    if (p == null || !p.active)
                        continue;

                    int t = p.type;
                    if ((uint)t < (uint)trailModes.Length && trailModes[t] >= 0)
                    {
                        int len = (uint)t < (uint)trailLens.Length ? Math.Clamp(trailLens[t], 1, 20) : 6;
                        trailScore += len * 0.45f;
                    }
                    else
                    {
                        trailScore += 0.35f;
                    }
                }
            }
            if (OptimizerCache.IsFillRateSensitiveGpu || OptimizerCache.IsHighDrawCallOverheadRenderer)
                trailScore *= 1.3f;
            trailScore += _bucketCpuMsEma[OptimizerCache.BucketAfterimages] * 25f;

            // 4: Non-boss NPC debuff FX load (dense active slots only)
            float debuffScore = 0f;
            NPC[] npcs = Main.npc;
            int activeNpcCount = EntityCensusSystem.GetActiveNpcSlots(out int[] npcSlots);
            if (npcs != null)
            {
                int debuffedNonBoss = 0;
                for (int k = 0; k < activeNpcCount; k++)
                {
                    int slot = npcSlots[k];
                    if ((uint)slot >= (uint)npcs.Length)
                        continue;
                    NPC n = npcs[slot];
                    if (n == null || !n.active || n.boss || n.townNPC || n.friendly)
                        continue;
                    if (n.buffType != null && n.buffType.Length > 0 && n.buffType[0] > 0)
                        debuffedNonBoss++;
                }
                float cpuWeight = OptimizerCache.IsWeakCpu ? 1.5f : 1.0f;
                debuffScore = debuffedNonBoss * 2.2f * cpuWeight + activeNpcCount * 0.25f;
            }
            debuffScore += _bucketCpuMsEma[OptimizerCache.BucketDebuffFx] * 25f;

            // 5: Active gore entities
            float goreScore = 0f;
            Gore[] gores = Main.gore;
            if (gores != null)
            {
                int limit = Math.Min(Main.maxGore, gores.Length);
                int activeGore = 0;
                for (int i = 0; i < limit; i++)
                {
                    Gore g = gores[i];
                    if (g != null && g.active)
                        activeGore++;
                }
                goreScore = activeGore * 0.65f;
            }
            goreScore += _bucketCpuMsEma[OptimizerCache.BucketGore] * 25f;

            UpdateEma(OptimizerCache.BucketDust, dustScore);
            UpdateEma(OptimizerCache.BucketModParticles, modPScore);
            UpdateEma(OptimizerCache.BucketParallax, parallaxScore);
            UpdateEma(OptimizerCache.BucketAfterimages, trailScore);
            UpdateEma(OptimizerCache.BucketDebuffFx, debuffScore);
            UpdateEma(OptimizerCache.BucketGore, goreScore);
        }

        private static void UpdateEma(int bucket, float sample)
        {
            float prev = _bucketScoreEma[bucket];
            float alpha = sample > prev ? 0.45f : 0.25f;
            _bucketScoreEma[bucket] = prev * (1f - alpha) + sample * alpha;
        }

        private static void RecomputeTargetedDeltas(uint tick)
        {
            if (_lastDeltaCommitTick != 0u && unchecked(tick - _lastDeltaCommitTick) < RebalanceHoldTicks)
                return;

            float total = 0f;
            int top1 = -1;
            int top2 = -1;
            float top1Val = -1f;
            float top2Val = -1f;

            for (int i = 0; i < OptimizerCache.CosmeticBucketCount; i++)
            {
                float v = _bucketScoreEma[i];
                total += v;
                if (v > top1Val)
                {
                    top2 = top1;
                    top2Val = top1Val;
                    top1 = i;
                    top1Val = v;
                }
                else if (v > top2Val)
                {
                    top2 = i;
                    top2Val = v;
                }
            }

            if (total < 15f)
            {
                ClearDeltasIfActive();
                return;
            }

            bool heavy = OptimizerCache.AdaptiveStressHeavy;
            for (int i = 0; i < OptimizerCache.CosmeticBucketCount; i++)
            {
                float share = _bucketScoreEma[i] / total;
                if (i == top1 && share >= 0.22f)
                    _proposedDelta[i] = heavy ? 2 : 1;
                else if (i == top2 && share >= 0.24f)
                    _proposedDelta[i] = 1;
                else if (share < 0.11f)
                    _proposedDelta[i] = -1; // Shield cool/idle cosmetic bucket from unnecessary downgrade
                else
                    _proposedDelta[i] = 0;
            }

            bool changed = false;
            for (int i = 0; i < OptimizerCache.CosmeticBucketCount; i++)
            {
                if (OptimizerCache.TargetedBucketDelta[i] != _proposedDelta[i])
                {
                    OptimizerCache.TargetedBucketDelta[i] = _proposedDelta[i];
                    changed = true;
                }
            }

            if (changed)
            {
                _lastDeltaCommitTick = tick;
                OptimizerCache.BumpConfigRevision();
                OptimizerCache.RefreshHotCullFlags();
            }
        }

        private static void ClearDeltasIfActive()
        {
            bool any = false;
            for (int i = 0; i < OptimizerCache.CosmeticBucketCount; i++)
            {
                if (OptimizerCache.TargetedBucketDelta[i] != 0)
                {
                    OptimizerCache.TargetedBucketDelta[i] = 0;
                    any = true;
                }
            }

            if (any)
            {
                OptimizerCache.BumpConfigRevision();
                OptimizerCache.RefreshHotCullFlags();
            }
        }

        internal static string FormatHotspotsSummary()
        {
            if (!OptimizerCache.EnableTargetedThrottling && !Main.gameMenu)
                SampleBuckets();

            float total = 0f;
            for (int i = 0; i < OptimizerCache.CosmeticBucketCount; i++)
                total += _bucketScoreEma[i];

            var sb = new StringBuilder(220);
            sb.Append($"[UltraOptimizer Hotspots] FPS~{OptimizerCache.MeasuredFps:0} | Alloc~{OptimizerCache.MeasuredAllocMbPerSec:0.1}MB/s | Stress={OptimizerCache.AdaptiveStressLabel} | Targeted={(OptimizerCache.EnableTargetedThrottling ? "ON" : "OFF")} | ");
            for (int i = 0; i < OptimizerCache.CosmeticBucketCount; i++)
            {
                if (i > 0)
                    sb.Append(" | ");
                int pct = total > 1f ? (int)Math.Round((_bucketScoreEma[i] / total) * 100f) : 0;
                int delta = OptimizerCache.TargetedBucketDelta[i];
                string dStr = delta > 0 ? $"+{delta}" : (delta < 0 ? $"{delta}" : "0");
                sb.Append($"{BucketNames[i]}:{pct}%({dStr})");
            }
            return sb.ToString();
        }
    }
}
