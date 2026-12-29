"""Exercise publication guards without game assemblies, credentials or remote writes."""
import copy
import json
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
from unittest import mock
import zipfile
from candidate import COMPAT_DLL_MEMBER, ROOT, committed_sources, compat_record, sha, sources
from smoke import compat_ready

validation = runpy.run_path(str(ROOT / "scripts/verify-release.py"))
verify_archive = validation["verify_archive"]
DLL_MEMBER = validation["DLL_MEMBER"]
release_changes = runpy.run_path(str(ROOT / "scripts/prepare-release.py"))["release_changes"]


class StartupGateTests(unittest.TestCase):
    def test_compat_startup_gate_requires_applied_registry_without_conflict(self):
        self.assertTrue(compat_ready("Chests.Registry: APPLIED; loaded chests are tracked and this peer answers crafting handoff requests."))
        self.assertFalse(compat_ready("Chests.Registry: NOT APPLIED; build mismatch."))
        self.assertFalse(compat_ready("CrossModCompat: DeepNorthCompat is also installed; skipping all patches.\nChests.Registry: APPLIED"))


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        audit = ROOT / "local-audit"
        audit.mkdir(exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(prefix="release-test-", dir=audit)
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.git("init", "--quiet")
        self.git("config", "user.name", "Release fixture")
        self.git("config", "user.email", "fixture@example.invalid")
        self.git("config", "core.autocrlf", "false")
        self.write(".gitignore", b"dist/\n")
        self.write("source.cs", b"class Fixture {}\n")
        self.payload = {member: ("fixture " + member).encode() for member in validation["MEMBERS"]}
        self.payload[DLL_MEMBER] = b"tested plugin fixture"
        manifest = {"name": "Serverbound", "version_number": "0.1.0", "description": "Fixture",
                    "website_url": "https://github.com/Txlents/Serverbound",
                    "dependencies": ["denikson-BepInExPack_Valheim-5.4.2351"]}
        self.payload["manifest.json"] = json.dumps(manifest).encode()
        for name, content in self.payload.items():
            if name != DLL_MEMBER:
                self.write("package/manifest.json" if name == "manifest.json" else name, content)
        files = sources(self.root)
        self.approved = {"version": "0.1.0", "sourceFiles": files,
                         "sourceSha256": sha(json.dumps(files, sort_keys=True).encode()),
                         "dllSha256": sha(self.payload[DLL_MEMBER])}
        self.write("package/validated-build.json", json.dumps(self.approved).encode())
        self.git("add", ".")
        self.git("commit", "--quiet", "-m", "Create fixture")
        self.archive = self.root / "dist/Serverbound-0.1.0.zip"
        self.archive.parent.mkdir()
        self.data = dict(self.approved, packageFile=self.archive.name, testedCommit=self.git("rev-parse", "HEAD"))
        self.pack()

    def git(self, *args):
        return subprocess.check_output(["git", *args], cwd=self.root, text=True).strip()

    def write(self, name, data):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)

    def pack(self):
        with zipfile.ZipFile(self.archive, "w") as archive:
            for name, data in sorted(self.payload.items()):
                archive.writestr(name, data)
        self.data["packageSha256"] = sha(self.archive.read_bytes())

    def verify(self, data=None, tag="v0.1.0"):
        verify_archive(self.archive, self.data if data is None else data, self.root, tag)

    def test_release_rejects_source_bytes_normalized_at_commit(self):
        self.write(".gitattributes", b"* text eol=lf\n")
        self.write("source.cs", b"class Fixture {}\r\n")
        files = sources(self.root)
        self.approved["sourceFiles"] = files
        self.approved["sourceSha256"] = sha(json.dumps(files, sort_keys=True).encode())
        self.write("package/validated-build.json", json.dumps(self.approved).encode())
        self.git("add", ".")
        self.git("commit", "--quiet", "-m", "Commit normalized fixture")
        self.git("branch", "-M", "main")
        remote = self.root / ".git" / "fixture-remote.git"
        subprocess.run(["git", "init", "--bare", "--quiet", str(remote)], check=True)
        self.git("remote", "add", "origin", str(remote))
        self.git("push", "--quiet", "-u", "origin", "main")
        self.assertEqual(self.git("status", "--porcelain"), "")
        self.assertEqual(sources(self.root), self.approved["sourceFiles"])
        self.assertNotEqual(committed_sources(self.root, "HEAD"), self.approved["sourceFiles"])

        class Commands:
            DEVNULL = subprocess.DEVNULL
            check_output = staticmethod(subprocess.check_output)

            @staticmethod
            def run(command, **kwargs):
                if command[:3] == ["gh-fixture", "release", "view"]:
                    return subprocess.CompletedProcess(command, 1)
                raise AssertionError("Release reached the build or publication step")

        release = runpy.run_path(str(ROOT / "scripts/release.py"))["main"]
        fake_shutil = type("Tools", (), {"which": staticmethod(lambda _: "gh-fixture")})
        with mock.patch.dict(release.__globals__, {"ROOT": self.root, "shutil": fake_shutil, "subprocess": Commands}), \
                mock.patch.object(sys, "argv", ["release.py"]):
            with self.assertRaisesRegex(SystemExit, "Committed source"):
                release()

    def test_valid_release_and_committed_record(self):
        self.verify()
        self.assertEqual(sources(self.root), self.approved["sourceFiles"])

    def test_source_change_outside_package_rejected(self):
        self.write("source.cs", b"class Changed {}\n")
        with self.assertRaisesRegex(RuntimeError, "Source differs"):
            self.verify()

    def test_wrong_tag_rejected(self):
        with self.assertRaisesRegex(RuntimeError, "tag differs"):
            self.verify(tag="v0.2.0")

    def test_wrong_commit_rejected(self):
        changed = dict(self.data, testedCommit="0" * 40)
        with self.assertRaisesRegex(RuntimeError, "different commit"):
            self.verify(changed)

    def test_substituted_dll_rejected_even_with_updated_zip_hash(self):
        self.payload[DLL_MEMBER] = b"substituted plugin"
        self.pack()
        with self.assertRaisesRegex(RuntimeError, "DLL differs"):
            self.verify()

    def test_unexpected_payload_rejected(self):
        self.payload["vendor.dll"] = b"unexpected"
        self.pack()
        with self.assertRaisesRegex(RuntimeError, "ZIP entries"):
            self.verify()

    def test_missing_required_readme_rejected(self):
        del self.payload["README.md"]
        self.pack()
        with self.assertRaisesRegex(RuntimeError, "ZIP entries"):
            self.verify()

    def test_changed_provenance_rejected(self):
        changed = copy.deepcopy(self.data)
        changed["dllSha256"] = "0" * 64
        with self.assertRaisesRegex(RuntimeError, "provenance differs"):
            self.verify(changed)

    def test_package_document_change_rejected(self):
        self.payload["README.md"] = b"stale documentation"
        self.pack()
        with self.assertRaisesRegex(RuntimeError, "Packaged source differs"):
            self.verify()


