# UltraOptimizer — Antigravity Workspace Guide

This workspace contains the official client-side tModLoader (1.4.4.9 / .NET 8) mod:
- `UltraOptimizer/` — Official **UltraOptimizer v5.0.1 (Fargo Optimization Update)** (`23` C# files, `37` config settings).

## Core Scope & Non-Negotiable Invariants
1. **Strictly Client-Side Rendering & Performance:** Never touch items, crafting recipes, player inventories, save data, or server-side mod configs (e.g., never mutate Fargo's `SoulConfig` — only client configs like `ClientConfig`, `CalamityClientConfig`, `CWRClientConfig`, restoring originals on exit/unload and when external config UIs open).
2. **AOT / iOS / Android Safety (Zero Plain `.Compile()`):** Every LINQ `Expression.Lambda(...).Compile(...)` MUST pass `OptimizerCache.PreferInterpretedExpressions` (`.Compile(OptimizerCache.PreferInterpretedExpressions)`). Zero plain `.Compile()` calls allowed anywhere.
3. **Compiler Hazard Prevention:**
   - **No CS0050:** Never expose an `internal` type in a `public` method/property signature.
   - **No CS0426:** Because the mod class shares the root namespace name (`UltraOptimizer.UltraOptimizer`), always qualify cross-namespace references with `global::UltraOptimizer.*`.
   - **Pure ASCII in Code & HJSON:** Keep all `.cs` and `.hjson` files strictly ASCII (no em-dashes, smart quotes, or Unicode arrows in code/HJSON).
4. **Hook & Lifecycle Discipline:**
   - Every `On_* +=` MUST have an exact matching `-=` in `Unload()`.
   - Every `new Hook(...)` MUST be `.Dispose()`d in `Unload()`.
   - Every static reference, cache, list, hashset, and dictionary MUST be cleared/reset in `Unload()` (and `OnWorldUnload()` where appropriate) to prevent `AssemblyLoadContext` leaks on mod reload.
   - Every runtime `ModSystem` hook MUST early-return on `if (Main.dedServ)`.
5. **Profile-Connected Architecture:**
   - `FlagshipOrPC` and `VanillaBackend` must remain clean (`0` boss storm AddLight/Sound hooks attached; `FargoDirectTrails` and `CutTiles` stay inactive at runtime so `/uo profile` toggles live; `Auto` weapon/boss caps & swing FX stay `Off`).
   - `VanillaBossBoost` must stay 100% vanilla while calm (`PreserveVanillaVisuals` / `IsBossStormRuntimeActive`).
   - All `Auto` quality settings (`ParticleProfile`, `OverhaulSwordFx`, `WeaponProjectileFxCap`, `BossProjectileFxCap`, `UniversalWeaponFx`, `EnvironmentDetail`, `DustLightingMode`) resolve through `OptimizerCache.EffectiveProfileQualityTier` (`0..4`), anchored to `AdaptiveFpsThreshold`.
   - Keep `WeaponProjectileFxCap` and `BossProjectileFxCap` strictly separate, using flicker-free `StableSlotRank` (never shifting `seenIndex`).
6. **tML Pocket Launcher (`MobilePerfSuite`) Cooperation:**
   - Respect `YieldToMobilePerfSuite`; yield UI/text/dust/gore/visual hooks when `MobilePerfSuite` handles them.
   - Keep `ProjectileLoader.PostDraw` skip at `priority: 950` so it wraps cleanly outside `EntityHookDispatchPatch` (`priority: 903`).

## Verification & Build Commands
Run the static auditor after every edit:
```bash
python3 scripts/audit_mod.py
```

Build with tModLoader (adjust `<SAVE_DIR>` for PC or Termux):
```bash
dotnet tModLoader.dll -server -tmlsavedirectory "<SAVE_DIR>" -build "<SAVE_DIR>/ModSources/UltraOptimizer"
```
