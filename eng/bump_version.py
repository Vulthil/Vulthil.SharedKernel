#!/usr/bin/env python3
"""Bumps the Major.Minor version in src/<Family>/version.json without committing.

Usage: bump_version.py <family|all> <bump type>, where <family> is a family's tag prefix (e.g. messaging) and "all"
bumps every family, in dependency order.

The version is written as Major.Minor, so nbgv computes the patch from the git height: the number of commits since
the version changed that touch the family's pathFilters. The bump also sets versionHeightOffset to -1 for the new
version (versionHeightOffsetAppliesTo), so the commit that changes the version builds as Major.Minor.0. Every other
nbgv setting is kept as it is. For the calling workflow, the GITHUB_OUTPUT key "summary" holds what was bumped
(e.g. "messaging version to 2.1") and "slug" a branch-name-safe form of it.

Bump types:
    major   2.1 -> 3.0
    minor   2.1 -> 2.2
    stable  2.0.0-preview.{height} -> 2.0   (closes a preview line; refused on a stable family, which "all" skips)

Every bump type drops a prerelease tag, so a preview line is closed with "stable" or moved on with major or minor.
A family is refused while a family it references is still on a preview line, so families go stable in dependency
order: Results, then Extensions, then SharedKernel, then Messaging, Testing and Varig ("all" bumps them in that
order).
"""
import json
import os
import sys

import families

VALID_BUMPS = ("major", "minor", "stable")


def next_version(raw, bump_type):
    """Returns the bumped version, or None for a stable bump of a version that is already stable."""
    core, _, prerelease = raw.partition("-")
    parts = core.split(".")
    major = int(parts[0]) if len(parts) > 0 and parts[0] else 0
    minor = int(parts[1]) if len(parts) > 1 and parts[1] else 0

    if bump_type == "major":
        return f"{major + 1}.0"
    if bump_type == "minor":
        return f"{major}.{minor + 1}"
    if not prerelease:
        return None
    return f"{major}.{minor}"


def refuse_stable_on_preview(family, new_version):
    # NuGet refuses to pack a stable package with a prerelease dependency (NU5104, an error under
    # TreatWarningsAsErrors), and only the Release workflow's public pack would hit it, after the bump is merged.
    preview = [other.tag_prefix for other in family.dependencies(families.discover()) if other.is_preview()]
    if preview:
        sys.exit(
            f"{family.tag_prefix} {new_version} would be a stable release that depends on the preview "
            f"family(ies) {', '.join(preview)}, which NuGet refuses (NU5104). Make those families stable first."
        )


def bumped_options(options, new_version):
    result = {}
    for key, value in options.items():
        if key in ("versionHeightOffset", "versionHeightOffsetAppliesTo"):
            continue
        result[key] = value
        if key == "version":
            result["version"] = new_version
            result["versionHeightOffset"] = -1
            result["versionHeightOffsetAppliesTo"] = new_version
    return result


def bump(family, bump_type):
    with open(family.version_file, encoding="utf-8-sig") as handle:
        options = json.load(handle)

    raw = str(options["version"])
    new_version = next_version(raw, bump_type)
    if new_version is None:
        print(f"{family.tag_prefix} version {raw} is already stable; skipped.")
        return None
    refuse_stable_on_preview(family, new_version)

    with open(family.version_file, "w", encoding="utf-8", newline="\n") as handle:
        json.dump(bumped_options(options, new_version), handle, indent=2)
        handle.write("\n")
    print(f"Bumped {family.tag_prefix} version: {raw} -> {new_version}")
    return new_version


def describe(bumped, family_count):
    versions = {version for _, version in bumped}
    if len(bumped) == 1:
        family, version = bumped[0]
        return f"{family.tag_prefix} version to {version}", f"{family.tag_prefix}-{version}"
    if len(bumped) == family_count and len(versions) == 1:
        version = versions.pop()
        return f"every family version to {version}", f"all-{version}"
    parts = ", ".join(f"{family.tag_prefix} {version}" for family, version in bumped)
    slug = "-".join(f"{family.tag_prefix}-{version}" for family, version in bumped)
    return f"family versions to {parts}", slug


def main():
    if len(sys.argv) != 3:
        sys.exit("Usage: bump_version.py <family|all> <major|minor|stable>")
    bump_type = sys.argv[2]
    if bump_type not in VALID_BUMPS:
        sys.exit(f"Unknown bump type '{bump_type}'; expected one of {', '.join(VALID_BUMPS)}.")

    if sys.argv[1] == "all":
        targets = families.in_dependency_order(families.discover())
    else:
        targets = [families.find(sys.argv[1])]

    bumped = []
    for family in targets:
        new_version = bump(family, bump_type)
        if new_version is not None:
            bumped.append((family, new_version))
    if not bumped:
        sys.exit("Nothing to bump: every family is already stable; use major or minor.")

    summary, slug = describe(bumped, len(families.discover()))
    output = os.environ.get("GITHUB_OUTPUT")
    if output:
        with open(output, "a", encoding="utf-8") as handle:
            handle.write(f"summary={summary}\n")
            handle.write(f"slug={slug}\n")
    print(f"Bumped {summary}.")


if __name__ == "__main__":
    main()
