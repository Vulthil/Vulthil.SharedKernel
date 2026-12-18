namespace Vulthil.Varig.Messaging;

internal sealed class MessagingTransportOptions
{
    public Dictionary<Type, Uri> Destinations { get; } = [];
}