class CompatRecordTests(unittest.TestCase):
    DLL_BYTES = b"partner plugin"
    DLL = sha(DLL_BYTES)

    def setUp(self):
        audit = ROOT / "local-audit"
        audit.mkdir(exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(prefix="compat-test-", dir=audit)
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.git("init", "--quiet")
        self.git("config", "user.name", "Release fixture")
        self.git("config", "user.email", "fixture@example.invalid")
        self.git("config", "core.autocrlf", "true")
        self.write(".gitignore", b"dist/\n")
        self.write(".gitattributes", b"* text=auto eol=lf\n")
        self.write("src/Patch.cs", b"class Patch {}\n")
        self.write("package/manifest.json", json.dumps({"name": "CrossModCompat", "version_number": "1.0.0"}).encode())
        self.git("add", ".")
        self.git("commit", "--quiet", "-m", "Release")
        self.git("tag", "v1.0.0")
        archive_path = self.root / "dist/CrossModCompat-1.0.0.zip"
        archive_path.parent.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(archive_path, "w") as archive:
            archive.writestr(COMPAT_DLL_MEMBER, self.DLL_BYTES)

    def git(self, *args):
        return subprocess.check_output(["git", *args], cwd=self.root, text=True).strip()

    def write(self, name, data):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)

    def test_uncommitted_work_does_not_affect_the_committed_record(self):
        before = compat_record(self.root, "HEAD", self.DLL)
        self.write("src/Patch.cs", b"class Unfinished {}\n")
        self.write("src/New.cs", b"class New {}\n")
        after = compat_record(self.root, "HEAD", self.DLL)
        self.assertEqual(after, before)
        self.assertEqual(after["pluginGUID"], "CrossModCompat")
        self.assertEqual(after["version"], "1.0.0")
        self.assertEqual(after["sha256"], self.DLL)

    def test_release_tag_preserves_original_source_hash_after_later_commit(self):
        tagged = compat_record(self.root, "v1.0.0", self.DLL)
        self.write("src/Patch.cs", b"class Later {}\n")
        self.git("commit", "--quiet", "-am", "Later work")
        head = compat_record(self.root, "HEAD", self.DLL)
        self.assertNotEqual(head["sourceSha256"], tagged["sourceSha256"])
        self.assertEqual(compat_record(self.root, "v1.0.0", self.DLL), tagged)

    def test_substituted_partner_dll_rejected(self):
        with self.assertRaisesRegex(RuntimeError, "differs from its packaged archive"):
            compat_record(self.root, "v1.0.0", "0" * 64)


class ReleaseNotesTests(unittest.TestCase):
    def test_notes_use_only_the_current_version(self):
        changelog = "# Changelog\n\n## 0.1.1\n\n- Removes restrictions.\n\n## 0.1.0\n\n- Introduces the mod.\n"
        self.assertEqual(release_changes(changelog, "0.1.1"), "- Removes restrictions.")

    def test_missing_or_duplicate_version_rejected(self):
        for changelog in ("## 0.1.0\n- Older release.\n", "## 0.1.1\n- First.\n## 0.1.1\n- Second.\n"):
            with self.subTest(changelog=changelog), self.assertRaisesRegex(RuntimeError, "Expected one changelog section"):
                release_changes(changelog, "0.1.1")

    def test_empty_version_rejected(self):
        with self.assertRaisesRegex(RuntimeError, "Empty changelog section"):
            release_changes("## 0.1.1\n\n## 0.1.0\n- Older release.\n", "0.1.1")


if __name__ == "__main__":
    record = json.loads((ROOT / "package/validated-build.json").read_text())
    files = sources()
    if files != record["sourceFiles"] or sha(json.dumps(files, sort_keys=True).encode()) != record["sourceSha256"]:
        raise RuntimeError("Repository source differs from the validated snapshot.")
    unittest.main()
