#!/usr/bin/env python3
"""Self-test suite for scripts/audit_mod.py (zero external deps)."""
import os
import struct
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import audit_mod  # noqa: E402


def _make_png(w: int, h: int) -> bytes:
    return b"\x89PNG\r\n\x1a\n" + struct.pack(">I4sII", 13, b"IHDR", w, h) + b"\x00" * 16


def _write(base: str, rel: str, content: str | bytes) -> None:
    p = os.path.join(base, rel)
    os.makedirs(os.path.dirname(p), exist_ok=True)
    if isinstance(content, bytes):
        with open(p, "wb") as f:
            f.write(content)
    else:
        with open(p, "w", encoding="utf-8") as f:
            f.write(content)


def _create_clean_fixture(base: str) -> None:
    _write(
        base,
        "UltraOptimizer/build.txt",
        "displayName = UltraOptimizer\nversion = 1.0.0.0\nside = Client\nsortAfter = Daybreak, FargowiltasSouls\n",
    )
    _write(base, "UltraOptimizer/icon.png", _make_png(80, 80))
    _write(base, "UltraOptimizer/icon_small.png", _make_png(30, 30))

    _write(
        base,
        "UltraOptimizer/OptimizerConfig.cs",
        """using System;
using System.ComponentModel;
using Terraria.ModLoader.Config;

namespace UltraOptimizer
{
    public enum FirstMode
    {
        Auto,
        Off
    }

    public enum SecondMode
    {
        Auto,
        On
    }

    public class UltraOptimizerConfig : ModConfig
    {
        public override bool NeedsReload(ModConfig pendingConfig)
        {
            if (pendingConfig is not UltraOptimizerConfig next)
            {
                return false;
            }
            return Sub.NeedReloadFlag != next.Sub.NeedReloadFlag;
        }

        [DefaultValue(FirstMode.Auto)]
        public FirstMode Foo { get; set; } = FirstMode.Auto;

        [DefaultValue(SecondMode.Auto)]
        public SecondMode FooBar { get; set; } = SecondMode.Auto;

        public SubPageSettings Sub { get; set; } = new();
    }

    public class SubPageSettings
    {
        [DefaultValue(true)]
        [ReloadRequired]
        public bool NeedReloadFlag { get; set; } = true;

        [DefaultValue(false)]
        public bool ExtraFlag { get; set; } = false;

        public override bool Equals(object obj)
        {
            return obj is SubPageSettings o &&
                NeedReloadFlag == o.NeedReloadFlag &&
                ExtraFlag == o.ExtraFlag;
        }

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(NeedReloadFlag);
            hc.Add(ExtraFlag);
            return hc.ToHashCode();
        }
    }
}
""",
    )

    _write(
        base,
        "UltraOptimizer/OptimizerCache.cs",
        """namespace UltraOptimizer
{
    public static class OptimizerCache
    {
        public static bool PreferInterpretedExpressions => false;
        public static bool ConfigLoaded;
        public static FirstMode Foo = FirstMode.Auto;
        public static SecondMode FooBar = SecondMode.Auto;
        public static bool NeedReloadFlag = true;
        public static bool ExtraFlag = false;

        public static void SyncFromConfig(UltraOptimizerConfig cfg)
        {
            Foo = cfg.Foo;
            FooBar = cfg.FooBar;
            NeedReloadFlag = cfg.Sub.NeedReloadFlag;
            ExtraFlag = cfg.Sub.ExtraFlag;
            ConfigLoaded = true;
        }

        public static void Reset()
        {
            Foo = FirstMode.Auto;
            FooBar = SecondMode.Auto;
            NeedReloadFlag = true;
            ExtraFlag = false;
        }
    }
}
""",
    )

    _write(
        base,
        "UltraOptimizer/Localization/en-US_Mods.UltraOptimizer.hjson",
        """Configs: {
\tFirstMode: {
\t\tTooltip: ""
\t\tAuto.Label: Auto
\t\tOff.Label: Off
\t}

\tSecondMode: {
\t\tTooltip: ""
\t\tAuto.Label: Auto
\t\tOn.Label: On
\t}

\tUltraOptimizerConfig: {
\t\tFoo: {
\t\t\tLabel: Foo
\t\t\tTooltip: Foo tip
\t\t}
\t\tFooBar: {
\t\t\tLabel: FooBar
\t\t\tTooltip: FooBar tip
\t\t}
\t\tSub: {
\t\t\tLabel: Sub
\t\t\tTooltip: Sub tip
\t\t}
\t}

\tSubPageSettings: {
\t\tNeedReloadFlag: {
\t\t\tLabel: NeedReloadFlag
\t\t\tTooltip: Reload tip
\t\t}
\t\tExtraFlag: {
\t\t\tLabel: ExtraFlag
\t\t\tTooltip: Extra tip
\t\t}
\t}
}
""",
    )

    _write(
        base,
        "UltraOptimizer/Systems/SampleSystem.cs",
        """using System;
using System.Collections.Generic;
using Terraria;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    public class SampleSystem : ModSystem
    {
        private static IDisposable _myHook;
        private static readonly List<IDisposable> _ownedHooks = new();

        public override void PostSetupContent()
        {
            if (Main.dedServ) return;
            var fn = expr.Compile(OptimizerCache.PreferInterpretedExpressions);
            _myHook = new Hook(m, d);
            group.Add(new ILHook(m2, il));
            group.Commit("Test.Id", "Mod", _ownedHooks);
        }

        public override void Unload()
        {
            _myHook?.Dispose();
            for (int i = 0; i < _ownedHooks.Count; i++) _ownedHooks[i]?.Dispose();
        }
    }
}
""",
    )


