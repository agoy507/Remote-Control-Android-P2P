using System.Net.Sockets;
using Microsoft.UI.Xaml;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MultideviceRemote.Diagnostics;

namespace MultideviceRemote;

public partial class App : Application
{
    public static ILoggerFactory LoggerFactory { get; private set; } = NullLoggerFactory.Instance;
    public static MainWindow? MainWindow { get; private set; }

    public App()
    {
        UnhandledException += (_, e) => LogCrash("WinUI.UnhandledException", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogCrash("AppDomain.UnhandledException", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            e.SetObserved();
            // SocketException (995 OperationAborted) adalah kondisi normal saat SIPSorcery menutup soket UDP/RTP
            if (e.Exception.InnerExceptions.All(ex => ex is SocketException { SocketErrorCode: SocketError.OperationAborted } or OperationCanceledException))
                return;
            LogCrash("TaskScheduler.UnobservedTaskException", e.Exception);
        };

        LoggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
        {
            builder.AddConsole();
            builder.AddProvider(new SessionFileLoggerProvider());
            builder.SetMinimumLevel(LogLevel.Debug);
        });
        SIPSorcery.LogFactory.Set(LoggerFactory);

        InitializeComponent();
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MultideviceRemote");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "crash.log");
            var entry = $"[{DateTimeOffset.Now:O}] [{source}] {ex?.Message}{Environment.NewLine}{ex}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
            File.AppendAllText(logPath, entry);
        }
        catch
        {
            // Ignore logging errors during crash handling.
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        MainWindow = new MainWindow();
        MainWindow.Activate();
    }
}
