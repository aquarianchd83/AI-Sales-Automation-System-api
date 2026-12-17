using System.Linq.Expressions;

namespace WhatsAppSalesAutomation.Application.Common.Models;

/// <summary>Click-to-sort for paged grids. Only the columns a grid lists can be sorted, so a request never reaches an arbitrary property.</summary>
public static class SortExtensions
{
    /// <summary>
    /// Orders by the column named in <see cref="PagedRequest.SortBy"/> when the grid lists it in <paramref name="columns"/>, then by
    /// <paramref name="tieBreak"/> so rows with equal values keep a stable order across pages. When no (or an unknown) column is
    /// asked for, the grid's <paramref name="defaultOrder"/> applies unchanged.
    /// </summary>
    public static IOrderedQueryable<T> ApplySort<T>(
        this IQueryable<T> query,
        PagedRequest request,
        Func<IQueryable<T>, IOrderedQueryable<T>> defaultOrder,
        Expression<Func<T, object?>> tieBreak,
        params (string Key, Expression<Func<T, object?>> Value)[] columns)
    {
        var sortBy = request.SortBy?.Trim();
        if (string.IsNullOrEmpty(sortBy))
            return defaultOrder(query);

        foreach (var (key, value) in columns)
        {
            if (!string.Equals(key, sortBy, StringComparison.OrdinalIgnoreCase)) continue;

            var descending = string.Equals(request.SortDir, "desc", StringComparison.OrdinalIgnoreCase);
            var ordered = descending ? query.OrderByDescending(value) : query.OrderBy(value);
            return ordered.ThenBy(tieBreak);
        }

        return defaultOrder(query);
    }
}
