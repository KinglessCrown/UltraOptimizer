---
trigger: model_decision
description: "Apply when editing FargoSoulsOptimizerSystem, EntityCullGlobals, DrawAndOverdrawSystem, shaders, render targets, or Android/GLES3/ANGLE compatibility code."
---

# Fargo's Souls v2.0 & Mobile GLES3 Rendering Rules

## Fargo's Souls v2.0 (`FargowiltasSouls.dll`)
- **Direct-Draw `RenderTrail` (`FargoSoulsOptimizerSystem.cs`):**
  - Always pass `RasterizerState.CullNone` and `DepthStencilState.None` explicitly to `Daybreak`'s `SanePrimitiveRenderer.DrawMesh`. Passing `null` falls back to `DepthStencilState.Default`, which clips/corrupts beams on Android GLES3 when `TML_GLES_DISCARD_DEPTH=1`.
  - Keep the `_fargoOffscreenRtDepth` fallback guards on `EridanusDeathrayRenderer.PrepareDeathrayTarget(GameTime)` and `FlameFieldRenderer.PrepareTarget(GameTime)`, plus the `Main.LocalPlayer.gravDir == -1f` fallback, so offscreen targets and inverted-gravity frames use vanilla RT trails.
  - Use explicit `get_Item`/`set_Item` calls for `SamplerStateCollection` (never indexer expression assignment) and null-check `prevSampler` before restoring.
  - Keep zoom-aware AABB viewport culling so zoomed-out or screen-crossing beams are never culled.
- **Particle & Metaball Safety:**
  - Always call `IPooledParticle.RestInPool()` when rejecting pooled Fargo particles in `GlobalParticleSystem.AddParticleToSystem` to prevent pool leaks.
  - Never stride-drop `HallowEnchantBarrierParticle`, `ScreamParticle`, or `BroadswordSlashParticle`.

## Projectile Culling & PostDraw Skip (`EntityCullGlobals.cs` / `DrawAndOverdrawSystem.cs`)
- Use the permanent golden-ratio `StableSlotRank[whoAmI]` table (`0..1023`) for density capping -- never use `seenIndex`-based Bresenham thinning (causes 30 Hz opacity strobing when projectiles spawn/despawn).
- Always advance `_projDrawFrameId` unconditionally in `ModifyTransformMatrix` so `_projSkippedFrame` never goes stale when Adaptive FPS recovers to `FULL(0)`.
- Protect close-range hostile threats (`<= 320 px`) and all beams/lasers/telegraphs from `BossProjectileFxCap`.

## FrameSkip & Slow-Mo Rule
- Never auto-switch `Main.FrameSkipMode` from `On` to `Subtle` by default -- `Subtle` slows simulation speed below 60 FPS (causing slow-mo gameplay). Keep anti-spiral strictly opt-in (`default: false`) and always guard `On_Main.SaveSettings` so temporary overrides are never written to `config.json`.
