using WhatsAppSalesAutomation.Application.Common.Models;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

public class GridSortTests
{
    private record Row(int Id, string Name, DateTime? When);

    private static readonly Row[] Rows =
    {
        new(1, "Bina", new DateTime(2026, 12, 2)),
        new(2, "Asha", null),
        new(3, "Chetan", new DateTime(2026, 12, 1)),
    };

    private static int[] Sort(PagedRequest request) =>
        Rows.AsQueryable()
            .ApplySort(request, q => q.OrderByDescending(r => r.Id), r => r.Id,
                ("name", r => r.Name),
                ("when", r => r.When))
            .Select(r => r.Id).ToArray();

    [Fact]
    public void No_sort_keeps_the_default_order() =>
        Assert.Equal(new[] { 3, 2, 1 }, Sort(new PagedRequest()));

    [Fact]
    public void Ascending_and_descending_follow_the_column()
    {
        Assert.Equal(new[] { 2, 1, 3 }, Sort(new PagedRequest { SortBy = "name", SortDir = "asc" }));
        Assert.Equal(new[] { 3, 1, 2 }, Sort(new PagedRequest { SortBy = "name", SortDir = "desc" }));
    }

    [Fact]
    public void Dates_sort_by_the_real_value() =>
        Assert.Equal(new[] { 2, 3, 1 }, Sort(new PagedRequest { SortBy = "when", SortDir = "asc" }));

    [Fact]
    public void Unknown_column_falls_back_to_the_default_order() =>
        Assert.Equal(new[] { 3, 2, 1 }, Sort(new PagedRequest { SortBy = "password", SortDir = "asc" }));
}
