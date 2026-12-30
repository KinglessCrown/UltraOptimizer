#!/usr/bin/env python3
"""Deep static auditor for UltraOptimizer (zero external deps)."""
import argparse
import os
import re
import struct
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PNG_SIG = b"\x89PNG\r\n\x1a\n"


class Auditor:
    def __init__(self, root: str) -> None:
        self.root = root
        self.errors: list[tuple[str, str, int, str]] = []

    def error(self, rule: str, rel_file: str, line: int, msg: str) -> None:
        self.errors.append((rule, rel_file, line, msg))

    def emit_errors(self) -> None:
        gha = os.environ.get("GITHUB_ACTIONS", "").lower() == "true"
        for rule, rel_file, line, msg in self.errors:
            if gha:
                loc = f"file={rel_file},line={line}" if line > 0 else f"file={rel_file}"
                print(f"::error {loc}::[{rule}] {msg}")
            else:
                loc = f"{rel_file}:L{line}" if line > 0 else rel_file
                print(f"[FAIL] [{rule}] {loc}: {msg}", file=sys.stderr)


def strip_cs_comments_and_strings(text: str) -> str:
    """Replace C# comments and string/char literal bodies with spaces, preserving newlines."""
    out: list[str] = []
    in_str = in_verb = in_char = in_lc = in_bc = False
    i, n = 0, len(text)
    while i < n:
        ch = text[i]
        nxt = text[i + 1] if i + 1 < n else ""
        if in_lc:
            if ch == "\n":
                in_lc = False
                out.append("\n")
            else:
                out.append(" ")
        elif in_bc:
            if ch == "*" and nxt == "/":
                in_bc = False
                out.append("  ")
                i += 1
            elif ch == "\n":
                out.append("\n")
            else:
                out.append(" ")
        elif in_verb:
            if ch == '"' and nxt == '"':
                out.append("  ")
                i += 1
            elif ch == '"':
                in_verb = False
                out.append('"')
            elif ch == "\n":
                out.append("\n")
            else:
                out.append(" ")
        elif in_str:
            if ch == "\\":
                out.append("  " if nxt != "\n" else " \n")
                i += 1
            elif ch == '"':
                in_str = False
                out.append('"')
            elif ch == "\n":
                out.append("\n")
            else:
                out.append(" ")
        elif in_char:
            if ch == "\\":
                out.append("  ")
                i += 1
            elif ch == "'":
                in_char = False
                out.append("'")
            else:
                out.append(" ")
        else:
            if ch == "/" and nxt == "/":
                in_lc = True
                out.append("  ")
                i += 1
            elif ch == "/" and nxt == "*":
                in_bc = True
                out.append("  ")
                i += 1
            elif ch == "@" and nxt == '"':
                in_verb = True
                out.append(' "')
                i += 1
            elif ch == '"':
                in_str = True
                out.append('"')
            elif ch == "'":
                in_char = True
                out.append("'")
            else:
                out.append(ch)
        i += 1
    return "".join(out)


def check_cs_balance(stripped: str, rel_file: str, aud: Auditor) -> None:
    depth_b = depth_p = depth_s = 0
    line = 1
    for ch in stripped:
        if ch == "\n":
            line += 1
        elif ch == "{":
            depth_b += 1
        elif ch == "}":
            depth_b -= 1
        elif ch == "(":
            depth_p += 1
        elif ch == ")":
            depth_p -= 1
        elif ch == "[":
            depth_s += 1
        elif ch == "]":
            depth_s -= 1
        if depth_b < 0 or depth_p < 0 or depth_s < 0:
            aud.error("BALANCE", rel_file, line, "Negative bracket depth")
            return
    if depth_b != 0 or depth_p != 0 or depth_s != 0:
        aud.error(
            "BALANCE",
            rel_file,
            line,
            f"Unbalanced brackets: {{}}={depth_b}, ()={depth_p}, []={depth_s}",
        )


def slice_brace_block(text: str, start_idx: int) -> str | None:
    """Return the full `{ ... }` block starting at or after `start_idx`."""
    open_idx = text.find("{", start_idx)
    if open_idx < 0:
        return None
    depth = 0
    for i in range(open_idx, len(text)):
        ch = text[i]
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                return text[open_idx : i + 1]
    return None


