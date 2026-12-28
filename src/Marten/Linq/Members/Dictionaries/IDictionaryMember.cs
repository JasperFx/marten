#nullable enable
using System;

namespace Marten.Linq.Members.Dictionaries;

internal interface IDictionaryMember : ICollectionMember
{
    IQueryableMember MemberForKey(object keyValue);

    ISerializer Serializer { get; }

    Type ValueType { get; }
    Type KeyType { get; }
    DictionaryCountMember Count { get; }
}
