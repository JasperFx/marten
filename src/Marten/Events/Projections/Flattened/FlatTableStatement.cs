#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using JasperFx.Events;
using NpgsqlTypes;
using Weasel.Postgresql;

namespace Marten.Events.Projections.Flattened;

/// <summary>
///     The statement one event type writes when it is written by itself, as text between the places a value of the
///     event goes (#6521).
/// </summary>
/// <remarks>
///     Parsed once from what <see cref="PostgresqlFlatTableDialect" /> wrote. The parameters are added to the
///     command one by one rather than by splitting the text on a placeholder character, because the text holds
///     whatever a <c>SetValue()</c> was given and that may hold any character.
/// </remarks>
internal sealed class FlatTableStatement
{
    // _text has one more entry than _parameters: the text before each parameter, then the text after the last
    private readonly string[] _text;
    private readonly int[] _parameters;

    private FlatTableStatement(string[] text, int[] parameters)
    {
        _text = text;
        _parameters = parameters;
    }

    public static FlatTableStatement Parse(string sql)
    {
        var parts = sql.Split(PostgresqlFlatTableDialect.ParameterMarker);
        if (parts.Length % 2 == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sql), "The statement has an unfinished parameter marker");
        }

        var text = new List<string>();
        var parameters = new List<int>();
        for (var i = 0; i < parts.Length; i++)
        {
            if (i % 2 == 0)
            {
                text.Add(parts[i]);
            }
            else
            {
                parameters.Add(int.Parse(parts[i], CultureInfo.InvariantCulture));
            }
        }

        return new FlatTableStatement(text.ToArray(), parameters.ToArray());
    }

    /// <summary>
    ///     The statement with <c>$n</c> where a value goes, numbered by the order the values are read from the event.
    ///     For diagnostics and tests.
    /// </summary>
    public string Preview()
    {
        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < _parameters.Length; i++)
        {
            builder.Append(_text[i]);
            builder.Append('$');
            builder.Append((_parameters[i] + 1).ToString(CultureInfo.InvariantCulture));
        }

        builder.Append(_text[^1]);
        return builder.ToString();
    }

    public void Write(ICommandBuilder builder, IEvent source, IParameterSetter<IEvent>[] setters)
    {
        for (var i = 0; i < _parameters.Length; i++)
        {
            builder.Append(_text[i]);

            // A placeholder type and value, as ICommandBuilder.AppendWithParameters() adds them. The setter
            // overwrites both.
            var parameter = builder.AppendParameter<object>(DBNull.Value, NpgsqlDbType.Text);
            setters[_parameters[i]].SetValue(parameter, source);
        }

        builder.Append(_text[^1]);
    }
}
