#nullable enable
using System;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Marten.Linq.Parsing;
using Marten.Util;

namespace Marten.Events.Schema;

/// <summary>
/// Helpers that build compiled-delegate reader functions from the same
/// member expressions <c>EventTableColumn</c> already uses to declare its
/// column. Used by the closed-shape event-storage hierarchy (#4410 W4)
/// so the read path never calls reflection per row.
/// </summary>
/// <remarks>
/// <para>
/// The codegen path emits direct C# (<c>@event.Member = reader.GetFieldValue&lt;T&gt;(index);</c>)
/// inline into the generated <c>ApplyReaderDataToEvent</c> body. The
/// closed-shape equivalent compiles the same statement to a delegate
/// <i>once</i> at column construction time. Per-row cost is one virtual
/// call (<see cref="IEventTableColumn.ReadValueSync"/>) + one direct
/// member write — no reflection, no boxing for value-typed members.
/// </para>
/// </remarks>
internal static class EventColumnReaders
{
    /// <summary>
    /// Builds a sync reader from a member-access expression like
    /// <c>x =&gt; x.Id</c>. The returned delegate is equivalent to:
    /// <code>
    /// (reader, index, @event) =&gt; @event.Id = reader.GetFieldValue&lt;Guid&gt;(index);
    /// </code>
    /// Caller is responsible for the <c>IsDBNull</c> check before invocation.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Every column Marten declares through these helpers (tenant id, correlation id, causation id, user name) is a string, which the closed set names, so the reflective fallback is only reached by a column type added outside that set. Under a JIT the fallback is correct.")]
    public static Action<DbDataReader, int, IEvent> BuildSync(Expression<Func<IEvent, object>> memberExpression)
    {
        var member = MemberFinder.Determine(memberExpression).Single();
        var memberType = member.GetMemberType()!;

        // #6301: closed here for the same reason as BuildAsync below. GetFieldValue<T> closed with
        // MakeGenericMethod has no native code under Native AOT unless something else instantiated it.
        if (memberType == typeof(Guid)) return BuildSyncImpl<Guid>(member);
        if (memberType == typeof(Guid?)) return BuildSyncImpl<Guid?>(member);
        if (memberType == typeof(string)) return BuildSyncImpl<string>(member);
        if (memberType == typeof(long)) return BuildSyncImpl<long>(member);
        if (memberType == typeof(int)) return BuildSyncImpl<int>(member);
        if (memberType == typeof(bool)) return BuildSyncImpl<bool>(member);
        if (memberType == typeof(DateTimeOffset)) return BuildSyncImpl<DateTimeOffset>(member);
        if (memberType == typeof(DateTime)) return BuildSyncImpl<DateTime>(member);

        return BuildSyncReflectively(memberType, member);
    }

    private static Action<DbDataReader, int, IEvent> BuildSyncImpl<T>(MemberInfo member)
    {
        var setter = buildSetter<T>(member);
        return (reader, index, @event) => setter(@event, reader.GetFieldValue<T>(index));
    }

