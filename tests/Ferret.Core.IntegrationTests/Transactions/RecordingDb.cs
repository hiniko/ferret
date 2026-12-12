using System.Data;
using System.Data.Common;
using Ferret.Abstractions;

namespace Ferret.Core.IntegrationTests.Transactions.Recording;

// Recording decorators: capture DbCommand/DbBatch.Transaction at execution time. The connection
// wrapper is deliberately named NpgsqlConnection: Dapper keys its native-array parameter support
// on that type name, and without it expands the ANY(@p) list the hydrator sends. The namespace is
// `…Transactions.Recording` so no file sees it next to `Npgsql.NpgsqlConnection` (CS0104); import
// members by alias.

internal sealed class RecordingSession(IFerretSession inner) : IFerretSession
{
    public List<DbTransaction?> Executions { get; } = [];
    public ISqlDialect Dialect => inner.Dialect;
    public IEntityHydrator Hydrator => inner.Hydrator;
    public DbTransaction? CurrentTransaction => inner.CurrentTransaction;
    public async Task<DbConnection> OpenConnectionAsync(CancellationToken ct) =>
        new NpgsqlConnection(await inner.OpenConnectionAsync(ct), Executions);
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

internal sealed class NpgsqlConnection(DbConnection inner, List<DbTransaction?> log) : DbConnection
{
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string ConnectionString { get => inner.ConnectionString; set => inner.ConnectionString = value!; }
    public override string Database => inner.Database;
    public override string DataSource => inner.DataSource;
    public override string ServerVersion => inner.ServerVersion;
    public override ConnectionState State => inner.State;
    public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
    public override void Close() => inner.Close();
    public override void Open() => inner.Open();
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => inner.BeginTransaction(isolationLevel);
    protected override DbCommand CreateDbCommand() => new RecordingCommand(inner.CreateCommand(), this, log);
    public override bool CanCreateBatch => inner.CanCreateBatch;
    protected override DbBatch CreateDbBatch() => new RecordingBatch(inner.CreateBatch(), this, log);
}

internal sealed class RecordingCommand(DbCommand inner, DbConnection connection, List<DbTransaction?> log) : DbCommand
{
    #pragma warning disable CS8765
    public override string CommandText { get => inner.CommandText; set => inner.CommandText = value; }
    #pragma warning restore CS8765
    public override int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }
    public override CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }
    public override bool DesignTimeVisible { get => inner.DesignTimeVisible; set => inner.DesignTimeVisible = value; }
    public override UpdateRowSource UpdatedRowSource { get => inner.UpdatedRowSource; set => inner.UpdatedRowSource = value; }
    protected override DbConnection? DbConnection { get => connection; set { } }
    protected override DbParameterCollection DbParameterCollection => inner.Parameters;
    protected override DbTransaction? DbTransaction { get => inner.Transaction; set => inner.Transaction = value; }
    public override void Cancel() => inner.Cancel();
    public override void Prepare() => inner.Prepare();
    protected override DbParameter CreateDbParameter() => inner.CreateParameter();
    public override int ExecuteNonQuery() { log.Add(inner.Transaction); return inner.ExecuteNonQuery(); }
    public override object? ExecuteScalar() { log.Add(inner.Transaction); return inner.ExecuteScalar(); }
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) { log.Add(inner.Transaction); return inner.ExecuteReader(behavior); }
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}

internal sealed class RecordingBatch(DbBatch inner, DbConnection connection, List<DbTransaction?> log) : DbBatch
{
    protected override DbBatchCommandCollection DbBatchCommands => inner.BatchCommands;
    protected override DbConnection? DbConnection { get => connection; set { } }
    protected override DbTransaction? DbTransaction { get => inner.Transaction; set => inner.Transaction = value; }
    public override int Timeout { get => inner.Timeout; set => inner.Timeout = value; }
    public override void Cancel() => inner.Cancel();
    public override void Prepare() => inner.Prepare();
    protected override DbBatchCommand CreateDbBatchCommand() => inner.CreateBatchCommand();
    public override int ExecuteNonQuery() { log.Add(inner.Transaction); return inner.ExecuteNonQuery(); }
    public override object? ExecuteScalar() { log.Add(inner.Transaction); return inner.ExecuteScalar(); }
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) { log.Add(inner.Transaction); return inner.ExecuteReader(behavior); }
    public override Task<int> ExecuteNonQueryAsync(CancellationToken ct = default) { log.Add(inner.Transaction); return inner.ExecuteNonQueryAsync(ct); }
    public override Task<object?> ExecuteScalarAsync(CancellationToken ct = default) { log.Add(inner.Transaction); return inner.ExecuteScalarAsync(ct); }
    protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken ct) { log.Add(inner.Transaction); return inner.ExecuteReaderAsync(behavior, ct); }
    public override Task PrepareAsync(CancellationToken ct = default) => inner.PrepareAsync(ct);
    public override void Dispose() => inner.Dispose();
}

