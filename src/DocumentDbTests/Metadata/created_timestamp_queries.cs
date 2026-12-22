using System;
using Marten.Schema;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using System.Linq;
using System.Threading.Tasks;
using Marten.Linq.CreatedAt;
using Weasel.Postgresql.Tables;
using Xunit;
using Marten;

namespace DocumentDbTests.Metadata;

public class created_timestamp_queries: OneOffConfigurationsContext
{
    [Fact]
    public void creates_btree_index_for_mt_created_at()
    {
        var mapping = DocumentMapping.For<Customer>();
        var indexDefinition = mapping.Indexes.Cast<DocumentIndex>().Single(x => x.Columns.First() == SchemaConstants.CreatedAtColumn);

        indexDefinition.Method.ShouldBe(IndexMethod.btree);
    }

    #region sample_index-created-timestamp-via-attribute
    [IndexedCreatedAt]
    public class Customer
    {
        public Guid Id { get; set; }
    }
    #endregion


    // query_created_before_docs and query_created_since_docs are the shared facts created_since_ and
    // created_before_finds_the_documents_created_... in JasperFx's DocumentMetadataCompliance (jasperfx#1488), which
    // Marten runs as document_metadata_compliance.

    public created_timestamp_queries()
    {
        StoreOptions(options => options.Policies.ForAllDocuments(o => o.Metadata.CreatedAt.Enabled = true));
    }
}
