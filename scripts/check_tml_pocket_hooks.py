#!/usr/bin/env python3
"""Check UltraOptimizer cooperation contracts and detect NEW hooks/configs/patches in tML-Pocket-Patches.

Inspects a checkout of FireworkSky/tML-Pocket-Patches (pure Python 3 stdlib):
1. Verifies all PerfPatchManager / PerfConfig properties UltraOptimizer reflects into
   in UltraOptimizer/OptimizerCache.cs (fails CI if renamed/removed/type-changed).
2. Verifies EntityHookDispatchPatch detour priority stays strictly below UltraOptimizer's
   ProjectileLoader.PostDraw skip priority (950).
3. Scans all performance patch files, PerfConfig properties, DetourConfig priorities,
   target mods, and hook registrations against scripts/tml_pocket_baseline.json to flag
   any NEW hooks, NEW config toggles, NEW patch files, or NEW mod overlaps.
"""

import argparse
import glob
import json
import os
import re
import sys
import tempfile

# Properties UltraOptimizer/OptimizerCache.cs reflects from PerfConfig.cs
REQUIRED_PERF_CONFIG_PROPS = {
    "OffscreenDustCulling": "bool",
    "OffscreenGoreCulling": "bool",
    "OffscreenVisualDrawCulling": "bool",
    "HotLoopPooling": "bool",
    "TileBatching": "bool",
    "ModPackFixes": "bool",
    "InterfaceListPerTick": "bool",
    "BlurLightInBackground": "bool",
    "HideOtherPlayersAttacks": "bool",
    "LightingUpdateBudget": "int",
    "MaxActiveDustBudget": "int",
    "EffectiveThermalStepDownMode": "string",
    "ThermalStepDownMode": "string",
    "ThermalAutoStepDown": "bool",
}

ULTRAOPTIMIZER_PROJ_POSTDRAW_PRIORITY = 950

PERF_SCAN_GLOBS = [
    "Game/Performance/**/*.cs",
    "Game/FrameRate/**/*.cs",
    "Game/Rendering/**/*.cs",
    "Mods/*/Runtime/Performance/**/*.cs",
]

RE_PERF_PROP = re.compile(
    r"public\s+(?:static\s+)?([A-Za-z0-9_<>\[\]\?]+)\s+([A-Za-z0-9_]+)\s*(?:\{\s*get|=>)"
)
RE_DETOUR_CONFIG = re.compile(
    r'new\s+DetourConfig\s*\(\s*"([^"]+)"(?:\s*,\s*priority\s*:\s*(-?\d+))?'
)
RE_NEW_HOOK = re.compile(
    r'new\s+(IL)?Hook\s*\(\s*([^,\n]+?)\s*,\s*(?:\([^)]+\)\s*)?([A-Za-z0-9_\.]+)'
)
RE_TRY_HOOK = re.compile(
    r'TryHook\s*\(\s*[^,]+,\s*typeof\s*\(\s*([A-Za-z0-9_\.]+)\s*\)\s*,\s*(?:nameof\s*\(\s*([A-Za-z0-9_\.]+)\s*\)|"([^"]+)")'
)
RE_ON_IL_EVENT = re.compile(
    r'\b((?:On|IL)_[A-Za-z0-9_]+)\.([A-Za-z0-9_]+)\s*\+='
)
RE_MOD_TARGET = re.compile(
    r'(?:TryGetMod|HasMod)\s*\(\s*"([^"]+)"'
)


def read_text(path):
    with open(path, "r", encoding="utf-8", errors="replace") as f:
        return f.read()


def strip_comments(src):
    # Remove single-line and block comments cleanly for regex scanning.
    src = re.sub(r"/\*.*?\*/", "", src, flags=re.S)
    src = re.sub(r"//[^\n]*", "", src)
    return src


