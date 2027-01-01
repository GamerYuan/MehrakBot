using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Mehrak.Application.Hsr.Character;

internal sealed class StockPanelCache
{
    // A single command can request four characters. Reuse buffers on eviction to retain
    // at most four 3000 x 1200 RGBA panels (54.9 MiB per renderer).
    private const int Capacity = 4;
    private readonly Queue<(PanelKey Key, Rgba32[] Pixels)> m_Panels = new(Capacity);
    private readonly Dictionary<PanelKey, TaskCompletionSource> m_Pending = [];
    private readonly Lock m_Lock = new();

    private readonly record struct PanelKey(Size Background, Size Portrait, Point Offset, string Digest);

    public async Task DrawAsync(Image<Rgba32> background, Image<Rgba32> portrait, Point offset, Action draw)
    {
        if ((long)background.Width * background.Height > 3000 * 1200 ||
            background.Frames.Count != 1 || portrait.Frames.Count != 1)
        {
            draw();
            return;
        }

        // Hash the actual inputs after resizing and flipping. An asset can change under the same name.
        var key = new PanelKey(background.Size, portrait.Size, offset, ComputeDigest(background, portrait));
        TaskCompletionSource pending;
        while (true)
        {
            lock (m_Lock)
            {
                foreach (var panel in m_Panels)
                {
                    if (panel.Key != key) continue;
                    background.ProcessPixelRows(rows =>
                    {
                        for (var y = 0; y < rows.Height; y++)
                            panel.Pixels.AsSpan(y * rows.Width, rows.Width).CopyTo(rows.GetRowSpan(y));
                    });
                    return;
                }

                if (!m_Pending.TryGetValue(key, out pending!))
                {
                    pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    m_Pending.Add(key, pending);
                    break;
                }
            }

            await pending.Task;
        }

        try
        {
            draw();
            lock (m_Lock)
            {
                var pixels = m_Panels.Count == Capacity ? m_Panels.Dequeue().Pixels : null;
                var length = background.Width * background.Height;
                if (pixels == null || pixels.Length < length)
                    pixels = GC.AllocateUninitializedArray<Rgba32>(length);
                background.CopyPixelDataTo(pixels);
                m_Panels.Enqueue((key, pixels));
            }
        }
        finally
        {
            // A failed draw leaves no entry. Waiting requests can try again with their own images.
            lock (m_Lock)
                m_Pending.Remove(key);
            pending.SetResult();
        }
    }

    private static string ComputeDigest(Image<Rgba32> background, Image<Rgba32> portrait)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(background);
        Append(portrait);
        return Convert.ToHexString(hash.GetHashAndReset());

        void Append(Image<Rgba32> image) => image.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < rows.Height; y++)
                hash.AppendData(MemoryMarshal.AsBytes(rows.GetRowSpan(y)));
        });
    }
}
