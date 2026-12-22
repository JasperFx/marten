using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using Marten.Events;
using Npgsql;
using Weasel.Core;
using Weasel.Postgresql;
using Xunit;

namespace Marten.Testing.Harness
{
    /// <summary>
    /// The four common configurations of the shared integration stores: stream identity
    /// (Guid or string) by enum storage (integer or string). See #6364.
    /// </summary>
    public enum StorePermutation
    {
        /// <summary>
        /// Guid streams, integer enums: the default store, in the <c>public</c> schema
        /// </summary>
        GuidStreamIntEnum,

        /// <summary>
        /// Guid streams, enums stored as strings, in the <c>enum_strings</c> schema
        /// </summary>
        GuidStreamStringEnum,

        /// <summary>
        /// String streams, integer enums, in the <c>string_events</c> schema
        /// </summary>
        StringStreamIntEnum,

        /// <summary>
        /// String streams, enums stored as strings, in the <c>string_events_enum_strings</c> schema
        /// </summary>
        StringStreamStringEnum
    }

    public static class StorePermutationExtensions
    {
        public static StreamIdentity StreamIdentity(this StorePermutation permutation) =>
            permutation is StorePermutation.StringStreamIntEnum or StorePermutation.StringStreamStringEnum
                ? JasperFx.Events.StreamIdentity.AsString
                : JasperFx.Events.StreamIdentity.AsGuid;

        public static EnumStorage EnumStorage(this StorePermutation permutation) =>
            permutation is StorePermutation.GuidStreamStringEnum or StorePermutation.StringStreamStringEnum
                ? Weasel.Core.EnumStorage.AsString
                : Weasel.Core.EnumStorage.AsInteger;

        public static StorePermutation ToPermutation(this StreamIdentity identity,
            EnumStorage enumStorage = Weasel.Core.EnumStorage.AsInteger) =>
            (identity, enumStorage) switch
            {
                (JasperFx.Events.StreamIdentity.AsString, Weasel.Core.EnumStorage.AsString) => StorePermutation.StringStreamStringEnum,
                (JasperFx.Events.StreamIdentity.AsString, _) => StorePermutation.StringStreamIntEnum,
                (_, Weasel.Core.EnumStorage.AsString) => StorePermutation.GuidStreamStringEnum,
                _ => StorePermutation.GuidStreamIntEnum
            };
    }

    /// <summary>
    /// Which axis a <see cref="StorePermutationsAttribute"/> theory varies
    /// </summary>
    public enum StorePermutationAxis
    {
        /// <summary>
        /// All four permutations
        /// </summary>
        Both,

        /// <summary>
        /// Guid and string streams, with integer enums
        /// </summary>
        StreamIdentity,

        /// <summary>
        /// Integer and string enums, with Guid streams
        /// </summary>
        EnumStorage
    }

