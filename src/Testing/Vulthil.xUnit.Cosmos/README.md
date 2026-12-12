# Vulthil.xUnit.Cosmos

[![NuGet](https://img.shields.io/nuget/v/Vulthil.xUnit.Cosmos)](https://www.nuget.org/packages/Vulthil.xUnit.Cosmos)

Azure Cosmos DB emulator fixture for `Vulthil.xUnit`: starts the Cosmos emulator as a Testcontainer, registers your `DbContext` against it, and gives every factory its own emulator database (one per test class with `IClassFixture`), so classes run in parallel without sharing data.

## Install

`dotnet add package Vulthil.xUnit.Cosmos`

## Usage

```csharp
internal sealed class CosmosTestContainer : CosmosTestContainerFixture<MyCosmosDbContext>
{
    public override string ConnectionStringKey => "cosmosdb";
}
```

## Docs

Usage patterns and articles: https://vulthil.github.io/Vulthil.SharedKernel/
