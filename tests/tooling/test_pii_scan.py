"""Run the release PII scan (Test-Bytes in tools/pii-scan.ps1) on crafted text.

The harness dot-sources the shipped scan file, the same file tools/release.ps1 and
tools/publish-source.ps1 dot-source, so the test exercises the exact code they run. Probe
strings are assembled at run time: this file is exported, and the export itself must pass
the same scan.
"""
from pathlib import Path
import base64
import io
import os
import shutil
import subprocess
import unittest
import zipfile

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "tools" / "pii-scan.ps1"
LAN = "192.168.1."
PROFILE_PATH = "C:" + "\\" + "Users" + "\\someone\\Documents\\cal.xlsx"

HARNESS = r"""
$Script = $env:PII_SCRIPT; $Probe = [Convert]::FromBase64String($env:PII_PROBE)
. $Script
function Fail([string]$m) { throw $m }
try { Test-Bytes $Probe 'probe' -TextDoc; 'CLEAN' } catch { 'HIT' }
"""


def zipped(entries):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", zipfile.ZIP_DEFLATED) as z:
        for name, data in entries.items():
            z.writestr(name, data)
    return buf.getvalue()


def scan(probe):
    exe = shutil.which("powershell") or shutil.which("pwsh")
    data = probe.encode("utf-8") if isinstance(probe, str) else probe
    # -Command joins trailing arguments into one string, so the probe travels by environment
    env = dict(os.environ, PII_SCRIPT=str(SCRIPT), PII_PROBE=base64.b64encode(data).decode("ascii"))
    out = subprocess.run([exe, "-NoProfile", "-NonInteractive", "-Command", HARNESS],
                         capture_output=True, text=True, timeout=120, env=env)
    return out.stdout.strip().splitlines()[-1] if out.stdout.strip() else out.stderr


@unittest.skipUnless(shutil.which("powershell") or shutil.which("pwsh"), "needs PowerShell")
class PiiScanTests(unittest.TestCase):
    def test_allowed_placeholders_pass_only_as_whole_tokens(self):
        cases = {
            "host=" + LAN + "1 port 80": "CLEAN",
            "see " + LAN + "1.": "CLEAN",
            "host=" + LAN + "123": "HIT",
            "host=" + LAN + "10" + "5": "HIT",
            "connect to printer" + ".local now": "CLEAN",
            "connect to lab-printer" + ".local now": "HIT",
            "connect to labprinter" + ".local now": "HIT",
        }
        for probe, expected in cases.items():
            with self.subTest(probe=probe):
                self.assertEqual(expected, scan(probe))

    def test_user_profile_paths_are_found_in_every_shell_spelling(self):
        users = "Users" + "/someone/"
        cases = {
            "open " + PROFILE_PATH: "HIT",
            "cd /c/" + users + "repo": "HIT",            # Git Bash
            "cd /mnt/c/" + users + "repo": "HIT",        # WSL
            "cd /" + users + "repo": "HIT",              # macOS
            "see /" + "Users" + "/ for the profiles": "CLEAN",
            "GET /api/" + "users" + "?page=2": "CLEAN",
        }
        for probe, expected in cases.items():
            with self.subTest(probe=probe):
                self.assertEqual(expected, scan(probe))

    def test_zip_containers_are_opened_recursively(self):
        # An .xlsx, .yak or nested zip deflates its entries: the raw bytes hide the text.
        leak = zipped({"docProps/core.xml": "<lastModifiedBy>" + PROFILE_PATH + "</lastModifiedBy>"})
        cases = {
            "xlsx-like": (leak, "HIT"),
            "nested": (zipped({"inner.yak": leak}), "HIT"),
            "clean": (zipped({"docProps/core.xml": "<lastModifiedBy>someone</lastModifiedBy>"}), "CLEAN"),
        }
        for label, (probe, expected) in cases.items():
            with self.subTest(label):
                self.assertEqual(expected, scan(probe))

    def test_utf16_text_at_an_odd_offset_is_found(self):
        # A .NET #US heap entry: one length byte, then the UTF-16 string.
        for label, encoding in (("le", "utf-16-le"), ("be", "utf-16-be")):
            with self.subTest(label):
                self.assertEqual("HIT", scan(b"\x17" + PROFILE_PATH.encode(encoding)))


if __name__ == "__main__":
    unittest.main()
