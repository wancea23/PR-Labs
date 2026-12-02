using BrokerGrpc;
using Grpc.Core;
using Grpc.Net.Client;

long? fromId = null;
var positional = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--from")
    {
        if (i + 1 >= args.Length || !long.TryParse(args[++i], out long parsed) || parsed < 0)
        {
            Console.Error.WriteLine("usage: GrpcSubscriber <brokerUrl> <topic> [--from <id>]");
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
    Console.Error.WriteLine("usage: GrpcSubscriber <brokerUrl> <topic> [--from <id>]");
    return 1;
}

string address = NormalizeUrl(positional[0]);
string topic = positional[1];

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

using var channel = GrpcChannel.ForAddress(address);
var client = new Broker.BrokerClient(channel);

long? lastSeenId = fromId;
while (!cts.IsCancellationRequested)
{
    try
    {
        using AsyncServerStreamingCall<Message> call = client.Subscribe(
            new SubscribeRequest
            {
                Topic = topic,
                Replay = lastSeenId.HasValue,
                AfterId = lastSeenId ?? 0
            },
            cancellationToken: cts.Token);

        Console.Error.WriteLine($"* subscribed to {topic} at {address}");
        await foreach (Message msg in call.ResponseStream.ReadAllAsync(cts.Token))
        {
            lastSeenId = msg.Id;
            Console.WriteLine($"[{msg.Topic}] {msg.Sender}: {msg.Body}");
        }
    }
    catch (RpcException e) when (e.StatusCode == StatusCode.InvalidArgument)
    {
        Console.Error.WriteLine($"error {e.StatusCode}: {e.Status.Detail}");
        return 1;
    }
    catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled && cts.IsCancellationRequested)
    {
        break;
    }
    catch (RpcException e)
    {
        Console.Error.WriteLine($"* disconnected ({e.StatusCode}), reconnecting in 1 s...");
    }

    if (cts.IsCancellationRequested) break;
    try { await Task.Delay(1000, cts.Token); }
    catch (OperationCanceledException) { break; }
}

return 0;

static string NormalizeUrl(string raw)
{
    string url = raw.TrimEnd('/');
    if (!url.Contains("://", StringComparison.Ordinal))
        url = "http://" + url;
    return url;
}
