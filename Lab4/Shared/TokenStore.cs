namespace MessageBroker;

public enum AuthStatus
{
    Ok,
    Unauthorized,
    Forbidden
}

public readonly record struct AuthResult(AuthStatus Status, string? Publisher);

public sealed class TokenStore
{
    private sealed record TokenEntry(string Publisher, HashSet<string> Topics, bool AllTopics);

    private readonly Dictionary<string, TokenEntry> _tokens = new(StringComparer.Ordinal);
    public bool Enabled { get; }

    public TokenStore(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Enabled = false;
            return;
        }
        if (!File.Exists(path))
            throw new FileNotFoundException($"Token file not found: {path}", path);

        Enabled = true;
        foreach (string rawLine in File.ReadAllLines(path))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
                throw new FormatException($"Invalid token line (expected: <token> <publisher> <topics>): {line}");

            string token = parts[0];
            string publisher = parts[1];
            string[] topics = parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            bool allTopics = topics.Contains("*", StringComparer.Ordinal);
            _tokens[token] = new TokenEntry(publisher, new HashSet<string>(topics, StringComparer.Ordinal), allTopics);
        }
    }

    public AuthResult Authorize(string? authorizationHeader, string topic)
    {
        if (!Enabled)
            return new AuthResult(AuthStatus.Ok, null);

        if (string.IsNullOrWhiteSpace(authorizationHeader))
            return new AuthResult(AuthStatus.Unauthorized, null);

        const string prefix = "Bearer ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return new AuthResult(AuthStatus.Unauthorized, null);

        string token = authorizationHeader[prefix.Length..].Trim();
        if (token.Length == 0 || !_tokens.TryGetValue(token, out TokenEntry? entry))
            return new AuthResult(AuthStatus.Unauthorized, null);

        if (!entry.AllTopics && !entry.Topics.Contains(topic))
            return new AuthResult(AuthStatus.Forbidden, entry.Publisher);

        return new AuthResult(AuthStatus.Ok, entry.Publisher);
    }
}
