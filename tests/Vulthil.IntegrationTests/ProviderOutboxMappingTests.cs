using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vulthil.IntegrationTests.Fixtures;
using Vulthil.SharedKernel.Infrastructure;
using Vulthil.SharedKernel.Infrastructure.Cosmos;
using Vulthil.SharedKernel.Infrastructure.MySql;
using Vulthil.SharedKernel.Infrastructure.Npgsql;
using Vulthil.SharedKernel.Infrastructure.SqlServer;
using Vulthil.SharedKernel.Outbox;
using Vulthil.SharedKernel.Outbox.EntityFrameworkCore;
using Vulthil.xUnit;

namespace Vulthil.IntegrationTests;

/// <summary>
/// Pins the model each provider's <c>Apply*Outbox</c> extension produces: the provider-agnostic key and required
/// columns, plus the provider's own column types and indexes. The models are built offline — no database is
/// contacted.
/// </summary>
public sealed class ProviderOutboxMappingTests : BaseUnitTestCase
{
    private const string NpgsqlConnectionStringKey = "outbox-mapping";
    private const string NpgsqlConnectionString = "Host=localhost;Database=mapping";
    private const string DefaultPendingFilter = "\"ProcessedOnUtc\" IS NULL AND \"FailedOnUtc\" IS NULL";
    private const string SnakeCasePendingFilter = "\"processed_on_utc\" IS NULL AND \"failed_on_utc\" IS NULL";
    private const string SqlServerConnectionStringKey = "outbox-mapping-sqlserver";
    private const string SqlServerConnectionString = "Server=localhost;Database=mapping";
    private const string SqlServerDefaultPendingFilter = "[ProcessedOnUtc] IS NULL AND [FailedOnUtc] IS NULL";
    private const string SqlServerSnakeCasePendingFilter = "[processed_on_utc] IS NULL AND [failed_on_utc] IS NULL";

    [Fact]
    public void ApplyNpgsqlOutboxAddsJsonbContentAndAFilteredPendingIndexToTheAgnosticMapping()
    {
        // Arrange
        using var context = new NpgsqlMappedDbContext(
            new DbContextOptionsBuilder<NpgsqlMappedDbContext>().UseNpgsql(NpgsqlConnectionString).Options);

        // Act
        var entity = context.Model.FindEntityType(typeof(OutboxMessage)).ShouldNotBeNull();

        // Assert
        AssertAgnosticMapping(entity);
        entity.FindProperty(nameof(OutboxMessage.Content))!.GetColumnType().ShouldBe("jsonb");
        var index = entity.GetIndexes().ShouldHaveSingleItem();
        index.GetDatabaseName().ShouldBe("IX_OutboxMessages_OccurredOnUtc_Id");
        index.Properties.Select(property => property.Name).ShouldBe([nameof(OutboxMessage.OccurredOnUtc), nameof(OutboxMessage.Id)]);
        index.GetFilter().ShouldBe(DefaultPendingFilter);
    }

    [Fact]
    public void ApplyNpgsqlOutboxFiltersThePendingIndexOnTheColumnsANamingConventionMaps()
    {
        // Arrange
        using var context = new NpgsqlMappedDbContext(
            new DbContextOptionsBuilder<NpgsqlMappedDbContext>().UseNpgsql(NpgsqlConnectionString).UseSnakeCaseNamingConvention().Options);

        // Act
        var index = PendingIndex(context);

        // Assert
        index.GetFilter().ShouldBe(SnakeCasePendingFilter);
    }

    [Fact]
    public void UseNpgsqlKeepsTheDefaultPendingIndexFilterForTheDefaultColumnNames()
    {
        // Arrange
        using var host = BuildUseNpgsqlHost<NpgsqlMappedDbContext>();
        using var scope = host.Services.CreateScope();

        // Act
        var index = PendingIndex(scope.ServiceProvider.GetRequiredService<NpgsqlMappedDbContext>());

        // Assert
        index.GetFilter().ShouldBe(DefaultPendingFilter);
    }

