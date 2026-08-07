using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Bedrock;
using Cistern;
using Strata;

namespace Compass.Tests;

public sealed class Env : IAsyncDisposable
{
    public static readonly CollectionDefinition Products = new("products",
    [
        new FieldDefinition("title", FieldType.Text) { Weight = TextWeight.A },
        new FieldDefinition("description", FieldType.Text) { Weight = TextWeight.C },
        new FieldDefinition("brand", FieldType.Keyword), new FieldDefinition("color", FieldType.Keyword), new FieldDefinition("price", FieldType.Number),
    ]);

    public ServiceProvider Sp { get; }
    public ICompass Compass => Sp.GetRequiredService<ICompass>();
    public ITenantContextAccessor Tenants => Sp.GetRequiredService<ITenantContextAccessor>();
    private readonly List<IHostedService> _hosts = [];

    public Env(Action<Compass.CompassOptions>? configure = null)
    {
        var s = new ServiceCollection();
        s.AddLogging(b => b.SetMinimumLevel(LogLevel.None));
        var ambient = new AmbientTenantContext();
        s.AddSingleton(ambient); s.AddSingleton<ITenantContextAccessor>(ambient); s.AddSingleton<ITenantContext>(ambient);
        s.AddCistern(o => { o.Collections.Add(Products); o.FlushInterval = TimeSpan.FromMilliseconds(20); });
        s.AddStrata();
        s.AddCompass(configure);
        Sp = s.BuildServiceProvider();
    }

    public async Task StartAsync() { foreach (var h in Sp.GetServices<IHostedService>()) { _hosts.Add(h); await h.StartAsync(default); } }
    public async ValueTask DisposeAsync() { foreach (var h in _hosts) await h.StopAsync(new CancellationTokenSource(2000).Token); await Sp.DisposeAsync(); }

    public static IndexDocument P(string id, string title, string description, string brand, string color, double price)
        => new(id, new JsonObject { ["title"] = title, ["description"] = description, ["brand"] = brand, ["color"] = color, ["price"] = price });

    public async Task Seed(string tenant)
    {
        using var _ = Tenants.Use(tenant);
        await Compass.IndexManyAsync("products",
        [
            P("1", "Red running shoes", "Light, breathable and fast. Great for running.", "acme", "red", 80),
            P("2", "Blue running jacket", "Warm winter jacket with red trim.", "acme", "blue", 120),
            P("3", "Red hiking boots", "Sturdy leather boots for hiking.", "peak", "red", 150),
            P("4", "Green hiking jacket", "Waterproof and light.", "peak", "green", 200),
            P("5", "Red scarf", "Wool scarf.", "nord", "red", 25),
        ]);
        await Compass.FlushAsync();
    }
}

public class IsolationTests
{
    [Fact]
    public async Task Search_only_ever_sees_the_ambient_tenants_documents()
    {
        await using var env = new Env(); await env.StartAsync();
        await env.Seed("acme");
        using (env.Tenants.Use("globex"))
        {
            await env.Compass.IndexAsync("products", Env.P("1", "Secret prototype shoes", "Confidential", "globex", "black", 1));
            await env.Compass.FlushAsync();
        }

        using (env.Tenants.Use("acme"))
        {
            var r = await env.Compass.SearchAsync("products", new CompassQuery { Text = "shoes" });
            Assert.Equal(["1"], r.Hits.Select(h => h.Id));
            Assert.Equal("Red running shoes", (string)r.Hits[0].Source["title"]!);                 // not globex's document that has the same id
            Assert.Equal(5, (await env.Compass.SearchAsync("products", new CompassQuery())).Total);
        }
        using (env.Tenants.Use("globex"))
        {
            Assert.Equal(["Secret prototype shoes"], (await env.Compass.SearchAsync("products", new CompassQuery { Text = "shoes" })).Hits.Select(h => (string)h.Source["title"]!));
            Assert.Equal(1, (await env.Compass.SearchAsync("products", new CompassQuery())).Total);
        }
        using (env.Tenants.Use("initech")) Assert.Equal(0, (await env.Compass.SearchAsync("products", new CompassQuery())).Total);
    }

    [Fact]
    public async Task Without_a_tenant_or_with_only_the_system_context_nothing_runs()
    {
        await using var env = new Env(); await env.StartAsync();
        await env.Seed("acme");

        async Task AssertRefused(Func<Task> call) => await Assert.ThrowsAsync<TenantContextMissingException>(call);
        await AssertRefused(() => env.Compass.SearchAsync("products", new CompassQuery()));
        await AssertRefused(() => env.Compass.SuggestAsync("products", "title", "ru"));
        await AssertRefused(async () => await env.Compass.IndexAsync("products", Env.P("9", "x", "y", "b", "c", 1)));
        await AssertRefused(async () => await env.Compass.RemoveAsync("products", "1"));
        await AssertRefused(() => env.Compass.PurgeAsync("products"));

        using (env.Tenants.UseSystem())                                                             // unlike Lens, the superadmin context does not open Compass
        {
            await AssertRefused(() => env.Compass.SearchAsync("products", new CompassQuery()));
            await AssertRefused(() => env.Compass.PurgeAsync("products"));
        }
    }

