using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MessageBroker;

public sealed class BrokerMessage
{
    [JsonPropertyName("id")] public long Id { get; init; }
    [JsonPropertyName("topic")] public string Topic { get; init; } = "";
    [JsonPropertyName("sender")] public string Sender { get; init; } = "";
    [JsonPropertyName("body")] public string Body { get; init; } = "";
    [JsonPropertyName("time")] public DateTime Time { get; init; }
}

public sealed class TopicSummary
{
    [JsonPropertyName("topic")] public string Topic { get; init; } = "";
    [JsonPropertyName("size")] public long Size { get; init; }
}

public sealed class PublishInput
{
    [JsonPropertyName("sender")] public string? Sender { get; set; }
    [JsonPropertyName("body")] public string? Body { get; set; }
}

public static class BrokerRules
{
    public const int MaxRequestBytes = 65536;
    private static readonly Regex TopicPattern = new("^[A-Za-z0-9_-]{1,64}$");

    public static bool IsValidTopic(string? topic) =>
        !string.IsNullOrEmpty(topic) && TopicPattern.IsMatch(topic);
}
