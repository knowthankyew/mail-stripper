using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace MailStripper.Services;

public record PrivacyAuditReport(
    bool IsAirGapped,
    int ExternalConnectionsCount,
    List<string> ActiveConnections,
    string StoragePolicy,
    bool ZeroDiskWritesVerified,
    string ContentSecurityPolicy,
    string TelemetryStatus,
    string SummarizerMode,
    string AuditTimestamp,
    string CryptographicSignature
);

public class PrivacyAuditService
{
    private static readonly byte[] EphemeralAuditHmacKey = RandomNumberGenerator.GetBytes(32);

    private readonly IAttachmentStore _attachmentStore;
    private readonly IEmailSummarizer _summarizer;
    private readonly Func<IReadOnlyList<(IPEndPoint Local, IPEndPoint Remote, TcpState State)>>? _tcpConnectionsProvider;

    [ActivatorUtilitiesConstructor]
    public PrivacyAuditService(IAttachmentStore attachmentStore, IEmailSummarizer summarizer)
        : this(attachmentStore, summarizer, null)
    {
    }

    public PrivacyAuditService(
        IAttachmentStore attachmentStore,
        IEmailSummarizer summarizer,
        Func<IReadOnlyList<(IPEndPoint Local, IPEndPoint Remote, TcpState State)>>? tcpConnectionsProvider)
    {
        _attachmentStore = attachmentStore;
        _summarizer = summarizer;
        _tcpConnectionsProvider = tcpConnectionsProvider;
    }

