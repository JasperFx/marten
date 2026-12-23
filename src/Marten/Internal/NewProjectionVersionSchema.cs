#nullable enable
using System;

namespace Marten.Internal;

/// <summary>
///     marten#6420: the table names for a session that uses the new version of a projection that keeps its prior version.
///     Everything else has one table, and the store knows its name.
/// </summary>
internal sealed class NewProjectionVersionSchema: IDocumentSchemaResolver
{
    private readonly NewProjectionVersionProviders _providers;
    private readonly IDocumentSchemaResolver _store;

    public NewProjectionVersionSchema(IDocumentSchemaResolver store, NewProjectionVersionProviders providers)
    {
        _store = store;
        _providers = providers;
    }

    public string DatabaseSchemaName => _store.DatabaseSchemaName;

    public string EventsSchemaName => _store.EventsSchemaName;

    public string For<TDocument>(bool qualified = true) => For(typeof(TDocument), qualified);

    public string For(Type documentType, bool qualified = true)
    {
        if (_providers.NewVersionOf(documentType) is not { } mapping) return _store.For(documentType, qualified);

        return qualified ? mapping.TableName.QualifiedName : mapping.TableName.Name;
    }

    public string ForEvents(bool qualified = true) => _store.ForEvents(qualified);

    public string ForStreams(bool qualified = true) => _store.ForStreams(qualified);

    public string ForEventProgression(bool qualified = true) => _store.ForEventProgression(qualified);
}
