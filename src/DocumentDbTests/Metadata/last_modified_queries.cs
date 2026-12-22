using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Linq.LastModified;
using Marten.Schema;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Weasel.Postgresql.Tables;
using Xunit;

namespace DocumentDbTests.Metadata;

public class last_modified_queries: IntegrationContext
{
    [Fact]
    public void creates_btree_index_for_mt_last_modified()
    {
        var mapping = DocumentMapping.For<Customer>();
        var indexDefinition = mapping.Indexes.Cast<DocumentIndex>().Single(x => x.Columns.First() == SchemaConstants.LastModifiedColumn);

        indexDefinition.Method.ShouldBe(IndexMethod.btree);
    }

    #region sample_index-last-modified-via-attribute
    [IndexedLastModified]
    public class Customer
    {
        public Guid Id { get; set; }
    }
    #endregion


    #region sample_last_modified_queries

    public async Task sample_usage(IQuerySession session)
    {
        var fiveMinutesAgo = DateTime.UtcNow.AddMinutes(-5);
        var tenMinutesAgo = DateTime.UtcNow.AddMinutes(-10);

        // Query for documents modified between 5 and 10 minutes ago
        var recents = await session.Query<Target>()
            .Where(x => x.ModifiedSince(tenMinutesAgo))
            .Where(x => x.ModifiedBefore(fiveMinutesAgo))
            .ToListAsync();
    }

    #endregion


    // query_modified_since_docs and query_modified_before_docs are the shared facts modified_since_ and
    // modified_before_finds_the_documents_... in JasperFx's DocumentMetadataCompliance (jasperfx#1488), which Marten
    // runs as document_metadata_compliance.

    public last_modified_queries(DefaultStoreFixture fixture) : base(fixture)
    {
    }
}
