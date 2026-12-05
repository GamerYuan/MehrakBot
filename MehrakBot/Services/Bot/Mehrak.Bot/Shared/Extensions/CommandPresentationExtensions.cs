#region

using System.Text;
using Mehrak.Bot.Shared.Models;
using NetCord;
using NetCord.Rest;
using static Mehrak.Bot.Shared.Models.CommandText;

#endregion

namespace Mehrak.Bot.Shared.Extensions;

internal static class CommandPresentationExtensions
{
    public static InteractionMessageProperties ToMessage(this CommandPresentation data)
    {
        InteractionMessageProperties properties = new();
        properties.WithFlags(MessageFlags.IsComponentsV2);

        if (data.IsContainer)
        {
            var container = new ComponentContainerProperties();
            foreach (var component in data.Components)
            {
                IComponentContainerComponentProperties? rendered = component switch
                {
                    CommandSection section => RenderSection(section),
                    CommandAttachment attachment => RenderAttachment(attachment, container.Components.LastOrDefault()),
                    CommandText text => new TextDisplayProperties(text.ToFormattedString())
                };

                if (rendered is not null)
                    container.AddComponents(rendered);
            }

            properties.AddComponents([container]);
        }
        else
        {
            foreach (var component in data.Components)
            {
                IMessageComponentProperties? rendered = component switch
                {
                    CommandSection => null,
                    CommandAttachment attachment => RenderAttachment(attachment, properties.Components?.LastOrDefault()),
                    CommandText text => new TextDisplayProperties(text.ToFormattedString())
                };

                if (rendered is not null)
                    properties.AddComponents(rendered);
            }
        }

        return properties;
    }

    private static ComponentSectionProperties RenderSection(CommandSection section) =>
        new ComponentSectionProperties(
                new ComponentSectionThumbnailProperties(new ComponentMediaProperties($"attachment://{section.Attachment.FileName}")))
            .AddComponents(section.Components.Select(x => new TextDisplayProperties(x.ToFormattedString())));

    private static MediaGalleryProperties? RenderAttachment(CommandAttachment attachment, IComponentProperties? previous)
    {
        var item = new MediaGalleryItemProperties(new ComponentMediaProperties($"attachment://{attachment.FileName}"));
        if (previous is MediaGalleryProperties gallery)
        {
            gallery.AddItems(item);
            return null;
        }

        return new MediaGalleryProperties().AddItems(item);
    }

    public static string ToFormattedString(this CommandText text)
    {
        StringBuilder sb = new();
        if (text.Type.HasFlag(TextType.Header1))
            sb.Append("# ");
        else if (text.Type.HasFlag(TextType.Header2))
            sb.Append("## ");
        else if (text.Type.HasFlag(TextType.Header3))
            sb.Append("### ");
        else if (text.Type.HasFlag(TextType.Footer)) sb.Append("-# ");

        if (text.Type.HasFlag(TextType.Bold)) sb.Append("**");
        if (text.Type.HasFlag(TextType.Italic)) sb.Append('*');

        sb.Append(text.Content);

        if (text.Type.HasFlag(TextType.Italic)) sb.Append('*');
        if (text.Type.HasFlag(TextType.Bold)) sb.Append("**");

        return sb.ToString();
    }
}
