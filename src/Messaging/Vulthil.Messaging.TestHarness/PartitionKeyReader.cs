using System.Reflection;
using Vulthil.Messaging.Abstractions.Consumers;

namespace Vulthil.Messaging.TestHarness;

// A partition key selector is typed, but a queue knows the type of its messages only at run time.
internal static class PartitionKeyReader
{
    private static readonly MethodInfo CreateTypedMethod = typeof(PartitionKeyReader)
        .GetMethod(nameof(CreateTyped), BindingFlags.Public | BindingFlags.Static)
        ?? throw new InvalidOperationException($"{nameof(PartitionKeyReader)}.{nameof(CreateTyped)} not found.");

    public static Func<object, InMemoryMessage, string?> Create(Type messageType, Delegate keySelector)
        => (Func<object, InMemoryMessage, string?>)CreateTypedMethod.MakeGenericMethod(messageType).Invoke(null, [keySelector])!;

    public static Func<object, InMemoryMessage, string?> CreateTyped<TMessage>(Func<IMessageContext<TMessage>, string?> keySelector)
        where TMessage : notnull
        => (body, message) => keySelector(InMemoryContext.CreateReadOnly((TMessage)body, message));
}
