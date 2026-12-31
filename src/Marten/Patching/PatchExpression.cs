using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using JasperFx.Core;
using JasperFx.Events;
using Marten.Exceptions;
using Marten.Internal.Sessions;
using Marten.Linq.Members.Unions;
using Marten.Linq.Parsing;
using Marten.Util;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

#nullable enable
namespace Marten.Patching;

/// <param name="Member">
///     marten#6537: the member a <c>Set()</c> writes, so its value is written with the converter the member declares,
///     as storing the document writes it. Only with <see cref="AdvancedOptions.PatchSetUsesMemberConverters" />; null
///     otherwise, for every other patch, and for a <c>Set()</c> by name.
/// </param>
internal record PatchData(IDictionary<string, object> Items, bool PossiblyPolymorphic, MemberInfo? Member = null);

internal class PatchExpression<T>: IPatchExpression<T>
{
    private readonly DocumentSessionBase _session;
    private readonly List<PatchData> _patchSet = new();
    internal IDictionary<string, object>? Patch => _patchSet.Count > 0
        ? _patchSet[^1].Items
        : null;

    public PatchExpression(ISqlFragment filter, DocumentSessionBase session)
    {
        _session = session;
        var storage = _session.StorageFor<T>();
        var operation = new PatchOperation(session, PatchFunction, storage, _patchSet, _session.Serializer);
        if (filter != null)
        {
            operation.Wheres.Add((ISqlFragment)storage.FilterDocuments(filter, _session));
        }
        else
        {
            operation.Wheres.Add((ISqlFragment)storage.DefaultWhereFragment());
        }
        _session.QueueOperation(operation);
    }

    public PatchExpression(Expression<Func<T, bool>> filterExpression, DocumentSessionBase session)
    {
        _session = session;
        var storage = _session.StorageFor<T>();
        var operation = new PatchOperation(session, PatchFunction, storage, _patchSet, _session.Serializer);
        if (filterExpression != null)
        {
            operation.ApplyFiltering(_session, filterExpression);
        }
        else
        {
            operation.Wheres.Add((ISqlFragment)storage.DefaultWhereFragment());
        }
        _session.QueueOperation(operation);
    }

    public IPatchExpression<T> Set<TValue>(string name, TValue value)
    {
        return set(name, value);
    }

    public IPatchExpression<T> Set<TParent, TValue>(string name, Expression<Func<T, TParent>> expression, TValue value)
    {
        return set(toSegments(expression).Append(name).ToArray(), value);
    }

    public IPatchExpression<T> Set<TValue>(Expression<Func<T, TValue>> expression, TValue value)
    {
        var members = findMembers(expression);

        // marten#6537: opt-in, so a value an application converts itself before Set() isn't converted twice
        var member = _session.Options.Advanced.PatchSetUsesMemberConverters ? members.LastOrDefault() : null;
        return set(toSegments(expression, members), value, member);
    }

    public IPatchExpression<T> Duplicate<TElement>(Expression<Func<T, TElement>> expression, params Expression<Func<T, TElement>>[] destinations)
    {
        if (destinations.Length == 0)
            throw new ArgumentException("At least one destination must be given");

        var patch = new Dictionary<string, object>();
        patch.Add("type", "duplicate");
        addPath(patch, toSegments(expression));
        patch.Add("targets", destinations.Select(toDuplicateTarget).ToArray());
        _patchSet.Add(new PatchData(Items: patch, false));
        return this;
    }

