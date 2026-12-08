using Microsoft.AspNetCore.Http;
using PgDataHub.Features;

namespace PgDataHub.Tests;

public sealed class OgcSupportTests
{
    [Fact]
    public void Analysis_next_link_preserves_query_and_declares_post()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.PathBase = "/pgdatahub";
        context.Request.Path = "/collections/public.roads/analysis/buffer";
        context.Request.QueryString = new QueryString("?limit=10&offset=20&sortby=id");

        var links = OgcSupport.AnalysisPageLinks(
            context.Request, "public.roads", 10, 20, hasNext: true);

        var next = Assert.Single(links, link => link.Rel == "next");
        Assert.Equal("POST", next.Method);
        Assert.Contains("offset=30", next.Href, StringComparison.Ordinal);
        Assert.Contains("limit=10", next.Href, StringComparison.Ordinal);
        Assert.Contains("sortby=id", next.Href, StringComparison.Ordinal);
        Assert.Contains("same analysis JSON body", next.Title, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Analysis_without_lookahead_row_has_no_next_link()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = "/collections/public.roads/analysis/area";
        Assert.DoesNotContain(OgcSupport.AnalysisPageLinks(
            context.Request, "public.roads", 10, 0, hasNext: false), link => link.Rel == "next");
    }
}
