using BrokerGrpc;
using MessageBroker;
using Microsoft.AspNetCore.Server.Kestrel.Core;

BrokerOptions? options = BrokerArgs.Parse(args, 5050, "data-grpc", "GrpcBroker");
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

WebApplicationBuilder builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.ListenAnyIP(options.Port, listen => listen.Protocols = HttpProtocols.Http2);
});

builder.Services.AddGrpc();
builder.Services.AddSingleton(engine);
builder.Services.AddSingleton(tokens);
builder.Services.AddSingleton(log);

WebApplication app = builder.Build();
app.MapGrpcService<BrokerService>();

log.Write("broker", "-", null,
    $"grpc listening on port {options.Port}, data={options.DataDir}, tokens={(tokens.Enabled ? options.TokensFile : "off")}");

app.Run();
return 0;
