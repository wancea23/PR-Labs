namespace MessageBroker;

public sealed class BrokerLog : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly object _lock = new();

    public BrokerLog(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        _writer = new StreamWriter(path, append: true) { AutoFlush = true };
    }

    public void Write(string client, string topic, long? id, string result)
    {
        string idText = id.HasValue ? id.Value.ToString() : "-";
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} | {client,-21} | {topic,-14} | {idText,-6} | {result}";
        lock (_lock)
        {
            Console.WriteLine(line);
            _writer.WriteLine(line);
        }
    }

    public void Dispose()
    {
        lock (_lock)
            _writer.Dispose();
    }
}
