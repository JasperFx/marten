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

        // #6468: each event type writes through a function named after its simple name, so two event types with one
        // simple name would replace each other's function and both be written with whichever mapping was left
        var collisions = _handlers.Enumerate()
            .Select(x => (Type: x.Key, Function: x.Value.UpsertFunctionName(Table)))
            .Where(x => x.Function != null)
            .GroupBy(x => x.Function)
            .Where(x => x.Count() > 1);

        foreach (var collision in collisions)
        {
            var types = collision.Select(x => x.Type.FullNameInCode()).OrderBy(x => x).Join(", ");
            yield return
                $"Event types {types} have the same name, so they would share the flat table function {collision.Key} and overwrite each other's mapping. Project only one of them onto table {Table.Identifier}, or rename one";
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
