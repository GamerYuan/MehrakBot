using System.Collections.Concurrent;
using Mehrak.Domain.Image;
using SixLabors.ImageSharp;

namespace Mehrak.Application.Shared.Renderers;

/// <summary>
/// Limits concurrent stock image downloads per roster renderer. Only requests waiting for
/// a slot can join a read. No bytes are cached across reads or shared with other renderers.
/// </summary>
internal sealed class RosterImageReader(IImageRepository repository, int maxConcurrency = 16)
{
    private readonly SemaphoreSlim m_Slots = new(maxConcurrency, maxConcurrency);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ArraySegment<byte>?>> m_Queued =
        new(StringComparer.Ordinal);

    // Roster tiles only draw their avatars. Share each load within this render, keeping one slot
    // per character and using the full asset key so different outfits remain independent.
    public Task<Image>[] LoadAvatars(
        IEnumerable<string> imageNames, DisposableBag disposables, CancellationToken cancellationToken)
    {
        var loads = new Dictionary<string, Task<Image>>(StringComparer.Ordinal);
        return imageNames.Select(name =>
        {
            if (!loads.TryGetValue(name, out var image))
            {
                image = LoadImageAsync(name, disposables, cancellationToken);
                loads.Add(name, image);
            }
            return image;
        }).ToArray();
    }

    public async Task<Image> LoadImageAsync(string name, DisposableBag disposables, CancellationToken cancellationToken)
    {
        await using var stream = await OpenAsync(name, cancellationToken);
        var image = await Image.LoadAsync(stream, cancellationToken);
        disposables.Add(image);
        return image;
    }

    internal async Task<Stream> OpenAsync(string key, CancellationToken cancellationToken = default)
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
            // S3DownloadBuffer returns a non-pooled MemoryStream. Decoders only read it,
            // and each render gets its own cursor, image and disposal scope.
            if (stream is MemoryStream memory && memory.GetType() == typeof(MemoryStream) &&
                memory.CanSeek && memory.Position == 0 && memory.TryGetBuffer(out var buffer))
                pending.SetResult(buffer);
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
        finally
        {
            m_Slots.Release();
        }
    }
}
