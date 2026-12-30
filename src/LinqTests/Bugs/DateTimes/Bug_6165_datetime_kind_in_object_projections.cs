#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Newtonsoft;
using Marten.Services.Json;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace LinqTests.Bugs;

public class Bug6165Doc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
    public DateTime? ReopenedAt { get; set; }
    public Bug6165Child Child { get; set; } = new();
}

public class Bug6165Child
{
    public DateTime SeenAt { get; set; }
}

public class Bug6165View
{
    public DateTime CreatedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
    public DateTime? ReopenedAt { get; set; }
    public DateTime SeenAt { get; set; }
}

/// <summary>
/// #6165. Loading a document gave back a stored UTC <see cref="DateTime" /> as <see cref="DateTimeKind.Utc" />, but
/// projecting the same member into an object gave <see cref="DateTimeKind.Unspecified" />. The projection was built
/// with <c>mt_immutable_timestamp(...)</c>, a cast to <c>timestamp without time zone</c> that drops the <c>Z</c>.
/// </summary>
public partial class date_time_regressions: OneOffConfigurationsContext
{
    private static readonly DateTime CreatedAt = new(2026, 11, 23, 10, 0, 0, DateTimeKind.Utc);

    // Ticks finer than PostgreSQL's microseconds, which the timestamp cast also lost
    private static readonly DateTime ClosedAt = new DateTime(2026, 11, 24, 8, 30, 15, DateTimeKind.Utc).AddTicks(1234567);
    private static readonly DateTime SeenAt = new(2026, 11, 25, 7, 0, 0, DateTimeKind.Utc);

