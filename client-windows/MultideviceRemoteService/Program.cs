using MultideviceRemote.Host;

namespace MultideviceRemoteService;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("MultideviceRemoteService [--service | --desktop-agent --session <id> | --install-service | --uninstall-service]");
            return 1;
        }

        string mode = args[0].Trim().ToLowerInvariant();
        switch (mode)
        {
            case "--service":
                return WindowsServiceHost.RunService();

            case "--desktop-agent":
                uint sessionId = ParseSessionId(args);
                using (var server = new DesktopAgentServer(sessionId))
                {
                    server.Start();
                    using var exitEvent = new ManualResetEventSlim(false);
                    Console.CancelKeyPress += (_, e) =>
                    {
                        e.Cancel = true;
                        exitEvent.Set();
                    };
                    AppDomain.CurrentDomain.ProcessExit += (_, _) => exitEvent.Set();
                    exitEvent.Wait();
                    server.Stop();
                }
                return 0;

            case "--install-service":
                return WindowsServiceHost.InstallAndStartService();

            case "--uninstall-service":
                return WindowsServiceHost.UninstallService();

            case "--status":
                Console.WriteLine(HostServiceControl.GetServiceState().ToString());
                return 0;

            default:
                Console.Error.WriteLine($"Unknown argument: {args[0]}");
                return 1;
        }
    }

    private static uint ParseSessionId(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--session", StringComparison.OrdinalIgnoreCase) &&
                uint.TryParse(args[i + 1], out uint parsed))
            {
                return parsed;
            }
        }
        return (uint)System.Diagnostics.Process.GetCurrentProcess().SessionId;
    }
}
