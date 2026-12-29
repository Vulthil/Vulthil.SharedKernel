#!/usr/bin/env python3
"""Discovers the package families under src/.

A family is a folder directly under src/ that holds a version.json. Every project folder inside it is one package of
the family, except a project that sets IsPackable to false, such as a source generator that ships inside the package of
another project. All of them share the version that Nerdbank.GitVersioning computes from that version.json. The family's
tag prefix is the folder name in lower case, so a release of src/Messaging is tagged messaging/vX.Y.Z.
"""
import json
import os
import re
from dataclasses import dataclass
from pathlib import PureWindowsPath

SRC_ROOT = "src"
VERSION_FILE = "version.json"
REPO_ROOT_PREFIX = ":/"
PROJECT_REFERENCE = re.compile(r'<ProjectReference\s+Include="([^"]+)"')
NOT_PACKABLE = re.compile(r"<IsPackable>\s*false\s*</IsPackable>", re.IGNORECASE)


@dataclass(frozen=True)
class Family:
    name: str
    directory: str
    projects: tuple
    path_filters: tuple

    @property
    def tag_prefix(self):
        return self.name.lower()

    @property
    def display_name(self):
        return f"Vulthil.{self.name}"

    @property
    def packages(self):
        """The projects that dotnet pack makes a package of."""
        return tuple(project for project in self.projects if not NOT_PACKABLE.search(self.project_content(project)))

    @property
    def version_file(self):
        return os.path.join(self.directory, VERSION_FILE)

    @property
    def baseline_file(self):
        return os.path.join(self.directory, "Directory.Build.props")

    def project_content(self, project):
        with open(os.path.join(self.directory, project, f"{project}.csproj"), encoding="utf-8-sig") as handle:
            return handle.read()

    def tag(self, version):
        return f"{self.tag_prefix}/v{version}"

    def stable_tag_pattern(self):
        # The releases before the family split shipped every package under one plain vX.Y.Z tag, so such a tag is
        # also the last release of every family.
        return rf"^({self.tag_prefix}/)?v[0-9]+\.[0-9]+\.[0-9]+$"

    def change_paths(self):
        """Returns the repository-relative globs whose changes belong to this family.

        These are the version.json pathFilters (the family folder and the shared build files),
        plus each project's folder from before the family split, so the notes of the family's first release after the
        split still list the commits made under the old paths.
        """
        paths = []
        for path_filter in self.path_filters:
            if path_filter.startswith(REPO_ROOT_PREFIX):
                paths.append(path_filter[len(REPO_ROOT_PREFIX):])
            elif path_filter == ".":
                paths.append(f"{self.directory}/**")
            else:
                paths.append(f"{self.directory}/{path_filter}")
        paths.extend(f"{SRC_ROOT}/{project}/**" for project in self.projects)
        return paths

    def is_in_path_filters(self, path):
        """Returns whether the repository-relative path is one of the version.json pathFilters or under one of them.

        A commit that changes such a path moves the family's nbgv version.
        """
        for path_filter in self.path_filters:
            if path_filter.startswith(REPO_ROOT_PREFIX):
                root = path_filter[len(REPO_ROOT_PREFIX):]
            elif path_filter == ".":
                root = self.directory
            else:
                root = f"{self.directory}/{path_filter}"
            if path == root or path.startswith(f"{root}/"):
                return True
        return False

    def is_preview(self):
        with open(self.version_file, encoding="utf-8-sig") as handle:
            return "-" in str(json.load(handle)["version"])

    def dependencies(self, all_families):
        """Returns the other families whose projects this family's projects reference."""
        result = {}
        for project in self.projects:
            project_dir = os.path.join(self.directory, project)
            for include in PROJECT_REFERENCE.findall(self.project_content(project)):
                target = os.path.normpath(os.path.join(project_dir, PureWindowsPath(include).as_posix()))
                for other in all_families:
                    if other.name != self.name and target.startswith(os.path.normpath(other.directory) + os.sep):
                        result[other.name] = other
        return [result[name] for name in sorted(result)]


def discover(src_root=SRC_ROOT):
    families = []
    for name in sorted(os.listdir(src_root)):
        directory = os.path.join(src_root, name).replace(os.sep, "/")
        version_file = os.path.join(directory, VERSION_FILE)
        if not os.path.isfile(version_file):
            continue
        with open(version_file, encoding="utf-8-sig") as handle:
            options = json.load(handle)
        projects = tuple(
            sorted(
                entry
                for entry in os.listdir(directory)
                if os.path.isfile(os.path.join(directory, entry, f"{entry}.csproj"))
            )
        )
        families.append(Family(name, directory, projects, tuple(options.get("pathFilters", ["."]))))
    return families


def in_dependency_order(all_families):
    """Returns the families ordered so that every family comes after the families it references."""
    ordered = []
    remaining = list(all_families)
    while remaining:
        placed = {family.name for family in ordered}
        ready = [
            family
            for family in remaining
            if all(dependency.name in placed for dependency in family.dependencies(all_families))
        ]
        if not ready:
            cycle = ", ".join(family.tag_prefix for family in remaining)
            raise SystemExit(f"The families {cycle} reference each other in a cycle.")
        ordered.extend(ready)
        remaining = [family for family in remaining if family not in ready]
    return ordered


def find(name, src_root=SRC_ROOT):
    for family in discover(src_root):
        if family.name.lower() == name.lower():
            return family
    known = ", ".join(family.tag_prefix for family in discover(src_root))
    raise SystemExit(f"Unknown family '{name}'; expected one of {known}.")