    public IPatchExpression<T> Increment(Expression<Func<T, int>> expression, int increment = 1)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "increment");
        patch.Add("increment", increment);
        addPath(patch, toSegments(expression));
        _patchSet.Add(new PatchData(Items: patch, false));
        return this;
    }

    public IPatchExpression<T> Increment(Expression<Func<T, long>> expression, long increment = 1)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "increment");
        patch.Add("increment", increment);
        addPath(patch, toSegments(expression));
        _patchSet.Add(new PatchData(Items: patch, false));
        return this;
    }

    public IPatchExpression<T> Increment(Expression<Func<T, double>> expression, double increment = 1)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "increment_float");
        patch.Add("increment", increment);
        addPath(patch, toSegments(expression));
        _patchSet.Add(new PatchData(Items: patch, false));
        return this;
    }

    public IPatchExpression<T> Increment(Expression<Func<T, float>> expression, float increment = 1)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "increment_float");
        patch.Add("increment", increment);
        addPath(patch, toSegments(expression));
        _patchSet.Add(new PatchData(Items: patch, false));
        return this;
    }

    public IPatchExpression<T> Increment(Expression<Func<T, decimal>> expression, decimal increment = 1)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "increment_float");
        patch.Add("increment", increment);
        addPath(patch, toSegments(expression));
        _patchSet.Add(new PatchData(Items: patch, false));
        return this;
    }

    //TODO NRT - Annotations are currently inaccurate here due to lack of null guards. Replace with guards in .NET 6+
    public IPatchExpression<T> Append<TElement>(Expression<Func<T, IEnumerable<TElement>>> expression, TElement element)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "append");
        patch.Add("value", element);
        addPath(patch, toSegments(expression));

        var possiblyPolymorphic = element!.GetType() != typeof(TElement);
        _patchSet.Add(new PatchData(Items: patch, possiblyPolymorphic));
        return this;
    }

    public IPatchExpression<T> Append<TElement>(Expression<Func<T, IDictionary<string, TElement>>> expression, string key, TElement element)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "append_key_value");
        patch.Add("key_value", new Dictionary<string, TElement> { { key, element } });
        addPath(patch, toSegments(expression));

        var possiblyPolymorphic = element!.GetType() != typeof(TElement);
        _patchSet.Add(new PatchData(Items: patch, possiblyPolymorphic));

        return this;
    }

    public IPatchExpression<T> AppendIfNotExists<TElement>(Expression<Func<T, IEnumerable<TElement>>> expression, TElement element)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "append_if_not_exists");
        patch.Add("value", element);
        addPath(patch, toSegments(expression));

        var possiblyPolymorphic = element!.GetType() != typeof(TElement);
        _patchSet.Add(new PatchData(Items: patch, possiblyPolymorphic));

        return this;
    }

    public IPatchExpression<T> AppendIfNotExists<TElement>(Expression<Func<T, IDictionary<string, TElement>>> expression, string key, TElement element)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "append_key_value_if_not_exists");
        patch.Add("key_value", new Dictionary<string, TElement> { { key, element } });
        addPath(patch, toSegments(expression));

        var possiblyPolymorphic = element!.GetType() != typeof(TElement);
        _patchSet.Add(new PatchData(Items: patch, possiblyPolymorphic));

        return this;
    }

    public IPatchExpression<T> AppendIfNotExists<TElement>(Expression<Func<T, IEnumerable<TElement>>> expression, TElement element, Expression<Func<TElement, bool>> predicate)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "append_if_not_exists");
        patch.Add("value", element);
        patch.Add("expression", toPathExpression(predicate));
        addPath(patch, toSegments(expression));

        var possiblyPolymorphic = element!.GetType() != typeof(TElement);
        _patchSet.Add(new PatchData(Items: patch, possiblyPolymorphic));

        return this;
    }

    public IPatchExpression<T> Insert<TElement>(Expression<Func<T, IEnumerable<TElement>>> expression, TElement element, int? index = null)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "insert");
        patch.Add("value", element);
        addPath(patch, toSegments(expression));
        if (index.HasValue)
        {
            patch.Add("index", index);
        }

        var possiblyPolymorphic = element!.GetType() != typeof(TElement);
        _patchSet.Add(new PatchData(Items: patch, possiblyPolymorphic));

        return this;
    }

    public IPatchExpression<T> InsertIfNotExists<TElement>(Expression<Func<T, IEnumerable<TElement>>> expression, TElement element, int? index = null)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "insert_if_not_exists");
        patch.Add("value", element);
        addPath(patch, toSegments(expression));
        if (index.HasValue)
        {
            patch.Add("index", index);
        }

        var possiblyPolymorphic = element!.GetType() != typeof(TElement);
        _patchSet.Add(new PatchData(Items: patch, possiblyPolymorphic));
        return this;
    }

    public IPatchExpression<T> InsertIfNotExists<TElement>(Expression<Func<T, IEnumerable<TElement>>> expression, TElement element, Expression<Func<TElement, bool>> predicate, int? index = null)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "insert_if_not_exists");
        patch.Add("value", element);
        patch.Add("expression", toPathExpression(predicate));
        addPath(patch, toSegments(expression));
        if (index.HasValue)
        {
            patch.Add("index", index);
        }

        var possiblyPolymorphic = element!.GetType() != typeof(TElement);
        _patchSet.Add(new PatchData(Items: patch, possiblyPolymorphic));
        return this;
    }

    public IPatchExpression<T> Remove<TElement>(Expression<Func<T, IEnumerable<TElement>>> expression, TElement element, RemoveAction action = RemoveAction.RemoveFirst)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "remove");
        patch.Add("value", element);
        addPath(patch, toSegments(expression));
        patch.Add("action", (int)action);

        var possiblyPolymorphic = element!.GetType() != typeof(TElement);
        _patchSet.Add(new PatchData(Items: patch, possiblyPolymorphic));
        return this;
    }

    public IPatchExpression<T> Remove<TElement>(Expression<Func<T, IDictionary<string, TElement>>> expression, string key)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "remove_key");
        patch.Add("key", key);
        addPath(patch, toSegments(expression));

        _patchSet.Add(new PatchData(Items: patch, PossiblyPolymorphic: false));

        return this;
    }

    public IPatchExpression<T> Remove<TElement>(Expression<Func<T, IEnumerable<TElement>>> expression, Expression<Func<TElement, bool>> predicate, RemoveAction action = RemoveAction.RemoveFirst)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "remove");
        patch.Add("expression", toPathExpression(predicate));
        addPath(patch, toSegments(expression));
        patch.Add("action", (int)action);

        _patchSet.Add(new PatchData(Items: patch, PossiblyPolymorphic: false));
        return this;
    }

    public IPatchExpression<T> Rename(string oldName, Expression<Func<T, object>> expression)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "rename");

        var parts = toSegments(expression);

        var to = parts.Last();
        parts[parts.Length - 1] = oldName;

        patch.Add("to", to);
        addPath(patch, parts);
        _patchSet.Add(new PatchData(Items: patch, false));

        return this;
    }

    public IPatchExpression<T> Delete(string name)
    {
        return delete(name);
    }

    public IPatchExpression<T> Delete<TParent>(string name, Expression<Func<T, TParent>> expression)
    {
        return delete(toSegments(expression).Append(name).ToArray());
    }

    public IPatchExpression<T> Delete<TElement>(Expression<Func<T, TElement>> expression)
    {
        return delete(toSegments(expression));
    }

    private IPatchExpression<T> set<TValue>(string path, TValue value)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "set");
        patch.Add("value", value);
        patch.Add("path", path);
        _patchSet.Add(new PatchData(Items: patch, false));
        return this;
    }

    private IPatchExpression<T> set<TValue>(string[] segments, TValue value, MemberInfo? member = null)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("type", "set");
        patch.Add("value", value);
        addPath(patch, segments);

        // marten#6537: a property or field, not a dictionary key, can declare a converter of its own
        _patchSet.Add(new PatchData(Items: patch, false, member is PropertyInfo or FieldInfo ? member : null));
        return this;
    }

    private IPatchExpression<T> delete(string path)
    {
        var patch = new Dictionary<string, object>();
        patch.Add("path", path);
        patch.Add("type", "delete");
        _patchSet.Add(new PatchData(Items: patch, false));
        return this;
    }

    private IPatchExpression<T> delete(string[] segments)
    {
        var patch = new Dictionary<string, object>();
        addPath(patch, segments);
        patch.Add("type", "delete");
        _patchSet.Add(new PatchData(Items: patch, false));
        return this;
    }

    /// <summary>
    ///     #6438: mt_jsonb_patch splits "path" at every '.', so a dictionary key that holds one, such as
    ///     "north.east", was split into two segments and the patch silently addressed nothing. When a segment
    ///     holds a '.', the segments also travel as "path_segments", which the function takes as they are.
    ///     "path" stays for everything that reads it on this side (the duplicated-field refresh of #5295).
    ///     The segments are one string joined with the ASCII unit separator rather than a JSON array: the
    ///     wrapper of a "set" is serialized with type names, which would turn an array into an object.
    /// </summary>
    private static void addPath(Dictionary<string, object> patch, string[] segments)
    {
        patch.Add("path", segments.Join("."));
        if (segments.Any(x => x.Contains('.')))
        {
            patch.Add("path_segments", segments.Join(PathSegmentSeparator.ToString()));
        }
    }

    internal const char PathSegmentSeparator = '\u001f';

    private string toDuplicateTarget(Expression expression)
    {
        var segments = toSegments(expression);
        if (segments.Any(x => x.Contains('.')))
        {
            // mt_jsonb_duplicate splits each target at '.', and its targets carry no segments form
            throw new ArgumentOutOfRangeException(nameof(expression),
                $"Marten cannot duplicate to '{expression}': the key '{segments.First(x => x.Contains('.'))}' holds a '.', which a duplicate target cannot address. See https://github.com/JasperFx/marten/issues/6438");
        }

        return segments.Join(".");
    }

    private string[] toSegments(Expression expression) => toSegments(expression, findMembers(expression));

    private static IReadOnlyList<MemberInfo> findMembers(Expression expression)
    {
        var visitor = new PatchingMemberFinder();
        visitor.Visit(expression);
        return visitor.Members.ToArray();
    }

    private string[] toSegments(Expression expression, IReadOnlyList<MemberInfo> members)
    {
        // #5735: a union is stored as its bare active case, so neither IUnion.Value nor a cast to a case is a
        // key in the JSON. A patch path through one would write a phantom node beside the real data.
        if (members.Any(x => x is UnionCaseCast ||
                                     (x.Name == "Value" && x.DeclaringType != null && x.DeclaringType.IsUnion())))
        {
            throw Marten.Exceptions.MartenErrorReference.BadLinq(
                $"Marten cannot patch '{expression}': a C# union is stored as its active case, so a member of a "
                + "case has no fixed path. Patch the whole union member instead, e.g. Set(x => x.Payment, value).");
        }

        // #5290: ToJsonKey, not Name.FormatCase. Casing alone ignores serializer member aliases
        // ([JsonPropertyName], and [JsonProperty] through Marten.Newtonsoft's resolver), so a patch
        // on an aliased member wrote a phantom node beside the real one -- the patch reported
        // success, every reader kept seeing the old value, and the next full save erased the
        // evidence. ToJsonKey is the same resolution QueryableMember uses, so the patch path and
        // the LINQ provider now agree about where a member lives by construction rather than by
        // coincidence. IndexerKeyInfo (dictionary keys) declares no attributes, so it keeps the
        // casing-only behavior it had.
        return members.Select(x => x.ToJsonKey(_session.Serializer.Casing)).ToArray();
    }

    private string toPathExpression(Expression expression)
        => new JsonPathCreator(_session.Serializer).Build(expression);

    private DbObjectName PatchFunction => new PostgresqlObjectName(_session.Options.DatabaseSchemaName, "mt_jsonb_patch");
}
