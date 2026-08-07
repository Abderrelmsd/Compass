using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Bedrock;
using Cistern;
using Strata;

namespace Compass;

public sealed class CompassOptions
{
    public const string SectionName = "Compass";
    /// <summary>Tenant ids Compass refuses outright — partitions that hold non-tenant data (Lens' platform telemetry).</summary>
    public List<string> ReservedTenantIds { get; set; } = ["_platform"];
    public string HighlightPreTag { get; set; } = "<mark>";
    public string HighlightPostTag { get; set; } = "</mark>";
    public int FragmentSize { get; set; } = 160;
    public int MaxFragments { get; set; } = 3;
    public int MaxFacetSize { get; set; } = 50;
}

/// <summary>What to search for. Compass always searches the caller's own tenant — there is no tenant parameter.</summary>
public sealed class CompassQuery
{
    /// <summary>The Strata query language (<see cref="QueryDsl"/>): words, phrases, OR/NOT, <c>field:term</c>, <c>prefix*</c>.</summary>
    public string? Text { get; init; }
    public IReadOnlyList<SearchFilter> Filters { get; init; } = [];
    /// <summary>Keyword/Boolean fields to count. A facet whose field is also filtered ignores its own filter, so users can see the alternatives they could switch to.</summary>
    public IReadOnlyList<FacetSpec> Facets { get; init; } = [];
    /// <summary>Text fields to build highlighted snippets for. Default: none (highlighting costs CPU); <c>["*"]</c> = every text field.</summary>
    public IReadOnlyList<string> Highlight { get; init; } = [];
    public IReadOnlyList<SortSpec> Sort { get; init; } = [];
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;
}

public sealed record CompassHit(string Id, double Score, JsonObject Source, IReadOnlyDictionary<string, IReadOnlyList<string>> Highlights);

/// <param name="Selected">This value is currently filtered on.</param>
public sealed record CompassFacetBucket(string Value, long Count, bool Selected);
public sealed record CompassFacet(string Field, IReadOnlyList<CompassFacetBucket> Buckets);

public sealed record CompassResult(long Total, IReadOnlyList<CompassHit> Hits, IReadOnlyList<CompassFacet> Facets, int Page, int PageSize)
{
    public int TotalPages => PageSize <= 0 ? 0 : (int)((Total + PageSize - 1) / PageSize);
}

/// <summary>Tenant-scoped business-data search. Acts on the ambient Bedrock tenant and refuses to run without one — including inside the system context.</summary>
public interface ICompass
{
    /// <exception cref="TenantContextMissingException">No ambient tenant (or only the system context).</exception>
    Task<CompassResult> SearchAsync(string collection, CompassQuery query, CancellationToken cancellationToken = default);

    /// <summary>Autocomplete: distinct values of a Keyword field, or words of a Text field, starting with <paramref name="prefix"/> among the best matches.</summary>
    Task<IReadOnlyList<string>> SuggestAsync(string collection, string field, string prefix, int max = 8, CancellationToken cancellationToken = default);

    ValueTask IndexAsync(string collection, IndexDocument document, CancellationToken cancellationToken = default);
    ValueTask IndexManyAsync(string collection, IEnumerable<IndexDocument> documents, CancellationToken cancellationToken = default);
    ValueTask RemoveAsync(string collection, string documentId, CancellationToken cancellationToken = default);
    /// <summary>Removes every document the current tenant has in the collection (offboarding, erasure).</summary>
    Task<long> PurgeAsync(string collection, CancellationToken cancellationToken = default);
    Task FlushAsync(CancellationToken cancellationToken = default);
}

internal sealed class CompassService(IStrata strata, ISearchBackend backend, IIndexWriter writer, ICollectionRegistry collections, ITenantContext tenant, IOptions<CompassOptions> options) : ICompass
{
    private readonly CompassOptions _o = options.Value;

    /// <summary>The single place a tenant id is obtained: the ambient context, never a caller argument.</summary>
    private string Tenant()
    {
        if (tenant.TenantId is not { Length: > 0 } id) throw new TenantContextMissingException();
        if (_o.ReservedTenantIds.Contains(id, StringComparer.Ordinal)) throw new TenantViolationException($"Tenant id '{id}' is reserved and cannot be searched through Compass.");
        return id;
    }

