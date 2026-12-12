namespace Molly.Core.ModIo;

/// <summary>Reusable catalog filters. A query never holds credentials, a client, or a page of results.</summary>
public readonly record struct ModIoCatalogQuery
{
    private readonly string? _term;

    private ModIoCatalogQuery(string term)
    {
        _term = term.Length == 0 ? null : term;
        Sort = ModIoCatalogSort.Relevance;
    }

    public string Term => _term ?? string.Empty;
    public ModIoCatalogSort Sort { get; private init; }
    public ModIoApprovalCategory Category { get; private init; }

    public static ModIoCatalogQuery Search(string term)
    {
        ArgumentNullException.ThrowIfNull(term);
        return new(term.Trim());
    }

    public ModIoCatalogQuery SortBy(ModIoCatalogSort sort) => this with { Sort = sort };
    public ModIoCatalogQuery InCategory(ModIoApprovalCategory category) => this with { Category = category };

    public Task<ModIoCatalogPage> FetchAsync(ModIoClient client, int offset = 0,
        CancellationToken cancellationToken = default, bool refresh = false) =>
        client.BrowseAsync(Term, Sort, Category, offset, cancellationToken, refresh);
}
