# UltraOptimizer - Agent Guide

Client-side tModLoader (1.4.4.9 / .NET 8) mod that cuts rendering cost on Android, iOS and PC, mainly in heavy modpacks. The version lives in `UltraOptimizer/build.txt`; do not copy versions or file counts into this file.

Also follow:

- `.agents/rules/config-and-release-checklist.md` (config, localization, build.txt)
- `.agents/rules/fargo-and-mobile-rendering.md` (Fargo's Souls, GLES3, projectile culling)

## 1. Priorities, in order

1. Gameplay behaves the same as without this mod.
2. Nothing crashes, and a patch that fails falls back to the original code.
3. The change is measurably faster.
4. The screen stays readable in a fight.

When two conflict, the lower number wins.

## 2. How to work

- Read the code you are changing first, and search `OptimizerCache` for an existing helper.
- Never invent a type, method, field or signature. If you cannot verify it in the installed tModLoader or target mod, say so and stop.
- For a bug, find the cause in the code or `client.log` before editing. Do not stack guesses. If you could not reproduce it, call the fix unverified.
- One fix or feature per task. No drive-by refactors or reformatting.
- Before changing hooks, render targets or SpriteBatch use, write a short plan: what gets skipped, what could break, how to turn it off.
- Never weaken `audit_mod.py`, CI or a signature check to make a failure go away.

Ask before you:

- add support for a new mod, or a new dependency
- change a default, or rename or remove a config option or enum value
- delete code that only looks unused
- skip anything that could affect gameplay
- push, tag or bump the version

## 3. Hard rules

- Never touch items, recipes, inventories, saves, worlds, packets or server configs.
- Another mod's *client* config may be changed temporarily. Restore it on exit, on unload and when its config UI opens, and never let the temporary value be saved.
- Skip or thin only cosmetic work: drawing, light, sound, dust, gore, cosmetic particles. Never skip anything that moves, hits, spawns, damages or syncs.
- Before skipping an `Update` method, check that no gameplay code reads what it writes.
- Never hide or fade close hostile projectiles, beams, lasers or telegraphs.
- Hook other mods, but never copy their code (decompiled included) into this repo.
- Every optimization has a toggle, and "off" means original behavior.

## 4. Layout (inside `UltraOptimizer/`)

- `OptimizerConfig.cs`: player settings
- `OptimizerCache.cs`: cached values that hot paths read
- `PatchHealthRegistry.cs`: patch status and `AtomicPatchGroup`
- `Systems/`: optimizers by area or target mod
- `Globals/`: entity culling
- `Commands/`: the `/uo` command

Some files are over 2,000 lines. Put new features in new files.

## 5. Hot paths (per frame, tick or entity)

- Read `OptimizerCache`, never the config object.
- No allocations, LINQ, capturing lambdas, string building or `MethodInfo.Invoke`. Bind delegates once at load.
- No logging, except a one-time error.
- Do the cheapest check first and return early. A check must cost less than the work it saves.
- Thin projectiles with `StableSlotRank`, never a running counter (it strobes).

## 6. Patching other mods

- All targets are optional: check the mod is loaded, with no hard reference. Add new targets to `sortAfter` in `build.txt`.
- Look up methods with exact parameter types and check the return type. If either fails, record `AutoDisabled` and continue.
- Record each patch in `PatchHealthRegistry` as active, yielded or auto-disabled.
- If several hooks only work together, create them with `new Hook` in an `AtomicPatchGroup`, then `Commit` or `Rollback`. `MonoModHooks.Add` returns nothing, so a group cannot roll it back.
- tModLoader removes `MonoModHooks.Add` hooks on unload. Adding the same method and delegate twice throws, so guard late installs with a flag.
- After a target mod updates, check `/uo patches` and re-verify signatures. Put the tested mod version in the commit message.

## 7. Errors and render state

- No new empty `catch`, except best-effort cleanup in `Unload()`.
- Call `orig` once, or not at all when deliberately skipping. Never call it again from a `catch`; it may have half-run.
- Do not swallow exceptions from `orig`, unless it is a named exception from a known incompatibility, logged once.
- Restore SpriteBatch, GraphicsDevice and render target state in `finally`.
- Dispose render targets you create, on the main thread (`Main.QueueMainThreadAction`), and recreate them when the screen size changes.
- `RecordRuntimeTrip` only records and logs. The hook must disable itself:

```csharp
private static bool _faulted; // reset in Unload()

private static void OnDrawThing(Action<object> orig, object self)
{
    bool skip = false;
    if (!_faulted)
    {
        try
        {
            skip = ShouldSkip(self); // decide only, never call orig here
        }
        catch (Exception ex)
        {
            _faulted = true; // pass through from now on
            PatchHealthRegistry.RecordRuntimeTrip("Mod.Feature", "Mod", ex.Message,
                ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
        }
    }

    if (!skip)
        orig(self);
}
```

## 8. Platform, lifecycle, compiler

- Every `Expression.Lambda(...).Compile(...)` passes `OptimizerCache.PreferInterpretedExpressions`. No plain `.Compile()`, `Reflection.Emit` or `DynamicMethod` (AOT devices).
- Every `On_* +=` has a matching `-=` in `Unload()`, and every `new Hook` is disposed there.
- Clear static caches, collections and references in `Unload()` (and `OnWorldUnload()` where needed), or mod reloads leak.
- Runtime `ModSystem` hooks return early on `Main.dedServ`.
- No `public` member exposes an `internal` type (CS0050).
- Qualify cross-namespace references as `global::UltraOptimizer.*` (CS0426).
- `.cs` and `.hjson` files are pure ASCII.

## 9. Profiles and cooperation

- `FlagshipOrPC` and `VanillaBackend` stay clean: no boss storm AddLight/Sound hooks; `FargoDirectTrails` and `CutTiles` inactive; `Auto` caps and swing FX `Off`.
- `VanillaBossBoost` is 100% vanilla while calm (`PreserveVanillaVisuals`, `IsBossStormRuntimeActive`).
- `Auto` quality settings resolve through `OptimizerCache.EffectiveProfileQualityTier` (0-4), anchored to `AdaptiveFpsThreshold`.
- Keep `WeaponProjectileFxCap` and `BossProjectileFxCap` separate.
- Respect `YieldToMobilePerfSuite`. Keep the `ProjectileLoader.PostDraw` skip at priority 950, outside `EntityHookDispatchPatch` (903).

## 10. Proving a speedup

- Until measured, write "expected to help", never "faster".
- Run `/uo ab <feature> [secsPerPhase]` in a repeatable busy scene, at least three times.
- Report Avg, 1% low, P99 and alloc MB/s for on and off, with device, renderer and mod list.
- The verdict rests mostly on 1% low. On `NO GAIN` or `HURTS`, remove the change or leave it off by default.
- `/uo ab` covers only some features. Add yours to it, or compare on and off by hand in the same scene.
- New optimizations ship off by default until measured.

## 11. Done means

1. `python3 scripts/audit_mod.py` passes.
2. The mod builds with 0 errors and 0 warnings (CI fails otherwise):

```bash
dotnet tModLoader.dll -server -tmlsavedirectory "<SAVE_DIR>" -build "<SAVE_DIR>/ModSources/UltraOptimizer"
```

3. In game:
   - loads with and without the target mod
   - `/uo patches` shows no unexpected `OFF` or `TRIPPED`
   - with the toggle off, it looks and plays as before
   - boss telegraphs stay visible, including when zoomed or in reversed gravity
   - survives two mod reloads and a multiplayer join

The audit only reads files. CI builds the mod, but its dedicated-server boot never loads it, because servers skip `side = Client` mods. Nothing automated runs the mod, so list every step 3 item you did not run yourself as "not tested".

## 12. Git and releases

- Do not push, tag or bump the version unless asked. Pushing a `v*` tag publishes a public release.
- This file and `.agents/rules` ship in the release zip, so put nothing private in them.

## 13. End every task with

- Changed:
- Verified (commands and results):
- Not tested:
- Benchmark (numbers, or "not measured"):
- Risks, and how to turn it off:

## Known gaps (delete each once fixed)

- `FargoSoulsOptimizerSystem` limits `BaseDeathray.CutTiles` to 4 calls per tick in boss storms. Tile cutting breaks grass and pots, so this affects gameplay. Do not copy the pattern, and ask before changing it.
- Nothing calls `RecordRuntimeTrip` yet.
- Most systems do not use `AtomicPatchGroup`. Migrate one only when you are already changing its hooks.
