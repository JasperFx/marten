#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Internal;
using Marten.Linq.Members.ValueCollections;
using Marten.Linq.Parsing;
using Marten.Linq.SqlGeneration;
using Marten.Linq.SqlGeneration.Filters;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Linq.Members;

public class ChildCollectionMember: QueryableMember, ICollectionMember, IQueryableMemberCollection,
    IExistsElementSource, IAggregateableCollection, ICountableCollection
{
    private readonly IQueryableMember _count;
    private readonly StoreOptions _options;
    private readonly RootMember _root;
    private ImHashMap<string, IQueryableMember> _members = ImHashMap<string, IQueryableMember>.Empty;
    private readonly string _arraySelector;

    public ChildCollectionMember(StoreOptions options, IQueryableMember parent, Casing casing, MemberInfo member, Type? memberType): base(
        parent, casing, member)
    {
        _options = options;
        TypedLocator = $"{parent.RawLocator} -> '{MemberName}'";
        MemberType ??= memberType;
        ElementType = MemberType.DetermineElementType();

        // I know, this is goofy, but...
        _arraySelector = $"jsonb_array_elements({JSONBLocator})";

        // This to work with GIN indexes
        JSONBLocator = TypedLocator;

        _root = new RootMember(ElementType) { Ancestors = Array.Empty<IQueryableMember>() };

        _count = new CollectionLengthMember(this);

        JsonPathSegment = MemberName + "[*]";

        ArrayLocator = $"CAST(ARRAY(SELECT jsonb_array_elements(CAST({RawLocator} as jsonb))) as jsonb[])";
        ExplodeLocator = $"unnest({ArrayLocator})";

        IsEmpty = new CollectionEmptinessFilter(this, true);
        NotEmpty = new CollectionEmptinessFilter(this, false);
    }

    public ISqlFragment IsEmpty { get; }
    public ISqlFragment NotEmpty { get; }

    string? IExistsElementSource.ExplodedElementSource => $"select elem.value as data from {_arraySelector} as elem";

    public IComparableMember ParseComparableForAggregate(string function, Expression? selector)
    {
        if (selector is not LambdaExpression lambda)
        {
            throw Marten.Exceptions.MartenErrorReference.BadLinq(
                $"Marten needs a member selector to translate {function}() over collection '{MemberName}', e.g. Sum(x => x.Amount)");
        }

        var members = MemberFinder.Determine(lambda.Body, "Invalid aggregate selector");
        IQueryableMember member = FindMember(members[0]);
        for (var i = 1; i < members.Length; i++)
        {
            if (member is not IHasChildrenMembers parent)
            {
                throw Marten.Exceptions.MartenErrorReference.BadLinq(
                    $"Marten cannot translate the {function}() selector '{lambda}'");
            }

            member = parent.FindMember(members[i]);
        }

        var source = ((IExistsElementSource)this).ExplodedElementSource!;
        return new CollectionAggregateComparable(function, member.TypedLocator, source);
    }

    public string ArrayLocator { get; set; }

    public Type ElementType { get; }

    public ISqlFragment ParseWhereForAny(Expression body, IReadOnlyStoreOptions options)
    {
        var whereClause = new ChildCollectionWhereClause();
        var parser = new WhereClauseParser((StoreOptions)options, this, whereClause);
        parser.Visit(body);

        return whereClause.CompileFragment(this, options.Serializer());
    }

    public string ExplodeLocator { get; }

    public override void PlaceValueInDictionaryForContainment(Dictionary<string, object> dict,
        ConstantExpression constant)
    {
        dict[MemberName] = new[] { constant.Value };
    }

    public Statement AttachSelectManyStatement(CollectionUsage collectionUsage, IStorageSession session,
        SelectorStatement parentStatement, QueryStatistics statistics)
    {
        var selectClause = SelectClauseResolvers.Data(ElementType, parentStatement.ExportName);
        return collectionUsage.BuildSelectManyStatement(session, this, selectClause, statistics, parentStatement);
    }

    public ISelectClause BuildSelectClauseForExplosion(string fromObject)
    {
        return SelectClauseResolvers.Data(ElementType, fromObject, _arraySelector);
    }

    public IComparableMember ParseComparableForCount(Expression body)
    {
        return parseCount(body);
    }

    /// <summary>
    ///     #5223: the same predicate parse as <see cref="ParseComparableForCount" />, but yielding the
    ///     count as a standalone scalar for a <c>Select()</c> projection.
    /// </summary>
    bool ICountableCollection.TryBuildCountExpression(Expression predicate,
        [NotNullWhen(true)] out ISqlFragment? fragment)
    {
        fragment = null;

        try
        {
            return parseCount(predicate).TryBuildCountExpression(out fragment);
        }
        catch (Exception)
        {
            // Deliberately broad. Every way the where-clause parser can reject a predicate ends the
            // same way here: the projection falls back to the client-side compiled transform, which
            // is what Marten did for Count() in a Select() before #5223 and is always correct. The
            // only cost of guessing wrong is that the count is not computed in the database.
            return false;
        }
    }

    private ChildCollectionCount parseCount(Expression body)
    {
        if (body is LambdaExpression l)
        {
            body = l.Body;
        }

        var countComparable = new ChildCollectionCount(this, _options.Serializer());
        var parser = new WhereClauseParser(_options, this, countComparable);
        parser.Visit(body);

        return countComparable;
    }

    public ISqlFragment ParseWhereForAll(MethodCallExpression method, IReadOnlyStoreOptions options)
    {
        return ChildCollectionWhereClause.ParseAll(this, method, _options);
    }

    public ISqlFragment ParseWhereForContains(MethodCallExpression body, IReadOnlyStoreOptions options)
    {
        // Contains(complexObject) is exactly what JSONB containment does best. Note the
        // containment semantics: an element matches when it contains every serialized
        // member of the argument, so documents written with extra/evolved properties
        // still match
        var constant = body.ContainsValueArgument().ReduceToConstant();
        if (constant.Value() != null)
        {
            return ContainmentWhereFilter.ForValue(this, constant.Value()!, options.Serializer());
        }

        throw Marten.Exceptions.MartenErrorReference.BadLinq(
            "Marten does not (yet) support contains queries through collections of element type " +
            ElementType.FullNameInCode());
    }


    public override IQueryableMember FindMember(MemberInfo member)
    {
        if (member is ArrayIndexMember indexMember)
        {
            var key = $"ArrayIndex[{indexMember.Index}]";
            if (_members.TryFind(key, out var indexed))
            {
                return indexed;
            }

            indexed = new ChildDocumentAtIndex(_options, this, _options.Serializer().Casing, indexMember,
                ElementType);
            _members = _members.AddOrUpdate(key, indexed);
            return indexed;
        }

        if (_members.TryFind(member.Name, out var m))
        {
            return m;
        }

        if (member.Name == "Count" || member.Name == "Length")
        {
            _members = _members.AddOrUpdate(member.Name, _count);
            return _count;
        }

        m = _options.CreateQueryableMember(member, _root);
        _members = _members.AddOrUpdate(member.Name, m);

        return m;
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public IEnumerator<IQueryableMember> GetEnumerator()
    {
        return _members.Enumerate().Select(x => x.Value).GetEnumerator();
    }
}
