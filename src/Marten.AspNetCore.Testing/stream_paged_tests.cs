using System;
using System.Linq;
using System.Threading.Tasks;
using Alba;
using IssueService.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Marten.AspNetCore.Testing;

/// <summary>
/// Alba-based tests for <see cref="StreamPaged{T}"/> executing against a plain
/// Minimal API endpoint (no Wolverine required).
/// </summary>
[Collection("integration")]
public class stream_paged_tests: IntegrationContext
{
    private readonly IAlbaHost theHost;

    public stream_paged_tests(AppFixture fixture) : base(fixture)
    {
        theHost = fixture.Host;
    }

    private class PagedEnvelope<T>
    {
        public int PageNumber { get; set; }
        public int PageSize { get; set; }
        public int TotalItemCount { get; set; }
        public int PageCount { get; set; }
        public bool HasNextPage { get; set; }
        public bool HasPreviousPage { get; set; }
        public T[] Items { get; set; }
    }

    private async Task seedOpenIssues(int count, string prefix)
    {
        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        for (var i = 0; i < count; i++)
        {
            session.Store(new Issue { Description = $"{prefix}_{i:D3}", Open = true });
        }

        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task empty_result_set_on_page_beyond_first_reports_has_previous_page()
    {
        var result = await theHost.Scenario(s =>
        {
            s.Get.Url("/minimal/issues/paged/2/10");
            s.StatusCodeShouldBe(200);
        });

        var envelope = result.ReadAsJson<PagedEnvelope<Issue>>();

        envelope.TotalItemCount.ShouldBe(0);
        envelope.HasPreviousPage.ShouldBeTrue();
        envelope.HasNextPage.ShouldBeFalse();
        envelope.Items.Length.ShouldBe(0);
    }

    [Fact]
    public async Task page_beyond_end_of_nonempty_set()
    {
        await seedOpenIssues(10, "beyond_" + Guid.NewGuid().ToString("N")[..8]);

        // Offset 12 > 10 rows: zero rows returned, so count(*) OVER() reports 0 even though
        // items exist. Documents the same window-function limitation as PagedList.
        var result = await theHost.Scenario(s =>
        {
            s.Get.Url("/minimal/issues/paged/5/3");
            s.StatusCodeShouldBe(200);
        });

        var envelope = result.ReadAsJson<PagedEnvelope<Issue>>();

        envelope.Items.Length.ShouldBe(0);
        envelope.TotalItemCount.ShouldBe(0);
        envelope.HasNextPage.ShouldBeFalse();
        envelope.HasPreviousPage.ShouldBeTrue();
    }

    [Fact]
    public async Task items_are_in_expected_order_across_pages()
    {
        var prefix = "order_" + Guid.NewGuid().ToString("N")[..8];
        await seedOpenIssues(10, prefix);

        var page1 = await theHost.Scenario(s => s.Get.Url("/minimal/issues/paged/1/5"));
        var page2 = await theHost.Scenario(s => s.Get.Url("/minimal/issues/paged/2/5"));

        var envelope1 = page1.ReadAsJson<PagedEnvelope<Issue>>();
        var envelope2 = page2.ReadAsJson<PagedEnvelope<Issue>>();

        var allDescriptions = envelope1.Items.Select(x => x.Description)
            .Concat(envelope2.Items.Select(x => x.Description))
            .ToArray();

        allDescriptions.ShouldBe(allDescriptions.OrderBy(x => x).ToArray());
        allDescriptions.Distinct().Count().ShouldBe(10);
    }
}
