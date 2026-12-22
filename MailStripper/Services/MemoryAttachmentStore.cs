using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using MailStripper.Models;

namespace MailStripper.Services;

public class MemoryAttachmentStore : IAttachmentStore, IDisposable
{
    private record SessionContainer(DateTime CreatedAt, List<AttachmentData> Items);

    private readonly ConcurrentDictionary<string, SessionContainer> _cache = new();
    private readonly TimeSpan _retention = TimeSpan.FromMinutes(45);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _cleanupLoop;
    private readonly object _lifecycleLock = new();
    private int _disposed;

    internal bool CleanupTaskCompleted => _cleanupLoop.IsCompleted;

    public MemoryAttachmentStore()
    {
        var token = _cts.Token;
        _cleanupLoop = Task.Run(() => PeriodicCleanupLoopAsync(token));
    }

    private async Task PeriodicCleanupLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(ct);
                CleanupExpired();
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static void ZeroSessionBuffers(SessionContainer? session)
    {
        if (session is null)
        {
            return;
        }
        foreach (var item in session.Items)
        {
            if (item.Data is { Length: > 0 })
            {
                CryptographicOperations.ZeroMemory(item.Data);
            }
        }
    }

    public void Store(string sessionId, IEnumerable<AttachmentData> attachments)
    {
        CleanupExpired();
        var list = attachments.ToList();
        var nextContainer = new SessionContainer(DateTime.UtcNow, list);
        SessionContainer? replaced = null;

        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_cache.TryGetValue(sessionId, out var existing))
            {
                replaced = existing;
            }
            _cache[sessionId] = nextContainer;
        }

        if (replaced is not null)
        {
            var nextRefs = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
            foreach (var item in list)
            {
                if (item.Data is { Length: > 0 })
                {
                    nextRefs.Add(item.Data);
                }
            }
            foreach (var oldItem in replaced.Items)
            {
                if (oldItem.Data is { Length: > 0 } && !nextRefs.Contains(oldItem.Data))
                {
                    CryptographicOperations.ZeroMemory(oldItem.Data);
                }
            }
        }
    }

    public AttachmentData? GetAttachment(string sessionId, int index)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        CleanupExpired();
        if (_cache.TryGetValue(sessionId, out var container))
        {
            if (index >= 0 && index < container.Items.Count)
            {
                return container.Items[index];
            }
        }
        return null;
    }

    public AttachmentData? GetAttachmentById(string sessionId, string attachmentId)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        if (_cache.TryGetValue(sessionId, out var container))
        {
            return container.Items.FirstOrDefault(a => a.Id == attachmentId);
        }
        return null;
    }

    public bool HasAttachments(string sessionId)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        return _cache.TryGetValue(sessionId, out var container) && container.Items.Count > 0;
    }

    public byte[]? CreateZipArchive(string sessionId, string emailSubject)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_cache.TryGetValue(sessionId, out var container) || container.Items.Count == 0)
        {
            return null;
        }

        using var memoryStream = new MemoryStream();
        using (var zip = new ZipArchive(memoryStream, ZipArchiveMode.Create, true))
        {
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in container.Items)
            {
                var safeName = SanitizeFileName(item.FileName);
                if (string.IsNullOrWhiteSpace(safeName))
                {
                    safeName = $"attachment_{item.Index + 1}.bin";
                }

                // Ensure unique file names within zip
                var finalName = safeName;
                var counter = 1;
                var nameWithoutExt = Path.GetFileNameWithoutExtension(safeName);
                var ext = Path.GetExtension(safeName);

                while (!usedNames.Add(finalName))
                {
                    finalName = $"{nameWithoutExt}_{counter++}{ext}";
                }

                var entry = zip.CreateEntry(finalName, CompressionLevel.Optimal);
                using var entryStream = entry.Open();
                entryStream.Write(item.Data, 0, item.Data.Length);
            }
        }

        return memoryStream.ToArray();
    }

    private void CleanupExpired()
    {
        var cutoff = DateTime.UtcNow - _retention;
        foreach (var key in _cache.Keys)
        {
            if (_cache.TryGetValue(key, out var session) && session.CreatedAt < cutoff)
            {
                if (_cache.TryRemove(key, out var removed))
                {
                    ZeroSessionBuffers(removed);
                }
            }
        }
    }

    private static string SanitizeFileName(string fileName)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var clean = new string(fileName.Where(c => !invalidChars.Contains(c)).ToArray()).Trim();
        return string.IsNullOrEmpty(clean) ? "attachment" : clean;
    }

    public void Dispose()
    {
        List<SessionContainer> toZero;
        lock (_lifecycleLock)
        {
            if (_disposed != 0)
            {
                return;
            }
            _disposed = 1;
            toZero = _cache.Values.ToList();
            _cache.Clear();
        }

        _cts.Cancel();
        try
        {
            _cleanupLoop.Wait(TimeSpan.FromMilliseconds(250));
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
        {
            // Expected when background cleanup loop observes cancellation
        }

        _cts.Dispose();
        foreach (var session in toZero)
        {
            ZeroSessionBuffers(session);
        }
        GC.SuppressFinalize(this);
    }
}