    private async Task<Bug6165Doc> storeOne(SerializerType serializer)
    {
        StoreOptions(opts =>
        {
            if (serializer == SerializerType.Newtonsoft)
            {
                opts.UseNewtonsoftForSerialization();
            }
            else
            {
                opts.UseSystemTextJsonForSerialization();
            }
        });

        await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Bug6165Doc));

        var doc = new Bug6165Doc
        {
            Id = Guid.NewGuid(),
            Name = "one",
            CreatedAt = CreatedAt,
            ClosedAt = ClosedAt,
            Child = new Bug6165Child { SeenAt = SeenAt }
        };

        await using var session = theStore.LightweightSession();
        session.Store(doc);
        await session.SaveChangesAsync();

        return doc;
    }

    [Theory(DisplayName = "LinqTests.Bugs.Bug_6165_datetime_kind_in_object_projections.an_anonymous_type_keeps_the_kind_the_loaded_document_has")]
    [InlineData(SerializerType.SystemTextJson)]
    [InlineData(SerializerType.Newtonsoft)]
    public async Task an_anonymous_type_keeps_the_kind_the_loaded_document_has(SerializerType serializer)
    {
        var doc = await storeOne(serializer);

        await using var query = theStore.QuerySession();
        var loaded = await query.LoadAsync<Bug6165Doc>(doc.Id);
        loaded.ShouldNotBeNull();
        loaded.CreatedAt.Kind.ShouldBe(DateTimeKind.Utc);

        var projected = await query.Query<Bug6165Doc>()
            .Where(x => x.Id == doc.Id)
            .Select(x => new { x.CreatedAt, x.ClosedAt, x.ReopenedAt, x.Child.SeenAt })
            .SingleAsync();

        projected.CreatedAt.Kind.ShouldBe(DateTimeKind.Utc);
        projected.CreatedAt.ShouldBe(CreatedAt);

        projected.ClosedAt.ShouldNotBeNull();
        projected.ClosedAt.Value.Kind.ShouldBe(DateTimeKind.Utc);
        projected.ClosedAt.Value.Ticks.ShouldBe(loaded.ClosedAt!.Value.Ticks);

        projected.ReopenedAt.ShouldBeNull();

        projected.SeenAt.Kind.ShouldBe(DateTimeKind.Utc);
        projected.SeenAt.ShouldBe(SeenAt);
    }

    [Theory(DisplayName = "LinqTests.Bugs.Bug_6165_datetime_kind_in_object_projections.a_dto_keeps_the_kind_the_loaded_document_has")]
    [InlineData(SerializerType.SystemTextJson)]
    [InlineData(SerializerType.Newtonsoft)]
    public async Task a_dto_keeps_the_kind_the_loaded_document_has(SerializerType serializer)
    {
        var doc = await storeOne(serializer);

        await using var query = theStore.QuerySession();
        var projected = await query.Query<Bug6165Doc>()
            .Where(x => x.Id == doc.Id)
            .Select(x => new Bug6165View
            {
                CreatedAt = x.CreatedAt,
                ClosedAt = x.ClosedAt,
                ReopenedAt = x.ReopenedAt,
                SeenAt = x.Child.SeenAt
            })
            .SingleAsync();

        projected.CreatedAt.Kind.ShouldBe(DateTimeKind.Utc);
        projected.CreatedAt.ShouldBe(CreatedAt);
        projected.ClosedAt!.Value.Kind.ShouldBe(DateTimeKind.Utc);
        projected.ReopenedAt.ShouldBeNull();
        projected.SeenAt.Kind.ShouldBe(DateTimeKind.Utc);
    }

    [Theory(DisplayName = "LinqTests.Bugs.Bug_6165_datetime_kind_in_object_projections.a_join_keeps_the_kind_and_ticks_on_both_sides")]
    [InlineData(SerializerType.SystemTextJson)]
    [InlineData(SerializerType.Newtonsoft)]
    public async Task a_join_keeps_the_kind_and_ticks_on_both_sides(SerializerType serializer)
    {
        var first = await storeOne(serializer);
        var second = new Bug6165Doc { Id = Guid.NewGuid(), Name = first.Name, CreatedAt = SeenAt };
        await using var session = theStore.LightweightSession();
        session.Store(second);
        await session.SaveChangesAsync();

        var outer = session.Query<Bug6165Doc>().Where(x => x.Id == first.Id);
        var inner = session.Query<Bug6165Doc>().Where(x => x.Id == second.Id);
        var projected = await outer.Join(inner, a => a.Name, b => b.Name,
            (a, b) => new { a.ClosedAt, b.CreatedAt, b.ReopenedAt }).SingleAsync();

        projected.ClosedAt!.Value.Kind.ShouldBe(DateTimeKind.Utc);
        projected.ClosedAt.Value.Ticks.ShouldBe(ClosedAt.Ticks);
        projected.CreatedAt.Kind.ShouldBe(DateTimeKind.Utc);
        projected.CreatedAt.ShouldBe(second.CreatedAt);
        projected.ReopenedAt.ShouldBeNull();

        // A bare scalar keeps the typed timestamp, as Select(x => x.CreatedAt) does outside a join
        var scalar = await outer.Join(inner, a => a.Name, b => b.Name, (a, b) => b.CreatedAt).SingleAsync();
        scalar.ShouldBe(second.CreatedAt);
        scalar.Kind.ShouldBe(DateTimeKind.Unspecified);
    }

    [Theory(DisplayName = "LinqTests.Bugs.Bug_6165_datetime_kind_in_object_projections.filtering_and_ordering_on_the_member_still_work")]
    [InlineData(SerializerType.SystemTextJson)]
    [InlineData(SerializerType.Newtonsoft)]
    public async Task filtering_and_ordering_on_the_member_still_work(SerializerType serializer)
    {
        var doc = await storeOne(serializer);

        // A DateTime member compares as timestamp without time zone, and Npgsql refuses a Utc value for that
        var from = DateTime.SpecifyKind(CreatedAt.AddHours(-1), DateTimeKind.Unspecified);
        var to = DateTime.SpecifyKind(CreatedAt.AddHours(1), DateTimeKind.Unspecified);

        await using var query = theStore.QuerySession();
        var projected = await query.Query<Bug6165Doc>()
            .Where(x => x.CreatedAt >= from && x.CreatedAt < to)
            .OrderBy(x => x.CreatedAt)
            .Select(x => new { x.Name, x.CreatedAt })
            .ToListAsync();

        projected.Single().Name.ShouldBe(doc.Name);
        projected.Single().CreatedAt.Kind.ShouldBe(DateTimeKind.Utc);
    }
}
