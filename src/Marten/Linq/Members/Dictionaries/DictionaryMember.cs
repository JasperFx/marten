#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten.Exceptions;
using Marten.Internal;
using Marten.Linq.Parsing;
using Marten.Linq.SqlGeneration;
using Marten.Linq.SqlGeneration.Filters;
using Marten.Services;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Members.Dictionaries;

internal class DictionaryMember<TKey, TValue>: QueryableMember, IComparableMember, IDictionaryMember, ICollectionMember where TKey : notnull where TValue : notnull
{
    private readonly StoreOptions _options;
    private readonly DictionaryKeysMember _keys;
    private readonly DictionaryValuesMember _values;
    private readonly KeyValuePairMemberCollection<TKey,TValue> _members;

    public DictionaryMember(StoreOptions options, IQueryableMember parent, Casing casing, MemberInfo member): base(parent, casing, member)
    {
        _options = options;
        RawLocator = $"{parent.JSONBLocator} ->> '{MemberName}'";
        TypedLocator = $"{parent.JSONBLocator} -> '{MemberName}'";

        IsEmpty = new DictionaryIsEmpty(this);
        NotEmpty = new DictionaryIsNotEmpty(this);

        _keys = new DictionaryKeysMember(this, options);
        _values = new DictionaryValuesMember(this, options);

        Count = new DictionaryCountMember(this);

        _members = new KeyValuePairMemberCollection<TKey, TValue>(options);

    }

    public DictionaryCountMember Count { get; }

    public ISerializer Serializer => _options.Serializer();

    public Type ValueType => typeof(TValue);
    public Type KeyType => typeof(TKey);

    public IQueryableMember Element =>
        throw Marten.Exceptions.MartenErrorReference.BadLinq("Marten cannot (yet) support queries against dictionary pairs");

    public ISqlFragment IsEmpty { get; }
    public ISqlFragment NotEmpty { get; }

    public override IQueryableMember FindMember(MemberInfo member)
    {
        if (member.Name == "Values") return _values;
        if (member.Name == "Keys") return _keys;

        if (member.Name == "Count" || member.Name == "Length")
        {
            return Count;
        }

        return base.FindMember(member);
    }

    public IQueryableMember MemberForKey(object keyValue)
    {
        var key = (TKey)keyValue;
        return new DictionaryItemMember<TKey, TValue>(this, key);
    }

