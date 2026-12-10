# Single source of truth for the test commands run by ci.yml's test jobs --
# keep this script and those jobs in sync; ci.yml invokes this script directly
# instead of duplicating the commands below.
#
# The test projects run as four dotnet test invocations at the same time, so
# the slow suites start right away instead of waiting in one shared queue
# (dotnet test runs only as many test modules at once as the machine has CPU
# threads):
#
#   - Container suites: every test project that registers a Vulthil.xUnit
#     ContainerHost subclass as an assembly fixture, the documented way to
#     share test containers. They mostly wait on Docker, so xUnit runs their
#     test classes on twice as many threads as the machine has CPU threads,
#     and dotnet test runs twice as many of their modules at once.
#   - The container suites under samples/. In one invocation with the other
#     container suites, they make the slowest CI job.
#   - The Aspire DCP-hosted suite under tests/MessagingIntegrationTests. It
#     intermittently times out starting its host in CI, so its invocation adds
#     Microsoft.Testing.Extensions.Retry's --retry-failed-tests. A
#     Microsoft.Testing.Platform module fails outright on any CLI option it
#     doesn't recognize, so a single solution-wide invocation could not pass
#     --retry-failed-tests to just one project anyway -- and referencing the
#     Retry package from every test project, just to allow that, would let it
#     silently retry (mask) real flake in the unit suites too.
#   - Every other project.
#
# -Group runs one of these invocations alone. CI runs each group in its own
# job, so the groups do not share the CPU threads of one machine.
#
# All project sets below are computed fresh from `dotnet sln list` and the
# project sources on every run -- never hardcode project names/paths here.
# Other test projects land in this solution independently of this script, and
# must fall into the right invocation automatically.

