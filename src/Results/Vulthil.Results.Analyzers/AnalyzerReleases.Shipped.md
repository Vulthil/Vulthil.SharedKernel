; Shipped analyzer releases
; https://github.com/dotnet/roslyn/blob/main/src/RoslynAnalyzers/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

## Release 2.3.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
VRES001 | Usage | Warning | A result is ignored
VRES002 | Usage | Warning | A variable with a result is never read
VRES003 | Usage | Warning | The value of a result is read without a check
