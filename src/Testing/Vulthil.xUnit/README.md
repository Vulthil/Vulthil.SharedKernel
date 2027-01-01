# Vulthil.xUnit

[![NuGet](https://img.shields.io/nuget/v/Vulthil.xUnit)](https://www.nuget.org/packages/Vulthil.xUnit)

Reusable xUnit base infrastructure for integration and unit test composition: auto-mocked unit test base classes, a `WebApplicationFactory` with Testcontainers, shared mocks and HTTP mocks, and an assembly-wide `ContainerHost` that shares containers across parallel test classes through isolated per-class scopes built into the fixture base classes (a database per class for database containers, a virtual host per class for RabbitMQ; Cosmos lives in `Vulthil.xUnit.Cosmos`). Integration test cases build on the unit test base, so a mock registered on the test case replaces the matching service in that test's host.

This package is xUnit-coupled by design; the framework-agnostic helpers (`Result`-based polling, HTTP response
deserialization) live in `Vulthil.Extensions.Testing`.

## Install

`dotnet add package Vulthil.xUnit`

## Docs

Usage patterns and articles: https://vulthil.github.io/Vulthil.SharedKernel/