    [Fact]
    public void UseNpgsqlFiltersThePendingIndexOnColumnsRenamedAfterApplyNpgsqlOutbox()
    {
        // Arrange
        using var host = BuildUseNpgsqlHost<RenamedAfterMappingDbContext>();
        using var scope = host.Services.CreateScope();

        // Act
        var index = PendingIndex(scope.ServiceProvider.GetRequiredService<RenamedAfterMappingDbContext>());

        // Assert
        index.GetFilter().ShouldBe(SnakeCasePendingFilter);
    }

    [Fact]
    public void UseNpgsqlKeepsAFilterTheApplicationSetsOnThePendingIndex()
    {
        // Arrange
        using var host = BuildUseNpgsqlHost<ExplicitPendingFilterDbContext>();
        using var scope = host.Services.CreateScope();

        // Act
        var index = PendingIndex(scope.ServiceProvider.GetRequiredService<ExplicitPendingFilterDbContext>());

        // Assert
        index.GetFilter().ShouldBe(ExplicitPendingFilterDbContext.Filter);
    }

    [Fact]
    public void UseNpgsqlLeavesAnApplicationIndexOverThePendingColumnsUnfiltered()
    {
        // Arrange
        using var host = BuildUseNpgsqlHost<AgnosticPendingIndexDbContext>();
        using var scope = host.Services.CreateScope();

        // Act
        var index = PendingIndex(scope.ServiceProvider.GetRequiredService<AgnosticPendingIndexDbContext>());

        // Assert
        index.GetFilter().ShouldBeNull();
    }

    [Fact]
    public void ApplyMySqlOutboxAddsLongtextContentAndAPendingIndexAndLeavesTheTypeUnbounded()
    {
        // Arrange
        using var context = new MySqlMappedDbContext(
            new DbContextOptionsBuilder<MySqlMappedDbContext>().UseMySql("Server=localhost;Database=mapping", ServerVersion.Parse("8.0.36-mysql")).Options);

        // Act
        var entity = context.Model.FindEntityType(typeof(OutboxMessage)).ShouldNotBeNull();

        // Assert
        AssertAgnosticMapping(entity);
        var type = entity.FindProperty(nameof(OutboxMessage.Type))!;
        type.GetMaxLength().ShouldBeNull();
        type.GetColumnType().ShouldBe("longtext");
        entity.FindProperty(nameof(OutboxMessage.Content))!.GetColumnType().ShouldBe("longtext");
        var index = entity.GetIndexes().ShouldHaveSingleItem();
        index.GetDatabaseName().ShouldBe("IX_OutboxMessages_Pending");
        index.Properties.Select(property => property.Name).ShouldBe(
            [nameof(OutboxMessage.ProcessedOnUtc), nameof(OutboxMessage.FailedOnUtc), nameof(OutboxMessage.OccurredOnUtc), nameof(OutboxMessage.Id)]);
        index.GetFilter().ShouldBeNull();
    }

    [Fact]
    public void ApplySqlServerOutboxAddsAFilteredPendingIndexToTheAgnosticMapping()
    {
        // Arrange
        using var context = new SqlServerMappedDbContext(
            new DbContextOptionsBuilder<SqlServerMappedDbContext>().UseSqlServer(SqlServerConnectionString).Options);

        // Act
        var entity = context.Model.FindEntityType(typeof(OutboxMessage)).ShouldNotBeNull();

        // Assert
        AssertAgnosticMapping(entity);
        entity.FindProperty(nameof(OutboxMessage.Type))!.GetColumnType().ShouldBe("nvarchar(max)");
        entity.FindProperty(nameof(OutboxMessage.Content))!.GetColumnType().ShouldBe("nvarchar(max)");
        var index = entity.GetIndexes().ShouldHaveSingleItem();
        index.GetDatabaseName().ShouldBe("IX_OutboxMessages_OccurredOnUtc_Id");
        index.Properties.Select(property => property.Name).ShouldBe([nameof(OutboxMessage.OccurredOnUtc), nameof(OutboxMessage.Id)]);
        index.GetFilter().ShouldBe(SqlServerDefaultPendingFilter);
    }

