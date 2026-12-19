# Compass

Tenant-scoped business search: relevance ranking, facets, highlighting and suggestions, built on Cistern and Strata.

Compass always searches the **caller's own tenant**. It never searches across tenants, not even for a superadmin; that is Lens's job.

Use it for product search boxes, filtered listings and autocomplete.

## Install

```bash
dotnet add package abderrelmsd.Compass
```

## Quick start

```csharp
services.AddCistern(o => o.Collections.Add(products)); services.AddStrata(); services.AddCompass();

// the tenant comes from Bedrock's ambient context
await compass.IndexAsync("products", new IndexDocument("sku-1", json));
var result = await compass.SearchAsync("products", new CompassQuery
{
    Text = "red running -sandals",
    Filters = [SearchFilter.Eq("brand", "acme")],
    Facets = [new FacetSpec("brand"), new FacetSpec("color")],     // counts; a facet ignores its own filter
    Highlight = ["title", "description"],                            // <mark>...</mark>, HTML-escaped
    Page = 1, PageSize = 20,
});
// result.Hits[i].Highlights["title"][0]  ->  "<mark>Red</mark> <mark>running</mark> shoes"
var completions = await compass.SuggestAsync("products", "title", "run");
```

## Tenant isolation

There is **no tenant parameter anywhere** in Compass. The only source of the tenant is Bedrock's ambient context, read in one private method. If there is no tenant, including when only the system context is active, every call throws `TenantContextMissingException`. Reserved partition ids (`_platform` by default, where Lens keeps telemetry) are refused outright. Below Compass, Cistern also filters on tenant and, on Postgres, applies RLS, so isolation holds even if a bug slipped past this layer.

## Search

Hits come from Strata, so you get its query language (`"red running -sandals"`), filters, sorting, pages and store-provided relevance. Compass adds the presentation features Strata leaves out.

**Facets.** Counts per value of a keyword field, from the same query and filters. Facets are *disjunctive*: a facet ignores the filters on its own field and marks the currently filtered values `Selected`, so a UI can show "brand: acme (selected), peak, nord" rather than collapsing to the chosen value. Other facets and the hits respect all filters.

**Highlighting.** Opt-in per request (`Highlight = ["title"]`, or `["*"]` for every text field). Source text is HTML-encoded before the marker tags are inserted, so snippets can be rendered as HTML without XSS. Matching mirrors the query language: words, phrases (as one span) and prefixes; negated terms are never highlighted. Fragments are cut around matches (`FragmentSize`, `MaxFragments`) with ellipses. Highlighting matches literal tokens and does not stem, so with a stemming language a stemmed hit can lack a marker. The regexes run with a timeout.

**Suggestions.** `SuggestAsync` completes keyword fields from the tenant's most common values, and text fields by completing the last word of the input from the best prefix matches, all inside the ambient tenant.

## Indexing helpers

`IndexAsync`, `IndexManyAsync`, `RemoveAsync`, `PurgeAsync` (offboarding or erasure) and `FlushAsync` also act on the ambient tenant, so product code never passes a tenant id that could be wrong.

## Configuration

Section `Compass`.

| Option | Default | Meaning |
|---|---|---|
| `ReservedTenantIds` | `_platform` | Tenant ids Compass refuses |
| `HighlightPreTag` / `HighlightPostTag` | `<mark>` / `</mark>` | Highlight markers |
| `FragmentSize` | `160` | Characters per highlight fragment |
| `MaxFragments` | `3` | Fragments per field |
| `MaxFacetSize` | `50` | Most buckets per facet |

## Depends on

Cistern, Strata, Bedrock.
