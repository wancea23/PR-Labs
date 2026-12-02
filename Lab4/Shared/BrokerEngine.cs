using System.Collections.Concurrent;
using System.Text.Json;

namespace MessageBroker;

public interface ISubscriberSink
{
    string ClientName { get; }
    bool TrySend(BrokerMessage message);
    void Close();
}

public sealed class BrokerEngine : IDisposable
{
    private sealed class TopicState
    {
        public string Name { get; }
        public long LastId { get; set; }
        public List<BrokerMessage> Messages { get; } = new();
        public List<SubscriptionEntry> Subscribers { get; } = new();

        public TopicState(string name) => Name = name;
    }

    private sealed class SubscriptionEntry
    {
        private readonly ISubscriberSink _sink;
        private readonly object _sendLock = new();
        private readonly List<BrokerMessage> _buffered = new();
        private bool _replaying;
        private long _lastSentId;

        public SubscriptionEntry(ISubscriberSink sink, long lastSentId, bool replaying)
        {
            _sink = sink;
            _lastSentId = lastSentId;
            _replaying = replaying;
        }

        public string ClientName => _sink.ClientName;

        public bool DeliverLive(BrokerMessage message)
        {
            lock (_sendLock)
            {
                if (_replaying)
                {
                    _buffered.Add(message);
                    return true;
                }
                if (message.Id <= _lastSentId)
                    return true;
                if (!_sink.TrySend(message))
                    return false;
                _lastSentId = message.Id;
                return true;
            }
        }

        public bool SendReplayAndFlush(List<BrokerMessage> replay, BrokerLog log, string topicName)
        {
            foreach (BrokerMessage m in replay)
            {
                lock (_sendLock)
                {
                    if (m.Id <= _lastSentId) continue;
                    if (!_sink.TrySend(m)) return false;
                    _lastSentId = m.Id;
                }
                log.Write(_sink.ClientName, topicName, m.Id, "delivered (replay)");
            }
            while (true)
            {
                List<BrokerMessage> batch;
                lock (_sendLock)
                {
                    if (_buffered.Count == 0)
                    {
                        _replaying = false;
                        return true;
                    }
                    batch = new List<BrokerMessage>(_buffered);
                    _buffered.Clear();
                }
                foreach (BrokerMessage m in batch)
                {
                    lock (_sendLock)
                    {
                        if (m.Id <= _lastSentId) continue;
                        if (!_sink.TrySend(m)) return false;
                        _lastSentId = m.Id;
                    }
                    log.Write(_sink.ClientName, topicName, m.Id, "delivered (replay)");
                }
            }
        }

        public void Close() => _sink.Close();
    }

    private readonly string _dataDir;
    private readonly BrokerLog _log;
    private readonly Dictionary<string, TopicState> _topics = new(StringComparer.Ordinal);
    private readonly object _topicsLock = new();
    private readonly BlockingCollection<BrokerMessage> _queue = new();
    private readonly Thread _deliveryThread;

    public BrokerEngine(string dataDir, BrokerLog log)
    {
        _dataDir = dataDir;
        _log = log;
        Directory.CreateDirectory(_dataDir);
        LoadFromDisk();
        _deliveryThread = new Thread(DeliveryLoop) { IsBackground = true, Name = "delivery" };
        _deliveryThread.Start();
    }

    public BrokerMessage Publish(string topicName, string sender, string body)
    {
        BrokerMessage message;
        lock (_topicsLock)
        {
            TopicState topic = GetOrCreateTopic(topicName);
            long id = topic.LastId + 1;
            message = new BrokerMessage
            {
                Id = id,
                Topic = topicName,
                Sender = sender,
                Body = body,
                Time = DateTime.UtcNow
            };
            topic.Messages.Add(message);
            try
            {
                SaveTopic(topic);
            }
            catch
            {
                topic.Messages.RemoveAt(topic.Messages.Count - 1);
                throw;
            }
            topic.LastId = id;
            _queue.Add(message);
        }
        return message;
    }

    public object Subscribe(string topicName, ISubscriberSink sink, long? afterId)
    {
        SubscriptionEntry entry;
        List<BrokerMessage>? replay = null;

