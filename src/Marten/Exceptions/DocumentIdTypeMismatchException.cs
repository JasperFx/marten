using System;
using System.Runtime.Serialization;
using JasperFx.Core.Reflection;
using Marten.Internal.Storage;

namespace Marten.Exceptions;

public class DocumentIdTypeMismatchException: MartenException
{
    public DocumentIdTypeMismatchException(IDocumentStorage storage, Type actualIdType): base(
        $"Id/Document type mismatch. The id type for the included document type {storage.SourceType.FullNameInCode()} is {storage.IdType.FullNameInCode()}, but {actualIdType.NameInCode()} was used.")
    {
        HelpLink = MartenErrorReference.DocumentIdTypeMismatch;
    }

    public DocumentIdTypeMismatchException(Type documentType, Type idType): base(
        $"Invalid id of type {idType.NameInCode()} for document type {documentType.FullNameInCode()}")
    {
        HelpLink = MartenErrorReference.DocumentIdTypeMismatch;
    }

    public DocumentIdTypeMismatchException(string message): base(message)
    {
        HelpLink = MartenErrorReference.DocumentIdTypeMismatch;
    }

    protected DocumentIdTypeMismatchException(SerializationInfo info, StreamingContext context): base(info, context)
    {
    }
}
