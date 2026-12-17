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
        => query.ApplySort(request.SortBy, request.SortDir, defaultOrder, tieBreak, columns);

    /// <summary>Same as the <see cref="PagedRequest"/> overload, for queries that carry SortBy/SortDir themselves (positional records).</summary>
    public static IOrderedQueryable<T> ApplySort<T>(
        this IQueryable<T> query,
        string? sortByRaw,
        string? sortDir,
        Func<IQueryable<T>, IOrderedQueryable<T>> defaultOrder,
        Expression<Func<T, object?>> tieBreak,
        params (string Key, Expression<Func<T, object?>> Value)[] columns)
    {
        var sortBy = sortByRaw?.Trim();
        if (string.IsNullOrEmpty(sortBy))
            return defaultOrder(query);

        foreach (var (key, value) in columns)
        {
            if (!string.Equals(key, sortBy, StringComparison.OrdinalIgnoreCase)) continue;

            var descending = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
            var ordered = descending ? query.OrderByDescending(value) : query.OrderBy(value);
            return ordered.ThenBy(tieBreak);
        }

        return defaultOrder(query);
    }

    /// <summary>
    /// Click-to-sort for lists that are already in memory (a log file, or rows with computed columns). Same rules as the query
    /// version: only listed columns sort, text sorts ignoring case, and rows with equal values keep the default order.
    /// </summary>
    public static List<T> SortInMemory<T>(
        this IEnumerable<T> rows,
        string? sortByRaw,
        string? sortDir,
        params (string Key, Func<T, object?> Value)[] columns)
    {
        var list = rows.ToList();
        var sortBy = sortByRaw?.Trim();
        if (string.IsNullOrEmpty(sortBy))
            return list;

        foreach (var (key, value) in columns)
        {
            if (!string.Equals(key, sortBy, StringComparison.OrdinalIgnoreCase)) continue;

            var descending = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
            var comparer = Comparer<object?>.Create(CompareValues);
            // OrderBy is stable, so equal values stay in the order the list already had.
            return (descending ? list.OrderByDescending(value, comparer) : list.OrderBy(value, comparer)).ToList();
        }

        return list;
    }

    private static int CompareValues(object? a, object? b)
    {
        if (a is null) return b is null ? 0 : -1;
        if (b is null) return 1;
        if (a is string sa && b is string sb) return string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
        return a is IComparable ca ? ca.CompareTo(b) : 0;
    }
}