    /// <summary>The escape hatch for a column type the closed set above does not name.</summary>
    [RequiresDynamicCode("Closes DbDataReader.GetFieldValue<T> with MethodInfo.MakeGenericMethod")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "DbDataReader.GetFieldValue<T> puts no DynamicallyAccessedMembers requirements on T.")]
    private static Action<DbDataReader, int, IEvent> BuildSyncReflectively(Type memberType, MemberInfo member)
    {
        var readerParam = Expression.Parameter(typeof(DbDataReader), "reader");
        var indexParam = Expression.Parameter(typeof(int), "index");
        var eventParam = Expression.Parameter(typeof(IEvent), "@event");

        var getFieldValueMethod = Marten.Util.ReflectionExtensions.DbDataReaderGetFieldValue.MakeGenericMethod(memberType);

        var getValueCall = Expression.Call(readerParam, getFieldValueMethod, indexParam);

        var memberAccess = Expression.MakeMemberAccess(eventParam, member);
        var assign = Expression.Assign(memberAccess, getValueCall);

        return Expression.Lambda<Action<DbDataReader, int, IEvent>>(
            assign, readerParam, indexParam, eventParam).Compile();
    }

    /// <summary>
    /// Builds an async reader from the same member expression. The
    /// returned delegate awaits <see cref="DbDataReader.GetFieldValueAsync{T}(int, CancellationToken)"/>
    /// then assigns the result.
    /// </summary>
    /// <remarks>
    /// Returns a delegate over an actual <c>async</c> method (compiled
    /// lambda + state machine) rather than a manually-built expression
    /// tree because async/await synthesis is too involved to reproduce
    /// with <see cref="Expression"/>. The compiled body is the standard
    /// "await GetFieldValueAsync; assign" pattern.
    /// </remarks>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Every column Marten declares through these helpers (tenant id, correlation id, causation id, user name) is a string, which the closed set names, so the reflective fallback is only reached by a column type added outside that set. Under a JIT the fallback is correct.")]
    public static Func<DbDataReader, int, IEvent, CancellationToken, Task> BuildAsync(
        Expression<Func<IEvent, object>> memberExpression)
    {
        var member = MemberFinder.Determine(memberExpression).Single();
        var memberType = member.GetMemberType()!;

        // BuildAsyncImpl<T> is closed here, where the compiler emits the instantiation, rather than
        // through MakeGenericMethod: every column the events table declares is one of these types, and
        // under Native AOT a runtime-closed generic method has no native code -- so the reflective
        // route below throws on the first event read, which is every AggregateStreamAsync,
        // FetchForWriting and projection. Same shape of fix as #5328.
        if (memberType == typeof(Guid)) return BuildAsyncImpl<Guid>(member);
        if (memberType == typeof(Guid?)) return BuildAsyncImpl<Guid?>(member);
        if (memberType == typeof(string)) return BuildAsyncImpl<string>(member);
        if (memberType == typeof(long)) return BuildAsyncImpl<long>(member);
        if (memberType == typeof(int)) return BuildAsyncImpl<int>(member);
        if (memberType == typeof(bool)) return BuildAsyncImpl<bool>(member);
        if (memberType == typeof(DateTimeOffset)) return BuildAsyncImpl<DateTimeOffset>(member);
        if (memberType == typeof(DateTime)) return BuildAsyncImpl<DateTime>(member);

        return BuildAsyncReflectively(memberType, member);
    }

    /// <summary>The escape hatch for a column type the closed set above does not name. Fine under a
    /// JIT, and the only thing left that a Native AOT build cannot run.</summary>
    [RequiresDynamicCode("Closes BuildAsyncImpl<T> with MethodInfo.MakeGenericMethod")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "BuildAsyncImpl<T> puts no DynamicallyAccessedMembers requirements on T.")]
    private static Func<DbDataReader, int, IEvent, CancellationToken, Task> BuildAsyncReflectively(
        Type memberType, MemberInfo member)
    {
        var helper = typeof(EventColumnReaders)
            .RequireMethod(nameof(BuildAsyncImpl), BindingFlags.NonPublic | BindingFlags.Static)
            .MakeGenericMethod(memberType);

        return (Func<DbDataReader, int, IEvent, CancellationToken, Task>)helper.Invoke(null, new object[] { member })!;
    }

    private static Func<DbDataReader, int, IEvent, CancellationToken, Task> BuildAsyncImpl<T>(MemberInfo member)
    {
        var setter = buildSetter<T>(member);

        // The returned delegate awaits the typed GetFieldValueAsync<T> and assigns.
        return async (reader, index, @event, cancellation) =>
        {
            var value = await reader.GetFieldValueAsync<T>(index, cancellation).ConfigureAwait(false);
            setter(@event, value);
        };
    }

    // Compiled once per column: (e, v) => e.Member = v
    private static Action<IEvent, T> buildSetter<T>(MemberInfo member)
    {
        var eventParam = Expression.Parameter(typeof(IEvent), "@event");
        var valueParam = Expression.Parameter(typeof(T), "value");
        var memberAccess = Expression.MakeMemberAccess(eventParam, member);
        var assign = Expression.Assign(memberAccess, valueParam);
        return Expression.Lambda<Action<IEvent, T>>(assign, eventParam, valueParam).Compile();
    }
}
