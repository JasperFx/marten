using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events;
using Marten.Events.Projections;
using Marten.Exceptions;
using Marten.Patching;
using Marten.Services;
using Marten.Storage;
using Marten.Testing.Documents;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql.SqlGeneration;
using Xunit;

namespace PatchingTests.Patching;

// The shared PatchingCompliance suite (jasperfx#1474) covers every operation here. What stays: the facts that hold a
// docs sample, the duplicated-column and captured-SQL facts, the method-call refusal, the inline-projection patch, and
// initialise_a_new_property_by_expression (asserted through raw SQL).
public class patching_api: OneOffConfigurationsContext
{
    public patching_api()
    {
        StoreOptions(_ =>
        {
            _.UseSystemTextJsonForSerialization(EnumStorage.AsString);
        });
    }

    #region sample_patching_set_an_immediate_property_by_id

    [Fact]
    public async Task set_an_immediate_property_by_id()
    {
        var target = Target.Random(true);
        target.Number = 5;

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Set(x => x.Number, 10);
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            (await query.LoadAsync<Target>(target.Id)).Number.ShouldBe(10);
        }
    }

    #endregion

    [Fact]
    public async Task initialise_a_new_property_by_expression()
    {
        theSession.Store(Target.Random(), Target.Random(), Target.Random());
        await theSession.SaveChangesAsync();

        #region sample_patching_initialise_a_new_property_by_expression
        const string where = "(data ->> 'UpdatedAt') is null";
        (await theSession.QueryAsync<Target>(where)).Count.ShouldBe(3);
        theSession.Patch<Target>(new WhereFragment(where)).Set("UpdatedAt", DateTime.UtcNow);
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            (await query.QueryAsync<Target>(where)).Count.ShouldBe(0);
        }
        #endregion
    }

    [Fact]
    public async Task set_an_immediate_property_by_where_clause()
    {
        var target1 = new Target { Color = Colors.Blue, Number = 1 };
        var target2 = new Target { Color = Colors.Blue, Number = 1 };
        var target3 = new Target { Color = Colors.Blue, Number = 1 };
        var target4 = new Target { Color = Colors.Green, Number = 1 };
        var target5 = new Target { Color = Colors.Green, Number = 1 };
        var target6 = new Target { Color = Colors.Red, Number = 1 };

        theSession.Store(target1, target2, target3, target4, target5, target6);
        await theSession.SaveChangesAsync();

        #region sample_patching_set_an_immediate_property_by_where_clause
        // Change every Target document where the Color is Blue
        theSession.Patch<Target>(x => x.Color == Colors.Blue).Set(x => x.Number, 2);
        #endregion

        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        // These should have been updated
        (await query.LoadAsync<Target>(target1.Id)).Number.ShouldBe(2);
        (await query.LoadAsync<Target>(target2.Id)).Number.ShouldBe(2);
        (await query.LoadAsync<Target>(target3.Id)).Number.ShouldBe(2);

        // These should not because they didn't match the where clause
        (await query.LoadAsync<Target>(target4.Id)).Number.ShouldBe(1);
        (await query.LoadAsync<Target>(target5.Id)).Number.ShouldBe(1);
        (await query.LoadAsync<Target>(target6.Id)).Number.ShouldBe(1);
    }

    [Fact]
    public async Task duplicate_to_new_field()
    {
        #region sample_patching_duplicate_to_new_field
        var target = Target.Random();
        target.AnotherString = null;
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Duplicate(t => t.String, t => t.AnotherString);
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            var result = await query.LoadAsync<Target>(target.Id);
            result.AnotherString.ShouldBe(target.String);
        }
        #endregion
    }

    [Fact]
    public async Task duplicate_to_multiple_new_fields()
    {
        var target = Target.Random();
        target.StringField = null;
        target.Inner = null;
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        #region sample_patching_duplicate_to_multiple_new_fields
        theSession.Patch<Target>(target.Id).Duplicate(t => t.String,
            t => t.StringField,
            t => t.Inner.String,
            t => t.Inner.AnotherString);
        #endregion
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            var result = await query.LoadAsync<Target>(target.Id);

            result.StringField.ShouldBe(target.String);
            result.Inner.ShouldNotBeNull();
            result.Inner.String.ShouldBe(target.String);
            result.Inner.AnotherString.ShouldBe(target.String);
        }
    }

    #region sample_patching_increment_for_int
    [Fact]
    public async Task increment_for_int()
    {
        var target = Target.Random();
        target.Number = 6;

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Increment(x => x.Number);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id)).Number.ShouldBe(7);
    }

    #endregion

    #region sample_patching_increment_for_int_with_explicit_increment
    [Fact]
    public async Task increment_for_int_with_explicit_increment_from_dictionary()
    {
        var target = Target.Random();
        target.NumberByKey["whatever"] = 6;

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Increment(x => x.NumberByKey["whatever"], 3);
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            (await query.LoadAsync<Target>(target.Id)).NumberByKey["whatever"].ShouldBe(9);
        }
    }

    #endregion

    #region sample_patching_append_complex_element
    [Fact]
    public async Task append_complex_element()
    {
        var target = Target.Random(true);
        var initialCount = target.Children.Length;

        var child = Target.Random();

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Append(x => x.Children, child);
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            var target2 = await query.LoadAsync<Target>(target.Id);
            target2.Children.Length.ShouldBe(initialCount + 1);

            target2.Children.Last().Id.ShouldBe(child.Id);
        }
    }

    #endregion

    #region sample_patching_insert_first_complex_element
    [Fact]
    public async Task insert_first_complex_element()
    {
        var target = Target.Random(true);
        var initialCount = target.Children.Length;

        var child = Target.Random();

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Insert(x => x.Children, child);
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            var target2 = await query.LoadAsync<Target>(target.Id);
            target2.Children.Length.ShouldBe(initialCount + 1);

            target2.Children.Last().Id.ShouldBe(child.Id);
        }
    }

    #endregion

    #region sample_patching_rename_deep_prop
    [Fact]
    public async Task rename_deep_prop()
    {
        var target = Target.Random(true);
        target.Inner.String = "Foo";
        target.Inner.AnotherString = "Bar";

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Rename("String", x => x.Inner.AnotherString);
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            var target2 = await query.LoadAsync<Target>(target.Id);
            target2.Inner.AnotherString.ShouldBe("Foo");
            target2.Inner.String.ShouldBeNull();
        }
    }

    #endregion

    #region sample_patching_remove_primitive_element
    [Fact]
    public async Task remove_primitive_element()
    {
        var random = new Random();
        var target = Target.Random();
        target.NumberArray = new[] { random.Next(0, 10), random.Next(0, 10), random.Next(0, 10) };
        target.NumberArray = target.NumberArray.Distinct().ToArray();

        var initialCount = target.NumberArray.Length;


        var child = target.NumberArray[random.Next(0, initialCount)];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.NumberArray, child);
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            var target2 = await query.LoadAsync<Target>(target.Id);
            target2.NumberArray.Length.ShouldBe(initialCount - 1);

            target2.NumberArray.ShouldHaveTheSameElementsAs(target.NumberArray.ExceptFirst(child));
        }
    }

    #endregion

    #region sample_patching_remove_repeated_primitive_element
    [Fact]
    public async Task remove_repeated_primitive_elements()
    {
        var random = new Random();
        var target = Target.Random();
        target.NumberArray = new[] { random.Next(0, 10), random.Next(0, 10), random.Next(0, 10) };
        target.NumberArray = target.NumberArray.Distinct().ToArray();

        var initialCount = target.NumberArray.Length;


        var child = target.NumberArray[random.Next(0, initialCount)];
        var occurances = target.NumberArray.Count(e => e == child);
        if (occurances < 2)
        {
            target.NumberArray = target.NumberArray.Concat(new[] { child }).ToArray();
            ++occurances;
            ++initialCount;
        }

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.NumberArray, child, RemoveAction.RemoveAll);
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            var target2 = await query.LoadAsync<Target>(target.Id);
            target2.NumberArray.Length.ShouldBe(initialCount - occurances);

            target2.NumberArray.ShouldHaveTheSameElementsAs(target.NumberArray.Except(new[] { child }));
        }
    }

    #endregion

    #region sample_patching_remove_complex_element
    [Fact]
    public async Task remove_complex_element()
    {
        var target = Target.Random(true);
        var initialCount = target.Children.Length;

        var random = new Random();
        var child = target.Children[random.Next(0, initialCount)];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.Children, child);
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            var target2 = await query.LoadAsync<Target>(target.Id);
            target2.Children.Length.ShouldBe(initialCount - 1);

            target2.Children.ShouldNotContain(t => t.Id == child.Id);
        }
    }

    #endregion

    #region sample_patching_remove_complex_element_by_predicate

    [Fact]
    public async Task remove_complex_element_by_predicate()
    {
        var target = Target.Random();
        target.Children = [Target.Random(), Target.Random(), Target.Random(), Target.Random()];
        var initialCount = target.Children.Length;

        var random = new Random();
        var child = target.Children[random.Next(0, initialCount)];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.Children, x => x.Id == child.Id);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var target2 = await query.LoadAsync<Target>(target.Id);
        target2.Children.Length.ShouldBe(initialCount - 1);
        target2.Children.ShouldNotContain(t => t.Id == child.Id);
    }

    // GH-6406: a predicate honours the RemoveAction, so taking out every match needs RemoveAll
    [Fact]
    public async Task remove_complex_elements_by_predicate()
    {
        var target = Target.Random();
        target.Children = [Target.Random(), Target.Random(), Target.Random(), Target.Random()];
        var initialCount = target.Children.Length;

        var random = new Random();
        var child = target.Children[random.Next(0, initialCount)];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.Children, x => x.Id != child.Id, RemoveAction.RemoveAll);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var target2 = await query.LoadAsync<Target>(target.Id);
        target2.Children.Length.ShouldBe(1);
        target2.Children.ShouldContain(t => t.Id == child.Id);
    }

    #endregion

    // GH-6383: the shared remove_takes_the_first_match_by_default covers a primitive array; this is the same default
    // over a repeated complex element
    [Fact]
    public async Task remove_takes_only_the_first_equal_complex_element_by_default()
    {
        var repeated = Target.Random();
        var other = Target.Random();
        var target = Target.Random();
        target.Children = [repeated, other, repeated];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.Children, repeated);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var target2 = await query.LoadAsync<Target>(target.Id);
        target2.Children.Select(x => x.Id).ShouldBe([other.Id, repeated.Id]);
    }

    #region sample_patching_remove_by_predicate_honours_the_remove_action

    // GH-6406: removing by predicate honours the RemoveAction just like removing by value does. The default,
    // RemoveAction.RemoveFirst, takes out only the first element the predicate matches
    [Fact]
    public async Task remove_by_predicate_takes_only_the_first_match_by_default()
    {
        var keep = Target.Random();
        var firstMatch = Target.Random();
        var secondMatch = Target.Random();
        keep.Number = 1;
        firstMatch.Number = 7;
        secondMatch.Number = 7;

        var target = Target.Random();
        target.Children = [keep, firstMatch, secondMatch];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.Children, x => x.Number == 7);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var target2 = await query.LoadAsync<Target>(target.Id);
        target2.Children.Select(x => x.Id).ShouldBe([keep.Id, secondMatch.Id]);
    }

    // RemoveAction.RemoveAll takes out every element the predicate matches
    [Fact]
    public async Task remove_by_predicate_with_remove_all_takes_every_match()
    {
        var keep = Target.Random();
        var firstMatch = Target.Random();
        var secondMatch = Target.Random();
        keep.Number = 1;
        firstMatch.Number = 7;
        secondMatch.Number = 7;

        var target = Target.Random();
        target.Children = [firstMatch, keep, secondMatch];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.Children, x => x.Number == 7, RemoveAction.RemoveAll);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var target2 = await query.LoadAsync<Target>(target.Id);
        target2.Children.Select(x => x.Id).ShouldBe([keep.Id]);
    }

    #endregion

    [Fact]
    public async Task remove_by_predicate_with_an_explicit_remove_first_takes_only_the_first_primitive_match()
    {
        var target = Target.Random();
        target.TagsArray = ["red", "dun", "blue", "dun"];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.TagsArray, t => t == "dun", RemoveAction.RemoveFirst);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id)).TagsArray.ShouldBe(["red", "blue", "dun"]);
    }

    [Fact]
    public async Task remove_by_predicate_with_remove_all_takes_every_primitive_match()
    {
        var target = Target.Random();
        target.TagsArray = ["red", "dun", "blue", "dun"];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.TagsArray, t => t == "dun", RemoveAction.RemoveAll);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id)).TagsArray.ShouldBe(["red", "blue"]);
    }

    [Fact]
    public async Task remove_first_by_predicate_with_no_match_leaves_the_collection_unchanged()
    {
        var target = Target.Random();
        target.TagsArray = ["red", "blue"];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.TagsArray, t => t == "dun");
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id)).TagsArray.ShouldBe(["red", "blue"]);
    }

    [Fact]
    public async Task remove_first_by_predicate_from_an_absent_member_leaves_document_unchanged()
    {
        var target = Target.Random();
        target.Number = 44;
        target.TagsArray = ["dun"];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Delete(x => x.TagsArray);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.TagsArray, t => t == "dun");
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var loaded = await query.LoadAsync<Target>(target.Id);
        loaded.ShouldNotBeNull();
        loaded.Number.ShouldBe(44);
    }

    // GH-6384: the shared insert_into_an_absent_member covers Insert into a deleted member. Append and
    // InsertIfNotExists create the array the same way, and so does a member stored as JSON null.
    [Fact]
    public async Task append_into_an_absent_member_creates_the_array()
    {
        var target = Target.Random();
        target.TagsArray = ["dun"];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Delete(x => x.TagsArray);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Append(x => x.TagsArray, "reborn");
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id)).TagsArray.ShouldBe(["reborn"]);
    }

    [Fact]
    public async Task insert_if_not_exists_into_an_absent_member_creates_the_array()
    {
        var target = Target.Random();
        target.TagsArray = ["dun"];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Delete(x => x.TagsArray);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).InsertIfNotExists(x => x.TagsArray, "reborn");
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id)).TagsArray.ShouldBe(["reborn"]);
    }

    [Fact]
    public async Task insert_into_a_null_member_creates_the_array()
    {
        var target = Target.Random();
        target.TagsArray = ["dun"];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Set(x => x.TagsArray, null);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Insert(x => x.TagsArray, "reborn", 0);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<Target>(target.Id)).TagsArray.ShouldBe(["reborn"]);
    }

    [Fact]
    public async Task remove_all_from_an_absent_member_leaves_document_unchanged()
    {
        var target = Target.Random();
        target.Number = 42;
        target.TagsArray = ["dun"];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Delete(x => x.TagsArray);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.TagsArray, "dun", RemoveAction.RemoveAll);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var loaded = await query.LoadAsync<Target>(target.Id);
        loaded.ShouldNotBeNull();
        loaded.Number.ShouldBe(42);
    }

    [Fact]
    public async Task remove_by_predicate_from_an_absent_member_leaves_document_unchanged()
    {
        var target = Target.Random();
        target.Number = 43;
        target.TagsArray = ["dun"];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Delete(x => x.TagsArray);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.TagsArray, t => t == "dun", RemoveAction.RemoveAll);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var loaded = await query.LoadAsync<Target>(target.Id);
        loaded.ShouldNotBeNull();
        loaded.Number.ShouldBe(43);
    }

    //[Fact] -- this is just barely flaky. Probably want to address this soon some how
    public async Task remove_simple_element_by_predicate(){
        var target = Target.Random();
        var initialCount = target.NumberArray.Length;
        var random = new Random();
        var toRemove = target.NumberArray[random.Next(0, initialCount)];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id).Remove(x => x.NumberArray, x => x == toRemove);
        await theSession.SaveChangesAsync();

        await using var query = theStore.QuerySession();
        var target2 = await query.LoadAsync<Target>(target.Id);
        target2.NumberArray.ShouldNotContain(t => t == toRemove);

    }

    [Fact]
    public async Task throw_exception_if_a_method_call_is_used_for_remove_complex_element_by_predicate()
    {
        var target = Target.Random();
        target.Children = [Target.Random(), Target.Random(), Target.Random(), Target.Random()];
        var initialCount = target.Children.Length;

        var random = new Random();
        var child = target.Children[random.Next(0, initialCount)];

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        var call = () => theSession
            .Patch<Target>(target.Id)
            .Remove(x => x.Children, x => x.Id.ToString() == child.Id.ToString());

        call.ShouldThrow<MartenNotSupportedException>("Calling a method is not supported");
    }

    [Fact]
    public async Task delete_redundant_property()
    {
        var target = Target.Random();
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        #region sample_patching_delete_redundant_property
        theSession.Patch<Target>(target.Id).Delete("String");
        #endregion
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            var result = await query.LoadAsync<Target>(target.Id);

            result.String.ShouldBeNull();
        }
    }

    [Fact]
    public async Task delete_redundant_nested_property()
    {
        var target = Target.Random(true);
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        #region sample_patching_delete_redundant_nested_property
        theSession.Patch<Target>(target.Id).Delete("String", t => t.Inner);
        #endregion
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            var result = await query.LoadAsync<Target>(target.Id);

            result.Inner.String.ShouldBeNull();
        }
    }

    [Fact]
    public async Task delete_existing_property()
    {
        var target = Target.Random(true);
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        #region sample_patching_delete_existing_property
        theSession.Patch<Target>(target.Id).Delete(t => t.Inner);
        #endregion
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            var result = await query.LoadAsync<Target>(target.Id);

            result.Inner.ShouldBeNull();
        }
    }

    [Fact]
    public async Task delete_property_from_many_documents()
    {
        for (var i = 0; i < 15; i++)
        {
            theSession.Store(Target.Random());
        }
        await theSession.SaveChangesAsync();

        #region sample_patching_delete_property_from_many_documents
        const string where = "(data ->> 'String') is not null";
        (await theSession.QueryAsync<Target>(where)).Count.ShouldBe(15);
        theSession.Patch<Target>(new WhereFragment(where)).Delete("String");
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            (await query.QueryAsync<Target>(where)).Count(t => t.String != null).ShouldBe(0);
        }
        #endregion
    }

    [Fact]
    public async Task bug_611_duplicate_field_is_updated_by_set_operation()
    {
        var mapping = theStore.StorageFeatures.MappingFor(typeof(Target));
        var field = mapping.DuplicateField("String");

        var entity = Target.Random();
        theSession.Store(entity);
        await theSession.SaveChangesAsync();

        var newval = new string(entity.String.Reverse().ToArray());
        theSession.Patch<Target>(entity.Id).Set(t => t.String, newval);
        await theSession.SaveChangesAsync();

        await using var command = (await theSession.GetConnectionAsync()).CreateCommand();
        command.CommandText = $"select count(*) from {mapping.TableName.QualifiedName} " +
                              $"where data->>'String' = '{newval}' and {field.ColumnName} = '{newval}'";
        var count = (long)(await command.ExecuteScalarAsync() ?? 0);
        count.ShouldBe(1);
    }

    [Fact]
    public async Task bug_611_duplicate_field_is_updated_by_set_operation_with_multiple_duplicates_smoke_test()
    {
        var mapping = theStore.StorageFeatures.MappingFor(typeof(Target));
        var field = mapping.DuplicateField("String");
        var field2 = mapping.DuplicateField(nameof(Target.Number));

        var entity = Target.Random();
        theSession.Store(entity);
        await theSession.SaveChangesAsync();

        var newval = new string(entity.String.Reverse().ToArray());
        theSession.Patch<Target>(entity.Id).Set(t => t.String, newval);
        await theSession.SaveChangesAsync();

        await using var command = (await theSession.GetConnectionAsync()).CreateCommand();
        command.CommandText = $"select count(*) from {mapping.TableName.QualifiedName} " +
                              $"where data->>'String' = '{newval}' and {field.ColumnName} = '{newval}'";
        var count = (long)(await command.ExecuteScalarAsync() ?? 0);
        count.ShouldBe(1);
    }

    [Fact]
    public async Task duplicated_fields_only_update_when_source_is_modified()
    {
        // Set up duplicate field in the schema
        var t = Target.Random();
        var mapping = theStore.StorageFeatures.MappingFor(typeof(Target));
        var duplicateField = mapping.DuplicateField("String");

        // Setup a document
        var target = Target.Random();
        target.Inner = Target.Random();
        target.Inner.String = "original";
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        // First verify that modifying the source updates the duplicate
        var newValue = "modified source";
        theSession.Patch<Target>(target.Id).Set(x => x.String, newValue);
        await theSession.SaveChangesAsync();

        // Verify both fields are updated
        await using (var command = (await theSession.GetConnectionAsync()).CreateCommand())
        {
            command.CommandText = $"select count(*) from {mapping.TableName.QualifiedName} " +
                                  $"where data->>'String' = '{newValue}' and {duplicateField.ToColumn().Name} = '{newValue}'";
            var count = (long)(await command.ExecuteScalarAsync() ?? 0);
            count.ShouldBe(1);
        }

        // Now modify an unrelated field and capture the SQL
        var capturedCommands = new List<string>();
        theSession.Logger = new TestLogger(capturedCommands).StartSession(theSession);

        theSession.Patch<Target>(target.Id).Set(x => x.Number, 42);
        await theSession.SaveChangesAsync();

        // Verify no update to the duplicate field was executed
        capturedCommands.Any(sql => sql.Contains($"set {duplicateField.ColumnName}")).ShouldBeFalse();
    }

    [Fact]
    public async Task duplicated_fields_only_update_when_nested_source_is_modified()
    {
        // Set up duplicate field in the schema
        var t = Target.Random();
        var mapping = theStore.StorageFeatures.MappingFor(typeof(Target));
        MemberInfo[] props =
        [
            ReflectionHelper.GetProperty<Target>(x => x.Inner),
            ReflectionHelper.GetProperty<Target>(x => x.String)
        ];
        var duplicateField = mapping.DuplicateField(props, columnName: "String");

        // Setup a document
        var target = Target.Random();
        target.Inner = Target.Random();
        target.Inner.String = "original";
        theSession.Store(target);
        await theSession.SaveChangesAsync();

        // First verify that modifying the source updates the duplicate
        var newValue = "modified source";
        theSession.Patch<Target>(target.Id).Set(x => x.Inner.String, newValue);
        await theSession.SaveChangesAsync();

        // Verify both fields are updated
        await using (var command = (await theSession.GetConnectionAsync()).CreateCommand())
        {
            command.CommandText = $"select count(*) from {mapping.TableName.QualifiedName} " +
                                $"where data->'Inner'->>'String' = '{newValue}' and {duplicateField.ToColumn().Name} = '{newValue}'";
            var count = (long)(await command.ExecuteScalarAsync() ?? 0);
            count.ShouldBe(1);
        }

        // Now modify an unrelated field and capture the SQL
        var capturedCommands = new List<string>();
        theSession.Logger = new TestLogger(capturedCommands).StartSession(theSession);

        theSession.Patch<Target>(target.Id).Set(x => x.Number, 42);
        await theSession.SaveChangesAsync();

        // Verify no update to the duplicate field was executed
        capturedCommands.Any(sql => sql.Contains($"set {duplicateField.ColumnName}")).ShouldBeFalse();
    }

    private class TestLogger(List<string> capturedCommands): IMartenLogger
    {
        public IMartenSessionLogger StartSession(IQuerySession session) => new TestSessionLogger(capturedCommands);
        public void SchemaChange(string sql)
        {
        }
    }

    private class TestSessionLogger(List<string> capturedCommands): IMartenSessionLogger
    {
        public void LogFailure(NpgsqlCommand command, Exception ex)
        {
        }

        public void LogFailure(NpgsqlBatch batch, Exception ex)
        {
        }

        public void LogFailure(Exception ex, string message)
        {
        }

        public void LogSuccess(NpgsqlBatch batch)
        {
            foreach (var command in batch.BatchCommands)
            {
                capturedCommands.Add(command.CommandText);
            }
        }

        public void LogSuccess(NpgsqlCommand command)
        {
            capturedCommands.Add(command.CommandText);
        }

        public void RecordSavedChanges(IDocumentSession session, IChangeSet commit)
        {
        }

        public void OnBeforeExecute(NpgsqlCommand command)
        {
        }

        public void OnBeforeExecute(NpgsqlBatch batch)
        {
        }
    }

    public void SampleSetup()
    {
        #region sample_registering_custom_projection

        var store = DocumentStore.For(opts =>
        {
            opts.Connection("some connection string");

            // Use inline lifecycle
            opts.Projections.Add(new QuestPatchTestProjection(), ProjectionLifecycle.Inline);

            // Or use this as an asychronous projection
            opts.Projections.Add(new QuestPatchTestProjection(), ProjectionLifecycle.Async);
        });

        #endregion
    }

    [Theory]
    [InlineData(TenancyStyle.Single)]
    [InlineData(TenancyStyle.Conjoined)]
    public async Task patch_inside_inline_projection_does_not_error_during_savechanges(TenancyStyle tenancyStyle)
    {
        StoreOptions(_ =>
        {
            _.AutoCreateSchemaObjects = AutoCreate.All;
            _.Events.TenancyStyle = tenancyStyle;

            _.Projections.Add(new QuestPatchTestProjection(), ProjectionLifecycle.Inline);
        });

        await theStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

        var aggregateId = Guid.NewGuid();
        var quest = new Quest
        {
            Id = aggregateId,
        };
        var questStarted = new QuestStarted
        {
            Id = aggregateId,
            Name = "New Quest",
        };

        theSession.Events.Append(aggregateId, quest, questStarted);
        await theSession.SaveChangesAsync();

        (await theSession.Events.FetchStreamStateAsync(aggregateId)).Version.ShouldBe(2);
    }

    #region sample_questpatchtestprojection

    public class QuestPatchTestProjection: IProjection
    {
        public Guid Id { get; set; }

        public string Name { get; set; }

        public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
        {
            var questEvents = events.Select(s => s.Data);

            foreach (var @event in questEvents)
            {
                if (@event is Quest quest)
                {
                    operations.Store(new QuestPatchTestProjection { Id = quest.Id });
                }
                else if (@event is QuestStarted started)
                {
                    operations.Patch<QuestPatchTestProjection>(started.Id).Set(x => x.Name, "New Name");
                }
            }
            return Task.CompletedTask;
        }
    }

    #endregion

    #region sample_patching_multiple_fields

    [Fact]
    public async Task able_to_chain_patch_operations()
    {
        var target = Target.Random(true);
        target.Number = 5;

        theSession.Store(target);
        await theSession.SaveChangesAsync();

        theSession.Patch<Target>(target.Id)
            .Set(x => x.Number, 10)
            .Increment(x => x.Number, 10);
        await theSession.SaveChangesAsync();

        using (var query = theStore.QuerySession())
        {
            (await query.LoadAsync<Target>(target.Id)).Number.ShouldBe(20);
        }
    }

    #endregion
}

internal static class EnumerableExtensions
{
    public static IEnumerable<T> ExceptFirst<T>(this IEnumerable<T> enumerable, T item)
    {
        var encountered = false;
        var expected = new List<T>();
        foreach (var val in enumerable)
        {
            if (!encountered && val.Equals(item))
            {
                encountered = true;
                continue;
            }
            expected.Add(val);
        }
        return expected;
    }
}

public class Quest
{
    public Guid Id { get; set; }
}

public class QuestStarted
{
    public string Name { get; set; }
    public Guid Id { get; set; }

    public override string ToString()
    {
        return $"Quest {Name} started";
    }

    protected bool Equals(QuestStarted other)
    {
        return Name == other.Name && Id.Equals(other.Id);
    }

    public override bool Equals(object obj)
    {
        if (ReferenceEquals(null, obj)) return false;
        if (ReferenceEquals(this, obj)) return true;
        if (obj.GetType() != this.GetType()) return false;
        return Equals((QuestStarted) obj);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Name, Id);
    }
}