    [Fact]
    public async Task Reserved_partitions_such_as_lens_telemetry_cannot_be_searched()
    {
        await using var env = new Env(); await env.StartAsync();
        using var _ = env.Tenants.Use("_platform");
        await Assert.ThrowsAsync<TenantViolationException>(() => env.Compass.SearchAsync("products", new CompassQuery()));
    }

    [Fact]
    public async Task Removing_and_purging_only_touch_the_current_tenant()
    {
        await using var env = new Env(); await env.StartAsync();
        await env.Seed("acme"); await env.Seed("globex");

        using (env.Tenants.Use("acme"))
        {
            await env.Compass.RemoveAsync("products", "5"); await env.Compass.FlushAsync();
            Assert.Equal(4, (await env.Compass.SearchAsync("products", new CompassQuery())).Total);
            Assert.Equal(4, await env.Compass.PurgeAsync("products"));
            Assert.Equal(0, (await env.Compass.SearchAsync("products", new CompassQuery())).Total);
        }
        using (env.Tenants.Use("globex")) Assert.Equal(5, (await env.Compass.SearchAsync("products", new CompassQuery())).Total);
    }
}

public class SearchTests
{
    [Fact]
    public async Task Results_are_relevance_ranked_and_paged()
    {
        await using var env = new Env(); await env.StartAsync();
        await env.Seed("acme");
        using var _ = env.Tenants.Use("acme");

        var r = await env.Compass.SearchAsync("products", new CompassQuery { Text = "red" });
        Assert.Equal(4, r.Total);
        Assert.Equal(new[] { "1", "3", "5" }.Order(), r.Hits.Take(3).Select(h => h.Id).Order());     // title matches first
        Assert.Equal("2", r.Hits[3].Id);                                                             // "red" only in the description
        Assert.True(r.Hits[0].Score > r.Hits[3].Score);

        var page = await env.Compass.SearchAsync("products", new CompassQuery { Text = "red", PageSize = 3, Page = 2 });
        Assert.Equal((4, 1, 2), (page.Total, page.Hits.Count, page.TotalPages));
        var sorted = await env.Compass.SearchAsync("products", new CompassQuery { Sort = [new SortSpec("price", true)] });
        Assert.Equal(["4", "3", "2", "1", "5"], sorted.Hits.Select(h => h.Id));
    }

    [Fact]
    public async Task Facets_count_the_matching_documents_and_mark_selected_values()
    {
        await using var env = new Env(); await env.StartAsync();
        await env.Seed("acme");
        using var _ = env.Tenants.Use("acme");

        var r = await env.Compass.SearchAsync("products", new CompassQuery { Text = "red", Facets = [new FacetSpec("brand"), new FacetSpec("color")] });
        Assert.Equal([("acme", 2L, false), ("nord", 1L, false), ("peak", 1L, false)], r.Facets.Single(f => f.Field == "brand").Buckets.Select(b => (b.Value, b.Count, b.Selected)));
        Assert.Equal([("blue", 1L), ("red", 3L)], r.Facets.Single(f => f.Field == "color").Buckets.OrderBy(b => b.Value).Select(b => (b.Value, b.Count)));
    }

    [Fact]
    public async Task A_facet_ignores_its_own_filter_so_alternatives_stay_visible()
    {
        await using var env = new Env(); await env.StartAsync();
        await env.Seed("acme");
        using var _ = env.Tenants.Use("acme");

        var r = await env.Compass.SearchAsync("products", new CompassQuery
        {
            Text = "jacket OR shoes OR boots", Filters = [SearchFilter.Eq("brand", "acme")], Facets = [new FacetSpec("brand"), new FacetSpec("color")],
        });
        Assert.Equal(["1", "2"], r.Hits.Select(h => h.Id).Order());                                   // hits are filtered to brand=acme
        var brands = r.Facets.Single(f => f.Field == "brand").Buckets;
        Assert.Equal(["acme", "peak"], brands.Select(b => b.Value).Order());                          // but the brand facet still offers "peak"
        Assert.True(brands.Single(b => b.Value == "acme").Selected);
        Assert.False(brands.Single(b => b.Value == "peak").Selected);
        Assert.Equal(["blue", "red"], r.Facets.Single(f => f.Field == "color").Buckets.Select(b => b.Value).Order());   // the color facet respects the brand filter
    }

