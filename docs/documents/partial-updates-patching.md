# Partial updates/patching

Partial update or patching JSON involves making changes to specific parts of a JSON document without replacing the entire document. This is particularly useful when you only need to modify certain fields or elements within a large JSON object, rather than rewriting the entire structure.

Marten's patching is built into the core library, using PostgreSQL PL/pgSQL functions and JSON operators.

Polecat and Fisher share this API. [Change Documents Without Loading Them: The Patching API in Marten, Polecat, and Fisher](https://jasperfx.net/news/patching-api-marten-polecat-fisher) compares the three and shows what each database does underneath.

## Patching API

Marten's Patching API is a mechanism to update persisted documents without having to first load the document into memory.
"Patching" can be much more efficient at runtime in some scenarios because you avoid the "deserialize from JSON, edit, serialize back to JSON" workflow.

The following are the supported operations:

- Set the value of a persisted field or property
- Add a new field or property with value
- Duplicate a field or property to one or more destinations
- Increment a numeric value by some increment (1 by default)
- Append an element to a child array, list, or collection at the end
- Insert an element into a child array, list, or collection at a given position
- Remove an element from a child array, list, or collection
- Rename a persisted field or property to a new name for structural document changes
- Delete a persisted field or property
- Patching multiple fields with the combination of the above operations using a fluent API, in one database call

To use patching, include `using Marten.Patching;`.

On `net11.0`, a patch path can't reach into a case of a C# union member, as in `Set(x => ((Card)x.Payment.Value).Last4, "2222")`.
Patch the whole union member instead. See [what Marten refuses for union members](/documents/querying/linq/unions#what-marten-refuses).

The patch operation can be configured to either execute against a single document by supplying its id, or with a _Where_ clause expression.
In all cases, the property or field being updated can be a deep accessor like `Target.Inner.Color`.

::: tip An empty patch is a no-op <Badge type="tip" text="10.5.1" />
`Patch<T>(id)` and `Patch<T>(filter)` queue their operation as soon as you call them. If you never add an action to
one, as in code that patches conditionally, `SaveChangesAsync()` leaves it out and saves everything else, and so
does the async daemon for a projection that does the same. Before 10.5.1 the whole save failed with "CommandText
property has not been initialized" ([#6361](https://github.com/JasperFx/marten/issues/6361)).
:::

## Patch by Where Expression

To apply a patch to all documents matching a given criteria, use the following syntax:

<!-- snippet: sample_patching_set_an_immediate_property_by_where_clause -->
<a id='snippet-sample_patching_set_an_immediate_property_by_where_clause'></a>
```cs
// Change every Target document where the Color is Blue
theSession.Patch<Target>(x => x.Color == Colors.Blue).Set(x => x.Number, 2);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L96-L99' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_set_an_immediate_property_by_where_clause' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Set a single Property/Field

The usage of `IDocumentSession.Patch().Set()` to change the value of a single persisted field is
shown below:

<!-- snippet: sample_patching_set_an_immediate_property_by_id -->
<a id='snippet-sample_patching_set_an_immediate_property_by_id'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L42-L62' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_set_an_immediate_property_by_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### A member with its own converter <Badge type="tip" text="10.8" />

By default, `Set()` writes the new value the way the serializer writes any value of that type. A JSON converter that is
declared on the member itself, such as `[JsonConverter(typeof(MyConverter))]` on a property, is left out. The stored JSON is
then different from what storing the whole document writes for that member, and if the converter can't read the
unconverted value back, loading the document fails afterwards. A converter registered on the serializer for the whole
type is a different case: it applies to `Set()` as it does to `Store()`.

To have `Set()` use the member's converter, turn on this store setting:

```cs
var store = DocumentStore.For(opts =>
{
    opts.Connection("some connection string");

    // Patch().Set(x => x.Member, value) writes the value with the member's own converter,
    // the same JSON as storing the whole document
    opts.Advanced.PatchSetUsesMemberConverters = true;
});
```

It works with both System.Text.Json and Newtonsoft.Json, for a member that `Set()` addresses with an expression such as
`Set(x => x.Total, value)` or `Set(x => x.Customer.Credit, value)`. Turn it on if your documents have members with a
converter of their own and you change them with `Set()`.

::: warning
If your code converts the value itself before it calls `Set()`, to make up for the converter being left out, stop doing
so when you turn the setting on. Otherwise the value is converted twice.
:::

The setting covers only `Set()` with an expression. These patch operations still write the value without the member's
converter, with the setting on or off:

- `Set()` with a member name rather than an expression
- `Append()`, `AppendIfNotExists()`, `Insert()`, `InsertIfNotExists()` and `Remove()` of an element, when the collection
  member declares a converter, or with Newtonsoft an item converter (`ItemConverterType`)
- `Increment()` of a number that the member's converter stores as something else, such as text

To change such a member, load the document, change it, and store it.

### Set a new Property/Field

To initialize a new property on existing documents:

<!-- snippet: sample_patching_initialise_a_new_property_by_expression -->
<a id='snippet-sample_patching_initialise_a_new_property_by_expression'></a>
```cs
const string where = "(data ->> 'UpdatedAt') is null";
(await theSession.QueryAsync<Target>(where)).Count.ShouldBe(3);
theSession.Patch<Target>(new WhereFragment(where)).Set("UpdatedAt", DateTime.UtcNow);
await theSession.SaveChangesAsync();

using (var query = theStore.QuerySession())
{
    (await query.QueryAsync<Target>(where)).Count.ShouldBe(0);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L70-L80' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_initialise_a_new_property_by_expression' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Duplicate an existing Property/Field

To copy an existing value to a new location:

<!-- snippet: sample_patching_duplicate_to_new_field -->
<a id='snippet-sample_patching_duplicate_to_new_field'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L118-L132' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_duplicate_to_new_field' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The same value can be copied to multiple new locations:

<!-- snippet: sample_patching_duplicate_to_multiple_new_fields -->
<a id='snippet-sample_patching_duplicate_to_multiple_new_fields'></a>
```cs
theSession.Patch<Target>(target.Id).Duplicate(t => t.String,
    t => t.StringField,
    t => t.Inner.String,
    t => t.Inner.AnotherString);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L144-L149' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_duplicate_to_multiple_new_fields' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The new locations need not exist in the persisted document, null or absent parents will be initialized

## Increment an Existing Value

To increment a persisted value in the persisted document, use this operation:

<!-- snippet: sample_patching_increment_for_int -->
<a id='snippet-sample_patching_increment_for_int'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L163-L180' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_increment_for_int' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

By default, the `Patch.Increment()` operation will add 1 to the existing value. You can optionally override the increment:

<!-- snippet: sample_patching_increment_for_int_with_explicit_increment -->
<a id='snippet-sample_patching_increment_for_int_with_explicit_increment'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L182-L201' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_increment_for_int_with_explicit_increment' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A patch can address a dictionary entry whose key contains a `.`, such as `x => x.NumberByKey["north.east"]`. Earlier
versions split such a key into two path segments, so the patch silently changed nothing
([#6438](https://github.com/JasperFx/marten/issues/6438)). `Duplicate()` cannot take such an entry as one of its
destinations, and refuses it with an exception.

## Append Element to a Child Collection

::: warning
Because the Patching API depends on comparisons to the underlying serialized JSON in the database, the `DateTime` or `DateTimeOffset` types will frequently miss on comparisons for timestamps because of insufficient precision.
:::

The `Patch.Append()` operation adds a new item to the end of a child collection:

<!-- snippet: sample_patching_append_complex_element -->
<a id='snippet-sample_patching_append_complex_element'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L203-L227' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_append_complex_element' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `Patch.AppendIfNotExists()` operation will treat the child collection as a set rather than a list and only append the element if it does not already exist within the collection

Marten can append either complex, value object values or primitives like numbers or strings.

### Insert an Element into a Child Collection

Instead of appending an item to the end of a child collection, the `Patch.Insert()` operation allows you
to insert a new item into a persisted collection at a given index -- with the default behavior (when no
index is specified) being insertion at the end of the child collection.

<!-- snippet: sample_patching_insert_first_complex_element -->
<a id='snippet-sample_patching_insert_first_complex_element'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L229-L253' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_insert_first_complex_element' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `Patch.InsertIfNotExists()` operation will only insert the element if the element at the designated index does not already exist.

### Appending or inserting into a missing collection <Badge type="tip" text="10.6" />

If the stored JSON doesn't have the collection member at all, or holds it as `null`, `Append()`, `AppendIfNotExists()`,
`Insert()` and `InsertIfNotExists()` create the collection with the one new element in it, and any index is ignored.
Before Marten 10.6 these operations left the member missing.

## Remove Element from a Child Collection

The `Patch.Remove()` operation removes the given item from a child collection:

<!-- snippet: sample_patching_remove_primitive_element -->
<a id='snippet-sample_patching_remove_primitive_element'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L279-L308' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_remove_primitive_element' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Removing complex items can also be accomplished, matching is performed on all fields:

<!-- snippet: sample_patching_remove_complex_element -->
<a id='snippet-sample_patching_remove_complex_element'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L348-L373' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_remove_complex_element' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

By default (`RemoveAction.RemoveFirst`), `Remove()` takes out only the first element equal to the given value, so
removing `2` from `[1, 2, 3, 2]` leaves `[1, 3, 2]`. Before Marten 10.6 the default removed every equal element.
<Badge type="warning" text="behavior change" />

To remove reoccurring values from a collection specify `RemoveAction.RemoveAll`:

<!-- snippet: sample_patching_remove_repeated_primitive_element -->
<a id='snippet-sample_patching_remove_repeated_primitive_element'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L310-L346' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_remove_repeated_primitive_element' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Removing by predicate <Badge type="tip" text="10.7" />

`Remove()` also takes a predicate to pick the elements to remove, and it honours `RemoveAction` the same way removing
by value does. With the default, `RemoveAction.RemoveFirst`, only the first element the predicate matches is removed;
`RemoveAction.RemoveAll` removes every element it matches:

<!-- snippet: sample_patching_remove_by_predicate_honours_the_remove_action -->
<a id='snippet-sample_patching_remove_by_predicate_honours_the_remove_action'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L445-L498' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_remove_by_predicate_honours_the_remove_action' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Before Marten 10.7 a predicate removed every element it matched whatever the `RemoveAction`, so
`Remove(x => x.Children, x => x.Number == 7)` took out every child numbered 7. Pass `RemoveAction.RemoveAll` to keep
that behavior. <Badge type="warning" text="behavior change" />

## Rename a Property/Field

In the case of changing the name of a property or field in your document type that's already persisted
in your Marten database, you have the option to apply a patch that will move the value from the
old name to the new name.

<!-- snippet: sample_patching_rename_deep_prop -->
<a id='snippet-sample_patching_rename_deep_prop'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L255-L277' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_rename_deep_prop' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Renaming can be used on nested values.

A `Rename` or `Duplicate` whose source member the stored document does not hold leaves that document
unchanged, so a patch by a where clause over documents of mixed age renames the member where it exists
and skips the rest. Earlier versions failed the whole `SaveChangesAsync()` with a
not-null violation on `data` ([#6437](https://github.com/JasperFx/marten/issues/6437)).

## Delete a Property/Field

The `Patch.Delete()` operation can be used to remove a persisted property or field without the need
to load, deserialize, edit and save all affected documents

To delete a redundant property no longer available on the class use the string overload:

<!-- snippet: sample_patching_delete_redundant_property -->
<a id='snippet-sample_patching_delete_redundant_property'></a>
```cs
theSession.Patch<Target>(target.Id).Delete("String");
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L719-L721' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_delete_redundant_property' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To delete a redundant property nested on a child class specify a location lambda:

<!-- snippet: sample_patching_delete_redundant_nested_property -->
<a id='snippet-sample_patching_delete_redundant_nested_property'></a>
```cs
theSession.Patch<Target>(target.Id).Delete("String", t => t.Inner);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L739-L741' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_delete_redundant_nested_property' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A current property may be erased simply with a lambda:

<!-- snippet: sample_patching_delete_existing_property -->
<a id='snippet-sample_patching_delete_existing_property'></a>
```cs
theSession.Patch<Target>(target.Id).Delete(t => t.Inner);
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L759-L761' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_delete_existing_property' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Many documents may be patched using a where expressions:

<!-- snippet: sample_patching_delete_property_from_many_documents -->
<a id='snippet-sample_patching_delete_property_from_many_documents'></a>
```cs
const string where = "(data ->> 'String') is not null";
(await theSession.QueryAsync<Target>(where)).Count.ShouldBe(15);
theSession.Patch<Target>(new WhereFragment(where)).Delete("String");
await theSession.SaveChangesAsync();

using (var query = theStore.QuerySession())
{
    (await query.QueryAsync<Target>(where)).Count(t => t.String != null).ShouldBe(0);
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L781-L791' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_delete_property_from_many_documents' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Multi-field patching/chaining patch operations

<!-- snippet: sample_patching_multiple_fields -->
<a id='snippet-sample_patching_multiple_fields'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/PatchingTests/Patching/patching_api.cs#L1049-L1071' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_patching_multiple_fields' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
