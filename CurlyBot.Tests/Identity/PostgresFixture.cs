using CurlyBot.IdentityService.Data;
using Npgsql;
using Testcontainers.PostgreSql;

namespace CurlyBot.Tests.Identity;

public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("curlyparty_test")
        .WithUsername("curlyparty")
        .WithPassword("curlyparty_dev")
        .Build();

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public IdentityStore Store { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        DataSource = NpgsqlDataSource.Create(_container.GetConnectionString());
        Store = new IdentityStore(DataSource, NullLogger<IdentityStore>.Instance);
        await Store.InitializeAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await _container.DisposeAsync();
    }

    public async Task ResetAsync()
    {
        await using var command = DataSource.CreateCommand("TRUNCATE TABLE platform_accounts CASCADE;");
        await command.ExecuteNonQueryAsync();
    }
}

[CollectionDefinition("Identity")]
public sealed class IdentityCollection : ICollectionFixture<PostgresFixture>
{
}
