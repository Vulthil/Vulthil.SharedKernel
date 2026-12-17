# CLAUDE.md

## Git
- Do not commit without explicit permission. Allow the developers a chance to review the code and give feedback before committing.
- Do not create commit descriptions. Only suggest the one-line commit message that describes the change.
- Write the commit message and the PR title in the Conventional Commits form `<type>(<scope>): <description>` (types in `.github/CONTRIBUTING.md`); the squash merge takes its subject from one of them, and the release notes group changes by that type.
- Do not add Co-Authored-By trailers.

## Versioning
- Packages are versioned per family: each folder under `src/` with a `version.json` (Results, Extensions, SharedKernel, Messaging, Testing, Varig) is one family, and every project in it shares its version. A new package goes into the family its name starts with; a package that integrates a test framework (such as `Vulthil.xUnit`) goes into Testing.
- Never edit a patch number: Nerdbank.GitVersioning computes it from the commits that touch the family folder or the shared build files (the `pathFilters` in the family's `version.json`). The release-automation PRs lower `versionHeightOffset` by one (`eng/keep_family_versions.py`), so their commit keeps each family's version.
- Put a `PackageVersion` in the file for the projects that use it, so a bump gives a new version only to the families that ship the package: `src/<Family>/Packages.props` when only one family's src projects use it, `src/Packages.props` when src projects of several families use it, and `eng/Packages.props` when only tests, samples, or build tools use it. The root `Directory.Packages.props` keeps the shared version properties and imports these files. A family's `version.json` lists `:/src/Packages.props` only when its src projects use a package from that file. `eng/CheckPackageVersionFiles.targets` stops the build when a family's project uses a version from a file that the family's `pathFilters` do not cover.
- Change a family's major or minor version only through the **Manual Version Bump** workflow (`eng/bump_version.py`): minor for new backward-compatible API, major for a breaking change.
- Never create release tags by hand. The **Release** workflow tags each released family as `<family>/vX.Y.Z` (e.g. `messaging/v2.1.3`).
- Each family's package validation baseline is in `src/<Family>/Directory.Build.props`; the release automation bumps it. The automation never adds one, so a family with no stable release yet (Varig) has none until a maintainer adds it after the first stable release.
- Varig stays on a preview line while the Varig packages it references are previews: NuGet refuses a stable package with a prerelease dependency (NU5104), and `eng/bump_version.py` checks only the families of this repo. Leave Varig out of a bump of all families.

## Code
- Comments inside method bodies must explain *why*, not *what*: a why-comment states a constraint, invariant, or rationale the code cannot express on its own (e.g. concurrency/ordering requirements, the reason for a workaround, a justification for otherwise-surprising deliberate behavior). Narration/what-comments — restating what the next line does, section-header comments, play-by-play commentary — are not allowed. For complex logic, prefer extracting it into a separate method with a descriptive name over adding a comment.
- Library code under `src/` must call `ConfigureAwait(false)` on every `await` (including the implicit awaits in `await using`/`await foreach`) — `CA2007` is enforced as an error for `src/` only. Tests and samples are exempt and should not add it.

The rules for C# style, documentation and the public API, and tests are in `.claude/rules/`; each one loads when you work on files that match its `paths`.
