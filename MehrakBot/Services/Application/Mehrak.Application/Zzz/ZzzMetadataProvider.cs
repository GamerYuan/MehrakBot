using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mehrak.Domain.Image.Models;
using SixLabors.ImageSharp;

namespace Mehrak.Application.Zzz;

public sealed class ZzzMetadataProvider
{
    private sealed record Sheet(Dictionary<int, ElementEntry> Elements, Dictionary<int, SubElement> SubElements,
        Dictionary<int, string> Specialties);
    private sealed record ElementEntry(string Name, string Asset, string Color);
    private sealed record SubElement(string Name, string Asset);
    internal sealed record Element(string Name, string Asset, Color Color);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly FrozenDictionary<int, Element> m_Elements;
    private readonly FrozenDictionary<int, SubElement> m_SubElements;

    internal FrozenDictionary<int, string> Specialties { get; }
    internal FrozenSet<string> AttributeAssets { get; }
    internal string Fingerprint { get; }

    public ZzzMetadataProvider() : this(Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz"))
    {
    }

    internal ZzzMetadataProvider(string directory)
    {
        var json = File.ReadAllText(Path.Combine(directory, "metadata.json"));
        var sheet = JsonSerializer.Deserialize<Sheet>(json, JsonOptions)
            ?? throw new InvalidDataException("Empty ZZZ metadata.json.");
        if (sheet.Elements.Count == 0 || sheet.Specialties.Count == 0)
            throw new InvalidDataException("ZZZ metadata requires elements and specialties.");

        var elements = new Dictionary<int, Element>();
        foreach (var (id, entry) in sheet.Elements)
        {
            ValidateAttribute(id, entry?.Name, entry?.Asset);
            if (entry!.Color is not { Length: 7 } hex || hex[0] != '#' || !Color.TryParseHex(hex, out var color))
                throw new InvalidDataException($"Expected a #RRGGBB color for ZZZ element {id}.");
            elements.Add(id, new Element(entry.Name, entry.Asset, color));
        }

        foreach (var (id, entry) in sheet.SubElements)
            ValidateAttribute(id, entry?.Name, entry?.Asset);

        foreach (var (id, name) in sheet.Specialties)
        {
            if (id <= 0 || string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException($"Invalid ZZZ specialty {id}.");
            RequireIcon(directory, string.Format(FileNameFormat.Zzz.ProfessionName, id));
        }

        m_Elements = elements.ToFrozenDictionary();
        m_SubElements = sheet.SubElements.ToFrozenDictionary();
        Specialties = sheet.Specialties.ToFrozenDictionary();
        AttributeAssets = m_Elements.Values.Select(x => x.Asset)
            .Concat(m_SubElements.Values.Select(x => x.Asset)).ToFrozenSet(StringComparer.Ordinal);
        foreach (var asset in AttributeAssets)
            RequireIcon(directory, string.Format(FileNameFormat.Zzz.AttributeName, asset));

        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    internal Element? GetElement(int id) => m_Elements.GetValueOrDefault(id);

    internal string? GetAttributeAsset(int elementId, int subElementId) =>
        m_SubElements.GetValueOrDefault(subElementId)?.Asset ?? GetElement(elementId)?.Asset;

    private static void ValidateAttribute(int id, string? name, string? asset)
    {
        if (id <= 0 || string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(asset) ||
            asset.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('_' or '-')))
            throw new InvalidDataException($"Invalid ZZZ attribute {id} (name or asset).");
    }

    private static void RequireIcon(string directory, string key)
    {
        var path = Path.Combine(directory, Path.GetFileName(key));
        if (!File.Exists(path))
            throw new FileNotFoundException($"Missing ZZZ metadata icon: {path}", path);
    }
}
