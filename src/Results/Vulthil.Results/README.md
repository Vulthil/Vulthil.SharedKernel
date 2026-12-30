# Vulthil.Results

[![NuGet](https://img.shields.io/nuget/v/Vulthil.Results)](https://www.nuget.org/packages/Vulthil.Results)

Small result primitives for explicit success/failure flows without exceptions.

- `Result` and `Result<T>` hold a success or an `Error`.
- `Outcome<TValue, TError>` also lists the errors of an operation in its type. On .NET 11 it is a C# union, so the
  compiler warns when a `switch` misses an error. On .NET 10 it is a struct with the same members.
- An analyzer warns when code ignores a result, because then a failure is lost (`VRES001`).

## Install

`dotnet add package Vulthil.Results`

## Docs

Usage patterns and articles: https://vulthil.github.io/Vulthil.SharedKernel/
