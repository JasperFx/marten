using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using JasperFx.Core.Reflection;
using Marten.Events.CodeGeneration;
using Marten.Exceptions;
using Marten.Linq;
using Marten.Linq.Includes;
using Marten.Linq.QueryHandlers;
using System.Data.Common;
using Npgsql;
using NpgsqlTypes;
using Weasel.Postgresql;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Internal.CompiledQueries;

[UnconditionalSuppressMessage("Trimming", "IL2067",
    Justification = "Class-level: parameter receives a DAM-annotated Type from a reflective lookup whose source type is preserved at the StoreOptions / projection-registration boundary.")]
[UnconditionalSuppressMessage("Trimming", "IL2070",
    Justification = "Class-level: reflects PublicMethods/PublicProperties on a Type whose runtime instance is preserved at the StoreOptions / projection-registration boundary.")]
[UnconditionalSuppressMessage("Trimming", "IL2072",
    Justification = "Class-level: assigns the result of a reflective Type/MethodInfo lookup into a DAM-annotated target. Source types are preserved at the registration boundary.")]
[UnconditionalSuppressMessage("Trimming", "IL2075",
    Justification = "Class-level: PublicMethods/PublicProperties access via a Type obtained from object.GetType() / GetGenericArguments. Source instance is preserved at the StoreOptions / projection-registration boundary.")]
public class CompiledQueryPlan : ICommandBuilder
{
    public Type QueryType { get; }
    public Type OutputType { get; }

    /// <summary>
    ///     Stands for a parameter in the SQL of a plan. No SQL can contain this character, while a regular expression or
    ///     the key of a dictionary can contain any other
    /// </summary>
    public const string ParameterPlaceholder = "\0";

    public List<MemberInfo> InvalidMembers { get; } = new();
    public List<IQueryMember> QueryMembers { get; } = new();
    public List<MemberInfo> IncludeMembers { get; } = new();
    internal List<IIncludePlan> IncludePlans { get; } = new();

    /// <summary>
    ///     Set to plan enum members with numbers that belong to no value of their type
    /// </summary>
    internal ISerializer? Serializer { get; init; }

    private readonly List<CommandPlan> _commands = new();

    /// <summary>
    /// The command plans derived by <c>LinqQueryParser</c> on first call. Each plan
    /// holds the SQL skeleton + a list of <see cref="ParameterUsage"/> entries that
    /// say which query-type member supplies each parameter's value. Iteration 3
    /// of #4405 reads this list from <c>SourceGeneratedCompiledQueryHandler</c> to
    /// replay the commands against the source-gen-emitted binder at runtime — the
    /// AOT-safe replacement for codegen'ing <c>ConfigureCommand</c> bodies per
    /// query type.
    /// </summary>
    internal IReadOnlyList<CommandPlan> Commands => _commands;

    public IQueryHandler HandlerPrototype { get; set; }
    public MemberInfo? StatisticsMember { get; set; }

    public CompiledQueryPlan(Type queryType, Type outputType)
    {
        QueryType = queryType;
        OutputType = outputType;

        sortMembers();
    }

    #region finding members on query type

    private void sortMembers()
    {
        var members = findMembers().ToArray();
        if (members.Length == 0)
        {
            Debug.WriteLine(
                "No public properties or fields found. Sorry, but Marten cannot use primary constructor values as compiled query parameters at this time, use a class with settable properties instead.");
        }

        foreach (var member in members)
        {
            var memberType = member.GetRawMemberType();
            if (memberType == typeof(QueryStatistics))
            {
                StatisticsMember = member;
            }

            else if (memberType.Closes(typeof(IDictionary<,>)))
            {
                IncludeMembers.Add(member);
            }
            else if (memberType.Closes(typeof(Action<>)))
            {
                IncludeMembers.Add(member);
            }
            else if (memberType.IsArray && QueryCompiler.Finders.Any(x => x.Matches(memberType.GetElementType()!)))
            {
                // Arrays like string[], int[], Guid[] etc. whose element type has a registered
                // parameter finder should be treated as query parameters, NOT as include members.
                // This check must come before the IList<> check since arrays implement IList<T>.
                if (member is PropertyInfo or FieldInfo)
                {
                    QueryMembers.Add(buildQueryMember(member, memberType));
                }
            }
            else if (memberType.Closes(typeof(IList<>)))
            {
                IncludeMembers.Add(member);
            }
            else if (memberType.IsNullable())
            {
                InvalidMembers.Add(member);
            }
            else if (QueryCompiler.Finders.All(x => !x.Matches(memberType)))
            {
                InvalidMembers.Add(member);
            }
            else if (member is PropertyInfo or FieldInfo)
            {
                QueryMembers.Add(buildQueryMember(member, memberType));
            }
        }
    }

