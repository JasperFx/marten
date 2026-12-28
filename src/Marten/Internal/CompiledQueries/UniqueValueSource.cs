using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Marten.Linq.Members;

namespace Marten.Internal.CompiledQueries;

public class UniqueValueSource
{
    private readonly Dictionary<Type, Queue<object>> _values = new();
    private readonly HashSet<int> _enumNumbers = new();
    private readonly ISerializer _serializer;

    public UniqueValueSource()
    {
    }

    /// <summary>
    ///     Plans the enum members with numbers that belong to no value of their type, as far as the serializer writes them
    /// </summary>
    internal UniqueValueSource(ISerializer serializer)
    {
        _serializer = serializer;
    }

    public object GetValue(Type type)
    {
        if (_serializer != null && type.IsEnum && tryFindUndefinedValue(type, out var undefined))
        {
            return undefined;
        }

        if (_values.TryGetValue(type, out var queue))
        {
            return queue.Dequeue();
        }

        queue = QueryCompiler.Finders.Single(x => x.Matches(type))
            .UniqueValueQueue(type);

        _values.Add(type, queue);

        return queue.Dequeue();
    }

    // The parameter of an enum can be its number only. So that no literal of the query and no member of another enum is
    // taken for it, the number is that of no value, and is used once in the whole query
    private bool tryFindUndefinedValue(Type type, out object value)
    {
        var number = Type.GetTypeCode(type) switch
        {
            TypeCode.SByte => sbyte.MaxValue,
            TypeCode.Byte => byte.MaxValue,
            TypeCode.Int16 => short.MaxValue,
            TypeCode.UInt16 => ushort.MaxValue,
            _ => 2_000_000_000
        };

        for (; number > 0; number--)
        {
            value = Enum.ToObject(type, number);
            if (!Enum.IsDefined(type, value) && !_enumNumbers.Contains(number))
            {
                _enumNumbers.Add(number);
                return isStoredAsNumber(type, value, number);
            }
        }

        value = null;
        return false;
    }

    private bool isStoredAsNumber(Type type, object value, int number)
    {
        try
        {
            return EnumMemberNames.Of(_serializer, type, value) == number.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            // JsonStringEnumConverter(allowIntegerValues: false) throws, and so can any converter of the application
            return false;
        }
    }

    public object[] ArgsFor(ConstructorInfo constructor)
    {
        return constructor.GetParameters().Select(parameter => GetValue(parameter.ParameterType))
            .ToArray();
    }
}
