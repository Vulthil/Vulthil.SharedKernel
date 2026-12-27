using Vulthil.Messaging.Abstractions.Publishers;
using Vulthil.xUnit;

namespace Vulthil.Messaging.Abstractions.Tests.Publishers;

public sealed class IPublishContextTests : BaseUnitTestCase
{
    [Fact]
    public void AContextThatDoesNotDefineTheDeliveryTimeRefusesItInsteadOfIgnoringIt()
    {
        // Arrange
        var context = new Mock<IPublishContext> { CallBase = true }.Object;

        // Act & Assert
        Should.Throw<NotSupportedException>(() => context.SetDeliveryTime(DateTimeOffset.UnixEpoch));
    }
}