    /// <summary>
    ///     #5328: ask the registered <see cref="IParameterFinder" />s to build the member first.
    ///     Each finder is already closed over its own type (<c>SimpleParameterFinder&lt;string&gt;</c>
    ///     and friends), so the resulting <c>PropertyQueryMember&lt;T&gt;</c> /
    ///     <c>FieldQueryMember&lt;T&gt;</c> instantiations are statically reachable and Native AOT
    ///     has native code for them. Only enum-valued members fall through to the reflective
    ///     <c>CloseAndBuildAs</c>, which needs a JIT.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    private static IQueryMember buildQueryMember(MemberInfo member, Type memberType)
    {
        foreach (var finder in QueryCompiler.Finders)
        {
            var queryMember = finder.BuildQueryMember(member, memberType);
            if (queryMember != null)
            {
                return queryMember;
            }
        }

        return member is PropertyInfo
            ? typeof(PropertyQueryMember<>).CloseAndBuildAs<IQueryMember>(member, memberType)
            : typeof(FieldQueryMember<>).CloseAndBuildAs<IQueryMember>(member, memberType);
    }

    private IEnumerable<MemberInfo> findMembers()
    {
        foreach (var field in QueryType.GetFields(BindingFlags.Instance | BindingFlags.Public)
                     .Where(x => !x.HasAttribute<MartenIgnoreAttribute>())) yield return field;

        foreach (var property in QueryType.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                     .Where(x => !x.HasAttribute<MartenIgnoreAttribute>())) yield return property;
    }

    #endregion

    public void AddParameters<T>(IDictionary<string, T> parameters)
    {
        throw new NotImplementedException();
    }

    public string TenantId { get; set; }

    #region ICommandBuilder implementation

    private CommandPlan _current;

    string Weasel.Core.ICommandBuilder.LastParameterName => _current.Parameters.LastOrDefault()?.Parameter.ParameterName;

    // weasel#675 (#5573): how many parameters the command being planned already carries, so a
    // fragment rendering a value list can decide against the provider's per-command budget --
    // Migrator.MaxParametersPerCommand. Two fragments that are each well under any per-fragment
    // threshold can still blow the command's budget between them, and the second one has no other
    // way to know what the first spent.
    // The count is for the CURRENT command, not a batch-wide total, because the limit it exists to
    // be compared against is itself per command. _current is the command the plan is recording
    // into, which is the same scope LastParameterName above answers in.
    // Don't derive this from LastParameterName: an index can be parsed back out of it while names
    // come from ParameterNames.ForPosition, but that assumes the naming stays positional and is
    // simply wrong for parameters added through AddParameters(IDictionary<,>) or AppendWithParameters.
    int Weasel.Core.ICommandBuilder.ParameterCount => _current.Parameters.Count;

    private CommandPlan appendCommand()
    {
        var plan = new CommandPlan();
        _commands.Add(plan);

        return plan;
    }

    void Weasel.Core.ICommandBuilder.Append(string sql)
    {
        _current ??= appendCommand();

        _current.CommandText += sql;
    }

    void Weasel.Core.ICommandBuilder.Append(char character)
    {
        _current ??= appendCommand();
        _current.CommandText += character;
    }

    NpgsqlParameter ICommandBuilder.AppendParameter<T>(T value)
    {
        _current ??= appendCommand();
        var name = "p" + _parameterIndex;
        _parameterIndex++;
        var usage = new ParameterUsage(_current.Parameters.Count, name, value);
        _current.Parameters.Add(usage);

        _current.CommandText += ParameterPlaceholder;

        return usage.Parameter;
    }

