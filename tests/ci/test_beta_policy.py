from pathlib import Path
import unittest


class BetaPolicyTests(unittest.TestCase):
    def test_beta_tags_only_create_drafts(self):
        workflow = Path(".github/workflows/ci.yml").read_text(encoding="utf-8")
        steps = workflow.split("\n      - ")
        closed = "github.ref_type == 'tag' && contains(github.ref_name, '-beta.')"
        public = ("github.ref_type == 'tag' && !contains(github.ref_name, '-beta.') && "
                  "(contains(github.ref_name, '-alpha.') || contains(github.ref_name, '-preview.'))")
        releases = [s for s in steps if "gh release create" in s]
        self.assertEqual(2, len(releases))
        for step in releases:
            self.assertEqual("if: " + (closed if "--draft" in step else public), step.splitlines()[0])
        upload, = [s for s in steps if "upload-artifact@" in s and "name: windows-x64-distribution" in s]
        self.assertIn("if: inputs.closed_beta_candidate != true && (github.ref_type != 'tag' || !contains(github.ref_name, '-beta.'))", upload)
        self.assertIn("if: inputs.closed_beta_candidate && github.ref_type != 'branch'", workflow)
        report, = [s for s in steps if "name: closed-beta-verification" in s]
        self.assertIn("if: inputs.closed_beta_candidate", report)
        self.assertEqual([line.strip() for line in report.splitlines() if line.strip().startswith("artifacts/")], [
            "artifacts/installer-result.json",
            "artifacts/retention-upgrade/result.json",
            "artifacts/SP-Backup-*-windows-x64-setup.exe.sha256",
            "artifacts/SP-Backup-*-windows-x64.zip.sha256",
        ])
        publish, = [s for s in steps if "python tools/publish_windows_update.py" in s]
        self.assertEqual("if: " + public, publish.splitlines()[0])
        upgrade, = [s for s in steps if "name: Check closed beta upgrade" in s]
        self.assertIn(f"if: inputs.closed_beta_candidate || ({closed})", upgrade)
        self.assertIn("$env:EXPECTED_VERSION = (Get-Content artifacts/distribution-version.txt).Trim()", upgrade)
        self.assertIn("else { '0.2.0-beta.1' }", upgrade)
        script = Path("tests/distribution/retention_upgrade.ps1").read_text(encoding="utf-8")
        self.assertLess(script.index('Get-FileHash -LiteralPath $installer'), script.index('Start-Process -FilePath $installer'))
