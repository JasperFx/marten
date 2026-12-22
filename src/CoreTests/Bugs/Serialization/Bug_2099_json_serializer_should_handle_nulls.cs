using Marten.Services.Json;
using Marten.Testing;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;
using Marten.Newtonsoft;

namespace CoreTests.Bugs;

public partial class serialization_regressions: OneOffConfigurationsContext
{
    [Fact(DisplayName = "CoreTests.Bugs.Bug_2099_json_serializer_should_handle_nulls.serializing_null_with_systemtextjson_should_return_string_null")]
    public void serializing_null_with_systemtextjson_should_return_string_null()
    {
        StoreOptions(_ =>
        {
            _.UseSystemTextJsonForSerialization();
        });

        theStore.Serializer.ToJson(null).ShouldBe("null");
    }

    [Fact(DisplayName = "CoreTests.Bugs.Bug_2099_json_serializer_should_handle_nulls.serializing_null_with_newtonsoftjson_should_return_string_null")]
    public void serializing_null_with_newtonsoftjson_should_return_string_null()
    {
        StoreOptions(_ =>
        {
            _.UseNewtonsoftForSerialization();
        });

        theStore.Serializer.ToJson(null).ShouldBe("null");
    }

}