def parse_enums(cfg_text: str) -> dict[str, list[str]]:
    """Parse `public enum Name { ... }` preserving member order."""
    enums: dict[str, list[str]] = {}
    for em in re.finditer(r'public enum (\w+)\s*\{([^}]+)\}', cfg_text):
        ename = em.group(1)
        vals: list[str] = []
        for raw in em.group(2).splitlines():
            s = raw.split("//", 1)[0].strip().rstrip(",")
            if not s:
                continue
            member = s.split("=", 1)[0].strip()
            if member:
                vals.append(member)
        enums[ename] = vals
    return enums


def parse_hjson_sections(hj_text: str) -> dict[str, dict[str, str]]:
    """Parse `Configs: { <Section>: { ... } }` into section bodies and nested property blocks."""
    configs_m = re.search(r'\bConfigs\s*:\s*\{', hj_text)
    if not configs_m:
        return {}
    configs_blk = slice_brace_block(hj_text, configs_m.start())
    if not configs_blk:
        return {}

    inner = configs_blk[1:-1]
    sections: dict[str, dict[str, str]] = {}
    i, n = 0, len(inner)
    while i < n:
        m = re.search(r'(?m)^[ \t]*(\w+)\s*:\s*\{', inner[i:])
        if not m:
            break
        sec_name = m.group(1)
        sec_start = i + m.start()
        sec_blk = slice_brace_block(inner, sec_start)
        if not sec_blk:
            break
        sec_inner = sec_blk[1:-1]
        props: dict[str, str] = {"__raw__": sec_inner}
        j, mlen = 0, len(sec_inner)
        while j < mlen:
            pm = re.search(r'(?m)^[ \t]*(\w+)\s*:\s*\{', sec_inner[j:])
            if not pm:
                break
            pname = pm.group(1)
            p_start = j + pm.start()
            p_blk = slice_brace_block(sec_inner, p_start)
            if not p_blk:
                break
            props[pname] = p_blk[1:-1]
            j = sec_inner.find("{", p_start) + len(p_blk)
        sections[sec_name] = props
        i = inner.find("{", sec_start) + len(sec_blk)
    return sections


def check_hook_disposal(stripped: str, rel_file: str, aud: Auditor) -> None:
    """Verify every `new Hook(`, `new ILHook(`, and `new Detour(` has matching disposal."""
    alloc_re = re.compile(r'\bnew\s+(?:Hook|ILHook|Detour)\s*\(')
    if not alloc_re.search(stripped):
        return

    lines = stripped.splitlines()
    # 1. Named field assignments: `_fooHook = new Hook(...)` -> must dispose `_fooHook`
    for ln, line in enumerate(lines, 1):
        m = re.search(r'\b(_\w+)\s*=\s*new\s+(?:Hook|ILHook|Detour)\s*\(', line)
        if m:
            field_name = m.group(1)
            if not re.search(rf'\b{re.escape(field_name)}\s*\??\.\s*Dispose\s*\(', stripped):
                aud.error(
                    "HOOK_DISPOSE",
                    rel_file,
                    ln,
                    f"Hook field '{field_name}' allocated without matching {field_name}.Dispose()",
                )

    # 2. Collection additions: `_hooks.Add(new Hook(...))` -> must dispose elements of `_hooks`
    for ln, line in enumerate(lines, 1):
        m = re.search(r'\b(_\w+)\.Add\s*\(\s*new\s+(?:Hook|ILHook|Detour)\s*\(', line)
        if m:
            list_name = m.group(1)
            if not re.search(rf'\b{re.escape(list_name)}\s*\[[^\]]+\]\s*\??\.\s*Dispose\s*\(', stripped):
                aud.error(
                    "HOOK_DISPOSE",
                    rel_file,
                    ln,
                    f"Hook list '{list_name}' receives hooks without element .Dispose()",
                )

    # 3. AtomicPatchGroup.Commit(..., _ownedHooks) -> `_ownedHooks` must dispose elements
    for ln, line in enumerate(lines, 1):
        m = re.search(r'\.Commit\s*\([^,]+,[^,]+,\s*(_\w+)', line)
        if m:
            owner_list = m.group(1)
            if not re.search(rf'\b{re.escape(owner_list)}\s*\[[^\]]+\]\s*\??\.\s*Dispose\s*\(', stripped):
                aud.error(
                    "HOOK_DISPOSE",
                    rel_file,
                    ln,
                    f"AtomicPatchGroup owner list '{owner_list}' never disposes committed hooks",
                )

    # 4. General fallback: any file allocating Hook/ILHook/Detour must call .Dispose()
    if not re.search(r'\.Dispose\s*\(', stripped):
        first_ln = next(
            (ln for ln, l in enumerate(lines, 1) if alloc_re.search(l)),
            1,
        )
        aud.error(
            "HOOK_DISPOSE",
            rel_file,
            first_ln,
            "new Hook/ILHook/Detour without any .Dispose() call",
        )