    public async Task<CompassResult> SearchAsync(string collection, CompassQuery q, CancellationToken ct = default)
    {
        var tenantId = Tenant();
        var def = collections.Get(collection);
        var page = await strata.SearchAsync(tenantId, collection, q.Text, q.Filters, new Pagination(q.Page, q.PageSize), q.Sort.Count > 0 ? q.Sort : null, ct);

        var terms = q.Highlight.Count > 0 ? HighlightTerms(q.Text) : [];
        var fields = q.Highlight.Count == 0 ? [] : q.Highlight.Contains("*") ? def.TextFields.Select(f => f.Name).ToList() : [.. q.Highlight];
        foreach (var f in fields) if (def.Field(f) is not { Type: FieldType.Text }) throw new InvalidQueryException($"Cannot highlight '{f}': it is not a text field of '{collection}'.");

        var hits = page.Hits.Select(h => new CompassHit(h.Id, h.Score, h.Source, terms.Count == 0 ? new Dictionary<string, IReadOnlyList<string>>() : Highlighter.Build(h.Source, fields, terms, _o))).ToList();
        var facets = q.Facets.Count == 0 ? [] : await FacetsAsync(tenantId, collection, def, q, ct);
        return new CompassResult(page.Total, hits, facets, page.Page, page.PageSize);
    }

    private async Task<IReadOnlyList<CompassFacet>> FacetsAsync(string tenantId, string collection, CollectionDefinition def, CompassQuery q, CancellationToken ct)
    {
        var node = QueryDsl.Parse(q.Text);
        var result = new List<CompassFacet>();
        foreach (var f in q.Facets)
        {
            // disjunctive: a facet ignores the filters on its own field
            var others = q.Filters.Where(x => x.Field != f.Field).ToList();
            var response = await backend.FacetsAsync(new SearchRequest(tenantId, collection) { Query = node, Filters = others }, [f with { Size = Math.Clamp(f.Size, 1, _o.MaxFacetSize) }], def, ct);
            var selected = q.Filters.Where(x => x.Field == f.Field && x.Op is FilterOp.Eq or FilterOp.In).SelectMany(x => x.Values).Select(v => v?.ToString()).ToHashSet();
            result.Add(new CompassFacet(f.Field, [.. response.Facets[f.Field].Select(b => new CompassFacetBucket(b.Value, b.Count, selected.Contains(b.Value)))]));
        }
        return result;
    }

