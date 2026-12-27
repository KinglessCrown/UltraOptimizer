using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Scoped Half-Resolution Full-Screen Effect Shader Optimizer (live, zero-reload):
    /// - Lazy-attaches a priority-850 hook on FilterManager.EndCapture ONLY when
    ///   OptimizerCache.UseHalfResModEffects is true (0 hooks on Flagship/PC, Vanilla, or
    ///   when tML Pocket Launcher's DRS / DecoupledWorldScale is already active).
    /// - When one or more full-screen Filters.Scene shaders are active (e.g. Calamity/Infernum
    ///   boss filters, biome/pillar shaders, bloom/distortion passes), downsamples Main.screenTarget
    ///   into a 50% x 50% target (4x fewer pixels shaded), executes the filter shader chain at half
    ///   resolution, and smoothly bilinear-stretches the result back onto finalTexture before UI draws.
    /// - Non-shader frames, custom offscreen captures (screenTarget1 != Main.screenTarget), and
    ///   inverted-gravity frames pass straight through at 100% native resolution.
    /// - HUD, text, menus, and boss bars always draw after EndCapture at 100% native sharpness.
    /// - Automatically releases half-res RTs after idle timeout or on Unload().
    /// </summary>
    public class HalfResEffectRtSystem : ModSystem
    {
        private delegate void OrigEndCapture(
            FilterManager self,
            RenderTarget2D finalTexture,
            RenderTarget2D screenTarget1,
            RenderTarget2D screenTarget2,
            Color clearColor);

        private delegate void HookEndCapture(
            OrigEndCapture orig,
            FilterManager self,
            RenderTarget2D finalTexture,
            RenderTarget2D screenTarget1,
            RenderTarget2D screenTarget2,
            Color clearColor);

        private const uint IdleReleaseTicks = 300u; // Release half-res RTs after 5s without active filters

        private static Hook _endCaptureHook;
        private static bool _attachAttempted;
        private static bool _inHalfResPass;

        private static RenderTarget2D _halfRt1;
        private static RenderTarget2D _halfRt2;
        private static RenderTarget2D _halfOut;
        private static int _halfW;
        private static int _halfH;
        private static uint _lastUsedTick;
        private static uint _halfResFramesCount;

        internal static bool HookAttached => _endCaptureHook != null;
        internal static uint HalfResFramesRendered => _halfResFramesCount;

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded || Main.gameMenu)
                return;

            bool wantHalf = OptimizerCache.UseHalfResModEffects;
            if (wantHalf && !_attachAttempted)
            {
                TryAttachEndCaptureHook();
            }

            if (_halfRt1 != null &&
                (!wantHalf || unchecked(Main.GameUpdateCount - _lastUsedTick) > IdleReleaseTicks))
            {
                DisposeHalfTargets();
            }
        }

        private void TryAttachEndCaptureHook()
        {
            if (_attachAttempted || Main.dedServ)
                return;

            _attachAttempted = true;
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                MethodInfo endCapture = typeof(FilterManager).GetMethod(
                    "EndCapture",
                    iFlags,
                    null,
                    new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) },
                    null);
                if (endCapture == null || endCapture.ReturnType != typeof(void))
                    return;

                var order = new DetourConfig("UltraOptimizer.HalfResEffects", priority: 850);
                _endCaptureHook = new Hook(endCapture, (HookEndCapture)OnFilterManagerEndCapture, order);
                Mod.Logger.Info("HalfResEffectRt: FilterManager.EndCapture scoped half-res shader pass ready (50% scale on active filters).");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"HalfResEffectRt hook skipped: {ex.Message}");
                _endCaptureHook = null;
            }
        }

        private static void OnFilterManagerEndCapture(
            OrigEndCapture orig,
            FilterManager self,
            RenderTarget2D finalTexture,
            RenderTarget2D screenTarget1,
            RenderTarget2D screenTarget2,
            Color clearColor)
        {
            if (_inHalfResPass ||
                Main.dedServ ||
                Main.gameMenu ||
                !OptimizerCache.ConfigLoaded ||
                !OptimizerCache.UseHalfResModEffects ||
                self == null ||
                screenTarget1 == null ||
                screenTarget1.IsDisposed ||
                screenTarget1.IsContentLost ||
                !ReferenceEquals(screenTarget1, Main.screenTarget))
            {
                orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
                return;
            }

            // Preserve native resolution on frames with no active fullscreen filter or inverted gravity
            Player lp = Main.LocalPlayer;
            if ((lp != null && lp.gravDir == -1f) || !self.HasActiveFilter())
            {
                orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
                return;
            }

            int srcW = screenTarget1.Width;
            int srcH = screenTarget1.Height;
            if (srcW < 320 || srcH < 180)
            {
                orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
                return;
            }

            GraphicsDevice gd = Main.instance?.GraphicsDevice;
            SpriteBatch sb = Main.spriteBatch;
            if (gd == null || gd.IsDisposed || sb == null)
            {
                orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
                return;
            }

            int targetW = Math.Max(64, srcW / 2);
            int targetH = Math.Max(64, srcH / 2);
            if (!EnsureHalfTargets(gd, targetW, targetH))
            {
                orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
                return;
            }

            _inHalfResPass = true;
            _lastUsedTick = Main.GameUpdateCount;
            try
            {
                // 1. Bilinear downsample Main.screenTarget -> _halfRt1 (4x fewer pixels for fragment shaders)
                gd.SetRenderTarget(_halfRt1);
                gd.Clear(Color.Transparent);
                sb.Begin(
                    SpriteSortMode.Immediate,
                    BlendState.Opaque,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    RasterizerState.CullNone);
                sb.Draw(screenTarget1, new Rectangle(0, 0, _halfW, _halfH), Color.White);
                sb.End();

                // 2. Run the full FilterManager shader chain at half resolution into _halfOut
                orig(self, _halfOut, _halfRt1, _halfRt2, clearColor);

                // 3. Smoothly bilinear-upscale _halfOut -> finalTexture (backbuffer or target) before UI draws
                gd.SetRenderTarget(finalTexture);
                int outW = finalTexture != null ? finalTexture.Width : gd.PresentationParameters.BackBufferWidth;
                int outH = finalTexture != null ? finalTexture.Height : gd.PresentationParameters.BackBufferHeight;
                if (outW <= 0) outW = srcW;
                if (outH <= 0) outH = srcH;

                gd.Clear(clearColor);
                sb.Begin(
                    SpriteSortMode.Immediate,
                    BlendState.Opaque,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    RasterizerState.CullNone);
                sb.Draw(_halfOut, new Rectangle(0, 0, outW, outH), Color.White);
                sb.End();

                unchecked { _halfResFramesCount++; }
            }
            catch
            {
                try { sb.End(); } catch { }
                try { gd.SetRenderTarget(finalTexture); } catch { }
                orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
            }
            finally
            {
                _inHalfResPass = false;
            }
        }

        private static bool EnsureHalfTargets(GraphicsDevice gd, int w, int h)
        {
            if (_halfRt1 != null && !_halfRt1.IsDisposed && !_halfRt1.IsContentLost &&
                _halfRt2 != null && !_halfRt2.IsDisposed && !_halfRt2.IsContentLost &&
                _halfOut != null && !_halfOut.IsDisposed && !_halfOut.IsContentLost &&
                _halfW == w && _halfH == h)
            {
                return true;
            }

            DisposeHalfTargets();
            try
            {
                _halfRt1 = new RenderTarget2D(gd, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
                _halfRt2 = new RenderTarget2D(gd, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
                _halfOut = new RenderTarget2D(gd, w, h, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
                _halfW = w;
                _halfH = h;
                return true;
            }
            catch
            {
                DisposeHalfTargets();
                return false;
            }
        }

        private static void DisposeHalfTargets()
        {
            RenderTarget2D r1 = _halfRt1;
            RenderTarget2D r2 = _halfRt2;
            RenderTarget2D ro = _halfOut;
            _halfRt1 = null;
            _halfRt2 = null;
            _halfOut = null;
            _halfW = 0;
            _halfH = 0;

            if (r1 == null && r2 == null && ro == null)
                return;

            if (Program.IsMainThread)
            {
                try { r1?.Dispose(); } catch { }
                try { r2?.Dispose(); } catch { }
                try { ro?.Dispose(); } catch { }
            }
            else if (!Main.dedServ)
            {
                try
                {
                    Main.QueueMainThreadAction(() =>
                    {
                        try { r1?.Dispose(); } catch { }
                        try { r2?.Dispose(); } catch { }
                        try { ro?.Dispose(); } catch { }
                    });
                }
                catch { }
            }
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;
            DisposeHalfTargets();
        }

        public override void Unload()
        {
            if (_endCaptureHook != null)
            {
                try { _endCaptureHook.Dispose(); } catch { }
                _endCaptureHook = null;
            }
            _attachAttempted = false;
            _inHalfResPass = false;
            _lastUsedTick = 0u;
            _halfResFramesCount = 0u;
            DisposeHalfTargets();
        }
    }
}
