# Vulthil.SharedKernel.Api

[![NuGet](https://img.shields.io/nuget/v/Vulthil.SharedKernel.Api)](https://www.nuget.org/packages/Vulthil.SharedKernel.Api)

API-layer helpers for endpoints, controllers, and cross-cutting HTTP concerns. `UseProblemDetailsHandling` gives each error
a problem body, also the `401` and `403` of the authorization. `AddOpenApiServices` documents these responses and gives each
type its own schema, also when two endpoints both have a nested `Request` record. `AddSecurityScheme` shows the login of the
API in the document, and which operations need it. With
`<OpenApiGenerateDocuments>true</OpenApiGenerateDocuments>` in the project file, each build writes the document to a file,
without a message broker or a database.
`AddGracefulShutdown` keeps a stopping instance serving for a moment after it reports not ready, so a rolling deploy fails
no requests.

## Install

`dotnet add package Vulthil.SharedKernel.Api`

## Docs

Usage patterns and articles: https://vulthil.github.io/Vulthil.SharedKernel/
