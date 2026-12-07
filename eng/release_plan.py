#!/usr/bin/env python3
"""Plans and collects a release of the package families under src/.

plan (before the build):
    For every family, computes the public release version with nbgv and the notes of its unreleased commits with
    git-cliff. A family is released when its version has no tag yet AND the notes list at least one commit; the
    notes skip release-automation commits (cliff.toml), so the commit that marks a release's public API as shipped
    does not cause another release on its own. For each released family this writes the full notes to
    <notes-dir>/<prefix>.md (the GitHub Release body) and a copy capped to nuget.org's release notes limit to
    RELEASE_NOTES.md next to the family's version.json, which src/Directory.Build.props packs as the packages'
    release notes. The plan is written as JSON to --output, and the GITHUB_OUTPUT key "has_stable" says whether a
    released family has a stable version. The plan stays out of GITHUB_OUTPUT: GitHub drops a job output that
    contains a secret's value, and the package ids start with the NuGet.org account name that the release workflow
    holds as a secret. Fails when no family has anything to release.

collect (after the pack):
    Checks that every planned family's packages are in --artifacts at the planned version, and moves the packages
    of the families that are not released into <artifacts>/skipped, so the publish steps push only released
    packages.
"""
import argparse
import glob
import json
import os
import re
import shutil
import subprocess
import sys
import zipfile

import families

# nuget.org rejects a package whose release notes are longer than 35,000 characters.
PACKAGE_NOTES_LIMIT = 30000
DEFAULT_REPOSITORY = "Vulthil/Vulthil.SharedKernel"


def run(args):
    return subprocess.run(args, check=True, capture_output=True, text=True).stdout.strip()


def public_version(family):
    return run(
        ["dotnet", "nbgv", "get-version", "-p", family.directory, "-v", "NuGetPackageVersion", "--public-release=true"]
    )


def tag_exists(tag):
    return subprocess.run(["git", "rev-parse", "-q", "--verify", f"refs/tags/{tag}"], capture_output=True).returncode == 0


def unreleased_notes(family, git_cliff):
    args = [git_cliff, "--config", "cliff.toml", "--unreleased", "--strip", "header"]
    args += ["--tag-pattern", family.stable_tag_pattern()]
    for path in family.change_paths():
        args += ["--include-path", path]
    return run(args)


def cap_notes(notes, release_url):
    if len(notes) <= PACKAGE_NOTES_LIMIT:
        return notes
    footer = f"\n\nThe full release notes are at {release_url}"
    cut = notes.rfind("\n", 0, PACKAGE_NOTES_LIMIT - len(footer))
    return notes[:cut].rstrip() + footer


def write_output(values):
    output = os.environ.get("GITHUB_OUTPUT")
    if not output:
        return
    with open(output, "a", encoding="utf-8") as handle:
        for key, value in values.items():
            handle.write(f"{key}={value}\n")


def plan(args):
    os.makedirs(args.notes_dir, exist_ok=True)
    os.makedirs(os.path.dirname(args.output) or ".", exist_ok=True)
    released = []
    for family in families.discover():
        notes_file = os.path.join(family.directory, "RELEASE_NOTES.md")
        if os.path.exists(notes_file):
            os.remove(notes_file)

        version = public_version(family)
        tag = family.tag(version)
        if tag_exists(tag):
            print(f"{family.name}: {tag} already exists; skipped.")
            continue

        notes = unreleased_notes(family, args.git_cliff)
        if not notes:
            print(f"{family.name}: no unreleased changes since its last release; skipped.")
            continue

        release_url = f"https://github.com/{args.repository}/releases/tag/{tag}"
        full_notes_file = os.path.join(args.notes_dir, f"{family.tag_prefix}.md")
        with open(full_notes_file, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(notes + "\n")
        with open(notes_file, "w", encoding="utf-8", newline="\n") as handle:
            handle.write(cap_notes(notes, release_url) + "\n")

        released.append(
            {
                "family": family.name,
                "directory": family.directory,
                "version": version,
                "tag": tag,
                "title": f"{family.display_name} {version}",
                "prerelease": "-" in version,
                "notes": full_notes_file.replace(os.sep, "/"),
                "packages": list(family.projects),
                "probe_package": family.probe_package().lower(),
            }
        )
        print(f"{family.name}: releasing {version} as {tag}.")

    with open(args.output, "w", encoding="utf-8", newline="\n") as handle:
        json.dump(released, handle, indent=2)
        handle.write("\n")

    has_stable = any(not entry["prerelease"] for entry in released)
    write_output({"has_stable": "true" if has_stable else "false"})

    if not released:
        print("::error::No family has unreleased changes, so there is nothing to release.")
        return 1
    return 0


def package_identity(path):
    with zipfile.ZipFile(path) as package:
        nuspec = next(name for name in package.namelist() if name.endswith(".nuspec") and "/" not in name)
        content = package.read(nuspec).decode("utf-8-sig")
    package_id = re.search(r"<id>([^<]+)</id>", content).group(1)
    version = re.search(r"<version>([^<]+)</version>", content).group(1)
    return package_id, version


def collect(args):
    with open(args.plan, encoding="utf-8") as handle:
        planned = json.load(handle)
    planned_versions = {
        package: entry["version"] for entry in planned for package in entry["packages"]
    }

    skipped_dir = os.path.join(args.artifacts, "skipped")
    os.makedirs(skipped_dir, exist_ok=True)
    found = set()
    errors = 0
    for path in sorted(glob.glob(os.path.join(args.artifacts, "*.nupkg"))):
        package_id, version = package_identity(path)
        symbols = path[: -len(".nupkg")] + ".snupkg"
        if package_id not in planned_versions:
            for file in (path, symbols):
                if os.path.exists(file):
                    shutil.move(file, os.path.join(skipped_dir, os.path.basename(file)))
            continue
        if version != planned_versions[package_id]:
            print(f"::error::{package_id} packed as {version}, but the plan releases {planned_versions[package_id]}.")
            errors += 1
        found.add(package_id)

    for package_id in sorted(set(planned_versions) - found):
        print(f"::error::{package_id} is planned for release, but no package was packed for it.")
        errors += 1

    print(f"Collected {len(found)} package(s) of {len(planned)} released family(ies).")
    return 1 if errors else 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)

    plan_parser = commands.add_parser("plan", help="Decide which families to release and write their notes")
    plan_parser.add_argument("--output", default="artifacts/release-plan.json", help="Plan file to write (default: artifacts/release-plan.json)")
    plan_parser.add_argument("--notes-dir", default="artifacts/release-notes", help="Folder for the full notes (default: artifacts/release-notes)")
    plan_parser.add_argument("--git-cliff", default="git-cliff", help="git-cliff executable (default: git-cliff)")
    plan_parser.add_argument(
        "--repository",
        default=os.environ.get("GITHUB_REPOSITORY", DEFAULT_REPOSITORY),
        help="owner/name of the GitHub repository, for links to the releases",
    )

    collect_parser = commands.add_parser("collect", help="Keep only the packed packages of the released families")
    collect_parser.add_argument("--plan", default="artifacts/release-plan.json", help="Plan file to read (default: artifacts/release-plan.json)")
    collect_parser.add_argument("--artifacts", default="artifacts", help="Folder with the packed packages (default: artifacts)")

    args = parser.parse_args()
    return plan(args) if args.command == "plan" else collect(args)


if __name__ == "__main__":
    sys.exit(main())
