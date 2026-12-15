"""Run tools/publish-source.ps1 between two throwaway repositories.

A miniature private tree (the shipped import and scan scripts, a one-path allowlist, a
version, one exported file and its recorded export) is imported into a miniature public
checkout. Nothing outside the temporary folder is read or written, and git runs without
the machine's global configuration.
"""
from pathlib import Path
import hashlib
import os
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
VERSION = "9.9.9-test"
POWERSHELL = shutil.which("powershell") or shutil.which("pwsh")


def git_env():
    env = dict(os.environ, GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
    for role in ("AUTHOR", "COMMITTER"):
        env["GIT_" + role + "_NAME"] = "tooling test"
        env["GIT_" + role + "_EMAIL"] = "tooling-test@example.invalid"
    return env


def git(repo, *args):
    out = subprocess.run(["git", "-C", str(repo), *args], capture_output=True, text=True,
                         timeout=120, env=git_env(), check=True)
    return out.stdout.strip()


def write(path, text):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8", newline="\n")


def make_private(private):
    for name in ("publish-source.ps1", "pii-scan.ps1"):
        (private / "tools").mkdir(parents=True, exist_ok=True)
        shutil.copy(ROOT / "tools" / name, private / "tools" / name)
    write(private / "tools" / "public-paths.txt", "src\n")
    write(private / "Lugworm" / "Lugworm.csproj",
          "<Project><PropertyGroup><Version>" + VERSION + "</Version></PropertyGroup></Project>\n")
    write(private / "src" / "code.txt", "exported\n")
    git(private, "init", "-q")
    git(private, "add", "-A")
    git(private, "commit", "-q", "-m", "private state")
    # what tools/release.ps1 leaves behind: the export of HEAD and its record
    export = private / "dist" / ("source-Lugworm-" + VERSION + ".zip")
    export.parent.mkdir()
    git(private, "archive", "--format=zip", "-o", str(export), "HEAD", "--", "src")
    digest = hashlib.sha256(export.read_bytes()).hexdigest().upper()
    write(private / "dist" / ("SOURCE-EXPORT-" + VERSION + ".txt"),
          "commit: " + git(private, "rev-parse", "HEAD") + "\nsha256: " + digest + "\nfile: " + export.name + "\n")


def make_public(public):
    write(public / "site" / "index.md", "# site\n")
    git(public, "init", "-q")
    git(public, "add", "-A")
    git(public, "commit", "-q", "-m", "site")


def publish(private, public, *switches):
    return subprocess.run([POWERSHELL, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                           str(private / "tools" / "publish-source.ps1"), "-PublicCheckout", str(public), *switches],
                          capture_output=True, text=True, timeout=300, env=git_env())


@unittest.skipUnless(POWERSHELL and shutil.which("git"), "needs PowerShell and git")
class PublishSourceTests(unittest.TestCase):
    def test_a_requested_tag_is_created_when_the_import_changes_nothing(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            private, public = Path(tmp) / "private", Path(tmp) / "public"
            make_private(private)
            make_public(public)

            first = publish(private, public)
            self.assertEqual(0, first.returncode, first.stdout + first.stderr)
            self.assertEqual("source: import Lugworm " + VERSION, git(public, "log", "-1", "--format=%s"))
            self.assertEqual("exported", (public / "src" / "code.txt").read_text(encoding="utf-8").strip())
            self.assertEqual("", git(public, "tag", "--list"), "no tag without -Tag")
            imported = git(public, "rev-parse", "HEAD")

            # the usual order: import, read the diff, then ask for the tag on the same tree
            second = publish(private, public, "-Tag")
            self.assertEqual(0, second.returncode, second.stdout + second.stderr)
            self.assertEqual(imported, git(public, "rev-parse", "HEAD"), "an unchanged tree gets no commit")
            self.assertEqual("v" + VERSION, git(public, "tag", "--list"))
            self.assertEqual(imported, git(public, "rev-parse", "v" + VERSION + "^{commit}"))
            self.assertEqual("tag", git(public, "cat-file", "-t", "v" + VERSION), "the tag is annotated")

            third = publish(private, public, "-Tag")
            self.assertNotEqual(0, third.returncode, "an existing tag is never moved")
            self.assertEqual(imported, git(public, "rev-parse", "v" + VERSION + "^{commit}"))


if __name__ == "__main__":
    unittest.main()
