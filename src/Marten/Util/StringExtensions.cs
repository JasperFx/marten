#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Marten.Schema;

namespace Marten.Util;

internal static class StringExtensionMethods
{
    private static readonly ConcurrentDictionary<string, Regex> _removeTableAliasRegexCache = new();

    // Alternation order matters: the single-quoted literal is tried first so its contents are
    // consumed before the identifier branch can see anything inside it.
    private static readonly Regex _dataColumnPattern = new(
        @"'(?:[^']|'')*'|(?<![\w.])data(?![\w])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Process-wide list of optional member-name resolvers. Marten core leaves this empty
    /// and only honors <see cref="JsonPropertyNameAttribute"/> (STJ). The optional
    /// <c>Marten.Newtonsoft</c> package registers a Newtonsoft <c>JsonPropertyAttribute</c>
    /// resolver in its module initializer so member-name resolution under the Newtonsoft
    /// serializer continues to honor <c>[JsonProperty]</c> attributes the way pre-9.0
    /// behavior did.
    /// </summary>
    /// <remarks>
    /// #6294: an array replaced on every add, never changed in place. A module initializer can add to it while
    /// another store in the process is already resolving LINQ members, and as a <c>List&lt;T&gt;</c> a concurrent
    /// add could leave a null slot that <see cref="ToJsonKey"/> then invoked (the #6284 mechanism).
    /// </remarks>
    internal static IReadOnlyList<Func<MemberInfo, string?>> AdditionalMemberNameResolvers =>
        Volatile.Read(ref _additionalMemberNameResolvers);

    private static Func<MemberInfo, string?>[] _additionalMemberNameResolvers = [];

    /// <summary>
    /// Add a member-name resolver unless an equal one is already registered.
    /// </summary>
    internal static void AddMemberNameResolver(Func<MemberInfo, string?> resolver)
    {
        while (true)
        {
            var current = Volatile.Read(ref _additionalMemberNameResolvers);
            if (Array.IndexOf(current, resolver) >= 0) return;

            if (ReferenceEquals(
                    Interlocked.CompareExchange(ref _additionalMemberNameResolvers, [..current, resolver], current),
                    current))
            {
                return;
            }
        }
    }

    public static string ToSnakeCase(this string s)
    {
        // 9.0: was Newtonsoft.Json.Serialization.SnakeCaseNamingStrategy. STJ's
        // JsonNamingPolicy.SnakeCaseLower (added in .NET 8) produces identical output
        // for ASCII identifiers — what Marten uses this for.
        return JsonNamingPolicy.SnakeCaseLower.ConvertName(s);
    }

    public static string FormatCase(this string s, Casing casing) =>
        casing switch
        {
            Casing.CamelCase => s.ToCamelCase(),
            Casing.SnakeCase => s.ToSnakeCase(),
            _ => s
        };

    public static string ToJsonKey(this MemberInfo member, Casing casing)
    {
        var memberLocator = member.Name.FormatCase(casing);

        // Run extra resolvers first (e.g. Newtonsoft's [JsonProperty]) so that the STJ
        // attribute below wins when both are present — preserves the pre-9.0 precedence
        // where STJ's [JsonPropertyName] overrode Newtonsoft's [JsonProperty].
        var extras = Volatile.Read(ref _additionalMemberNameResolvers);
        for (var i = 0; i < extras.Length; i++)
        {
            var resolved = extras[i](member);
            if (resolved is not null) memberLocator = resolved;
        }

        if (member.TryGetAttribute<JsonPropertyNameAttribute>(out var stjAtt))
        {
            memberLocator = stjAtt.Name;
        }

        return memberLocator;
    }

    /// <summary>
    /// Qualify bare references to the document <c>data</c> column with a table alias — the inverse of
    /// <see cref="RemoveTableAlias"/>, since index definitions store the un-aliased form. Quoted
    /// literals are skipped so a JSON key is not rewritten along with the column
    /// (https://github.com/JasperFx/marten/issues/5314), as are <c>metadata</c> and already-qualified
    /// occurrences, which makes this idempotent.
    /// </summary>
    public static string ApplyTableAliasToDataColumn(this string sql, string tableAlias)
    {
        if (string.IsNullOrEmpty(sql) || string.IsNullOrEmpty(tableAlias))
            return sql;

        return _dataColumnPattern.Replace(sql,
            match => match.Value[0] == '\'' ? match.Value : $"{tableAlias}.{match.Value}");
    }

    /// <summary>
    /// Remove table alias from a SQL string.
    /// </summary>
    /// <param name="sql"></param>
    /// <param name="tableAlias"></param>
    /// <returns>SQL string</returns>
    public static string RemoveTableAlias(this string sql, string tableAlias)
    {
        if (string.IsNullOrEmpty(sql) || string.IsNullOrEmpty(tableAlias))
            return sql;

        // First pass: remove '<table_alias>.' for any the Marten defined metadata columns
        string[] metadataColumns = [SchemaConstants.DocumentTypeColumn, SchemaConstants.LastModifiedColumn,
            SchemaConstants.DotNetTypeColumn, SchemaConstants.VersionColumn, SchemaConstants.CreatedAtColumn,
            SchemaConstants.DeletedColumn, SchemaConstants.DeletedAtColumn];
        var metadataColumnRegex = _removeTableAliasRegexCache.GetOrAdd(@$"\b{Regex.Escape(tableAlias)}\.({string.Join("|", metadataColumns)})\b", pattern =>
            new Regex(pattern, RegexOptions.Compiled));
        sql = metadataColumnRegex.Replace(sql, "$1");

        if (!sql.Contains($"{tableAlias}."))
            return sql;

        // Second pass: remove '<table_alias>.' only when it's NOT followed by 'mt_' (anything followed by mt_ could possibly be schema name for a Marten function)
        var regex = _removeTableAliasRegexCache.GetOrAdd(@$"\b{Regex.Escape(tableAlias)}\.(?!mt_)", pattern =>
            new Regex(pattern, RegexOptions.Compiled));

        return regex.Replace(sql, "");
    }
}
