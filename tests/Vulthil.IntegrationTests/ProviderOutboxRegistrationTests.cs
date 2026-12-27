using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.SharedKernel.Application.Data;
using Vulthil.SharedKernel.Infrastructure;
using Vulthil.SharedKernel.Infrastructure.Cosmos;
using Vulthil.SharedKernel.Infrastructure.Cosmos.OutboxProcessing;
using Vulthil.SharedKernel.Infrastructure.MySql;
using Vulthil.SharedKernel.Infrastructure.MySql.OutboxProcessing;
using Vulthil.SharedKernel.Infrastructure.Npgsql;
using Vulthil.SharedKernel.Infrastructure.Npgsql.OutboxProcessing;
using Vulthil.SharedKernel.Infrastructure.SqlServer;
using Vulthil.SharedKernel.Infrastructure.SqlServer.OutboxProcessing;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;
using Vulthil.SharedKernel.Outbox.Testing;
using Vulthil.xUnit;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Pins the outbox-store selection contract: a provider <c>Use*</c> extension proposes its store through
/// <c>UseDefaultOutboxStore</c>, a store the user chose via <c>UseOutboxStore</c> wins no matter where in the chain
/// either call sits, and with neither the open Entity Framework store is closed over the context. A provider also
/// accepts a context without a base class or the outbox interface when outbox processing is off. These are
/// registration-shape tests — no database is contacted.
/// </summary>
public sealed class ProviderOutboxRegistrationTests : BaseUnitTestCase
{
    private const string ConnectionStringKey = "outbox-registration";
    private const string NpgsqlConnectionString = "Host=localhost;Database=registration;Username=registration";
    private const string MySqlConnectionString = "Server=localhost;Database=registration;User ID=registration";
    private const string SqlServerConnectionString = "Server=localhost;Database=registration;User ID=registration";
    private const string CosmosConnectionString = "AccountEndpoint=https://localhost:8081/;AccountKey=dGVzdA==;Database=registration";

    [Theory]
    [InlineData("Npgsql")]
    [InlineData("MySql")]
    [InlineData("SqlServer")]
    [InlineData("Cosmos")]
    public void AProviderRegistersAContextWithoutABaseClassOrTheOutboxInterface(string provider)
    {
        // Arrange
        var builder = NewBuilder(provider switch
        {
            "Npgsql" => NpgsqlConnectionString,
            "MySql" => MySqlConnectionString,
            "SqlServer" => SqlServerConnectionString,
            _ => CosmosConnectionString,
        });

        // Act
        builder.AddDbContext<PlainProbeDbContext>(database => _ = provider switch
        {
            "Npgsql" => database.UseNpgsql(ConnectionStringKey),
            "MySql" => database.UseMySql(ConnectionStringKey),
            "SqlServer" => database.UseSqlServer(ConnectionStringKey),
            _ => database.UseCosmos(ConnectionStringKey),
        });

        // Assert
        builder.Services.ShouldContain(descriptor => descriptor.ServiceType == typeof(PlainProbeDbContext));
        builder.Services.ShouldContain(descriptor => descriptor.ServiceType == typeof(IUnitOfWork));
        builder.Services.ShouldNotContain(descriptor => descriptor.ServiceType == typeof(IOutboxStore));
    }

    [Fact]
    public void UseNpgsqlSelectsTheNpgsqlStoreByDefault()
    {
        // Arrange
        var builder = NewBuilder(NpgsqlConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .UseNpgsql(ConnectionStringKey)
            .EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(NpgsqlOutboxStore<RegistrationProbeDbContext>));
    }

