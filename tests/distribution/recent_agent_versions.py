"""Select the two newest published Windows agent alphas, ignoring other products."""
import json
import os
from pathlib import Path
import re
import subprocess


def select_versions(releases):
    versions = {}
    for release in releases:
        match = re.fullmatch(r"v(\d+)\.(\d+)\.(\d+)-alpha\.(\d+)", release["tagName"])
        if match and not release["isDraft"] and release["isPrerelease"]:
            versions[tuple(map(int, match.groups()))] = release["tagName"][1:]
    if len(versions) < 2:
        raise ValueError("Two published agent alphas are required")
    previous, current = sorted(versions)[-2:]
    return versions[previous], versions[current]


if __name__ == "__main__":
    releases = subprocess.check_output([
        "gh", "release", "list", "--limit", "100", "--json", "tagName,isDraft,isPrerelease"
    ], text=True)
    previous, current = select_versions(json.loads(releases))
    print(f"Windows agent upgrade: {previous} -> {current}")
    with Path(os.environ["GITHUB_ENV"]).open("a", encoding="utf-8") as output:
        print(f"PREVIOUS_VERSION={previous}", file=output)
        print(f"EXPECTED_VERSION={current}", file=output)
