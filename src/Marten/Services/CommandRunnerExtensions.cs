#nullable enable
using System;
using System.Data.Common;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Marten.Internal.Sessions;
using Marten.Linq;
using Npgsql;
using System.Diagnostics.CodeAnalysis;

namespace Marten.Services;

public static class CommandRunnerExtensions
{
    // 9.0: QueryPlan deserialization is internal to Marten, so we use STJ directly
    // rather than routing through the user's ISerializer. This keeps the deserialization
    // independent of the user's serializer choice (and lets QueryPlan drop its
    // Newtonsoft `[JsonProperty]` attributes when Marten core sheds its Newtonsoft dep).
    private static readonly JsonSerializerOptions s_queryPlanJsonOptions = new()
    {
        PropertyNameCaseInsensitive = false
    };

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Uses Type.MakeGenericType / MethodInfo.MakeGenericMethod / Activator.CreateInstance / FastExpressionCompiler — runtime code generation. AOT consumers supply source-generator-backed serializer impls per the AOT publishing guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Consumes RUC-annotated members (ISerializer, JasperFx.Events aggregator graph, CloseAndBuildAs / GenericFactoryCache fallbacks, FastExpressionCompiler). Document/event/projection types flow in from StoreOptions / Schema.For<T>() / projection registration and are preserved per the AOT publishing guide; AOT consumers supply a source-generator-backed serializer + pre-generated codegen artifacts.")]
    public static async Task<QueryPlan?> ExplainQueryAsync(this NpgsqlConnection conn, ISerializer serializer, NpgsqlCommand cmd,
        Action<IConfigureExplainExpressions>? configureExplain = null, CancellationToken token = default)
    {
        PrefixWithExplain(cmd, configureExplain);
        cmd.Connection = conn;

        await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await ReadQueryPlanAsync(reader, cmd, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Turns <paramref name="cmd" /> into <c>explain ([options] format json) [its sql]</c>.
    /// </summary>
    internal static void PrefixWithExplain(NpgsqlCommand cmd, Action<IConfigureExplainExpressions>? configureExplain)
    {
        var config = new ConfigureExplainExpressions();
        configureExplain?.Invoke(config);

        cmd.CommandText = string.Concat($"explain ({config} format json) ", cmd.CommandText);
    }

    /// <summary>
    ///     Reads the plan of an <c>explain (format json)</c> that <paramref name="cmd" /> ran.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "QueryPlan is deserialized by Marten's own System.Text.Json options, not the user's serializer; QueryPlan and QueryPlanContainer are Marten types preserved with the assembly.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "QueryPlan is deserialized by Marten's own System.Text.Json options, not the user's serializer; QueryPlan and QueryPlanContainer are Marten types preserved with the assembly.")]
    internal static async Task<QueryPlan?> ReadQueryPlanAsync(DbDataReader reader, NpgsqlCommand cmd,
        CancellationToken token)
    {
        QueryPlanContainer[]? queryPlans = null;
        if (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            await using var stream = await reader.GetFieldValueAsync<System.IO.Stream>(0, token).ConfigureAwait(false);
            queryPlans = await JsonSerializer.DeserializeAsync<QueryPlanContainer[]>(
                stream, s_queryPlanJsonOptions, token).ConfigureAwait(false);
        }

        var planToReturn = queryPlans?[0].Plan;

        if (planToReturn == null)
        {
            return null;
        }

        planToReturn.PlanningTime = queryPlans![0].PlanningTime;
        planToReturn.ExecutionTime = queryPlans[0].ExecutionTime;
        planToReturn.Command = cmd;

        return planToReturn;
    }
}
