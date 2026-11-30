using System.Net;
using Sluice.RateLimiting.Stores;

namespace Sluice.Tests.Stores;

public class RedisConnectionStringTests
{
    [Fact]
    public void Plain_StackExchange_format_is_passed_through()
    {
        var options = RedisConnectionString.Parse("cache.local:6380,password=secret,ssl=True,abortConnect=False");

        Assert.Equal("secret", options.Password);
        Assert.True(options.Ssl);
        Assert.False(options.AbortOnConnectFail);
        Assert.Equal(new DnsEndPoint("cache.local", 6380), options.EndPoints.Single());
    }

    [Fact]
    public void Rediss_url_from_a_hosted_provider_enables_tls_with_user_and_password()
    {
        var options = RedisConnectionString.Parse("rediss://default:p%40ss%3Aword@eu1-example.upstash.io:6379");

        Assert.True(options.Ssl);
        Assert.Equal("eu1-example.upstash.io", options.SslHost);
        Assert.Equal("default", options.User);
        Assert.Equal("p@ss:word", options.Password);
        Assert.Equal(new DnsEndPoint("eu1-example.upstash.io", 6379), options.EndPoints.Single());
    }

    [Fact]
    public void Redis_url_without_tls_supports_password_only_and_database()
    {
        var options = RedisConnectionString.Parse("redis://:secret@localhost:6390/2");

        Assert.False(options.Ssl);
        Assert.Null(options.User);
        Assert.Equal("secret", options.Password);
        Assert.Equal(2, options.DefaultDatabase);
        Assert.Equal(new DnsEndPoint("localhost", 6390), options.EndPoints.Single());
    }

    [Fact]
    public void Url_without_port_uses_the_default_redis_port()
    {
        var options = RedisConnectionString.Parse("redis://cache");
        Assert.Equal(new DnsEndPoint("cache", 6379), options.EndPoints.Single());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_connection_strings_are_rejected(string value) =>
        Assert.ThrowsAny<ArgumentException>(() => RedisConnectionString.Parse(value));
}
