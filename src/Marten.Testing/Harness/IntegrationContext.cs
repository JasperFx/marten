using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Marten.Events;
using Marten.Internal.CodeGeneration;
using Microsoft.FSharp.Core;
using Weasel.Core;
using Weasel.Postgresql;
using Xunit;

namespace Marten.Testing.Harness
{
    public class SessionTypes: IEnumerable<object[]>
    {
        public IEnumerator<object[]> GetEnumerator()
        {
            yield return new object[] { DocumentTracking.None };
            yield return new object[] { DocumentTracking.IdentityOnly };
            yield return new object[] { DocumentTracking.DirtyTracking };
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    /// <summary>
    /// Use to build a theory test using a separate session with each kind of document tracking
    /// </summary>
    public class SessionTypesAttribute: ClassDataAttribute
    {
        public SessionTypesAttribute(): base(typeof(SessionTypes))
        {
        }
    }

    [CollectionDefinition("integration")]
    public class IntegrationCollection: ICollectionFixture<DefaultStoreFixture>
    {
    }

    [Collection("integration")]
    public class IntegrationContext: IDisposable, IAsyncLifetime
    {
        private readonly DefaultStoreFixture _fixture;
        private DocumentStore _store;
        private IDocumentSession _session;
        protected readonly DisposableTracker Disposables = new();


        public IntegrationContext(DefaultStoreFixture fixture)
        {
            _fixture = fixture;
        }

        /// <summary>
        /// Build a unique document store with the same configuration as the basic,
        /// Guid-identified store from IntegrationContext
        /// </summary>
        /// <returns></returns>
        protected IDocumentStore SeparateStore()
        {
            return DocumentStore.For(opts =>
            {
                opts.Connection(ConnectionSource.ConnectionString);
                opts.AutoCreateSchemaObjects = AutoCreate.All;
            });
        }

        /// <summary>
        /// The pre-built store permutation every test in this class uses, unless a test picks
        /// another with <see cref="UsePermutation"/>. Override it for a class that needs string
        /// streams or string enums: <see cref="ClearedBeforeEachTest"/> then clears that store.
        /// </summary>
        protected virtual StorePermutation Permutation => StorePermutation.GuidStreamIntEnum;

        /// <summary>
        /// Switch this test to another of the pre-built stores, reusing it rather than building
        /// one. Any session opened against the previous store is disposed, and the types in
        /// <see cref="ClearedBeforeEachTest"/> are cleared again, in the newly selected store.
        /// Use it on the first line of a <see cref="StorePermutationsAttribute"/> theory.
        /// </summary>
        protected async Task UsePermutation(StorePermutation permutation)
        {
            selectStore(_fixture.StoreFor(permutation));
            await clearDocumentTypes();
        }

        /// <summary>
        /// Switch the DocumentStore between stream identity styles, but reuse
        /// the underlying document store. Switching to string streams also deletes every event
        /// in the string-stream store, as it always has.
        /// </summary>
        /// <param name="identity"></param>
        internal void UseStreamIdentity(StreamIdentity identity)
        {
            UsePermutation(identity.ToPermutation()).GetAwaiter().GetResult();

            if (identity == StreamIdentity.AsString)
            {
                _store.Advanced.Clean.DeleteAllEventDataAsync().GetAwaiter().GetResult();
            }
        }

        private void selectStore(DocumentStore store)
        {
            if (_session != null)
            {
                _session.Dispose();
                Disposables.Remove(_session);
                _session = null;
            }

            _store = store;
        }


        /// <summary>
        /// Customize the store configuration for one off tests.
        /// The return value is the database schema
        /// </summary>
        /// <param name="configure"></param>
        /// <returns></returns>
        protected string StoreOptions(Action<StoreOptions> configure)
        {
            if (_session != null)
            {
                _session.Dispose();
                Disposables.Remove(_session);
                _session = null;
            }


            var options = new StoreOptions();
            options.Connection(ConnectionSource.ConnectionString);

            // Can be overridden
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.NameDataLength = 100;
            options.DatabaseSchemaName = GetType().Name.Sanitize();

            options.DisableNpgsqlLogging = true;

            configure(options);

            _store = new DocumentStore(options);
            Disposables.Add(_store);

            return options.DatabaseSchemaName;
        }

        protected DocumentStore theStore
        {
            get
            {
                return _store ??= _fixture.StoreFor(Permutation);
            }
        }

        protected IDocumentSession theSession
        {
            get
            {
                if (_session == null)
                {
                    _session = theStore.LightweightSession();
                    Disposables.Add(_session);
                }

                return _session;
            }
        }

        protected IDocumentSession OpenSession(DocumentTracking tracking) =>
            tracking switch
            {
                DocumentTracking.None => theStore.LightweightSession(),
                DocumentTracking.IdentityOnly => theStore.IdentitySession(),
                DocumentTracking.DirtyTracking => theStore.DirtyTrackedSession(),
                _ => throw new ArgumentOutOfRangeException(nameof(tracking), tracking, null)
            };

        protected async Task AppendEvent(Guid streamId, params object[] events)
        {
            theSession.Events.Append(streamId, events);
            await theSession.SaveChangesAsync();
        }

        public virtual void Dispose()
        {
            // Skips nulls, disposes each item once, and reports failures after the rest. See #5976
            Disposables.DisposeAll();
        }

        public async ValueTask InitializeAsync()
        {
            await clearDocumentTypes();

            await fixtureSetup();
        }

        private async Task clearDocumentTypes()
        {
            foreach (var documentType in ClearedBeforeEachTest)
            {
                await theStore.Advanced.Clean.DeleteDocumentsByTypeAsync(documentType);
            }
        }

        /// <summary>
        /// Document types to delete before each test in this class, from the store the test uses:
        /// the class's <see cref="Permutation"/>, and again after each <see cref="UsePermutation"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The store here is shared across the whole "integration" collection and is deliberately
        /// <em>not</em> cleared between tests -- doing that everywhere would cost more than it is
        /// worth. The consequence is that a test asserting on a global count or ordering, e.g.
        /// <c>Query&lt;Target&gt;().CountAsync()</c> with no filter, only passes while it happens to
        /// run before its siblings. Several tests were fixed for exactly that reason; see #5070.
        /// </para>
        /// <para>
        /// So opt in explicitly. Name only the types the assertions actually depend on rather than
        /// resetting everything:
        /// </para>
        /// <code>
        /// protected override IEnumerable&lt;Type&gt; ClearedBeforeEachTest => [typeof(Target)];
        /// </code>
        /// <para>
        /// Contexts deriving from <see cref="OneOffConfigurationsContext"/> (including
        /// <see cref="BugIntegrationContext"/>) build their store lazily from the test's own
        /// <c>StoreOptions(...)</c> call, so there is nothing to clear this early. Those clear
        /// inline, after configuring the store.
        /// </para>
        /// </remarks>
        protected virtual IEnumerable<Type> ClearedBeforeEachTest => [];

        protected virtual Task fixtureSetup()
        {
            return Task.CompletedTask;
        }

        public virtual ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }
}
