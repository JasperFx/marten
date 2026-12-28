#nullable enable
using System.Collections.Generic;
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.SqlGeneration;

/// <summary>
/// #5233: implemented by a select clause that can render command parameters of its own.
///
/// <para>
/// A compiled query binds most of them by comparing a query member's value with the parameter's. A
/// fragment that wraps the value first has to bind it through its own
/// <see cref="Marten.Internal.CompiledQueries.ICompiledQueryAwareFilter" />. Marten's own fragments
/// report themselves to the plan while they render; exposing the fragments here finds those of a custom
/// method call parser, which cannot.
/// </para>
/// </summary>
internal interface IParameterBearingSelectClause
{
    IEnumerable<ISqlFragment> SelectFragments();
}
