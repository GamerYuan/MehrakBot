using System.Collections.Concurrent;
using Mehrak.Domain.Image;

namespace Mehrak.Infrastructure.Shared.Storage;

/// <summary>
/// Shares identical image reads only while they wait for a download slot.
/// Once a GET starts, later callers must fetch a fresh copy.
/// </summary>
public sealed class QueuedImageReader(IImageRepository repository, int maxConcurrency, bool limitFallbackDownloads = true)
{
    private readonly SemaphoreSlim m_Slots = new(maxConcurrency, maxConcurrency);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ArraySegment<byte>?>> m_Queued =
        new(StringComparer.Ordinal);

    public async Task<Stream> OpenAsync(string key, CancellationToken cancellationToken = default)
    {
        if (m_Slots.Wait(0, cancellationToken))
            return await DownloadAndReleaseAsync(key, cancellationToken);

        var pending = new TaskCompletionSource<ArraySegment<byte>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = m_Queued.GetOrAdd(key, pending);
        if (owner != pending)
        {
            var shared = await owner.Task.WaitAsync(cancellationToken);
            if (shared is { } bytes)
                return new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, writable: false);

            // A failed or cancelled owner must not decide the result for another request.
            // Roster downloads have a hard concurrency cap. Icon reads only queue to share bytes.
            if (!limitFallbackDownloads)
                return await repository.DownloadFileToStreamAsync(key, cancellationToken);

            await m_Slots.WaitAsync(cancellationToken);
            return await DownloadAndReleaseAsync(key, cancellationToken);
        }

        try
        {
            try
            {
                await m_Slots.WaitAsync(cancellationToken);
            }
            finally
            {
                // A later request must issue a fresh GET, even while this one is in flight.
                m_Queued.TryRemove(key, out _);
            }

            var stream = await DownloadAndReleaseAsync(key, cancellationToken);
            // S3DownloadBuffer returns a non-pooled MemoryStream. Consumers only read it,
            // and each caller gets its own cursor and disposal scope.
            if (stream is MemoryStream memory && memory.GetType() == typeof(MemoryStream) &&
                memory.CanSeek && memory.Position == 0 && memory.TryGetBuffer(out var buffer))
                pending.TrySetResult(buffer);
            return stream;
        }
        finally
        {
            pending.TrySetResult(null);
        }
    }

    private async Task<Stream> DownloadAndReleaseAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            return await repository.DownloadFileToStreamAsync(key, cancellationToken);
        }
        catch when (!limitFallbackDownloads)
        {
            // If the active read failed, let waiting callers retry independently now.
            // The queued owner still fetches its own image and removes its entry.
            if (m_Queued.TryGetValue(key, out var pending))
                pending.TrySetResult(null);
            throw;
        }
        finally
        {
            m_Slots.Release();
        }
    }
}
