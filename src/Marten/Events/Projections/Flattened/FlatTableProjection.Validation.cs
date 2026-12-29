using System.Collections.Generic;
using System.Linq;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;

namespace Marten.Events.Projections.Flattened;

public partial class FlatTableProjection: ISubscriptionFactory<IDocumentOperations, IQuerySession>
{
    private const string SingleColumnPkRequired = "Flat table projections require a single column primary key";

    private const string EmptyProjection =
        "Empty flat table projections. Register event handlers by calling the Project<T>() or Delete<T>() methods";

    private IEnumerable<string> quickValidations()
    {
        if (Table.PrimaryKeyColumns.Count != 1)
        {
            yield return SingleColumnPkRequired;
        }

        if (_handlers.IsEmpty)
        {
            yield return EmptyProjection;
        }

        foreach (var entry in _handlers.Enumerate())
        {
            if (entry.Value.Kind != FlatTableEventKind.Delete && entry.Value.Ops.Count == 0)
            {
                yield return
                    $"Project<{entry.Key.FullNameInCode()}>() maps no column of table {Table.Identifier}. Map at least one column";
            }
        }

        // #6468: two event types with one simple name are refused. Until #6521 they shared one upsert function,
        // named after the simple name, and both were written with whichever mapping was created last. The
        // function is gone, but Marten still stores both under one event type name.
        var collisions = _handlers.Enumerate()
            .Select(x => (Type: x.Key, Function: x.Value.UpsertFunctionName(Table)))
            .Where(x => x.Function != null)
            .GroupBy(x => x.Function)
            .Where(x => x.Count() > 1);

        foreach (var collision in collisions)
        {
            var types = collision.Select(x => x.Type.FullNameInCode()).OrderBy(x => x).Join(", ");
            yield return
                $"Event types {types} have the same name and are stored under one event type name, so the mapping of one could be applied to the events of the other. Project only one of them onto table {Table.Identifier}, or rename one";
        }
    }

    public override void AssembleAndAssertValidity()
    {
        var messages = quickValidations().ToArray();
        if (messages.Length != 0)
        {
            throw new InvalidProjectionException(messages);
        }
    }
}