def collect_perf_files(pocket_dir):
    found = set()
    for pattern in PERF_SCAN_GLOBS:
        for p in glob.glob(os.path.join(pocket_dir, pattern), recursive=True):
            rel = os.path.relpath(p, pocket_dir).replace(os.sep, "/")
            found.add(rel)
    return sorted(found)


def scan_pocket_repo(pocket_dir):
    patch_files = collect_perf_files(pocket_dir)
    perf_config_props = {}
    detour_configs = {}
    hooks = set()
    hooked_mods = set()
    contract_errors = []

    # 1. Verify PerfPatchManager.cs
    mgr_path = os.path.join(pocket_dir, "Game/Performance/PerfPatchManager.cs")
    if not os.path.isfile(mgr_path):
        contract_errors.append("Missing Game/Performance/PerfPatchManager.cs")
    else:
        mgr_src = strip_comments(read_text(mgr_path))
        if not re.search(r"public\s+static\s+bool\s+IsSuiteActive\b", mgr_src):
            contract_errors.append("PerfPatchManager.IsSuiteActive (static bool) not found")
        if not re.search(r"public\s+static\s+PerfConfig\s+CurrentConfig\b", mgr_src):
            contract_errors.append("PerfPatchManager.CurrentConfig (static PerfConfig) not found")

    # 2. Verify PerfConfig.cs
    cfg_path = os.path.join(pocket_dir, "Game/Performance/PerfConfig.cs")
    if not os.path.isfile(cfg_path):
        contract_errors.append("Missing Game/Performance/PerfConfig.cs")
    else:
        cfg_src = strip_comments(read_text(cfg_path))
        for ptype, pname in RE_PERF_PROP.findall(cfg_src):
            if pname in ("FileName",):
                continue
            perf_config_props[pname] = ptype

        for req_name, req_type in REQUIRED_PERF_CONFIG_PROPS.items():
            actual_type = perf_config_props.get(req_name)
            if actual_type is None:
                contract_errors.append(
                    f"PerfConfig.{req_name} ({req_type}) missing - breaks UltraOptimizer/OptimizerCache.cs reflection"
                )
            elif actual_type != req_type:
                contract_errors.append(
                    f"PerfConfig.{req_name} type changed: expected {req_type}, found {actual_type}"
                )

    # 3. Verify EntityHookDispatchPatch priority < 950
    ehd_path = os.path.join(pocket_dir, "Game/Performance/EntityHookDispatchPatch.cs")
    entity_hook_priority = None
    if not os.path.isfile(ehd_path):
        contract_errors.append("Missing Game/Performance/EntityHookDispatchPatch.cs")
    else:
        ehd_src = strip_comments(read_text(ehd_path))
        m_prio = re.search(r'new\s+DetourConfig\s*\(\s*"[^"]*entityhooks[^"]*"\s*,\s*priority\s*:\s*(-?\d+)', ehd_src)
        if not m_prio:
            contract_errors.append("EntityHookDispatchPatch DetourConfig priority not found")
        else:
            entity_hook_priority = int(m_prio.group(1))
            if entity_hook_priority >= ULTRAOPTIMIZER_PROJ_POSTDRAW_PRIORITY:
                contract_errors.append(
                    f"EntityHookDispatchPatch priority ({entity_hook_priority}) >= UltraOptimizer ProjectileLoader.PostDraw priority ({ULTRAOPTIMIZER_PROJ_POSTDRAW_PRIORITY})"
                )

    # 4. Scan all perf files for DetourConfigs, hooks, and target mods
    for rel in patch_files:
        full = os.path.join(pocket_dir, rel)
        src = strip_comments(read_text(full))

        m_mod_dir = re.match(r"^Mods/([^/]+)/Runtime/Performance/", rel)
        if m_mod_dir:
            hooked_mods.add(m_mod_dir.group(1))

        for mod_name in RE_MOD_TARGET.findall(src):
            hooked_mods.add(mod_name)

        for cfg_id, prio_str in RE_DETOUR_CONFIG.findall(src):
            detour_configs[cfg_id] = int(prio_str) if prio_str else 0

        for m_hook in re.finditer(r"new\s+(IL)?Hook\s*\(([^\n;]+)\)", src):
            kind = "ILHook" if m_hook.group(1) else "Hook"
            arg_text = re.sub(r"\s+", " ", m_hook.group(2)).strip()
            # Split top-level comma-separated args (respecting nested parens).
            parts = []
            depth = 0
            start_idx = 0
            for idx, ch in enumerate(arg_text):
                if ch == "(":
                    depth += 1
                elif ch == ")":
                    depth = max(0, depth - 1)
                elif ch == "," and depth == 0:
                    parts.append(arg_text[start_idx:idx].strip())
                    start_idx = idx + 1
            parts.append(arg_text[start_idx:].strip())
            if len(parts) < 2:
                continue
            clean_target = parts[0]
            handler_raw = re.sub(r"^\([^)]+\)\s*", "", parts[1]).strip()
            # Strip outer call-closing ')' when new Hook(...) ends on the same line.
            while handler_raw.endswith(")") and handler_raw.count(")") > handler_raw.count("("):
                handler_raw = handler_raw[:-1].strip()
            while handler_raw.startswith("(") and handler_raw.count("(") > handler_raw.count(")"):
                handler_raw = handler_raw[1:].strip()
            # Ignore generic helper wrapper `new Hook(method, hookDelegate, order)` inside TryHook
            if clean_target in ("method", "targetMethod") and handler_raw in ("hookDelegate", "hook", "del"):
                continue
            hooks.add(f"{rel} | {kind} -> {handler_raw} ({clean_target})")

        for owner, nameof_sym, str_sym in RE_TRY_HOOK.findall(src):
            sym = nameof_sym or str_sym
            hooks.add(f"{rel} | TryHook -> {owner}.{sym}")

        for on_type, on_method in RE_ON_IL_EVENT.findall(src):
            hooks.add(f"{rel} | Event -> {on_type}.{on_method}")

    return {
        "schemaVersion": 1,
        "entityHookDispatchPriority": entity_hook_priority,
        "patchFiles": patch_files,
        "perfConfigProperties": dict(sorted(perf_config_props.items())),
        "detourConfigs": dict(sorted(detour_configs.items())),
        "hookedMods": sorted(hooked_mods),
        "hooks": sorted(hooks),
    }, contract_errors


