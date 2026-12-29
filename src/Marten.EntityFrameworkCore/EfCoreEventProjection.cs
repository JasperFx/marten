using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections.Definitions;
using Marten.Events.Projections;
using Marten.Internal.Sessions;
using Marten.Storage;
using Microsoft.EntityFrameworkCore;

namespace Marten.EntityFrameworkCore;

/// <summary>
/// Base class for event projections that use both Marten document operations
/// and an EF Core DbContext. Both sets of writes are committed atomically
/// in the same database transaction.
/// </summary>
/// <typeparam name="TDbContext">The EF Core DbContext type to use</typeparam>
public abstract class EfCoreEventProjection<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TDbContext>: IProjection, IProjectionDefinitionSource
    where TDbContext : DbContext
{
    /// <summary>
    /// marten#6006: what this projection adds to its definition. <see cref="ProjectAsync" /> is handed every
    /// event, so the handled event types are not known from a signature, and the entities it writes are whatever
    /// the method does with the <typeparamref name="TDbContext" />. The definition names the DbContext type, and
    /// says whether the source generator saw the class.
    /// </summary>
    void IProjectionDefinitionSource.DescribeDefinition(ProjectionDefinitionBuilder builder)
    {
        builder.HandlesEveryEvent();
        builder.Set(DbContextDefinitionKey, DefinitionTypeNames.For(typeof(TDbContext)));
        builder.CodeOfProjection(GetType());
    }

    /// <summary>
    /// The component of a projection definition that names the DbContext type an EF Core projection writes
    /// through.
    /// </summary>
    internal const string DbContextDefinitionKey = "efcore.dbContext";

    /// <summary>
    /// Optional configuration for the DbContextOptionsBuilder.
    /// Override to customize EF Core options (e.g., model configuration).
    /// The Npgsql provider is already configured before this is called.
    /// </summary>
    protected virtual void ConfigureDbContext(DbContextOptionsBuilder<TDbContext> builder)
    {
    }

    public async Task ApplyAsync(IDocumentOperations operations,
        IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        // Ensure EF Core entity tables exist (e.g., after schema was dropped by Clean)
        await operations.Database.EnsureStorageExistsAsync(typeof(StorageFeatures), cancellation)
            .ConfigureAwait(false);

        // Create a DbContext with a connection object from Marten's database.
        // The actual connection will be swapped in during BeforeCommitAsync.
        var schemaName = (operations as QuerySession)?.Options.DatabaseSchemaName;
        var (dbContext, initialConnection) = operations.Database.Create<TDbContext>(ConfigureDbContext, schemaName);
        var ops = new EfCoreOperations<TDbContext>(operations, dbContext);

        foreach (var @event in events)
        {
            await ProjectAsync(@event, ops.DbContext, ops.Marten, cancellation).ConfigureAwait(false);
        }

        if (operations is ITransactionParticipantRegistrar registrar)
        {
            registrar.AddTransactionParticipant(
                new DbContextTransactionParticipant<TDbContext>(dbContext, initialConnection, schemaName));
        }
    }

    /// <summary>
    /// Override to handle each event. Use <c>operations.DbContext</c> for EF Core writes
    /// and <c>operations.Marten</c> for Marten document writes.
    /// </summary>
    protected abstract Task ProjectAsync(IEvent @event,
        TDbContext dbContext,
        IDocumentOperations operations, CancellationToken token);
}
