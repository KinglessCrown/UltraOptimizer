---
trigger: glob
globs: "**/OptimizerConfig.cs, **/OptimizerCache.cs, **/*.hjson, **/build.txt"
description: "Enforce config parity, enum backward compatibility, pure-ASCII HJSON, and build.txt rules when editing configs, cache, localization, or metadata."
---

# Config, Localization & Release Rules

1. **Full Config Parity:** Every leaf property in `OptimizerConfig.cs` must stay 100% synchronized across:
   - `[DefaultValue(...)]` attribute
   - C# property initializer
   - `OptimizerCache` static field initializer
   - `OptimizerCache.SyncFromConfig(...)`
   - `OptimizerCache.Reset()`
   - Sub-page `Equals(...)` and `GetHashCode()`
   - `Localization/en-US_Mods.UltraOptimizer.hjson` (`Label` + `Tooltip`)
2. **Reload-Required Parity:** Every `[ReloadRequired]` property must be checked in `UltraOptimizerConfig.NeedsReload(ModConfig)`, and no non-`[ReloadRequired]` property may trigger a reload.
3. **Backward-Compatible Enums:** When adding a new value to an existing config enum (such as `Auto` on `EnvironmentDetailMode` / `DustLightingMode`), append it at the end so existing saved JSON configs do not shift values. Add a `.Label` entry in HJSON for every enum member.
4. **Pure-ASCII HJSON:** Never put non-ASCII characters (smart quotes, em-dashes, arrows) in `.hjson` files. Verify balanced `{` and `}`.
5. **Metadata (`build.txt`):**
   - Never list `UltraOptimizer` in its own `sortAfter`.
   - Keep `side = Client` and ensure `Daybreak` and `FargowiltasSouls` stay in `sortAfter`.
6. **Pre-Release Check:** Run `python3 scripts/audit_mod.py` and confirm zero errors before building a `.tmod`.
