using System;
using System.Collections.Generic;
using System.Reflection;
using Marten.Metadata;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Marten.Services.Json;

public class JsonNetContractResolver: DefaultContractResolver
{
    public JsonNetContractResolver()
    {
    }

    public JsonNetContractResolver(Casing casing, CollectionStorage collectionStorage,
        NonPublicMembersStorage nonPublicMembersStorage = NonPublicMembersStorage.Default)
    {
        Casing = casing;
        CollectionStorage = collectionStorage;
        NonPublicMembersStorage = nonPublicMembersStorage;

        SetNamingStrategy(casing);
    }

    public Casing Casing { get; }

    public CollectionStorage CollectionStorage { get; }

    public NonPublicMembersStorage NonPublicMembersStorage { get; }

    protected override JsonObjectContract CreateObjectContract(Type objectType)
    {
        var contract = base.CreateObjectContract(objectType);

        if (!NonPublicMembersStorage.HasFlag(NonPublicMembersStorage.NonPublicConstructor))
        {
            return contract;
        }

        return JsonNetObjectContractProvider.UsingNonDefaultConstructor(
            contract,
            objectType,
            base.CreateConstructorParameters
        );
    }

    protected override IList<JsonProperty> CreateProperties(Type type, MemberSerialization memberSerialization)
    {
        var properties = base.CreateProperties(type, memberSerialization);

        // #6351: an IBinaryDocument's payload is stored in the mt_binary column, never in the JSON. A [JsonIgnore]
        // on the interface member would not reach the implementing class, so drop the member from the contract.
        if (typeof(IBinaryDocument).IsAssignableFrom(type))
        {
            for (var i = properties.Count - 1; i >= 0; i--)
            {
                if (properties[i].UnderlyingName == nameof(IBinaryDocument.BinaryData)
                    && properties[i].PropertyType == typeof(byte[]))
                {
                    properties.RemoveAt(i);
                }
            }
        }

        return properties;
    }

    protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization memberSerialization)
    {
        var property = base.CreateProperty(member, memberSerialization);

        if (CollectionStorage == CollectionStorage.AsArray &&
            JsonNetCollectionToArrayJsonConverter.Instance.CanConvert(property.PropertyType))
        {
            property.Converter = JsonNetCollectionToArrayJsonConverter.Instance;
        }

        if (!NonPublicMembersStorage.HasFlag(NonPublicMembersStorage.NonPublicSetters) ||
            member is not PropertyInfo pi)
        {
            return property;
        }

        property.Readable = pi.GetMethod != null;
        property.Writable = pi.SetMethod != null;
        return property;
    }

    private void SetNamingStrategy(Casing casing)
    {
        NamingStrategy = casing switch
        {
            Casing.CamelCase => new CamelCaseNamingStrategy
            {
                ProcessDictionaryKeys = true, OverrideSpecifiedNames = true
            },
            Casing.SnakeCase => new SnakeCaseNamingStrategy
            {
                ProcessDictionaryKeys = true, OverrideSpecifiedNames = true
            },
            _ => NamingStrategy
        };
    }
}
