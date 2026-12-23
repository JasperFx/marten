#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using ImTools;

namespace Marten.Linq.Members;

/// <summary>
///     marten#6390: one row of a <c>SelectMany(collection, resultSelector)</c>, the parent document beside one element
///     of the collection it flattens. Marten builds it in SQL with <c>jsonb_build_object()</c> and rewrites the result
///     selector <c>(x, c) =&gt; ...</c> into a projection of it, <c>row =&gt; ...</c> with <c>x</c> read as
///     <c>row.Parent</c> and <c>c</c> as <c>row.Element</c>. It is never handed to user code.
/// </summary>
internal sealed class SelectManyRow<TParent, TElement>
{
    public TParent Parent { get; set; } = default!;

    public TElement Element { get; set; } = default!;
}

/// <summary>
///     marten#6390: the members of a <see cref="SelectManyRow{TParent,TElement}" />. The parent is the document's own
///     JSON and the element the JSON of one array element, so every member under them is located the way the members of
///     a child document are.
/// </summary>
internal sealed class SelectManyRowMembers: IQueryableMemberCollection
{
    private readonly StoreOptions _options;
    private readonly RootMember _root;
    private ImHashMap<string, IQueryableMember> _members = ImHashMap<string, IQueryableMember>.Empty;

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Closes SelectManyRow<,> over the queried document type and the flattened element type. The row type is only named in the SQL Marten writes and in the rewritten projection; nothing is ever materialized as it, and SelectManyRow has no constructor logic for AOT to lose.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055",
        Justification = "See the IL3050 justification above.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "SelectManyRow<,> declares its two public properties itself, so they cannot be trimmed away from a closed instance that is in use.")]
    public SelectManyRowMembers(Type parentType, Type elementType, StoreOptions options)
    {
        _options = options;
        ElementType = typeof(SelectManyRow<,>).MakeGenericType(parentType, elementType);
        _root = new RootMember(ElementType) { Ancestors = Array.Empty<IQueryableMember>() };

        ParentProperty = ElementType.GetProperty(nameof(SelectManyRow<object, object>.Parent))!;
        ElementProperty = ElementType.GetProperty(nameof(SelectManyRow<object, object>.Element))!;
    }

    public Type ElementType { get; }

    public PropertyInfo ParentProperty { get; }

    public PropertyInfo ElementProperty { get; }

    /// <summary>
    ///     The SQL for one row: the parent's JSON and one element of <paramref name="collection" />, which is exploded by
    ///     a set-returning function in the select list exactly as a plain <c>SelectMany()</c> explodes it.
    /// </summary>
    public string BuildRowSelector(ICollectionMember collection)
    {
        var parent = FindMember(ParentProperty).MemberName;
        var element = FindMember(ElementProperty).MemberName;

        return $"jsonb_build_object('{parent}', d.data, '{element}', jsonb_array_elements({collection.JSONBLocator}))";
    }

    /// <summary>
    ///     Rewrite the result selector <c>(x, c) =&gt; r</c> into the body of a projection of a row, <c>r</c> with every
    ///     <c>x</c> replaced by <c>row.Parent</c> and every <c>c</c> by <c>row.Element</c>.
    /// </summary>
    public Expression RewriteResultSelector(LambdaExpression resultSelector)
    {
        var row = Expression.Parameter(ElementType, "row");
        var replacements = new Dictionary<ParameterExpression, Expression>
        {
            [resultSelector.Parameters[0]] = Expression.Property(row, ParentProperty),
            [resultSelector.Parameters[1]] = Expression.Property(row, ElementProperty)
        };

        return new ParameterReplacer(replacements).Visit(resultSelector.Body);
    }

    public IQueryableMember FindMember(MemberInfo member)
    {
        if (_members.TryFind(member.Name, out var m))
        {
            return m;
        }

        m = _options.CreateQueryableMember(member, _root);
        _members = _members.AddOrUpdate(member.Name, m);

        return m;
    }

    public void ReplaceMember(MemberInfo member, IQueryableMember queryableMember)
    {
        _members = _members.AddOrUpdate(member.Name, queryableMember);
    }

    public IEnumerator<IQueryableMember> GetEnumerator()
    {
        foreach (var entry in _members.Enumerate())
        {
            yield return entry.Value;
        }
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    private sealed class ParameterReplacer: ExpressionVisitor
    {
        private readonly Dictionary<ParameterExpression, Expression> _replacements;

        public ParameterReplacer(Dictionary<ParameterExpression, Expression> replacements)
        {
            _replacements = replacements;
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            return _replacements.TryGetValue(node, out var replacement) ? replacement : base.VisitParameter(node);
        }
    }
}
