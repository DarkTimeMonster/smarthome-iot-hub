using Npgsql;

namespace SmartHome.Web.Services;

/// <summary>
/// Normalizes PostgreSQL connection strings across local appsettings.json and cloud PaaS
/// providers (Render, Amvera, Railway, Neon, Supabase) that supply DATABASE_URL as postgres:// URI.
/// </summary>
public static class CloudConfigHelper
{
    public static string ResolveConnectionString(IConfiguration configuration)
    {
        var raw = Environment.GetEnvironmentVariable("DATABASE_URL");
        if (string.IsNullOrWhiteSpace(raw))
            raw = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(raw))
            raw = "Host=localhost;Port=5432;Database=smarthome_db;Username=postgres;Password=1234";

        return NormalizePostgresConnectionString(raw);
    }

    public static string NormalizePostgresConnectionString(string raw)
    {
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        var uri = new Uri(trimmed);
        var userInfo = uri.UserInfo.Split(':', 2);
        var username = Uri.UnescapeDataString(userInfo[0]);
        var password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty;
        var database = uri.AbsolutePath.TrimStart('/');

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = database,
            Username = username,
            Password = password
        };

        // Parse optional query params like ?sslmode=require
        var query = uri.Query.TrimStart('?');
        bool sslSet = false;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals("sslmode", StringComparison.OrdinalIgnoreCase))
            {
                if (Enum.TryParse<SslMode>(kv[1], ignoreCase: true, out var mode))
                {
                    builder.SslMode = mode;
                    sslSet = true;
                }
            }
        }

        // Most managed cloud PostgreSQL instances (Render, Neon, Supabase) require TLS
        if (!sslSet && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("postgres", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("db", StringComparison.OrdinalIgnoreCase))
        {
            builder.SslMode = SslMode.Prefer;
        }

        return builder.ConnectionString;
    }
}
