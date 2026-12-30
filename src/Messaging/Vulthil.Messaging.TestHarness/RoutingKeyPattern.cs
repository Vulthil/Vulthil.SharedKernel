namespace Vulthil.Messaging.TestHarness;

// These are the rules of RabbitMQ, so that a test does not pass with a key that the broker does not route. A subscription
// has no header arguments, and a headers exchange routes every message to such a binding.
internal static class RoutingKeyPattern
{
    public static bool Matches(MessagingExchangeType exchangeType, string pattern, string routingKey) => exchangeType switch
    {
        MessagingExchangeType.Direct => string.Equals(pattern, routingKey, StringComparison.Ordinal),
        MessagingExchangeType.Topic => MatchesWords(Words(pattern), Words(routingKey)),
        _ => true,
    };

    // An empty key has no words on a broker, not one empty word, so "*" does not match it.
    private static string[] Words(string value) => value.Length == 0 ? [] : value.Split('.');

    private static bool MatchesWords(ReadOnlySpan<string> pattern, ReadOnlySpan<string> words)
    {
        if (pattern.IsEmpty)
        {
            return words.IsEmpty;
        }

        if (pattern[0] == "#")
        {
            return MatchesWords(pattern[1..], words) || !words.IsEmpty && MatchesWords(pattern, words[1..]);
        }

        return !words.IsEmpty
            && (pattern[0] == "*" || string.Equals(pattern[0], words[0], StringComparison.Ordinal))
            && MatchesWords(pattern[1..], words[1..]);
    }
}
