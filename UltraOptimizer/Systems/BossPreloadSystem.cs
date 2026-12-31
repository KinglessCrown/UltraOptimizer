using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.Graphics.Shaders;
using Terraria.ID;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Budgeted Boss Asset &amp; Shader Preloader (zero MonoMod hooks, &lt;= 1.2 ms/tick):
    /// 1) Proactively warms boss textures &amp; shaders when holding a boss-summon item
    ///    (ItemID.Sets.SortingPriorityBossSpawns >= 0) or on the first tick a boss spawns.
    /// 2) Requests unloaded TextureAssets.Npc / TextureAssets.Projectile via non-blocking
    ///    AssetRequestMode.AsyncLoad (never stalls the main thread with ImmediateLoad).
    /// 3) Optionally warms boss MiscShaderData Effect passes onto a tiny 4x4 scratch RT
    ///    with strict PF-11/PF-24 state restore (auto-yielded when MobilePerfSuite's
    ///    ShaderWarmupPatch is active).
    /// </summary>
    public class BossPreloadSystem : ModSystem
    {
        private const int MaxTextureRequestsPerTick = 8;
        private const double MaxFrameBudgetMs = 1.2;

        private struct TexPreloadEntry
        {
            public string Path;
            public Asset<Texture2D> Asset;
            public bool IsModded;
        }

        private static readonly Dictionary<string, int[]> _modBossProjTypes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, Effect[]> _modEffects = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<int> _preloadedBossNpcTypes = new();
        private static readonly HashSet<string> _preloadedModNamespaces = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<int> _preloadedSummonItemTypes = new();
        private static readonly HashSet<Effect> _warmedEffects = new();

        private static readonly Queue<TexPreloadEntry> _texQueue = new(128);
        private static readonly Queue<Effect> _effectQueue = new(32);

        private static RenderTarget2D _warmupRt;
        private static int _shaderWarmupDeferCount;
        private static int _lastPreloadedTexturesCount;
        private static int _lastWarmedShadersCount;

        internal static int PreloadedTexturesCount => _lastPreloadedTexturesCount;
        internal static int WarmedShadersCount => _lastWarmedShadersCount;

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            BuildBossAssetIndex();
        }

        private static void BuildBossAssetIndex()
        {
            _modBossProjTypes.Clear();
            _modEffects.Clear();

            var projByMod = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            int projCount = ProjectileLoader.ProjectileCount;
            for (int type = ProjectileID.Count; type < projCount; type++)
            {
                ModProjectile mp = ProjectileLoader.GetProjectile(type);
                if (mp?.Mod == null)
                    continue;

                string ns = mp.GetType().Namespace ?? string.Empty;
                string name = mp.Name ?? string.Empty;
                // Index projectiles from Boss/NPC namespaces or with Boss tokens so preloading stays focused
                bool isBossProj =
                    ns.Contains("Boss", StringComparison.OrdinalIgnoreCase) ||
                    ns.Contains("NPCs", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Boss", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Deathray", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Laser", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Telegraph", StringComparison.OrdinalIgnoreCase);
                if (!isBossProj)
                    continue;

                string modName = mp.Mod.Name;
                if (!projByMod.TryGetValue(modName, out List<int> list))
                {
                    list = new List<int>(64);
                    projByMod[modName] = list;
                }
                if (list.Count < 160)
                    list.Add(type);
            }

            foreach (KeyValuePair<string, List<int>> kv in projByMod)
                _modBossProjTypes[kv.Key] = kv.Value.ToArray();

            // Index MiscShaderData Effects grouped by "ModName:" prefix
            try
            {
                if (GameShaders.Misc != null && GameShaders.Misc.Count > 0)
                {
                    var fxByMod = new Dictionary<string, List<Effect>>(StringComparer.OrdinalIgnoreCase);
                    foreach (KeyValuePair<string, MiscShaderData> kv in GameShaders.Misc)
                    {
                        string key = kv.Key;
                        if (string.IsNullOrEmpty(key))
                            continue;
                        int colon = key.IndexOf(':');
                        if (colon <= 0)
                            continue;

                        Effect eff = kv.Value?.Shader;
                        if (eff == null || eff.IsDisposed)
                            continue;

                        string modName = key.Substring(0, colon);
                        if (!fxByMod.TryGetValue(modName, out List<Effect> fxList))
                        {
                            fxList = new List<Effect>(16);
                            fxByMod[modName] = fxList;
                        }
                        if (fxList.Count < 32 && !fxList.Contains(eff))
                            fxList.Add(eff);
                    }

                    foreach (KeyValuePair<string, List<Effect>> kv in fxByMod)
                        _modEffects[kv.Key] = kv.Value.ToArray();
                }
            }
            catch { }
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded || Main.gameMenu || !OptimizerCache.PreloadBossAssets)
                return;

            uint tick = Main.GameUpdateCount;

            // 1. Drain budgeted preload queues (<= 1.2 ms/tick)
            if (_texQueue.Count > 0 || _effectQueue.Count > 0)
            {
                DrainPreloadQueues(tick);
            }

            // 2. Boss-spawn detection (15-tick cadence while a boss is active)
            if (OptimizerCache.AnyBossAlive && (tick % 15u) == 4u)
            {
                ScanActiveBossesForPreload();
            }

            // 3. Proactive summon-item detection (30-tick cadence while calm)
            if (!OptimizerCache.AnyBossAlive && (tick % 30u) == 11u)
            {
                CheckHeldBossSummonItem();
            }
        }

        private static void CheckHeldBossSummonItem()
        {
            Player lp = Main.LocalPlayer;
            if (lp == null || !lp.active)
                return;

            Item held = lp.HeldItem;
            if (held == null || held.IsAir)
                return;

            int type = held.type;
            if (_preloadedSummonItemTypes.Contains(type))
                return;

            int[] bossSort = ItemID.Sets.SortingPriorityBossSpawns;
            if ((uint)type >= (uint)bossSort.Length || bossSort[type] < 0)
                return;

            _preloadedSummonItemTypes.Add(type);
            ModItem mi = held.ModItem;
            if (mi?.Mod != null)
                EnqueueModBossAssets(mi.Mod.Name);
        }

        private static void ScanActiveBossesForPreload()
        {
            NPC[] npcs = Main.npc;
            if (npcs == null)
                return;

            int activeCount = EntityCensusSystem.GetActiveNpcSlots(out int[] slots);
            bool[] countedAsBoss = NPCID.Sets.ShouldBeCountedAsBoss;
            for (int k = 0; k < activeCount; k++)
            {
                int slot = slots[k];
                if ((uint)slot >= (uint)npcs.Length)
                    continue;

                NPC npc = npcs[slot];
                if (npc == null || !npc.active)
                    continue;

                bool isBoss = npc.boss || ((uint)npc.type < (uint)countedAsBoss.Length && countedAsBoss[npc.type]);
                if (!isBoss)
                    continue;

                if (_preloadedBossNpcTypes.Add(npc.type))
                {
                    EnqueueNpcTexture(npc);
                    ModNPC modNpc = npc.ModNPC;
                    if (modNpc?.Mod != null)
                        EnqueueModBossAssets(modNpc.Mod.Name);
                }
            }
        }

        private static void EnqueueNpcTexture(NPC npc)
        {
            int npcType = npc.type;
            Asset<Texture2D>[] npcTex = TextureAssets.Npc;
            if (npcTex == null || (uint)npcType >= (uint)npcTex.Length)
                return;

            Asset<Texture2D> asset = npcTex[npcType];
            if (asset == null || asset.IsLoaded || asset.State != AssetState.NotLoaded)
                return;

            ModNPC modNpc = npc.ModNPC;
            if (modNpc != null && !string.IsNullOrEmpty(modNpc.Texture))
            {
                _texQueue.Enqueue(new TexPreloadEntry { Path = modNpc.Texture, Asset = asset, IsModded = true });
            }
            else if (!string.IsNullOrEmpty(asset.Name))
            {
                _texQueue.Enqueue(new TexPreloadEntry { Path = asset.Name, Asset = asset, IsModded = false });
            }
        }

        private static void EnqueueModBossAssets(string modName)
        {
            if (string.IsNullOrEmpty(modName) || !_preloadedModNamespaces.Add(modName))
                return;

            if (_modBossProjTypes.TryGetValue(modName, out int[] projTypes))
            {
                Asset<Texture2D>[] projTex = TextureAssets.Projectile;
                if (projTex != null)
                {
                    for (int i = 0; i < projTypes.Length; i++)
                    {
                        int pt = projTypes[i];
                        if ((uint)pt < (uint)projTex.Length)
                        {
                            Asset<Texture2D> a = projTex[pt];
                            if (a != null && !a.IsLoaded && a.State == AssetState.NotLoaded)
                            {
                                ModProjectile mp = ProjectileLoader.GetProjectile(pt);
                                if (mp != null && !string.IsNullOrEmpty(mp.Texture))
                                    _texQueue.Enqueue(new TexPreloadEntry { Path = mp.Texture, Asset = a, IsModded = true });
                            }
                        }
                    }
                }
            }

            // Yield shader warmup when MobilePerfSuite or PerformanceFixes is active (respects YieldToPerformanceFixes)
            if (!OptimizerCache.ShouldCooperateWithMobilePerf &&
                !OptimizerCache.ShouldYieldToPF &&
                _modEffects.TryGetValue(modName, out Effect[] effects))
            {
                for (int i = 0; i < effects.Length; i++)
                {
                    Effect eff = effects[i];
                    if (eff != null && !eff.IsDisposed && _warmedEffects.Add(eff))
                        _effectQueue.Enqueue(eff);
                }
            }
        }

        private static void DrainPreloadQueues(uint tick)
        {
            long startTs = Stopwatch.GetTimestamp();
            double freqMs = Stopwatch.Frequency / 1000.0;

            // Async texture requests (non-blocking background I/O)
            int requested = 0;
            while (_texQueue.Count > 0 && requested < MaxTextureRequestsPerTick)
            {
                TexPreloadEntry entry = _texQueue.Dequeue();
                if (entry.Asset != null && !entry.Asset.IsLoaded && entry.Asset.State == AssetState.NotLoaded && !string.IsNullOrEmpty(entry.Path))
                {
                    try
                    {
                        if (entry.IsModded)
                        {
                            if (ModContent.HasAsset(entry.Path))
                            {
                                ModContent.Request<Texture2D>(entry.Path, AssetRequestMode.AsyncLoad);
                                _lastPreloadedTexturesCount++;
                                requested++;
                            }
                        }
                        else
                        {
                            Main.Assets.Request<Texture2D>(entry.Path, AssetRequestMode.AsyncLoad);
                            _lastPreloadedTexturesCount++;
                            requested++;
                        }
                    }
                    catch { }
                }

                if ((Stopwatch.GetTimestamp() - startTs) / freqMs >= MaxFrameBudgetMs)
                    return;
            }

            // Budgeted shader warmup (max 1 effect every 2 ticks, standalone only)
            if (_effectQueue.Count > 0 && (tick & 1u) == 0u &&
                !OptimizerCache.ShouldCooperateWithMobilePerf &&
                !OptimizerCache.ShouldYieldToPF)
            {
                if ((Stopwatch.GetTimestamp() - startTs) / freqMs < MaxFrameBudgetMs)
                {
                    Effect eff = _effectQueue.Dequeue();
                    TryWarmSingleEffectSafe(eff);
                }
            }

            if (_effectQueue.Count == 0 && _warmupRt != null)
            {
                // Release the 4x4 warmup RT once all queued shaders are warmed
                DisposeWarmupRt();
            }
        }

        private static void TryWarmSingleEffectSafe(Effect effect)
        {
            if (effect == null || effect.IsDisposed)
                return;

            Main inst = Main.instance;
            GraphicsDevice gd = inst?.GraphicsDevice;
            if (inst == null || !inst.IsActive || gd == null || gd.IsDisposed || gd.GraphicsDeviceStatus != GraphicsDeviceStatus.Normal)
                return;

            // PF-11 guard: never interrupt an active offscreen RenderTarget binding (capped to prevent infinite re-enqueue)
            RenderTargetBinding[] prevTargets = gd.GetRenderTargets();
            if (prevTargets != null && prevTargets.Length > 0)
            {
                if (++_shaderWarmupDeferCount <= 20)
                {
                    _effectQueue.Enqueue(effect);
                }
                else
                {
                    _effectQueue.Clear();
                    _shaderWarmupDeferCount = 0;
                    DisposeWarmupRt();
                }
                return;
            }
            _shaderWarmupDeferCount = 0;

            if (_warmupRt == null || _warmupRt.IsDisposed)
            {
                try
                {
                    _warmupRt = new RenderTarget2D(gd, 4, 4, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
                }
                catch
                {
                    _warmupRt = null;
                    return;
                }
            }

            EffectTechnique prevTechnique = effect.CurrentTechnique;
            try
            {
                gd.SetRenderTarget(_warmupRt);
                EffectTechniqueCollection techniques = effect.Techniques;
                if (techniques != null)
                {
                    for (int t = 0; t < techniques.Count; t++)
                    {
                        EffectTechnique tech = techniques[t];
                        if (tech == null)
                            continue;

                        // PF-24 guard: always switch CurrentTechnique before calling pass.Apply()
                        if (!ReferenceEquals(effect.CurrentTechnique, tech))
                            effect.CurrentTechnique = tech;

                        EffectPassCollection passes = tech.Passes;
                        if (passes == null)
                            continue;
                        for (int p = 0; p < passes.Count; p++)
                        {
                            try { passes[p]?.Apply(); } catch { }
                        }
                    }
                }
                _lastWarmedShadersCount++;
            }
            catch { }
            finally
            {
                try
                {
                    if (prevTechnique != null && !effect.IsDisposed && !ReferenceEquals(effect.CurrentTechnique, prevTechnique))
                        effect.CurrentTechnique = prevTechnique;
                }
                catch { }
                try { gd.SetRenderTarget(null); } catch { }
            }
        }

        private static void DisposeWarmupRt()
        {
            RenderTarget2D rt = _warmupRt;
            _warmupRt = null;
            if (rt == null)
                return;

            if (Program.IsMainThread)
            {
                try { rt.Dispose(); } catch { }
            }
            else if (!Main.dedServ)
            {
                try { Main.QueueMainThreadAction(() => { try { rt.Dispose(); } catch { } }); } catch { }
            }
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;
            _texQueue.Clear();
            _effectQueue.Clear();
            _shaderWarmupDeferCount = 0;
            _preloadedBossNpcTypes.Clear();
            _preloadedModNamespaces.Clear();
            _preloadedSummonItemTypes.Clear();
            DisposeWarmupRt();
        }

        public override void Unload()
        {
            _texQueue.Clear();
            _effectQueue.Clear();
            _shaderWarmupDeferCount = 0;
            _modBossProjTypes.Clear();
            _modEffects.Clear();
            _preloadedBossNpcTypes.Clear();
            _preloadedModNamespaces.Clear();
            _preloadedSummonItemTypes.Clear();
            _warmedEffects.Clear();
            _lastPreloadedTexturesCount = 0;
            _lastWarmedShadersCount = 0;
            DisposeWarmupRt();
        }
    }
}
