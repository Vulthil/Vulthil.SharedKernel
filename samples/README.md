# Samples

A small shop built on the Vulthil packages: three services and a front end. One Aspire AppHost runs them with their
databases and one RabbitMQ broker. The samples run on .NET 11, because `Outcome` is a C# union only there.

| Sample | Storage | What it shows |
|---|---|---|
| [Orders](Orders) | PostgreSQL | Layered service: endpoints and a controller, the CQRS pipeline, transactional outbox and relational inbox, consume and publish filters, HTTP clients for external services, a send to Shipments, a saga on Varig |
| [Shipments](Shipments) | MySQL | Ordered (partitioned) processing, polymorphic consumers, request/reply, faults, configuration-driven topology, a restartable background service, a custom retention sweep |
| [Catalog](Catalog) | Cosmos DB | Cosmos outbox and inbox, and a module assembly ([Catalog.Search](Catalog/Catalog.Search)) registered with the per-assembly entry points |
| [Storefront](Storefront) | none | Blazor front end that calls the three services, two of them with a client project of the service, and reads every answer into a `Result` |

## Run

Docker must run. Start the AppHost:

```shell
dotnet run --project samples/AppHost/AppHost --launch-profile https
```

The dashboard link is in the output. Open the Storefront from the dashboard, or use Scalar for the API of each
service.

The services talk to each other:

1. Place an order, then ship it: `POST /api/orders/{id}/shipments` on Orders sends `CreateShipment` to the
   `shipment-commands` queue of Shipments.
2. Shipments asks the carrier for a delivery estimate (request/reply) and creates the shipment.
3. The carrier simulator in Shipments publishes a scan every 5 seconds until the shipment is delivered.
4. Shipments publishes `ShipmentDelivered`. Orders completes the order's fulfillment.

The services share no assembly. Each declares its own message records, and the message URN (and, for a published
event, the exchange) is the contract.

The shipping-rates and inventory services that Orders calls over HTTP do not exist in the sample; the tests replace
them with HTTP mocks.

The Storefront gets Bootstrap through LibMan: `libman.json` pins the version, and the build downloads the files into
`wwwroot/lib`, which git ignores. The first build therefore needs internet access.

## Clients with types from the OpenAPI documents

[Orders.Client](Orders/Orders.Client) and [Shipments.Client](Shipments/Shipments.Client) are the clients of two services.
The build makes their types, and the methods are written by hand:

1. The build of the service writes its OpenAPI document (`OpenApiGenerateDocuments` in the project file).
2. The build of the client project gives the document to NSwag
   ([OpenApiTypes.targets](ClientGeneration/OpenApiTypes.targets), [nswag.json](ClientGeneration/nswag.json)). NSwag makes
   the types of the requests and answers.
3. Each method in [OrdersClient.cs](Orders/Orders.Client/OrdersClient.cs) sends one request and reads the answer with
   `ToResultAsync`, so it returns a `Result`. The methods that NSwag makes throw an exception for an answer that failed.
4. The Storefront calls `AddOrdersClients` and `AddShipmentsClient`, and injects the clients in its pages.

A changed type changes the client in the same build, so a page that uses it wrong does not compile. A changed path does not,
so the tests call each method of the clients against the real service.

For a client in NuGet, set `IsPackable` to `true` in the client project. A consumer in another repository then needs only
that package. The [Catalog client](Storefront/Storefront/Api/CatalogApi.cs) shows the way without a document: the Storefront
has its own types, and reads a `[PublicError]` back into its own record.

## Orders: the checkout saga