    [Fact]
    public void ApplySqlServerOutboxFiltersThePendingIndexOnTheColumnsANamingConventionMaps()
    {
        // Arrange
        using var context = new SqlServerMappedDbContext(
            new DbContextOptionsBuilder<SqlServerMappedDbContext>().UseSqlServer(SqlServerConnectionString).UseSnakeCaseNamingConvention().Options);

        // Act
        var index = PendingIndex(context);

        // Assert
        index.GetFilter().ShouldBe(SqlServerSnakeCasePendingFilter);
    }

    [Fact]
    public void ApplySqlServerOutboxKeepsAFilterWhenAColumnOfThePendingIndexIsRenamedAfterIt()
    {
        // Arrange
        using var context = new SqlServerRenamedKeyDbContext(
            new DbContextOptionsBuilder<SqlServerRenamedKeyDbContext>().UseSqlServer(SqlServerConnectionString).Options);

        // Act
        var index = PendingIndex(context);

        // Assert
        index.GetFilter().ShouldBe(SqlServerDefaultPendingFilter);
    }

    [Fact]
    public void UseSqlServerKeepsTheDefaultPendingIndexFilterForTheDefaultColumnNames()
    {
        // Arrange
        using var host = BuildUseSqlServerHost<SqlServerMappedDbContext>();
        using var scope = host.Services.CreateScope();

        // Act
        var index = PendingIndex(scope.ServiceProvider.GetRequiredService<SqlServerMappedDbContext>());

        // Assert
        index.GetFilter().ShouldBe(SqlServerDefaultPendingFilter);
    }

    [Fact]
    public void UseSqlServerFiltersThePendingIndexOnColumnsRenamedAfterApplySqlServerOutbox()
    {
        // Arrange
        using var host = BuildUseSqlServerHost<SqlServerRenamedAfterMappingDbContext>();
        using var scope = host.Services.CreateScope();

        // Act
        var index = PendingIndex(scope.ServiceProvider.GetRequiredService<SqlServerRenamedAfterMappingDbContext>());

        // Assert
        index.GetFilter().ShouldBe(SqlServerSnakeCasePendingFilter);
    }

    [Fact]
    public void UseSqlServerKeepsAFilterTheApplicationSetsOnThePendingIndex()
    {
        // Arrange
        using var host = BuildUseSqlServerHost<SqlServerExplicitPendingFilterDbContext>();
        using var scope = host.Services.CreateScope();

        // Act
        var index = PendingIndex(scope.ServiceProvider.GetRequiredService<SqlServerExplicitPendingFilterDbContext>());

        // Assert
        index.GetFilter().ShouldBe(SqlServerExplicitPendingFilterDbContext.Filter);
    }

    [Fact]
    public void UseSqlServerLeavesAnApplicationIndexOverThePendingColumnsUnfiltered()
    {
        // Arrange
        using var host = BuildUseSqlServerHost<AgnosticPendingIndexDbContext>();
        using var scope = host.Services.CreateScope();

        // Act
        var index = PendingIndex(scope.ServiceProvider.GetRequiredService<AgnosticPendingIndexDbContext>());

        // Assert
        index.GetFilter().ShouldBeNull();
    }

    [Fact]
    public void ApplyCosmosOutboxIsTheAgnosticMapping()
    {
        // Arrange
        using var context = new CosmosMappedDbContext(
            new DbContextOptionsBuilder<CosmosMappedDbContext>().UseCosmos("https://localhost:8081/", "dGVzdA==", "mapping").Options);

        // Act
        var entity = context.Model.FindEntityType(typeof(OutboxMessage)).ShouldNotBeNull();

        // Assert
        AssertAgnosticMapping(entity);
        entity.GetIndexes().ShouldBeEmpty();
    }