    public class AllStorePermutations: IEnumerable<object[]>
    {
        public IEnumerator<object[]> GetEnumerator() =>
            Enum.GetValues<StorePermutation>().Select(x => new object[] { x }).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public class StreamIdentityStorePermutations: IEnumerable<object[]>
    {
        public IEnumerator<object[]> GetEnumerator()
        {
            yield return [StorePermutation.GuidStreamIntEnum];
            yield return [StorePermutation.StringStreamIntEnum];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public class EnumStorageStorePermutations: IEnumerable<object[]>
    {
        public IEnumerator<object[]> GetEnumerator()
        {
            yield return [StorePermutation.GuidStreamIntEnum];
            yield return [StorePermutation.GuidStreamStringEnum];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>
    /// Theory data source, like <see cref="SessionTypesAttribute"/>, that runs a test once per
    /// pre-built store permutation. The test takes a <see cref="StorePermutation"/> argument and
    /// calls <c>await UsePermutation(permutation)</c> on its first line. Theory data carries the
    /// key, never the store, because xUnit serializes theory data and never disposes it.
    /// </summary>
    public class StorePermutationsAttribute: ClassDataAttribute
    {
        public StorePermutationsAttribute(StorePermutationAxis axis = StorePermutationAxis.Both): base(axis switch
        {
            StorePermutationAxis.StreamIdentity => typeof(StreamIdentityStorePermutations),
            StorePermutationAxis.EnumStorage => typeof(EnumStorageStorePermutations),
            _ => typeof(AllStorePermutations)
        })
        {
        }
    }

    /// <summary>
    /// The collection fixture behind <see cref="IntegrationContext"/>: one lazily built store per
    /// <see cref="StorePermutation"/>, shared by every <see cref="IntegrationContext"/> class in the
    /// test assembly (#6364).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The Guid / integer-enum store is today's default store in the <c>public</c> schema. It is
    /// built when the fixture starts and cleaned once with <c>CompletelyRemoveAllAsync</c>. The
    /// other three are built on first use, after their schema is dropped, so a test process that
    /// never asks for one pays nothing for it. Schema names are fixed rather than suffixed with a
    /// process id: each Bobcat lane has a database of its own, and a fixed name is reclaimed by the
    /// next run's drop instead of leaking.
    /// </para>
    /// <para>
    /// The string-enum stores keep the harness default serializer and change only its enum
    /// storage. <c>DEFAULT_SERIALIZER</c> reaches the default serializer only in the projects with a
    /// <c>TestSetup</c> module initializer (DaemonTests, DocumentDbTests, LinqTests and Marten.Testing);
    /// every other project is on System.Text.Json whatever the environment says.
    /// </para>
    /// <para>
    /// A test project adds registrations to every store it builds by implementing
    /// <see cref="configureProjectRegistrations"/> in a partial class of its own, e.g.
    /// <c>Harness/DefaultStoreFixture.Registrations.cs</c>. Register only what is safe for every
    /// test in that project: document types, indexes and event types local to the tests that need
    /// them. Never a type policy on a shared type such as <c>User</c> or <c>Target</c>, an inline
    /// projection, an upcaster or anything that changes a store-wide setting.
    /// </para>
    /// </remarks>
    public partial class DefaultStoreFixture: IAsyncLifetime
    {
        private readonly ConcurrentDictionary<StorePermutation, Lazy<DocumentStore>> _stores = new();

        public static string SchemaFor(StorePermutation permutation) => permutation switch
        {
            StorePermutation.GuidStreamIntEnum => "public",
            StorePermutation.GuidStreamStringEnum => "enum_strings",
            StorePermutation.StringStreamIntEnum => "string_events",
            StorePermutation.StringStreamStringEnum => "string_events_enum_strings",
            _ => throw new ArgumentOutOfRangeException(nameof(permutation), permutation, null)
        };

        /// <summary>
        /// The pre-built store for one permutation, built on first use
        /// </summary>
        public DocumentStore StoreFor(StorePermutation permutation) =>
            _stores.GetOrAdd(permutation, p => new Lazy<DocumentStore>(() => build(p))).Value;

        /// <summary>
        /// The default store: Guid streams, integer enums, the <c>public</c> schema
        /// </summary>
        public DocumentStore Store => StoreFor(StorePermutation.GuidStreamIntEnum);

        public bool IsBuilt(StorePermutation permutation) =>
            _stores.TryGetValue(permutation, out var lazy) && lazy.IsValueCreated;

        private static DocumentStore build(StorePermutation permutation)
        {
            var schemaName = SchemaFor(permutation);

            var store = DocumentStore.For(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.AutoCreateSchemaObjects = AutoCreate.All;

                if (permutation != StorePermutation.GuidStreamIntEnum)
                {
                    opts.DatabaseSchemaName = schemaName;
                }

                if (permutation.StreamIdentity() == StreamIdentity.AsString)
                {
                    opts.Events.StreamIdentity = StreamIdentity.AsString;
                }

                if (permutation.EnumStorage() == EnumStorage.AsString)
                {
                    useStringEnumsOnTheDefaultSerializer(opts);
                }

                configureProjectRegistrations(opts, permutation);
            });

            // The default store is cleaned once in InitializeAsync. The others start from an empty
            // schema, as the string_events store always has. Schema objects are created lazily, so
            // dropping after construction is safe.
            if (permutation != StorePermutation.GuidStreamIntEnum)
            {
                using var conn = new NpgsqlConnection(ConnectionSource.ConnectionString);
                conn.Open();
                conn.CreateCommand($"drop schema if exists {schemaName} cascade").ExecuteNonQuery();
            }

            return store;
        }

        /// <summary>
        /// Enum storage is a property of the serializer. Keep whichever serializer type is the
        /// harness default here, and change nothing about it but its enum storage. Both Marten
        /// serializers rebuild their enum converters in the setter.
        /// </summary>
        private static void useStringEnumsOnTheDefaultSerializer(StoreOptions opts)
        {
            var serializer = opts.Serializer();
            var property = serializer.GetType().GetProperty(nameof(ISerializer.EnumStorage));
            if (property?.SetMethod == null)
            {
                throw new InvalidOperationException(
                    $"Cannot set EnumStorage on the default serializer {serializer.GetType().FullName}");
            }

            property.SetValue(serializer, EnumStorage.AsString);

            if (opts.EnumStorage != EnumStorage.AsString)
            {
                throw new InvalidOperationException("The string-enum store did not take EnumStorage.AsString");
            }
        }

        /// <summary>
        /// Per-project hook for additive registrations (category B in #6366). Implement it in a
        /// partial class in the test project. It runs for every permutation, after the permutation
        /// is applied, so registrations that depend on stream identity can check
        /// <paramref name="permutation"/>.
        /// </summary>
        static partial void configureProjectRegistrations(StoreOptions opts, StorePermutation permutation);

        public ValueTask InitializeAsync()
        {
            // Do this exactly once and no more.
            return new ValueTask(Store.Advanced.Clean.CompletelyRemoveAllAsync());
        }

        public ValueTask DisposeAsync()
        {
            foreach (var lazy in _stores.Values.Where(x => x.IsValueCreated))
            {
                lazy.Value.Dispose();
            }

            return default;
        }
    }
}