def load_uo_mods(contracts_path):
    if not contracts_path or not os.path.isfile(contracts_path):
        return set()
    with open(contracts_path, "r", encoding="utf-8") as f:
        data = json.load(f)
    return {m["modName"] for m in data.get("mods", []) if m.get("modName")}


def compute_diff(baseline, current, uo_mods):
    old_files = set(baseline.get("patchFiles", []))
    new_files = set(current["patchFiles"])

    old_props = baseline.get("perfConfigProperties", {})
    new_props = current["perfConfigProperties"]

    old_detours = baseline.get("detourConfigs", {})
    new_detours = current["detourConfigs"]

    old_mods = set(baseline.get("hookedMods", []))
    new_mods = set(current["hookedMods"])

    old_hooks = set(baseline.get("hooks", []))
    new_hooks = set(current["hooks"])

    added_mods = sorted(new_mods - old_mods)
    overlapping_new_mods = sorted(m for m in added_mods if m in uo_mods)

    changed_detours = []
    for k, v in sorted(new_detours.items()):
        if k not in old_detours:
            changed_detours.append(f"+ {k} (priority {v})")
        elif old_detours[k] != v:
            changed_detours.append(f"~ {k} (priority {old_detours[k]} -> {v})")
    for k in sorted(old_detours):
        if k not in new_detours:
            changed_detours.append(f"- {k} (was priority {old_detours[k]})")

    return {
        "addedFiles": sorted(new_files - old_files),
        "removedFiles": sorted(old_files - new_files),
        "addedProps": sorted(k for k in new_props if k not in old_props),
        "removedProps": sorted(k for k in old_props if k not in new_props),
        "changedDetours": changed_detours,
        "addedMods": added_mods,
        "removedMods": sorted(old_mods - new_mods),
        "overlappingNewMods": overlapping_new_mods,
        "addedHooks": sorted(new_hooks - old_hooks),
        "removedHooks": sorted(old_hooks - new_hooks),
    }


