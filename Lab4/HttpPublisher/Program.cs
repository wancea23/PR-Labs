using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace HttpPublisherApp;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? token = null;
        var positional = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--token" && i + 1 < args.Length)
                token = args[++i];
            else
                positional.Add(args[i]);
        }

        if (positional.Count is < 3 or > 4)
        {
            Console.Error.WriteLine("usage: HttpPublisher <brokerUrl> <topic> <user> [token]");
            return 1;
        }

        string baseUrl = NormalizeUrl(positional[0]);
        string topic = positional[1];
        string user = positional[2];
        if (positional.Count == 4) token ??= positional[3];

        using var client = new HttpClient { BaseAddress = new Uri(baseUrl + "/"), Timeout = TimeSpan.FromSeconds(10) };
        if (!string.IsNullOrWhiteSpace(token))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        Console.WriteLine($"publishing to {baseUrl}/topics/{topic}/messages as {user} (type lines, empty Ctrl+Z/Ctrl+C to quit)");

        string? line;
        while ((line = Console.ReadLine()) != null)
        {
            if (line.Length == 0) continue;
            string payload = JsonSerializer.Serialize(new { sender = user, body = line });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            try
            {
                using HttpResponseMessage response = await client.PostAsync($"topics/{Uri.EscapeDataString(topic)}/messages", content);
                string reply = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode)
                {
                    using JsonDocument doc = JsonDocument.Parse(reply);
                    long id = doc.RootElement.GetProperty("id").GetInt64();
                    Console.WriteLine($"sent #{id}");
                }
                else
                {
                    Console.Error.WriteLine($"rejected {(int)response.StatusCode} {response.StatusCode}: {reply}");
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                Console.Error.WriteLine($"send failed: {e.Message}");
            }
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
