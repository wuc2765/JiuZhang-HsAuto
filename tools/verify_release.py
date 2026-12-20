#!/usr/bin/env python3
"""Verify a release directory against clean/release-manifest.json.

Strict release gate:
- exact-set: expected (keep + replace) files must exist, no extra or retired files
- manifest count integrity: expected_count / keep / replace / remove match entries
- bundle extract: scan embedded HsAuto.dll / HsAuto.Core.dll and every bundle entry
- dual encoding: UTF-8/ASCII + UTF-16LE
- official hash identity: own/generated/replace files must not equal official bytes
  (plus official plugin alias check when the rebuilt plugin has a neutral filename)
- plugin-only retirement check: rebuilt plugin must not reference retired native/WebView DLLs
- explicit anti-detection declaration check (D14): scoped strictly to @plugin, guarded by
  NON_DECLARABLE, presence-verified, and docs-disclosure-verified
- frontend/image checks
- optional game directory check for legacy/retired plugin & runtime copies

Use --audit to report but exit 0; default strict exits 1 on any violation.
"""
import argparse, hashlib, json, os, shutil, subprocess, sys

BANNED = [
    "gitee.com/maoge55", "1.12.236.140", "43.139.90.166",
    "hsauto-update-2026-01", "hsauto-license-2026-01",
    "1ZTmb5lwk5r6", "5lIOhIYsRw4Q",
    "HSAUTO_LICENSE_CAPABILITY", "HSAUTO_BRIDGE_SECRET", "HSAUTO_LICENSE_CLIENT_ID",
    "LicenseLeaseToken", "LicenseLeaseClaims", "LicenseFeatureFlags", "MachineFingerprint",
    "license-auth.bin", "TokenLogin", "login-credential.bin", "remote-control.bin",
    "炉石黑纱", "heisha", "HSD AI",
    "frida-clr", "HSAng.exe", "lushi.163.com",
    "D:\\MYPROJECT", "HSAUTO_UPDATE_MANIFEST_URLS", "HsAuto.Watchdog",
    "AttackInputMethodCorrection", "SendAttackInputMethod", "attack-input-method-correction",
    "卡密", "续费", "会员",
]
NON_DECLARABLE = {
    "gitee.com/maoge55", "1.12.236.140", "43.139.90.166",
    "hsauto-update-2026-01", "hsauto-license-2026-01",
    "1ZTmb5lwk5r6", "5lIOhIYsRw4Q",
    "HSAUTO_LICENSE_CAPABILITY", "HSAUTO_BRIDGE_SECRET", "HSAUTO_LICENSE_CLIENT_ID",
    "LicenseLeaseToken", "LicenseLeaseClaims", "LicenseFeatureFlags", "MachineFingerprint",
    "license-auth.bin", "TokenLogin", "login-credential.bin", "remote-control.bin",
    "炉石黑纱", "heisha", "HSD AI",
    "frida-clr", "D:\\MYPROJECT", "HSAUTO_UPDATE_MANIFEST_URLS", "HsAuto.Watchdog",
    "卡密", "续费", "会员",
}
BANNED_IN_PLUGIN = [
    "hdt_v2.dll", "hsloader.dll", "hdt_v3.dll", "hswebcompat.dll",
    "HSA_v3.dll", "heart_overlay1", "firestone.dll",
    "hs_loader_imports", "hs_loader_rejections", "hs_loader_activate",
]
OFFICIAL_PLUGIN_ALIASES = {
    "hdt.dll", "heart_overlay1.dll", "firestone.dll", "hsd.dll", "hsdk.dll", "hsmm.dll",
}
KNOWN_OFFICIAL_PLUGIN_SHA256 = {
    # Official 0.9.97 firestone.dll SHA-256 (guarded even when --official points to 0.9.75 baseline)
    "088a8ee5b46205ad2e50c94e84338b73685aafd90bba6eabd609a1e3e5b1cc6c",
}
RETIRED_AND_RESIDUE_NAMES = (
    "hdt.dll", "hdt_v3.dll", "hsd.dll", "hsdk.dll", "hsmm.dll",
    "hswebcompat.dll", "HSA_v3.dll", "heart_overlay1.dll", "firestone.dll",
    "HsAuto.Watchdog.exe", "HsAuto.Updater.exe",
)
FRONTEND_BANNED = [
    "卡密", "续费卡密", "复制卡密", "更换卡密", "刷新卡密状态",
    "page-vip", "license", "vip", "炉石黑纱", "heisha", "HSD AI",
]
BANNED_IMAGES = {
    "Bai/Web/assets/heisha-wordmark.png",
    "tutorial-assets/heisha-wordmark.png",
    "tutorial-assets/049-license.png",
    "tutorial-assets/049-login-cn.png",
    "tutorial-assets/049-login-global.png",
    "tutorial-assets/049-login-ready.png",
}
# Declared external dependencies (decision 2026-11-23).
# Keep NetEase Box/HSAng; AI3.0 uses the official NetEase Direct prediction API.
# These tokens are allowed only in the named scan targets; anywhere else is a violation.
DECLARED_EXTERNAL = {
    "HSAng.exe": {"bundle/HsAuto.Core.dll", "HsAuto.Core.dll"},
    "lushi.163.com": {"bundle/HsAuto.Core.dll", "HsAuto.Core.dll"},
}
# Decision D8 (2026-11-23): keep Battle.net token persistence, declare it locally.
# The UI store and the Core repair-preserved filename are the only allowed locations.
DECLARED_LOCAL_CREDENTIALS = {
    "TokenLogin": {"bundle/HsAuto.dll", "HsAuto.dll"},
    "login-credential.bin": {
        "bundle/HsAuto.dll", "HsAuto.dll",
        "bundle/HsAuto.Core.dll", "HsAuto.Core.dll",
    },
}


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def count_token(data, token):
    return data.count(token.encode("utf-8")) + data.count(token.encode("utf-16le"))


