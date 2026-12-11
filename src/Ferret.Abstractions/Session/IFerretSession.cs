using System.Data.Common;
using Ferret.Abstractions.Hydration;
using Ferret.Abstractions.Sql;

namespace Ferret.Abstractions.Session;

public interface IFerretSession : IAsyncDisposable
{
    ISqlDialect Dialect { get; }
    IEntityHydrator Hydrator { get; }

    Task<DbConnection> OpenConnectionAsync(CancellationToken ct);

    /// <summary>
    /// The caller's open transaction on the connection, or <c>null</c>. Every Ferret command
    /// runs inside it, so it sees the caller's <c>SET LOCAL</c> settings and uncommitted writes.
    /// </summary>
    DbTransaction? CurrentTransaction => null;
}