    [Fact]
    public async Task Highlights_wrap_matches_escape_html_and_cut_snippets()
    {
        await using var env = new Env(); await env.StartAsync();
        using (env.Tenants.Use("acme"))
        {
            var longText = string.Concat(Enumerable.Repeat("filler words go here. ", 20)) + "The <b>quick</b> running shoe & more " + string.Concat(Enumerable.Repeat("trailing filler text. ", 20));
            await env.Compass.IndexManyAsync("products", [Env.P("1", "Running shoes", longText, "acme", "red", 1), Env.P("2", "Trail runner", "Great for runs", "acme", "red", 2)]);
            await env.Compass.FlushAsync();

            var r = await env.Compass.SearchAsync("products", new CompassQuery { Text = "running", Highlight = ["title", "description"] });
            var hit = Assert.Single(r.Hits);
            Assert.Equal(["<mark>Running</mark> shoes"], hit.Highlights["title"]);
            var snippet = Assert.Single(hit.Highlights["description"]);
            Assert.Contains("<mark>running</mark>", snippet);
            Assert.Contains("&lt;b&gt;quick&lt;/b&gt;", snippet);                                     // source markup is escaped, so the snippet is safe as HTML
            Assert.DoesNotContain("<b>", snippet);
            Assert.StartsWith("…", snippet); Assert.EndsWith("…", snippet);
            Assert.InRange(snippet.Length, 20, 400);

            var all = await env.Compass.SearchAsync("products", new CompassQuery { Text = "shoe*", Highlight = ["*"] });
            Assert.Contains("<mark>shoes</mark>", all.Hits.Single(h => h.Id == "1").Highlights["title"][0]);        // prefix
            var phrase = await env.Compass.SearchAsync("products", new CompassQuery { Text = "\"running shoes\"", Highlight = ["title"] });
            Assert.Equal(["<mark>Running shoes</mark>"], phrase.Hits.Single().Highlights["title"]);                // phrase highlighted as one unit
            var negated = await env.Compass.SearchAsync("products", new CompassQuery { Text = "shoes -trail", Highlight = ["title"] });
            Assert.DoesNotContain("trail", negated.Hits.Single().Highlights["title"][0].ToLowerInvariant().Replace("<mark>", ""));
            Assert.Empty((await env.Compass.SearchAsync("products", new CompassQuery { Text = "running" })).Hits[0].Highlights);   // off unless requested
            await Assert.ThrowsAsync<InvalidQueryException>(() => env.Compass.SearchAsync("products", new CompassQuery { Text = "x", Highlight = ["brand"] }));
        }
    }

    [Fact]
    public async Task Highlight_tags_are_configurable()
    {
        await using var env = new Env(o => { o.HighlightPreTag = "[["; o.HighlightPostTag = "]]"; }); await env.StartAsync();
        await env.Seed("acme");
        using var _ = env.Tenants.Use("acme");
        var r = await env.Compass.SearchAsync("products", new CompassQuery { Text = "scarf", Highlight = ["title"] });
        Assert.Equal(["Red [[scarf]]"], r.Hits.Single().Highlights["title"]);
    }

    [Fact]
    public async Task Suggestions_complete_keywords_and_words_within_the_tenant()
    {
        await using var env = new Env(); await env.StartAsync();
        await env.Seed("acme");
        using (env.Tenants.Use("globex")) { await env.Compass.IndexAsync("products", Env.P("1", "Runway lights", "x", "runaway", "red", 1)); await env.Compass.FlushAsync(); }
        using var _ = env.Tenants.Use("acme");

        Assert.Equal(["running"], await env.Compass.SuggestAsync("products", "title", "run"));                       // "runway" belongs to another tenant
        Assert.Equal(["hiking"], await env.Compass.SuggestAsync("products", "title", "red hik"));                   // completes the last word
        Assert.Equal(["peak"], await env.Compass.SuggestAsync("products", "brand", "pe"));
        Assert.Empty(await env.Compass.SuggestAsync("products", "brand", "run"));
        Assert.Empty(await env.Compass.SuggestAsync("products", "title", "  "));
        await Assert.ThrowsAsync<InvalidQueryException>(() => env.Compass.SuggestAsync("products", "price", "1"));
        await Assert.ThrowsAsync<InvalidQueryException>(() => env.Compass.SuggestAsync("products", "nope", "1"));
    }

    [Fact]
    public async Task Bad_input_fails_with_typed_errors()
    {
        await using var env = new Env(); await env.StartAsync();
        using var _ = env.Tenants.Use("acme");
        await Assert.ThrowsAsync<QuerySyntaxException>(() => env.Compass.SearchAsync("products", new CompassQuery { Text = "(broken" }));
        await Assert.ThrowsAsync<UnknownCollectionException>(() => env.Compass.SearchAsync("ghosts", new CompassQuery()));
        await Assert.ThrowsAsync<InvalidQueryException>(() => env.Compass.SearchAsync("products", new CompassQuery { Facets = [new FacetSpec("title")] }));
    }
}
