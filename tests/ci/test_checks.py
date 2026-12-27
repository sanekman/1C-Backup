import unittest
from pathlib import Path
from xml.etree import ElementTree

from tools.ci_checks import plan


class ChecksTests(unittest.TestCase):
    def test_smb_restore_fixture_needs_no_installer(self):
        selected = plan(["tests/distribution/verify_smb_restore.ps1"])
        self.assertIn("storage", selected)
        self.assertNotIn("installer", selected)

    def test_managed_service_fixture(self):
        self.assertEqual({"service": "true"}, plan(["tests/WindowsAgentServiceSmoke/ManagedDatabases.cs"]))

    def test_desktop_and_docs_skip_native_and_packaging_jobs(self):
        self.assertEqual({}, plan(["docs/windows-roadmap.md"]))
        self.assertEqual({"ui", "agent"}, set(plan(["src/SPBackup.Desktop/MainWindow.xaml"])))

    def test_combined_changes_keep_all_selected_groups(self):
        selected = plan(["src/SPBackup.Core/BackupScheduler.cs",
                         "src/SPBackup.Core/PostgreSqlToolDiscovery.cs",
                         "src/SPBackup.Desktop/MainWindow.xaml"])
        self.assertEqual({"agent", "schedule", "service", "postgres", "ui", "filter"}, set(selected))
        self.assertIn("FullyQualifiedName~Schedule", selected["filter"])
        self.assertIn("FullyQualifiedName~PostgreSql", selected["filter"])

    def test_data_safety_and_unknown_core_changes_use_full_windows_checks(self):
        for name in ("BackupRetention", "FileBackupRestorer", "BackupCatalog", "FutureComponent"):
            selected = plan([f"src/SPBackup.Core/{name}.cs"])
            self.assertTrue({"agent", "full", "ui", "storage", "service", "sql", "postgres"} <= selected.keys())
            self.assertFalse({"server", "gateway", "filter", "installer"} & selected.keys())

    def test_unknown_baseline_and_release_policy(self):
        self.assertTrue({"server", "gateway", "full", "installer"} <= plan(["SPBackup.slnx"]).keys())
        self.assertIn("full", plan(["tests/SPBackup.Core.Tests/RetentionTests.cs"]))
        self.assertIn("schedule", plan(["tests/SPBackup.Core.Tests/ScheduleTests.cs"]))

    def test_component_boundaries(self):
        self.assertEqual({"server"}, set(plan(["src/SPBackup.Server/Program.cs"])))
        self.assertEqual({"gateway"}, set(plan(["src/SPBackup.StorageBridge/Program.cs"])))
        self.assertIn("gateway", plan(["src/SPBackup.Remote/Transfer.cs"]))
        self.assertIn("installer", plan(["tools/build_windows_installer.py"]))
        self.assertIn("storage", plan(["src/SPBackup.Core/FileBackupStorage.cs"]))
        self.assertIn("sql", plan(["src/SPBackup.Core/SqlServerConnectionFactory.cs"]))

    def test_linked_agent_contracts_also_test_server(self):
        project = Path("src/SPBackup.Server/SPBackup.Server.csproj")
        for node in ElementTree.parse(project).iter("Compile"):
            path = node.get("Include", "")
            if path.startswith("../SPBackup.Core/"):
                self.assertIn("server", plan(["src/" + path[3:]]))
