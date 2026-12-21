using System;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace CoreTests.Concurrency;

/// <summary>
/// Call-time checks for #6285 that do not need a successful round trip. Store construction
/// still uses the test connection string; these facts do not call SaveChanges.
/// </summary>
public class delete_expected_version_api_tests
{
    [Fact]
    public void document_operations_exposes_delete_expected_version_and_revision()
    {
        typeof(IDocumentOperations).GetMethods()
            .ShouldContain(m => m.Name == nameof(IDocumentOperations.DeleteExpectedVersion) && m.IsGenericMethod);
        typeof(IDocumentOperations).GetMethods()
            .ShouldContain(m => m.Name == nameof(IDocumentOperations.DeleteExpectedRevision) && m.IsGenericMethod);
    }

    [Fact]
    public void delete_expected_version_throws_when_the_document_type_has_no_concurrency()
    {
        using var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = "delete_expected_version_api";
        });

        using var session = store.LightweightSession();
        var ex = Should.Throw<InvalidOperationException>(() =>
            session.DeleteExpectedVersion(new Target { Id = Guid.NewGuid() }, Guid.NewGuid()));
        ex.Message.ShouldContain("DeleteExpectedVersion");
    }
}
