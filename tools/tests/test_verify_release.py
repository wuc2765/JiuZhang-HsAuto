import json
import os
import pathlib
import subprocess
import sys
import tempfile
import unittest

TOOLS_DIR = pathlib.Path(__file__).resolve().parent.parent
VERIFY_PY = TOOLS_DIR / "verify_release.py"
HSBUNDLE_PY = TOOLS_DIR / "hsbundle.py"
REAL_DECL = TOOLS_DIR / "antidetection-declarations.json"
REAL_MANIFEST = TOOLS_DIR.parent / "release-manifest.json"


class VerifyReleaseGateTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = pathlib.Path(self.tmp.name)
        (self.root / "docs").mkdir()
        (self.root / "docs" / "DECISIONS.md").write_text("| D14 | test |\n", encoding="utf-8")
        (self.root / "docs" / "EXTERNAL-DEPENDENCIES.md").write_text(
            "## 4. attack-input-method-correction AttackInputMethodCorrection\n",
            encoding="utf-8",
        )
        self.release = self.root / "release"
        self.official = self.root / "official"
        self.release.mkdir()
        self.official.mkdir()

    def tearDown(self):
        self.tmp.cleanup()

    def _write_fixture(self, plugin_bytes=b"clean-plugin-AttackInputMethodCorrection-SendAttackInputMethod",
                       ui_bytes=b"clean-ui-dll",
                       extra_files=None,
                       manifest_override=None,
                       decl_override=None):
        (self.release / "HsAuto.dll").write_bytes(ui_bytes)
        (self.release / "overlay_bridge.dll").write_bytes(plugin_bytes)
        (self.official / "hdt.dll").write_bytes(b"official-hdt-bytes")
        (self.official / "HsAuto.dll").write_bytes(b"official-ui-bytes")
        if extra_files:
            for rel, content in extra_files.items():
                p = self.release / rel
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_bytes(content)

        manifest = manifest_override or {
            "schema": 1,
            "expected_count": 2,
            "counts": {"keep": 2, "replace": 0, "remove": 2},
            "files": [
                {"path": "HsAuto.dll", "action": "keep", "origin": "generated", "current_sha256": "", "official_sha256": ""},
                {"path": "overlay_bridge.dll", "action": "keep", "origin": "generated", "current_sha256": "", "official_sha256": None},
                {"path": "hdt_v3.dll", "action": "remove", "origin": "remove", "current_sha256": "", "official_sha256": ""},
                {"path": "BepInEx.Runtime/BepInEx/hsreplay/hdt_v2.dll", "action": "remove", "origin": "remove", "current_sha256": "", "official_sha256": ""},
            ],
        }
        mpath = self.root / "release-manifest.json"
        mpath.write_text(json.dumps(manifest), encoding="utf-8")

        dpath = None
        if decl_override is not False:
            decl = decl_override or json.loads(REAL_DECL.read_text(encoding="utf-8"))
            dpath = self.root / "decl.json"
            dpath.write_text(json.dumps(decl), encoding="utf-8")
        return mpath, dpath

    def _run_gate(self, mpath, dpath=None, game_dir=None):
        cmd = [
            sys.executable, "-I", str(VERIFY_PY),
            "--release", str(self.release),
            "--manifest", str(mpath),
            "--official", str(self.official),
            "--python", sys.executable,
            "--hsbundle", str(HSBUNDLE_PY),
        ]
        if dpath:
            cmd += ["--declarations", str(dpath)]
        if game_dir:
            cmd += ["--game-dir", str(game_dir)]
        return subprocess.run(cmd, capture_output=True, text=True)

    def test_real_manifest_counts_are_59(self):
        m = json.loads(REAL_MANIFEST.read_text(encoding="utf-8"))
        keep = sum(1 for x in m["files"] if x["action"] == "keep")
        rep = sum(1 for x in m["files"] if x["action"] == "replace")
        rem = sum(1 for x in m["files"] if x["action"] == "remove")
        self.assertEqual(m["expected_count"], 59)
        self.assertEqual(keep + rep, 59)
        self.assertEqual(m["counts"], {"keep": keep, "replace": rep, "remove": rem})
        paths = {x["path"]: x["action"] for x in m["files"]}
        self.assertEqual(paths["overlay_bridge.dll"], "keep")
        self.assertEqual(paths["hdt.dll"], "remove")
        self.assertEqual(paths["hdt_v3.dll"], "remove")
        self.assertEqual(paths["BepInEx.Runtime/BepInEx/hsreplay/hdt_v2.dll"], "remove")
        self.assertEqual(paths["BepInEx.Runtime/BepInEx/native/hsloader.dll"], "remove")

    def test_pass_with_valid_antidetection_declaration(self):
        mpath, dpath = self._write_fixture()
        r = self._run_gate(mpath, dpath)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("DECLARED-ANTIDETECTION overlay_bridge.dll 'AttackInputMethodCorrection'", r.stdout)
        self.assertIn("RESULT: PASS", r.stdout)

    def test_fail_without_declaration_when_tokens_present(self):
        mpath, _ = self._write_fixture(decl_override=False)
        r = self._run_gate(mpath, None)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("BINARY overlay_bridge.dll 'AttackInputMethodCorrection'", r.stdout)

    def test_fail_when_antidetection_token_leaks_into_ui(self):
        mpath, dpath = self._write_fixture(ui_bytes=b"AttackInputMethodCorrection")
        r = self._run_gate(mpath, dpath)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("BINARY HsAuto.dll 'AttackInputMethodCorrection'", r.stdout)

    def test_fail_when_non_declarable_token_is_declared(self):
        bad_decl = {
            "schema": 1,
            "decision": "D14",
            "features": [{
                "id": "bad",
                "decision": "D14",
                "tokens": ["frida-clr"],
                "allowed_labels": ["@plugin"],
                "scope": "bad",
            }],
        }
        mpath, dpath = self._write_fixture(plugin_bytes=b"frida-clr", decl_override=bad_decl)
        r = self._run_gate(mpath, dpath)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("antidetection-non-declarable-token frida-clr", r.stdout)

    def test_fail_when_retired_native_token_in_plugin(self):
        mpath, dpath = self._write_fixture(
            plugin_bytes=b"AttackInputMethodCorrection-SendAttackInputMethod-hdt_v2.dll"
        )
        r = self._run_gate(mpath, dpath)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("PLUGIN-RETIRED overlay_bridge.dll 'hdt_v2.dll'", r.stdout)

    def test_fail_when_retired_file_reappears(self):
        mpath, dpath = self._write_fixture(extra_files={"hdt_v3.dll": b"old"})
        r = self._run_gate(mpath, dpath)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("VIOLATION remove hdt_v3.dll", r.stdout)

    def test_fail_when_plugin_bytes_equal_official_hdt(self):
        mpath, dpath = self._write_fixture(plugin_bytes=b"official-hdt-bytes")
        r = self._run_gate(mpath, dpath)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("VIOLATION official-plugin-identical overlay_bridge.dll", r.stdout)

    def test_game_dir_flags_retired_components(self):
        mpath, dpath = self._write_fixture()
        gdir = self.root / "game"
        (gdir / "BepInEx" / "plugins").mkdir(parents=True)
        (gdir / "BepInEx" / "hsreplay").mkdir(parents=True)
        (gdir / "BepInEx" / "plugins" / "hdt.dll").write_bytes(b"old")
        (gdir / "BepInEx" / "plugins" / "firestone.dll").write_bytes(b"official-0997-plugin")
        (gdir / "BepInEx" / "hsreplay" / "hdt_v2.dll").write_bytes(b"old")
        r = self._run_gate(mpath, dpath, game_dir=gdir)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("GAME BepInEx\\plugins\\hdt.dll", r.stdout)
        self.assertIn("GAME BepInEx\\plugins\\firestone.dll", r.stdout)
        self.assertIn("GAME BepInEx\\hsreplay\\hdt_v2.dll", r.stdout)

    def test_fail_when_firestone_residue_or_token_present(self):
        mpath, dpath = self._write_fixture(extra_files={"firestone.dll": b"official-firestone"})
        r = self._run_gate(mpath, dpath)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("VIOLATION extra firestone.dll", r.stdout)

        mpath2, dpath2 = self._write_fixture(
            plugin_bytes=b"AttackInputMethodCorrection-SendAttackInputMethod-firestone.dll"
        )
        r2 = self._run_gate(mpath2, dpath2)
        self.assertNotEqual(r2.returncode, 0)
        self.assertIn("PLUGIN-RETIRED overlay_bridge.dll 'firestone.dll'", r2.stdout)

    def test_fail_when_explicit_bundle_exe_missing(self):
        mpath, dpath = self._write_fixture()
        cmd = [
            sys.executable, "-I", str(VERIFY_PY),
            "--release", str(self.release),
            "--manifest", str(mpath),
            "--official", str(self.official),
            "--python", sys.executable,
            "--hsbundle", str(HSBUNDLE_PY),
            "--declarations", str(dpath),
            "--bundle-exe", str(self.root / "nonexistent_HsAuto.exe"),
        ]
        r = subprocess.run(cmd, capture_output=True, text=True)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("VIOLATION bundle-exe-missing", r.stdout)

    def test_fail_when_antidetection_feature_id_missing_from_docs(self):
        custom_decl = {
            "schema": 1,
            "decision": "D14",
            "features": [{
                "id": "undocumented-feature-id",
                "decision": "D14",
                "tokens": ["AttackInputMethodCorrection"],
                "allowed_labels": ["@plugin"],
                "scope": "telemetry-only",
            }],
        }
        mpath, dpath = self._write_fixture(
            plugin_bytes=b"AttackInputMethodCorrection",
            decl_override=custom_decl,
        )
        r = self._run_gate(mpath, dpath)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("antidetection-doc-missing-disclosure undocumented-feature-id", r.stdout)


if __name__ == "__main__":
    unittest.main()
