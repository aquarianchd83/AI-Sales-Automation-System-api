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

    [Fact]
    public void In_memory_lists_sort_ignoring_case_and_keep_ties_in_their_order()
    {
        var rows = new[] { new Row(1, "bina", null), new Row(2, "Asha", null), new Row(3, "ASHA", null) };
        var asc = rows.SortInMemory("name", "asc", ("name", r => r.Name)).Select(r => r.Id).ToArray();
        var desc = rows.SortInMemory("name", "desc", ("name", r => r.Name)).Select(r => r.Id).ToArray();
        Assert.Equal(new[] { 2, 3, 1 }, asc);
        Assert.Equal(new[] { 1, 2, 3 }, desc);
        Assert.Equal(new[] { 1, 2, 3 }, rows.SortInMemory("password", "asc", ("name", r => r.Name)).Select(r => r.Id).ToArray());
    }
}
