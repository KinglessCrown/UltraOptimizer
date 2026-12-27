#!/usr/bin/env python3
"""Deep static auditor for UltraOptimizer (zero external deps)."""
import os
import re
import struct

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PNG_SIG = b"\x89PNG\r\n\x1a\n"


def check_cs_balance(text: str, fname: str) -> None:
    depth_b = depth_p = depth_s = 0
    in_str = in_verb = in_char = in_lc = in_bc = False
    i, n, line = 0, len(text), 1
    while i < n:
        ch = text[i]
        nxt = text[i + 1] if i + 1 < n else ""
        if ch == "\n":
            line += 1
        if in_lc:
            if ch == "\n":
                in_lc = False
        elif in_bc:
            if ch == "*" and nxt == "/":
                in_bc = False
                i += 1
        elif in_verb:
            if ch == '"' and nxt == '"':
                i += 1
            elif ch == '"':
                in_verb = False
        elif in_str:
            if ch == "\\":
                i += 1
            elif ch == '"':
                in_str = False
        elif in_char:
            if ch == "\\":
                i += 1
            elif ch == "'":
                in_char = False
        else:
            if ch == "/" and nxt == "/":
                in_lc = True
                i += 1
            elif ch == "/" and nxt == "*":
                in_bc = True
                i += 1
            elif ch == "@" and nxt == '"':
                in_verb = True
                i += 1
            elif ch == '"':
                in_str = True
            elif ch == "'":
                in_char = True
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
            raise AssertionError(f"Negative bracket depth at L{line} in {fname}")
        i += 1
    if depth_b != 0 or depth_p != 0 or depth_s != 0:
        raise AssertionError(f"Unbalanced brackets in {fname}: {{}}={depth_b}, ()={depth_p}, []={depth_s}")