def resolve_plugin_rel(expected):
    plugins = sorted(
        p for p, m in expected.items()
        if m.get("origin") == "generated"
        and p.lower().endswith(".dll")
        and p.lower() != "hsauto.dll"
        and "/" not in p
    )
    return plugins


def load_antidetection_declarations(decl_path, plugin_labels, violations, repo_root):
    declared_map = {}
    declared_meta = {}
    if not decl_path:
        return declared_map, declared_meta
    if not os.path.exists(decl_path):
        violations.append(("declarations-missing", decl_path))
        return declared_map, declared_meta
    data = json.load(open(decl_path, encoding="utf-8"))
    banned_set = set(BANNED)
    decisions_path = os.path.join(repo_root, "docs", "DECISIONS.md")
    ext_deps_path = os.path.join(repo_root, "docs", "EXTERNAL-DEPENDENCIES.md")
    decisions_txt = open(decisions_path, encoding="utf-8").read() if os.path.exists(decisions_path) else ""
    ext_deps_txt = open(ext_deps_path, encoding="utf-8").read() if os.path.exists(ext_deps_path) else ""

    for feat in data.get("features", []):
        fid = feat.get("id", "")
        decision = feat.get("decision", "")
        scope = feat.get("scope", "anti-detection")
        raw_labels = feat.get("allowed_labels", [])
        resolved_labels = set()
        for lbl in raw_labels:
            if lbl == "@plugin":
                resolved_labels.update(plugin_labels)
            else:
                resolved_labels.add(lbl)
        if not resolved_labels.issubset(plugin_labels):
            violations.append(("antidetection-label-not-plugin-scoped", f"{fid}:{sorted(resolved_labels - plugin_labels)}"))
        if decision and decision not in decisions_txt:
            violations.append(("antidetection-doc-missing-decision", f"{fid}:{decision}"))
        if fid and fid not in ext_deps_txt:
            violations.append(("antidetection-doc-missing-disclosure", fid))
        for tok in feat.get("tokens", []):
            if tok in NON_DECLARABLE:
                violations.append(("antidetection-non-declarable-token", tok))
                continue
            if tok not in banned_set:
                violations.append(("antidetection-token-not-in-banned", tok))
                continue
            declared_map.setdefault(tok, set()).update(resolved_labels)
            declared_meta[tok] = f"declared anti-detection ({decision}: {scope})"
    return declared_map, declared_meta