def build_markdown(commit_info, current, contract_errors, diff):
    lines = [
        "## tML-Pocket Launcher Hook & Cooperation Compatibility Report",
        "",
        f"- **Upstream commit:** `{commit_info}`",
        f"- **Performance patch files scanned:** {len(current['patchFiles'])}",
        f"- **PerfConfig properties:** {len(current['perfConfigProperties'])} (all {len(REQUIRED_PERF_CONFIG_PROPS)} reflected by UltraOptimizer checked)",
        f"- **EntityHookDispatchPatch priority:** `{current['entityHookDispatchPriority']}` (must stay `< {ULTRAOPTIMIZER_PROJ_POSTDRAW_PRIORITY}`)",
        f"- **Tracked tML-Pocket hooks:** {len(current['hooks'])} across {len(current['hookedMods'])} target mod(s)",
        "",
    ]

    if contract_errors:
        lines.append("### Cooperation Contract Failures (Action Required)")
        for err in contract_errors:
            lines.append(f"- **BROKEN:** {err}")
        lines.append("")
    else:
        lines.append("### Cooperation Contracts: PASS")
        lines.append(
            f"- All {len(REQUIRED_PERF_CONFIG_PROPS)} reflected `PerfConfig` properties, `PerfPatchManager` entrypoints, and `EntityHookDispatchPatch` priority ordering verified."
        )
        lines.append("")

    has_changes = any(
        diff[k]
        for k in (
            "addedFiles",
            "removedFiles",
            "addedProps",
            "removedProps",
            "changedDetours",
            "addedMods",
            "removedMods",
            "addedHooks",
            "removedHooks",
        )
    )

    if not has_changes:
        lines.append("### Upstream Hook Diff vs Baseline: No New Hooks or Configs")
        lines.append("- `FireworkSky/tML-Pocket-Patches` matches our audited baseline (`scripts/tml_pocket_baseline.json`).")
        return "\n".join(lines) + "\n"

    lines.append("### Upstream Changes Detected vs Baseline")
    if diff["overlappingNewMods"]:
        lines.append(
            "- **POTENTIAL OVERLAP (NEW MODS ALSO HOOKED BY ULTRAOPTIMIZER):** "
            + ", ".join(f"`{m}`" for m in diff["overlappingNewMods"])
        )
    if diff["addedMods"]:
        lines.append("- **New hooked mods in tML-Pocket:** " + ", ".join(f"`{m}`" for m in diff["addedMods"]))
    if diff["addedFiles"]:
        lines.append("- **New patch files:** " + ", ".join(f"`{f}`" for f in diff["addedFiles"]))
    if diff["removedFiles"]:
        lines.append("- **Removed patch files:** " + ", ".join(f"`{f}`" for f in diff["removedFiles"]))
    if diff["addedProps"]:
        lines.append("- **New `PerfConfig` properties:** " + ", ".join(f"`{p}`" for p in diff["addedProps"]))
    if diff["removedProps"]:
        lines.append("- **Removed `PerfConfig` properties:** " + ", ".join(f"`{p}`" for p in diff["removedProps"]))
    if diff["changedDetours"]:
        lines.append("- **DetourConfig changes:**")
        for d in diff["changedDetours"]:
            lines.append(f"  - `{d}`")
    if diff["addedHooks"]:
        lines.append(f"- **New hooks added ({len(diff['addedHooks'])}):**")
        for h in diff["addedHooks"][:40]:
            lines.append(f"  - `{h}`")
        if len(diff["addedHooks"]) > 40:
            lines.append(f"  - ... and {len(diff['addedHooks']) - 40} more")
    if diff["removedHooks"]:
        lines.append(f"- **Removed hooks ({len(diff['removedHooks'])}):**")
        for h in diff["removedHooks"][:20]:
            lines.append(f"  - `{h}`")

    lines.append("")
    lines.append(
        "> After reviewing new hooks and adding any needed `YieldToMobilePerfSuite` guards, refresh the baseline with `python3 scripts/check_tml_pocket_hooks.py --pocket-dir <dir> --baseline scripts/tml_pocket_baseline.json --write-baseline`."
    )
    return "\n".join(lines) + "\n"


