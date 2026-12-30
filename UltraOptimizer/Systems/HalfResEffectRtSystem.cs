using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.Graphics.Capture;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Scoped Half-Resolution Full-Screen Effect Shader Optimizer (live, zero-reload):
    /// - Lazy-attaches an INNERMOST (priority: -500) hook on FilterManager.EndCapture ONLY when
    ///   OptimizerCache.UseHalfResModEffects is true (0 hooks on Flagship/PC, Vanilla, or
    ///   when tML Pocket Launcher's DRS / DecoupledWorldScale is already active).
    /// - Because priority -500 runs inside other mods' On_FilterManager.EndCapture hooks (priority 0),
    ///   mod hooks always receive native Main.screenTarget and finalTexture.
    /// - Verifies at least one filter in _activeFilters is actually visible and >= _priorityThreshold
    ///   (zero-alloc LinkedListNode walk) so faded/hidden filters never downsample the world.
    /// - Temporarily detaches FilterManager.OnPostDraw during the half-res pass and invokes it
    ///   AFTER upscaling back to finalTexture so mod post-draw overlays render at 100% native res.
    /// - Clears gd.Textures[0] after each SpriteBatch pass to avoid GLES3/ANGLE FBO feedback loops.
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
        private static bool _faulted;

        private static Func<FilterManager, LinkedList<Filter>> _getActiveFilters;
        private static Func<FilterManager, EffectPriority> _getPriorityThreshold;
        private static Func<FilterManager, Action> _getOnPostDraw;
        private static Action<FilterManager, Action> _setOnPostDraw;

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
                Type fmType = typeof(FilterManager);
                MethodInfo endCapture = fmType.GetMethod(
                    "EndCapture",
                    iFlags,
                    null,
                    new[] { typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(RenderTarget2D), typeof(Color) },
                    null);
                if (endCapture == null || endCapture.ReturnType != typeof(void))
                {
                    PatchHealthRegistry.RecordAutoDisabled("Core.HalfResEffects", "Terraria", "FilterManager.EndCapture not found", Mod);
                    return;
                }

                FieldInfo activeFiltersField = fmType.GetField("_activeFilters", iFlags);
                if (activeFiltersField != null && activeFiltersField.FieldType == typeof(LinkedList<Filter>))
                {
                    ParameterExpression pSelf = Expression.Parameter(fmType, "self");
                    _getActiveFilters = Expression.Lambda<Func<FilterManager, LinkedList<Filter>>>(
                        Expression.Field(pSelf, activeFiltersField), pSelf).Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                FieldInfo thresholdField = fmType.GetField("_priorityThreshold", iFlags);
                if (thresholdField != null && thresholdField.FieldType == typeof(EffectPriority))
                {
                    ParameterExpression pSelf = Expression.Parameter(fmType, "self");
                    _getPriorityThreshold = Expression.Lambda<Func<FilterManager, EffectPriority>>(
                        Expression.Field(pSelf, thresholdField), pSelf).Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                FieldInfo postDrawField = fmType.GetField("OnPostDraw", iFlags);
                if (postDrawField != null && postDrawField.FieldType == typeof(Action))
                {
                    ParameterExpression pSelf = Expression.Parameter(fmType, "self");
                    ParameterExpression pVal = Expression.Parameter(typeof(Action), "val");
                    _getOnPostDraw = Expression.Lambda<Func<FilterManager, Action>>(
                        Expression.Field(pSelf, postDrawField), pSelf).Compile(OptimizerCache.PreferInterpretedExpressions);
                    _setOnPostDraw = Expression.Lambda<Action<FilterManager, Action>>(
                        Expression.Assign(Expression.Field(pSelf, postDrawField), pVal), pSelf, pVal).Compile(OptimizerCache.PreferInterpretedExpressions);
                }

                // Priority -500 (innermost): other mods' EndCapture hooks (priority 0) see native screenTarget/finalTexture
                var order = new DetourConfig("UltraOptimizer.HalfResEffects", priority: -500);
                _endCaptureHook = new Hook(endCapture, (HookEndCapture)OnFilterManagerEndCapture, order);
                PatchHealthRegistry.RecordActive("Core.HalfResEffects", "Terraria", 1);
                Mod.Logger.Info("HalfResEffectRt: FilterManager.EndCapture scoped scaled shader pass ready (75%/50% on visible filters).");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"HalfResEffectRt hook skipped: {ex.Message}");
                PatchHealthRegistry.RecordAutoDisabled("Core.HalfResEffects", "Terraria", ex.Message, Mod);
                _endCaptureHook = null;
            }
        }

        private static bool HasVisibleActiveFilter(FilterManager self)
        {
            if (!self.HasActiveFilter())
                return false;

            if (_getActiveFilters == null)
                return false;

            LinkedList<Filter> list = _getActiveFilters(self);
            if (list == null || list.Count == 0)
                return false;

            EffectPriority threshold = _getPriorityThreshold != null ? _getPriorityThreshold(self) : EffectPriority.VeryLow;
            bool anyVisible = false;
            for (LinkedListNode<Filter> node = list.First; node != null; node = node.Next)
            {
                Filter f = node.Value;
                if (f == null || f.Priority < threshold || !f.IsVisible())
                    continue;

                // Bail out to native resolution if any active filter uses a custom modded ScreenShaderData
                // subclass (e.g. Calamity / Infernum / Luminance boss filters that rely on exact full-res
                // uScreenResolution coordinates, which otherwise clip or show left-edge artifacts).
                var shader = f.GetShader();
                if (shader == null || shader.GetType() != typeof(Terraria.Graphics.Shaders.ScreenShaderData))
                    return false;

                anyVisible = true;
            }
            return anyVisible;
        }

        private static void OnFilterManagerEndCapture(
            OrigEndCapture orig,
            FilterManager self,
            RenderTarget2D finalTexture,
            RenderTarget2D screenTarget1,
            RenderTarget2D screenTarget2,
            Color clearColor)
        {
            if (_faulted ||
                _inHalfResPass ||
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

            // Preserve native resolution during Camera Mode captures, inverted gravity, or when no safe filter is visible
            CaptureManager cap = CaptureManager.Instance;
            Player lp = Main.LocalPlayer;
            if ((cap != null && cap.IsCapturing) ||
                (lp != null && lp.gravDir == -1f) ||
                !HasVisibleActiveFilter(self))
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
            if (gd == null || gd.IsDisposed || gd.GraphicsDeviceStatus != GraphicsDeviceStatus.Normal || sb == null)
            {
                orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
                return;
            }

            EffectResolutionScaleMode scaleMode = OptimizerCache.EffectiveEffectResolutionScale;
            int targetW = scaleMode == EffectResolutionScaleMode.ThreeQuarter
                ? Math.Max(64, (srcW * 3) / 4)
                : Math.Max(64, srcW / 2);
            int targetH = scaleMode == EffectResolutionScaleMode.ThreeQuarter
                ? Math.Max(64, (srcH * 3) / 4)
                : Math.Max(64, srcH / 2);
            if (!EnsureHalfTargets(gd, targetW, targetH))
            {
                orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
                return;
            }

            _inHalfResPass = true;
            _lastUsedTick = Main.GameUpdateCount;

            // Detach OnPostDraw during the half-res pass so mod post-draw overlays render at 100% native res on finalTexture
            Action savedPostDraw = null;
            bool detachedPostDraw = false;
            bool succeeded = false;
            bool sbActive = false;
            bool origCalled = false;
            bool origReturned = false;
            bool fallbackToOrig = false;
            try
            {
                if (_getOnPostDraw != null && _setOnPostDraw != null)
                {
                    savedPostDraw = _getOnPostDraw(self);
                    if (savedPostDraw != null)
                    {
                        _setOnPostDraw(self, null);
                        detachedPostDraw = true;
                    }
                }

                // 1. Bilinear downsample Main.screenTarget -> _halfRt1 (4x fewer pixels for fragment shaders)
                gd.SetRenderTarget(_halfRt1);
                gd.Clear(Color.Transparent);
                sb.Begin(
                    SpriteSortMode.Immediate,
                    BlendState.Opaque,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    RasterizerState.CullNone);
                sbActive = true;
                sb.Draw(screenTarget1, new Rectangle(0, 0, _halfW, _halfH), Color.White);
                sb.End();
                sbActive = false;
                gd.Textures[0] = null;

                // 2. Run the FilterManager shader chain at half resolution into _halfOut
                origCalled = true;
                orig(self, _halfOut, _halfRt1, _halfRt2, clearColor);
                origReturned = true;

                // 3. Smoothly bilinear-upscale _halfOut -> finalTexture (backbuffer or target) before UI & OnPostDraw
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
                sbActive = true;
                sb.Draw(_halfOut, new Rectangle(0, 0, outW, outH), Color.White);
                sb.End();
                sbActive = false;
                // Unbind _halfOut from Textures[0] so GLES3/ANGLE never sees an FBO-texture feedback loop next frame
                gd.Textures[0] = null;

                unchecked { _halfResFramesCount++; }
                succeeded = true;
            }
            catch (Exception ex)
            {
                if (sbActive)
                {
                    try { sb.End(); } catch { }
                    sbActive = false;
                }
                try { gd.Textures[0] = null; } catch { }
                try { gd.SetRenderTarget(finalTexture); } catch { }

                // Never swallow exceptions thrown by orig itself, and never double-invoke orig after it ran
                if (origCalled && !origReturned)
                    throw;

                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Core.HalfResEffects", "Terraria", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                DisposeHalfTargets();
                fallbackToOrig = !origCalled;
            }
            finally
            {
                if (detachedPostDraw)
                {
                    try { _setOnPostDraw(self, savedPostDraw); } catch { }
                }
                _inHalfResPass = false;
            }

            if (fallbackToOrig)
            {
                orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
                return;
            }

            // Invoke deferred OnPostDraw now that finalTexture (native resolution) is active
            if (succeeded && savedPostDraw != null)
            {
                savedPostDraw();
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
            _getActiveFilters = null;
            _getPriorityThreshold = null;
            _getOnPostDraw = null;
            _setOnPostDraw = null;
            _attachAttempted = false;
            _inHalfResPass = false;
            _faulted = false;
            _lastUsedTick = 0u;
            _halfResFramesCount = 0u;
            DisposeHalfTargets();
        }
    }
}
