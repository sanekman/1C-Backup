"""Choose checks for a branch delta. Release tags and explicit runs use the full pipeline."""
import json
import os
from pathlib import Path
import subprocess
from urllib.parse import urlencode


CONTRACTS = {
    "ServerMonitoringContracts.cs", "AgentCapabilities.cs", "ConfigurationReceiptContracts.cs",
    "RemoteRunContracts.cs", "ManagedSecretRequirements.cs",
}
ALL = {"full", "server", "gateway", "installer"}
FILTERS = {
    "schedule": ("Schedule", "JobStore", "AgentConfiguration", "LocalAgentHost"),
    "postgres": ("PostgreSql", "DatabaseExecution"),
    "sql": ("Sql", "DatabaseExecution"),
    "storage": ("Storage", "Retention", "Delivery", "Destinations", "DiskSpace", "WebDav",
                "GoogleDrive", "RemoteGateway", "FileFolderBackup", "FileChain", "Recovery"),
}


def checks_for(path):
    name = Path(path).name
    if path in {"Directory.Build.props", "global.json", "SPBackup.slnx"}:
        return ALL
    if path.startswith(("src/SPBackup.Server/", "tests/SPBackup.Server.Tests/", "tests/server/",
                        "deploy/server/", "tools/server-", "tools/build_server", "tools/publish_server",
                        "tools/dev_server", "tools/update_server", "tools/verify_server", "tools/prepare_server",
                        ".github/workflows/server.yml", ".github/workflows/server-checks.yml", "docs/server-")):
        return {"server"}
    if path.startswith(("src/SPBackup.StorageBridge/", "deploy/storage/", "tests/storage/",
                        "tools/build_storage", "tools/check_storage", "tools/publish_storage",
                        ".github/workflows/storage.yml", ".github/workflows/storage-checks.yml")):
        return {"gateway"}
    if path == ".dockerignore":
        return {"server", "gateway"}
    if path == "tools/legacy_apphosts.py":
        return ALL
    if path.startswith("src/SPBackup.Remote/"):
        return {"gateway", "full"}
    if path.startswith("tests/shared/") or path == "tools/windows_signing.py":
        return {"full", "server", "installer"}
    if path == "tests/distribution/verify_smb_restore.ps1":
        return {"storage"}
    # These published-installer probes run independently of the build.
    if path in {"tests/distribution/retention_upgrade.ps1", "tests/distribution/recent_agent_versions.py"}:
        return set()
    if path.startswith(("tools/build_windows_distribution", "tools/build_windows_installer", "tools/windows-installer.",
                        "tools/publish_windows_update", "tests/distribution/", "src/SPBackup.Desktop/UpdateHandoff",
                        "src/SPBackup.Desktop/ApplicationUpdate", "src/SPBackup.Core/ApplicationUpdates")):
        return {"installer", "full"}
    if path.startswith(("src/SPBackup.Desktop/", "docs/user-guide", "docs/notifications.md",
                        "docs/storage-bridge.md", "tools/render_user_guide", "tests/encryption/")):
        return {"ui"}
    if path.startswith(("src/SPBackup.Core/", "tests/SPBackup.Core.Tests/")):
        if name in CONTRACTS:
            return {"server", "full"}
        if name.startswith(("RemoteGateway", "RemoteProtocol")):
            return {"gateway", "full"}
        if path.startswith("tests/"):
            # Use only known test classes covered by the filter. Unknown fixtures need full coverage.
            if name in {"RetentionTests.cs", "DeliveryRecoveryTests.cs", "DatabaseExecutionTests.cs"}:
                return {"full"}
            for group, fragments in FILTERS.items():
                if any(name == fragment + "Tests.cs" for fragment in fragments):
                    return {group}
            return {"full"}
        if name.startswith(("BackupSchedule", "JobSchedule", "StartupBackupSchedule", "CalendarSchedule",
                            "Schedule", "AgentSettings", "JobStore")):
            return {"schedule"}
        if name.startswith(("PostgreSql", "WindowsPostgreSql", "NativePostgreSql")):
            return {"postgres"}
        if name.startswith(("SqlServer", "SqlHistory", "SqlAuthentication", "WindowsSql", "NativeSqlServer")):
            return {"sql"}
        if name.startswith(("FileBackupStorage", "FileStorage", "Ftp", "WebDavBackupStorage",
                            "GoogleDrive", "WindowsNetworkShare", "RoutedBackupStorage", "NetworkShare")):
            return {"storage"}
        # Includes retention, deletion, catalog, recovery and shared execution paths.
        return {"full"}
    if path.startswith(("tests/postgresql/", "tools/windows_postgresql/", "tests/WindowsPostgreSql")):
        return {"postgres"}
    # The VM controller and its dedicated probe are built by windows-lab.yml.
    if path.startswith("tools/windows_vm/") or path == "tests/WindowsAgentServiceSmoke/RemoteSql.cs":
        return set()
    if path.startswith("tests/WindowsAgentServiceSmoke/") and name in {"ManagedVerification.cs", "ManagedDatabases.cs", "Program.cs"}:
        return {"service"}
    if path.startswith(("tools/windows_sql/", "tests/WindowsSql")):
        return {"sql"}
    if path.startswith("tests/ftp/"):
        return {"storage"}
    if path in {".github/workflows/ci.yml", "tools/ci_checks.py"}:
        return {"ui"}
    if path.startswith(("docs/", ".github/", "tests/ci/")) or path in {"AGENTS.md", "README.md", ".gitignore"}:
        return set()
    return {"full"}


