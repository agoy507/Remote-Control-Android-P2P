using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using MultideviceRemote.Model;
using MultideviceRemote.Network;
using SIPSorcery.Net;
using SIPSorcery.Sys;

namespace MultideviceRemote.WebRtc;

/// <summary>
/// Helper konfigurasi ICE untuk SIPSorcery 8.0.23 agar andal di jaringan NAT/CGNAT (4G+/Wi-Fi/VPN):
///  1. Memprioritaskan TURN UDP dan mengecualikan TURN TCP bila TURN UDP tersedia, sehingga SIPSorcery
///     tidak mengikat ICE ke server TCP lalu mengiklankan port TCP ephemeral sebagai kandidat srflx UDP.
///  2. Melakukan pre-resolve hostname STUN/TURN ke alamat IPv4 eksplisit (dengan cache TTL 5 menit)
///     untuk menghindari race condition DNS timeout 3 detik di SIPSorcery IceServerResolver.
///  3. Mengonfigurasi binding IPv4 dual-interface (LAN + VPN/Tailscale) yang konsisten dengan port UDP RTP.
/// </summary>
public static class IceServerHelper
{
    private const long DnsCacheTtlMs = 300_000L;
    private const int DnsTimeoutMs = 2_000;
    private const int SioUdpConnReset = -1744830452; // SIO_UDP_CONNRESET (0x9800000C)

