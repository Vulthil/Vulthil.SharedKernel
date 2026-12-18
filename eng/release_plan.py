#!/usr/bin/env python3
"""Plans and collects a release of the package families under src/.

plan (before the build):
    For every family, computes the public release version with nbgv and the notes of its unreleased commits with
    git-cliff. A family is released when its version has no tag yet AND the notes list at least one commit; the
    notes skip release-automation commits (cliff.toml), so the commit that marks a release's public API as shipped
    does not cause another release on its own, and eng/keep_family_versions.py keeps that commit from moving the
    family's version. A version can still have no tag and no notes, for example after a commit that only bumps the
    version, and a pack stamps each project reference with the referenced family's current version, so a family is
    also released, with notes that say it has no changes of its own, when a package of another family references a
    version of it that has no tag: a family released in this run references the current versions, and the packages
    of a family's newest stable tag in the history of HEAD reference the versions of that tag's commit, where they
    were packed. A referenced version that is no longer the family's current version cannot be released; the plan
    warns about it, and NuGet restores the next higher version. For each released family this writes the full notes to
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

wait (after the publish):
    Waits until nuget.org lists every package of the families in --plan at its planned version. A pull request that
    raises a package validation baseline restores the baseline packages from nuget.org, and the restore fails with
    NU1102 until nuget.org lists them. nuget.org lists the packages of one family minutes apart, so every package is
    checked. Fails when a package is still not listed after --timeout-minutes.
"""
import argparse
import glob
import json
import os
import re
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request
import zipfile

import families

# nuget.org rejects a package whose release notes are longer than 35,000 characters.
PACKAGE_NOTES_LIMIT = 30000
NUGET_FLAT_CONTAINER = "https://api.nuget.org/v3-flatcontainer"
DEFAULT_REPOSITORY = "Vulthil/Vulthil.SharedKernel"
STABLE_VERSION = re.compile(r"^[0-9]+\.[0-9]+\.[0-9]+$")


def run(args):
    return subprocess.run(args, check=True, capture_output=True, text=True).stdout.strip()


def public_version(family, commit="HEAD"):
    return run(
        [
            "dotnet", "nbgv", "get-version", commit,
            "-p", family.directory, "-v", "NuGetPackageVersion", "--public-release=true",
        ]
    )


def tag_exists(tag):
    return subprocess.run(["git", "rev-parse", "-q", "--verify", f"refs/tags/{tag}"], capture_output=True).returncode == 0


def newest_stable_tag(family):
    prefix = f"{family.tag_prefix}/v"
    tags = run(["git", "tag", "--list", "--merged", "HEAD", f"{prefix}*"]).splitlines()
    versions = [tag[len(prefix):] for tag in tags]
    stable = [version for version in versions if STABLE_VERSION.match(version)]
    if not stable:
        return None
    return family.tag(max(stable, key=lambda version: tuple(int(part) for part in version.split("."))))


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


def add_referenced_families(all_families, candidates, releasing):
    pending = [(family, newest_stable_tag(family)) for family in all_families]
    pending = [(family, tag) for family, tag in pending if tag]
    pending += [(family, "HEAD") for family in all_families if family.name in releasing]
    while pending:
        dependent, commit = pending.pop(0)
        version = candidates[dependent.name]["version"] if commit == "HEAD" else commit.partition("/v")[2]
        title = f"{dependent.display_name} {version}"
        for dependency in dependent.dependencies(all_families):
            candidate = candidates[dependency.name]
            referenced = candidate["version"] if commit == "HEAD" else public_version(dependency, commit)
            if tag_exists(dependency.tag(referenced)):
                continue
            if referenced != candidate["version"]:
                print(
                    f"::warning::{title} references {dependency.display_name} {referenced}, which was never released; "
                    f"NuGet restores the next higher version instead."
                )
            if candidate["tagged"]:
                continue
            candidate["needed_by"].append(title)
            if dependency.name not in releasing:
                releasing.add(dependency.name)
                pending.append((dependency, "HEAD"))


