# Vulthil.Messaging.RabbitMq

[![NuGet](https://img.shields.io/nuget/v/Vulthil.Messaging.RabbitMq)](https://www.nuget.org/packages/Vulthil.Messaging.RabbitMq)

RabbitMQ implementation for the Vulthil messaging abstractions.

## Install

`dotnet add package Vulthil.Messaging.RabbitMq`

## Broker version

A message with a delivery time (`context.SetDeliveryTime(...)`) needs RabbitMQ 4.4 or later and a quorum queue. The
publish throws on an older broker.

## Docs

Usage patterns and articles: https://vulthil.github.io/Vulthil.SharedKernel/
