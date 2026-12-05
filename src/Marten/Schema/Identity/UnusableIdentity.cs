#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using JasperFx.Core.Reflection;

namespace Marten.Schema.Identity;

/// <summary>
///     #6227: explains why a document type has no identity Marten can use, and what to use instead. Used where
///     validation finds a mapping with no <see cref="DocumentMapping.IdMember" />, most often because the id is a
///     <c>record</c> class: a DCB tag type may be a class, but a strong-typed document identifier has to be a struct.
/// </summary>
[UnconditionalSuppressMessage("Trimming", "IL2070",
    Justification = "Reflects public properties and fields of a document or identity type that already flows in from StoreOptions / projection registration, which is preserved at that boundary. Only used to word a validation message.")]
[UnconditionalSuppressMessage("Trimming", "IL2072",
    Justification = "Reflects public properties and fields of a document or identity type that already flows in from StoreOptions / projection registration, which is preserved at that boundary. Only used to word a validation message.")]
internal static class UnusableIdentity
{
    internal const string IdentityDocs = "https://martendb.io/documents/identity";
    internal const string StrongTypedIdentifierDocs = IdentityDocs + "#strong-typed-identifiers";

    /// <summary>
    ///     A sentence saying that <paramref name="documentType" /> has no identity Marten can use, why, and what to
    ///     use instead.
    /// </summary>
    internal static string Explain(Type documentType)
    {
        var document = documentType.FullNameInCode();

        // The member Marten would have taken as the id if its type were acceptable, by the same [Identity]-then-"Id" rules
        var member = JasperFx.DocumentIdentity.FindIdMember(documentType, _ => true);
        var memberType = member?.GetMemberType();
        if (member == null || memberType == null)
        {
            return $"The document {document} has no identity Marten can use: it has no 'Id' property or field and no member marked with [Identity]. Give it an id of type int, long, Guid, string or a strong-typed identifier struct. See {IdentityDocs}.";
        }

        var idType = memberType.FullNameInCode();

        if (memberType.IsClass && memberType != typeof(string) && TryFindWrappedValue(memberType, out var wrapped))
        {
            var shortName = memberType.IsGenericType ? memberType.NameInCode() : memberType.Name;
            return $"The document {document} has no identity Marten can use: its id member '{member.Name}' is a {idType}, and {idType} is a class, but a strong-typed identifier has to be a struct. "
                   + $"Declare it as a 'record struct {shortName}({wrapped.PropertyType.NameInCode()} {wrapped.Name})', or make '{member.Name}' the {wrapped.PropertyType.NameInCode()} it wraps. See {StrongTypedIdentifierDocs}.";
        }

        return $"The document {document} has no identity Marten can use: its id member '{member.Name}' is a {idType}, which is not an int, long, Guid, string or a strong-typed identifier (a struct wrapping exactly one of those). See {StrongTypedIdentifierDocs}.";
    }

    // A class shaped like a strong-typed identifier, apart from being a class: one public Guid, string, int or long
    // property and no constructor taking more than one argument
    internal static bool TryFindWrappedValue(Type type, [NotNullWhen(true)] out PropertyInfo? wrapped)
    {
        wrapped = null;

        if (type.GetConstructors().Any(c => c.GetParameters().Length > 1)) return false;

        var candidates = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => DocumentMapping.ValidIdTypes.Contains(p.PropertyType))
            .ToArray();

        if (candidates.Length != 1) return false;

        wrapped = candidates[0];
        return true;
    }
}
