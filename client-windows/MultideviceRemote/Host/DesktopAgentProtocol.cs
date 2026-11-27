using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace MultideviceRemote.Host;

/// <summary>
/// Protokol Named Pipe antara UI/WebRTC Host dan MultideviceRemoteService (SYSTEM desktop agent),
/// serta helper status &amp; aktivasi Windows Service.
/// </summary>
internal static class DesktopAgentProtocol
{
    public const string ServiceName = "MultideviceRemoteService";
    public const string ServiceDisplayName = "Multidevice Remote Host Service";
    public const string DefaultInputPipeName = "MultideviceRemote_InputPipe";
    public const string DefaultCapturePipeName = "MultideviceRemote_CapturePipe";

    public const byte InputKindPacket = 1;
    public const byte InputKindReleaseHeld = 2;

    public const byte CaptureCmdConfig = 1;
    public const byte CaptureCmdStop = 2;
    public const byte CaptureCmdRequestFrame = 3;
    public const byte CaptureCmdRequestFrameNoCursor = 4;

    public const byte CaptureMsgFrameI420 = 1;
    public const byte CaptureMsgBlocked = 2;
    public const byte CaptureMsgFrameUnchanged = 3;

    public const byte FrameFlagDesktopSwitched = 0x01;

    private const int MaxFrameBytes = 16 * 1024 * 1024;
    private const int MaxPacketBytes = 1 * 1024 * 1024;

    public static void WriteInputMessage(Stream stream, byte kind, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[5];
        header[0] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(header[1..], payload.Length);
        stream.Write(header);
        if (!payload.IsEmpty)
        {
            stream.Write(payload);
        }
        stream.Flush();
    }

    public static bool TryReadInputMessage(Stream stream, out byte kind, out byte[] payload)
    {
        kind = 0;
        payload = Array.Empty<byte>();
        Span<byte> header = stackalloc byte[5];
        if (!ReadExactlySafe(stream, header)) return false;

        kind = header[0];
        int len = BinaryPrimitives.ReadInt32LittleEndian(header[1..]);
        if (len < 0 || len > MaxPacketBytes) return false;

        if (len > 0)
        {
            payload = new byte[len];
            if (!ReadExactlySafe(stream, payload)) return false;
        }
        return true;
    }

    public static void WriteCaptureCommand(Stream stream, byte cmd, int maxLongEdge, int fps)
    {
        Span<byte> buf = stackalloc byte[9];
        buf[0] = cmd;
        BinaryPrimitives.WriteInt32LittleEndian(buf[1..5], maxLongEdge);
        BinaryPrimitives.WriteInt32LittleEndian(buf[5..9], fps);
        stream.Write(buf);
        stream.Flush();
    }

    public static bool TryReadCaptureCommand(Stream stream, out byte cmd, out int maxLongEdge, out int fps)
    {
        cmd = 0;
        maxLongEdge = 1920;
        fps = 24;
        Span<byte> buf = stackalloc byte[9];
        if (!ReadExactlySafe(stream, buf)) return false;

        cmd = buf[0];
        maxLongEdge = BinaryPrimitives.ReadInt32LittleEndian(buf[1..5]);
        fps = BinaryPrimitives.ReadInt32LittleEndian(buf[5..9]);
        return true;
    }

    public static void WriteCaptureFrame(
        Stream stream,
        byte msgType,
        byte flags,
        int width,
        int height,
        int errorCode,
        ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[18];
        header[0] = msgType;
        header[1] = flags;
        BinaryPrimitives.WriteInt32LittleEndian(header[2..6], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[6..10], height);
        BinaryPrimitives.WriteInt32LittleEndian(header[10..14], errorCode);
        BinaryPrimitives.WriteInt32LittleEndian(header[14..18], payload.Length);
        stream.Write(header);
        if (!payload.IsEmpty)
        {
            stream.Write(payload);
        }
        stream.Flush();
    }

    public static bool TryReadCaptureFrame(
        Stream stream,
        ref byte[] reuseBuffer,
        out byte msgType,
        out byte flags,
        out int width,
        out int height,
        out int errorCode,
        out int payloadLen)
    {
        msgType = 0;
        flags = 0;
        width = 0;
        height = 0;
        errorCode = 0;
        payloadLen = 0;

        Span<byte> header = stackalloc byte[18];
        if (!ReadExactlySafe(stream, header)) return false;

        msgType = header[0];
        flags = header[1];
        width = BinaryPrimitives.ReadInt32LittleEndian(header[2..6]);
        height = BinaryPrimitives.ReadInt32LittleEndian(header[6..10]);
        errorCode = BinaryPrimitives.ReadInt32LittleEndian(header[10..14]);
        payloadLen = BinaryPrimitives.ReadInt32LittleEndian(header[14..18]);

        if (payloadLen < 0 || payloadLen > MaxFrameBytes) return false;
        if (payloadLen == 0) return true;

        if (reuseBuffer.Length < payloadLen)
        {
            reuseBuffer = new byte[payloadLen];
        }
        return ReadExactlySafe(stream, reuseBuffer.AsSpan(0, payloadLen));
    }

    public static bool ReadExactlySafe(Stream stream, Span<byte> destination)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = stream.Read(destination[total..]);
            if (read <= 0) return false;
            total += read;
        }
        return true;
    }

    public static NamedPipeClientStream? TryConnectPipe(string pipeName, int timeoutMs = 150)
    {
        try
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(timeoutMs);
            return pipe;
        }
        catch
        {
            return null;
        }
    }
}

internal enum HostServiceState
{
    NotInstalled,
    Stopped,
    Running
}

internal static class HostServiceControl
{
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_RUNNING = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    public static string ServiceExePath => Path.Combine(AppContext.BaseDirectory, "MultideviceRemoteService.exe");

    public static bool HasServiceBinary => File.Exists(ServiceExePath);

    public static HostServiceState GetServiceState()
    {
        if (!OperatingSystem.IsWindows()) return HostServiceState.NotInstalled;

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return HostServiceState.NotInstalled;

        try
        {
            IntPtr svc = OpenServiceW(scm, DesktopAgentProtocol.ServiceName, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero)
            {
                return HostServiceState.NotInstalled;
            }

            try
            {
                if (QueryServiceStatus(svc, out var status) && status.dwCurrentState == SERVICE_RUNNING)
                {
                    return HostServiceState.Running;
                }
                return HostServiceState.Stopped;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static async Task<(bool Ok, string Message)> RunElevatedServiceActionAsync(bool install)
    {
        var exe = ServiceExePath;
        if (!File.Exists(exe))
        {
            return (false, $"File {Path.GetFileName(exe)} tidak ditemukan di folder aplikasi.");
        }

        string arg = install ? "--install-service" : "--uninstall-service";
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arg,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (proc == null)
            {
                return (false, "Gagal memulai proses elevasi service.");
            }

            await proc.WaitForExitAsync();
            if (proc.ExitCode == 0)
            {
                return (true, install
                    ? "Service kontrol Lock Screen & UAC berhasil diaktifkan."
                    : "Service kontrol Lock Screen & UAC dinonaktifkan.");
            }

            return (false, $"Proses service selesai dengan kode keluar {proc.ExitCode}.");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "Permintaan izin Administrator (UAC) dibatalkan oleh pengguna.");
        }
        catch (Exception ex)
        {
            return (false, $"Gagal menjalankan aksi service: {ex.Message}");
        }
    }
}
