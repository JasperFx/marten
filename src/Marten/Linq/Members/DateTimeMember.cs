#nullable enable
using System;
using System.Reflection;
using Marten.Linq.Parsing;
using Marten.Util;
using Weasel.Postgresql;

namespace Marten.Linq.Members;

public class DateTimeMember: QueryableMember, IComparableMember, ISelectableMember
{
    public DateTimeMember(StoreOptions options, IQueryableMember parent, Casing casing, MemberInfo member): base(parent,
        casing, member)
    {
        _schemaName = options.DatabaseSchemaName;
        TypedLocator = $"{options.DatabaseSchemaName}.mt_immutable_timestamp({RawLocator})";
    }

    private readonly string _schemaName;

    public override string SelectorForDuplication(string pgType)
    {
        // #6444: with DuplicatedFieldUseTimestampWithoutTimeZoneForDateTime = false the column is timestamptz. The
        // wall clock of mt_immutable_timestamp would be read in the session's time zone, so keep the stored instant
        if (pgType.Equals("timestamp with time zone", StringComparison.OrdinalIgnoreCase) ||
            pgType.Equals("timestamptz", StringComparison.OrdinalIgnoreCase))
        {
            return $"{_schemaName}.mt_immutable_timestamptz({RawLocator})".RemoveTableAlias("d");
        }

        return TypedLocator.RemoveTableAlias("d");
    }

    /// <summary>
    ///     #6165: a <see cref="DateTime" /> projected into an object (<c>Select(x =&gt; new { x.CreatedAt })</c>)
    ///     carries the text the serializer stored, as loading the whole document does. The typed locator casts to
    ///     <c>timestamp without time zone</c>, which drops the <c>Z</c> or offset, so the projected value came
    ///     back with <see cref="DateTimeKind.Unspecified" /> where the loaded document had
    ///     <see cref="DateTimeKind.Utc" />. Filtering and ordering keep using the typed locator.
    /// </summary>
    void ISelectableMember.Apply(ICommandBuilder builder, ISerializer serializer)
    {
        builder.Append(RawLocator);
    }

    // marten#6390
    public override IQueryableMember FindMember(MemberInfo member)
    {
        return DatePartMember.TryFind(this, member, TypedLocator, DatePartMember.DateAndTimeParts, out var part)
            ? part!
            : base.FindMember(member);
    }
}

public class DateOnlyMember: QueryableMember, IComparableMember
{
    public DateOnlyMember(StoreOptions options, IQueryableMember parent, Casing casing, MemberInfo member) : base(parent, casing, member)
    {
        TypedLocator = $"{options.DatabaseSchemaName}.mt_immutable_date({RawLocator})";
    }

    public override string SelectorForDuplication(string pgType)
    {
        return TypedLocator.RemoveTableAlias("d");
    }

    // marten#6390
    public override IQueryableMember FindMember(MemberInfo member)
    {
        return DatePartMember.TryFind(this, member, TypedLocator, DatePartMember.DateParts, out var part)
            ? part!
            : base.FindMember(member);
    }

}

public class TimeOnlyMember: QueryableMember, IComparableMember
{
    public TimeOnlyMember(StoreOptions options, IQueryableMember parent, Casing casing, MemberInfo member) : base(parent, casing, member)
    {
        TypedLocator = $"{options.DatabaseSchemaName}.mt_immutable_time({RawLocator})";
    }

    public override string SelectorForDuplication(string pgType)
    {
        return TypedLocator.RemoveTableAlias("d");
    }

    // marten#6390
    public override IQueryableMember FindMember(MemberInfo member)
    {
        return DatePartMember.TryFind(this, member, TypedLocator, DatePartMember.TimeParts, out var part)
            ? part!
            : base.FindMember(member);
    }

}
