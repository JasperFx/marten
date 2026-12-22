#nullable enable
using System;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Marten.Exceptions;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace EventSourcingTests.Dcb;

/// <summary>
/// #6227. A projected document whose id is a type Marten can't use as a document identity, most naturally a
/// <c>record</c> class tag used as the identity of <c>MultiStreamProjection&lt;TDoc, TTag&gt;</c>, failed at store
/// construction with an <see cref="ArgumentNullException" /> from inside the validation that was trying to say so.
/// The validation now says which type, why, and what to use instead. Nothing new is supported: a
/// <c>record struct</c> tag was, and still is, the way to use the tag type itself as the identity.
/// </summary>
public partial class dcb_boundary_regressions: OneOffConfigurationsContext
{
    private Exception storeBuildFailure(Action<StoreOptions> configure)
    {
        var ex = Should.Throw<Exception>(() => StoreOptions(configure));

        // The point of #6227: never the ArgumentNullException from formatting the old message
        ex.ShouldNotBeOfType<ArgumentNullException>();

        return ex;
    }

    private string validationMessageFor(Action<StoreOptions> configure)
    {
        var ex = storeBuildFailure(configure);
        ex.ShouldBeAssignableTo<InvalidProjectionException>();

        return ex.Message;
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6227_projection_identity_marten_cannot_use.a_record_class_tag_as_a_multi_stream_identity_fails_with_a_clear_message")]
    public void a_record_class_tag_as_a_multi_stream_identity_fails_with_a_clear_message()
    {
        var message = validationMessageFor(opts =>
        {
            opts.Events.RegisterTagType<ProbeTag>();
            opts.Projections.Add<ProbeByTagTypeProjection>(ProjectionLifecycle.Inline);
        });

        message.ShouldContain(typeof(ProbeDoc).FullNameInCode());
        message.ShouldContain($"{typeof(ProbeTag).FullNameInCode()} is a class");
        message.ShouldContain("strong-typed identifier has to be a struct");
        message.ShouldContain($"record struct {typeof(ProbeTag).Name}");
        message.ShouldContain("the Guid it wraps");
        message.ShouldContain("https://martendb.io/documents/identity#strong-typed-identifiers");
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6227_projection_identity_marten_cannot_use.a_record_struct_tag_as_a_multi_stream_identity_still_works")]
    public void a_record_struct_tag_as_a_multi_stream_identity_still_works()
    {
        StoreOptions(opts =>
        {
            opts.Events.RegisterTagType<ProbeStructTag>();
            opts.Projections.Add<ProbeByStructTagProjection>(ProjectionLifecycle.Inline);
        });

        theStore.Options.Storage.MappingFor(typeof(ProbeStructDoc)).IdType.ShouldBe(typeof(ProbeStructTag));
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6227_projection_identity_marten_cannot_use.a_record_class_id_on_a_single_stream_aggregate_fails_with_a_clear_message")]
    public void a_record_class_id_on_a_single_stream_aggregate_fails_with_a_clear_message()
    {
        // A single-stream projection registers its aggregate as a document, so the document's own validation
        // finds the missing id first
        var ex = storeBuildFailure(opts =>
        {
            opts.Projections.Add<ProbeSingleStreamProjection>(ProjectionLifecycle.Inline);
        });

        ex.ShouldBeOfType<InvalidDocumentException>();
        var message = ex.Message;

        message.ShouldContain(typeof(ProbeDoc).FullNameInCode());
        message.ShouldContain($"{typeof(ProbeTag).FullNameInCode()} is a class");
        message.ShouldContain("strong-typed identifier has to be a struct");
        message.ShouldContain($"record struct {typeof(ProbeTag).Name}");
        message.ShouldContain("https://martendb.io/documents/identity#strong-typed-identifiers");
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6227_projection_identity_marten_cannot_use.a_record_class_id_on_a_plain_document_says_why_it_has_no_id")]
    public void a_record_class_id_on_a_plain_document_says_why_it_has_no_id()
    {
        StoreOptions(opts => opts.Schema.For<ProbeDoc>());

        // A plain document is validated when a session first touches it
        var ex = Should.Throw<InvalidDocumentException>(() =>
            theSession.Store(new ProbeDoc { Id = new ProbeTag(Guid.NewGuid()) }));

        ex.Message.ShouldContain("Could not determine an 'id/Id' field or property");
        ex.Message.ShouldContain($"record struct {typeof(ProbeTag).Name}");
    }

    [Fact(DisplayName = "EventSourcingTests.Dcb.Bug_6227_projection_identity_marten_cannot_use.a_multi_stream_document_with_no_id_at_all_fails_with_a_clear_message")]
    public void a_multi_stream_document_with_no_id_at_all_fails_with_a_clear_message()
    {
        var message = validationMessageFor(opts =>
        {
            opts.Projections.Add<ProbeNoIdProjection>(ProjectionLifecycle.Inline);
        });

        message.ShouldContain(typeof(ProbeNoIdDoc).FullNameInCode());
        message.ShouldContain("has no identity Marten can use");
        message.ShouldContain("https://martendb.io/documents/identity");
    }

    public record ProbeTag(Guid Value);

    public record struct ProbeStructTag(Guid Value);

    public record ProbeHappened(Guid Id);

    public class ProbeDoc
    {
        public ProbeTag Id { get; set; } = null!;
        public int Count { get; set; }
    }

    public class ProbeStructDoc
    {
        public ProbeStructTag Id { get; set; }
        public int Count { get; set; }
    }

    public class ProbeNoIdDoc
    {
        public int Count { get; set; }
    }

    public class ProbeByTagTypeProjection: MultiStreamProjection<ProbeDoc, ProbeTag>
    {
        public ProbeByTagTypeProjection() => IdentityFromTag<ProbeTag>();

        public void Apply(ProbeHappened e, ProbeDoc d) => d.Count++;
    }

    public class ProbeByStructTagProjection: MultiStreamProjection<ProbeStructDoc, ProbeStructTag>
    {
        public ProbeByStructTagProjection() => IdentityFromTag<ProbeStructTag>();

        public void Apply(ProbeHappened e, ProbeStructDoc d) => d.Count++;
    }

    public class ProbeSingleStreamProjection: SingleStreamProjection<ProbeDoc, Guid>
    {
        public void Apply(ProbeHappened e, ProbeDoc d) => d.Count++;
    }

    public class ProbeNoIdProjection: MultiStreamProjection<ProbeNoIdDoc, Guid>
    {
        public ProbeNoIdProjection() => Identity<ProbeHappened>(e => e.Id);

        public void Apply(ProbeHappened e, ProbeNoIdDoc d) => d.Count++;
    }
}
