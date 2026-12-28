#nullable enable
using Weasel.Postgresql.SqlGeneration;

namespace Marten.Linq.SqlGeneration.Filters;

/// <summary>
///     SQL around the locator of a member. A locator can contain the key of a dictionary and so a question mark, which
///     <see cref="WhereFragment" /> takes for a parameter. No SQL can contain the character that stands for one here.
/// </summary>
internal class LocatorFragment: CustomizableWhereFragment
{
    public const string Parameter = "\0";

    public LocatorFragment(string sql, params object[] parameters): base(sql, Parameter, parameters)
    {
    }
}
