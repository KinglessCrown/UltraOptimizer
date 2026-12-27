# UltraOptimizer

Client-side **tModLoader (1.4.4.9 / .NET 8)** rendering and combat FPS optimizer built for **Android, iOS, and PC**, with full **tML Pocket Launcher (`MobilePerfSuite`)** cooperation and targeted optimizations for 21+ heavy modpacks.

## Highlights (v5.0.4.6)

- **Hardware-Aware GPU / CPU / Renderer Auto-Tuning:** Classifies GPU family (`Adreno`, `Mali`, `PowerVR`, `Apple`, `DesktopGpu`, `Software`), CPU tier (`Low`, `Mid`, `High` with big.LITTLE core awareness), and graphics renderer (`Vulkan`, `GLES`, `ANGLE`, `Metal`, `OpenGL`, `Direct3D`, `Software`) so `Auto` adapts proactively per device while leaving calm `FlagshipOrPC`, `VanillaBackend`, and `VanillaBossBoost` visuals untouched.
- **41 Live / Profile-Connected Config Settings:** Including `BackgroundParallax`, `ProjectileAfterimages`, `NpcDebuffEffects`, and `LightingOverride` (`Auto` + `BossWhite`) — every manual override is respected immediately.
- **Zero-Conflict `MobilePerfSuite` Cooperation:** Yields overlapping UI/text/dust/gore/visual hooks cleanly when `YieldToMobilePerfSuite` is enabled, keeping `NPCLoader.DrawEffects` and `ProjectileLoader.PostDraw` guards outside `EntityHookDispatchPatch` (`priority: 950`).
- **Heavy Modpack Coverage (Zero Hard Dependencies):** Every mod-specific `ModSystem` is gated by `ModLoader.HasMod(...)` inside `IsLoadingEnabled`, adding zero overhead when a mod is not installed. Supports Calamity, Calamity Overhaul, InnoVault, Infernum, Wrath of the Gods, Luminance, Fargo's Souls & Mutant, Calamity Entropy, Catalyst, Hunt of the Old God, Starlight River, Calamity Fables, Lunar Veil, Mod of Redemption, The Stars Above, Spirit, tsorcRevamp, and Ragnarok.
- **100% Client-Side & AOT-Safe:** Never touches items, recipes, save data, or server-side mod configs; all expression compilation passes `OptimizerCache.PreferInterpretedExpressions` for iOS/Android AOT compatibility.

## Repository Layout

- `UltraOptimizer/` — Mod source code, config, localization, and metadata
- `scripts/audit_mod.py` — Zero-dependency static invariant auditor (AOT `.Compile()`, CS0050/CS0426, config/HJSON parity, `dedServ` & hook symmetry)
- `.github/workflows/ci-and-release.yml` — Automated CI audit, zero-warning tModLoader build, `.tmod` integrity verification, headless server smoke test, artifact upload, and tag-triggered GitHub Releases
- `AGENTS.md` & `.agents/rules/` — Architecture invariants and development guidelines

## Local Verification & Build

Run the static auditor:
```bash
python3 scripts/audit_mod.py
```

Build with tModLoader (adjust `<SAVE_DIR>` to your tModLoader data directory):
```bash
dotnet tModLoader.dll -server -tmlsavedirectory "<SAVE_DIR>" -build "<SAVE_DIR>/ModSources/UltraOptimizer"
```

## Quick In-Game Commands

- `/uo help` — List all runtime chat commands (`/ou` alias also works)
- `/uo status` — Show live FPS, profile, detected `GPU/CPU/Renderer`, effective `Auto` settings, and `MobilePerfSuite` status
- `/uo profile <auto|vanilla|bossboost|mobile|low|max|pc>` — Switch performance profile live
- `/uo light [auto|off|color|white|retro|trippy|bosswhite|bossretro|bosstrippy]` — Switch lighting style live