    NpgsqlParameter ICommandBuilder.AppendParameter<T>(T value, NpgsqlDbType dbType)
    {
        _current ??= appendCommand();
        var name = "p" + _parameterIndex;
        _parameterIndex++;
        var usage = new ParameterUsage(_current.Parameters.Count, name, value, dbType);

        _current.Parameters.Add(usage);

        _current.CommandText += ParameterPlaceholder;

        return usage.Parameter;
    }

    private int _parameterIndex = 0;

    NpgsqlParameter ICommandBuilder.AppendParameter(object value)
    {
        _current ??= appendCommand();
        var name = "p" + _parameterIndex;
        _parameterIndex++;
        var usage = new ParameterUsage(_current.Parameters.Count, name, value);
        _current.Parameters.Add(usage);

        _current.CommandText += ParameterPlaceholder;

        return usage.Parameter;
    }

    NpgsqlParameter ICommandBuilder.AppendParameter(object? value, NpgsqlDbType? dbType)
    {
        return appendParameter(value, dbType);
    }

    // weasel#339: the neutral Weasel.Core.ICommandBuilder members are distinct
    // interface slots from the Npgsql-typed Weasel.Postgresql ones above;
    // delegate to the PG implementations (NpgsqlParameter derives from
    // DbParameter, the PG grouped builder from the neutral one).
    DbParameter Weasel.Core.ICommandBuilder.AppendParameter(object value)
        => ((ICommandBuilder)this).AppendParameter(value);

    private NpgsqlParameter appendParameter(object value, NpgsqlDbType? dbType)
    {
        _current ??= appendCommand();
        var name = "p" + _parameterIndex;
        _parameterIndex++;
        var usage = new ParameterUsage(_current.Parameters.Count, name, value, dbType);
        _current.Parameters.Add(usage);

        _current.CommandText += ParameterPlaceholder;

        return usage.Parameter;
    }

    void Weasel.Core.ICommandBuilder.AppendParameters(params object[] parameters)
    {
        _current ??= appendCommand();
        throw new NotSupportedException();
    }

    public IGroupedParameterBuilder CreateGroupedParameterBuilder(char? seperator = null)
    {
        throw new NotSupportedException();
    }

    Weasel.Core.IGroupedParameterBuilder Weasel.Core.ICommandBuilder.CreateGroupedParameterBuilder(char? separator)
        => CreateGroupedParameterBuilder(separator);

    NpgsqlParameter[] ICommandBuilder.AppendWithParameters(string text)
    {
        _current ??= appendCommand();
        var split = text.Split('?');
        var parameters = new NpgsqlParameter[split.Length - 1];

        _current.CommandText += split[0];
        for (var i = 0; i < parameters.Length; i++)
        {
            // Just need a placeholder parameter type and value
            var parameter = appendParameter(DBNull.Value, NpgsqlDbType.Text);
            parameters[i] = parameter;
            _current.CommandText += split[i + 1];
        }

        return parameters;
    }

    NpgsqlParameter[] ICommandBuilder.AppendWithParameters(string text, char placeholder)
    {
        _current ??= appendCommand();
        var split = text.Split(placeholder);
        var parameters = new NpgsqlParameter[split.Length - 1];

        _current.CommandText += split[0];
        for (var i = 0; i < parameters.Length; i++)
        {
            // Just need a placeholder parameter type and value
            var parameter = appendParameter(DBNull.Value, NpgsqlDbType.Text);
            parameters[i] = parameter;
            _current.CommandText += split[i + 1];
        }

        return parameters;
    }

    // weasel#324: DbParameter[]-returning overloads. The recorded parameters are NpgsqlParameters,
    // which are DbParameters — delegate to the existing recording logic and return via array covariance.
    DbParameter[] Weasel.Core.ICommandBuilder.AppendWithDbParameters(string text)
        => ((ICommandBuilder)this).AppendWithParameters(text);

    DbParameter[] Weasel.Core.ICommandBuilder.AppendWithDbParameters(string text, char placeholder)
        => ((ICommandBuilder)this).AppendWithParameters(text, placeholder);

    void Weasel.Core.ICommandBuilder.StartNewCommand()
    {
        _current = appendCommand();
    }

    // Matches the interface member's annotation (IL2046). This implementation only throws
    [RequiresUnreferencedCode("Compiled queries do not support parameters from anonymous objects")]
    void Weasel.Core.ICommandBuilder.AddParameters(object parameters)
    {
        throw new NotSupportedException(
            "No, just no. Marten does not support parameters via anonymous objects in compiled queries");
    }