def check_cs0050(cs_stripped: dict[str, str], internal_types: set[str], mod_name: str, aud: Auditor) -> None:
    """Detect public members in public types exposing internal types using brace-depth scoping."""
    if not internal_types:
        return
    it_pat = re.compile(r'\b(' + "|".join(re.escape(t) for t in sorted(internal_types)) + r')\b')
    type_decl_re = re.compile(
        r'^(public|internal|private|protected)\s+(?:sealed\s+|static\s+|abstract\s+|partial\s+|readonly\s+|ref\s+)*'
        r'(?:class|struct|interface|record)\s+\w+'
    )
    member_pub_re = re.compile(r'^public\s+(?!enum\b|delegate\b)')

    for rel, stripped in cs_stripped.items():
        depth = 0
        # Stack of (brace_depth_of_type_body, is_public_type)
        vis_stack: list[tuple[int, bool]] = []
        pending_vis: bool | None = None

        for ln, raw in enumerate(stripped.splitlines(), 1):
            s = raw.strip()
            tm = type_decl_re.match(s)
            if tm:
                pending_vis = tm.group(1) == "public"
            elif vis_stack and vis_stack[-1][1] and member_pub_re.match(s):
                # Strip method body if on same line so local variables don't false-trigger
                sig = s.split("{", 1)[0].split("=>", 1)[0]
                m = it_pat.search(sig)
                if m:
                    aud.error(
                        "CS0050",
                        f"{mod_name}/{rel}",
                        ln,
                        f"Public member exposes internal type '{m.group(1)}': {sig.strip()}",
                    )

            for ch in raw:
                if ch == "{":
                    depth += 1
                    if pending_vis is not None:
                        vis_stack.append((depth, pending_vis))
                        pending_vis = None
                elif ch == "}":
                    while vis_stack and vis_stack[-1][0] == depth:
                        vis_stack.pop()
                    depth = max(0, depth - 1)


def check_append_only_enums(
    root: str,
    mod_name: str,
    current_enums: dict[str, list[str]],
    base_ref: str | None,
    aud: Auditor,
) -> str | None:
    """Compare enum member order against the latest v* tag (or explicit base_ref)."""
    ref = base_ref
    if not ref:
        try:
            r = subprocess.run(
                ["git", "-C", root, "tag", "--list", "v*", "--sort=-v:refname"],
                capture_output=True,
                text=True,
                timeout=10,
            )
            if r.returncode != 0:
                return None
            tags = [t.strip() for t in r.stdout.splitlines() if t.strip()]
            if not tags:
                return None
            ref = tags[0]
        except Exception:
            return None

    r = subprocess.run(
        ["git", "-C", root, "show", f"{ref}:{mod_name}/OptimizerConfig.cs"],
        capture_output=True,
        text=True,
        timeout=10,
    )
    if r.returncode != 0:
        if base_ref:
            aud.error(
                "ENUM_COMPAT",
                f"{mod_name}/OptimizerConfig.cs",
                0,
                f"Could not read {mod_name}/OptimizerConfig.cs from git ref '{ref}'",
            )
        return None

    old_enums = parse_enums(r.stdout)
    for ename, old_vals in old_enums.items():
        if ename not in current_enums:
            aud.error(
                "ENUM_COMPAT",
                f"{mod_name}/OptimizerConfig.cs",
                0,
                f"Enum '{ename}' from {ref} was removed (breaks saved JSON configs)",
            )
            continue
        new_vals = current_enums[ename]
        if len(new_vals) < len(old_vals):
            aud.error(
                "ENUM_COMPAT",
                f"{mod_name}/OptimizerConfig.cs",
                0,
                f"Enum '{ename}' shrank vs {ref}: {old_vals} -> {new_vals}",
            )
            continue
        for idx, old_member in enumerate(old_vals):
            if new_vals[idx] != old_member:
                aud.error(
                    "ENUM_COMPAT",
                    f"{mod_name}/OptimizerConfig.cs",
                    0,
                    f"Enum '{ename}' ordinal {idx} changed vs {ref}: expected '{old_member}', got '{new_vals[idx]}' (append new values at the end only)",
                )
                break
    return ref


