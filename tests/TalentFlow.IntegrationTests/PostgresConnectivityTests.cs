using Npgsql;
using Testcontainers.PostgreSql;

namespace TalentFlow.IntegrationTests;

/// <summary>Proves Testcontainers can start a real PostgreSQL and we can talk to it.</summary>
public class PostgresConnectivityTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _db = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public async Task InitializeAsync() => await _db.StartAsync();

    public async Task DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Can_connect_and_query_real_postgres()
    {
        await using var conn = new NpgsqlConnection(_db.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("select current_setting('server_version_num')::int", conn);
        var version = (int)(await cmd.ExecuteScalarAsync())!;
        Assert.True(version >= 170000, $"Unexpected PostgreSQL version {version}");
    }
}