    public void AddParameters(IDictionary<string, object?> parameters)
    {
        throw new NotImplementedException();
    }

    #endregion

    public QueryStatistics? GetStatisticsIfAny(object query)
    {
        if (StatisticsMember is PropertyInfo p)
        {
            return (QueryStatistics?)p.GetValue(query) ?? new QueryStatistics();
        }

        if (StatisticsMember is FieldInfo f)
        {
            return (QueryStatistics?)f.GetValue(query) ?? new QueryStatistics();
        }

        return null;
    }

    public ICompiledQuery<TDoc, TOut> CreateQueryTemplate<TDoc, TOut>(ICompiledQuery<TDoc, TOut> query) where TDoc : notnull
    {
        // #5711: plan from a generated template, never from the caller's instance by preference. The
        // plan pairs a parameter with a member by matching values, so a caller whose value happens to
        // equal one of the query's literals ("BB" against `x.Name == Name || x.Name == "BB"`) would bind
        // that literal to the member, and every later execution would replace it. The template's
        // values are generated (GUID strings, large negative numbers), so they don't collide with one.
        try
        {
            return (ICompiledQuery<TDoc, TOut>)TryCreateUniqueTemplate(query.GetType());
        }
        catch (Exception e)
        {
            // A query type the template cannot be built for plans from the caller's instance, as every
            // query did before #5711, as long as its values tell the members apart.
            foreach (var parameter in QueryMembers) parameter.StoreValue(query);
            if (query is not IQueryPlanning && areAllMemberValuesUnique(query))
            {
                return query;
            }

            throw new InvalidCompiledQueryException("Unable to create a Compiled Query template", e);
        }
    }

    public object TryCreateUniqueTemplate(Type type)
    {
        if (Serializer != null && QueryMembers.Any(x => x.Type.IsEnum))
        {
            try
            {
                return createUniqueTemplate(type, new UniqueValueSource(Serializer));
            }
            catch (Exception)
            {
                // The query type can refuse a number that is no value of its enum, such as in the switch of a computed
                // property. Plan with the values of the enum then
            }
        }

        return createUniqueTemplate(type, new UniqueValueSource());
    }

    private object createUniqueTemplate(Type type, UniqueValueSource valueSource)
    {
        var constructor = type.GetConstructors().MaxBy(x => x.GetParameters().Length);


        if (constructor == null)
        {
            throw new InvalidOperationException("Cannot find a suitable constructor for query planning for type " +
                                                type.FullNameInCode());
        }

        var ctorArgs = valueSource.ArgsFor(constructor);
        var query = Activator.CreateInstance(type, ctorArgs);

        // Every successful return stores the template's own values: they are what the plan's
        // parameters will carry, and so what MatchParameters has to find
        if (query is IQueryPlanning planning)
        {
            planning.SetUniqueValuesForQueryPlanning();
            if (areAllMemberValuesUnique(query))
            {
                foreach (var member in QueryMembers) member.StoreValue(query);
                return query;
            }
        }

        // #5711: a freshly constructed query is not a usable template merely because its members differ
        // from one another. A lone member left at its default (a null string, a zero) is "unique" and
        // still matches no parameter, or matches a literal, so generated values always go in.
        foreach (var queryMember in QueryMembers) queryMember.TryWriteValue(valueSource, query);

        if (areAllMemberValuesUnique(query))
        {
            foreach (var member in QueryMembers) member.StoreValue(query);
            return query;
        }

        throw new InvalidCompiledQueryException("Marten is unable to create a compiled query plan for type " +
                                                type.FullNameInCode());
    }

    private bool areAllMemberValuesUnique(object query)
    {
        return QueryCompiler.Finders.All(x => x.AreValuesUnique(query, this));
    }

    private readonly HashSet<ICompiledQueryAwareFilter> _filters = new();

    // By the name of the parameter. A filter that is rendered twice, such as a count that is projected and ordered by,
    // writes two parameters and only remembers the last name
    private readonly Dictionary<string, ICompiledQueryAwareFilter> _filtersByParameter = new();

    internal void AddFilter(ICompiledQueryAwareFilter filter)
    {
        _filters.Add(filter);
        if (filter.ParameterName != null)
        {
            _filtersByParameter[filter.ParameterName] = filter;
        }
    }