def scan_file(path, tokens, hits, declared, label, antidetect_map=None, antidetect_meta=None, antidetect_seen=None):
    with open(path, "rb") as f:
        data = f.read()
    for t in tokens:
        n = count_token(data, t)
        if n:
            allowed = DECLARED_EXTERNAL.get(t)
            reason = "declared external dependency"
            is_antidetect = False
            if not (allowed and label in allowed):
                allowed = DECLARED_LOCAL_CREDENTIALS.get(t)
                reason = "declared local credential store"
            if not (allowed and label in allowed) and antidetect_map:
                allowed = antidetect_map.get(t)
                if allowed and label in allowed:
                    reason = (antidetect_meta or {}).get(t, "declared anti-detection")
                    is_antidetect = True
            if allowed and label in allowed:
                declared.append((label, t, n, reason, is_antidetect))
                if is_antidetect and antidetect_seen is not None:
                    antidetect_seen[t] = antidetect_seen.get(t, 0) + n
            else:
                hits.append((label, t, n))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--release", required=True)
    ap.add_argument("--manifest", required=True)
    ap.add_argument("--official", required=True)
    ap.add_argument("--python", required=True)
    ap.add_argument("--hsbundle", required=True)
    ap.add_argument("--extract-dir", default="")
    ap.add_argument("--bundle-exe", default="", help="Optional exe whose embedded app assemblies are scanned instead of release/HsAuto.exe")
    ap.add_argument("--declarations", default="", help="Optional anti-detection declarations JSON (D14)")
    ap.add_argument("--game-dir", default="")
    ap.add_argument("--audit", action="store_true")
    args = ap.parse_args()

    release = os.path.abspath(args.release)
    manifest_path = os.path.abspath(args.manifest)
    repo_root = os.path.dirname(manifest_path)
    manifest = json.load(open(manifest_path, encoding="utf-8"))
    official = os.path.abspath(args.official)
    violations = []
    warnings = []

    # 1. exact set & manifest count consistency
    expected = {x["path"]: x for x in manifest["files"] if x["action"] in ("keep", "replace")}
    remove = {x["path"]: x for x in manifest["files"] if x["action"] == "remove"}
    keep_cnt = sum(1 for x in manifest["files"] if x["action"] == "keep")
    rep_cnt = sum(1 for x in manifest["files"] if x["action"] == "replace")
    rem_cnt = sum(1 for x in manifest["files"] if x["action"] == "remove")
    if manifest.get("expected_count") != len(expected):
        violations.append(("manifest-expected-count-mismatch", f"{manifest.get('expected_count')} != {len(expected)}"))
    counts = manifest.get("counts", {})
    if counts and (counts.get("keep") != keep_cnt or counts.get("replace") != rep_cnt or counts.get("remove") != rem_cnt):
        violations.append(("manifest-counts-mismatch", f"{counts} != keep={keep_cnt},replace={rep_cnt},remove={rem_cnt}"))

    plugin_entries = resolve_plugin_rel(expected)
    if len(plugin_entries) != 1:
        violations.append(("manifest-plugin-count", f"expected 1 generated plugin dll, found {plugin_entries}"))
    plugin_rel = plugin_entries[0] if plugin_entries else "hdt.dll"
    plugin_labels = {plugin_rel, "release/" + plugin_rel, "bundle/" + plugin_rel}

    antidetect_map, antidetect_meta = load_antidetection_declarations(args.declarations, plugin_labels, violations, repo_root)
    antidetect_seen = {t: 0 for t in antidetect_map}

    actual = set()
    for dp, _, fs in os.walk(release):
        for f in fs:
            p = os.path.join(dp, f)
            actual.add(os.path.relpath(p, release).replace(os.sep, "/"))
    for p in sorted(expected):
        if p not in actual:
            violations.append(("missing", p))
    for p in sorted(actual - set(expected)):
        action = remove.get(p, {}).get("action", "extra")
        violations.append((action, p))

    # 2. removed paths / official identity
    official_hashes = {}
    for dp, _, fs in os.walk(official):
        for f in fs:
            p = os.path.join(dp, f)
            rel = os.path.relpath(p, official).replace(os.sep, "/")
            official_hashes[rel] = sha256(p)
    official_plugin_hashes = {
        h for rel, h in official_hashes.items()
        if os.path.basename(rel).lower() in OFFICIAL_PLUGIN_ALIASES
    } | set(KNOWN_OFFICIAL_PLUGIN_SHA256)
    for p in sorted(actual):
        meta = expected.get(p)
        if not meta:
            continue
        full = os.path.join(release, p)
        if p in BANNED_IMAGES:
            violations.append(("banned-image", p))
        if meta["origin"] in ("own", "generated"):
            cur_h = sha256(full)
            if p in official_hashes and cur_h == official_hashes[p]:
                violations.append(("official-identical", p))
            if p == plugin_rel and cur_h in official_plugin_hashes:
                violations.append(("official-plugin-identical", p))
        if meta["origin"] == "official-runtime" and p in official_hashes:
            if sha256(full) != official_hashes[p]:
                warnings.append(("official-runtime-changed", p))

    # 3. extract bundle and scan binaries (manifest-derived, zero hardcoded plugin gaps)
    scan_targets = []
    exe = os.path.abspath(args.bundle_exe) if args.bundle_exe else os.path.join(release, "HsAuto.exe")
    if args.bundle_exe and not os.path.exists(exe):
        violations.append(("bundle-exe-missing", exe))
    elif os.path.exists(exe):
        if args.bundle_exe:
            print("bundle scan exe:", exe)
        extract = args.extract_dir or os.path.join(release, "_verify_bundle")
        if os.path.isdir(extract):
            shutil.rmtree(extract)
        os.makedirs(extract, exist_ok=True)
        r = subprocess.run([args.python, "-I", args.hsbundle, "extract", exe, extract],
                           capture_output=True, text=True)
        if r.returncode != 0:
            violations.append(("bundle-extract-failed", r.stderr.strip()[:200]))
        else:
            for name in ("HsAuto.dll", "HsAuto.Core.dll"):
                p = os.path.join(extract, name)
                if os.path.exists(p):
                    scan_targets.append(("bundle/" + name, p))
                else:
                    violations.append(("bundle-entry-missing", name))
            for dp, _, fs in os.walk(extract):
                for f in fs:
                    p = os.path.join(dp, f)
                    rel = os.path.relpath(p, extract).replace(os.sep, "/")
                    if rel in ("HsAuto.dll", "HsAuto.Core.dll"):
                        continue
                    scan_targets.append(("bundle/" + rel, p))

    root_scan = {
        p for p in expected
        if "/" not in p and p.lower().endswith((".dll", ".exe")) and p.lower() != "hsauto.exe"
    }
    seen_root = set()
    for rel in sorted(root_scan | set(RETIRED_AND_RESIDUE_NAMES)):
        p = os.path.join(release, rel)
        if os.path.exists(p):
            scan_targets.append((rel, p))
            seen_root.add(rel.lower())

    for dp, _, fs in os.walk(release):
        for f in fs:
            if not f.lower().endswith((".dll", ".exe")):
                continue
            p = os.path.join(dp, f)
            rel = os.path.relpath(p, release).replace(os.sep, "/")
            if rel.lower() == "hsauto.exe" or rel.lower() in seen_root:
                continue
            scan_targets.append(("release/" + rel, p))

    binary_hits = []
    binary_declared = []
    plugin_retired_hits = []
    for label, p in scan_targets:
        scan_file(p, BANNED, binary_hits, binary_declared, label,
                  antidetect_map=antidetect_map, antidetect_meta=antidetect_meta,
                  antidetect_seen=antidetect_seen)
        if label in plugin_labels:
            scan_file(p, BANNED_IN_PLUGIN, plugin_retired_hits, [], label)

    for tok, cnt in sorted(antidetect_seen.items()):
        if cnt <= 0:
            violations.append(("antidetection-declaration-not-present", tok))

    # 4. frontend text scan
    frontend_hits = []
    for rel in ("Bai/Web/index.html", "Bai/Web/app.js", "Bai/Web/login.html", "Bai/Web/login.js",
                "Bai/Web/bai.css", "Bai/Web/design.css", "Bai/Web/bridge.js",
                "HsAuto_脚本客户端图文教程.html", "READ ME BEFORE USE.txt"):
        p = os.path.join(release, rel)
        if not os.path.exists(p):
            continue
        raw = open(p, "rb").read()
        for enc in ("utf-8", "utf-16le"):
            try:
                text = raw.decode(enc, errors="ignore")
            except Exception:
                continue
            for t in FRONTEND_BANNED:
                if t in text:
                    frontend_hits.append((rel, t, text.count(t)))

    # 5. game directory legacy / retired component copies
    game_hits = []
    if args.game_dir and os.path.isdir(args.game_dir):
        legacy_game_names = {
            "hdt.dll", "hsd.dll", "hsdk.dll", "hsmm.dll",
            "hswebcompat.dll", "hdt_v3.dll", "hsa_v3.dll",
            "heart_overlay1.dll", "firestone.dll",
        }
        for sub in ("BepInEx\\plugins", "BepInEx\\patchers"):
            d = os.path.join(args.game_dir, sub)
            if not os.path.isdir(d):
                continue
            for f in os.listdir(d):
                if f.lower() in legacy_game_names and f.lower() != plugin_rel.lower():
                    game_hits.append(os.path.join(sub, f))
        for retired_rel in ("BepInEx\\hsreplay\\hdt_v2.dll", "BepInEx\\native\\hsloader.dll"):
            if os.path.exists(os.path.join(args.game_dir, retired_rel)):
                game_hits.append(retired_rel)

    print("release:", release)
    print("expected:", len(expected), "actual:", len(actual))
    print("violations:", len(violations), "warnings:", len(warnings))
    print("binary hits:", len(binary_hits), "plugin retired hits:", len(plugin_retired_hits),
          "declared:", len(binary_declared), "frontend hits:", len(frontend_hits), "game hits:", len(game_hits))
    for kind, path in violations:
        print("  VIOLATION", kind, path)
    for kind, path in warnings:
        print("  WARN", kind, path)
    for label, tok, n, reason, is_ad in binary_declared:
        tag = "DECLARED-ANTIDETECTION" if is_ad else "DECLARED"
        print(" ", tag, label, repr(tok), n, "(" + reason + ")")
    for label, tok, n in binary_hits:
        print("  BINARY", label, repr(tok), n)
    for label, tok, n in plugin_retired_hits:
        print("  PLUGIN-RETIRED", label, repr(tok), n)
    for rel, tok, n in frontend_hits:
        print("  FRONTEND", rel, repr(tok), n)
    for p in game_hits:
        print("  GAME", p)

    ok = not (violations or binary_hits or plugin_retired_hits or frontend_hits or game_hits)
    if args.audit:
        print("AUDIT MODE: exit 0 (violations reported)")
        return 0
    print("RESULT:", "PASS" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
