using System.Net;
using System.Text;
using System.Text.Json;
using MessageBroker;

namespace HttpBrokerApp;

public static class Program
{
    public static int Main(string[] args)
    {
        BrokerOptions? options = BrokerArgs.Parse(args, 8080, "data-http", "HttpBroker");
        if (options == null) return 1;

        using var log = new BrokerLog(Path.Combine(options.DataDir, "broker.log"));
        TokenStore tokens;
        try
        {
            tokens = new TokenStore(options.TokensFile);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        using var engine = new BrokerEngine(options.DataDir, log);
        HttpListener listener = StartListener(options.Port, log);

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            try { listener.Stop(); } catch { }
        };

        log.Write("broker", "-", null,
            $"http listening on port {options.Port}, data={options.DataDir}, tokens={(tokens.Enabled ? options.TokensFile : "off")}");

        while (listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = listener.GetContext();
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            new Thread(() => Handle(ctx, engine, tokens, log)) { IsBackground = true }.Start();
        }

        return 0;
    }

    private static HttpListener StartListener(int port, BrokerLog log)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://+:{port}/");
        try
        {
            listener.Start();
            return listener;
        }
        catch (HttpListenerException)
        {
            listener.Close();
            var local = new HttpListener();
            local.Prefixes.Add($"http://localhost:{port}/");
            local.Prefixes.Add($"http://127.0.0.1:{port}/");
            local.Start();
            log.Write("broker", "-", null,
                $"listening on localhost and 127.0.0.1 only (for remote hosts run: netsh http add urlacl url=http://+:{port}/ user=Everyone)");
            return local;
        }
    }

    private static void Handle(HttpListenerContext ctx, BrokerEngine engine, TokenStore tokens, BrokerLog log)
    {
        string client = ctx.Request.RemoteEndPoint?.ToString() ?? "?";
        string path = ctx.Request.Url?.AbsolutePath ?? "/";
        string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string method = ctx.Request.HttpMethod;

        try
        {
            if (parts.Length == 1 && parts[0] == "topics")
            {
                if (method != "GET")
                {
                    ctx.Response.AddHeader("Allow", "GET");
                    WriteError(ctx.Response, 405, "method not allowed");
                    log.Write(client, "-", null, $"405 {method} /topics");
                    return;
                }
                List<TopicSummary> topics = engine.GetTopics();
                WriteJson(ctx.Response, 200, topics);
                log.Write(client, "-", null, $"200 ok ({topics.Count} topics)");
                return;
            }

            if (parts.Length == 3 && parts[0] == "topics" && parts[2] == "messages")
            {
                string topic = parts[1];
                if (method != "POST")
                {
                    ctx.Response.AddHeader("Allow", "POST");
                    WriteError(ctx.Response, 405, "method not allowed");
                    log.Write(client, SafeTopic(topic), null, $"405 {method}");
                    return;
                }
                HandlePublish(ctx, client, topic, engine, tokens, log);
                return;
            }

            if (parts.Length == 3 && parts[0] == "topics" && parts[2] == "stream")
            {
                string topic = parts[1];
                if (method != "GET")
                {
                    ctx.Response.AddHeader("Allow", "GET");
                    WriteError(ctx.Response, 405, "method not allowed");
                    log.Write(client, SafeTopic(topic), null, $"405 {method}");
                    return;
                }
                HandleStream(ctx, client, topic, engine, log);
                return;
            }

            WriteError(ctx.Response, 404, "not found");
            log.Write(client, "-", null, $"404 {method} {path}");
        }
        catch (Exception e)
        {
            try { WriteError(ctx.Response, 500, "internal error"); } catch { }
            log.Write(client, "-", null, $"500 error: {e.Message}");
        }
    }

    private static void HandlePublish(
        HttpListenerContext ctx,
        string client,
        string topic,
        BrokerEngine engine,
        TokenStore tokens,
        BrokerLog log)
    {
        if (!BrokerRules.IsValidTopic(topic))
        {
            WriteError(ctx.Response, 400, "invalid topic name");
            log.Write(client, SafeTopic(topic), null, "400 invalid topic");
            return;
        }

        AuthResult auth = tokens.Authorize(ctx.Request.Headers["Authorization"], topic);
        if (auth.Status == AuthStatus.Unauthorized)
        {
            ctx.Response.AddHeader("WWW-Authenticate", "Bearer");
            WriteError(ctx.Response, 401, "missing or unknown token");
            log.Write(client, topic, null, "401 unauthorized");
            return;
        }
        if (auth.Status == AuthStatus.Forbidden)
        {
            WriteError(ctx.Response, 403, "topic not allowed for this token");
            log.Write($"{auth.Publisher} ({client})", topic, null, "403 forbidden");
            return;
        }

        byte[]? raw = ReadBodyLimited(ctx.Request, BrokerRules.MaxRequestBytes);
        if (raw == null)
        {
            WriteError(ctx.Response, 400, "request body too large");
            log.Write(client, topic, null, "400 body too large");
            return;
        }

        PublishInput? input;
        try
        {
            input = JsonSerializer.Deserialize<PublishInput>(raw);
        }
        catch (JsonException)
        {
            WriteError(ctx.Response, 400, "invalid JSON");
            log.Write(client, topic, null, "400 invalid JSON");
            return;
        }

        if (input == null || string.IsNullOrEmpty(input.Body))
        {
            WriteError(ctx.Response, 400, "body is required");
            log.Write(client, topic, null, "400 missing body");
            return;
        }

        string? sender = string.IsNullOrWhiteSpace(input.Sender) ? auth.Publisher : input.Sender.Trim();
        if (string.IsNullOrEmpty(sender))
        {
            WriteError(ctx.Response, 400, "sender is required");
            log.Write(client, topic, null, "400 missing sender");
            return;
        }

        BrokerMessage message = engine.Publish(topic, sender, input.Body);
        string who = auth.Publisher != null ? $"{auth.Publisher} ({client})" : $"{sender} ({client})";
        WriteJson(ctx.Response, 202, message);
        log.Write(who, topic, message.Id, "202 accepted");
    }

    private static void HandleStream(
        HttpListenerContext ctx,
        string client,
        string topic,
        BrokerEngine engine,
        BrokerLog log)
    {
        if (!BrokerRules.IsValidTopic(topic))
        {
            WriteError(ctx.Response, 400, "invalid topic name");
            log.Write(client, SafeTopic(topic), null, "400 invalid topic");
            return;
        }

        long? afterId = null;
        string? afterParam = ctx.Request.QueryString["after"];
        if (afterParam != null)
        {
            if (!long.TryParse(afterParam, out long parsed) || parsed < 0)
            {
                WriteError(ctx.Response, 400, "invalid after parameter");
                log.Write(client, topic, null, "400 invalid after");
                return;
            }
            afterId = parsed;
        }

        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/x-ndjson; charset=utf-8";
        ctx.Response.SendChunked = true;
        try
        {
            ctx.Response.OutputStream.Write(new[] { (byte)'\n' }, 0, 1);
            ctx.Response.OutputStream.Flush();
        }
        catch (Exception)
        {
            try { ctx.Response.Abort(); } catch { }
            return;
        }

        using var sink = new HttpSubscriberSink(client, ctx.Response);
        object handle = engine.Subscribe(topic, sink, afterId);
        log.Write(client, topic, afterId, "200 stream open");

        try
        {
            sink.WaitClosed();
        }
        finally
        {
            engine.Unsubscribe(topic, handle);
            log.Write(client, topic, null, "200 stream closed");
        }
    }

    private static byte[]? ReadBodyLimited(HttpListenerRequest request, int maxBytes)
    {
        if (request.ContentLength64 > maxBytes)
            return null;
        using var ms = new MemoryStream();
        byte[] buffer = new byte[4096];
        int total = 0;
        while (true)
        {
            int n = request.InputStream.Read(buffer, 0, buffer.Length);
            if (n == 0) break;
            total += n;
            if (total > maxBytes) return null;
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    private static void WriteJson<T>(HttpListenerResponse response, int status, T value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value));
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
        response.Close();
    }

    private static void WriteError(HttpListenerResponse response, int status, string message) =>
        WriteJson(response, status, new { error = message });

    private static string SafeTopic(string topic) => topic.Length <= 14 ? topic : topic[..14];

    private sealed class HttpSubscriberSink : ISubscriberSink, IDisposable
    {
        private readonly HttpListenerResponse _response;
        private readonly ManualResetEventSlim _closed = new(false);

        public string ClientName { get; }

        public HttpSubscriberSink(string clientName, HttpListenerResponse response)
        {
            ClientName = clientName;
            _response = response;
        }

        public bool TrySend(BrokerMessage message)
        {
            if (_closed.IsSet) return false;
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n");
            try
            {
                _response.OutputStream.Write(bytes, 0, bytes.Length);
                _response.OutputStream.Flush();
                return true;
            }
            catch (Exception)
            {
                Close();
                return false;
            }
        }

        public void WaitClosed() => _closed.Wait();

        public void Close()
        {
            _closed.Set();
            try { _response.Abort(); } catch { }
        }

        public void Dispose()
        {
            Close();
            _closed.Dispose();
        }
    }
}
