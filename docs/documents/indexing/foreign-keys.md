# Foreign Keys

Marten **is** built on top of a relational database, so why not take advantage of those abilities
where they still add value? In this case, Marten allows for a special kind of "Searchable" column
that also adds a foreign key constraint to enforce referential integrity between document types.

One of our sample document types in Marten is the `Issue` class that has
a couple properties that link to the id's of related `User` documents:

<!-- snippet: sample_issue -->
<a id='snippet-sample_issue'></a>
```cs
public class Issue
{
    public Issue()
    {
        Id = Guid.NewGuid();
    }

    public string[] Tags { get; set; }

    public Guid Id { get; set; }

    public string Title { get; set; }

    public int Number { get; set; }

    public Guid? AssigneeId { get; set; }

    public Guid? ReporterId { get; set; }

    public Guid? BugId { get; set; }
    public string Status { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Documents/Issue.cs#L5-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_issue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If I want to enforce referential integrity between the `Issue` document and the `User` documents,
I can use this syntax shown below to configure Marten:

<!-- snippet: sample_configure-foreign-key -->
<a id='snippet-sample_configure-foreign-key'></a>
```cs
var store = DocumentStore
    .For(_ =>
    {
        _.Connection("some database connection");

        // In the following line of code, I'm setting
        // up a foreign key relationship to the User document
        _.Schema.For<Issue>().ForeignKey<User>(x => x.AssigneeId);
    });
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/ForeignKeyExamples.cs#L11-L21' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configure-foreign-key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With the configuration above, Marten will make an `assignee_id` field in the database table and build a
foreign key constraint to the `User` document like so:

```sql
ALTER TABLE public.mt_doc_issue
ADD CONSTRAINT mt_doc_issue_assignee_id_fkey FOREIGN KEY (assignee_id)
REFERENCES public.mt_doc_user (id);

CREATE INDEX mt_doc_issue_idx_assignee_id ON public.mt_doc_issue ("assignee_id");
```

And some other things you probably want to know about how this works internally:

Marten is smart enough to order the "upsert" operations to make the dependent documents be updated last.
In the `Issue` referencing `User` example above, this means that if you create a new `User` and a new
`Issue` in the same session, when you call `IDocumentSession.SaveChangesAsync()`, Marten will know
to save the new user first so that the issue will not fail with referential integrity violations.

A foreign key to a sub-class of a [document hierarchy](/documents/hierarchies) references the table of the
hierarchy, where that sub-class's documents are stored, because a sub-class has no table of its own. The
constraint therefore checks that the id belongs to some document of the hierarchy, not to that sub-class in
particular. Earlier versions created an empty table for the sub-class and keyed the constraint to it
([#6448](https://github.com/JasperFx/marten/issues/6448)).

## Foreign Keys to non-Marten tables

Marten can also create a foreign key to tables that are not managed by Marten. Continuing the our sample
of `Issue`, we can create a foreign key from our `Issue` to our external bug tracking system:

<!-- snippet: sample_configure-external-foreign-key -->
<a id='snippet-sample_configure-external-foreign-key'></a>
```cs
var store = DocumentStore
    .For(_ =>
    {
        _.Connection("some database connection");

        // Here we create a foreign key to table that is not
        // created or managed by marten
        _.Schema.For<Issue>().ForeignKey(i => i.BugId, "bugtracker", "bugs", "id");
    });
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/ForeignKeyExamples.cs#L29-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configure-external-foreign-key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With the configuration above, Marten will generate a foreign key constraint from the `Issue` to a table in the
`bugtracker` schema called `bugs` on the `id` column.  The constraint would be defined as:

```sql
ALTER TABLE public.mt_doc_issue
ADD CONSTRAINT mt_doc_issue_bug_id_fkey FOREIGN KEY (bug_id)
REFERENCES bugtracker.bugs (id);
```

## Cascading deletes

Marten can also cascade deletes on the foreign keys that it creates.  The `DocumentForeignKey` has a
`DeleteAction` property (of type `CascadeAction`) that indicates whether the foreign key should enable cascading deletes.  One way
to enable this is to use a configuration function like:

<!-- snippet: sample_cascade_deletes_with_config_func -->
<a id='snippet-sample_cascade_deletes_with_config_func'></a>
```cs
var store = DocumentStore
    .For(_ =>
    {
        _.Connection("some database connection");

        _.Schema.For<Issue>().ForeignKey<User>(x => x.AssigneeId, fkd => fkd.DeleteAction = CascadeAction.Cascade);
    });
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/Marten.Testing/Examples/ForeignKeyExamples.cs#L44-L52' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_cascade_deletes_with_config_func' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Actions on Update {#actions-on-update}

`UpdateAction` sets what happens when the referenced key changes. Both actions also accept the other PostgreSQL
choices, such as `SetNull`:

<!-- snippet: sample_foreign_key_update_action -->
<a id='snippet-sample_foreign_key_update_action'></a>
```cs
opts.Schema.For<Issue>().ForeignKey<User>(x => x.AssigneeId, fk =>
{
    fk.DeleteAction = CascadeAction.SetNull;
    fk.UpdateAction = CascadeAction.Cascade;
});
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/Indexes/index_option_samples.cs#L78-L86' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_foreign_key_update_action' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Configuring with Attributes

You can optionally configure properties or fields as foreign key relationships with the `[ForeignKey]` attribute:

<!-- snippet: sample_issue-with-fk-attribute -->
<a id='snippet-sample_issue-with-fk-attribute'></a>
```cs
public class Issue
{
    public Issue()
    {
        Id = Guid.NewGuid();
    }

    public Guid Id { get; set; }

    [ForeignKey(typeof(User))]
    public Guid UserId { get; set; }

    public Guid? OtherUserId { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/marten/blob/master/src/DocumentDbTests/ForeignKeys/configuring_foreign_key_fields.cs#L140-L156' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_issue-with-fk-attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Declaring the same foreign key more than once

Declaring an identical foreign key twice, for example with the `[ForeignKey]` attribute and again with `ForeignKey<T>()` in a
`MartenRegistry`, adds only one constraint. If the second declaration has the same name but different settings, such as another
`DeleteAction` or another referenced document type, Marten throws an `InvalidOperationException` when the document type is
configured. Declare the foreign key once with all of its settings, or give a genuinely second foreign key its own `Name`.