param(
    [switch]$NoBuild,
    # Runs the tests without collecting coverage and without the report.
    [switch]$NoCoverage,
    # Runs only this group of test projects, and builds only the projects of
    # that group. The group's coverage files stay in place without a report: a
    # report of one group shows the code that only the other groups test as
    # not covered. eng/coverage-report.ps1 merges the files of all groups.
    [ValidateSet('Containers', 'Samples', 'Aspire', 'Other')]
    [string]$Group
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$repoRoot = Split-Path -Parent $PSScriptRoot

# A crashed prior run can leave generated solutions behind; with two .slnx
# files at the root, the no-args `dotnet build` below refuses to pick one.
# -Force is required: on Linux, pwsh treats dot-prefixed files as hidden and
# refuses to remove them otherwise.
Remove-Item -Path (Join-Path $repoRoot '.coverage-*.generated.slnx') -Force -ErrorAction SilentlyContinue

# Coverage files are GUID-named per test module (see the dotnet test calls
# below), so reruns add files instead of overwriting them -- without this
# sweep, reportgenerator would merge stale reports from prior runs into this
# run's report. Deletes what the default -Reports glob of
# eng/coverage-report.ps1 matches.
Get-ChildItem -Path $repoRoot -Recurse -Directory -Filter 'TestResults' -ErrorAction SilentlyContinue |
    Get-ChildItem -Filter '*.cobertura.xml' -File |
    Remove-Item -Force

if (-not $NoBuild -and -not $Group) {
    dotnet build -c Release
}

function Get-FilteredSolutionProjects {
    param([string]$SolutionPath)

    dotnet sln $SolutionPath list |
        Select-Object -Skip 2 |
        ForEach-Object { $_.Trim() } |
        Where-Object { $_ }
}

function New-GeneratedSolution {
    param([string[]]$ProjectPaths, [string]$OutFile)

    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('<Solution>')
    foreach ($path in $ProjectPaths) {
        $lines.Add("  <Project Path=`"$($path.Replace('\', '/'))`" />")
    }
    $lines.Add('</Solution>')

    # Written next to the real solution rather than under the system temp
    # directory, because the project paths that `dotnet sln list` returns are
    # relative to the repository root.
    Set-Content -Path $OutFile -Value $lines -Encoding utf8
}

function Test-UsesContainerHost {
    param([string]$ProjectPath)

    $projectDirectory = Split-Path -Parent (Join-Path $repoRoot $ProjectPath)
    $sources = @(Get-ChildItem -Path $projectDirectory -Recurse -File -Filter '*.cs' |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' })

    # Both checks: Vulthil.xUnit's own tests define ContainerHost subclasses
    # without starting any container.
    $definesHost = [bool]($sources | Select-String -Pattern ':\s*ContainerHost\b' -List)
    $registersAssemblyFixture = [bool]($sources | Select-String -Pattern '\[assembly:\s*AssemblyFixture<' -List)

    return $definesHost -and $registersAssemblyFixture
}

function Start-DotnetTest {
    param([string]$Solution, [string[]]$DotnetTestArguments, [string[]]$TestArguments)

    $arguments = @('test', $Solution, '-c', 'Release', '--no-build')
    if ($DotnetTestArguments.Count -gt 0) {
        $arguments += $DotnetTestArguments
    }
    # A bare trailing `--` reaches every test module as an argument, which
    # Microsoft.Testing.Platform rejects (exit code 5).
    if ($TestArguments.Count -gt 0) {
        $arguments += @('--') + $TestArguments
    }

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new('dotnet')
    foreach ($argument in $arguments) {
        $startInfo.ArgumentList.Add($argument)
    }

    # The invocations share this console, so their progress lines interleave,
    # each naming its own test module.
    $startInfo.UseShellExecute = $false
    $startInfo.WorkingDirectory = $repoRoot

    return [System.Diagnostics.Process]::Start($startInfo)
}

function Test-RunsGroup {
    param([string]$Name)

    return (-not $Group) -or ($Group -eq $Name)
}

function Build-GroupProjects {
    param([string[]]$ProjectPaths)

    if (-not $Group -or $NoBuild) {
        return
    }

    New-GeneratedSolution -ProjectPaths $ProjectPaths -OutFile $buildSolution
    # In a solution build, MSBuild builds a referenced project that is not in
    # the solution in its default configuration, Debug, and the test projects
    # then run and cover those Debug builds. With this property, the referenced
    # projects build in Release too.
    dotnet build $buildSolution -c Release -p:ShouldUnsetParentConfigurationAndPlatform=false
}

function Start-ContainerSuites {
    param([string[]]$ProjectPaths, [string]$Solution)

    New-GeneratedSolution -ProjectPaths $ProjectPaths -OutFile $Solution
    return Start-DotnetTest -Solution $Solution `
        -DotnetTestArguments @('--max-parallel-test-modules', $containerModuleLimit) `
        -TestArguments ($coverageArguments + @('--max-threads', '2.0x'))
}

$solutionFile = Get-ChildItem -Path $repoRoot -Filter '*.slnx' -File |
    Where-Object { $_.Name -notlike '.coverage-*' } |
    Select-Object -First 1
if (-not $solutionFile) {
    throw "No .slnx solution file found at repository root ($repoRoot)."
}

$allProjects = @(Get-FilteredSolutionProjects -SolutionPath $solutionFile.FullName)

# Path-pattern exclusion, not a project-name list: matches the flaky suite's
# directory on both Windows (local) and Linux (CI) path separators.
$dcpSuitePattern = '^tests[\\/]MessagingIntegrationTests[\\/]'
$dcpProjects = @($allProjects | Where-Object { $_ -match $dcpSuitePattern })
$dcpTestProjects = @($dcpProjects | Where-Object { $_ -match '\.Tests\.csproj$' })
$remainingProjects = @($allProjects | Where-Object { $_ -notmatch $dcpSuitePattern })
$allContainerTestProjects = @($remainingProjects | Where-Object { Test-UsesContainerHost -ProjectPath $_ })
$samplesPattern = '^samples[\\/]'
$sampleContainerTestProjects = @($allContainerTestProjects | Where-Object { $_ -match $samplesPattern })
$containerTestProjects = @($allContainerTestProjects | Where-Object { $_ -notmatch $samplesPattern })
$otherProjects = @($remainingProjects | Where-Object { $_ -notin $allContainerTestProjects })

$coverageArguments = if ($NoCoverage) { @() } else { @('--coverage', '--coverage-output-format', 'cobertura') }

$otherSolution = Join-Path $repoRoot '.coverage-other.generated.slnx'
$containerSolution = Join-Path $repoRoot '.coverage-containers.generated.slnx'
$sampleContainerSolution = Join-Path $repoRoot '.coverage-samples.generated.slnx'
$dcpSolution = Join-Path $repoRoot '.coverage-integration.generated.slnx'
$buildSolution = Join-Path $repoRoot '.coverage-build.generated.slnx'

# dotnet test runs only as many test modules at once as the machine has CPU
# threads. The container suites mostly wait on Docker, so their invocations run
# twice as many.
$containerModuleLimit = [string]([Environment]::ProcessorCount * 2)

$invocations = [System.Collections.Generic.List[object]]::new()
try {
    # No --coverage-output on any invocation: dotnet test hands every test
    # module the same value, and since CodeCoverage 18.9 (Testing.Platform
    # 2.3) a relative filename resolves against the shared
    # <repo root>/TestResults instead of the module's own results directory,
    # so parallel modules race on a single file -- IOException on Windows,
    # silent last-writer-wins under-reporting on Linux. That resolution change
    # is intentional (microsoft/testfx#7265, confirmed in
    # microsoft/codecoverage#226), so don't pin the package back; the option
    # also has no per-module placeholder support. The default GUID filenames
    # are unique per module, keeping the parallel writes disjoint.
    if ((Test-RunsGroup 'Containers') -and $containerTestProjects.Count -gt 0) {
        Build-GroupProjects -ProjectPaths $containerTestProjects
        $invocations.Add([pscustomobject]@{
            Name    = 'container suites'
            Process = Start-ContainerSuites -ProjectPaths $containerTestProjects -Solution $containerSolution
        })
    }

    if ((Test-RunsGroup 'Samples') -and $sampleContainerTestProjects.Count -gt 0) {
        Build-GroupProjects -ProjectPaths $sampleContainerTestProjects
        $invocations.Add([pscustomobject]@{
            Name    = 'sample container suites'
            Process = Start-ContainerSuites -ProjectPaths $sampleContainerTestProjects -Solution $sampleContainerSolution
        })
    }

    if (Test-RunsGroup 'Aspire') {
        if ($dcpTestProjects.Count -gt 0) {
            # No project of the suite references its service projects, so a
            # build of the test project alone leaves them out.
            Build-GroupProjects -ProjectPaths $dcpProjects
            New-GeneratedSolution -ProjectPaths $dcpTestProjects -OutFile $dcpSolution
            $invocations.Add([pscustomobject]@{
                Name    = 'Aspire DCP suite'
                Process = Start-DotnetTest -Solution $dcpSolution -TestArguments ($coverageArguments + @('--retry-failed-tests', '1'))
            })
        }
        else {
            Write-Warning "No project matched tests/MessagingIntegrationTests/**/*.Tests.csproj -- skipping the isolated retried run."
        }
    }

    if (Test-RunsGroup 'Other') {
        Build-GroupProjects -ProjectPaths $otherProjects
        New-GeneratedSolution -ProjectPaths $otherProjects -OutFile $otherSolution
        $invocations.Add([pscustomobject]@{
            Name    = 'other projects'
            Process = Start-DotnetTest -Solution $otherSolution -TestArguments $coverageArguments
        })
    }

    foreach ($invocation in $invocations) {
        $invocation.Process.WaitForExit()
    }
}
finally {
    # A failure while starting the invocations must not leave a started one
    # running against the generated solutions deleted below.
    foreach ($invocation in $invocations) {
        if (-not $invocation.Process.HasExited) {
            $invocation.Process.Kill($true)
            $invocation.Process.WaitForExit()
        }
    }

    # Raw unlink instead of Remove-Item: on Linux, pwsh maps the leading dot to
    # the Hidden attribute and Remove-Item then refuses the file without -Force
    # (the swallowed refusal left the files behind and broke the no-args
    # `dotnet pack` that runs after this script in CI). File.Delete has no
    # hidden-file gate and is a documented no-op when the file is absent.
    [System.IO.File]::Delete($otherSolution)
    [System.IO.File]::Delete($containerSolution)
    [System.IO.File]::Delete($sampleContainerSolution)
    [System.IO.File]::Delete($dcpSolution)
    [System.IO.File]::Delete($buildSolution)
}

$failedInvocations = @($invocations | Where-Object { $_.Process.ExitCode -ne 0 })
foreach ($invocation in $failedInvocations) {
    Write-Host "dotnet test for the $($invocation.Name) failed with exit code $($invocation.Process.ExitCode)."
}
if ($failedInvocations.Count -gt 0) {
    exit 1
}

if ($NoCoverage -or $Group) {
    return
}

& (Join-Path $PSScriptRoot 'coverage-report.ps1')
