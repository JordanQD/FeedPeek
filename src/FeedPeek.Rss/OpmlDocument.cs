using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace FeedPeek.Rss;

public sealed record OpmlFeedEntry(
    Uri FeedUri,
    string Title,
    Uri? WebsiteUri = null,
    string? Category = null,
    string Format = "rss");

public sealed record OpmlParseResult(
    IReadOnlyList<OpmlFeedEntry> Entries,
    int SkippedCount);

public static class OpmlDocument
{
    public const int MaxDocumentBytes = 8 * 1024 * 1024;

    public static OpmlParseResult Parse(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            throw new FormatException("The OPML document is empty.");

        XDocument document;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxDocumentBytes * 2L,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
            };
            using var stringReader = new StringReader(xml);
            using var xmlReader = XmlReader.Create(stringReader, settings);
            document = XDocument.Load(xmlReader);
        }
        catch (XmlException ex)
        {
            throw new FormatException("The OPML document is not valid XML.", ex);
        }

        var root = document.Root;
        if (root is null || !root.Name.LocalName.Equals("opml", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("The document is not an OPML file.");

        var body = root.Elements()
            .FirstOrDefault(element => element.Name.LocalName.Equals("body", StringComparison.OrdinalIgnoreCase))
            ?? throw new FormatException("The OPML document does not contain a body element.");

        var entries = new List<OpmlFeedEntry>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;

        CollectOutlines(body, category: null, entries, seenUrls, ref skipped);
        return new OpmlParseResult(entries, skipped);
    }

    public static string Serialize(
        IEnumerable<OpmlFeedEntry> entries,
        DateTimeOffset? createdAt = null,
        string documentTitle = "FeedPeek Subscriptions")
    {
        ArgumentNullException.ThrowIfNull(entries);
        var timestamp = (createdAt ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var body = new XElement("body");
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (entry?.FeedUri is null || entry.FeedUri.Scheme is not ("http" or "https"))
                continue;
            if (!seenUrls.Add(entry.FeedUri.AbsoluteUri))
                continue;

            var title = string.IsNullOrWhiteSpace(entry.Title) ? entry.FeedUri.Host : entry.Title.Trim();
            var outline = new XElement("outline",
                new XAttribute("type", string.Equals(entry.Format, "atom", StringComparison.OrdinalIgnoreCase) ? "atom" : "rss"),
                new XAttribute("text", title),
                new XAttribute("title", title),
                new XAttribute("xmlUrl", entry.FeedUri.AbsoluteUri));
            if (entry.WebsiteUri is { Scheme: "http" or "https" } website)
                outline.Add(new XAttribute("htmlUrl", website.AbsoluteUri));
            body.Add(outline);
        }

        var document = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("opml",
                new XAttribute("version", "2.0"),
                new XElement("head",
                    new XElement("title", string.IsNullOrWhiteSpace(documentTitle) ? "FeedPeek Subscriptions" : documentTitle.Trim()),
                    new XElement("dateCreated", timestamp.ToString("R", CultureInfo.InvariantCulture))),
                body));

        var writerSettings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true,
            OmitXmlDeclaration = false,
            NewLineChars = "\n",
        };
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, writerSettings))
            document.Save(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void CollectOutlines(
        XElement parent,
        string? category,
        List<OpmlFeedEntry> entries,
        HashSet<string> seenUrls,
        ref int skipped)
    {
        foreach (var outline in parent.Elements()
            .Where(element => element.Name.LocalName.Equals("outline", StringComparison.OrdinalIgnoreCase)))
        {
            var xmlUrl = GetAttribute(outline, "xmlUrl");
            if (xmlUrl is not null)
            {
                if (!TryParseHttpUri(xmlUrl, out var feedUri) || !seenUrls.Add(feedUri.AbsoluteUri))
                {
                    skipped++;
                }
                else
                {
                    var title = GetAttribute(outline, "title") ?? GetAttribute(outline, "text");
                    if (string.IsNullOrWhiteSpace(title))
                        title = feedUri.Host;
                    else
                        title = title.Trim();

                    var htmlUrl = GetAttribute(outline, "htmlUrl");
                    var websiteUri = htmlUrl is not null && TryParseHttpUri(htmlUrl, out var parsedWebsite)
                        ? parsedWebsite
                        : null;
                    var type = GetAttribute(outline, "type");
                    var format = type is not null && type.Contains("atom", StringComparison.OrdinalIgnoreCase)
                        ? "atom"
                        : "rss";

                    entries.Add(new OpmlFeedEntry(feedUri, title, websiteUri, category, format));
                }
            }

            if (outline.HasElements)
            {
                var childCategory = xmlUrl is null
                    ? (GetAttribute(outline, "title") ?? GetAttribute(outline, "text") ?? category)
                    : category;
                CollectOutlines(outline, childCategory, entries, seenUrls, ref skipped);
            }
        }
    }

    private static string? GetAttribute(XElement element, string localName)
    {
        var value = element.Attributes()
            .FirstOrDefault(attribute => attribute.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))
            ?.Value;
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool TryParseHttpUri(string value, out Uri uri)
    {
        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(parsed.Host))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }
}
