#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Exceptions;
using Marten.Linq.Members;
using Marten.Linq.Members.ValueCollections;
using Weasel.Postgresql;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.Parsing;

[UnconditionalSuppressMessage("Trimming", "IL2075",
    Justification = "Class-level: PublicMethods/PublicProperties access via a Type obtained from object.GetType() / GetGenericArguments. Source instance is preserved at the StoreOptions / projection-registration boundary.")]
public static class LinqInternalExtensions
{
    // private static Type[] _valueTypes = new Type[]
    // {
    //     typeof(Guid), typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly)
    // };

    private static readonly List<Type> _valueTypes = new();

    static LinqInternalExtensions()
    {
        addValueType<Guid>();
        addValueType<DateTime>();
        addValueType<DateTimeOffset>();
        addValueType<DateOnly>();
        addValueType<TimeOnly>();

        _valueTypes.Add(typeof(string));
    }

    private static void addValueType<T>() where T : struct
    {
        _valueTypes.Add(typeof(T));
        _valueTypes.Add(typeof(T?));
    }

    public static string CorrectJsonPathOperator(this string op)
    {
        return op == "=" ? "==" : op;
    }

    public static bool IsValueTypeForQuerying(this Type type)
    {
        return type.IsSimple() || _valueTypes.Contains(type) || type.IsEnum ||
               (type.IsNullable() && type.GetInnerTypeFromNullable().IsEnum);
    }

    public static IQueryableMember MemberFor<T>(this IQueryableMemberCollection collection,
        Expression<Func<T, object>> propertyExpression)
    {
        var members = MemberFinder.Determine(propertyExpression);
        return collection.MemberFor(members);
    }

    public static IQueryableMember MemberFor(this IQueryableMemberCollection collection,
        string memberName)
    {
        var member = collection.ElementType.GetProperty(memberName) ??
                     (MemberInfo)collection.ElementType.GetField(memberName)!;

        return collection.FindMember(member);
    }

    // Assume there's a separate member for the usage of a member with methods
    // i.e., StringMember.ToLower()
    // Dictionary fields will create a separate "dictionary value field"
    /// <summary>
    /// Use to find the correct queryable member for an expression. Example: collectionMember.MemberFor(node.Method.Arguments[0])
    /// </summary>
    /// <param name="collection"></param>
    /// <param name="expression"></param>
    /// <returns></returns>
    /// <exception cref="BadLinqExpressionException"></exception>
    public static IQueryableMember MemberFor(this IHasChildrenMembers collection, Expression expression)
    {
        if (expression is ParameterExpression)
        {
            if (collection is IValueCollectionMember collectionMember) return collectionMember.Element;

            return new RootMember(expression.Type);
        }

        // #6504: MemberFinder drops an indexer, so x.Children[0].Tags came back as x.Children.Tags and matched nothing
        if (collection is IQueryableMemberCollection queryable && expression.HasIndexer())
        {
            return queryable.MemberForIndexedChain(expression);
        }

        var members = MemberFinder.Determine(expression);
        if (members.Length == 0)
        {
            throw Marten.Exceptions.MartenErrorReference.BadLinq("Unable to find any queryable members in expression " + expression);
        }

        var member = collection.FindMember(members[0]);

        for (var i = 1; i < members.Length; i++)
        {
            if (member is IHasChildrenMembers m)
            {
                member = m.FindMember(members[i]);
            }
            else
            {
                throw Marten.Exceptions.MartenErrorReference.BadLinq("Marten can not (yet) deal with " + expression);
            }
        }

        return member;
    }

