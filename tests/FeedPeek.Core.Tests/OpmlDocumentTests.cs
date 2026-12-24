using FeedPeek.Rss;

namespace FeedPeek.Core.Tests;

public sealed class OpmlDocumentTests
{
    [Fact]
    public void ParsesNestedOutlinesDeduplicatesAndSkipsInvalidEntries()
    {
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <opml version="2.0">
              <head><title>Export</title></head>
              <body>
                <outline text="Tech" title="Tech">
                  <outline type="rss" text="Site A" title="Site A Title" xmlUrl="https://example.com/a.xml" htmlUrl="https://example.com/" />
                  <outline type="atom" text="Site B" xmlUrl="https://example.com/b.atom" />
                  <outline type="rss" text="Duplicate A" xmlUrl="https://example.com/a.xml" />
                  <outline type="rss" text="Bad Scheme" xmlUrl="javascript:alert(1)" />
                  <outline type="rss" text="" xmlUrl="https://fallback.example.org/feed" />
                </outline>
              </body>
            </opml>
            """;

        var result = OpmlDocument.Parse(xml);

        Assert.Equal(2, result.SkippedCount);
        Assert.Equal(3, result.Entries.Count);

        Assert.Equal("Site A Title", result.Entries[0].Title);
        Assert.Equal("https://example.com/a.xml", result.Entries[0].FeedUri.AbsoluteUri);
        Assert.Equal("https://example.com/", result.Entries[0].WebsiteUri?.AbsoluteUri);
        Assert.Equal("Tech", result.Entries[0].Category);
        Assert.Equal("rss", result.Entries[0].Format);

        Assert.Equal("Site B", result.Entries[1].Title);
        Assert.Equal("atom", result.Entries[1].Format);

        Assert.Equal("fallback.example.org", result.Entries[2].Title);
    }

    [Fact]
    public void SerializeAndParseRoundTripsEntries()
    {
        var entries = new[]
        {
            new OpmlFeedEntry(new Uri("https://example.com/rss.xml"), "Example RSS", new Uri("https://example.com/"), null, "rss"),
            new OpmlFeedEntry(new Uri("https://blog.example.org/atom.xml"), "Example Atom", null, null, "atom"),
        };

        var xml = OpmlDocument.Serialize(entries, new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero));
        var parsed = OpmlDocument.Parse(xml);

        Assert.Equal(0, parsed.SkippedCount);
        Assert.Equal(2, parsed.Entries.Count);
        Assert.Equal("Example RSS", parsed.Entries[0].Title);
        Assert.Equal("https://example.com/rss.xml", parsed.Entries[0].FeedUri.AbsoluteUri);
        Assert.Equal("https://example.com/", parsed.Entries[0].WebsiteUri?.AbsoluteUri);
        Assert.Equal("rss", parsed.Entries[0].Format);
        Assert.Equal("Example Atom", parsed.Entries[1].Title);
        Assert.Equal("atom", parsed.Entries[1].Format);
        Assert.Null(parsed.Entries[1].WebsiteUri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<rss><channel></channel></rss>")]
    [InlineData("<?xml version=\"1.0\"?><!DOCTYPE opml [<!ENTITY xxe SYSTEM \"file:///c:/windows/win.ini\">]><opml><body></body></opml>")]
    public void RejectsEmptyNonOpmlAndDtdDocuments(string xml)
    {
        Assert.Throws<FormatException>(() => OpmlDocument.Parse(xml));
    }

    [Theory]
    [InlineData("https://www.gcores.com/rss", "https://www.gcores.com/")]
    [InlineData("https://sspai.com/feed", "https://sspai.com/")]
    [InlineData("http://localhost:8080/blog/atom.xml", "http://localhost:8080/")]
    public void DerivesWebsiteOriginFromFeedUri(string feedUrl, string expectedWebsiteUrl)
    {
        var derived = RssFeedParser.DeriveWebsiteUri(new Uri(feedUrl));
        Assert.Equal(expectedWebsiteUrl, derived.AbsoluteUri);
    }
}
