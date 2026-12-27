#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Npgsql;
using Weasel.Postgresql;

namespace Marten.Events.Schema;

/// <summary>
///     #6459: stores that share an event schema must agree on the settings <c>mt_quick_append_events</c> is built from,
///     its event metadata flags (<c>Events.MetadataConfig</c>) and <c>Events.AppendMode</c> above all. Each store's
///     migration replaces the other's form of the function, and the store whose form was replaced fails every append
///     with 42883 until it migrates again. A store with an active event store is checked against the other live stores
///     of this process on the same database and schema when it is built, and a mismatch is logged as a warning. It is
///     not thrown: a process that builds several stores on one schema without using them together (an integration test
///     suite, a migration tool) is common, and refusing it broke Marten's own suite. An append that then finds the
///     function in another form fails with a message that says why (QuickAppendEventsOperationBase.TryTransform).
/// </summary>
internal static class SharedEventSchemaGuard
{
    private sealed record Registration(
        WeakReference<EventGraph> Graph,
        string Key,
        string FunctionDdl,
        string Settings);

    private static readonly List<Registration> _registrations = new();
    private static readonly System.Threading.Lock _lock = new();

    public static void Register(EventGraph events, DocumentStore store, ILogger logger)
    {
        if (!events.IsActive(store.Options)) return;

        string key;
        string ddl;
        try
        {
            if (store.Tenancy.Default.Database is not PostgresqlDatabase database) return;

            var builder = new NpgsqlConnectionStringBuilder(database.DataSource.ConnectionString);
            key = $"{builder.Host}:{builder.Port}/{builder.Database}/{events.DatabaseSchemaName}".ToLowerInvariant();

            var writer = new StringWriter();
            new QuickAppendEventFunction(events).WriteCreateStatement(new PostgresqlMigrator(), writer);
            ddl = writer.ToString();
        }
        catch (Exception)
        {
            // No single default database (a database per tenant), or anything else this check cannot read: it only
            // exists to give a clear error earlier, so it must never stop a store from being built
            return;
        }

        var settings = describe(events);

        lock (_lock)
        {
            _registrations.RemoveAll(x => !x.Graph.TryGetTarget(out var graph) || graph.IsDisposed);

            var conflict = _registrations.FirstOrDefault(x => x.Key == key && x.FunctionDdl != ddl);
            if (conflict != null)
            {
                logger.LogWarning("{Message}", ConflictMessage(events.DatabaseSchemaName, key, settings, conflict.Settings));
            }

            _registrations.Add(new Registration(new WeakReference<EventGraph>(events), key, ddl, settings));
        }
    }

    internal static string ConflictMessage(string schema, string key, string settings, string otherSettings) =>
        $"This store shares the event schema '{schema}' ({key}) with another store in this process, but the two would build different mt_quick_append_events functions, and each store's migration would replace the other's: the store whose form was replaced fails every append until it migrates again. Stores that share an event schema must use the same event metadata settings (Events.MetadataConfig), the same Events.AppendMode and the same stream identity, tenancy and DCB tag types (marten#6459). This store: {settings}. The other store: {otherSettings}. Give each store its own event schema (DatabaseSchemaName / Events.DatabaseSchemaName), or configure both the same.";

    public static void Unregister(EventGraph events)
    {
        lock (_lock)
        {
            _registrations.RemoveAll(x => !x.Graph.TryGetTarget(out var graph) || ReferenceEquals(graph, events));
        }
    }

    internal static string describe(EventGraph events)
    {
        var metadata = events.MetadataConfig;
        return
            $"AppendMode = {events.AppendMode}, MetadataConfig: CorrelationIdEnabled = {metadata.CorrelationIdEnabled}, CausationIdEnabled = {metadata.CausationIdEnabled}, HeadersEnabled = {metadata.HeadersEnabled}, UserNameEnabled = {metadata.UserNameEnabled}, StreamIdentity = {events.StreamIdentity}, TenancyStyle = {events.TenancyStyle}, tag types = [{events.TagTypes.Select(x => x.TagType.Name).Join(", ")}]";
    }
}
