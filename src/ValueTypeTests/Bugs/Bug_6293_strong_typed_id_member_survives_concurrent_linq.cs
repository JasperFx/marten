#nullable enable
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using Marten;
using Marten.Linq.Members;
using Marten.Testing.Harness;
using Shouldly;
using Xunit;

namespace ValueTypeTests.Bugs;

public readonly record struct Bug6293Id(Guid Value);

public class Bug6293Doc
{
    public Bug6293Id Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

/// <summary>
///     https://github.com/JasperFx/marten/issues/6293. A document mapping was published before
///     <c>CompileAndValidate</c> swapped in its strong-typed id member, and that swap was a plain write that a
///     concurrent LINQ member lookup could overwrite. A query parsed in that window located the id through the
///     JSON body instead of the id column, and a lost swap made that permanent for the store.
/// </summary>
public class Bug_6293_strong_typed_id_member_survives_concurrent_linq
{
    private static string idQuerySql(IDocumentStore store, Bug6293Id id)
    {
        using var session = store.QuerySession();
        return session.Query<Bug6293Doc>().Where(x => x.Id == id).ToCommand().CommandText;
    }

    [Fact]
    public void id_queries_use_the_id_column_while_the_mapping_is_first_built()
    {
        var id = new Bug6293Id(Guid.NewGuid());

        // Each store builds the mapping afresh, on whichever thread gets there first. A query parsed against a
        // mapping published before its validation located the id through the JSON body.
        for (var attempt = 0; attempt < 100; attempt++)
        {
            using var store = DocumentStore.For(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.RegisterDocumentType<Bug6293Doc>();
            });

            var sql = new ConcurrentBag<string>();
            var idMembers = new ConcurrentBag<IQueryableMember>();
            var failures = new ConcurrentQueue<Exception>();

            using (var start = new Barrier(Environment.ProcessorCount))
            {
                var threads = Enumerable.Range(0, Environment.ProcessorCount).Select(i => new Thread(() =>
                {
                    start.SignalAndWait();
                    try
                    {
                        if (i % 2 == 0)
                        {
                            // What the LINQ parser does for x.Id, against the mapping MappingFor hands out, the
                            // way the cleaner, the sequence factory or the live aggregator get it: outside the
                            // lock that guards building document storage
                            var mapping = store.Options.Storage.MappingFor(typeof(Bug6293Doc));
                            idMembers.Add(mapping.QueryMembers.FindMember(mapping.IdMember));
                        }
                        else
                        {
                            sql.Add(idQuerySql(store, id));
                        }
                    }
                    catch (Exception e)
                    {
                        failures.Enqueue(e);
                    }
                })).ToArray();

                foreach (var thread in threads) thread.Start();
                foreach (var thread in threads) thread.Join();
            }

            failures.ShouldBeEmpty();
            idMembers.ShouldAllBe(x => x is IdMember, $"attempt {attempt}");
            sql.ShouldAllBe(x => x.Contains("d.id = "), $"attempt {attempt}");

            // And the id member the mapping keeps is still the strong-typed one
            var mapping = store.Options.Storage.MappingFor(typeof(Bug6293Doc));
            mapping.QueryMembers.FindMember(mapping.IdMember).ShouldBeAssignableTo<IdMember>();
            idQuerySql(store, id).ShouldContain("d.id = ");
        }
    }
}