def plan(paths):
    checks = set().union(*(checks_for(path) for path in paths))
    if "full" in checks:
        checks.update(("ui", "sql", "postgres", "storage", "service"))
    if "schedule" in checks:
        checks.add("service")
    classes = sorted({item for group in checks for item in FILTERS.get(group, ())})
    result = {key: "true" for key in checks}
    if classes and "full" not in checks:
        result["filter"] = "|".join("FullyQualifiedName~" + item for item in classes)
    if checks.intersection({"full", "ui", "schedule", "postgres", "sql", "storage"}):
        result["agent"] = "true"
    return result


def changed_paths():
    event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text(encoding="utf-8"))
    if "pull_request" in event:
        # The checkout is GitHub's test merge. Compare it to the actual base.
        base = event["pull_request"]["base"]["sha"]
    else:
        # Include earlier unverified pushes, even when a later commit changes only docs.
        query = urlencode({"branch": os.environ["GITHUB_REF_NAME"], "event": "push",
                           "status": "success", "per_page": 100})
        response = subprocess.check_output(
            ["gh", "api", f"repos/{os.environ['GITHUB_REPOSITORY']}/actions/runs?{query}"])
        base = next((run["head_sha"] for run in json.loads(response)["workflow_runs"]
                     if run["path"] == ".github/workflows/ci.yml"
                     and run["run_number"] < int(os.environ["GITHUB_RUN_NUMBER"])), None)
    if not base or subprocess.run(["git", "merge-base", "--is-ancestor", base, "HEAD"]).returncode:
        raise ValueError("No verified ancestor in the checkout")
    diff = subprocess.check_output(["git", "diff", "--name-only", "--no-renames", "-z", base, "HEAD"])
    return diff.decode("utf-8").split("\0")[:-1]


if __name__ == "__main__":
    if os.environ["GITHUB_REF_TYPE"] == "tag" or os.environ["GITHUB_EVENT_NAME"] == "workflow_dispatch":
        selection = plan(["src/SPBackup.Agent/"])
    else:
        try:
            selection = plan(changed_paths())
        except (KeyError, ValueError, OSError, subprocess.CalledProcessError) as error:
            print(f"::warning::Cannot determine changed files, running all checks ({error})")
            selection = plan(["SPBackup.slnx"])
    print("Selected:", ", ".join(sorted(selection)) or "no build required")
    with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
        for key, value in selection.items():
            print(f"{key}={value}", file=output)
