#nullable enable
using System;

namespace Marten.Linq.Members.Dictionaries;

internal interface IDictionaryMember : ICollectionMember
{
    IQueryableMember MemberForKey(object keyValue);

    /// <summary>
    ///     The name the serializer stores a key under, which is not always the key's ToString(): an enum member can be
    ///     renamed by an attribute, and a string can be cased
    /// </summary>
    string StoredKey(object key);

    ISerializer Serializer { get; }

    Type ValueType { get; }
    Type KeyType { get; }
    DictionaryCountMember Count { get; }
}
