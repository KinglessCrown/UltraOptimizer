using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Terraria;
using Terraria.ModLoader;
using Terraria.UI;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Eliminates redundant high-FPS UI layer-list rebuilds between 60 Hz simulation ticks:
    /// - True load-time yield: registers ZERO hooks when PerformanceFixes or HighFPSSupport is loaded.
    /// - Layer-list per tick (ON by default solo): skips rebuilding _gameInterfaceLayers on sub-tick frames.
    /// </summary>
    public class InterfacePaceSystem : ModSystem
    {
        private static Func<Main, List<GameInterfaceLayer>> _getInterfaceLayers;
        private static uint _lastLayerTick = uint.MaxValue;
        private static int _lastUiStateMask = -1;
        private static int _lastScreenW;
        private static int _lastScreenH;
        private static int _lastUiScaleBits;

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (OptimizerCache.ShouldYieldUiHooks)
            {
                var partners = new List<string>(3);
                if (OptimizerCache.AutoYieldToOtherOptimizers && OptimizerCache.HasPerformanceFixes)
                    partners.Add("PerformanceFixes");
                if (OptimizerCache.AutoYieldToOtherOptimizers && OptimizerCache.HasHighFpsSupport)
                    partners.Add("HighFPSSupport");
                if (OptimizerCache.ShouldYieldMobilePerfUi)
                {
                    OptimizerCache.RecordMobilePerfAbort("UiLayerCache");
                    partners.Add("MobilePerfSuite (InterfaceListPerTick)");
                }
                string partner = partners.Count > 0 ? string.Join(" + ", partners) : "companion optimizer";
                Mod.Logger.Info($"InterfacePace: yielded to {partner} at load time (0 UI hooks registered).");
                return;
            }

            if (OptimizerCache.CacheInterfaceLayerListPerTick)
                AttachSetupLayersHook();
        }

        public override void OnWorldLoad()
        {
            if (Main.dedServ)
                return;

            InvalidateAll();
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            InvalidateAll();
        }

        public override void Unload()
        {
            InvalidateAll();
            _getInterfaceLayers = null;
        }

        private void AttachSetupLayersHook()
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                FieldInfo layersField = typeof(Main).GetField("_gameInterfaceLayers", flags);
                MethodInfo setupMethod = typeof(Main).GetMethod("SetupDrawInterfaceLayers", flags, null, Type.EmptyTypes, null);

                if (layersField == null || setupMethod == null)
                    return;

                ParameterExpression mainParam = Expression.Parameter(typeof(Main), "m");
                _getInterfaceLayers = Expression.Lambda<Func<Main, List<GameInterfaceLayer>>>(
                    Expression.Field(mainParam, layersField), mainParam).Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(setupMethod, (Action<Action<Main>, Main>)OnSetupDrawInterfaceLayers);
                Mod.Logger.Info("InterfacePace: 60Hz interface layer-list caching active.");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"InterfacePace layer-list hook skipped: {ex.Message}");
            }
        }

        private static void OnSetupDrawInterfaceLayers(Action<Main> orig, Main self)
        {
            if (!OptimizerCache.ConfigLoaded ||
                !OptimizerCache.CacheInterfaceLayerListPerTick ||
                Main.gameMenu ||
                Main.gamePaused ||
                _getInterfaceLayers == null)
            {
                _lastLayerTick = uint.MaxValue;
                orig(self);
                return;
            }

            List<GameInterfaceLayer> existing = _getInterfaceLayers(self);
            int stateMask = ComputeUiStateMask();
            int scaleBits = BitConverter.SingleToInt32Bits(Main.UIScale);
            uint tick = Main.GameUpdateCount;

            if (existing != null &&
                existing.Count > 0 &&
                tick == _lastLayerTick &&
                stateMask == _lastUiStateMask &&
                Main.screenWidth == _lastScreenW &&
                Main.screenHeight == _lastScreenH &&
                scaleBits == _lastUiScaleBits)
            {
                return;
            }

            orig(self);

            _lastLayerTick = tick;
            _lastUiStateMask = stateMask;
            _lastScreenW = Main.screenWidth;
            _lastScreenH = Main.screenHeight;
            _lastUiScaleBits = scaleBits;
        }

        private static int ComputeUiStateMask()
        {
            int mask = 0;
            if (Main.gamePaused) mask |= 1 << 0;
            if (Main.playerInventory) mask |= 1 << 1;
            if (Main.ingameOptionsWindow) mask |= 1 << 2;
            if (Main.inFancyUI) mask |= 1 << 3;
            if (Main.drawingPlayerChat) mask |= 1 << 4;
            if (Main.mapFullscreen) mask |= 1 << 5;
            if (Main.editSign) mask |= 1 << 6;
            if (Main.editChest) mask |= 1 << 7;
            if (Main.hideUI) mask |= 1 << 8;
            if (!string.IsNullOrEmpty(Main.npcChatText)) mask |= 1 << 9;
            if (Main.mouseItem != null && !Main.mouseItem.IsAir) mask |= 1 << 10;
            return mask;
        }

        private static void InvalidateAll()
        {
            _lastLayerTick = uint.MaxValue;
            _lastUiStateMask = -1;
        }
    }
}
