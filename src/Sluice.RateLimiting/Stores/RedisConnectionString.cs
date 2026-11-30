using StackExchange.Redis;

namespace Sluice.RateLimiting.Stores;

/// <summary>
/// Parses a Redis connection string in either StackExchange.Redis format
/// (<c>host:6379,password=…,ssl=True</c>) or URL format (<c>redis://</c> / <c>rediss://</c>), which is
/// what hosted providers such as Upstash, Render and Heroku hand out.
/// </summary>
public static class RedisConnectionString
{
    public static ConfigurationOptions Parse(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var value = connectionString.Trim();

        if (!value.StartsWith("redis://", StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase))
        {
            return ConfigurationOptions.Parse(value);
        }

        var uri = new Uri(value);
        var options = new ConfigurationOptions
        {
            Ssl = uri.Scheme.Equals("rediss", StringComparison.OrdinalIgnoreCase),
        };
        options.EndPoints.Add(uri.Host, uri.IsDefaultPort || uri.Port <= 0 ? 6379 : uri.Port);

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            // user:password, or just password (redis://:password@host).
            var parts = uri.UserInfo.Split(':', 2);
            if (parts.Length == 2)
            {
                if (parts[0].Length > 0) options.User = Uri.UnescapeDataString(parts[0]);
                options.Password = Uri.UnescapeDataString(parts[1]);
            }
            else
            {
                options.Password = Uri.UnescapeDataString(parts[0]);
            }
        }

        var path = uri.AbsolutePath.Trim('/');
        if (path.Length > 0 && int.TryParse(path, out var database))
            options.DefaultDatabase = database;

        if (options.Ssl)
            options.SslHost = uri.Host;

        return options;
    }
}
