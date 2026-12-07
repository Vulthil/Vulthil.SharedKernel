# Vulthil.SharedKernel.Api

[![NuGet](https://img.shields.io/nuget/v/Vulthil.SharedKernel.Api)](https://www.nuget.org/packages/Vulthil.SharedKernel.Api)

API-layer helpers for endpoints, controllers, and cross-cutting HTTP concerns. `AddGracefulShutdown` keeps a stopping
instance serving for a moment after it reports not ready, so a rolling deploy fails no requests.

## Install

`dotnet add package Vulthil.SharedKernel.Api`

## Docs

Usage patterns and articles: https://vulthil.github.io/Vulthil.SharedKernel/
