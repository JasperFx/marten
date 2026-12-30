#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Npgsql;
using NpgsqlTypes;

namespace Marten.Events.Projections.Flattened;

/// <summary>
///     A mapping that is more than a member of the event, such as <c>x => x.Miles * 2</c>. The members in it do not
///     say what the value is, so the expression itself is run.
/// </summary>
internal static class ComputedValue
{
    /// <summary>
    ///     The mapping when it has to be run, or null when it only names a member (<c>x => x.Customer.Name</c>),
    ///     which is read through the members
    /// </summary>
    public static LambdaExpression? From(LambdaExpression mapping)
    {
        return isMember(mapping.Body) ? null : mapping;
    }

    private static bool isMember(Expression body)
    {
        var expression = body;
        var found = false;

        while (true)
        {
            switch (expression)
            {
                case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } cast
                    when !cutsOffTheFraction(cast):
                    expression = cast.Operand;
                    break;

                case MemberExpression { Expression: not null } member:
                    found = true;
                    expression = member.Expression;
                    break;

                default:
                    return found && expression is ParameterExpression;
            }
        }
    }

    // (int)x.Price: C# cuts the fraction off, and PostgreSQL rounds the decimal it is sent for an integer column
    private static bool cutsOffTheFraction(UnaryExpression cast)
    {
        return Type.GetTypeCode(notNullable(cast.Operand.Type)) is TypeCode.Decimal or TypeCode.Double or TypeCode.Single
               && Type.GetTypeCode(notNullable(cast.Type)) is >= TypeCode.SByte and <= TypeCode.UInt64;
    }

    private static Type notNullable(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Compiles the mapping expression that the application registered, and closes a generic setter over its types, as the member setters of this projection do.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The event and value types come from the mapping expression that the application registered, which roots them.")]
    public static IParameterSetter<IEvent> BuildSetter<T>(LambdaExpression mapping, StoreOptions storeOptions)
    {
        // A key is declared as an object. What is boxed decides the type of the parameter
        var body = mapping.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert } box && box.Type == typeof(object))
        {
            body = box.Operand;
        }

        var (dbType, transform) = FlatTableProjection.ResolveLeafStorage(body.Type, storeOptions);

        var source = Expression.Lambda(new NullsThrowAlike().Visit(body), mapping.Parameters).Compile();
        var setter = typeof(ParameterSetter<,>).CloseAndBuildAs<object>(source, dbType, transform!, typeof(T), body.Type);

        return new EventForwarder<T>(new NullOnTheWay<T>((IParameterSetter<T>)setter, dbType));
    }

    /// <summary>
    ///     A null on the way to the value writes a null, as it does for a nested member. Without this,
    ///     <c>x => x.Name.Trim()</c> would stop the projection at an event that has no name.
    /// </summary>
    private class NullOnTheWay<T>: IParameterSetter<T>
    {
        private readonly IParameterSetter<T> _inner;
        private readonly NpgsqlDbType _dbType;

        public NullOnTheWay(IParameterSetter<T> inner, NpgsqlDbType dbType)
        {
            _inner = inner;
            _dbType = dbType;
        }

        public void SetValue(NpgsqlParameter parameter, T source)
        {
            try
            {
                _inner.SetValue(parameter, source);
            }
            catch (NullReferenceException)
            {
                parameter.NpgsqlDbType = _dbType;
                parameter.Value = DBNull.Value;
            }
        }
    }

    /// <summary>
    ///     <c>x.Maybe.Value</c> and <c>(int)x.Maybe</c> report a null with an <see cref="InvalidOperationException" />,
    ///     which code called by the mapping can throw for other reasons. Made the same as a null reference here.
    /// </summary>
    private class NullsThrowAlike: ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            return node.Member.Name == nameof(Nullable<int>.Value) && isNullable(node.Expression?.Type)
                ? unlessNull(Visit(node.Expression)!, node.Update)
                : base.VisitMember(node);
        }

        protected override Expression VisitUnary(UnaryExpression node)
        {
            return node.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked &&
                   isNullable(node.Operand.Type) && node.Type.IsValueType && !isNullable(node.Type)
                ? unlessNull(Visit(node.Operand)!, node.Update)
                : base.VisitUnary(node);
        }

        private static Expression unlessNull(Expression nullable, Func<Expression, Expression> read)
        {
            var value = Expression.Variable(nullable.Type);
            var result = read(value);

            return Expression.Block([value],
                Expression.Assign(value, nullable),
                Expression.Condition(Expression.Equal(value, Expression.Constant(null, nullable.Type)),
                    Expression.Throw(Expression.New(typeof(NullReferenceException)), result.Type),
                    result));
        }

        private static bool isNullable(Type? type) => type != null && Nullable.GetUnderlyingType(type) != null;
    }
}
