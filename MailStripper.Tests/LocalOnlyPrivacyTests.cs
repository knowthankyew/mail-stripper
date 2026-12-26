using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MailStripper.Models;
using MailStripper.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MailStripper.Tests;

[CollectionDefinition("TempDirExclusive", DisableParallelization = true)]
public sealed class TempDirExclusiveCollection { }

[Collection("TempDirExclusive")]
public class LocalOnlyPrivacyTests
{
    private sealed class NonVolatileTestAttachmentStore : IAttachmentStore
    {
        public void Store(string sessionId, IEnumerable<AttachmentData> attachments) { }
        public AttachmentData? GetAttachment(string sessionId, int index) => null;
        public AttachmentData? GetAttachmentById(string sessionId, string attachmentId) => null;
        public byte[]? CreateZipArchive(string sessionId, string emailSubject) => null;
        public bool HasAttachments(string sessionId) => false;
    }

    [Fact]
    public void PrivacyAudit_VerifiesAirGappedAndZeroDiskWrites()
    {
        using var store = new MemoryAttachmentStore();
        var summarizer = new ExtractiveEmailSummarizer();

        // 1. Positive control: MemoryAttachmentStore + loopback-only sockets on port 5001
        var loopbackAudit = new PrivacyAuditService(
            store,
            summarizer,
            () => new[]
            {
                (new IPEndPoint(IPAddress.Loopback, 5001), new IPEndPoint(IPAddress.Loopback, 54321), TcpState.Established)
            });

        var report = loopbackAudit.GenerateReport();

        Assert.NotNull(report);
        Assert.True(report.IsAirGapped);
        Assert.Equal(0, report.ExternalConnectionsCount);
        Assert.True(report.ZeroDiskWritesVerified);
        Assert.Contains("default-src 'self'", report.ContentSecurityPolicy);
        Assert.Contains("Zero external pings", report.TelemetryStatus);
        Assert.NotEmpty(report.CryptographicSignature);

        // 2. Negative control: external remote connection on port 5001 must fail air-gap claim
        var externalAudit = new PrivacyAuditService(
            store,
            summarizer,
            () => new[]
            {
                (new IPEndPoint(IPAddress.Loopback, 5001), new IPEndPoint(IPAddress.Parse("93.184.216.34"), 443), TcpState.Established)
            });

        var externalReport = externalAudit.GenerateReport();
        Assert.False(externalReport.IsAirGapped);
        Assert.Equal(1, externalReport.ExternalConnectionsCount);

        // 2b. Negative control: outbound HTTPS connection on an arbitrary ephemeral port (NOT 5001/8000) MUST fail air-gap claim
        var ephemeralExternalAudit = new PrivacyAuditService(
            store,
            summarizer,
            () => new[]
            {
                (new IPEndPoint(IPAddress.Loopback, 54321), new IPEndPoint(IPAddress.Parse("93.184.216.34"), 443), TcpState.Established)
            });

        var ephemeralExternalReport = ephemeralExternalAudit.GenerateReport();
        Assert.False(ephemeralExternalReport.IsAirGapped);
        Assert.Equal(1, ephemeralExternalReport.ExternalConnectionsCount);

        // 2c. Parser coverage: macOS lsof -F n output parsing for IPv4/IPv6 loopback and external port 443
        var parsedLsof = PrivacyAuditService.ParseLsofEstablishedConnections(
            "p12345\n" +
            "n127.0.0.1:5001->127.0.0.1:54321\n" +
            "n[::1]:5001->[::1]:54322\n" +
            "n10.0.0.5:51234->93.184.216.34:443\n");
        Assert.Equal(3, parsedLsof.Count);
        Assert.True(IPAddress.IsLoopback(parsedLsof[0].Remote.Address));
        Assert.True(IPAddress.IsLoopback(parsedLsof[1].Remote.Address));
        Assert.Equal(IPAddress.Parse("93.184.216.34"), parsedLsof[2].Remote.Address);
        Assert.Equal(443, parsedLsof[2].Remote.Port);

        // 2d. Live default per-process socket probe executes and returns a 64-char hex HMAC signature
        var liveReport = new PrivacyAuditService(store, summarizer).GenerateReport();
        Assert.NotNull(liveReport);
        Assert.Equal(64, liveReport.CryptographicSignature.Length);
        Assert.Matches("^[0-9a-f]{64}$", liveReport.CryptographicSignature);
        Assert.NotEqual(report.CryptographicSignature, liveReport.CryptographicSignature);

        // 2e. Live integration check: real default probe (lsof on macOS / /proc on Linux) observes a real loopback TCP socket owned by this process
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            var ephemeralPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var client = new TcpClient();
            var acceptTask = listener.AcceptTcpClientAsync();
            client.Connect(IPAddress.Loopback, ephemeralPort);
            using var accepted = acceptTask.GetAwaiter().GetResult();

            var liveConnectedReport = new PrivacyAuditService(store, summarizer).GenerateReport();
            Assert.True(liveConnectedReport.IsAirGapped);
            Assert.Equal(0, liveConnectedReport.ExternalConnectionsCount);
            Assert.Contains(
                liveConnectedReport.ActiveConnections,
                c => c.Contains($":{ephemeralPort}", StringComparison.Ordinal));
        }

