using System;
using Marten;
using Marten.Schema;
using Weasel.Postgresql.Tables.Indexes;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Bugs;

/// <summary>
/// #6450. A full-text or ngram index given the name of another index through its configuration callback was
/// accepted, and the migration then stopped with 42P07. Index() already refused a duplicate name up front; the
/// name set inside a search index's callback was not checked. Every index's name is now checked once the
/// mapping is complete.
/// </summary>
public partial class index_regressions
{
    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6450_search_index_name_collision.full_text_index_named_like_another_index_is_refused")]
    public void full_text_index_named_like_another_index_is_refused()
    {
        StoreOptions(opts => opts.Schema.For<Bug6450Doc>()
            .Index(x => x.Name)
            .FullTextIndex((Action<FullTextIndexDefinition>)(idx => idx.Name = "mt_doc_bug6450doc_idx_name"), x => x.Description));

        var ex = Should.Throw<Exception>(() => theStore.Options.Storage.MappingFor(typeof(Bug6450Doc)));
        ex.Message.ShouldContain("mt_doc_bug6450doc_idx_name");
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6450_search_index_name_collision.ngram_index_named_like_another_index_is_refused")]
    public void ngram_index_named_like_another_index_is_refused()
    {
        StoreOptions(opts => opts.Schema.For<Bug6450Doc>()
            .Index(x => x.Name)
            .NgramIndex((Action<NgramIndex>)(idx => idx.Name = "mt_doc_bug6450doc_idx_name"), x => x.Description));

        var ex = Should.Throw<Exception>(() => theStore.Options.Storage.MappingFor(typeof(Bug6450Doc)));
        ex.Message.ShouldContain("mt_doc_bug6450doc_idx_name");
    }
}

public class Bug6450Doc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
}
