using System.Data.Common;
using Npgsql;

namespace Ferret.Core.IntegrationTests.Tenancy;

/// <summary>
/// Row-level security for tenancy tests: a non-owner role, a <c>tenant_isolation</c> policy
/// keyed on <c>app.tenant_id</c>, and connections that carry the tenant as session state, the
/// way an app sets it. Linked into Ferret.EntityFrameworkCore.Tests, so it uses Npgsql only.
/// </summary>
public static class RlsHarness
{
    public const string AppRole = "ferret_app";
    public static readonly Guid TenantA = Guid.Parse("000000aa-0000-0000-0000-0000000000aa");
    public static readonly Guid TenantB = Guid.Parse("000000bb-0000-0000-0000-0000000000bb");

    /// <summary>Creates the app role (once per cluster) and isolates <paramref name="qualifiedTable"/> by tenant.</summary>
    public static Task EnableAsync(NpgsqlConnection owner, string qualifiedTable) => ExecAsync(owner, $"""
        DO $$ BEGIN CREATE ROLE {AppRole} NOLOGIN; EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        ALTER TABLE {qualifiedTable} ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_isolation ON {qualifiedTable};
        CREATE POLICY tenant_isolation ON {qualifiedTable}
            USING (tenant_id = current_setting('app.tenant_id', true)::uuid);
        """);

    /// <summary>Lets the app role read every table that exists now in <paramref name="schemas"/>.</summary>
    public static Task GrantAsync(NpgsqlConnection owner, params string[] schemas) => ExecAsync(owner, string.Join("\n",
        schemas.Select(s => $"GRANT USAGE ON SCHEMA {s} TO {AppRole}; GRANT SELECT ON ALL TABLES IN SCHEMA {s} TO {AppRole};")));

    /// <summary>A connection factory whose connections run as the app role with <paramref name="tenant"/> set.</summary>
    public static Func<CancellationToken, Task<DbConnection>> TenantConnection(string connectionString, Guid tenant) =>
        async ct =>
        {
            var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                $"SET ROLE {AppRole}; SELECT set_config('app.tenant_id', @t, false)", conn);
            cmd.Parameters.AddWithValue("t", tenant.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
            return conn;
        };

    private static async Task ExecAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}
