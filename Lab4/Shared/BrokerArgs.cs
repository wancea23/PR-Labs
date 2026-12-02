namespace MessageBroker;

public sealed record BrokerOptions(int Port, string DataDir, string? TokensFile);

public static class BrokerArgs
{
    public static BrokerOptions? Parse(string[] args, int defaultPort, string defaultDataDir, string programName)
    {
        int port = defaultPort;
        string dataDir = defaultDataDir;
        string? tokensFile = null;
        bool portSet = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--help" || a == "-h")
            {
                PrintUsage(programName, defaultPort, defaultDataDir);
                return null;
            }
            if (a == "--data")
            {
                if (++i >= args.Length) { PrintUsage(programName, defaultPort, defaultDataDir); return null; }
                dataDir = args[i];
            }
            else if (a == "--tokens")
            {
                if (++i >= args.Length) { PrintUsage(programName, defaultPort, defaultDataDir); return null; }
                tokensFile = args[i];
            }
            else if (!portSet && int.TryParse(a, out int parsed) && parsed >= 1 && parsed <= 65535)
            {
                port = parsed;
                portSet = true;
            }
            else
            {
                Console.Error.WriteLine($"unknown or invalid argument: {a}");
                PrintUsage(programName, defaultPort, defaultDataDir);
                return null;
            }
        }
        return new BrokerOptions(port, dataDir, tokensFile);
    }

    private static void PrintUsage(string programName, int defaultPort, string defaultDataDir)
    {
        Console.Error.WriteLine($"usage: {programName} [port] [--data <dir>] [--tokens <file>]");
        Console.Error.WriteLine($"  default port: {defaultPort}, default data dir: {defaultDataDir}");
    }
}
