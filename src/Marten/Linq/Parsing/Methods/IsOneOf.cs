#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using JasperFx.Core.Reflection;
using Marten.Linq.Members;
using Marten.Linq.SqlGeneration.Filters;
using Marten.Util;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Parsing.Methods;

internal class IsOneOf: IMethodCallParser
{
    public bool Matches(MethodCallExpression expression)
    {
        return (expression.Method.Name == nameof(LinqExtensions.IsOneOf)
                || (expression.Method.Name == nameof(LinqExtensions.In) &&
                    !expression.Arguments.First().Type.IsGenericEnumerable()))
               && expression.Method.DeclaringType == typeof(LinqExtensions);
    }

    public ISqlFragment Parse(IQueryableMemberCollection memberCollection, IReadOnlyStoreOptions options,
        MethodCallExpression expression)
    {
        var queryableMember = memberCollection.MemberFor(expression.Arguments[0]);
        var values = expression.Arguments[1].ReduceToConstant().Value!;

        if (queryableMember is ICollectionMember collectionMember)
        {
            return new CollectionIsOneOfFilter(collectionMember, values);
        }

        if (queryableMember.MemberType.IsEnum)
        {
            return IsOneOfFilter.ForEnum(queryableMember, values, options.Serializer());
        }
        else if (queryableMember.IsGenericInterfaceImplementation(typeof(IValueTypeMember<,>)))
        {
            /* Unwrapping is required for nullable value types of the form: System.Nullable`1[ValueTypeTests.StrongTypedId.Issue2Id][]
             otherwise we get exceptions such as: Object of type 'System.Nullable`1[ValueTypeTests.StrongTypedId.Issue2Id][]' cannot be converted to type 'System.Collections.Generic.IEnumerable`1[ValueTypeTests.StrongTypedId.Issue2Id]'
             */
            var unwrappedValues = values.UnwrapIEnumerableOfNullables();
            var commandParameter = queryableMember.CallGenericInterfaceMethod(typeof(IValueTypeMember<,>), "ConvertFromWrapperArray", unwrappedValues);
            return new IsOneOfFilter(queryableMember, new CommandParameter(commandParameter));
        }

        return new IsOneOfFilter(queryableMember, new CommandParameter(values));
    }
}

internal class IsOneOfFilter: ISqlFragment
{
    /// <summary>
    ///     marten#6382: <c>member = ANY(?)</c> for a captured collection of values. A collection of strong-typed ids
    ///     or other value types is bound as an array of the wrapped values, the way <c>IsOneOf()</c> already binds it;
    ///     Npgsql has no mapping for an array of the wrapper type itself and threw InvalidCastException. The three
    ///     Contains() parsers (one per binding the C# compiler can pick) all come through here.
    /// </summary>
    internal static ISqlFragment ForCapturedValues(IQueryableMember member, object values)
    {
        var valueTypeInterface = member.GetType().GetInterfaces().FirstOrDefault(x =>
            x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IValueTypeMember<,>));

        if (valueTypeInterface != null)
        {
            var outer = valueTypeInterface.GetGenericArguments()[0];
            var element = elementTypeOf(values.GetType());

            // Only a collection of the wrapper itself is unwrapped. A collection of the inner values is bound as is.
            if (element != null && (Nullable.GetUnderlyingType(element) ?? element) == outer)
            {
                var unwrappedValues = values.UnwrapIEnumerableOfNullables();
                var converted = member.CallGenericInterfaceMethod(typeof(IValueTypeMember<,>),
                    "ConvertFromWrapperArray", unwrappedValues);
                return new IsOneOfFilter(member, new CommandParameter(converted));
            }
        }

        return new IsOneOfFilter(member, new CommandParameter(values));
    }

    /// <summary>
    ///     <c>member = ANY(?)</c> for a list of enum values, each in the form the member holds it. A duplicated field has
    ///     a form of its own.
    /// </summary>
    internal static ISqlFragment ForEnum(IQueryableMember member, object values, ISerializer serializer)
    {
        if (member is DuplicatedField field)
        {
            return CompoundWhereFragment.And(
                new IsOneOfFilter(field, new DuplicatedEnumParameter(field, serializer, (Array)values)),
                new IsNotNullFilter(field));
        }

        // #5376: the fragment renders each value with ToString() unless it is told otherwise, and
        // that is the declared name rather than the one the serializer stored (weasel#591).
        return new EnumIsOneOfWhereFragment(values, serializer.EnumStorage, member.TypedLocator,
            EnumMemberNames.RendererFor(serializer, member.MemberType));
    }

    private static Type? elementTypeOf(Type collectionType)
    {
        if (collectionType.IsArray) return collectionType.GetElementType();

        return collectionType.GetInterfaces()
            .FirstOrDefault(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            ?.GetGenericArguments()[0];
    }

    private readonly ISqlFragment _member;
    private readonly ISqlFragment _parameter;

    public IsOneOfFilter(ISqlFragment member, ISqlFragment parameter)
    {
        _member = member;
        _parameter = parameter;
    }

    public void Apply(ICommandBuilder builder)
    {
        _member.Apply(builder);
        builder.Append(" = ANY(");
        _parameter.Apply(builder);
        builder.Append(')');
    }

}
