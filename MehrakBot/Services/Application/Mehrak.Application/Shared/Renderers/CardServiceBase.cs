#region

using System.Collections.Concurrent;
using System.Text.Json;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Utility;
using Mehrak.Domain.Card;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Common;
using Mehrak.Domain.Shared.Services;
using Mehrak.Domain.User.Abstractions;
using Mehrak.Infrastructure.Shared.Storage;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

#endregion

namespace Mehrak.Application.Shared.Renderers;

public record FontDefinitions(
    Font Title,
    Font Normal,
    Font Medium,
    Font Small,
    Font Tiny);

public sealed class DisposableBag : IDisposable
{
    private readonly ConcurrentBag<IDisposable> m_Items = [];

    public void Add(IDisposable item) => m_Items.Add(item);
    public void Add<T>(T item) where T : IDisposable => m_Items.Add(item);
    public void AddRange(IEnumerable<IDisposable> items)
    {
        foreach (var item in items) m_Items.Add(item);
    }

    public void Dispose()
    {
        var current = m_Items.ToArray();
        m_Items.Clear();
        foreach (var item in current)
        {
            try { item?.Dispose(); }
            catch { /* Ignore exceptions during dispose */ }
        }
    }
}

public abstract class CardServiceBase<TData> : ICardService<TData>, IAsyncInitializable
{
    protected readonly IImageRepository ImageRepository;
    protected readonly ILogger Logger;
    protected readonly IApplicationMetrics Metrics;

    protected readonly FontDefinitions Fonts;

    protected static readonly JpegEncoder JpegEncoder = new()
    {
        Interleaved = false,
        Quality = 90,
        ColorType = JpegColorType.Rgb
    };

    protected static readonly Color OverlayColor = Color.FromPixel(new Rgba32(0, 0, 0, 128));
    protected static readonly Color DarkOverlayColor = Color.FromPixel(new Rgba32(0, 0, 0, 200));

    private readonly string m_CardTypeName;

    protected Image<Rgba32>? StaticBackground;

    // Only repository artwork uses the queue. Every decode still owns a separate mutable image.
    private protected QueuedImageReader? ArtworkReader { get; init; }

    protected static readonly DrawingOptions ClipOptions = new();

    protected CardServiceBase(
        string cardTypeName,
        IImageRepository imageRepository,
        ILogger logger,
        IApplicationMetrics metrics,
        FontDefinitions fonts)
    {
        m_CardTypeName = cardTypeName;
        ImageRepository = imageRepository;
        Logger = logger;
        Metrics = metrics;
        Fonts = fonts;
    }

    private protected CardServiceBase(
        string cardTypeName,
        IImageRepository imageRepository,
        ILogger logger,
        IApplicationMetrics metrics,
        FontDefinitions fonts,
        int maxArtworkDownloads)
        : this(cardTypeName, imageRepository, logger, metrics, fonts)
    {
        ArtworkReader = new QueuedImageReader(imageRepository, maxArtworkDownloads);
    }

    public abstract Task LoadStaticResourcesAsync(CancellationToken cancellationToken = default);

    public abstract Task RenderCardAsync(
        Image<Rgba32> background,
        ICardGenerationContext<TData> context,
        DisposableBag disposables,
        CancellationToken cancellationToken = default);