    public async Task<IReadOnlyList<string>> SuggestAsync(string collection, string field, string prefix, int max = 8, CancellationToken ct = default)
    {
        var tenantId = Tenant();
        var def = collections.Get(collection);
        var fd = def.Field(field) ?? throw new InvalidQueryException($"Unknown field '{field}'.");
        prefix = prefix.Trim();
        if (prefix.Length == 0) return [];

        if (fd.Type == FieldType.Keyword)
        {
            // keyword values can't be prefix-searched by the text query language, so take the tenant's most common values and filter
            var response = await backend.FacetsAsync(new SearchRequest(tenantId, collection), [new FacetSpec(field, _o.MaxFacetSize * 20)], def, ct);
            return [.. response.Facets[field].Where(b => b.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Take(max).Select(b => b.Value)];
        }
        if (fd.Type != FieldType.Text) throw new InvalidQueryException($"Cannot suggest from {fd.Type} field '{field}'.");

        var last = Regex.Match(prefix, @"[\p{L}\p{N}]+$");
        if (!last.Success) return [];
        var page = await strata.SearchAsync(tenantId, collection, $"{field}:{last.Value}*", pagination: new Pagination(1, 50), cancellationToken: ct);
        var seen = new List<string>();
        foreach (var hit in page.Hits)
            foreach (Match w in Regex.Matches(hit.Source[field]?.ToString() ?? "", @"[\p{L}\p{N}]+"))
                if (w.Value.StartsWith(last.Value, StringComparison.OrdinalIgnoreCase) && !seen.Contains(w.Value.ToLowerInvariant())) seen.Add(w.Value.ToLowerInvariant());
        return [.. seen.Take(max)];
    }

    private static List<string> HighlightTerms(string? text) => text is null ? [] : [.. QueryDsl.PositiveTerms(QueryDsl.Parse(text))];

    public ValueTask IndexAsync(string collection, IndexDocument d, CancellationToken ct = default) => writer.IndexDocumentAsync(Tenant(), collection, d, ct);
    public ValueTask IndexManyAsync(string collection, IEnumerable<IndexDocument> docs, CancellationToken ct = default) => writer.IndexDocumentsAsync(Tenant(), collection, docs, ct);
    public ValueTask RemoveAsync(string collection, string id, CancellationToken ct = default) => writer.DeleteDocumentAsync(Tenant(), collection, id, ct);
    public Task<long> PurgeAsync(string collection, CancellationToken ct = default) => writer.DeleteWhereAsync(Tenant(), collection, [], ct);
    public Task FlushAsync(CancellationToken ct = default) => writer.FlushAsync(ct);
}

/// <summary>Builds highlighted snippets. Source text is HTML-escaped before markers are inserted, so highlighted output is safe to render as HTML.</summary>
internal static class Highlighter
{
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Build(JsonObject source, IReadOnlyList<string> fields, IReadOnlyList<string> terms, CompassOptions o)
    {
        var patterns = terms.Select(ToPattern).Where(p => p is not null).ToList();
        var result = new Dictionary<string, IReadOnlyList<string>>();
        if (patterns.Count == 0) return result;
        var combined = new Regex(string.Join("|", patterns), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

        foreach (var f in fields)
        {
            if (source[f] is not { } node) continue;
            var text = node is JsonArray arr ? string.Join(" ", arr.Select(x => x?.ToString() ?? "")) : node.ToString();
            var matches = SafeMatches(combined, text);
            if (matches.Count == 0) continue;
            result[f] = Fragments(text, matches, o);
        }
        return result;
    }

    private static List<Match> SafeMatches(Regex r, string text)
    {
        try { return [.. r.Matches(text).Cast<Match>()]; } catch (RegexMatchTimeoutException) { return []; }
    }

    private static string? ToPattern(string term)
    {
        if (term.StartsWith('"'))
        {
            var words = Regex.Matches(term.Trim('"'), @"[\p{L}\p{N}]+").Select(m => Regex.Escape(m.Value)).ToList();
            return words.Count == 0 ? null : @"(?<![\p{L}\p{N}])" + string.Join(@"[^\p{L}\p{N}]+", words) + @"(?![\p{L}\p{N}])";
        }
        var prefix = term.EndsWith('*');
        var tokens = Regex.Matches(term.TrimEnd('*'), @"[\p{L}\p{N}]+").Select(m => Regex.Escape(m.Value)).ToList();
        if (tokens.Count == 0) return null;
        return "(?:" + string.Join("|", tokens.Select((t, i) => @"(?<![\p{L}\p{N}])" + t + (prefix && i == tokens.Count - 1 ? @"[\p{L}\p{N}]*" : @"(?![\p{L}\p{N}])"))) + ")";
    }

    private static IReadOnlyList<string> Fragments(string text, List<Match> matches, CompassOptions o)
    {
        var fragments = new List<string>();
        var window = Math.Max(20, o.FragmentSize);
        var i = 0;
        while (i < matches.Count && fragments.Count < o.MaxFragments)
        {
            var first = matches[i];
            var start = Math.Max(0, first.Index - window / 4);
            var end = Math.Min(text.Length, start + window);
            var inside = matches.Skip(i).TakeWhile(m => m.Index + m.Length <= end).ToList();
            if (inside.Count == 0) inside = [first];
            end = Math.Max(end, first.Index + first.Length);

            var sb = new StringBuilder();
            if (start > 0) sb.Append('…');
            var cursor = start;
            foreach (var m in inside)
            {
                if (m.Index < cursor) continue;
                sb.Append(WebUtility.HtmlEncode(text[cursor..m.Index])).Append(o.HighlightPreTag).Append(WebUtility.HtmlEncode(m.Value)).Append(o.HighlightPostTag);
                cursor = m.Index + m.Length;
            }
            sb.Append(WebUtility.HtmlEncode(text[cursor..end]));
            if (end < text.Length) sb.Append('…');
            fragments.Add(sb.ToString());
            i += inside.Count;
        }
        return fragments;
    }
}

public static class ServiceCollectionExtensions
{
    /// <summary>Registers <see cref="ICompass"/>. Requires Cistern + Strata (search) and Bedrock's tenant context.</summary>
    public static IServiceCollection AddCompass(this IServiceCollection services, Action<CompassOptions>? configure = null)
    {
        var o = services.AddOptions<CompassOptions>();
        if (configure is not null) o.Configure(configure);
        services.TryAddSingleton<ICompass, CompassService>();
        return services;
    }
}
