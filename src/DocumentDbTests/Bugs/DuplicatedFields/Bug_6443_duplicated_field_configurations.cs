using System;
using System.Linq;
using System.Threading.Tasks;
using Marten;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace DocumentDbTests.Bugs;

/// <summary>
/// #6443. Four duplicated-field configurations were accepted and gave a table model that was wrong: a second "id"
/// column, two indexes of one name, a smallint[] column for a byte[] that is serialized as a Base64 string, and a
/// GIN member index over the duplicated field's joined member name rather than the member's JSON path.
/// </summary>
public partial class duplicated_field_regressions
{
    private Exception mappingFailure()
    {
        return Should.Throw<Exception>(() => theStore.Options.Storage.MappingFor(typeof(Bug6443Doc)));
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6443_duplicated_field_configurations.duplicating_the_id_is_refused")]
    public void duplicating_the_id_is_refused()
    {
        StoreOptions(opts => opts.Schema.For<Bug6443Doc>().Duplicate(x => x.Id));

        mappingFailure().Message.ShouldContain("Id");
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6443_duplicated_field_configurations.index_then_duplicate_of_one_member_is_refused")]
    public void index_then_duplicate_of_one_member_is_refused()
    {
        StoreOptions(opts => opts.Schema.For<Bug6443Doc>()
            .Index(x => x.Name)
            .Duplicate(x => x.Name));

        mappingFailure().Message.ShouldContain("mt_doc_bug6443doc_idx_name");
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6443_duplicated_field_configurations.duplicating_a_byte_array_is_refused")]
    public void duplicating_a_byte_array_is_refused()
    {
        StoreOptions(opts => opts.Schema.For<Bug6443Doc>().Duplicate(x => x.Payload));

        mappingFailure().Message.ShouldContain("Payload");
    }

    [Fact(DisplayName = "DocumentDbTests.Bugs.Bug_6443_duplicated_field_configurations.gin_member_index_over_a_duplicated_member_uses_the_json_path")]
    public async Task gin_member_index_over_a_duplicated_member_uses_the_json_path()
    {
        StoreOptions(opts => opts.Schema.For<Bug6443Doc>()
            .Duplicate(x => x.Part.Name)
            .GinIndexJsonDataMember(x => x.Part.Name));

        var sql = theStore.Storage.Database.ToDatabaseScript();
        sql.ShouldContain("(data -> 'Part' -> 'Name') jsonb_path_ops");
        sql.ShouldNotContain("'PartName'");

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }
}

public class Bug6443Doc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public byte[] Payload { get; set; } = [];
    public Bug6443Part Part { get; set; } = new();
}

public class Bug6443Part
{
    public string Name { get; set; } = "";
}
