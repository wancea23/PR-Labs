using System.Text.Json;

namespace HttpSubscriberApp;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        long? fromId = null;
        var positional = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--from")
            {
                if (i + 1 >= args.Length || !long.TryParse(args[++i], out long parsed) || parsed < 0)
                {
                    Console.Error.WriteLine("usage: HttpSubscriber <brokerUrl> <topic> [--from <id>]");
                    return 1;
                }
                fromId = parsed;
            }
            else
            {
                positional.Add(args[i]);
            }
        }

        if (positional.Count != 2)
        {
            Console.Error.WriteLine("usage: HttpSubscriber <brokerUrl> <topic> [--from <id>]");
            return 1;
        }

        string baseUrl = NormalizeUrl(positional[0]);
        string topic = positional[1];

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        using var client = new HttpClient
        {
            BaseAddress = new Uri(baseUrl + "/"),
            Timeout = Timeout.InfiniteTimeSpan
        };

        long? lastSeenId = fromId;
        while (!cts.IsCancellationRequested)
        {
            string url = $"topics/{Uri.EscapeDataString(topic)}/stream";
            if (lastSeenId.HasValue)
                url += $"?after={lastSeenId.Value}";

            try
            {
                using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (!response.IsSuccessStatusCode)
                {
                    string err = await response.Content.ReadAsStringAsync(cts.Token);
                    Console.Error.WriteLine($"error {(int)response.StatusCode} {response.StatusCode}: {err}");
                    return 1;
                }

                Console.Error.WriteLine($"* subscribed to {topic} at {baseUrl}");
                using Stream stream = await response.Content.ReadAsStreamAsync(cts.Token);
                using var reader = new StreamReader(stream);
                while (!cts.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(cts.Token);
                    if (line == null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    using JsonDocument doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;
                    long id = root.GetProperty("id").GetInt64();
                    string msgTopic = root.GetProperty("topic").GetString() ?? topic;
                    string sender = root.GetProperty("sender").GetString() ?? "?";
                    string body = root.GetProperty("body").GetString() ?? "";
                    lastSeenId = id;
                    Console.WriteLine($"[{msgTopic}] {sender}: {body}");
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e) when (e is HttpRequestException or IOException)
            {
                Console.Error.WriteLine($"* disconnected ({e.Message}), reconnecting in 1 s...");
            }

            if (cts.IsCancellationRequested) break;
            try { await Task.Delay(1000, cts.Token); }
            catch (OperationCanceledException) { break; }
        }

        return 0;
    }

    private static string NormalizeUrl(string raw)
    {
        string url = raw.TrimEnd('/');
        if (!url.Contains("://", StringComparison.Ordinal))
            url = "http://" + url;
        return url;
    }
}
