using Mehrak.Domain.Image;
using Mehrak.Infrastructure.Shared.Storage;
using SixLabors.ImageSharp;

namespace Mehrak.Application.Shared.Renderers;

/// <summary>
/// Limits concurrent stock image downloads per roster renderer. Only requests waiting for
/// a slot can join a read. No bytes are cached across reads or shared with other renderers.
/// </summary>
internal sealed class RosterImageReader(IImageRepository repository, int maxConcurrency = 16)
{
    private readonly QueuedImageReader m_Reader = new(repository, maxConcurrency);

    // Roster tiles only draw their avatars. Share each load within this render, keeping one slot
    // per character and using the full asset key so different outfits remain independent.
    public Task<Image>[] LoadAvatars(
        IEnumerable<string> imageNames, DisposableBag disposables, CancellationToken cancellationToken,
        Action<Image>? prepare = null)
    {
        var loads = new Dictionary<string, Task<Image>>(StringComparer.Ordinal);
        return imageNames.Select(name =>
        {
            if (!loads.TryGetValue(name, out var image))
            {
                image = LoadImageAsync(name, disposables, cancellationToken, prepare);
                loads.Add(name, image);
            }
            return image;
        }).ToArray();
    }

    public async Task<Image> LoadImageAsync(string name, DisposableBag disposables, CancellationToken cancellationToken,
        Action<Image>? prepare = null)
    {
        await using var stream = await OpenAsync(name, cancellationToken);
        var image = await Image.LoadAsync(stream, cancellationToken);
        disposables.Add(image);
        prepare?.Invoke(image);
        return image;
    }

    internal Task<Stream> OpenAsync(string key, CancellationToken cancellationToken = default) =>
        m_Reader.OpenAsync(key, cancellationToken);
}