def audit_ultra_optimizer() -> None:
    mod_name = "UltraOptimizer"
    mod_dir = os.path.join(ROOT, mod_name)
    assert os.path.isdir(mod_dir), "UltraOptimizer/ directory not found"

    bt_path = os.path.join(mod_dir, "build.txt")
    with open(bt_path, "r", encoding="utf-8") as f:
        bt = f.read()
    assert "side = Client" in bt, "build.txt must declare side = Client"
    sa_m = re.search(r'^sortAfter\s*=\s*(.+)$', bt, re.M)
    assert sa_m, "build.txt missing sortAfter"
    sort_items = [x.strip() for x in sa_m.group(1).split(",") if x.strip()]
    assert mod_name not in sort_items, "build.txt lists UltraOptimizer in its own sortAfter"
    assert "Daybreak" in sort_items and "FargowiltasSouls" in sort_items, "build.txt missing Daybreak/FargowiltasSouls in sortAfter"

    cs_files = {}
    hjson_files = {}
    for dp, _, fns in os.walk(mod_dir):
        if any(part in ("bin", "obj") for part in dp.split(os.sep)):
            continue
        for fn in sorted(fns):
            full = os.path.join(dp, fn)
            rel = os.path.relpath(full, mod_dir).replace("\\", "/")
            if fn.endswith(".cs"):
                with open(full, "r", encoding="utf-8") as f:
                    cs_files[rel] = f.read()
            elif fn.endswith(".hjson"):
                with open(full, "r", encoding="utf-8") as f:
                    hjson_files[rel] = f.read()

    internal_types = set()
    plain_compile = 0
    interp_compile = 0
    bare_ns = []

    for rel, txt in cs_files.items():
        check_cs_balance(txt, f"{mod_name}/{rel}")
        plain_compile += txt.count(".Compile()")
        interp_compile += txt.count(".Compile(OptimizerCache.PreferInterpretedExpressions)")
        ls = txt.splitlines()
        for ln, l in enumerate(ls, 1):
            s = l.strip()
            if not s.startswith("//") and any(ord(c) > 127 for c in l):
                raise AssertionError(f"Non-ASCII code in {mod_name}/{rel}:L{ln}")
            if not s.startswith(("//", "namespace ", "using ", "[Header(")):
                no_str = re.sub(r'"(?:\\.|[^"\\])*"', '""', s)
                if re.search(r'(?<!global::)\bUltraOptimizer\.', no_str):
                    bare_ns.append((rel, ln, s))
            if "UltraOptimizerPreview" in l and '"UltraOptimizerPreview"' not in l:
                raise AssertionError(f"Stale UltraOptimizerPreview ref in {mod_name}/{rel}:L{ln}")
            if re.search(r'/uop\b', l, re.I):
                raise AssertionError(f"Stale /uop ref in {mod_name}/{rel}:L{ln}")
        for m in re.finditer(r'\binternal\s+(?:sealed\s+|static\s+|abstract\s+)?(?:class|struct|interface|enum)\s+(\w+)', txt):
            internal_types.add(m.group(1))
        if ": ModSystem" in txt:
            on_adds = re.findall(r'\b(On_\w+\.\w+)\s*\+=', txt)
            on_rems = re.findall(r'\b(On_\w+\.\w+)\s*-=', txt)
            if sorted(on_adds) != sorted(on_rems):
                raise AssertionError(f"On_ subscribe/unsubscribe mismatch in {mod_name}/{rel}")
            if "new Hook(" in txt and ".Dispose()" not in txt:
                raise AssertionError(f"new Hook() without Dispose() in {mod_name}/{rel}")
            for i, l in enumerate(ls, 1):
                m = re.search(r'public override \w+ (\w+)\(', l)
                if m and m.group(1) not in ("Unload", "OnWorldUnload", "OnWorldLoad"):
                    blk = "\n".join(ls[i - 1:min(len(ls), i + 10)])
                    if "Main.dedServ" not in blk:
                        raise AssertionError(f"Missing Main.dedServ guard in {mod_name}/{rel}:L{i} ({m.group(1)})")

    assert plain_compile == 0, f"Found {plain_compile} plain .Compile() call(s)"
    assert not bare_ns, f"CS0426 bare namespace refs: {bare_ns}"

    for rel, txt in cs_files.items():
        in_public = False
        for ln, line in enumerate(txt.splitlines(), 1):
            s = line.strip()
            if re.match(r'^public\s+(?:sealed\s+|static\s+|abstract\s+)?(?:class|struct|interface)\s+', s):
                in_public = True
            elif re.match(r'^internal\s+(?:sealed\s+|static\s+|abstract\s+)?(?:class|struct|interface)\s+', s):
                in_public = False
            elif in_public and s.startswith("public "):
                for it in internal_types:
                    if re.search(rf'\b{it}\b', s):
                        raise AssertionError(f"CS0050 in {mod_name}/{rel}:L{ln}: {s}")

    for rel, hj in hjson_files.items():
        assert hj.count("{") == hj.count("}"), f"Unbalanced HJSON braces in {mod_name}/{rel}"
        assert all(ord(c) < 128 for c in hj), f"Non-ASCII in {mod_name}/{rel}"

    for icon, (ew, eh) in [("icon.png", (80, 80)), ("icon_small.png", (30, 30))]:
        p = os.path.join(mod_dir, icon)
        with open(p, "rb") as f:
            raw = f.read()
        assert raw[:8] == PNG_SIG and struct.unpack(">II", raw[16:24]) == (ew, eh), f"Bad icon {mod_name}/{icon}"

    cfg_t = cs_files["OptimizerConfig.cs"]
    oc_t = cs_files["OptimizerCache.cs"]
    hj_t = hjson_files["Localization/en-US_Mods.UltraOptimizer.hjson"]

    for em in re.finditer(r'public enum (\w+)\s*\{([^}]+)\}', cfg_t):
        ename = em.group(1)
        vals = [v.strip().rstrip(",") for v in em.group(2).splitlines() if v.strip() and not v.strip().startswith("//")]
        for v in vals:
            assert f"{v}.Label:" in hj_t, f"HJSON missing {ename}.{v}.Label"

    oc_inits = {m.group(1): m.group(2).strip() for m in re.finditer(r'public static (?:[\w<>?]+) (\w+)\s*=\s*([^;]+);', oc_t)}
    sync_s = oc_t.index("public static void SyncFromConfig")
    sync_body = oc_t[sync_s:oc_t.index("ConfigLoaded = true;", sync_s)]
    reset_body = oc_t[oc_t.index("public static void Reset()"):]
    reset_assigns = {m.group(1): m.group(2).strip() for m in re.finditer(r'^\s*(\w+)\s*=\s*([^;]+);', reset_body, re.M)}

    lines = cfg_t.splitlines()
    cur_cls, rr_names, leaf = None, set(), 0
    for i, l in enumerate(lines):
        cm = re.match(r'\s*public class (\w+)', l)
        if cm:
            cur_cls = cm.group(1)
        pm = re.match(r'\s*public ([\w<>?]+) (\w+) \{ get; set; \}(.*)', l)
        if pm and cur_cls:
            ptype, pname, rest = pm.group(1), pm.group(2), pm.group(3)
            if not ptype.endswith("Settings"):
                leaf += 1
            j, attrs = i - 1, []
            while j >= 0 and lines[j].strip().startswith("["):
                attrs.append(lines[j].strip())
                j -= 1
            astr = "\n".join(attrs)
            dv_m = re.search(r'\[DefaultValue\((.+?)\)\]', astr)
            init_m = re.search(r'=\s*(.+?);', rest)
            if dv_m and init_m:
                assert dv_m.group(1).replace(" ", "") == init_m.group(1).replace(" ", ""), f"DefaultValue mismatch on {pname}"
            if not ptype.endswith("Settings"):
                assert pname in oc_inits and oc_inits[pname].replace(" ", "") == init_m.group(1).replace(" ", ""), f"Cache init mismatch on {pname}"
                assert pname in reset_assigns and reset_assigns[pname].replace(" ", "") == init_m.group(1).replace(" ", ""), f"Reset mismatch on {pname}"
                assert f".{pname}" in sync_body or f" {pname} =" in sync_body, f"SyncFromConfig mismatch on {pname}"
            if "[ReloadRequired]" in astr:
                rr_names.add(pname)
            assert f"\t\t{pname}: {{" in hj_t, f"HJSON missing {pname}"

    nr_s = cfg_t.index("public override bool NeedsReload")
    nr_checked = set(re.findall(r'(\w+)\s*!=\s*next\.', cfg_t[nr_s:cfg_t.index("}", nr_s)]))
    assert rr_names == nr_checked, f"ReloadRequired mismatch: {rr_names} vs {nr_checked}"

    print(
        f"[PASS] {mod_name}: {len(cs_files)} C# files | 0 plain .Compile() | 0 CS0050/CS0426 | "
        f"dedServ+On_+build.txt+icons OK | {leaf}/{leaf} config+enum parity | "
        f"{len(rr_names)}/{len(rr_names)} ReloadRequired | {interp_compile} AOT Compile()"
    )


if __name__ == "__main__":
    audit_ultra_optimizer()
    print("ALL AUDITS PASSED.")
