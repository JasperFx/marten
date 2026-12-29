#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Marten.Util;
using Weasel.Core;

namespace Marten.Events.Projections.Flattened;

/// <summary>
///     Reads a member of an event from the stored event in SQL, for the SQL rebuild of a flat table projection
///     (#6521). Only where the value read in SQL is the value the projection writes from the deserialized event.
/// </summary>
internal static class FlatTableJson
{
    /// <summary>
    ///     The SQL that reads the member from <c>d.data</c>, and its PostgreSQL type. False with the reason when
    ///     the member cannot be read in SQL.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Asks whether the member is declared on IEvent<T>. Event types are preserved at the registration boundary.")]
    public static bool TryRead(Type eventType, MemberInfo[] members, StoreOptions options, out string sql,
        out string sqlType, out string? reason)
    {
        sql = sqlType = string.Empty;
        reason = null;

        var path = $"{eventType.NameInCode()}.{members.Select(x => x.Name).Join(".")}";

        if (members.Length != 1)
        {
            reason = $"{path} is a nested member";
            return false;
        }

        var member = members[0];
        if (member.DeclaringType == typeof(IEvent) ||
            (member.DeclaringType != null && member.DeclaringType.Closes(typeof(IEvent<>))))
        {
            reason = $"{path} is read from the event's metadata";
            return false;
        }

        if (member.GetCustomAttributes(true).Any(x =>
                x.GetType().Name is "JsonConverterAttribute" or "JsonIgnoreAttribute" or "JsonExtensionDataAttribute"))
        {
            reason = $"{path} has a JSON attribute that changes how it is stored";
            return false;
        }

        var memberType = member.GetRawMemberType()!;
        var type = Nullable.GetUnderlyingType(memberType) ?? memberType;
        var nullable = !memberType.IsValueType || type != memberType;

        if (options.TryFindValueType(type) != null)
        {
            reason = $"{path} is a registered value type";
            return false;
        }

        string? fallback;
        if (type.IsEnum)
        {
            var stored = options.Serializer().EnumStorage;
            if (stored != options.Advanced.DuplicatedFieldEnumStorage)
            {
                reason =
                    $"{path} is an enum that the serializer stores {stored} and the column stores {options.Advanced.DuplicatedFieldEnumStorage}";
                return false;
            }

            if (stored == EnumStorage.AsString)
            {
                sqlType = "text";

                // A missing value deserializes to the enum's zero value, and the projection writes its name
                fallback = FlatTableSql.Literal(Enum.ToObject(type, 0).ToString()!);
            }
            else
            {
                sqlType = "integer";
                fallback = "0";
            }
        }
        else if (type == typeof(string))
        {
            sqlType = "text";
            fallback = null;
        }
        else if (type == typeof(Guid))
        {
            sqlType = "uuid";
            fallback = "'00000000-0000-0000-0000-000000000000'";
        }
        else if (type == typeof(int))
        {
            sqlType = "integer";
            fallback = "0";
        }
        else if (type == typeof(long))
        {
            sqlType = "bigint";
            fallback = "0";
        }
        else if (type == typeof(short))
        {
            sqlType = "smallint";
            fallback = "0";
        }
        else if (type == typeof(bool))
        {
            sqlType = "boolean";
            fallback = "false";
        }
        else if (type == typeof(decimal))
        {
            sqlType = "numeric";
            fallback = "0";
        }
        else if (type == typeof(double))
        {
            sqlType = "double precision";
            fallback = "0";
        }
        else if (type == typeof(float))
        {
            sqlType = "real";
            fallback = "0";
        }
        else if (type == typeof(DateTimeOffset))
        {
            sqlType = TimestampType;

            // The default of the type is the lowest value, which Npgsql writes as -infinity
            fallback = "'-infinity'";
        }
        else
        {
            reason = $"{path} is a {type.NameInCode()}";
            return false;
        }

        var key = member.ToJsonKey(options.Serializer().Casing);
        var text = $"d.data ->> {FlatTableSql.Literal(key)}";

        sql = sqlType switch
        {
            "text" => $"({text})",
            TimestampType => timestamp($"({text})"),
            _ => $"CAST({text} AS {sqlType})"
        };

        // A member that an older event does not have, or holds as null, is the default of its type once the
        // event is deserialized
        if (!nullable && fallback != null)
        {
            sql = $"COALESCE({sql}, CAST({fallback} AS {sqlType}))";
        }

        return true;
    }

    public static bool IsWholeNumber(string sqlType)
    {
        return sqlType is "integer" or "bigint" or "smallint";
    }

    internal const string TimestampType = "timestamp with time zone";

    /// <summary>
    ///     A <see cref="DateTimeOffset" /> from its text in the event, as Npgsql writes the deserialized value.
    /// </summary>
    /// <remarks>
    ///     A .NET time has seven digits after the second and PostgreSQL keeps six. PostgreSQL rounds the seventh
    ///     when it reads the text. Npgsql drops it, counting from the year 2000, so before 2000 a dropped digit
    ///     moves the time one microsecond later. Npgsql also writes the lowest and the highest .NET time as
    ///     -infinity and infinity.
    /// </remarks>
    private static string timestamp(string text)
    {
        var cut = $"CAST(regexp_replace({text}, '(\\.\\d{{6}})\\d+', '\\1') AS {TimestampType})";

        return "CASE" +
               $" WHEN {text} IS NULL THEN NULL" +
               $" WHEN {cut} = TIMESTAMPTZ '0001-01-01 00:00:00+00' AND {text} !~ '\\.\\d*[1-9]' THEN TIMESTAMPTZ '-infinity'" +
               $" WHEN {cut} = TIMESTAMPTZ '9999-12-31 23:59:59.999999+00' AND {text} ~ '\\.9999999' THEN TIMESTAMPTZ 'infinity'" +
               $" WHEN {cut} < TIMESTAMPTZ '2000-01-01 00:00:00+00' AND {text} ~ '\\.\\d{{6}}[1-9]' THEN {cut} + interval '1 microsecond'" +
               $" ELSE {cut} END";
    }

    /// <summary>
    ///     The value of an event as it reads back from the database, to compare it with what was read in SQL
    /// </summary>
    public static object? AsStored(object? value)
    {
        if (value is DateTimeOffset time)
        {
            if (time == DateTimeOffset.MinValue) return DateTime.MinValue.Ticks;
            if (time == DateTimeOffset.MaxValue) return DateTime.MaxValue.Ticks;

            var epoch = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
            return epoch + (time.UtcTicks - epoch) / 10 * 10;
        }

        if (value is DateTime read)
        {
            return read.Ticks;
        }

        return value is DBNull ? null : value;
    }
}
