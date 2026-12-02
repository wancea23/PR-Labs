using System.Threading.Channels;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MessageBroker;

namespace BrokerGrpc;

public sealed class BrokerService : Broker.BrokerBase
{
    private readonly BrokerEngine _engine;
    private readonly TokenStore _tokens;
    private readonly BrokerLog _log;

    public BrokerService(BrokerEngine engine, TokenStore tokens, BrokerLog log)
    {
        _engine = engine;
        _tokens = tokens;
        _log = log;
    }

    public override Task<PublishReply> Publish(PublishRequest request, ServerCallContext context)
    {
        string client = context.Peer;
        if (!BrokerRules.IsValidTopic(request.Topic))
        {
            _log.Write(client, SafeTopic(request.Topic), null, "InvalidArgument invalid topic");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "invalid topic name"));
        }

        string? authHeader = context.RequestHeaders.GetValue("authorization");
        AuthResult auth = _tokens.Authorize(authHeader, request.Topic);
        if (auth.Status == AuthStatus.Unauthorized)
        {
            _log.Write(client, request.Topic, null, "Unauthenticated missing or unknown token");
            throw new RpcException(new Status(StatusCode.Unauthenticated, "missing or unknown token"));
        }
        if (auth.Status == AuthStatus.Forbidden)
        {
            _log.Write($"{auth.Publisher} ({client})", request.Topic, null, "PermissionDenied topic not allowed");
            throw new RpcException(new Status(StatusCode.PermissionDenied, "topic not allowed for this token"));
        }

        if (string.IsNullOrEmpty(request.Body))
        {
            _log.Write(client, request.Topic, null, "InvalidArgument missing body");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "body is required"));
        }

        string? sender = string.IsNullOrWhiteSpace(request.Sender) ? auth.Publisher : request.Sender.Trim();
        if (string.IsNullOrEmpty(sender))
        {
            _log.Write(client, request.Topic, null, "InvalidArgument missing sender");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "sender is required"));
        }

        BrokerMessage message = _engine.Publish(request.Topic, sender, request.Body);
        string who = auth.Publisher != null ? $"{auth.Publisher} ({client})" : $"{sender} ({client})";
        _log.Write(who, request.Topic, message.Id, "ok queued");

        return Task.FromResult(new PublishReply
        {
            Id = message.Id,
            Time = Timestamp.FromDateTime(DateTime.SpecifyKind(message.Time, DateTimeKind.Utc))
        });
    }

    public override async Task Subscribe(
        SubscribeRequest request,
        IServerStreamWriter<Message> responseStream,
        ServerCallContext context)
    {
        string client = context.Peer;
        if (!BrokerRules.IsValidTopic(request.Topic))
        {
            _log.Write(client, SafeTopic(request.Topic), null, "InvalidArgument invalid topic");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "invalid topic name"));
        }

        long? afterId = request.Replay ? Math.Max(0, request.AfterId) : null;
        var sink = new GrpcSubscriberSink(client, context.CancellationToken);
        object handle = _engine.Subscribe(request.Topic, sink, afterId);
        _log.Write(client, request.Topic, afterId, "stream open");

        try
        {
            await foreach (BrokerMessage msg in sink.Reader.ReadAllAsync(context.CancellationToken))
            {
                await responseStream.WriteAsync(new Message
                {
                    Id = msg.Id,
                    Topic = msg.Topic,
                    Sender = msg.Sender,
                    Body = msg.Body,
                    Time = Timestamp.FromDateTime(DateTime.SpecifyKind(msg.Time, DateTimeKind.Utc))
                }, context.CancellationToken);
            }
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            _log.Write(client, request.Topic, null, $"stream error: {e.Message}");
        }
        finally
        {
            sink.Close();
            _engine.Unsubscribe(request.Topic, handle);
            _log.Write(client, request.Topic, null, "stream closed");
        }
    }

    public override Task<ListTopicsReply> ListTopics(ListTopicsRequest request, ServerCallContext context)
    {
        List<TopicSummary> topics = _engine.GetTopics();
        var reply = new ListTopicsReply();
        foreach (TopicSummary t in topics)
            reply.Topics.Add(new TopicInfo { Topic = t.Topic, Size = t.Size });
        _log.Write(context.Peer, "-", null, $"ok ({topics.Count} topics)");
        return Task.FromResult(reply);
    }

    private static string SafeTopic(string topic) => topic.Length <= 14 ? topic : topic[..14];

    private sealed class GrpcSubscriberSink : ISubscriberSink
    {
        private readonly Channel<BrokerMessage> _channel = Channel.CreateUnbounded<BrokerMessage>();
        private readonly CancellationToken _ct;
        private volatile bool _closed;

        public string ClientName { get; }
        public ChannelReader<BrokerMessage> Reader => _channel.Reader;

        public GrpcSubscriberSink(string clientName, CancellationToken ct)
        {
            ClientName = clientName;
            _ct = ct;
        }

        public bool TrySend(BrokerMessage message)
        {
            if (_closed || _ct.IsCancellationRequested) return false;
            return _channel.Writer.TryWrite(message);
        }

        public void Close()
        {
            if (_closed) return;
            _closed = true;
            _channel.Writer.TryComplete();
        }
    }
}