    private static readonly Regex IceUriRegex = new(
        @"^(?<scheme>stuns?|turns?):(?<host>[^:?/\[\]]+)(?<rest>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, (string Ip, long ExpiresTick)> DnsCache =
        new(StringComparer.OrdinalIgnoreCase);

    public static async Task<List<RTCIceServer>> BuildSipSorceryIceServersAsync(
        EphemeralIceConfig? iceConfig,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        var turnUdp = new List<(string Url, string? Username, string? Credential)>();
        var turnTcp = new List<(string Url, string? Username, string? Credential)>();
        var stun = new List<(string Url, string? Username, string? Credential)>();

        if (iceConfig != null && iceConfig.IceServers.Count > 0)
        {
            foreach (var entry in iceConfig.IceServers)
            {
                var username = string.IsNullOrEmpty(entry.Username) ? null : entry.Username;
                var credential = string.IsNullOrEmpty(entry.Credential) ? null : entry.Credential;

                foreach (var rawUrl in entry.Urls)
                {
                    var url = rawUrl?.Trim();
                    if (string.IsNullOrEmpty(url)) continue;

                    if (url.StartsWith("turn:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (url.Contains("transport=tcp", StringComparison.OrdinalIgnoreCase))
                        {
                            turnTcp.Add((url, username, credential));
                        }
                        else
                        {
                            turnUdp.Add((url, username, credential));
                        }
                    }
                    else if (url.StartsWith("stun:", StringComparison.OrdinalIgnoreCase))
                    {
                        stun.Add((url, null, null));
                    }
                }
            }
        }

        var selected = new List<(string Url, string? Username, string? Credential)>();
        if (turnUdp.Count > 0)
        {
            // Sengaja tidak menyertakan turnTcp bila turnUdp tersedia agar SIPSorcery
            // tidak memilih TURN TCP secara acak dan meracuni kandidat srflx UDP.
            selected.AddRange(turnUdp);
            selected.AddRange(stun);
        }
        else if (turnTcp.Count > 0)
        {
            selected.AddRange(turnTcp);
            selected.AddRange(stun);
        }
        else if (stun.Count > 0)
        {
            selected.AddRange(stun);
        }
        else
        {
            selected.Add(("stun:stun.l.google.com:19302", null, null));
        }

        var servers = new List<RTCIceServer>(selected.Count);
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in selected)
        {
            var resolvedUrl = await TryResolveUrlHostToIpv4Async(item.Url, logger, ct).ConfigureAwait(false);
            if (!seenUrls.Add(resolvedUrl)) continue;

            servers.Add(new RTCIceServer
            {
                urls = resolvedUrl,
                username = item.Username,
                credential = item.Credential
            });
        }

        if (servers.Count == 0)
        {
            servers.Add(new RTCIceServer { urls = "stun:stun.l.google.com:19302" });
        }

        return servers;
    }

    public static RTCConfiguration CreateSipSorceryConfiguration(List<RTCIceServer> iceServers)
    {
        return new RTCConfiguration
        {
            iceServers = iceServers,
            X_BindAddress = IPAddress.Any,
            X_ICEIncludeAllInterfaceAddresses = true
        };
    }

    public static RTCPeerConnection CreateSipSorceryPeerConnection(
        List<RTCIceServer> iceServers,
        ILogger? logger = null)
    {
        var config = CreateSipSorceryConfiguration(iceServers);
        // Shuffled PortRange mencegah Windows memakai ulang port UDP yang baru ditutup
        // (menghindari coturn 437 Allocation Mismatch saat retry cepat).
        var portRange = new PortRange(49152, 65000, shuffle: true);
        var pc = new RTCPeerConnection(config, portRange: portRange);
        DisableUdpConnReset(pc, logger);
        return pc;
    }

    /// <summary>
    /// Menonaktifkan SIO_UDP_CONNRESET pada soket UDP SIPSorcery di Windows agar ICMP Port Unreachable
    /// (WSAECONNRESET 10054, misalnya saat memeriksa kandidat port 9) tidak menutup loop UdpReceiver.
    /// </summary>
    public static void DisableUdpConnReset(RTCPeerConnection pc, ILogger? logger = null)
    {
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            var rtpChannel = pc.GetRtpChannel();
            if (rtpChannel?.RtpSocket != null)
            {
                rtpChannel.RtpSocket.IOControl((IOControlCode)SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Gagal menonaktifkan SIO_UDP_CONNRESET pada soket UDP SIPSorcery.");
        }
    }

    /// <summary>
    /// Menyaring kandidat ICE jarak jauh sebelum diteruskan ke SIPSorcery agar kandidat non-UDP
    /// atau port 0/9 (RFC 5245 TCP active / discard port) tidak memicu pengecekan UDP sia-sia.
    /// </summary>
    public static bool ShouldAcceptRemoteIceCandidate(string? candidateSdp, out string? skipReason)
    {
        if (string.IsNullOrWhiteSpace(candidateSdp))
        {
            skipReason = "empty";
            return false;
        }

        try
        {
            var parsed = RTCIceCandidate.Parse(candidateSdp);
            if (parsed.protocol != RTCIceProtocol.udp)
            {
                skipReason = $"non-udp ({parsed.protocol})";
                return false;
            }

            if (parsed.port <= 0 || parsed.port == 9)
            {
                skipReason = $"invalid/discard port ({parsed.port})";
                return false;
            }

            skipReason = null;
            return true;
        }
        catch
        {
            skipReason = null;
            return true;
        }
    }

    private static async Task<string> TryResolveUrlHostToIpv4Async(
        string url,
        ILogger? logger,
        CancellationToken ct)
    {
        var match = IceUriRegex.Match(url);
        if (!match.Success) return url;

        var scheme = match.Groups["scheme"].Value;
        var host = match.Groups["host"].Value;
        var rest = match.Groups["rest"].Value;

        if (IPAddress.TryParse(host, out _))
        {
            return url;
        }

        long now = Environment.TickCount64;
        if (DnsCache.TryGetValue(host, out var cached) && now < cached.ExpiresTick)
        {
            return $"{scheme}:{cached.Ip}{rest}";
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DnsTimeoutMs);

            var addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, timeoutCts.Token)
                .ConfigureAwait(false);
            var ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (ipv4 != null)
            {
                var ipStr = ipv4.ToString();
                DnsCache[host] = (ipStr, Environment.TickCount64 + DnsCacheTtlMs);
                return $"{scheme}:{ipStr}{rest}";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Gagal pre-resolve DNS IPv4 untuk ICE URL {Url}, memakai URL asli.", url);
        }

        return url;
    }
}
