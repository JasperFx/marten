#nullable enable
using System.Buffers;
using System.Reflection;

namespace Marten.Services;

/// <summary>
///     marten#6537: a serializer that can write a value the way it writes it as the value of one member, so that
///     <c>Patch().Set()</c> stores the same JSON for a member with a converter of its own as storing the whole document
///     does. Marten's System.Text.Json and Newtonsoft serializers implement it. Another serializer writes the value as
///     it writes any value, as before.
/// </summary>
internal interface IMemberAwareSerializer
{
    /// <summary>
    ///     Write <paramref name="value" /> as the value of <paramref name="member" /> when the member declares a
    ///     converter of its own. Returns false, and writes nothing, when it doesn't.
    /// </summary>
    bool TryWriteAsMember(IBufferWriter<byte> writer, MemberInfo member, object? value);
}
