using System.Security.Cryptography;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Mehrak.Application.Shared.Renderers;

/// <summary>
/// Reuses prepared pixels only after a fresh stock download. Each caller gets its own
/// mutable image. Each renderer owns a separate cache with a fixed preparation pipeline.
/// </summary>
internal sealed class StockImageCache(int capacity, int maxPixels)
{
    private readonly record struct Key(string Digest, float? Scale, bool Flip);
    private readonly Queue<(Key Key, Size Size, Rgba32[] Pixels)> m_Entries = new(capacity);
    private readonly Lock m_Lock = new();

    public async Task<Image<Rgba32>> LoadAsync(Stream stream, DisposableBag disposables,
        CancellationToken cancellationToken, float? scale = null, bool flip = false,
        Action<Image<Rgba32>>? prepare = null)
    {
        // Only hash bounded, seekable in-memory downloads. Leave other streams to ImageSharp.
        Key? key = null;
        if (stream.GetType() == typeof(MemoryStream) && stream.Position == 0 && stream.Length <= 8 * 1024 * 1024)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var digest = SHA256.HashData(stream);
            stream.Position = 0;
            key = new Key(Convert.ToHexString(digest), scale, flip);
            if (TryCopy(key.Value) is { } copy)
            {
                disposables.Add(copy);
                cancellationToken.ThrowIfCancellationRequested();
                return copy;
            }
        }

        var image = await Image.LoadAsync<Rgba32>(stream, cancellationToken);
        disposables.Add(image);
        prepare?.Invoke(image);
        if (key.HasValue && image.Frames.Count == 1 && (long)image.Width * image.Height <= maxPixels)
            Store(key.Value, image);
        return image;
    }

    private Image<Rgba32>? TryCopy(Key key)
    {
        lock (m_Lock)
        {
            foreach (var entry in m_Entries)
                if (entry.Key == key)
                    return Image.LoadPixelData<Rgba32>(entry.Pixels, entry.Size.Width, entry.Size.Height);
            return null;
        }
    }

    private void Store(Key key, Image<Rgba32> image)
    {
        lock (m_Lock)
        {
            // Concurrent misses decode independently. Recycle the oldest buffer only
            // while holding the same lock that protects readers copying its pixels.
            foreach (var entry in m_Entries)
                if (entry.Key == key) return;

            var pixels = m_Entries.Count == capacity ? m_Entries.Dequeue().Pixels : null;
            var length = image.Width * image.Height;
            if (pixels == null || pixels.Length < length)
                pixels = GC.AllocateUninitializedArray<Rgba32>(length);
            image.CopyPixelDataTo(pixels);
            m_Entries.Enqueue((key, image.Size, pixels));
        }
    }
}