def _rules(aud: audit_mod.Auditor) -> set[str]:
    return {e[0] for e in aud.errors}


def run_tests() -> None:
    # 1. Clean baseline passes
    with tempfile.TemporaryDirectory() as tmp:
        _create_clean_fixture(tmp)
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=False)
        assert not aud.errors, f"Clean fixture failed: {aud.errors}"

    # 2. Scoped enum .Label check catches missing SecondMode.Auto.Label even though FirstMode.Auto.Label exists
    with tempfile.TemporaryDirectory() as tmp:
        _create_clean_fixture(tmp)
        hj_p = os.path.join(tmp, "UltraOptimizer/Localization/en-US_Mods.UltraOptimizer.hjson")
        hj = open(hj_p, encoding="utf-8").read()
        idx = hj.index("SecondMode:")
        hj = hj[:idx] + hj[idx:].replace("\t\tAuto.Label: Auto\n", "", 1)
        open(hj_p, "w", encoding="utf-8").write(hj)
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=False)
        assert "HJSON_ENUM" in _rules(aud), f"Expected HJSON_ENUM, got {aud.errors}"

    # 3. Missing Tooltip on config property caught
    with tempfile.TemporaryDirectory() as tmp:
        _create_clean_fixture(tmp)
        hj_p = os.path.join(tmp, "UltraOptimizer/Localization/en-US_Mods.UltraOptimizer.hjson")
        hj = open(hj_p, encoding="utf-8").read().replace("\t\t\tTooltip: Extra tip\n", "")
        open(hj_p, "w", encoding="utf-8").write(hj)
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=False)
        assert "HJSON_PROP" in _rules(aud), f"Expected HJSON_PROP, got {aud.errors}"

    # 4. Unsafe .Compile(false) and .Compile( ) caught
    with tempfile.TemporaryDirectory() as tmp:
        _create_clean_fixture(tmp)
        sp = os.path.join(tmp, "UltraOptimizer/Systems/SampleSystem.cs")
        txt = open(sp, encoding="utf-8").read().replace(
            ".Compile(OptimizerCache.PreferInterpretedExpressions)",
            ".Compile(false); var b = expr.Compile( )",
        )
        open(sp, "w", encoding="utf-8").write(txt)
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=False)
        compile_errs = [e for e in aud.errors if e[0] == "AOT_COMPILE"]
        assert len(compile_errs) == 2, f"Expected 2 AOT_COMPILE errors, got {aud.errors}"

    # 5. Leaked named hook field and leaked ILHook owner list caught
    with tempfile.TemporaryDirectory() as tmp:
        _create_clean_fixture(tmp)
        sp = os.path.join(tmp, "UltraOptimizer/Systems/SampleSystem.cs")
        txt = open(sp, encoding="utf-8").read().replace("_myHook?.Dispose();", "")
        open(sp, "w", encoding="utf-8").write(txt)
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=False)
        assert "HOOK_DISPOSE" in _rules(aud), f"Expected HOOK_DISPOSE for _myHook, got {aud.errors}"

    with tempfile.TemporaryDirectory() as tmp:
        _create_clean_fixture(tmp)
        sp = os.path.join(tmp, "UltraOptimizer/Systems/SampleSystem.cs")
        txt = open(sp, encoding="utf-8").read().replace(
            "for (int i = 0; i < _ownedHooks.Count; i++) _ownedHooks[i]?.Dispose();", ""
        )
        open(sp, "w", encoding="utf-8").write(txt)
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=False)
        assert "HOOK_DISPOSE" in _rules(aud), f"Expected HOOK_DISPOSE for _ownedHooks, got {aud.errors}"

    # 6. Prefix-collision SyncFromConfig bug caught (Foo missing while FooBar present)
    with tempfile.TemporaryDirectory() as tmp:
        _create_clean_fixture(tmp)
        oc_p = os.path.join(tmp, "UltraOptimizer/OptimizerCache.cs")
        txt = open(oc_p, encoding="utf-8").read().replace("            Foo = cfg.Foo;\n", "")
        open(oc_p, "w", encoding="utf-8").write(txt)
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=False)
        assert "CACHE_SYNC" in _rules(aud), f"Expected CACHE_SYNC, got {aud.errors}"

    # 7. Brace-matched NeedsReload catches missing check after an `if { ... }` block
    with tempfile.TemporaryDirectory() as tmp:
        _create_clean_fixture(tmp)
        cfg_p = os.path.join(tmp, "UltraOptimizer/OptimizerConfig.cs")
        txt = open(cfg_p, encoding="utf-8").read().replace(
            "return Sub.NeedReloadFlag != next.Sub.NeedReloadFlag;",
            "return false;",
        )
        open(cfg_p, "w", encoding="utf-8").write(txt)
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=False)
        assert "RELOAD_PARITY" in _rules(aud), f"Expected RELOAD_PARITY, got {aud.errors}"

    # 8. Missing field in SubPage Equals() and GetHashCode() caught
    with tempfile.TemporaryDirectory() as tmp:
        _create_clean_fixture(tmp)
        cfg_p = os.path.join(tmp, "UltraOptimizer/OptimizerConfig.cs")
        txt = open(cfg_p, encoding="utf-8").read().replace(
            " &&\n                ExtraFlag == o.ExtraFlag", ""
        ).replace("            hc.Add(ExtraFlag);\n", "")
        open(cfg_p, "w", encoding="utf-8").write(txt)
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=False)
        assert "SUBPAGE_EQUALS" in _rules(aud) and "SUBPAGE_HASH" in _rules(aud), f"Expected SUBPAGE_EQUALS+HASH, got {aud.errors}"

    # 9. CS0050 still fires in public class AFTER a nested internal class closes
    with tempfile.TemporaryDirectory() as tmp:
        _create_clean_fixture(tmp)
        _write(
            tmp,
            "UltraOptimizer/NestedVis.cs",
            """namespace UltraOptimizer
{
    public class OuterPub
    {
        internal class SecretThing { }
        public SecretThing LeakMe() => null;
    }
}
""",
        )
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=False)
        assert "CS0050" in _rules(aud), f"Expected CS0050 after nested internal class, got {aud.errors}"

    # 10. Git append-only enum check: reordering fails, appending passes
    with tempfile.TemporaryDirectory() as tmp:
        _create_clean_fixture(tmp)
        subprocess.run(["git", "-C", tmp, "init", "-q"], check=True)
        subprocess.run(["git", "-C", tmp, "config", "user.email", "test@example.com"], check=True)
        subprocess.run(["git", "-C", tmp, "config", "user.name", "Test"], check=True)
        subprocess.run(["git", "-C", tmp, "add", "."], check=True)
        subprocess.run(["git", "-C", tmp, "commit", "-q", "-m", "init"], check=True)
        subprocess.run(["git", "-C", tmp, "tag", "v1.0.0"], check=True)

        # Appending a value at the end + adding its HJSON label must PASS
        cfg_p = os.path.join(tmp, "UltraOptimizer/OptimizerConfig.cs")
        hj_p = os.path.join(tmp, "UltraOptimizer/Localization/en-US_Mods.UltraOptimizer.hjson")
        orig_cfg = open(cfg_p, encoding="utf-8").read()
        orig_hj = open(hj_p, encoding="utf-8").read()

        open(cfg_p, "w", encoding="utf-8").write(orig_cfg.replace("Off\n    }", "Off,\n        Extra\n    }"))
        open(hj_p, "w", encoding="utf-8").write(orig_hj.replace("\t\tOff.Label: Off\n", "\t\tOff.Label: Off\n\t\tExtra.Label: Extra\n"))
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=True)
        assert not aud.errors, f"Appending enum member should pass, got {aud.errors}"

        # Reordering enum values must FAIL with ENUM_COMPAT
        open(cfg_p, "w", encoding="utf-8").write(orig_cfg.replace("Auto,\n        Off", "Off,\n        Auto"))
        open(hj_p, "w", encoding="utf-8").write(orig_hj)
        aud, _ = audit_mod.audit_ultra_optimizer(root=tmp, check_git=True)
        assert "ENUM_COMPAT" in _rules(aud), f"Reordering enum should fail ENUM_COMPAT, got {aud.errors}"

    print("[PASS] All 10 audit_mod.py self-tests passed.")


if __name__ == "__main__":
    run_tests()