    // Assume there's a separate member for the usage of a member with methods
    // i.e., StringMember.ToLower()
    // Dictionary fields will create a separate "dictionary value field"
    /// <summary>
    /// Find the queryable member against a collection using an Expression that represents
    /// the accessor of that expression
    /// </summary>
    /// <param name="collection"></param>
    /// <param name="expression"></param>
    /// <param name="invalidExpression"></param>
    /// <returns></returns>
    /// <exception cref="BadLinqExpressionException"></exception>
    public static IQueryableMember MemberFor(this IHasChildrenMembers collection, Expression expression,
        string invalidExpression)
    {
        if (collection is IValueCollectionMember valueCollection)
        {
            // #5941: only the element itself is the element. OrderBy(n => n.Length) over flattened strings used to
            // order by the string, because every expression over a value collection was taken as its element.
            var elementMembers = valueCollection.ElementType == typeof(string) && expression is not ParameterExpression
                ? MemberFinder.Determine(expression, invalidExpression)
                : [];

            if (elementMembers.Length == 0)
            {
                return valueCollection.Element;
            }

            return collection.MemberFor(elementMembers);
        }

        if (expression is ParameterExpression)
        {
            return new RootMember(expression.Type);
        }

        var members = MemberFinder.Determine(expression, invalidExpression);
        if (members.Length == 0)
        {
            throw Marten.Exceptions.MartenErrorReference.BadLinq("Unable to find any queryable members in expression " + expression);
        }

        var member = collection.FindMember(members[0]);

        for (var i = 1; i < members.Length; i++)
        {
            if (member is IHasChildrenMembers m)
            {
                member = m.FindMember(members[i]);
            }
            else
            {
                throw Marten.Exceptions.MartenErrorReference.BadLinq("Marten can not (yet) deal with " + expression);
            }
        }

        return member;
    }

    public static IQueryableMember MemberFor(this IHasChildrenMembers collection, MemberInfo[] members)
    {
        if (members.Length == 0)
        {
            // A bare lambda parameter over a value collection, e.g. x.Colors.Any(c => c == value),
            // has no member chain at all -- the "member" is the collection element itself
            if (collection is IValueCollectionMember valueCollection)
            {
                return valueCollection.Element;
            }

            throw Marten.Exceptions.MartenErrorReference.BadLinq(
                $"Marten cannot derive a queryable member from an empty member chain against {collection}");
        }

        var member = collection.FindMember(members[0]);
        for (var i = 1; i < members.Length; i++)
        {
            if (member is IHasChildrenMembers m)
            {
                member = m.FindMember(members[i]);
            }
            else
            {
                throw Marten.Exceptions.MartenErrorReference.BadLinq("Marten does not (yet) support using member chain: " +
                                                     members.Select(x => x.Name).Join("."));
            }
        }

        return member;
    }

    /// <summary>
    ///     marten#6419: does LINQ translate <paramref name="type" /> as a dictionary? That is any type closing
    ///     <c>IDictionary&lt;,&gt;</c>, and a member declared as <c>IReadOnlyDictionary&lt;,&gt;</c> itself, which the
    ///     serializer stores the same way. A class that implements only <c>IReadOnlyDictionary&lt;,&gt;</c> is left alone:
    ///     it can carry other members, and it was never read as a dictionary.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Closes() only asks whether a type that a LINQ expression tree uses implements IDictionary<,> (or IReadOnlyDictionary<,>). Those interfaces are named statically here, so the trimmer keeps their implementations on every type it keeps; a type that lost one is not used as a dictionary, and false is the right answer.")]
    internal static bool IsDictionaryType(this Type? type)
    {
        if (type == null) return false;

        return type.Closes(typeof(IDictionary<,>)) || type.IsReadOnlyDictionaryInterface();
    }

