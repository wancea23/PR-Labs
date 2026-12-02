using BrokerGrpc;
using Grpc.Core;
using Grpc.Net.Client;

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
    Console.Error.WriteLine("usage: GrpcPublisher <brokerUrl> <topic> <user> [token]");
    return 1;
}

string address = NormalizeUrl(positional[0]);
string topic = positional[1];
string user = positional[2];
if (positional.Count == 4) token ??= positional[3];

using var channel = GrpcChannel.ForAddress(address);
var client = new Broker.BrokerClient(channel);

Console.WriteLine($"publishing to {address} topic={topic} as {user} (type lines, empty Ctrl+Z/Ctrl+C to quit)");

string? line;
while ((line = Console.ReadLine()) != null)
{
    if (line.Length == 0) continue;
    Metadata? headers = null;
    if (!string.IsNullOrWhiteSpace(token))
        headers = new Metadata { { "authorization", $"Bearer {token}" } };

    try
    {
        PublishReply reply = await client.PublishAsync(
            new PublishRequest { Topic = topic, Sender = user, Body = line },
            headers: headers);
        Console.WriteLine($"sent #{reply.Id}");
    }
    catch (RpcException e)
    {
        Console.Error.WriteLine($"rejected {e.StatusCode}: {e.Status.Detail}");
    }
}

return 0;

static string NormalizeUrl(string raw)
{
    string url = raw.TrimEnd('/');
    if (!url.Contains("://", StringComparison.Ordinal))
        url = "http://" + url;
    return url;
}