    [Fact]
    public void UseNpgsqlPreservesAUserStoreSelectedBeforeIt()
    {
        // Arrange
        var builder = NewBuilder(NpgsqlConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .UseOutboxStore<CustomOutboxStore>()
            .UseNpgsql(ConnectionStringKey)
            .EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void UseNpgsqlPreservesAUserStoreSelectedAfterIt()
    {
        // Arrange
        var builder = NewBuilder(NpgsqlConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .EnableOutboxProcessing()
            .UseNpgsql(ConnectionStringKey)
            .UseOutboxStore<CustomOutboxStore>());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void UseMySqlSelectsTheMySqlStoreByDefault()
    {
        // Arrange
        var builder = NewBuilder(MySqlConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .UseMySql(ConnectionStringKey)
            .EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(MySqlOutboxStore<RegistrationProbeDbContext>));
    }

    [Fact]
    public void UseMySqlPreservesAUserStoreSelectedBeforeIt()
    {
        // Arrange
        var builder = NewBuilder(MySqlConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .UseOutboxStore<CustomOutboxStore>()
            .UseMySql(ConnectionStringKey)
            .EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void UseMySqlPreservesAUserStoreSelectedAfterIt()
    {
        // Arrange
        var builder = NewBuilder(MySqlConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .EnableOutboxProcessing()
            .UseMySql(ConnectionStringKey)
            .UseOutboxStore<CustomOutboxStore>());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void UseSqlServerSelectsTheSqlServerStoreByDefault()
    {
        // Arrange
        var builder = NewBuilder(SqlServerConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .UseSqlServer(ConnectionStringKey)
            .EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(SqlServerOutboxStore<RegistrationProbeDbContext>));
    }

    [Fact]
    public void UseSqlServerPreservesAUserStoreSelectedBeforeIt()
    {
        // Arrange
        var builder = NewBuilder(SqlServerConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .UseOutboxStore<CustomOutboxStore>()
            .UseSqlServer(ConnectionStringKey)
            .EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void UseSqlServerPreservesAUserStoreSelectedAfterIt()
    {
        // Arrange
        var builder = NewBuilder(SqlServerConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .EnableOutboxProcessing()
            .UseSqlServer(ConnectionStringKey)
            .UseOutboxStore<CustomOutboxStore>());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void UseSqlServerThrowsWhenConfiguratorIsNull()
    {
        // Arrange
        IDatabaseInfrastructureConfigurator<RegistrationProbeDbContext> configurator = null!;

        // Act
        var act = () => configurator.UseSqlServer(ConnectionStringKey);

        // Assert
        Should.Throw<ArgumentNullException>(act);
    }

    [Fact]
    public void UseCosmosSelectsTheCosmosStoreByDefault()
    {
        // Arrange
        var builder = NewBuilder(CosmosConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .UseCosmos(ConnectionStringKey)
            .EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CosmosOutboxStore<RegistrationProbeDbContext>));
    }

    [Fact]
    public void UseCosmosPreservesAUserStoreSelectedBeforeIt()
    {
        // Arrange
        var builder = NewBuilder(CosmosConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .UseOutboxStore<CustomOutboxStore>()
            .UseCosmos(ConnectionStringKey)
            .EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void UseCosmosPreservesAUserStoreSelectedAfterIt()
    {
        // Arrange
        var builder = NewBuilder(CosmosConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .EnableOutboxProcessing()
            .UseCosmos(ConnectionStringKey)
            .UseOutboxStore<CustomOutboxStore>());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void UseDefaultOutboxStoreAppliesWhenNoStoreWasSelected()
    {
        // Arrange
        var builder = NewBuilder();

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .UseDefaultOutboxStore<CustomOutboxStore>()
            .EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void UseDefaultOutboxStoreYieldsToAStoreSelectedBeforeIt()
    {
        // Arrange
        var builder = NewBuilder();

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .UseOutboxStore<CustomOutboxStore>()
            .UseDefaultOutboxStore<OtherOutboxStore>()
            .EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void UseDefaultOutboxStoreYieldsToAStoreSelectedAfterIt()
    {
        // Arrange
        var builder = NewBuilder();

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database
            .UseDefaultOutboxStore<OtherOutboxStore>()
            .UseOutboxStore<CustomOutboxStore>()
            .EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void WithoutAProviderOrASelectionTheEntityFrameworkStoreIsClosedOverTheContext()
    {
        // Arrange
        var builder = NewBuilder();

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => database.EnableOutboxProcessing());

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(EntityFrameworkOutboxStore<RegistrationProbeDbContext>));
    }

    [Theory]
    [InlineData("Select,Provider,Enable")]
    [InlineData("Select,Enable,Provider")]
    [InlineData("Provider,Select,Enable")]
    [InlineData("Provider,Enable,Select")]
    [InlineData("Enable,Select,Provider")]
    [InlineData("Enable,Provider,Select")]
    public void AUserStoreWinsInEveryChainOrder(string chain)
    {
        // Arrange
        var builder = NewBuilder(NpgsqlConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => ApplyChain(database, chain));

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Theory]
    [InlineData("Provider,Enable")]
    [InlineData("Enable,Provider")]
    public void TheProviderStoreIsTheDefaultInEveryChainOrder(string chain)
    {
        // Arrange
        var builder = NewBuilder(NpgsqlConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database => ApplyChain(database, chain));

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(NpgsqlOutboxStore<RegistrationProbeDbContext>));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AUserStoreSelectedInsideAnOnConfiguredCallbackWinsWhereverTheCallbackIsRegistered(bool callbackBeforeProvider)
    {
        // Arrange
        var builder = NewBuilder(NpgsqlConnectionString);

        // Act
        builder.AddDbContext<RegistrationProbeDbContext>(database =>
        {
            if (callbackBeforeProvider)
            {
                database.OnConfigured(c => c.UseOutboxStore<CustomOutboxStore>());
            }

            database.UseNpgsql(ConnectionStringKey).EnableOutboxProcessing();

            if (!callbackBeforeProvider)
            {
                database.OnConfigured(c => c.UseOutboxStore<CustomOutboxStore>());
            }
        });

        // Assert
        OutboxStoreDescriptor(builder).ImplementationType.ShouldBe(typeof(CustomOutboxStore));
    }

    [Fact]
    public void UseCosmosThrowsWhenConfiguratorIsNull()
    {
        // Arrange
        IDatabaseInfrastructureConfigurator<RegistrationProbeDbContext> configurator = null!;

        // Act
        var act = () => configurator.UseCosmos(ConnectionStringKey);

        // Assert
        Should.Throw<ArgumentNullException>(act);
    }

    private static HostApplicationBuilder NewBuilder(string? connectionString = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        if (connectionString is not null)
        {
            builder.Configuration[$"ConnectionStrings:{ConnectionStringKey}"] = connectionString;
        }

        return builder;
    }

    private static ServiceDescriptor OutboxStoreDescriptor(HostApplicationBuilder builder) =>
        builder.Services.Single(descriptor => descriptor.ServiceType == typeof(IOutboxStore));

    private static void ApplyChain(IDatabaseInfrastructureConfigurator<RegistrationProbeDbContext> database, string chain)
    {
        foreach (var step in chain.Split(','))
        {
            _ = step switch
            {
                "Provider" => database.UseNpgsql(ConnectionStringKey),
                "Enable" => database.EnableOutboxProcessing(),
                "Select" => database.UseOutboxStore<CustomOutboxStore>(),
                _ => throw new ArgumentOutOfRangeException(nameof(chain), step, "Unknown chain step."),
            };
        }
    }

    internal sealed class RegistrationProbeDbContext(DbContextOptions<RegistrationProbeDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    }

    internal sealed class PlainProbeDbContext(DbContextOptions<PlainProbeDbContext> options) : DbContext(options);

    internal sealed class CustomOutboxStore(RegistrationProbeDbContext dbContext, TimeProvider timeProvider)
        : EntityFrameworkOutboxStore<RegistrationProbeDbContext>(dbContext, timeProvider);

    internal sealed class OtherOutboxStore(RegistrationProbeDbContext dbContext, TimeProvider timeProvider)
        : EntityFrameworkOutboxStore<RegistrationProbeDbContext>(dbContext, timeProvider);
}
