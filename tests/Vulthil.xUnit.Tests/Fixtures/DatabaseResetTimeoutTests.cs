using System.Data.Common;
using Respawn;
using Testcontainers.PostgreSql;
using Vulthil.xUnit.Fixtures;

namespace Vulthil.xUnit.Tests.Fixtures;

public sealed class DatabaseResetTimeoutTests : BaseUnitTestCase
{
    public static TheoryData<TimeSpan> UnusableTimes => [TimeSpan.Zero, Timeout.InfiniteTimeSpan, TimeSpan.FromDays(1) + TimeSpan.FromTicks(1), TimeSpan.MaxValue];

    public static TheoryData<TimeSpan> UsableTimes => [TimeSpan.FromTicks(1), TimeSpan.FromMinutes(2), TimeSpan.FromDays(1)];

    [Fact]
    public void WithoutAnOverrideTheScopeHasNoTimeLimitOfItsOwn()
    {
        // Act
        var scope = CreateScope(resetTimeout: null);

        // Assert
        scope.ResetTimeout.ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(UsableTimes))]
    public void TheScopeHasTheTimeLimitOfTheFixture(TimeSpan resetTimeout)
    {
        // Act
        var scope = CreateScope(resetTimeout);

        // Assert
        scope.ResetTimeout.ShouldBe(resetTimeout);
    }

    [Theory]
    [MemberData(nameof(UnusableTimes))]
    public void AnUnusableTimeLimitStopsTheCreationOfTheScope(TimeSpan resetTimeout)
    {
        // Act
        var exception = Should.Throw<InvalidOperationException>(() => CreateScope(resetTimeout));

        // Assert
        exception.Message.ShouldContain("ResetTimeout");
        exception.Message.ShouldContain(nameof(TimeLimitedFixture));
    }

#pragma warning disable CA2000 // The fixture never starts a container, so it has nothing to dispose.
    private static IHasResetTimeout CreateScope(TimeSpan? resetTimeout) =>
        new TimeLimitedFixture(resetTimeout).CreateScope("scope").ShouldBeAssignableTo<IHasResetTimeout>();
#pragma warning restore CA2000

    public sealed class TimeLimitedFixture(TimeSpan? resetTimeout)
        : TestDatabaseContainerFixture<SanitizeDatabaseNameTests.FakeDbContext, PostgreSqlBuilder, PostgreSqlContainer>
    {
        protected override TimeSpan? ResetTimeout => resetTimeout ?? base.ResetTimeout;

        protected override PostgreSqlBuilder Configure() => throw new NotSupportedException();

        protected override IDbAdapter DbAdapter => throw new NotSupportedException();

        public override DbProviderFactory DbProviderFactory => throw new NotSupportedException();

        public override string ConnectionStringKey => throw new NotSupportedException();

        protected override string BuildScopedConnectionString(string databaseName) => $"Database={databaseName}";
    }
}
