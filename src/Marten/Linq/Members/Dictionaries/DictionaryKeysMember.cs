#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Internal;
using Marten.Linq.Members.ValueCollections;
using Marten.Linq.Parsing;
using Marten.Linq.SqlGeneration;
using Marten.Linq.SqlGeneration.Filters;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Linq.Members.Dictionaries;

internal class DictionaryKeysMember: QueryableMember, ICollectionMember, IValueCollectionMember, IExistsElementSource
{
    private readonly IDictionaryMember _parent;

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    public DictionaryKeysMember(IDictionaryMember parent, StoreOptions options) : base(parent, "Keys", typeof(ICollection<>).MakeGenericType(parent.KeyType))
    {
        _parent = parent;
        ElementType = parent.KeyType;

        var rawLocator = $"jsonb_path_query_array({parent.TypedLocator}, '$.keyvalue().key')";
        // #6336: this store's view of the element type's mapping
        var innerPgType = options.GetDatabaseType(ElementType, EnumStorage.AsInteger);
        var pgType = options.HasTypeMapping(ElementType) ? innerPgType + "[]" : "jsonb";

        ArrayLocator = $"CAST(ARRAY(SELECT jsonb_array_elements_text(CAST({rawLocator} as jsonb))) as {innerPgType}[])";

        LocatorForIncludedDocumentId =
            $"UNNEST({ArrayLocator})";

        ExplodeLocator = LocatorForIncludedDocumentId;

        SelectManyUsage = new SelectManyValueCollection(ElementType, parent, options);

        Element = new DictionaryKeyElement(parent, pgType);
    }

    // ->> reads a dictionary that is null in the JSON as NULL, which has no keys. On a JSON null the function fails
    string IExistsElementSource.ExplodedElementSource =>
        $"select elem as data from jsonb_object_keys(CAST({_parent.RawLocator} as jsonb)) as elem";

    public SelectManyValueCollection SelectManyUsage { get;}

    public Type ElementType { get; }
    public string ExplodeLocator { get; }
    public string ArrayLocator { get; }

    public override string LocatorForIncludedDocumentId { get; }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public Statement AttachSelectManyStatement(CollectionUsage collectionUsage, IStorageSession session,
        SelectorStatement parentStatement, QueryStatistics statistics)
    {
        var statement = ElementType == typeof(string)
            ? new ScalarSelectManyStringStatement(parentStatement)
            : typeof(ScalarSelectManyStatement<>).CloseAndBuildAs<SelectorStatement>(parentStatement,
                session.Serializer, ElementType);

        parentStatement.AddToEnd(statement);

        // If the collection has any Where() or OrderBy() usages, you'll need an extra statement
        if (collectionUsage.OrderingExpressions.Any() || collectionUsage.WhereExpressions.Any())
        {
            statement.ConvertToCommonTableExpression(session);

            var selectorStatement = new SelectorStatement { SelectClause = statement.SelectClause.As<IScalarSelectClause>().CloneToOtherTable(statement.ExportName) };
            statement.AddToEnd(selectorStatement);

            return collectionUsage.ConfigureSelectManyStatement(session, SelectManyUsage, selectorStatement, statistics).SelectorStatement();
        }

        return collectionUsage.ConfigureSelectManyStatement(session, SelectManyUsage, statement, statistics).SelectorStatement();

    }

    public ISelectClause BuildSelectClauseForExplosion(string fromObject)
    {
        return SelectClauseResolvers.Data(ElementType, fromObject, ExplodeLocator);
    }

    public ISqlFragment ParseWhereForAny(Expression body, IReadOnlyStoreOptions options)
    {
        var whereClause = new ChildCollectionWhereClause();
        var parser = new WhereClauseParser((StoreOptions)options, this, whereClause);
        parser.Visit(body);

        return whereClause.CompileFragment(this, options.Serializer());
    }

    public IComparableMember ParseComparableForCount(Expression body)
    {
        return _parent.Count;
    }

    public ISqlFragment ParseWhereForAll(MethodCallExpression body, IReadOnlyStoreOptions options)
    {
        throw Marten.Exceptions.MartenErrorReference.BadLinq("Marten does not (yet) support Dictionary.Keys.All() in LINQ queries");
    }

    public ISqlFragment ParseWhereForContains(MethodCallExpression body, IReadOnlyStoreOptions options)
    {
        var value = body.ContainsValueArgument().ReduceToConstant();
        return new DictionaryContainsKeyFilter(_parent, value.Value);
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public IEnumerator<IQueryableMember> GetEnumerator()
    {
        throw new NotSupportedException();
    }

    public IQueryableMember Element { get; }

    public ISqlFragment IsEmpty => _parent.IsEmpty;
    public ISqlFragment NotEmpty => _parent.NotEmpty;
}

/// <summary>
///     A key is text in the JSON whatever its type is, so it is compared by the name it is stored under
/// </summary>
internal class DictionaryKeyElement: SimpleElementMember
{
    private readonly IDictionaryMember _parent;

    public DictionaryKeyElement(IDictionaryMember parent, string pgType): base(parent.KeyType, pgType)
    {
        _parent = parent;
    }

    public override ISqlFragment CreateComparison(string op, ConstantExpression constant)
    {
        if (constant.Value != null && (MemberType == typeof(string) || op is "=" or "!="))
        {
            // k == SomeEnum.A hands over the number of the enum member
            var key = MemberType.IsEnum ? Enum.ToObject(MemberType, constant.Value) : constant.Value;
            return new DictionaryKeyComparisonFilter(_parent, key, op);
        }

        throw MartenErrorReference.BadLinq(
            $"Marten does not (yet) support comparing a dictionary key of type {MemberType.ShortNameInCode()} with '{op} {constant}'");
    }
}
