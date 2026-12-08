#!/usr/bin/env python3
"""Keeps each family's version where it is across the commit of a release-automation PR.

nbgv counts every commit that touches a family's pathFilters into the family's patch number, and cliff.toml leaves the
release-automation commits out of the release notes. Without this script, such a commit gives a family a new version
that has nothing to release. Run it after the PR's other changes and before its commit: for every family whose
pathFilters the uncommitted changes touch, it lowers versionHeightOffset in the family's version.json by one, so the
commit builds the version of its parent. The version.json edit is in the family's own folder, so the commit always
counts for each family that this script changes.

The offset makes up for exactly one commit, so the PR must be squash-merged, which is the only merge method of the
repository.
"""
import json
import subprocess

import families


def git_paths(args):
    output = subprocess.run(["git", *args, "-z"], check=True, capture_output=True, text=True).stdout
    return [path for path in output.split("\0") if path]


def changed_paths():
    return git_paths(["diff", "--name-only", "HEAD"]) + git_paths(["ls-files", "--others", "--exclude-standard"])


def lower_offset(family):
    with open(family.version_file, encoding="utf-8-sig") as handle:
        options = json.load(handle)

    applies_to = options.get("versionHeightOffsetAppliesTo")
    # nbgv ignores an offset that applies to another version, so such an offset counts as 0.
    offset = options.get("versionHeightOffset", 0) if applies_to in (None, options["version"]) else 0
    options["versionHeightOffset"] = offset - 1
    options["versionHeightOffsetAppliesTo"] = options["version"]

    with open(family.version_file, "w", encoding="utf-8", newline="\n") as handle:
        json.dump(options, handle, indent=2)
        handle.write("\n")
    return offset - 1


def main():
    paths = changed_paths()
    touched = [family for family in families.discover() if any(family.is_in_path_filters(path) for path in paths)]
    for family in touched:
        print(f"{family.name}: versionHeightOffset lowered to {lower_offset(family)}.")
    if not touched:
        print("The changes touch no family.")


if __name__ == "__main__":
    main()
