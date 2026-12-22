#nullable enable
using System.Linq;
using Marten.Linq.SqlGeneration;

using Marten.Internal;
using Marten.Internal.Storage;

namespace Marten.Linq.Parsing;

internal partial class LinqQueryParser
{
    internal StatementQuery BuildStatements()
    {
        if (!_collectionUsages.Any())
        {
            var usage = new CollectionUsage(((IMartenSession)Session).Options, _provider.SourceType);
            _collectionUsages.Insert(0, usage);
        }

        var top = _collectionUsages[0];

        for (var i = 1; i < _collectionUsages.Count; i++)
        {
            _collectionUsages[i - 1].Inner = _collectionUsages[i];
        }

        foreach (var collectionUsage in _collectionUsages)
        {
            collectionUsage.ResetCompilation();
        }

        var documentStorage = (ILinqDocumentStorage)Session.StorageFor(top.ElementType);
        var collection = documentStorage.QueryMembers;

        // In case the single value mode is passed through by the MartenLinqProvider
        if (ValueMode != null)
        {
            _collectionUsages.Last().SingleValueMode = ValueMode;
        }

        var statement = top.BuildTopStatement(Session, collection, documentStorage, _provider.Statistics);
        // marten#6386: operators written after a Take()/Skip() that no page was compiled for would be dropped
        if (_collectionUsages.Any(x => x.AppliesToPage && !x.WasCompiledOverAPage))
        {
            throw Marten.Exceptions.MartenErrorReference.BadLinq(
                "Marten cannot translate operators applied after a Take() or Skip() in this query: the paging is " +
                "part of a projection, a SelectMany(), a GroupBy() or a join. Apply the Where(), OrderBy() or " +
                "Distinct() before the paging, or materialize the page with ToListAsync() and continue in memory.");
        }

        var selectionStatement = statement.SelectorStatement();

        // Deal with query statistics at the last minute
        if (_provider.Statistics != null)
        {
            selectionStatement.SelectClause = selectionStatement.SelectClause.UseStatistics(_provider.Statistics);
        }

        return new StatementQuery(selectionStatement, selectionStatement.Top());
    }

    internal record struct StatementQuery(SelectorStatement MainSelector, Statement Top);
}
