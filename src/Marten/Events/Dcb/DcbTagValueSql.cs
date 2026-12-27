#nullable enable
using System;
using JasperFx.Events.Tags;
using Weasel.Core;

namespace Marten.Events.Dcb;

/// <summary>
///     #6488: how a tag value is bound against the <c>value</c> column of a tag table.
/// </summary>
/// <remarks>
///     <para>
///         A <see cref="DateOnly" /> bound as a parameter goes through Npgsql, which writes <see cref="DateOnly.MinValue" />
///         and <see cref="DateOnly.MaxValue" /> as <c>-infinity</c> and <c>infinity</c> unless the application has set
///         <c>Npgsql.DisableDateTimeInfinityConversions</c>. <c>mt_quick_append_events</c> casts the text of the day to
///         <c>date</c> and stores the day, so the tag reads never found what a quick append stored, and a rich append
///         stored <c>infinity</c> for the same tag. Every path now binds a date tag as its <c>yyyy-MM-dd</c> text cast to
///         <c>date</c>, the way the function does, and stores the day.
///     </para>
///     <para>
///         A read of either of those two days also matches the infinity, so a row a rich append stored before this
///         change is still found and nothing has to be migrated. No other day can be stored as an infinity.
///     </para>
/// </remarks>
internal static class DcbTagValueSql
{
    /// <summary>
    ///     The value to bind for a tag value: a <see cref="DateOnly" /> as the text of the day, which the SQL must cast
    ///     to <c>date</c>, and anything else as itself
    /// </summary>
    public static object Bindable(object value) =>
        value is DateOnly day ? TagValueStringifier.Stringify(day) : value;

    /// <summary>
    ///     Append a tag value to be written to a tag table's <c>value</c> column
    /// </summary>
    public static void AppendValue(ICommandBuilder builder, object value)
    {
        builder.AppendParameter(Bindable(value));
        if (value is DateOnly) builder.Append("::date");
    }

    /// <summary>
    ///     Append <c>{column} = value</c>, which for <see cref="DateOnly.MinValue" /> or <see cref="DateOnly.MaxValue" />
    ///     also matches the <c>-infinity</c> or <c>infinity</c> an earlier rich append stored
    /// </summary>
    public static void AppendEquals(Action<string> text, Action<object> parameter, string column, object value)
    {
        text(column);

        if (value is not DateOnly day)
        {
            text(" = ");
            parameter(value);
            return;
        }

        var infinity = InfinityFor(day);
        text(infinity == null ? " = " : " in (");
        parameter(Bindable(day));
        text("::date");
        if (infinity != null)
        {
            text(", '");
            text(infinity);
            text("'::date)");
        }
    }

    public static void AppendEquals(ICommandBuilder builder, string column, object value)
    {
        AppendEquals(builder.Append, v => builder.AppendParameter(v), column, value);
    }

    /// <summary>
    ///     <see cref="AppendEquals(Action{string}, Action{object}, string, object)" /> for SQL with <c>?</c> placeholders:
    ///     the predicate and the one value to bind for its placeholder
    /// </summary>
    public static (string Sql, object Parameter) EqualsWithPlaceholder(string column, object value)
    {
        var sql = new System.Text.StringBuilder();
        object? bound = null;
        AppendEquals(text => sql.Append(text), v =>
        {
            sql.Append('?');
            bound = v;
        }, column, value);

        return (sql.ToString(), bound!);
    }

    /// <summary>
    ///     The infinity Npgsql would have written for this day, or null when it writes the day itself
    /// </summary>
    public static string? InfinityFor(DateOnly day)
    {
        if (day == DateOnly.MinValue) return "-infinity";
        if (day == DateOnly.MaxValue) return "infinity";
        return null;
    }
}