def audit_ultra_optimizer(root: str = ROOT, base_ref: str | None = None, check_git: bool = True) -> tuple[Auditor, str]:
    aud = Auditor(root)
    mod_name = "UltraOptimizer"
    mod_dir = os.path.join(root, mod_name)
    if not os.path.isdir(mod_dir):
        aud.error("LAYOUT", mod_name, 0, "UltraOptimizer/ directory not found")
        return aud, ""

    # 1. build.txt
    bt_rel = f"{mod_name}/build.txt"
    bt_path = os.path.join(mod_dir, "build.txt")
    if not os.path.isfile(bt_path):
        aud.error("BUILD_TXT", bt_rel, 0, "build.txt not found")
    else:
        with open(bt_path, "r", encoding="utf-8") as f:
            bt = f.read()
        if "side = Client" not in bt:
            aud.error("BUILD_TXT", bt_rel, 1, "build.txt must declare side = Client")
        sa_m = re.search(r'^sortAfter\s*=\s*(.+)$', bt, re.M)
        if not sa_m:
            aud.error("BUILD_TXT", bt_rel, 1, "build.txt missing sortAfter")
        else:
            sort_items = [x.strip() for x in sa_m.group(1).split(",") if x.strip()]
            if mod_name in sort_items:
                aud.error("BUILD_TXT", bt_rel, 1, "build.txt lists UltraOptimizer in its own sortAfter")
            if "Daybreak" not in sort_items or "FargowiltasSouls" not in sort_items:
                aud.error("BUILD_TXT", bt_rel, 1, "build.txt missing Daybreak/FargowiltasSouls in sortAfter")
            if len(sort_items) != len(set(sort_items)):
                aud.error("BUILD_TXT", bt_rel, 1, "build.txt contains duplicate sortAfter entries")

    # 2. Load .cs and .hjson files
    cs_files: dict[str, str] = {}
    cs_stripped: dict[str, str] = {}
    hjson_files: dict[str, str] = {}
    for dp, _, fns in os.walk(mod_dir):
        if any(part in ("bin", "obj") for part in dp.split(os.sep)):
            continue
        for fn in sorted(fns):
            full = os.path.join(dp, fn)
            rel = os.path.relpath(full, mod_dir).replace("\\", "/")
            if fn.endswith(".cs"):
                with open(full, "r", encoding="utf-8") as f:
                    txt = f.read()
                cs_files[rel] = txt
                cs_stripped[rel] = strip_cs_comments_and_strings(txt)
            elif fn.endswith(".hjson"):
                with open(full, "r", encoding="utf-8") as f:
                    hjson_files[rel] = f.read()

    internal_types: set[str] = set()
    interp_compile = 0

    for rel, txt in cs_files.items():
        rel_full = f"{mod_name}/{rel}"
        stripped = cs_stripped[rel]
        check_cs_balance(stripped, rel_full, aud)

        # AOT Compile() check: every .Compile(...) call must pass OptimizerCache.PreferInterpretedExpressions
        for m in re.finditer(r'\.Compile\s*\(([^)]*)\)', stripped):
            arg = m.group(1).strip()
            ln = stripped.count("\n", 0, m.start()) + 1
            if arg == "OptimizerCache.PreferInterpretedExpressions":
                interp_compile += 1
            else:
                aud.error(
                    "AOT_COMPILE",
                    rel_full,
                    ln,
                    f"Unsafe .Compile({arg}) -- must pass OptimizerCache.PreferInterpretedExpressions",
                )

        ls = txt.splitlines()
        sls = stripped.splitlines()
        for ln, l in enumerate(ls, 1):
            s = l.strip()
            if not s.startswith("//") and any(ord(c) > 127 for c in l):
                aud.error("ASCII", rel_full, ln, "Non-ASCII character in C# code")
            sl = sls[ln - 1].strip()
            if sl and not sl.startswith(("namespace ", "using ", "[Header(")):
                if re.search(r'(?<!global::)\bUltraOptimizer\.', sl):
                    aud.error("CS0426", rel_full, ln, f"Bare UltraOptimizer.* ref (use global::UltraOptimizer.*): {s}")
            if "UltraOptimizerPreview" in l and '"UltraOptimizerPreview"' not in l:
                aud.error("STALE_REF", rel_full, ln, "Stale UltraOptimizerPreview reference")
            if re.search(r'/uop\b', l, re.I):
                aud.error("STALE_REF", rel_full, ln, "Stale /uop command reference")

        for m in re.finditer(
            r'\binternal\s+(?:sealed\s+|static\s+|abstract\s+)?(?:class|struct|interface|enum)\s+(\w+)',
            stripped,
        ):
            internal_types.add(m.group(1))

        if ": ModSystem" in stripped:
            on_adds = re.findall(r'\b(On_\w+\.\w+)\s*\+=', stripped)
            on_rems = re.findall(r'\b(On_\w+\.\w+)\s*-=', stripped)
            if sorted(on_adds) != sorted(on_rems):
                aud.error(
                    "ON_SYMMETRY",
                    rel_full,
                    1,
                    f"On_ subscribe/unsubscribe mismatch: += {sorted(on_adds)} vs -= {sorted(on_rems)}",
                )
            check_hook_disposal(stripped, rel_full, aud)
            for i, l in enumerate(sls, 1):
                m = re.search(r'public override \w+ (\w+)\(', l)
                if m and m.group(1) not in ("Unload", "OnWorldUnload", "OnWorldLoad"):
                    blk = "\n".join(sls[i - 1 : min(len(sls), i + 10)])
                    if "Main.dedServ" not in blk:
                        aud.error(
                            "DEDSERV",
                            rel_full,
                            i,
                            f"Missing Main.dedServ guard in {m.group(1)}()",
                        )

    check_cs0050(cs_stripped, internal_types, mod_name, aud)

    # 3. HJSON balance & pure ASCII
    for rel, hj in hjson_files.items():
        rel_full = f"{mod_name}/{rel}"
        if hj.count("{") != hj.count("}"):
            aud.error("HJSON_BALANCE", rel_full, 1, "Unbalanced HJSON braces")
        for ln, l in enumerate(hj.splitlines(), 1):
            if any(ord(c) >= 128 for c in l):
                aud.error("ASCII", rel_full, ln, "Non-ASCII character in HJSON")
                break

    # 4. Icons
    for icon, (ew, eh) in [("icon.png", (80, 80)), ("icon_small.png", (30, 30))]:
        p = os.path.join(mod_dir, icon)
        if not os.path.isfile(p):
            aud.error("ICON", f"{mod_name}/{icon}", 0, "Missing icon file")
            continue
        with open(p, "rb") as f:
            raw = f.read()
        if not (raw[:8] == PNG_SIG and struct.unpack(">II", raw[16:24]) == (ew, eh)):
            aud.error("ICON", f"{mod_name}/{icon}", 0, f"Expected {ew}x{eh} PNG")

    # 5. Config / Cache / HJSON / Equals / GetHashCode / NeedsReload / Enum parity
    cfg_rel = f"{mod_name}/OptimizerConfig.cs"
    oc_rel = f"{mod_name}/OptimizerCache.cs"
    hj_rel = f"{mod_name}/Localization/en-US_Mods.UltraOptimizer.hjson"

    cfg_t = cs_files.get("OptimizerConfig.cs", "")
    oc_t = cs_files.get("OptimizerCache.cs", "")
    hj_t = hjson_files.get("Localization/en-US_Mods.UltraOptimizer.hjson", "")
    if not cfg_t or not oc_t or not hj_t:
        aud.error("CONFIG", cfg_rel, 0, "Missing OptimizerConfig.cs, OptimizerCache.cs, or en-US HJSON")
        return aud, ""

    hj_sections = parse_hjson_sections(hj_t)
    enums = parse_enums(cfg_t)

    # Scoped enum label check inside Configs.<EnumName>
    for ename, vals in enums.items():
        sec = hj_sections.get(ename)
        if not sec:
            aud.error("HJSON_ENUM", hj_rel, 1, f"Missing Configs.{ename} section in HJSON")
            continue
        raw_sec = sec["__raw__"]
        for v in vals:
            if not re.search(rf'(?m)^\s*{re.escape(v)}\.Label\s*:', raw_sec):
                aud.error("HJSON_ENUM", hj_rel, 1, f"Missing {v}.Label inside Configs.{ename}")

    checked_tag = None
    if check_git:
        checked_tag = check_append_only_enums(root, mod_name, enums, base_ref, aud)

    oc_inits = {
        m.group(1): m.group(2).strip()
        for m in re.finditer(r'public static (?:[\w<>?]+) (\w+)\s*=\s*([^;]+);', oc_t)
    }
    sync_s = oc_t.index("public static void SyncFromConfig")
    sync_body = oc_t[sync_s : oc_t.index("ConfigLoaded = true;", sync_s)]
    reset_body = oc_t[oc_t.index("public static void Reset()") :]
    reset_assigns = {
        m.group(1): m.group(2).strip()
        for m in re.finditer(r'^\s*(\w+)\s*=\s*([^;]+);', reset_body, re.M)
    }

    lines = cfg_t.splitlines()
    cur_cls: str | None = None
    rr_names: set[str] = set()
    leaf = 0
    subpage_props: dict[str, list[str]] = {}

    for i, l in enumerate(lines):
        cm = re.match(r'\s*public class (\w+)', l)
        if cm:
            cur_cls = cm.group(1)
            if cur_cls.endswith("Settings"):
                subpage_props[cur_cls] = []
        pm = re.match(r'\s*public ([\w<>?]+) (\w+) \{ get; set; \}(.*)', l)
        if pm and cur_cls:
            ptype, pname, rest = pm.group(1), pm.group(2), pm.group(3)
            ln = i + 1
            is_subpage_ref = ptype.endswith("Settings")
            if not is_subpage_ref:
                leaf += 1
                if cur_cls in subpage_props:
                    subpage_props[cur_cls].append(pname)

            j, attrs = i - 1, []
            while j >= 0 and lines[j].strip().startswith("["):
                attrs.append(lines[j].strip())
                j -= 1
            astr = "\n".join(attrs)
            dv_m = re.search(r'\[DefaultValue\((.+?)\)\]', astr)
            init_m = re.search(r'=\s*(.+?);', rest)

            if dv_m and init_m:
                if dv_m.group(1).replace(" ", "") != init_m.group(1).replace(" ", ""):
                    aud.error("CONFIG_DEFAULT", cfg_rel, ln, f"DefaultValue mismatch on {pname}")

            if not is_subpage_ref:
                init_val = init_m.group(1).replace(" ", "") if init_m else ""
                if pname not in oc_inits or oc_inits[pname].replace(" ", "") != init_val:
                    aud.error("CACHE_INIT", oc_rel, 1, f"OptimizerCache init mismatch on {pname}")
                if pname not in reset_assigns or reset_assigns[pname].replace(" ", "") != init_val:
                    aud.error("CACHE_RESET", oc_rel, 1, f"OptimizerCache.Reset() mismatch on {pname}")
                if not re.search(rf'\b{re.escape(pname)}\s*=\s*[^;]*\.{re.escape(pname)}\b', sync_body):
                    aud.error("CACHE_SYNC", oc_rel, 1, f"OptimizerCache.SyncFromConfig() missing assignment for {pname}")

            if "[ReloadRequired]" in astr:
                rr_names.add(pname)

            # Scoped HJSON Label + Tooltip check under Configs.<cur_cls>.<pname>
            cls_sec = hj_sections.get(cur_cls)
            if not cls_sec or pname not in cls_sec:
                aud.error("HJSON_PROP", hj_rel, 1, f"Missing Configs.{cur_cls}.{pname} block in HJSON")
            else:
                prop_blk = cls_sec[pname]
                if not re.search(r'(?m)^\s*Label\s*:', prop_blk):
                    aud.error("HJSON_PROP", hj_rel, 1, f"Missing Label in Configs.{cur_cls}.{pname}")
                if not re.search(r'(?m)^\s*Tooltip\s*:', prop_blk):
                    aud.error("HJSON_PROP", hj_rel, 1, f"Missing Tooltip in Configs.{cur_cls}.{pname}")

    # Brace-matched NeedsReload check
    nr_m = re.search(r'public override bool NeedsReload\s*\([^)]*\)', cfg_t)
    if not nr_m:
        aud.error("RELOAD_PARITY", cfg_rel, 1, "Missing NeedsReload(ModConfig) method")
    else:
        nr_blk = slice_brace_block(cfg_t, nr_m.end())
        if not nr_blk:
            aud.error("RELOAD_PARITY", cfg_rel, 1, "Could not parse NeedsReload body")
        else:
            nr_checked = set(re.findall(r'(\w+)\s*!=\s*next\.', nr_blk))
            if rr_names != nr_checked:
                aud.error(
                    "RELOAD_PARITY",
                    cfg_rel,
                    cfg_t.count("\n", 0, nr_m.start()) + 1,
                    f"ReloadRequired mismatch: attrs={sorted(rr_names)} vs NeedsReload={sorted(nr_checked)}",
                )

    # Sub-page Equals() & GetHashCode() parity
    for cls_name, props in subpage_props.items():
        cls_m = re.search(rf'public class {re.escape(cls_name)}\b', cfg_t)
        if not cls_m:
            continue
        cls_blk = slice_brace_block(cfg_t, cls_m.end())
        if not cls_blk:
            continue
        cls_line = cfg_t.count("\n", 0, cls_m.start()) + 1

        eq_m = re.search(r'public override bool Equals\s*\([^)]*\)', cls_blk)
        eq_blk = slice_brace_block(cls_blk, eq_m.end()) if eq_m else None
        if not eq_blk:
            aud.error("SUBPAGE_EQUALS", cfg_rel, cls_line, f"{cls_name} missing Equals(object)")
        else:
            for p in props:
                if not re.search(rf'\b{re.escape(p)}\s*==\s*\w+\.{re.escape(p)}\b', eq_blk):
                    aud.error("SUBPAGE_EQUALS", cfg_rel, cls_line, f"{cls_name}.Equals() missing comparison for {p}")

        hc_m = re.search(r'public override int GetHashCode\s*\(\s*\)', cls_blk)
        hc_blk = slice_brace_block(cls_blk, hc_m.end()) if hc_m else None
        if not hc_blk:
            aud.error("SUBPAGE_HASH", cfg_rel, cls_line, f"{cls_name} missing GetHashCode()")
        else:
            for p in props:
                if not re.search(rf'\.Add\s*\(\s*{re.escape(p)}\s*\)', hc_blk):
                    aud.error("SUBPAGE_HASH", cfg_rel, cls_line, f"{cls_name}.GetHashCode() missing hc.Add({p})")

    tag_note = f" | enums vs {checked_tag} OK" if checked_tag else ""
    summary = (
        f"[PASS] {mod_name}: {len(cs_files)} C# files | 0 unsafe .Compile() | 0 CS0050/CS0426 | "
        f"dedServ+On_+hooks+build.txt+icons OK | {leaf}/{leaf} config+enum+tooltip+Equals/Hash parity | "
        f"{len(rr_names)}/{len(rr_names)} ReloadRequired | {interp_compile} AOT Compile(){tag_note}"
    )
    return aud, summary


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Static auditor for UltraOptimizer")
    parser.add_argument("--root", default=ROOT, help="Workspace root containing UltraOptimizer/")
    parser.add_argument("--base-ref", default=None, help="Git ref/tag to check append-only enums against")
    parser.add_argument("--no-git", action="store_true", help="Skip git append-only enum check")
    args = parser.parse_args(argv)

    aud, summary = audit_ultra_optimizer(root=args.root, base_ref=args.base_ref, check_git=not args.no_git)
    if aud.errors:
        aud.emit_errors()
        print(f"AUDIT FAILED ({len(aud.errors)} error(s)).", file=sys.stderr)
        return 1
    print(summary)
    print("ALL AUDITS PASSED.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
