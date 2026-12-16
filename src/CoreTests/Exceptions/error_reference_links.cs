using System;
using System.Collections.Generic;
using System.IO;
using JasperFx;
using Marten.Exceptions;
using Npgsql;
using Shouldly;
using Xunit;

namespace CoreTests.Exceptions;

/// <summary>
///     #6223. Marten's own exceptions link to their page in Marten's error reference, through <c>HelpLink</c> and as
///     the last line of the message, and every page they link to exists.
/// </summary>
public class error_reference_links
{
    public static IEnumerable<object[]> Exceptions()
    {
        var inner = new InvalidOperationException("the original failure");

        yield return [MartenErrorReference.BadLinq("Marten can't translate this"), "bad-linq-expression-exception"];
        yield return [new MartenCommandException(null, new NpgsqlException("boom")), "marten-command-exception"];
        yield return [new MartenCommandException(null, new NpgsqlException("boom"), "prefix"), "marten-command-exception"];
        yield return [new ConcurrentUpdateException(inner), "concurrent-update-exception"];
        yield return [new SessionTransactionUnusableException("the transaction is aborted.", inner), "session-transaction-unusable-exception"];
        yield return [new MartenSchemaException("Target", "create table foo();", inner), "marten-schema-exception"];
        yield return [new DocumentIdTypeMismatchException(typeof(Guid), typeof(string)), "document-id-type-mismatch-exception"];
        yield return [new DocumentIdTypeMismatchException("wrong id type"), "document-id-type-mismatch-exception"];
        yield return [new InvalidCompiledQueryException("bad plan"), "invalid-compiled-query-exception"];
        yield return [new InvalidCompiledQueryException("bad plan", inner), "invalid-compiled-query-exception"];
        yield return [new AmbiguousFullTextIndexException("which index?"), "ambiguous-full-text-index-exception"];
        yield return [new AmbiguousFullTextIndexException("which index?", inner), "ambiguous-full-text-index-exception"];
        yield return [new DefaultTenantUsageDisabledException(), "default-tenant-usage-disabled-exception"];
        yield return [new DefaultTenantUsageDisabledException("Use a tenant."), "default-tenant-usage-disabled-exception"];
        yield return [new InvalidStreamOperationException("not now"), "invalid-stream-operation-exception"];
        yield return [new StreamTypeMissingException(), "stream-type-missing-exception"];
        yield return [new MandatoryStreamTypeAppendException(Guid.NewGuid()), "stream-type-missing-exception"];
    }

    [Theory]
    [MemberData(nameof(Exceptions))]
    public void links_to_its_error_reference_page(Exception exception, string slug)
    {
        var link = "https://martendb.io/errors/" + slug;

        exception.HelpLink.ShouldBe(link);
        exception.Message.ShouldEndWith(Environment.NewLine + ExceptionHelpLink.SeeLine(link));

        // Never twice, however often the message is read
        exception.Message.ShouldBe(exception.Message);
        exception.Message.Split(ExceptionHelpLink.SeeLine(link)).Length.ShouldBe(2);

        File.Exists(Path.Combine(docsErrorsFolder(), slug + ".md")).ShouldBeTrue($"docs/errors/{slug}.md");
    }

    [Fact]
    public void an_exception_with_no_page_keeps_its_bare_message()
    {
        var exception = new MartenException("no page for this one");

        exception.HelpLink.ShouldBeNull();
        exception.Message.ShouldBe("no page for this one");
    }

    [Fact]
    public void a_subclass_without_a_page_of_its_own_links_to_its_base_page()
    {
        var exception = new InvalidConnectionStringException(null, new ArgumentException("bad connection string"));

        exception.HelpLink.ShouldBe(MartenErrorReference.MartenCommand);
        exception.Message.ShouldEndWith(ExceptionHelpLink.SeeLine(MartenErrorReference.MartenCommand));
    }

    private static string docsErrorsFolder()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "docs", "errors")))
        {
            directory = directory.Parent;
        }

        directory.ShouldNotBeNull("Could not find docs/errors above the test's base directory");
        return Path.Combine(directory.FullName, "docs", "errors");
    }
}
