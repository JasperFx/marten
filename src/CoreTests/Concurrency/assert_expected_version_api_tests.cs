using System;
using Marten;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace CoreTests.Concurrency;

/// <summary>
/// Call-time checks for #6093 that do not write to the database.
/// </summary>
public class assert_expected_version_api_tests
{
    [Fact]
    public void document_operations_exposes_assert_expected_version_and_revision()
    {
        typeof(IDocumentOperations).GetMethods()
            .ShouldContain(m => m.Name == nameof(IDocumentOperations.AssertExpectedVersion) && m.IsGenericMethod);
        typeof(IDocumentOperations).GetMethods()
            .ShouldContain(m => m.Name == nameof(IDocumentOperations.AssertExpectedRevision) && m.IsGenericMethod);
        typeof(IDocumentSession).GetInterfaces().ShouldContain(typeof(IDocumentOperations));
    }

    [Fact]
    public void assert_expected_version_throws_when_the_document_type_has_no_concurrency()
    {
        using var store = DocumentStore.For(opts =>
        {
            opts.Connection(ConnectionSource.ConnectionString);
            opts.DatabaseSchemaName = "assert_expected_version_api";
        });

        using var session = store.LightweightSession();
        var ex = Should.Throw<InvalidOperationException>(() =>
            session.AssertExpectedVersion(new Target { Id = Guid.NewGuid() }, Guid.NewGuid()));
        ex.Message.ShouldContain("AssertExpectedVersion");
    }
}