    /// <summary>
    ///     marten#6419: is <paramref name="type" /> the <c>IReadOnlyDictionary&lt;,&gt;</c> interface itself, closed?
    /// </summary>
    internal static bool IsReadOnlyDictionaryInterface(this Type? type)
    {
        return type is { IsGenericType: true } && type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>);
    }

    /// <summary>
    ///     #5949: is <paramref name="call" /> a positional read of a collection element, <c>x.List[1]</c> or
    ///     <c>x.Values.ElementAt(1)</c>? A dictionary indexer reads by key and is not.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Closes() only asks whether a type that a LINQ expression tree uses implements IDictionary<,> (or IReadOnlyDictionary<,>). Those interfaces are named statically here, so the trimmer keeps their implementations on every type it keeps; a type that lost one is not used as a dictionary, and false is the right answer.")]
    internal static bool IsElementIndexer(this MethodCallExpression call)
    {
        if (call.Method.Name == "get_Item")
        {
            var declaringType = call.Method.DeclaringType;
            return call.Object != null && call.Arguments.Count == 1 && call.Arguments[0].Type == typeof(int) &&
                   declaringType != null && !declaringType.Closes(typeof(IDictionary<,>)) &&
                   !declaringType.Closes(typeof(IReadOnlyDictionary<,>));
        }

        return call.Method.DeclaringType == typeof(Enumerable) && call.Method.Name == nameof(Enumerable.ElementAt) &&
               call.Arguments.Count == 2 && call.Arguments[1].Type == typeof(int);
    }

    /// <summary>
    ///     Is <paramref name="call" /> a read of a dictionary by its key, <c>x.Tags["a"]</c>?
    /// </summary>
    internal static bool IsDictionaryIndexer(this MethodCallExpression call)
    {
        return call is { Method.Name: "get_Item", Object: not null } && call.Method.DeclaringType.IsDictionaryType();
    }

    /// <summary>
    ///     #5949: does the member chain <paramref name="expression" /> read a collection element by position,
    ///     <c>x.Values[1]</c>, <c>x.Grid[1][0]</c> or <c>x.Children[0].Name</c>, or a dictionary by its key,
    ///     <c>x.Tags["a"].Length</c>? MemberFinder cannot follow an indexer, so such a chain is resolved by
    ///     <see cref="MemberForIndexedChain" /> instead.
    /// </summary>
    internal static bool HasIndexer(this Expression? expression)
    {
        while (expression != null)
        {
            switch (expression)
            {
                case BinaryExpression { NodeType: ExpressionType.ArrayIndex }:
                    return true;

                case MethodCallExpression call when call.IsElementIndexer() || call.IsDictionaryIndexer():
                    return true;

                case MethodCallExpression call:
                    expression = call.Object ?? call.Arguments.FirstOrDefault();
                    break;

                case MemberExpression member:
                    expression = member.Expression;
                    break;

                case UnaryExpression unary:
                    expression = unary.Operand;
                    break;

                case LambdaExpression lambda:
                    expression = lambda.Body;
                    break;

                default:
                    return false;
            }
        }

        return false;
    }

    /// <summary>
    ///     #5949: resolve a member chain that reads collection elements by position or by key. It goes through the same
    ///     SimpleExpression walk a Where() comparison has always used for <c>x.Values[1] == 3</c>, so an index
    ///     resolves to the same member wherever it appears.
    /// </summary>
    internal static IQueryableMember MemberForIndexedChain(this IQueryableMemberCollection collection,
        Expression expression)
    {
        if (expression is LambdaExpression lambda)
        {
            expression = lambda.Body;
        }

        var simple = new SimpleExpression(collection, expression);
        return simple.Member ??
               throw Marten.Exceptions.MartenErrorReference.BadLinq(
                   $"Marten cannot translate '{expression}' to a member of the document");
    }

    /// <summary>
    ///     The member for a collection in the document. A collection inside a dictionary value, <c>x.Lists["a"]</c>, has none.
    /// </summary>
    internal static T CollectionFor<T>(this IQueryableMemberCollection collection, Expression expression)
        where T : class, ICollectionMember
    {
        return collection.MemberFor(expression) as T ??
               throw Marten.Exceptions.MartenErrorReference.BadLinq(
                   $"Marten does not (yet) support searching the collection '{expression}'");
    }

    public static ISqlFragment ReduceToValue(this IQueryableMemberCollection collection, Expression expression)
    {
        if (expression is ConstantExpression c)
        {
            return new CommandParameter(c);
        }

        if (expression is MemberExpression m)
        {
            if (m.Expression is ConstantExpression)
            {
                // #5361: this used to compile its own lambda. Going through ReduceToConstant instead
                // means there is exactly one implementation of "evaluate a closed expression", so the
                // reflective walk and the Native AOT fallback below cover this call site too.
                return new CommandParameter(expression.ReduceToConstant().Value);
            }

            return collection.MemberFor(expression);
        }

        throw Marten.Exceptions.MartenErrorReference.BadLinq("Marten does not (yet) know how to process a Linq value for " +
                                             expression);
    }

    public static bool IsCompilableExpression(this MemberExpression node)
    {
        // A MemberExpression is reducible to a constant at parse time iff its inner
        // subtree contains no free ParameterExpression -- which correctly covers both
        // compiler-emitted closure captures (Property(Constant(<displayClass>), "p"))
        // *and* shapes whose inner is a MethodCall over closure-captured values
        // (e.g. Member(Call(ElementAt, [Member(Constant(<displayClass>), "list"),
        // Constant(2)]), "Date")).
        //
        // The previous heuristic gated on `node.Expression.ToString().StartsWith("value(")`,
        // which incidentally covered MethodCall shapes whose printed form started with
        // the closure access, *but* missed programmatic receivers whose wrapper type
        // overrides ToString() (the #4599 trigger). The "no free parameter" structural
        // check is the precise predicate the heuristic was approximating and handles
        // both cases correctly.
        if (node.Expression == null) return true;

        var finder = new FreeParameterFinder();
        finder.Visit(node.Expression);
        return finder.Found == null;
    }

    public static bool TryToParseConstant(this Expression? expression, [NotNullWhen(true)]out ConstantExpression? constant)
    {
        if (expression == null)
        {
            constant = default;
            return false;
        }

        if (expression is ConstantExpression c)
        {
            constant = ReduceToConstant(expression);
            return true;
        }

        if (expression is MemberExpression m && m.IsCompilableExpression())
        {
            constant = ReduceToConstant(expression);
            return true;
        }

        // An array literal written inline, `new[] { "a", "b" }.Contains(x.Name)`, reaches the parser
        // as a NewArrayInit rather than as a constant. While none of its elements reads a lambda
        // parameter it is just a value -- the same one a captured local array would have been.
        if (expression is NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array &&
            isArrayLiteralValue(array))
        {
            constant = ReduceToConstant(expression);
            return true;
        }

        // #5943: anything else that reads no lambda parameter is a value as well -- an array index,
        // `Lookup.Grid[1][0]`, an indexer, `Lookup.Names[2]` or `Lookup.Limits["max"]`, a static member, a
        // member of one, or arithmetic over any of those. Evaluating the whole closed subtree here, rather
        // than letting each parser walk into it, is what stops the parsers treating a static or captured
        // collection as a member of the document. Nothing here can read the document, because every
        // document member hangs off a lambda parameter.
        if (IsClosedValue(expression))
        {
            constant = ReduceToConstant(expression);
            return true;
        }

        constant = default;
        return false;
    }

    /// <summary>
    ///     True when <paramref name="expression" /> is a value Marten can evaluate on the client: it reads no
    ///     lambda parameter, and it is not a lambda or a query of its own.
    /// </summary>
    internal static bool IsClosedValue(this Expression expression)
    {
        switch (expression)
        {
            case LambdaExpression:
            case ParameterExpression:
            case UnaryExpression { NodeType: ExpressionType.Quote }:
                return false;
        }

        // A query is not a value: a closed IQueryable keeps going to the parsers that know what to do
        // with one, exactly as before. Nor is a span, which cannot be boxed into a constant.
        if (expression.Type == typeof(void) || expression.Type.IsByRefLike ||
            typeof(IQueryable).IsAssignableFrom(expression.Type))
        {
            return false;
        }

        var parameters = new FreeParameterFinder();
        parameters.Visit(expression);
        return parameters.Found == null;
    }

    private static bool isArrayLiteralValue(NewArrayExpression array)
    {
        // An array built from a compiled query's own members, `new[] { First, Second }`, is reduced
        // here too. The plan then rebinds it element by element, from those members, on every
        // execution -- see CompiledQueryPlan.tryBindArrayElements.
        var parameters = new FreeParameterFinder();
        parameters.Visit(array);
        return parameters.Found == null;
    }

    /// <summary>
    ///     Write out the JSONPath locator for the current member within its collection
    /// </summary>
    /// <param name="member"></param>
    /// <param name="builder"></param>
    public static void WriteJsonPath(this IQueryableMember member, ICommandBuilder builder)
    {
        builder.Append(member.WriteJsonPath());
    }

    /// <summary>
    ///     The path from the document to this member as the text[] of PostgreSQL's #> operator, "Children", "0", "Tags"
    /// </summary>
    public static IEnumerable<string> JsonPathSegments(this IQueryableMember member)
    {
        return member.Ancestors.Append(member)
            .Where(x => x.JsonPathSegment.IsNotEmpty())
            .Select(x => x is QueryableMember { Member: ArrayIndexMember position }
                ? position.Index.ToString()
                : x.JsonPathSegment.Replace("[*]", ""));
    }

    internal static bool IsPosition(this IQueryableMember member)
    {
        return member is QueryableMember { Member: ArrayIndexMember };
    }

    /// <summary>
    ///     Whether this member is the element at a position, Children[1], or is reached through one. JSONB
    ///     containment matches an element wherever it is in its array, so its payload cannot say the position.
    /// </summary>
    internal static bool IsBehindPosition(this IQueryableMember member)
    {
        return member.IsPosition() || member.Ancestors.Any(IsPosition);
    }

    /// <summary>
    ///     Whether this is the result of ToUpper(), ToLower() or Trim(). It is not in the JSON, so neither containment
    ///     nor a jsonpath can compare it, only SQL.
    /// </summary>
    internal static bool IsComputedString(this IQueryableMember member)
    {
        return member is StringMember { Member: MethodInfo };
    }

    public static string WriteJsonPath(this IQueryableMember member)
    {
        // I judged it unnecessary to use a StringBuilder
        var jsonPath = "";
        foreach (var ancestor in member.Ancestors)
        {
            if (ancestor.JsonPathSegment.IsNotEmpty())
            {
                jsonPath = appendSegment(jsonPath, ancestor);
                jsonPath += ".";
            }
        }

        return appendSegment(jsonPath, member);
    }

    // The element at a position replaces the wildcard of its collection: "Children[*]." becomes "Children[0]"
    private static string appendSegment(string jsonPath, IQueryableMember member)
    {
        return member is QueryableMember { Member: ArrayIndexMember position }
            ? $"{jsonPath.TrimEnd('.').Replace("[*]", "")}[{position.Index}]"
            : jsonPath + member.JsonPathSegment;
    }

    public static string AddJsonPathParameter(this IDictionary<string, object> dict, object value)
    {
        var name = "val" + (dict.Count + 1);
        dict[name] = value;
        return "$" + name;
    }

    private static readonly Type[] valueExpressionTypes =
    {
        typeof(ConstantExpression)
    };

    /// <summary>
    ///     Returns the searched-for value argument of a Contains() call. The last argument
    ///     is not necessarily the value: on modern TFMs array.Contains(value) can bind to
    ///     MemoryExtensions.Contains(span, value, IEqualityComparer) whenever the element
    ///     type does not implement IEquatable (enums, most classes), and the compiler
    ///     supplies a null comparer as the trailing argument.
    /// </summary>
    public static Expression ContainsValueArgument(this MethodCallExpression call)
    {
        // Instance method (List<T>.Contains(value)) vs extension method
        // (Enumerable/MemoryExtensions.Contains(source, value, ...))
        return call.Object is null ? call.Arguments[1] : call.Arguments[0];
    }

    public static object Value(this Expression expression)
    {
        if (expression is ConstantExpression c)
        {
            return c.Value!;
        }

        return ReduceToConstant(expression).Value!;
    }

    public static bool IsValueExpression([NotNullWhen(true)]this Expression? expression)
    {
        if (expression == null)
        {
            return false;
        }

        return valueExpressionTypes.Any(t => t.IsInstanceOfType(expression)) ||
               expression.NodeType == ExpressionType.Lambda;
    }

    public static ConstantExpression ReduceToConstant(this Expression expression)
    {
        if (expression is LambdaExpression l)
        {
            expression = l.Body.As<BinaryExpression>().Right;
        }

        if (expression.NodeType == ExpressionType.Constant)
        {
            var constantExpression = (ConstantExpression)expression;
            var valueAsIQueryable = constantExpression.Value as IQueryable;
            if (valueAsIQueryable != null && valueAsIQueryable.Expression != constantExpression)
            {
                return (ConstantExpression)valueAsIQueryable.Expression;
            }

            return constantExpression;
        }

        // Guard: if the expression references a free ParameterExpression (one not
        // bound by a lambda *inside* the expression), wrapping it in our parameter-less
        // Lambda<Func<object>> below produces a body with unbound parameters, and
        // FastExpressionCompiler crashes with the confusing
        //   "variable 'x' of type 'Doc' referenced from scope '', but it is not defined"
        // message. That symptom (see #4599) is almost always a Linq-parser bug at the
        // call site; surface a clear error instead of leaking the FEC message.
        var freeParameterFinder = new FreeParameterFinder();
        freeParameterFinder.Visit(expression);
        if (freeParameterFinder.Found != null)
        {
            var p = freeParameterFinder.Found;
            throw Marten.Exceptions.MartenErrorReference.BadLinq(
                $"Marten cannot reduce the expression '{expression}' to a constant because it references the free parameter '{p.Name}' of type '{p.Type.Name}'. This usually indicates a Linq parser issue at the call site.");
        }

        // #5328: the overwhelmingly common shapes here are a closure field read
        // (`where x.Name == localVariable`), a compiled query's own property
        // (`q => q.Where(x => x.Name == QueryProperty)`), or a static member. Walking those
        // by reflection is both faster than emitting a lambda and the only option under
        // Native AOT, where FastExpressionCompiler falls back to Reflection.Emit and throws
        // PlatformNotSupportedException. Anything more exotic still goes through FEC.
        try
        {
            if (TryEvaluateWithoutCompiling(expression, out var evaluated))
            {
                return Expression.Constant(evaluated, expression.Type);
            }
        }
        catch (Exception e)
        {
            // Same contract as the FastExpressionCompiler path below: a value that cannot be read
            // (a null receiver in `where x.Id == someNullObject.Id`, a throwing getter) is a bad
            // Linq expression, not an internal reflection failure.
            throw Marten.Exceptions.MartenErrorReference.BadLinq(
                "Error while trying to find a value for the Linq expression " + expression, e);
        }

        var lambdaWithoutParameters = Expression.Lambda<Func<object>>(Expression.Convert(expression, typeof(object)));
        var compiledLambda = CompileValueReader(lambdaWithoutParameters);

        try
        {
            var value = compiledLambda();

            return Expression.Constant(value, expression.Type);
        }
        catch (Exception e)
        {
            throw Marten.Exceptions.MartenErrorReference.BadLinq(
                "Error while trying to find a value for the Linq expression " + expression, e);
        }
    }

    /// <summary>
    ///     Compile the parameter-less lambda that <see cref="ReduceToConstant" /> builds for the
    ///     shapes <see cref="TryEvaluateWithoutCompiling" /> declines.
    /// </summary>
    /// <remarks>
    ///     #5361: FastExpressionCompiler is Reflection.Emit underneath, so under Native AOT it threw
    ///     <c>PlatformNotSupportedException</c> for every shape the reflective walk does not cover —
    ///     leaving the parser one unrecognised expression shape away from a broken query. The BCL's
    ///     own expression interpreter needs no dynamic code and evaluates the same tree, so it takes
    ///     over wherever the platform cannot emit. FEC stays the default where it can run: this is on
    ///     the query-parsing path and FEC is considerably faster than interpreting.
    /// </remarks>
    internal static Func<object> CompileValueReader(Expression<Func<object>> lambda)
    {
        return CompileValueReader(lambda, RuntimeFeature.IsDynamicCodeSupported);
    }

    /// <summary>
    ///     Overload taking the platform capability explicitly so tests can exercise the interpreted
    ///     path on a runtime that happens to support emitting.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    internal static Func<object> CompileValueReader(Expression<Func<object>> lambda, bool canEmit)
    {
        return canEmit
            ? FastExpressionCompiler.ExpressionCompiler.CompileFast(lambda)
            : lambda.Compile(preferInterpretation: true);
    }

    /// <summary>
    ///     Evaluate the closed expression shapes Marten sees most often — constants, field and
    ///     property reads (instance or static), boxing/upcast and enum conversions, and array
    ///     literals of those — without compiling a delegate. Returns false for anything else so the
    ///     caller can fall back to <see cref="CompileValueReader(Expression{Func{object}})" />.
    /// </summary>
    /// <remarks>
    ///     #5328: <c>CompileFast</c> is Reflection.Emit under the covers, which Native AOT cannot
    ///     do. Every `where x.Member == captured` clause and every compiled-query parameter lands
    ///     here, so without this the first non-literal filter threw
    ///     <c>PlatformNotSupportedException: Dynamic code generation is not supported on this
    ///     platform</c>. Reflective member reads are AOT-safe as long as the declaring type
    ///     survives trimming, which it does for the consumer's own query and closure types.
    ///     #5361 gave the remaining shapes an interpreted fallback, so this is now a fast path
    ///     rather than the only thing standing between an AOT consumer and a broken query.
    /// </remarks>
    internal static bool TryEvaluateWithoutCompiling(Expression expression, out object? value)
    {
        switch (expression)
        {
            case ConstantExpression constant:
                value = constant.Value;
                return true;

            case MemberExpression { Member: FieldInfo field } member:
            {
                if (field.IsStatic)
                {
                    value = field.GetValue(null);
                    return true;
                }

                if (member.Expression == null || !TryEvaluateWithoutCompiling(member.Expression, out var target))
                {
                    value = null;
                    return false;
                }

                value = field.GetValue(target);
                return true;
            }

            case MemberExpression { Member: PropertyInfo property } member:
            {
                if (!property.CanRead || property.GetIndexParameters().Length > 0)
                {
                    value = null;
                    return false;
                }

                if (property.GetMethod is { IsStatic: true })
                {
                    value = property.GetValue(null);
                    return true;
                }

                if (member.Expression == null || !TryEvaluateWithoutCompiling(member.Expression, out var target))
                {
                    value = null;
                    return false;
                }

                if (Nullable.GetUnderlyingType(property.DeclaringType!) != null)
                {
                    return tryReadNullableMember(property, target, out value);
                }

                value = property.GetValue(target);
                return true;
            }

            // Only the conversions that do not change the underlying value: boxing, upcasts, and
            // Nullable<T> wrapping. Numeric conversions are left to FEC so we never silently
            // change a value's representation here.
            case UnaryExpression
            {
                NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.Quote or
                ExpressionType.TypeAs
            } unary when isValuePreservingConversion(unary):
                return TryEvaluateWithoutCompiling(unary.Operand, out value);

            // #5361: enum comparison is the one conversion ordinary C# forces through here. The
            // compiler lowers `where x.Status == captured` to
            //     Equal(Convert(x.Status, Int32), Convert(closure.captured, Int32))
            // so the value side always arrives wrapped in an enum-to-underlying Convert. That changes
            // the value's CLR type but not the number inside it, which makes it safe to do here — and
            // doing it here is what keeps the most common non-literal filter off the emit path.
            case UnaryExpression
            {
                NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null
            } unary when isEnumRepresentationConversion(unary):
            {
                if (!TryEvaluateWithoutCompiling(unary.Operand, out var enumValue))
                {
                    value = null;
                    return false;
                }

                value = convertEnumRepresentation(enumValue, unary.Type);
                return true;
            }

            // #5943: `Lookup.Grid[1][0]`. A one-dimensional array index, and its length, read by reflection
            // like the members above so the common shapes stay off the emit path.
            case BinaryExpression { NodeType: ExpressionType.ArrayIndex } arrayIndex:
            {
                if (!TryEvaluateWithoutCompiling(arrayIndex.Left, out var target) ||
                    !TryEvaluateWithoutCompiling(arrayIndex.Right, out var index))
                {
                    value = null;
                    return false;
                }

                value = ((Array)target!).GetValue(Convert.ToInt64(index, CultureInfo.InvariantCulture));
                return true;
            }

            case UnaryExpression { NodeType: ExpressionType.ArrayLength } arrayLength:
            {
                if (!TryEvaluateWithoutCompiling(arrayLength.Operand, out var target))
                {
                    value = null;
                    return false;
                }

                value = ((Array)target!).Length;
                return true;
            }

            // An indexer, `Lookup.Names[2]` or `Lookup.Limits["max"]`, and a multi-dimensional array's
            // `Lookup.Matrix[1, 0]`, which the compiler emits as a call to the array's Get method
            case MethodCallExpression { Object: not null } call
                when call.Method.Name == "get_Item" || (call.Object.Type.IsArray && call.Method.Name == "Get"):
            {
                if (!TryEvaluateWithoutCompiling(call.Object, out var target) ||
                    !tryEvaluateAll(call.Arguments, out var arguments))
                {
                    value = null;
                    return false;
                }

                // The same exception the compiled path raises for a missing key or a bad index, not a
                // TargetInvocationException around it
                value = call.Method.Invoke(target, BindingFlags.DoNotWrapExceptions, null, arguments, null);
                return true;
            }

            case IndexExpression { Object: not null } indexer:
            {
                if (!TryEvaluateWithoutCompiling(indexer.Object, out var target) ||
                    !tryEvaluateAll(indexer.Arguments, out var arguments))
                {
                    value = null;
                    return false;
                }

                value = indexer.Indexer != null
                    ? indexer.Indexer.GetValue(target, BindingFlags.DoNotWrapExceptions, null, arguments, null)
                    : ((Array)target!).GetValue(arguments.Select(x => Convert.ToInt64(x, CultureInfo.InvariantCulture)).ToArray());
                return true;
            }

            case NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array:
            {
                var elementType = array.Type.GetElementType();
                if (elementType == null)
                {
                    value = null;
                    return false;
                }

                // From the array type the expression already carries, so Native AOT never has to make one
                var values = Array.CreateInstanceFromArrayType(array.Type, array.Expressions.Count);
                for (var i = 0; i < array.Expressions.Count; i++)
                {
                    if (!TryEvaluateWithoutCompiling(array.Expressions[i], out var element))
                    {
                        value = null;
                        return false;
                    }

                    values.SetValue(element, i);
                }

                value = values;
                return true;
            }

            default:
                value = null;
                return false;
        }
    }

    private static bool tryEvaluateAll(IReadOnlyList<Expression> expressions, out object?[] values)
    {
        values = new object?[expressions.Count];
        for (var i = 0; i < expressions.Count; i++)
        {
            if (!TryEvaluateWithoutCompiling(expressions[i], out values[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Read <c>HasValue</c> or <c>Value</c> of a <see cref="Nullable{T}" /> that has already been
    ///     evaluated to an object.
    /// </summary>
    /// <remarks>
    ///     A <see cref="Nullable{T}" /> never survives boxing: an empty one boxes to <c>null</c> and a
    ///     populated one to a boxed <c>T</c>. <see cref="PropertyInfo.GetValue(object)" /> has no target
    ///     for the empty case and throws, which breaks the common
    ///     `where !captured.HasValue || x.Id == captured`. The boxed form already carries the answer for
    ///     both cases, so it is read from that. Any other member declines, leaving it to the compiled path.
    /// </remarks>
    private static bool tryReadNullableMember(PropertyInfo property, object? boxed, out object? value)
    {
        switch (property.Name)
        {
            case nameof(Nullable<int>.HasValue):
                value = boxed != null;
                return true;

            case nameof(Nullable<int>.Value):
                // Same exception the compiled path and the CLR raise for an empty Nullable; the caller
                // reports it as a bad Linq expression.
                value = boxed ?? throw new InvalidOperationException("Nullable object must have a value.");
                return true;

            default:
                value = null;
                return false;
        }
    }

    private static bool isValuePreservingConversion(UnaryExpression unary)
    {
        if (unary.Method != null)
        {
            // A user-defined conversion operator; let FEC run it.
            return false;
        }

        var from = unary.Operand.Type;
        var to = unary.Type;

        return to.IsAssignableFrom(from) || Nullable.GetUnderlyingType(to) == from;
    }

    /// <summary>
    ///     True for a conversion between an enum and something with the *same* integral
    ///     representation: an enum to its own underlying type, back again, or between two enums that
    ///     share one. Widening and narrowing stay out, so only the CLR type of the value changes here
    ///     and never the number itself.
    /// </summary>
    private static bool isEnumRepresentationConversion(UnaryExpression unary)
    {
        var from = Nullable.GetUnderlyingType(unary.Operand.Type) ?? unary.Operand.Type;
        var to = Nullable.GetUnderlyingType(unary.Type) ?? unary.Type;

        if (!from.IsEnum && !to.IsEnum)
        {
            return false;
        }

        return representationOf(from) == representationOf(to);
    }

    private static object? convertEnumRepresentation(object? value, Type targetType)
    {
        // Only a Nullable<T> operand can be null here. Expression.Constant in the caller rejects it
        // for a non-nullable target, which is the same failure the compiled path produces.
        if (value == null)
        {
            return null;
        }

        var target = Nullable.GetUnderlyingType(targetType) ?? targetType;

        // Route through the shared integral representation rather than unboxing, so this reads the
        // same for every enum underlying type rather than only for the int default.
        var integral = Convert.ChangeType(value, representationOf(target), CultureInfo.InvariantCulture)!;

        return target.IsEnum ? Enum.ToObject(target, integral) : integral;
    }

    private static Type representationOf(Type type)
    {
        return type.IsEnum ? Enum.GetUnderlyingType(type) : type;
    }

    /// <summary>
    /// Walks an expression looking for the first <see cref="ParameterExpression"/>
    /// that is *not* bound by a lambda inside the expression itself. Used by
    /// <see cref="ReduceToConstant"/> as a safety net against feeding parameter-bearing
    /// subtrees into the parameter-less lambda + FEC compile path (see #4599).
    /// </summary>
    private sealed class FreeParameterFinder: ExpressionVisitor
    {
        private readonly HashSet<ParameterExpression> _bound = new();

        public ParameterExpression? Found { get; private set; }

        // One free parameter settles it; there is no need to walk the rest of the tree
        public override Expression? Visit(Expression? node)
        {
            return Found != null ? node : base.Visit(node);
        }

        protected override Expression VisitLambda<T>(Expression<T> node)
        {
            foreach (var p in node.Parameters) _bound.Add(p);
            var result = base.VisitLambda(node);
            foreach (var p in node.Parameters) _bound.Remove(p);
            return result;
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (Found == null && !_bound.Contains(node))
            {
                Found = node;
            }

            return node;
        }
    }
}