    public virtual async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await LoadStaticResourcesAsync(cancellationToken);
        Logger.LogInformation(LogMessage.ServiceInitialized, GetType().Name);
    }

    public async Task<Stream> GetCardAsync(
        ICardGenerationContext<TData> context,
        CancellationToken cancellationToken = default)
    {
        using var timer = Metrics.ObserveCardGenerationDuration(m_CardTypeName.ToLowerInvariant());
        Logger.LogInformation(LogMessage.CardGenStartInfo, m_CardTypeName, context.UserId);

        var disposables = new DisposableBag();
        MemoryStream stream = new();

        try
        {
            var background = CreateBackground(context);
            disposables.Add(background);

            await RenderCardAsync(background, context, disposables, cancellationToken);

            stream.Capacity = GetInitialJpegCapacity(background.Size, context);
            await background.SaveAsJpegAsync(stream, JpegEncoder, cancellationToken);
            stream.Position = 0;

            Logger.LogInformation(LogMessage.CardGenSuccess, m_CardTypeName, context.UserId);
            return stream;
        }
        catch (ImageNotFoundException)
        {
            stream.Dispose();
            throw;
        }
        catch (OperationCanceledException)
        {
            stream.Dispose();
            throw;
        }
        catch (Exception ex) when (ex is not ImageNotFoundException)
        {
            stream.Dispose();
            Logger.LogError(ex, LogMessage.CardGenError, m_CardTypeName, context.UserId,
                JsonSerializer.Serialize(context.Data));

            if (ex is CommandException) throw;

            throw new CommandException($"Failed to generate {m_CardTypeName} card", ex);
        }
        finally
        {
            disposables.Dispose();
        }
    }

    protected virtual int GetInitialJpegCapacity(Size size, ICardGenerationContext<TData> context)
    {
        // Most card fixtures fit in 0.625 bytes per pixel. Larger JPEGs can still grow the stream.
        const double EstimatedBytesPerPixel = 0.625;
        const int MaxInitialCapacity = 3 * 1024 * 1024;
        return (int)Math.Min(MaxInitialCapacity, EstimatedBytesPerPixel * size.Width * size.Height);
    }

    protected virtual Image<Rgba32> CreateBackground(ICardGenerationContext<TData> context) => CreateBackground();

    protected virtual Image<Rgba32> CreateBackground()
    {
        if (StaticBackground != null)
        {
            return StaticBackground.CloneAs<Rgba32>();
        }
        return new Image<Rgba32>(1920, 1080);
    }

    private protected Task<Stream> OpenArtworkAsync(string name, CancellationToken cancellationToken) =>
        ArtworkReader?.OpenAsync(name, cancellationToken) ?? ImageRepository.DownloadFileToStreamAsync(name, cancellationToken);

    protected async Task<Image> LoadImageFromRepositoryAsync(string imageName, DisposableBag disposable, CancellationToken cancellationToken = default)
    {
        await using var stream = await OpenArtworkAsync(imageName, cancellationToken);
        var image = await Image.LoadAsync(stream, cancellationToken);
        disposable.Add(image);
        return image;
    }

    protected async Task<Image<T>> LoadImageFromRepositoryAsync<T>(string imageName, DisposableBag disposable, CancellationToken cancellationToken = default)
        where T : unmanaged, IPixel<T>
    {
        await using var stream = await OpenArtworkAsync(imageName, cancellationToken);
        var image = await Image.LoadAsync<T>(stream, cancellationToken);
        disposable.Add(image);
        return image;
    }

    protected async Task<Image> LoadImageFromStreamAsync(Stream stream, DisposableBag disposable, CancellationToken cancellationToken = default)
    {
        if (stream.CanSeek) stream.Position = 0;
        var image = await Image.LoadAsync(stream, cancellationToken);
        disposable.Add(image);
        return image;
    }

    protected async Task<Image<T>> LoadImageFromStreamAsync<T>(Stream stream, DisposableBag disposable, CancellationToken cancellationToken = default)
        where T : unmanaged, IPixel<T>
    {
        if (stream.CanSeek) stream.Position = 0;
        var image = await Image.LoadAsync<T>(stream, cancellationToken);
        disposable.Add(image);
        return image;
    }

    protected static FontDefinitions LoadFonts(string fontPath, float titleSize, float normalSize, float? mediumSize = null, float? smallSize = null, float? tinySize = null)
    {
        FontCollection collection = new();
        var family = collection.Add(System.IO.Path.Combine(AppContext.BaseDirectory, fontPath));

        var actualMedium = mediumSize ?? normalSize - 4;
        var actualSmall = smallSize ?? actualMedium - 4;
        var actualTiny = tinySize ?? actualSmall - 4;

        return new FontDefinitions(
            Title: family.CreateFont(titleSize, FontStyle.Bold),
            Normal: family.CreateFont(normalSize, FontStyle.Regular),
            Medium: family.CreateFont(actualMedium, FontStyle.Regular),
            Small: family.CreateFont(actualSmall, FontStyle.Regular),
            Tiny: family.CreateFont(actualTiny, FontStyle.Regular));
    }
}
