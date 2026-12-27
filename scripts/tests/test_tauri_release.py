import json
import plistlib
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from scripts import tauri_release as release


SCRIPT = Path(release.__file__)
TAG = "v0.3.0-preview.2"


def make_mac_bundles(folder, cpu=0x0100000C):
    app = folder / "macos" / "DevWorkbench.app" / "Contents"
    for subdir in ("MacOS", "Resources/licenses"):
        (app / subdir).mkdir(parents=True)
    (app / "Info.plist").write_bytes(plistlib.dumps({"CFBundleExecutable": "DevWorkbench"}))
    (app / "MacOS" / "DevWorkbench").write_bytes(b"\xcf\xfa\xed\xfe" + cpu.to_bytes(4, "little"))
    for name in release.LICENSES | {"licenses/fixture.txt"}:
        (app / "Resources" / name).write_text("fixture", encoding="ascii")
    (folder / "dmg").mkdir()
    (folder / "dmg" / "candidate.dmg").write_bytes(b"fixturekoly" + bytes(508))


def make_linux_bundles(folder, machine=62):
    (folder / "appimage").mkdir(parents=True)
    (folder / "deb").mkdir()
    header = bytearray(64)
    header[:11] = b"\x7fELF\x02\x01\x01\x00AI\x02"
    header[18:20] = machine.to_bytes(2, "little")
    (folder / "appimage" / "candidate.AppImage").write_bytes(header)
    (folder / "deb" / "candidate.deb").write_bytes(b"!<arch>\ndebian-binary  fixture")


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory(prefix="devworkbench-release-test-")
        self.addCleanup(work.cleanup)
        self.root = Path(work.name)
        self.bundles = self.root / "bundle"
        self.output = self.root / "output"
        self.assets = self.root / "downloads"
        self.assets.mkdir()

    def run_release(self, *args):
        return subprocess.run([sys.executable, "-B", "-X", "utf8", str(SCRIPT), *map(str, args)],
                              capture_output=True, text=True, encoding="utf-8")

    def stage(self, platform, version="0.3.0-preview.2"):
        return self.run_release("stage", "--tag", TAG, "--version", version, "--platform", platform,
                                "--bundles", self.bundles, "--output", self.output)

    def test_tag_and_installer_specific_keys(self):
        self.assertEqual(release.release_fields("v0.3.0"), ("0.3.0", "latest.json"))
        self.assertEqual(release.release_fields(TAG), ("0.3.0-preview.2", "preview.json"))
        for tag in ("0.3.0", "v01.3.0", "v0.3.0-preview.0", "v0.3.0-preview.01", "v0.3.0+build"):
            with self.subTest(tag=tag), self.assertRaises(ValueError):
                release.release_fields(tag)
        self.assertEqual({key for key, _, _ in release.update_entries(TAG)}, {
            "windows-x86_64-nsis", "windows-x86_64-msi", "darwin-x86_64-app",
            "darwin-aarch64-app", "linux-x86_64-appimage", "linux-aarch64-appimage",
        })

    def test_stage_mac_produces_hashes_and_unsigned_candidate(self):
        make_mac_bundles(self.bundles)
        result = self.stage("darwin-aarch64")
        self.assertEqual(result.returncode, 0, result.stderr)
        candidate = json.loads((self.output / "candidate.json").read_text())
        self.assertEqual(candidate["status"], "unsigned")
        self.assertEqual(candidate["updater_manifest"], "preview.json")
        hashes = (self.output / "SHA256SUMS.txt").read_text(encoding="ascii")
        self.assertEqual({path.name for path in self.output.iterdir()}, {
            "candidate.json", "SHA256SUMS.txt",
            f"DevWorkbench-{TAG}-darwin-aarch64.dmg", f"DevWorkbench-{TAG}-darwin-aarch64.app.tar.gz",
        })
        for name, entry in candidate["assets"].items():
            self.assertEqual(entry["sha256"], release.digest(self.output / name))
            self.assertIn(f"{entry['sha256']}  {name}\n", hashes)
        self.assertEqual(self.stage("darwin-aarch64").returncode, 1)
        self.assertTrue((self.output / "candidate.json").is_file())

    def test_preview_build_config_keeps_semver_and_numeric_bundle_versions(self):
        argv = ("build-config", "--tag", TAG, "--output", self.output)
        bad = self.run_release(*argv, "--version", "0.3.0")
        self.assertEqual(bad.returncode, 1)
        self.assertFalse(self.output.exists())
        result = self.run_release(*argv, "--version", TAG[1:])
        self.assertEqual(result.returncode, 0, result.stderr)
        config = json.loads(self.output.read_text(encoding="utf-8"))
        self.assertEqual(config["version"], TAG[1:])
        self.assertFalse(config["bundle"]["createUpdaterArtifacts"])
        self.assertEqual(config["bundle"]["windows"], {
            "allowDowngrades": False, "wix": {"version": "0.3.0"},
        })
        self.assertEqual(config["bundle"]["macOS"]["bundleVersion"], "0.3.0")

    def test_rejects_mismatched_mac_architecture_and_cleans_output(self):
        make_mac_bundles(self.bundles, cpu=0x01000007)
        result = self.stage("darwin-aarch64")
        self.assertEqual(result.returncode, 1)
        self.assertIn("Mach-O architecture", result.stderr)
        self.assertFalse(self.output.exists())

    def test_rejects_missing_mac_license(self):
        make_mac_bundles(self.bundles)
        (self.bundles / "macos/DevWorkbench.app/Contents/Resources/LICENSE").unlink()
        result = self.stage("darwin-aarch64")
        self.assertEqual(result.returncode, 1)
        self.assertIn("license resources", result.stderr)

    def test_linux_headers_and_package_arch(self):
        make_linux_bundles(self.bundles)
        wrong_arch = self.stage("linux-aarch64")
        self.assertEqual(wrong_arch.returncode, 1)
        self.assertIn("ELF architecture", wrong_arch.stderr)
        self.assertFalse(self.output.exists())
        positive = self.stage("linux-x86_64")
        self.assertEqual(positive.returncode, 0, positive.stderr)

    def test_rejects_wrong_version_and_duplicate_bundles(self):
        self.assertIn("does not match", self.stage("linux-x86_64", version="0.3.0").stderr)
        make_linux_bundles(self.bundles)
        shutil.copyfile(self.bundles / "deb/candidate.deb", self.bundles / "deb/duplicate.deb")
        result = self.stage("linux-x86_64")
        self.assertEqual(result.returncode, 1)
        self.assertIn("found 2", result.stderr)
        self.assertFalse(self.output.exists())

    def test_emit_refuses_unsigned_assets(self):
        result = self.run_release("emit-update", "--tag", TAG, "--assets", self.assets,
                                  "--public-key", self.root / "absent.pub", "--output", self.output,
                                  "--pub-date", "2026-12-27T00:00:00Z")
        self.assertEqual(result.returncode, 1)
        self.assertIn(".sig", result.stderr)
        self.assertFalse(self.output.exists())

    def test_verify_rejects_untrusted_url_and_absent_key(self):
        manifest = {
            "version": TAG[1:], "pub_date": "2026-12-27T00:00:00Z", "notes": "",
            "platforms": {key: {"url": url, "signature": "fixture-placeholder"}
                          for key, url, _ in release.update_entries(TAG)},
        }
        manifest_path = self.assets / "preview.json"
        argv = ("verify-update", "--tag", TAG, "--assets", self.assets,
                "--public-key", self.root / "absent.pub")
        manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
        missing_key = self.run_release(*argv)
        self.assertEqual(missing_key.returncode, 1)
        self.assertIn("trusted updater public key is required", missing_key.stderr)
        manifest["platforms"]["windows-x86_64-nsis"]["url"] = "https://example.invalid/archive.exe"
        manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
        wrong_url = self.run_release(*argv)
        self.assertEqual(wrong_url.returncode, 1)
        self.assertIn("unexpected asset URL", wrong_url.stderr)

    def test_verify_rejects_duplicate_json_fields(self):
        (self.assets / "preview.json").write_text('{"version":"1","version":"2"}', encoding="utf-8")
        result = self.run_release("verify-update", "--tag", TAG, "--assets", self.assets,
                                  "--public-key", self.root / "absent.pub")
        self.assertEqual(result.returncode, 1)
        self.assertIn("duplicate JSON field", result.stderr)


if __name__ == "__main__":
    unittest.main()
