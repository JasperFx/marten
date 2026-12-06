#nullable enable
using System;
using JasperFx;

namespace Marten.Exceptions;

/// <summary>
///     marten#6223. Where Marten's own exceptions link to: one page per exception under
///     https://martendb.io/errors/, set as <see cref="Exception.HelpLink" /> and appended to the message as its last
///     line by <see cref="ExceptionHelpLink.AppendTo" />. Exceptions shared through JasperFx and JasperFx.Events link to
///     the shared pages on shared-libs.jasperfx.net instead, and Marten doesn't duplicate those.
/// </summary>
internal static class MartenErrorReference
{
    public const string Root = "https://martendb.io/errors/";

    public const string BadLinqExpression = Root + "bad-linq-expression-exception";
    public const string MartenCommand = Root + "marten-command-exception";
    public const string ConcurrentUpdate = Root + "concurrent-update-exception";
    public const string SessionTransactionUnusable = Root + "session-transaction-unusable-exception";
    public const string MartenSchema = Root + "marten-schema-exception";
    public const string DocumentIdTypeMismatch = Root + "document-id-type-mismatch-exception";
    public const string InvalidCompiledQuery = Root + "invalid-compiled-query-exception";
    public const string AmbiguousFullTextIndex = Root + "ambiguous-full-text-index-exception";
    public const string DefaultTenantUsageDisabled = Root + "default-tenant-usage-disabled-exception";
    public const string InvalidStreamOperation = Root + "invalid-stream-operation-exception";
    public const string StreamTypeMissing = Root + "stream-type-missing-exception";

    /// <summary>
    ///     Marten throws the shared <see cref="JasperFx.BadLinqExpressionException" /> itself, so that a
    ///     <c>catch</c> or a test asserting that exact type keeps working. The shared type has no link of its own, so
    ///     the link and the "See" line go on at construction instead of through a <c>Message</c> override.
    /// </summary>
    public static JasperFx.BadLinqExpressionException BadLinq(string message, Exception? innerException = null)
    {
        return new JasperFx.BadLinqExpressionException(ExceptionHelpLink.AppendTo(message, BadLinqExpression),
            innerException)
        {
            HelpLink = BadLinqExpression
        };
    }
}
