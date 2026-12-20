#nullable enable
namespace Marten.Schema.Identity;

/// <summary>
///     Identity strategy for <see cref="System.DateOnly" /> ids (#6341). Nothing generates one: the document's id is
///     assigned before it is stored, and <c>default(DateOnly)</c> is refused.
/// </summary>
internal sealed class DateOnlyIdGeneration: IIdGeneration
{
    public bool IsNumeric { get; } = false;
}
