using System;
using System.Runtime.Serialization;
using JasperFx;

namespace Marten.Exceptions;

/// <summary>
///     Base class for all Marten related exceptions
/// </summary>
public class MartenException: Exception
{
    public MartenException()
    {
    }

    protected MartenException(SerializationInfo info, StreamingContext context): base(info, context)
    {
    }

    public MartenException(string message): base(message)
    {
    }

    public MartenException(string message, Exception innerException): base(message, innerException)
    {
    }

    /// <summary>
    ///     marten#6223: when <see cref="Exception.HelpLink" /> is set, the message ends with a "See &lt;link&gt;" line
    ///     pointing at the exception's page in the error reference, so the link survives into a log line or a dead
    ///     letter. Only the exceptions that have a page set it.
    /// </summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}