def run_self_test():
    with tempfile.TemporaryDirectory() as tmp:
        os.makedirs(os.path.join(tmp, "Game/Performance"), exist_ok=True)
        os.makedirs(os.path.join(tmp, "Mods/FargowiltasSouls/Runtime/Performance"), exist_ok=True)

        with open(os.path.join(tmp, "Game/Performance/PerfPatchManager.cs"), "w", encoding="utf-8") as f:
            f.write("public static class PerfPatchManager { public static bool IsSuiteActive { get; } public static PerfConfig CurrentConfig { get; } }\n")

        cfg_lines = ["public sealed class PerfConfig {"]
        for k, t in REQUIRED_PERF_CONFIG_PROPS.items():
            cfg_lines.append(f"    public {t} {k} {{ get; init; }}")
        cfg_lines.append("}")
        with open(os.path.join(tmp, "Game/Performance/PerfConfig.cs"), "w", encoding="utf-8") as f:
            f.write("\n".join(cfg_lines) + "\n")

        with open(os.path.join(tmp, "Game/Performance/EntityHookDispatchPatch.cs"), "w", encoding="utf-8") as f:
            f.write('class E { void Init() { var o = new DetourConfig("app.com.tmlpocket.perf.entityhooks", priority: 903); TryHook(c, typeof(ProjectileLoader), nameof(ProjectileLoader.PostDraw), a, d, o); } }\n')

        base_data, errs = scan_pocket_repo(tmp)
        assert not errs, f"Clean synthetic repo had errors: {errs}"

        # Test 1: Break priority >= 950 and remove a PerfConfig property
        with open(os.path.join(tmp, "Game/Performance/EntityHookDispatchPatch.cs"), "w", encoding="utf-8") as f:
            f.write('class E { void Init() { var o = new DetourConfig("app.com.tmlpocket.perf.entityhooks", priority: 960); } }\n')
        with open(os.path.join(tmp, "Game/Performance/PerfConfig.cs"), "w", encoding="utf-8") as f:
            f.write("public sealed class PerfConfig { public bool OffscreenDustCulling { get; init; } public bool BrandNewToggle { get; init; } }\n")
        with open(os.path.join(tmp, "Mods/FargowiltasSouls/Runtime/Performance/FargoPerfPatch.cs"), "w", encoding="utf-8") as f:
            f.write('class FargoPerfPatch { void Apply() { created.Add(new Hook(m, (VoidHook)OnFargoDraw, order)); } }\n')

        mutated, errs2 = scan_pocket_repo(tmp)
        assert any("priority (960)" in e for e in errs2), f"Failed to catch priority >= 950: {errs2}"
        assert any("HotLoopPooling" in e for e in errs2), f"Failed to catch removed PerfConfig prop: {errs2}"

        diff = compute_diff(base_data, mutated, {"FargowiltasSouls"})
        assert "BrandNewToggle" in diff["addedProps"], f"Failed to detect new PerfConfig prop: {diff}"
        assert "FargowiltasSouls" in diff["overlappingNewMods"], f"Failed to detect overlapping new mod: {diff}"
        assert len(diff["addedHooks"]) == 1, f"Failed to detect new hook: {diff}"

    print("[PASS] check_tml_pocket_hooks.py self-test: 5/5 assertions verified.")
    return 0


