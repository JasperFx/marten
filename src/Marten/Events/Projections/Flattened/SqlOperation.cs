#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using Marten.Internal;
using Marten.Internal.Operations;
using Marten.Storage;
using Weasel.Postgresql;

namespace Marten.Events.Projections.Flattened;

/// <summary>
///     The statement of a flat table projection for one event
/// </summary>
/// <remarks>
///     #6521: an <c>INSERT</c>, <c>UPDATE</c> or <c>DELETE</c>, where it used to be a <c>select</c> of the upsert
///     function. It returns no result set, so it carries the marker that keeps the unit of work from reading one
///     for it. Without the marker, the operation after it reads the wrong result.
/// </remarks>
internal class SqlOperation: IStorageOperation, Weasel.Storage.NoDataReturnedCall
{
    private readonly FlatTableStatement _statement;
    private readonly IEvent _source;
    private readonly IParameterSetter<IEvent>[] _parameterSetters;

    public SqlOperation(FlatTableStatement statement, IEvent source, IParameterSetter<IEvent>[] parameterSetters)
    {
        _statement = statement;
        _source = source;
        _parameterSetters = parameterSetters;
    }

    public void ConfigureCommand(ICommandBuilder builder, IStorageSession session)
    {
        _statement.Write(builder, _source, _parameterSetters);
    }

    public Type DocumentType => typeof(StorageFeatures);

    public Task PostprocessAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    public OperationRole Role()
    {
        return OperationRole.Other;
    }
}