    public string StoredKey(object key)
    {
        ArgumentNullException.ThrowIfNull(key);

        var serializer = _options.Serializer();

        // Any(p => p.Key == SomeEnum.A) hands over the number of the enum member, or the name it is stored by
        if (typeof(TKey).IsEnum && key is not string)
        {
            key = Enum.ToObject(typeof(TKey), key);
        }

        // p.Key == 1 hands over an int for a short key, and a strong typed id can arrive as the value it wraps
        if (key is not TKey typed)
        {
            return key as string ?? EnumMemberNames.Decode(serializer.ToCleanJson(key));
        }

        var buffer = new ArrayBufferWriter<byte>();
        if (serializer is SystemTextJsonSerializer { WriteOptions: var options })
        {
            // Through the key's converter, because a source-generated resolver may know no Dictionary of this key
            var converter = (JsonConverter<TKey>)options.GetTypeInfo(typeof(TKey)).Converter;

            using var writer = new Utf8JsonWriter(buffer);
            writer.WriteStartObject();
            converter.WriteAsPropertyName(writer, typed, options);
            writer.WriteNullValue();
            writer.WriteEndObject();
        }
        else
        {
            serializer.WriteToCleanJson(buffer, new Dictionary<TKey, bool> { [typed] = true });
        }

        // The last name, since Newtonsoft can be configured to write a $id first
        var name = "";
        var reader = new Utf8JsonReader(buffer.WrittenSpan);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                name = reader.GetString()!;
            }
        }

        return name;
    }

    public override void PlaceValueInDictionaryForContainment(Dictionary<string, object> dict,
        ConstantExpression constant)
    {
        if (constant.Value is TValue)
        {
            base.PlaceValueInDictionaryForContainment(dict, constant);
        }
        else if (constant.Value is KeyValuePair<TKey, TValue> pair)
        {
            var childDict = new Dictionary<TKey, TValue>();
            childDict[pair.Key] = pair.Value;

            dict[MemberName] = childDict;
        }
        else if (constant.Value is Dictionary<string, object> raw)
        {
            throw Marten.Exceptions.MartenErrorReference.BadLinq("Marten can not (yet) support value " + constant.Value +
                                                 " in a search involving a nested dictionary member. You may need to resort to MatchesSql(), and using the PostgreSQL '#>' JSONPath operator. See https://www.postgresql.org/docs/12/functions-json.html");
        }
        else
        {
            throw Marten.Exceptions.MartenErrorReference.BadLinq("Marten can not (yet) support value " + constant.Value +
                                                 " in a search involving a dictionary member");
        }
    }

    Type ICollectionMember.ElementType => typeof(KeyValuePair<TKey, TValue>);

    string ICollectionMember.ExplodeLocator => throw new NotImplementedException();

    string ICollectionMember.ArrayLocator => throw new NotImplementedException();

    Statement ICollectionMember.AttachSelectManyStatement(CollectionUsage collectionUsage, IStorageSession session,
        SelectorStatement parentStatement, QueryStatistics statistics)
    {
        throw Marten.Exceptions.MartenErrorReference.BadLinq(
            "Sorry, Marten can not (yet) explode dictionary pairs in a LINQ SelectMany() expression, you will have to do that in memory");
    }

    ISelectClause ICollectionMember.BuildSelectClauseForExplosion(string fromObject)
    {
        throw Marten.Exceptions.MartenErrorReference.BadLinq(
            "Sorry, Marten can not (yet) explode dictionary pairs in a LINQ SelectMany() expression, you will have to do that in memory");
    }

    ISqlFragment ICollectionMember.ParseWhereForAny(Expression body, IReadOnlyStoreOptions options)
    {
        var whereClause = new ChildCollectionWhereClause();
        var parser = new WhereClauseParser((StoreOptions)options, _members, whereClause);
        parser.Visit(body);

        if (whereClause.Fragment is MemberComparisonFilter filter)
        {
            // Not by name: the value can be an object that has a Key or a Value of its own
            if (filter.Member == _members.Key && filter.Op == "=" && filter.Right is CommandParameter p)
            {
                return new DictionaryContainsKeyFilter(this, p.Value);
            }

            if (filter.Member == _members.Value && filter.Op == "=" && filter.Right is CommandParameter p1)
            {
                return new DictionaryValuesContainFilter(this, _options.Serializer(), p1.Value);
            }
        }

        throw Marten.Exceptions.MartenErrorReference.BadLinq(
            $"Marten does not (yet) support the expression '{body}' within a Dictionary.Any() clause");
    }

    IComparableMember ICollectionMember.ParseComparableForCount(Expression body)
    {
        throw Marten.Exceptions.MartenErrorReference.BadLinq(
            "Marten does not (yet) support complex Count() queries against dictionaries");
    }

    ISqlFragment ICollectionMember.ParseWhereForAll(MethodCallExpression body, IReadOnlyStoreOptions options)
    {
        throw Marten.Exceptions.MartenErrorReference.BadLinq(
            "Querying against dictionaries with the All() operator is not (yet) supported");
    }

    ISqlFragment ICollectionMember.ParseWhereForContains(MethodCallExpression body, IReadOnlyStoreOptions options)
    {
        // marten#6419: on an IReadOnlyDictionary<,> member this is Enumerable.Contains(source, pair)
        var constant = body.ContainsValueArgument().ReduceToConstant();

        return new ContainmentWhereFilter(this, constant, options.Serializer());
    }
}
