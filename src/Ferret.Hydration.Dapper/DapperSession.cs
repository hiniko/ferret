using System.Data.Common;
using Ferret.Abstractions;

namespace Ferret.Hydration.Dapper;

public sealed class DapperSession : IFerretSession
{
    private readonly Func<CancellationToken, Task<DbConnection>> _connectionFactory;
    private DbConnection? _connection;
    private readonly DbTransaction? _transaction;

    public DapperSession(Func<CancellationToken, Task<DbConnection>> connectionFactory, ISqlDialect dialect)
    {
        _connectionFactory = connectionFactory;
        Dialect = dialect;
        Hydrator = new DapperHydrator();
    }

    /// <summary>
    /// Runs every command on the caller's <paramref name="transaction"/> and connection. The
    /// caller owns both: disposing this session leaves them open.
    /// </summary>
    public DapperSession(DbTransaction transaction, ISqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = transaction.Connection
            ?? throw new ArgumentException("The transaction is already completed (it has no connection).", nameof(transaction));
        _transaction = transaction;
        _connectionFactory = _ => Task.FromResult(connection);
        Dialect = dialect;
        Hydrator = new DapperHydrator(transaction);
    }

    public DbTransaction? CurrentTransaction => _transaction;

    public ISqlDialect Dialect { get; }
    public IEntityHydrator Hydrator { get; }

    public async Task<DbConnection> OpenConnectionAsync(CancellationToken ct)
    {
        _connection ??= await _connectionFactory(ct);
        if (_connection.State != System.Data.ConnectionState.Open) await _connection.OpenAsync(ct);
        return _connection;
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null && _transaction is null) await _connection.DisposeAsync();
    }
}