def main():
    ap = argparse.ArgumentParser(description="Verify tML-Pocket cooperation contracts and detect new hooks.")
    ap.add_argument("--pocket-dir", help="Path to FireworkSky/tML-Pocket-Patches checkout")
    ap.add_argument("--baseline", default="scripts/tml_pocket_baseline.json", help="Path to baseline JSON")
    ap.add_argument("--contracts", default="scripts/mod_hook_contracts.json", help="Path to UltraOptimizer mod contracts JSON")
    ap.add_argument("--commit", default="unknown", help="Upstream commit info string for report")
    ap.add_argument("--markdown-summary", default="", help="Optional path to append Markdown summary")
    ap.add_argument("--write-baseline", action="store_true", help="Write scanned state to --baseline and exit 0")
    ap.add_argument("--fail-on-new", action="store_true", help="Exit non-zero if any new hooks/configs/files appear vs baseline")
    ap.add_argument("--self-test", action="store_true", help="Run internal self-tests")
    args = ap.parse_args()

    if args.self_test:
        return run_self_test()

    if not args.pocket_dir or not os.path.isdir(args.pocket_dir):
        print("ERROR: --pocket-dir must point to a valid tML-Pocket-Patches directory.", file=sys.stderr)
        return 2

    current, contract_errors = scan_pocket_repo(args.pocket_dir)

    if args.write_baseline:
        if contract_errors:
            for e in contract_errors:
                print(f"ERROR: {e}", file=sys.stderr)
            return 1
        with open(args.baseline, "w", encoding="utf-8") as f:
            json.dump(current, f, indent=2)
            f.write("\n")
        print(
            f"[OK] Wrote baseline '{args.baseline}': {len(current['patchFiles'])} files, "
            f"{len(current['perfConfigProperties'])} PerfConfig props, {len(current['hooks'])} hooks, "
            f"{len(current['hookedMods'])} mods."
        )
        return 0

    if not os.path.isfile(args.baseline):
        print(f"ERROR: Baseline file not found: {args.baseline}", file=sys.stderr)
        return 2

    with open(args.baseline, "r", encoding="utf-8") as f:
        baseline = json.load(f)

    uo_mods = load_uo_mods(args.contracts)
    diff = compute_diff(baseline, current, uo_mods)
    md = build_markdown(args.commit, current, contract_errors, diff)

    print(md)
    if args.markdown_summary:
        with open(args.markdown_summary, "a", encoding="utf-8") as f:
            f.write(md + "\n")

    is_gha = os.environ.get("GITHUB_ACTIONS", "").lower() == "true"
    for err in contract_errors:
        if is_gha:
            print(f"::error title=tML-Pocket Contract Broken::{err}")
    for mod in diff["overlappingNewMods"]:
        if is_gha:
            print(f"::error title=tML-Pocket New Mod Overlap::tML-Pocket added performance hooks for '{mod}' which UltraOptimizer also hooks")
    if diff["addedHooks"] and is_gha:
        print(f"::warning title=tML-Pocket New Hooks Detected::{len(diff['addedHooks'])} new hook(s) found vs baseline (see step summary)")
    if diff["addedProps"] and is_gha:
        print(f"::warning title=tML-Pocket New PerfConfig Props::New PerfConfig properties: {', '.join(diff['addedProps'])}")

    if contract_errors:
        print(f"FAILED: {len(contract_errors)} tML-Pocket cooperation contract failure(s).", file=sys.stderr)
        return 1
    if diff["overlappingNewMods"]:
        print(f"FAILED: tML-Pocket added hooks for overlapping UltraOptimizer mod(s): {diff['overlappingNewMods']}", file=sys.stderr)
        return 1
    if args.fail_on_new and (diff["addedHooks"] or diff["addedProps"] or diff["addedFiles"] or diff["addedMods"]):
        print("FAILED: New tML-Pocket hooks/configs detected under --fail-on-new.", file=sys.stderr)
        return 1

    print("[PASS] tML-Pocket cooperation contracts verified.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
