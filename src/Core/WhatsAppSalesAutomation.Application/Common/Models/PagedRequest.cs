namespace WhatsAppSalesAutomation.Application.Common.Models;

/// <summary>Bindable from query string, e.g. <c>?page=2&amp;pageSize=50&amp;search=john</c>.</summary>
public record PagedRequest
{
    private const int MaxPageSize = 100;
    private const int DefaultPageSize = 20;

    private int _page = 1;
    private int _pageSize = DefaultPageSize;

    public int Page
    {
        get => _page;
        init => _page = value > 0 ? value : 1;
    }

    public int PageSize
    {
        get => _pageSize;
        init => _pageSize = value is > 0 and <= MaxPageSize ? value : DefaultPageSize;
    }

    public string? Search { get; init; }

    /// <summary>The column the user clicked to sort by (a grid's own column key). Unknown or empty keeps the grid's default order.</summary>
    public string? SortBy { get; init; }

    /// <summary><c>desc</c> sorts high to low; anything else is ascending.</summary>
    public string? SortDir { get; init; }
}