        // 2f. Unsupported OS path must fail closed (IsAirGapped = false)
        var unsupportedOsAudit = new PrivacyAuditService(
            store,
            summarizer,
            () => PrivacyAuditService.GetCurrentProcessTcpConnections(isMacOS: false, isLinux: false));
        var unsupportedOsReport = unsupportedOsAudit.GenerateReport();
        Assert.False(unsupportedOsReport.IsAirGapped);

        // 3. Negative control: non-MemoryAttachmentStore must NOT report ZeroDiskWritesVerified = true
        var diskAudit = new PrivacyAuditService(
            new NonVolatileTestAttachmentStore(),
            summarizer,
            () => Array.Empty<(IPEndPoint, IPEndPoint, TcpState)>());

        var diskReport = diskAudit.GenerateReport();
        Assert.False(diskReport.ZeroDiskWritesVerified);
        Assert.Contains("not guaranteed", diskReport.StoragePolicy, StringComparison.OrdinalIgnoreCase);

        // 4. Negative control: OS socket inspection failure must fail closed (IsAirGapped = false)
        var restrictedAudit = new PrivacyAuditService(
            store,
            summarizer,
            () => throw new PlatformNotSupportedException("Simulated socket probe restriction"));

        var restrictedReport = restrictedAudit.GenerateReport();
        Assert.False(restrictedReport.IsAirGapped);

        // 5. Negative control: unexpected exceptions must NOT be swallowed
        var unexpectedAudit = new PrivacyAuditService(
            store,
            summarizer,
            () => throw new InvalidOperationException("Unexpected telemetry probe fault"));

        Assert.Throws<InvalidOperationException>(() => unexpectedAudit.GenerateReport());
    }

    // Runs inside the non-parallel TempDirExclusive collection to avoid racing other xUnit test classes
    // writing to the global temp directory. Scope is specifically the OS temp directory during parse + zip.
    [Fact(DisplayName = "ProcessingEmail_NeverWritesToGlobalTempDir")]
    public async Task ProcessingEmail_NeverWritesToTempDisk()
    {
        var tempDir = Path.GetFullPath(Path.GetTempPath());
        var initialEntries = Directory.GetFileSystemEntries(tempDir, "*", SearchOption.TopDirectoryOnly)
            .ToHashSet(StringComparer.Ordinal);
        var fsEvents = new ConcurrentBag<string>();

        using var watcher = new FileSystemWatcher(tempDir)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
            EnableRaisingEvents = true
        };
        watcher.Created += (_, e) => fsEvents.Add($"Created:{e.FullPath}");
        watcher.Renamed += (_, e) => fsEvents.Add($"Renamed:{e.FullPath}");

        using var store = new MemoryAttachmentStore();
        var summarizer = new ExtractiveEmailSummarizer();
        var parser = new MimeKitEmailParser(summarizer, store, NullLogger<MimeKitEmailParser>.Instance);

        var sampleEml = SampleEmailService.GenerateSampleEml();
        using var stream = new MemoryStream(sampleEml);

        var result = await parser.ParseStreamAsync(stream, "privacy_test.eml");

        // Verify attachments stored in memory
        Assert.True(store.HasAttachments(result.Id));

        // Generate zip in memory
        var zipBytes = store.CreateZipArchive(result.Id, "test");
        Assert.NotNull(zipBytes);
        Assert.True(zipBytes.Length > 0);

        watcher.EnableRaisingEvents = false;

        // Verify zero temp files of ANY name were created during parsing or zipping
        var finalEntries = Directory.GetFileSystemEntries(tempDir, "*", SearchOption.TopDirectoryOnly)
            .ToHashSet(StringComparer.Ordinal);
        var newlyCreated = finalEntries.Except(initialEntries).ToList();

        Assert.Empty(newlyCreated);
        Assert.Empty(fsEvents);
    }
}
