using Vulthil.xUnit;

namespace Vulthil.SharedKernel.Api.Tests;

public sealed class OpenApiDocumentBuildTests : BaseUnitTestCase
{
    [Fact]
    public void IsRunningIsFalseInANormalRun()
    {
        // Act
        var isRunning = OpenApiDocumentBuild.IsRunning;

        // Assert
        isRunning.ShouldBeFalse();
    }
}