    private static void AssertAgnosticMapping(IEntityType entity)
    {
        entity.FindPrimaryKey().ShouldNotBeNull().Properties.Select(property => property.Name).ShouldBe([nameof(OutboxMessage.Id)]);
        entity.FindProperty(nameof(OutboxMessage.Type))!.IsNullable.ShouldBeFalse();
        entity.FindProperty(nameof(OutboxMessage.Content))!.IsNullable.ShouldBeFalse();
    }

    private static IIndex PendingIndex(DbContext context) =>
        context.Model.FindEntityType(typeof(OutboxMessage)).ShouldNotBeNull().GetIndexes().ShouldHaveSingleItem();

    private static IHost BuildUseNpgsqlHost<TDbContext>()
        where TDbContext : DbContext
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration[$"ConnectionStrings:{NpgsqlConnectionStringKey}"] = NpgsqlConnectionString;
        builder.AddDbContext<TDbContext>(database => database.UseNpgsql(NpgsqlConnectionStringKey));
        return builder.Build();
    }

    private static IHost BuildUseSqlServerHost<TDbContext>()
        where TDbContext : DbContext
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration[$"ConnectionStrings:{SqlServerConnectionStringKey}"] = SqlServerConnectionString;
        builder.AddDbContext<TDbContext>(database => database.UseSqlServer(SqlServerConnectionStringKey));
        return builder.Build();
    }

    internal sealed class NpgsqlMappedDbContext(DbContextOptions<NpgsqlMappedDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyNpgsqlOutbox();
        }
    }

    internal sealed class RenamedAfterMappingDbContext(DbContextOptions<RenamedAfterMappingDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyNpgsqlOutbox();
            OutboxTableRenames.Apply(modelBuilder);
        }
    }

    internal sealed class ExplicitPendingFilterDbContext(DbContextOptions<ExplicitPendingFilterDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public const string Filter = "\"RetryCount\" < 3";

        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyNpgsqlOutbox();
            modelBuilder.Entity<OutboxMessage>().HasIndex(message => new { message.OccurredOnUtc, message.Id }).HasFilter(Filter);
        }
    }

    internal sealed class AgnosticPendingIndexDbContext(DbContextOptions<AgnosticPendingIndexDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyOutbox();
            modelBuilder.Entity<OutboxMessage>().HasIndex(message => new { message.OccurredOnUtc, message.Id });
        }
    }

    internal sealed class MySqlMappedDbContext(DbContextOptions<MySqlMappedDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyMySqlOutbox();
        }
    }

    internal sealed class SqlServerMappedDbContext(DbContextOptions<SqlServerMappedDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplySqlServerOutbox();
        }
    }

    internal sealed class SqlServerRenamedKeyDbContext(DbContextOptions<SqlServerRenamedKeyDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplySqlServerOutbox();
            modelBuilder.Entity<OutboxMessage>().Property(message => message.OccurredOnUtc).HasColumnName("occurred_on_utc");
        }
    }

    internal sealed class SqlServerRenamedAfterMappingDbContext(DbContextOptions<SqlServerRenamedAfterMappingDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplySqlServerOutbox();
            OutboxTableRenames.Apply(modelBuilder);
        }
    }

    internal sealed class SqlServerExplicitPendingFilterDbContext(DbContextOptions<SqlServerExplicitPendingFilterDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public const string Filter = "[RetryCount] < 3";

        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplySqlServerOutbox();
            modelBuilder.Entity<OutboxMessage>().HasIndex(message => new { message.OccurredOnUtc, message.Id }).HasFilter(Filter);
        }
    }

    internal sealed class CosmosMappedDbContext(DbContextOptions<CosmosMappedDbContext> options) : DbContext(options), ISaveOutboxMessages
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ApplyCosmosOutbox();
        }
    }
}