def plan(args):
    os.makedirs(args.notes_dir, exist_ok=True)
    os.makedirs(os.path.dirname(args.output) or ".", exist_ok=True)
    all_families = families.discover()
    candidates = {}
    releasing = set()
    for family in all_families:
        notes_file = os.path.join(family.directory, "RELEASE_NOTES.md")
        if os.path.exists(notes_file):
            os.remove(notes_file)

        version = public_version(family)
        tag = family.tag(version)
        tagged = tag_exists(tag)
        notes = "" if tagged else unreleased_notes(family, args.git_cliff)
        candidates[family.name] = {"version": version, "tag": tag, "tagged": tagged, "notes": notes, "needed_by": []}
        if notes:
            releasing.add(family.name)

    add_referenced_families(all_families, candidates, releasing)

    released = []
    for family in all_families:
        candidate = candidates[family.name]
        version, tag, notes = candidate["version"], candidate["tag"], candidate["notes"]
        if candidate["tagged"]:
            print(f"{family.name}: {tag} already exists; skipped.")
            continue
        if family.name not in releasing:
            print(f"{family.name}: no unreleased changes since its last release; skipped.")
            continue
        if not notes:
            dependents = list(dict.fromkeys(candidate["needed_by"]))
            verb = "needs" if len(dependents) == 1 else "need"
            notes = f"This release has no changes of its own. {', '.join(dependents)} {verb} this version."
            print(f"{family.name}: no unreleased changes, but {', '.join(dependents)} {verb} {version}.")

        notes_file = os.path.join(family.directory, "RELEASE_NOTES.md")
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


def is_listed(package_id, version):
    url = f"{NUGET_FLAT_CONTAINER}/{package_id.lower()}/index.json"
    try:
        with urllib.request.urlopen(url, timeout=30) as response:
            return version.lower() in json.load(response)["versions"]
    except urllib.error.HTTPError as error:
        # The index of a package that nuget.org does not list yet is a 404.
        if error.code == 404:
            return False
        print(f"::warning::nuget.org answered {error.code} for {url}; trying again.")
        return False
    except (urllib.error.URLError, TimeoutError, ValueError) as error:
        print(f"::warning::Could not read {url} ({error}); trying again.")
        return False


def wait(args):
    with open(args.plan, encoding="utf-8") as handle:
        planned = json.load(handle)
    pending = [(package, entry["version"]) for entry in planned for package in entry["packages"]]
    deadline = time.monotonic() + args.timeout_minutes * 60
    while True:
        still_pending = []
        for package, version in pending:
            if is_listed(package, version):
                print(f"nuget.org lists {package} {version}.")
            else:
                still_pending.append((package, version))
        pending = still_pending
        if not pending:
            print("nuget.org lists every released package.")
            return 0
        if time.monotonic() >= deadline:
            for package, version in pending:
                print(
                    f"::error::nuget.org does not list {package} {version} after {args.timeout_minutes:g} minutes. "
                    "A pull request that raises its baseline fails with NU1102 until it does; re-run the failed "
                    "check then."
                )
            return 1
        print(f"Waiting {args.interval_seconds:g}s for nuget.org to list {len(pending)} more package(s).")
        time.sleep(args.interval_seconds)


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

    wait_parser = commands.add_parser("wait", help="Wait until nuget.org lists every package of the planned families")
    wait_parser.add_argument("--plan", default="artifacts/release-plan.json", help="Plan file to read (default: artifacts/release-plan.json)")
    wait_parser.add_argument("--timeout-minutes", type=float, default=30, help="Longest time to wait in total (default: 30)")
    wait_parser.add_argument("--interval-seconds", type=float, default=30, help="Time between two checks (default: 30)")

    args = parser.parse_args()
    commands_by_name = {"plan": plan, "collect": collect, "wait": wait}
    return commands_by_name[args.command](args)


if __name__ == "__main__":
    sys.exit(main())
