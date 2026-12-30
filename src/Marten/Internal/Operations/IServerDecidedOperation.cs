#nullable enable
namespace Marten.Internal.Operations;

/// <summary>
///     An operation that reads an answer, but can leave the decision to refuse the save to PostgreSQL: its SQL
///     raises an error instead of returning something <c>PostprocessAsync</c> has to look at.
/// </summary>
/// <remarks>
///     A save made only of such operations has nothing left to decide once its batch is sent, so the
///     <c>COMMIT</c> can travel with it. See <see cref="Marten.Internal.Sessions.CommitWithBatch" />.
/// </remarks>
internal interface IServerDecidedOperation
{
    /// <summary>
    ///     Whether this particular operation can leave every refusal to PostgreSQL. When this is true,
    ///     <c>PostprocessAsync</c> must neither throw nor add an exception after <see cref="DecideOnServer" />.
    /// </summary>
    bool CanDecideOnServer { get; }

    /// <summary>
    ///     Called before the operation writes its SQL, when the whole save is decided by PostgreSQL.
    /// </summary>
    void DecideOnServer();
}
