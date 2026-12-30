#!/usr/bin/env python3
"""Download latest target-mod .tmod archives from Steam Workshop (and optional GitHub Releases).

Used by `.github/workflows/mod-compat-check.yml` and local compatibility checks.
Reads mod metadata (`modName`, `workshopId`, `githubReleaseRepo`) directly from
`scripts/mod_hook_contracts.json`.
"""

import argparse
import glob
import json
import os
import shutil
import subprocess
import sys
import time

TML_APP_ID = "1281930"


def run_cmd(cmd, timeout=300):
    try:
        proc = subprocess.run(
            cmd,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            timeout=timeout,
            check=False,
        )
        return proc.returncode, proc.stdout
    except subprocess.TimeoutExpired as exc:
        out = exc.stdout.decode("utf-8", errors="replace") if isinstance(exc.stdout, bytes) else (exc.stdout or "")
        return 124, out + "\n[TIMEOUT]"


def find_workshop_tmods(steam_root, workshop_id):
    item_dir = os.path.join(steam_root, "steamapps", "workshop", "content", TML_APP_ID, str(workshop_id))
    if not os.path.isdir(item_dir):
        return []
    return sorted(glob.glob(os.path.join(item_dir, "**", "*.tmod"), recursive=True))


def copy_tmods(src_paths, out_dir, mod_name):
    dest_dir = os.path.join(out_dir, mod_name)
    os.makedirs(dest_dir, exist_ok=True)
    copied = 0
    for idx, src in enumerate(src_paths):
        base = os.path.basename(src)
        parent = os.path.basename(os.path.dirname(src))
        # Preserve version subdir name when multiple .tmod files exist (e.g. 2022.9 vs 2026.7)
        dst_name = f"{parent}_{base}" if len(src_paths) > 1 else base
        dst = os.path.join(dest_dir, dst_name)
        if os.path.exists(dst):
            dst = os.path.join(dest_dir, f"{idx}_{dst_name}")
        shutil.copy2(src, dst)
        copied += 1
    return copied


def fetch_via_steamcmd(steamcmd, steam_root, mods, out_dir, batch_size=6):
    remaining = [m for m in mods if m.get("workshopId")]
    fetched = set()

    # Batch downloads first for speed
    for i in range(0, len(remaining), batch_size):
        batch = remaining[i : i + batch_size]
        cmd = [steamcmd, "+force_install_dir", steam_root, "+login", "anonymous"]
        for m in batch:
            cmd.extend(["+workshop_download_item", TML_APP_ID, str(m["workshopId"])])
        cmd.append("+quit")

        names = ", ".join(m["modName"] for m in batch)
        print(f"[steamcmd] Batch downloading: {names}", flush=True)
        rc, out = run_cmd(cmd, timeout=420)
        if rc != 0:
            tail = "\n".join(out.splitlines()[-12:])
            print(f"[steamcmd] Batch exited with code {rc}:\n{tail}", flush=True)

        for m in batch:
            tmods = find_workshop_tmods(steam_root, m["workshopId"])
            if tmods:
                n = copy_tmods(tmods, out_dir, m["modName"])
                print(f"[OK] {m['modName']} (workshop {m['workshopId']}): {n} .tmod file(s)", flush=True)
                fetched.add(m["modName"])

    # Retry individual misses once (Steam Workshop occasionally drops one item in a batch)
    missed = [m for m in remaining if m["modName"] not in fetched]
    for m in missed:
        print(f"[steamcmd] Retrying {m['modName']} (workshop {m['workshopId']})...", flush=True)
        time.sleep(2)
        cmd = [
            steamcmd,
            "+force_install_dir",
            steam_root,
            "+login",
            "anonymous",
            "+workshop_download_item",
            TML_APP_ID,
            str(m["workshopId"]),
            "+quit",
        ]
        rc, out = run_cmd(cmd, timeout=240)
        tmods = find_workshop_tmods(steam_root, m["workshopId"])
        if tmods:
            n = copy_tmods(tmods, out_dir, m["modName"])
            print(f"[OK] {m['modName']} (retry): {n} .tmod file(s)", flush=True)
            fetched.add(m["modName"])
        else:
            tail = "\n".join(out.splitlines()[-8:])
            print(f"[WARN] {m['modName']} Steam Workshop download failed (rc={rc}):\n{tail}", flush=True)

    return fetched


def fetch_github_fallback(mod, out_dir):
    repo = mod.get("githubReleaseRepo")
    if not repo or not shutil.which("gh"):
        return False
    dest_dir = os.path.join(out_dir, mod["modName"])
    os.makedirs(dest_dir, exist_ok=True)
    print(f"[gh] Fallback download for {mod['modName']} from {repo}...", flush=True)
    rc, out = run_cmd(
        ["gh", "release", "download", "-R", repo, "-p", "*.tmod", "-D", dest_dir, "--clobber"],
        timeout=180,
    )
    tmods = glob.glob(os.path.join(dest_dir, "*.tmod"))
    if rc == 0 and tmods:
        print(f"[OK] {mod['modName']} (GitHub Release fallback from {repo})", flush=True)
        return True
    print(f"[WARN] GitHub fallback failed for {mod['modName']} ({repo}): {out.strip()}", flush=True)
    return False


def main():
    ap = argparse.ArgumentParser(description="Fetch target .tmod archives for UltraOptimizer contract checks.")
    ap.add_argument("--contracts", required=True, help="Path to scripts/mod_hook_contracts.json")
    ap.add_argument("--out-dir", required=True, help="Directory to store downloaded .tmod files")
    ap.add_argument("--steam-root", default="/tmp/steamcmd_mods", help="Working directory for steamcmd workshop cache")
    ap.add_argument("--steamcmd", default="steamcmd", help="Path or command name of steamcmd")
    ap.add_argument("--mod", default="", help="Optional comma-separated modName filter")
    args = ap.parse_args()

    with open(args.contracts, "r", encoding="utf-8") as f:
        manifest = json.load(f)

    mods = manifest.get("mods", [])
    if args.mod.strip():
        wanted = {x.strip().lower() for x in args.mod.split(",") if x.strip()}
        mods = [m for m in mods if m["modName"].lower() in wanted]

    if not mods:
        print("No matching mods found in manifest.", file=sys.stderr)
        return 2

    os.makedirs(args.out_dir, exist_ok=True)
    os.makedirs(args.steam_root, exist_ok=True)

    fetched = set()
    steamcmd_bin = shutil.which(args.steamcmd) if not os.path.isabs(args.steamcmd) else (
        args.steamcmd if os.path.exists(args.steamcmd) else None
    )

    if steamcmd_bin:
        fetched |= fetch_via_steamcmd(steamcmd_bin, args.steam_root, mods, args.out_dir)
    else:
        print(f"[WARN] steamcmd not found ('{args.steamcmd}'); using GitHub Release fallbacks only.", flush=True)

    for m in mods:
        if m["modName"] not in fetched:
            if fetch_github_fallback(m, args.out_dir):
                fetched.add(m["modName"])

    print(f"\nFetched {len(fetched)}/{len(mods)} target mod(s).", flush=True)
    if len(fetched) == 0:
        print("ERROR: Could not fetch any target mods.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