        lock (_topicsLock)
        {
            TopicState topic = GetOrCreateTopic(topicName);
            if (afterId.HasValue)
            {
                replay = topic.Messages.Where(m => m.Id > afterId.Value).ToList();
                entry = new SubscriptionEntry(sink, afterId.Value, replaying: replay.Count > 0);
            }
            else
            {
                entry = new SubscriptionEntry(sink, topic.LastId, replaying: false);
            }
            topic.Subscribers.Add(entry);
        }

        if (replay != null && replay.Count > 0)
        {
            if (!entry.SendReplayAndFlush(replay, _log, topicName))
            {
                Unsubscribe(topicName, entry);
                entry.Close();
                _log.Write(sink.ClientName, topicName, null, "replay failed (subscriber removed)");
            }
        }

        return entry;
    }

    public void Unsubscribe(string topicName, object handle)
    {
        if (handle is not SubscriptionEntry entry) return;
        lock (_topicsLock)
        {
            if (_topics.TryGetValue(topicName, out TopicState? topic))
                topic.Subscribers.Remove(entry);
        }
    }

    public List<TopicSummary> GetTopics()
    {
        lock (_topicsLock)
        {
            return _topics.Values
                .Where(t => t.Messages.Count > 0)
                .OrderBy(t => t.Name, StringComparer.Ordinal)
                .Select(t => new TopicSummary { Topic = t.Name, Size = t.Messages.Count })
                .ToList();
        }
    }

    private TopicState GetOrCreateTopic(string name)
    {
        if (!_topics.TryGetValue(name, out TopicState? topic))
        {
            topic = new TopicState(name);
            _topics[name] = topic;
        }
        return topic;
    }

    private void DeliveryLoop()
    {
        foreach (BrokerMessage message in _queue.GetConsumingEnumerable())
        {
            List<SubscriptionEntry> targets;
            lock (_topicsLock)
            {
                if (!_topics.TryGetValue(message.Topic, out TopicState? topic) || topic.Subscribers.Count == 0)
                    continue;
                targets = new List<SubscriptionEntry>(topic.Subscribers);
            }

            var dead = new List<SubscriptionEntry>();
            foreach (SubscriptionEntry entry in targets)
            {
                if (entry.DeliverLive(message))
                {
                    _log.Write(entry.ClientName, message.Topic, message.Id, "delivered");
                }
                else
                {
                    dead.Add(entry);
                    _log.Write(entry.ClientName, message.Topic, message.Id, "delivery failed (subscriber removed)");
                }
            }

            if (dead.Count > 0)
            {
                lock (_topicsLock)
                {
                    if (_topics.TryGetValue(message.Topic, out TopicState? topic))
                        foreach (SubscriptionEntry entry in dead)
                            topic.Subscribers.Remove(entry);
                }
                foreach (SubscriptionEntry entry in dead)
                    entry.Close();
            }
        }
    }

    private void LoadFromDisk()
    {
        foreach (string tmp in Directory.GetFiles(_dataDir, "*.tmp"))
        {
            try { File.Delete(tmp); } catch { }
        }

        foreach (string file in Directory.GetFiles(_dataDir, "*.json"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (!BrokerRules.IsValidTopic(name)) continue;

            string json = File.ReadAllText(file);
            List<BrokerMessage>? messages = JsonSerializer.Deserialize<List<BrokerMessage>>(json);
            if (messages == null) continue;

            var topic = new TopicState(name);
            messages.Sort((a, b) => a.Id.CompareTo(b.Id));
            topic.Messages.AddRange(messages);
            topic.LastId = messages.Count > 0 ? messages[^1].Id : 0;
            _topics[name] = topic;
            _log.Write("broker", name, topic.LastId, $"loaded {messages.Count} messages from disk");
        }
    }

    private void SaveTopic(TopicState topic)
    {
        string finalPath = Path.Combine(_dataDir, topic.Name + ".json");
        string tmpPath = finalPath + ".tmp";
        using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, topic.Messages);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmpPath, finalPath, overwrite: true);
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        lock (_topicsLock)
        {
            foreach (TopicState topic in _topics.Values)
            {
                foreach (SubscriptionEntry entry in topic.Subscribers)
                    entry.Close();
                topic.Subscribers.Clear();
            }
        }
        _deliveryThread.Join(3000);
        _queue.Dispose();
    }
}