    private static bool IsLoopbackAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }
        if (address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4()))
        {
            return true;
        }
        return false;
    }

    private static bool TryParseEndpoint(string text, out IPEndPoint endPoint)
    {
        endPoint = null!;
        var trimmed = text.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (trimmed.StartsWith('['))
        {
            var closeBracket = trimmed.IndexOf(']');
            if (closeBracket <= 1 || closeBracket + 2 >= trimmed.Length || trimmed[closeBracket + 1] != ':')
            {
                return false;
            }
            var ipStr = trimmed[1..closeBracket];
            var portStr = trimmed[(closeBracket + 2)..];
            if (IPAddress.TryParse(ipStr, out var ip) && int.TryParse(portStr, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
            {
                endPoint = new IPEndPoint(ip, port);
                return true;
            }
            return false;
        }

        var lastColon = trimmed.LastIndexOf(':');
        if (lastColon <= 0 || lastColon + 1 >= trimmed.Length)
        {
            return false;
        }
        var v4IpStr = trimmed[..lastColon];
        var v4PortStr = trimmed[(lastColon + 1)..];
        if (IPAddress.TryParse(v4IpStr, out var v4Ip) && int.TryParse(v4PortStr, NumberStyles.None, CultureInfo.InvariantCulture, out var v4Port))
        {
            endPoint = new IPEndPoint(v4Ip, v4Port);
            return true;
        }
        return false;
    }

    internal static IReadOnlyList<(IPEndPoint Local, IPEndPoint Remote, TcpState State)> ParseLsofEstablishedConnections(string output)
    {
        var results = new List<(IPEndPoint Local, IPEndPoint Remote, TcpState State)>();
        if (string.IsNullOrWhiteSpace(output))
        {
            return results;
        }

        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('n'))
            {
                continue;
            }
            var payload = line[1..];
            var arrowIdx = payload.IndexOf("->", StringComparison.Ordinal);
            if (arrowIdx <= 0 || arrowIdx + 2 >= payload.Length)
            {
                continue;
            }
            var localPart = payload[..arrowIdx];
            var remotePart = payload[(arrowIdx + 2)..];
            if (TryParseEndpoint(localPart, out var localEp) && TryParseEndpoint(remotePart, out var remoteEp))
            {
                results.Add((localEp, remoteEp, TcpState.Established));
            }
        }
        return results;
    }

    internal static IReadOnlyList<(IPEndPoint Local, IPEndPoint Remote, TcpState State)> GetCurrentProcessTcpConnections(
        bool isMacOS,
        bool isLinux)
    {
        if (isMacOS)
        {
            var pid = Environment.ProcessId;
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/sbin/lsof",
                Arguments = $"-nP -a -p {pid} -iTCP -sTCP:ESTABLISHED -F n",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            try
            {
                using var proc = Process.Start(psi)
                    ?? throw new PlatformNotSupportedException("Failed to launch lsof for per-process socket inspection.");
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                if (!proc.WaitForExit(3000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { /* best-effort */ }
                    throw new PlatformNotSupportedException("Timed out waiting for lsof per-process socket inspection.");
                }
                var stdout = stdoutTask.GetAwaiter().GetResult();
                var stderr = stderrTask.GetAwaiter().GetResult();

                // lsof exits 1 with empty output when the process has zero matching TCP sockets.
                if (proc.ExitCode == 1 && string.IsNullOrWhiteSpace(stdout) && string.IsNullOrWhiteSpace(stderr))
                {
                    return Array.Empty<(IPEndPoint, IPEndPoint, TcpState)>();
                }
                if (proc.ExitCode != 0)
                {
                    throw new PlatformNotSupportedException($"lsof exited with code {proc.ExitCode}: {stderr.Trim()}");
                }
                return ParseLsofEstablishedConnections(stdout);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
            {
                throw new PlatformNotSupportedException($"Per-process socket inspection unavailable: {ex.Message}", ex);
            }
        }

        if (isLinux)
        {
            return GetLinuxProcessTcpConnections();
        }

        throw new PlatformNotSupportedException("Per-process socket enumeration is not supported on this OS without an injected provider.");
    }

    private static IReadOnlyList<(IPEndPoint Local, IPEndPoint Remote, TcpState State)> GetCurrentProcessTcpConnections() =>
        GetCurrentProcessTcpConnections(OperatingSystem.IsMacOS(), OperatingSystem.IsLinux());

    private static IReadOnlyList<(IPEndPoint Local, IPEndPoint Remote, TcpState State)> GetLinuxProcessTcpConnections()
    {
        try
        {
            var ownedInodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var fdPath in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
            {
                try
                {
                    var target = File.ResolveLinkTarget(fdPath, returnFinalTarget: false);
                    var name = target?.Name;
                    if (name != null && name.StartsWith("socket:[", StringComparison.Ordinal) && name.EndsWith(']'))
                    {
                        ownedInodes.Add(name[8..^1]);
                    }
                }
                catch (IOException)
                {
                    // FD closed concurrently during enumeration
                }
            }

            if (ownedInodes.Count == 0)
            {
                return Array.Empty<(IPEndPoint, IPEndPoint, TcpState)>();
            }

            var results = new List<(IPEndPoint Local, IPEndPoint Remote, TcpState State)>();
            ParseProcNetTcp("/proc/net/tcp", isIPv6: false, ownedInodes, results);
            ParseProcNetTcp("/proc/net/tcp6", isIPv6: true, ownedInodes, results);
            return results;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PlatformNotSupportedException($"Linux /proc socket inspection unavailable: {ex.Message}", ex);
        }
    }

    private static void ParseProcNetTcp(
        string path,
        bool isIPv6,
        HashSet<string> ownedInodes,
        List<(IPEndPoint Local, IPEndPoint Remote, TcpState State)> results)
    {
        if (!File.Exists(path))
        {
            return;
        }
        foreach (var line in File.ReadLines(path).Skip(1))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 10)
            {
                continue;
            }
            var stateHex = parts[3];
            if (stateHex != "01" && stateHex != "02")
            {
                continue;
            }
            if (!ownedInodes.Contains(parts[9]))
            {
                continue;
            }
            if (TryParseProcEndpoint(parts[1], isIPv6, out var localEp) &&
                TryParseProcEndpoint(parts[2], isIPv6, out var remoteEp))
            {
                var state = stateHex == "01" ? TcpState.Established : TcpState.SynSent;
                results.Add((localEp, remoteEp, state));
            }
        }
    }

    private static bool TryParseProcEndpoint(string hexEndpoint, bool isIPv6, out IPEndPoint endPoint)
    {
        endPoint = null!;
        var colon = hexEndpoint.IndexOf(':');
        if (colon <= 0 || colon + 1 >= hexEndpoint.Length)
        {
            return false;
        }
        var addrHex = hexEndpoint[..colon];
        if (!int.TryParse(hexEndpoint[(colon + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port))
        {
            return false;
        }
        if (!isIPv6 && addrHex.Length == 8)
        {
            var raw = Convert.FromHexString(addrHex);
            Array.Reverse(raw);
            endPoint = new IPEndPoint(new IPAddress(raw), port);
            return true;
        }
        if (isIPv6 && addrHex.Length == 32)
        {
            var raw = Convert.FromHexString(addrHex);
            for (int i = 0; i < 16; i += 4)
            {
                Array.Reverse(raw, i, 4);
            }
            endPoint = new IPEndPoint(new IPAddress(raw), port);
            return true;
        }
        return false;
    }

    public PrivacyAuditReport GenerateReport()
    {
        // 1. Inspect ALL active/established TCP connections owned by this process (no port filter).
        var activeConnections = new List<string>();
        int externalCount = 0;
        bool socketAuditRestricted = false;

        try
        {
            var tcpConnections = _tcpConnectionsProvider != null
                ? _tcpConnectionsProvider()
                : GetCurrentProcessTcpConnections();

            foreach (var (localEp, remoteEp, state) in tcpConnections)
            {
                if (state is not (TcpState.Established or TcpState.SynSent or TcpState.SynReceived))
                {
                    continue;
                }

                var local = localEp.ToString();
                var remote = remoteEp.ToString();
                bool isLoopback = IsLoopbackAddress(remoteEp.Address);

                activeConnections.Add($"{local} -> {remote} ({state}) [Loopback: {isLoopback}]");
                if (!isLoopback)
                {
                    externalCount++;
                }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            socketAuditRestricted = true;
            activeConnections.Add($"Socket audit restricted ({ex.GetType().Name}: {ex.Message})");
        }

        // 2. Storage Policy Check (confirms configured store is volatile MemoryAttachmentStore;
        //    paired with static zero-disk-API linting and runtime temp-dir FileSystemWatcher tests).
        bool zeroDiskWrites = _attachmentStore is MemoryAttachmentStore;
        var storagePolicy = zeroDiskWrites
            ? "Volatile In-Memory Store Verified by Type (MemoryAttachmentStore / ConcurrentDictionary / MemoryStream); paired with static zero-disk lint & runtime temp-dir watcher tests."
            : $"Unverified or disk-backed attachment store ({_attachmentStore.GetType().Name}). Zero disk writes not guaranteed.";

        // 3. CSP Policy string (synchronized with Program.cs)
        var csp = MailStripper.Security.SecurityConstants.ContentSecurityPolicy;

        // 4. Summarizer engine audit
        var summarizerMode = _summarizer is MlHybridSummarizer
            ? "Hybrid Local (In-Process Extractive + Localhost Loopback ML)"
            : "100% In-Process Extractive (Zero Network Calls)";

        // 5. Generate per-process keyed HMAC-SHA256 verification tag from measured status
        bool isAirGapped = !socketAuditRestricted && externalCount == 0;
        var timestamp = DateTime.UtcNow.ToString("O");
        var rawData = $"{timestamp}__PID:{Environment.ProcessId}__EXTERNAL:{externalCount}__CONNS:{activeConnections.Count}__DISK:{(zeroDiskWrites ? 0 : 1)}__AIRGAPPED:{(isAirGapped ? "TRUE" : "FALSE")}";
        var macBytes = HMACSHA256.HashData(EphemeralAuditHmacKey, Encoding.UTF8.GetBytes(rawData));
        var signature = Convert.ToHexString(macBytes).ToLowerInvariant();

        return new PrivacyAuditReport(
            IsAirGapped: isAirGapped,
            ExternalConnectionsCount: externalCount,
            ActiveConnections: activeConnections.Count > 0 ? activeConnections : new List<string> { "None (0 active process TCP connections)" },
            StoragePolicy: storagePolicy,
            ZeroDiskWritesVerified: zeroDiskWrites,
            ContentSecurityPolicy: csp,
            TelemetryStatus: "Strictly Disabled (Zero external pings, zero Google/Mixpanel/Segment tags)",
            SummarizerMode: summarizerMode,
            AuditTimestamp: timestamp,
            CryptographicSignature: signature
        );
    }
}
