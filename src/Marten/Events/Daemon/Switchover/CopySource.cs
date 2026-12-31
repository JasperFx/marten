#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Switchovers;
using JasperFx.Events.Subscriptions;
using Marten.Events.Projections;
using Marten.Schema;

namespace Marten.Events.Daemon.Switchover;

/// <summary>
///     marten#6519: a registered projection, seen as something that can have a second set of tables. What can't is said here,
///     before anything asks the database.
/// </summary>
internal sealed record CopySource(SwitchoverGroup Group, IReadOnlyList<DocumentMapping> Mappings)
{
    /// <returns>Null when the projection isn't registered. With problems in the findings there is no copy of it either.</returns>
    public static CopySource? Find(DocumentStore store, string projectionName, uint version, SwitchFindings findings)
    {
        var options = store.Options;
        var source = options.Projections.All.FirstOrDefault(x => x.Name == projectionName && x.Version == version);
        if (source == null)
        {
            findings.Refuse(ProjectionCopyCodes.UnknownProjection,
                $"This application has no projection {projectionName} in version {version}.");
            return null;
        }

        void unsupported(string? member, string message) => findings.Refuse(
            new SwitchProblem(ProjectionCopyCodes.UnsupportedProjection, message) { Member = member });

        if (source.Lifecycle != ProjectionLifecycle.Async)
        {
            unsupported(null, $"Projection {projectionName} is not asynchronous. Only the async daemon can build a copy.");
        }

        var composite = source as CompositeProjection;
        if (composite is { LeavesUnchangedMembersAlone: true })
        {
            unsupported(null, $"The composite projection {projectionName} has KeepUnchangedMembers turned on, and a switchover always builds every member. If that is all right, turn KeepUnchangedMembers off for this deployment and start the switchover again. Turn it on again after the switch.");
        }

        IReadOnlyList<IProjectionSource<IDocumentOperations, IQuerySession>> writers = composite == null ? [source] : composite.AllProjections();
        var mappings = new List<DocumentMapping>();
        var writtenBy = new Dictionary<Type, string>();

        foreach (var writer in writers)
        {
            var member = composite == null ? null : writer.Name;
            var described = member == null ? $"Projection {writer.Name}" : $"The member {member} of {projectionName}";

            if (writer.Name.Contains(':'))
            {
                unsupported(member, $"{described} has a colon in its name, so its rows in the progression table can't be told from others.");
            }

            var documents = writer.PublishedTypes().Distinct().ToList();
            if (writer is CompositeProjection<IDocumentOperations, IQuerySession>)
            {
                unsupported(member, $"{described} is a composite projection itself, which a switchover doesn't support yet. Rebuild {projectionName} the normal way, or add the projections of {writer.Name} directly to {projectionName}, which takes one normal rebuild.");
                continue;
            }

            if (writer is not IAggregateProjection aggregate
                || writer.Type is not (SubscriptionType.SingleStreamProjection or SubscriptionType.MultiStreamProjection)
                || documents.Count != 1 || documents[0] != aggregate.AggregateType)
            {
                unsupported(member, $"{described} is not an aggregation with one document type. A copy needs a single stream or a multi stream projection.");
                continue;
            }

            var document = documents[0];
            if (options.CustomProjectionStorageProviders.ContainsKey(document))
            {
                unsupported(member, $"{described} stores {document.FullNameInCode()} outside of Marten's document tables.");
                continue;
            }

            if (options.Storage.FindMapping(document) is not DocumentMapping mapping)
            {
                unsupported(member, $"{described} stores {document.FullNameInCode()} in the table of another document type.");
                continue;
            }

            if (!writtenBy.TryAdd(document, writer.Name))
            {
                findings.Refuse(new SwitchProblem("shared-document",
                    $"{document.FullNameInCode()} is written by two members of {projectionName}, {writtenBy[document]} and {writer.Name}.") { Member = member });
                continue;
            }

            mappings.Add(mapping);
            ownSessions(store, writer, member, described, findings);
        }

        foreach (var other in options.Projections.All.Where(x => !ReferenceEquals(x, source) && x.Lifecycle != ProjectionLifecycle.Live))
        {
            foreach (var document in other.PublishedTypes().Distinct().Where(writtenBy.ContainsKey))
            {
                findings.Refuse(new SwitchProblem("shared-document",
                    $"{document.FullNameInCode()} is also written by {other.Name}, which would lose its documents in a switch.")
                {
                    Member = composite == null ? null : writtenBy[document]
                });
            }
        }

        var tables = mappings.Select(SwitchoverTable.For).ToList();
        foreach (var same in tables.GroupBy(x => x.Name).Where(x => x.Count() > 1))
        {
            unsupported(null, $"Projection {projectionName} writes to several tables with the name {same.Key}: {string.Join(", ", same)}.");
        }

        var members = new List<SwitchoverMember> { new(source.Name, source.Version) };
        if (composite != null) members.AddRange(writers.Select(x => new SwitchoverMember(x.Name, x.Version)));

        return new CopySource(new SwitchoverGroup(source.Name, source.Version, members, tables), mappings);
    }

    /// <summary>
    ///     A projection that keeps this store, or a session of it, reads the live tables while its copy is built. For a
    ///     document of the same projection those are at another position. Only the declared types of constructor parameters
    ///     and fields are looked at: what a factory or a service of the application hides can't be seen.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Looks at the constructors and fields of registered projection types. One that was trimmed away isn't used either.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Looks at the constructors and fields of registered projection types. One that was trimmed away isn't used either.")]
    private static void ownSessions(DocumentStore store, ISubscriptionSource writer, string? member, string described, SwitchFindings findings)
    {
        var type = writer.ImplementationType;
        if (store.Options.Projections.Switchover.MayUseOwnSessions(type)) return;

        const BindingFlags own = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var found = new List<string>();

        // Up to the base classes of Marten and JasperFx, which know what they do
        for (var current = type; current != null && current.Assembly != typeof(CopySource).Assembly && current.Assembly != typeof(ShardName).Assembly; current = current.BaseType)
        {
            found.AddRange(current.GetConstructors(own).SelectMany(x => x.GetParameters()).Select(x => x.ParameterType)
                .Concat(current.GetFields(own).Select(x => x.FieldType))
                .Where(x => leadsTo(store, x)).Select(x => x.Name));
        }

        if (found.Count == 0) return;

        findings.Refuse(new SwitchProblem(ProjectionCopyCodes.OwnSessions,
            $"{described} ({type.FullNameInCode()}) is given {string.Join(" and ", found.Distinct())} of this event store. What it reads through that comes from the live tables, also while its copy is built. " +
            $"Use the session that the projection is given instead. If it never reads a document of this projection that way, say so with opts.Projections.Switchover.AllowOwnSessions<{type.NameInCode()}>().")
        {
            Member = member
        });
    }

    // IDocumentStore and the sessions are the main store's in the container. A store that was registered with an interface
    // of its own is asked for by that interface
    private static bool leadsTo(DocumentStore store, Type type)
    {
        if (store.GetType() == typeof(DocumentStore))
        {
            return type == typeof(IDocumentStore) || type == typeof(DocumentStore) || type.IsAssignableTo(typeof(IQuerySession));
        }

        return type.IsInterface && type != typeof(IDocumentStore) && type.IsAssignableTo(typeof(IDocumentStore)) && type.IsInstanceOfType(store);
    }
}