    /// <param name="filters">
    ///     The filters found by walking the query. Marten's own have already reported themselves
    /// </param>
    public void MatchParameters(StoreOptions options, ICompiledQueryAwareFilter[] filters)
    {
        foreach (var filter in filters) AddFilter(filter);
        filters = _filters.ToArray();

        // A filter can carry more than one member value inside a single parameter
        // (jsonpath vars payloads, containment dictionaries), but the loop below
        // stops at the first member that matches each parameter. Let every filter
        // see every member value first so all of its captured values get associated
        // with the right query member. TryMatchValue marking is idempotent.
        foreach (var queryMember in QueryMembers)
        {
            queryMember.MarkFilterUsages(options, filters);
        }

        foreach (var commandPlan in _commands)
        {
            foreach (var usage in commandPlan.Parameters)
            {
                if (usage.Parameter.Value.Equals(TenantId))
                {
                    usage.IsTenant = true;
                }
                else
                {
                    ICompiledQueryAwareFilter[] writtenBy =
                        _filtersByParameter.TryGetValue(usage.Parameter.ParameterName, out var writer) ? [writer] : [];

                    foreach (var queryMember in QueryMembers)
                    {
                        if (queryMember.TryMatch(usage.Parameter, options, writtenBy, out var filter))
                        {
                            usage.Member = queryMember;
                            usage.Filter = filter;
                            // Build the runtime setter once per (filter, query-member)
                            // pair so the AOT/source-gen path can write the parameter
                            // without going back through the codegen-emit hook. The
                            // codegen path is unaffected — it still drives off
                            // ParameterUsage.GenerateCode until Phase 1E.
                            if (filter is not null)
                            {
                                usage.Setter = filter.BuildSetter();
                            }
                            break;
                        }
                    }

                    usage.Setter ??= usage.Member == null ? tryBindArrayElements(options, usage.Parameter) : null;
                }
            }
        }
    }

    /// <summary>
    ///     An array parameter that no query member matches as a whole, because the query built it
    ///     inline from several of its members: <c>new[] { First, Second }.Contains(x.Name)</c>, or
    ///     <c>x.Name.IsOneOf(new[] { First, Second })</c>.
    /// </summary>
    /// <remarks>
    ///     Matching is by value, so each element is matched on its own against the scalar members'
    ///     planning values, the way a scalar parameter is. A matched element is re-read from its member
    ///     on every execution; an element no member accounts for is a literal and keeps its value.
    ///     Without this the whole array is a hard-coded literal, so every later execution would
    ///     silently run with the values the plan was built from.
    /// </remarks>
    private Action<NpgsqlParameter, object>? tryBindArrayElements(StoreOptions options, NpgsqlParameter parameter)
    {
        if (parameter.Value is not Array planned || planned is byte[] || planned.Rank != 1 || planned.Length == 0)
        {
            return null;
        }

        var members = QueryMembers.Where(x => !x.Type.IsArray).OfType<IArrayElementSource>().ToArray();
        if (members.Length == 0)
        {
            return null;
        }

        var sources = new (IArrayElementSource Member, bool AsStored)?[planned.Length];
        var anyBound = false;
        for (var i = 0; i < planned.Length; i++)
        {
            var element = planned.GetValue(i);
            foreach (var member in members)
            {
                if (Equals(member.ElementValue(options, false), element))
                {
                    sources[i] = (member, false);
                }
                else if (Equals(member.ElementValue(options, true), element))
                {
                    sources[i] = (member, true);
                }
                else
                {
                    continue;
                }

                anyBound = true;
                break;
            }
        }

        if (!anyBound)
        {
            return null;
        }

        var dbType = parameter.NpgsqlDbType;
        return (target, query) =>
        {
            // A copy of the planning array, so literal elements keep their values and the element
            // type is the one the plan rendered, without building an array type at runtime.
            var values = (Array)planned.Clone();
            for (var i = 0; i < sources.Length; i++)
            {
                if (sources[i] is { } source)
                {
                    values.SetValue(source.Member.ElementValueFrom(query, options, source.AsStored), i);
                }
            }

            target.NpgsqlDbType = dbType;
            target.Value = values;
        };
    }

}