An order can also ship through a checkout. The [checkout saga](Orders/Orders.Application/Checkout/CheckoutSaga.cs) is a
[Varig](https://github.com/Vulthil/Varig) workflow:

1. `POST /api/orders/{id}/checkout` opens the checkout, and `POST /api/payments` reports a payment. Send them in any
   order: the first one starts the saga.
2. When both came, the saga marks the order as shipped and sends `CreateShipment` to Shipments.
3. `DELETE /api/orders/{id}/checkout` asks the saga to stop. The saga cancels the checkout and gives the money back. It
   does the same when the payment does not come within 3 days.

The payment provider does not exist in the sample, so call its webhook `POST /api/payments` yourself. The requests are in
[Orders.http](Orders/Orders/Orders.http). The Storefront ships an order without a checkout.

Orders uses EF Core 11, because Varig's PostgreSQL store needs it on .NET 11. The other services use EF Core 10.

## Tests

Each service has a test project. Run one like any other test project, for example:

```shell
dotnet test --project samples/Shipments/Shipments.Tests
```

## Feature map

### Domain and results

| Feature | Where |
|---|---|
| `AggregateRoot<TId>`, domain events | [Order.cs](Orders/Orders.Domain/Orders/Order.cs), [Shipment.cs](Shipments/Shipments/Domain/Shipment.cs) |
| `Entity<TId>` child entity | [TrackingEvent.cs](Shipments/Shipments/Domain/TrackingEvent.cs) |
| `DomainException` mapped to a problem response | [OrderAlreadyShippedException.cs](Orders/Orders.Domain/Orders/OrderAlreadyShippedException.cs), [ShipmentNotFoundException.cs](Shipments/Shipments/Domain/ShipmentNotFoundException.cs) |
| `Error` factories (`Validation`, `Conflict`, `NotFound`, `Failure`) | [OrderErrors.cs](Orders/Orders.Domain/Orders/OrderErrors.cs), [ShipmentErrors.cs](Shipments/Shipments/Domain/ShipmentErrors.cs) |
| `Outcome` with a `closed` error record and `[ErrorType]` | [RescheduleDeliveryError.cs](Shipments/Shipments/Domain/RescheduleDeliveryError.cs), [AddProductError.cs](Catalog/Catalog/Domain/AddProductError.cs) |
| `Outcome` with a `union` of error records that operations share | [ChangeDescriptionError.cs](Orders/Orders.Domain/Orders/ChangeDescriptionError.cs), [GetStock.cs](Orders/Orders/Endpoints/GetStock.cs) |
| `Outcome` with one error record | [GetProductQuery.cs](Catalog/Catalog/Application/GetProductQuery.cs), [GetShipmentQuery.cs](Shipments/Shipments/Application/Shipments/GetShipmentQuery.cs) |
| `Success` for an outcome without a value | [RescheduleDeliveryCommand.cs](Shipments/Shipments/Application/Shipments/RescheduleDeliveryCommand.cs) |
| A `switch` on an outcome that the compiler checks | [ShipOrder.cs](Orders/Orders/Endpoints/ShipOrder.cs) |
| A `Result` turned into an `Outcome` | [Order.cs](Orders/Orders.Domain/Orders/Order.cs) |
| `MapAsync` on an outcome | [AddProductCommandHandler.cs](Catalog/Catalog/Application/AddProductCommandHandler.cs) |
| `Ensure`, `Map`, `Tap`, `BindAsync` | [Order.cs](Orders/Orders.Domain/Orders/Order.cs), [Shipment.cs](Shipments/Shipments/Domain/Shipment.cs), [SearchProductsQueryHandler.cs](Catalog/Catalog.Search/Searching/SearchProductsQueryHandler.cs) |
| `Combine` | [PlaceOrdersCommand.cs](Orders/Orders.Application/Orders/PlaceMany/PlaceOrdersCommand.cs), [GetOrdersQuery.cs](Orders/Orders.Application/Orders/GetAll/GetOrdersQuery.cs) |
| `Zip`, `OrElse`, `TapError` | [GetOrderQuery.cs](Orders/Orders.Application/Orders/GetById/GetOrderQuery.cs) |
| `Recover` | [GetOrdersQuery.cs](Orders/Orders.Application/Orders/GetAll/GetOrdersQuery.cs) |
| `Match` | [Order.cs](Orders/Orders.Domain/Orders/Order.cs), [CreateShipmentConsumer.cs](Shipments/Shipments/Application/Shipments/CreateShipmentConsumer.cs) |
| `Zip`, `Match`, `TapError` on the results of HTTP calls | [OrderDetails.razor](Storefront/Storefront/Components/Pages/OrderDetails.razor), [Orders.razor](Storefront/Storefront/Components/Pages/Orders.razor) |
| `ToResult`, `ToResultAsync` | [GetInProgressFulfillmentsQuery.cs](Orders/Orders.Application/Fulfillments/GetInProgress/GetInProgressFulfillmentsQuery.cs), [GetOrderQuery.cs](Orders/Orders.Application/Orders/GetById/GetOrderQuery.cs) |

### Application

| Feature | Where |
|---|---|
| `AddApplication` with the logging, domain-event logging, validation and transactional behaviors | [Orders.Application/DependencyInjection.cs](Orders/Orders.Application/DependencyInjection.cs) |
| Per-assembly entry points `AddHandlers` and `AddFluentValidation` | [SearchModule.cs](Catalog/Catalog.Search/SearchModule.cs) |
| Custom domain-event pipeline handler | [DomainEventTimingHandler.cs](Shipments/Shipments/Application/Pipeline/DomainEventTimingHandler.cs), registered in [Program.cs](Shipments/Shipments/Program.cs) |
| `ICommand` (no value), `ICommand<T>`, `IQuery<T>`, `ITransactionalCommand<T>` | [IndexProductCommand.cs](Catalog/Catalog.Search/Indexing/IndexProductCommand.cs), [AddProductCommand.cs](Catalog/Catalog/Application/AddProductCommand.cs), [GetProductQuery.cs](Catalog/Catalog/Application/GetProductQuery.cs), [ShipOrderCommand.cs](Orders/Orders.Application/Orders/Ship/ShipOrderCommand.cs) |
| FluentValidation with `WithError` | [ChangeOrderDescriptionCommandValidator.cs](Orders/Orders.Application/Orders/ChangeDescription/ChangeOrderDescriptionCommandValidator.cs), [RescheduleDeliveryCommandValidator.cs](Shipments/Shipments/Application/Shipments/RescheduleDeliveryCommandValidator.cs) |
| `ISender`, and handlers injected directly | [GetOrders.cs](Orders/Orders/Endpoints/GetOrders.cs), [RescheduleDelivery.cs](Shipments/Shipments/Endpoints/RescheduleDelivery.cs), [GetProduct.cs](Catalog/Catalog/Endpoints/GetProduct.cs) |
| A consumer that sends a command through the pipeline | [ProductPublishedConsumer.cs](Catalog/Catalog.Search/Indexing/ProductPublishedConsumer.cs) |

### API

| Feature | Where |
|---|---|
| `IEndpoint`, `AddEndpoints`, `MapEndpoints` (also with a route group) | [Orders/Program.cs](Orders/Orders/Program.cs), [SearchModule.cs](Catalog/Catalog.Search/SearchModule.cs) |
| Failures of external HTTP services turned into outcomes | [GetShippingQuote.cs](Orders/Orders/Endpoints/GetShippingQuote.cs), [GetStock.cs](Orders/Orders/Endpoints/GetStock.cs) |
| `ToIResult`, `ToCreatedAtRouteHttpResult`, `ProducesErrors` for a result | [GetOrder.cs](Orders/Orders/Endpoints/GetOrder.cs), [PlaceOrder.cs](Orders/Orders/Endpoints/PlaceOrder.cs) |
| `ToIResult`, `ToCreatedAtRouteHttpResult` for an outcome, which document its errors for OpenAPI | [ChangeOrderDescription.cs](Orders/Orders/Endpoints/ChangeOrderDescription.cs), [AddProduct.cs](Catalog/Catalog/Endpoints/AddProduct.cs) |
| `CustomResults.Problem` | [ShipOrder.cs](Orders/Orders/Endpoints/ShipOrder.cs) |
| `[PublicError]`, which sends the properties of an error record to the client | [AddProductError.cs](Catalog/Catalog/Domain/AddProductError.cs) |
| `ToResultAsync`: the answer of a service read back into a `Result` | [OrdersClient.cs](Orders/Orders.Client/OrdersClient.cs), [ShipmentsClient.cs](Shipments/Shipments.Client/ShipmentsClient.cs), [CatalogApi.cs](Storefront/Storefront/Api/CatalogApi.cs) |
| `ToOutcomeAsync`: a public error read back into its own record | [CatalogApi.cs](Storefront/Storefront/Api/CatalogApi.cs), [AddProductError.cs](Storefront/Storefront/Api/AddProductError.cs), [Products.razor](Storefront/Storefront/Components/Pages/Products.razor) |
| `BaseController`, `ToActionResult` with `[ProducesError]`, typed results that document their errors | [FulfillmentsController.cs](Orders/Orders/Fulfillments/FulfillmentsController.cs) |
| `AddProblemDetailsHandling`, `AddOpenApiServices` | any `Program.cs` |
| The OpenAPI document written in the build, without a broker or a database | [Orders.csproj](Orders/Orders/Orders.csproj), [Shipments.csproj](Shipments/Shipments/Shipments.csproj), [Catalog.csproj](Catalog/Catalog/Catalog.csproj) |
| A client with types from that document, and its registration | [Orders.Client](Orders/Orders.Client), [Shipments.Client](Shipments/Shipments.Client), [Storefront/Program.cs](Storefront/Storefront/Program.cs) |
| `AddGracefulShutdown`, its readiness check on the `/health` endpoint of [ServiceDefaults](AppHost/ServiceDefaults/Extensions.cs) | [Orders/Program.cs](Orders/Orders/Program.cs), [Shipments/Program.cs](Shipments/Shipments/Program.cs), [Catalog/Program.cs](Catalog/Catalog/Program.cs) |

### Persistence and outbox

| Feature | Where |
|---|---|
| A union type stored in one column and filtered in SQL | [FulfillmentConfiguration.cs](Orders/Orders.Infrastructure/Data/EntityConfigurations/FulfillmentConfiguration.cs), [GetInProgressFulfillmentsQuery.cs](Orders/Orders.Application/Fulfillments/GetInProgress/GetInProgressFulfillmentsQuery.cs) |
| A plain `DbContext` with `ISaveOutboxMessages` and the unit of work from `AddDbContext` | [OrdersDbContext.cs](Orders/Orders.Infrastructure/Data/OrdersDbContext.cs), [ShipmentsDbContext.cs](Shipments/Shipments/Infrastructure/ShipmentsDbContext.cs), [CatalogDbContext.cs](Catalog/Catalog/Infrastructure/CatalogDbContext.cs) |
| `UseNpgsql` with settings, `ApplyNpgsqlOutbox` | [Orders.Infrastructure/DependencyInjection.cs](Orders/Orders.Infrastructure/DependencyInjection.cs) |
| `UseMySql` with settings, `ApplyMySqlOutbox`, EF migrations for MySQL | [Shipments/Infrastructure](Shipments/Shipments/Infrastructure) |
| `UseCosmos` with settings, `ApplyCosmosOutbox`, `EnsureCreatedAsync` | [Catalog/Infrastructure](Catalog/Catalog/Infrastructure), [Catalog/Program.cs](Catalog/Catalog/Program.cs) |
| `MigrateAsync` | [Orders/Program.cs](Orders/Orders/Program.cs), [Shipments/Program.cs](Shipments/Shipments/Program.cs) |
| Outbox options: batch size, retries, back-off, parallel dispatch, retention with a dead-letter period | [Shipments DI](Shipments/Shipments/Infrastructure/DependencyInjection.cs), [Catalog DI](Catalog/Catalog/Infrastructure/DependencyInjection.cs) |

### Messaging

| Feature | Where |
|---|---|
| `IConsumer`, `IRequestConsumer`, `IRequester` with `SetTimeout` and `RequestErrorCodes` | [CreateShipmentConsumer.cs](Shipments/Shipments/Application/Shipments/CreateShipmentConsumer.cs), [DeliveryEstimateRequestConsumer.cs](Shipments/Shipments/Application/Carrier/DeliveryEstimateRequestConsumer.cs) |
| `IPublisher` with a context (`SetMessageId`, `SetCorrelationId`) | [ProductAddedDomainEventHandler.cs](Catalog/Catalog/Application/ProductAddedDomainEventHandler.cs) |
| Point-to-point send with `ISendEndpointProvider` | [ShipOrderCommand.cs](Orders/Orders.Application/Orders/Ship/ShipOrderCommand.cs) |
| Message URN, exchange, topic exchange, routing keys, correlation ids | [Orders DI](Orders/Orders.Infrastructure/DependencyInjection.cs), [Shipments DI](Shipments/Shipments/Infrastructure/DependencyInjection.cs) |
| Base-type message configuration, polymorphic consumer, `SubscribeAll` | [TrackingUpdate.cs](Shipments/Shipments/Messages/TrackingUpdate.cs), [TrackingUpdateConsumer.cs](Shipments/Shipments/Application/Tracking/TrackingUpdateConsumer.cs) |
| `UsePartitioner` with a shared `Partitioner`, `UseSingleActiveConsumer` | [Shipments DI](Shipments/Shipments/Infrastructure/DependencyInjection.cs) |
| Retry: intervals, immediate, exponential, jitter, in-memory, ignored exceptions; dead-letter queues | [Orders DI](Orders/Orders.Infrastructure/DependencyInjection.cs), [Shipments DI](Shipments/Shipments/Infrastructure/DependencyInjection.cs) |
| Faults (`Fault<T>`) | [TrackingTests.cs](Shipments/Shipments.Tests/TrackingTests.cs) |
| Open and closed consume filters, short-circuiting | [LoggingScopeConsumeFilter.cs](Orders/Orders.Infrastructure/Messaging/LoggingScopeConsumeFilter.cs), [ShipmentDeliveredValidationFilter.cs](Orders/Orders.Application/Shipping/ShipmentDeliveredValidationFilter.cs) |
| Publish filter | [SourceServiceHeaderPublishFilter.cs](Orders/Orders.Infrastructure/Messaging/SourceServiceHeaderPublishFilter.cs) |
| Queues, messages and transport options from configuration | [Shipments appsettings.json](Shipments/Shipments/appsettings.json) |
| `UseRabbitMq` | every DI setup |
| `AddTransactionalOutbox` | [Orders DI](Orders/Orders.Infrastructure/DependencyInjection.cs), [Shipments DI](Shipments/Shipments/Infrastructure/DependencyInjection.cs) |
| `AddTransactionalConsumer` | [Orders DI](Orders/Orders.Infrastructure/DependencyInjection.cs) |
| `AddIdempotentInbox` on the message id, on a key selector, and on an `IInboxKeySelector<T>` | [Shipments DI](Shipments/Shipments/Infrastructure/DependencyInjection.cs), [TrackingUpdateKeySelector.cs](Shipments/Shipments/Application/Tracking/TrackingUpdateKeySelector.cs), [Orders DI](Orders/Orders.Infrastructure/DependencyInjection.cs) |
| Relational inbox on PostgreSQL and MySQL | [OrdersDbContext.cs](Orders/Orders.Infrastructure/Data/OrdersDbContext.cs), [ShipmentsDbContext.cs](Shipments/Shipments/Infrastructure/ShipmentsDbContext.cs) |
| Cosmos inbox | [CatalogDbContext.cs](Catalog/Catalog/Infrastructure/CatalogDbContext.cs) |

### Workflows

| Feature | Where |
|---|---|
| A saga: events in any order, a time limit, undo actions, a send to another service | [CheckoutSaga.cs](Orders/Orders.Application/Checkout/CheckoutSaga.cs) |
| `StartOnEvent`, `AddEvent` and `AddMessage`, in one method that the service and the tests share | [CheckoutVarigBuilderExtensions.cs](Orders/Orders.Application/Checkout/CheckoutVarigBuilderExtensions.cs) |
| `UseSharedKernel` with `WakeOn`, `UseVulthilMessaging` with `SendTo`, `AddWorkflowEvent` | [Orders DI](Orders/Orders.Infrastructure/DependencyInjection.cs) |
| Workflow runs in the service's own database | [OrdersDbContext.cs](Orders/Orders.Infrastructure/Data/OrdersDbContext.cs) |
| Commands as workflow steps that can run again | [CompleteCheckoutCommand.cs](Orders/Orders.Application/Checkout/CompleteCheckoutCommand.cs), [CancelCheckoutCommand.cs](Orders/Orders.Application/Checkout/CancelCheckoutCommand.cs) |
| Workflow traces and metrics | [Orders/Program.cs](Orders/Orders/Program.cs) |

### Hosting

| Feature | Where |
|---|---|
| `RestartableBackgroundService` | [CarrierSimulator.cs](Shipments/Shipments/Application/Carrier/CarrierSimulator.cs) |
| `AddRetentionSweep` for a store of your own | [ShipmentsModule.cs](Shipments/Shipments/Application/ShipmentsModule.cs), [DeliveredShipmentArchive.cs](Shipments/Shipments/Application/Retention/DeliveredShipmentArchive.cs) |

### Testing

| Feature | Where |
|---|---|
| `BaseUnitTestCase`, `CreateInstance`, `GetMock` | [SourceServiceHeaderPublishFilterTests.cs](Orders/Orders.Tests/Unit/SourceServiceHeaderPublishFilterTests.cs) |
| `BaseUnitTestCase<TTarget>`, `Use` | [OrderPlacedDomainEventHandlerTests.cs](Orders/Orders.Tests/Unit/OrderPlacedDomainEventHandlerTests.cs), [DeliveryEstimateRequestConsumerTests.cs](Shipments/Shipments.Tests/DeliveryEstimateRequestConsumerTests.cs) |
| `ContainerHost`, PostgreSQL, MySQL and RabbitMQ containers | [Orders.Tests/Fixtures](Orders/Orders.Tests/Fixtures), [Shipments.Tests/Fixtures](Shipments/Shipments.Tests/Fixtures) |
| `CosmosTestContainerFixture` | [CatalogCosmosContainer.cs](Catalog/Catalog.Tests/Fixtures/CatalogCosmosContainer.cs) |
| `BaseWebApplicationFactory`, `ShouldUseContainer`, `ConfigureCustomWebHost` | [HarnessWebApplicationFactory.cs](Shipments/Shipments.Tests/Fixtures/HarnessWebApplicationFactory.cs) |
| A typed client that calls the real service | [OrdersClientsTests.cs](Orders/Orders.Tests/OrdersClientsTests.cs), [ShipmentsClientTests.cs](Shipments/Shipments.Tests/ShipmentsClientTests.cs) |
| HTTP mocks for typed and named clients, called through real endpoints | [ExternalServicesTests.cs](Orders/Orders.Tests/ExternalServicesTests.cs) |
| A service replaced for one test (`Use<TimeProvider>`) | [FulfillmentIntegrationTests.cs](Orders/Orders.Tests/FulfillmentIntegrationTests.cs) |
| `IResettableTestState` | [InMemoryCustomerNotifier.cs](Shipments/Shipments.Tests/Fixtures/InMemoryCustomerNotifier.cs) |
| Messaging test harness: `ReplaceTransportWithTestHarness`, `Published`, `Sent`, `Requested`, `Respond`, `Handle` | [HarnessWebApplicationFactory.cs](Shipments/Shipments.Tests/Fixtures/HarnessWebApplicationFactory.cs), [ShippingTests.cs](Orders/Orders.Tests/ShippingTests.cs), [CreateShipmentTests.cs](Shipments/Shipments.Tests/CreateShipmentTests.cs), [TrackingTests.cs](Shipments/Shipments.Tests/TrackingTests.cs) |
| `Polling.WaitAsync` with `Result`, `bool` and `PollingOptions`; `GetResponseAsync` | [TrackingTests.cs](Shipments/Shipments.Tests/TrackingTests.cs), [CatalogTests.cs](Catalog/Catalog.Tests/CatalogTests.cs) |
| `WorkflowTestHost`: a saga with a test clock and simulated crashes | [CheckoutSagaTests.cs](Orders/Orders.Tests/Unit/CheckoutSagaTests.cs) |

## Not in the samples

These are extension points for library and transport authors, not for an application:

- A custom transport on the `Vulthil.Messaging.Transport` SDK. The in-memory test harness
  (`src/Messaging/Vulthil.Messaging.TestHarness`) is a complete transport built on it.
- A custom `IOutboxStore`, `IOutboxDispatcher` or `IIdempotencyStore`, and a store for another relational provider.
  The provider packages in `src` are the reference implementations.
