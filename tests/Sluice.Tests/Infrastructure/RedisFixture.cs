using StackExchange.Redis;
using Testcontainers.Redis;

namespace Sluice.Tests.Infrastructure;

/// <summary>
/// One throwaway Redis container shared by every Redis test (xUnit collection fixture).
/// Starts only when Docker is available; tests call <see cref="DockerAvailability.SkipIfUnavailable"/> first.
/// </summary>
public sealed class RedisFixture : IAsyncLifetime
{
    public const string Image = "redis:7.4-alpine";

    private RedisContainer? _container;
    private ConnectionMultiplexer? _connection;

    public string ConnectionString =>
        _container?.GetConnectionString() ?? throw new InvalidOperationException("Redis container is not running.");

    public IConnectionMultiplexer Connection =>
        _connection ?? throw new InvalidOperationException("Redis container is not running.");

    public async Task InitializeAsync()
    {
        if (!DockerAvailability.IsAvailable && !DockerAvailability.Required) return;

        _container = new RedisBuilder(Image).Build();
        await _container.StartAsync();
        _connection = await ConnectionMultiplexer.ConnectAsync(_container.GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
        if (_container is not null) await _container.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class RedisCollection : ICollectionFixture<RedisFixture>
{
    public const string Name = "redis";
}
