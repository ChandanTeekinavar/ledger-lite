using Npgsql;

namespace LedgerLite.Worker.Data;

/// <summary>
/// Converts the URL-style settings shared with the Python components into .NET client
/// formats, so every component reads the same DATABASE_URL / REDIS_URL secret.
/// </summary>
public static class ConnectionStrings
{
    /// <summary>
    /// Accepts postgresql://, postgres:// or postgresql+psycopg:// URLs, or a native
    /// Npgsql connection string ("Host=...;Username=...").
    /// </summary>
    public static string ToNpgsql(string databaseUrl)
    {
        var url = databaseUrl.Trim();
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return new NpgsqlConnectionStringBuilder(url).ConnectionString;

        var scheme = url[..schemeEnd].Split('+')[0].ToLowerInvariant();
        if (scheme is not ("postgresql" or "postgres"))
            throw new FormatException($"Unsupported database URL scheme '{scheme}'");

        var uri = new Uri("postgresql" + url[schemeEnd..]);
        var b = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.IsDefaultPort || uri.Port <= 0 ? 5432 : uri.Port,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
        };
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            b.Username = Uri.UnescapeDataString(parts[0]);
            if (parts.Length == 2) b.Password = Uri.UnescapeDataString(parts[1]);
        }

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(kv[0]).ToLowerInvariant();
            var value = kv.Length == 2 ? Uri.UnescapeDataString(kv[1]) : "";
            switch (key)
            {
                case "sslmode":
                    b.SslMode = value.ToLowerInvariant() switch
                    {
                        "disable" => SslMode.Disable,
                        "allow" => SslMode.Allow,
                        "prefer" => SslMode.Prefer,
                        "require" => SslMode.Require,
                        "verify-ca" => SslMode.VerifyCA,
                        "verify-full" => SslMode.VerifyFull,
                        _ => throw new FormatException($"Unknown sslmode '{value}'"),
                    };
                    break;
                case "sslrootcert":
                    b.RootCertificate = value;
                    break;
                case "application_name":
                    b.ApplicationName = value;
                    break;
            }
        }
        b.ApplicationName ??= "ledgerlite-worker";
        return b.ConnectionString;
    }

    /// <summary>redis://[user:pass@]host[:port][/db] or rediss:// (TLS) to a StackExchange.Redis config string.</summary>
    public static string ToStackExchangeRedis(string redisUrl)
    {
        var uri = new Uri(redisUrl.Trim());
        if (uri.Scheme is not ("redis" or "rediss"))
            throw new FormatException($"Unsupported Redis URL scheme '{uri.Scheme}'");

        var parts = new List<string> { $"{uri.Host}:{(uri.Port > 0 ? uri.Port : 6379)}" };
        var db = uri.AbsolutePath.Trim('/');
        if (db.Length > 0) parts.Add($"defaultDatabase={int.Parse(db)}");
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var creds = uri.UserInfo.Split(':', 2);
            if (creds.Length == 2)
            {
                if (creds[0].Length > 0) parts.Add($"user={Uri.UnescapeDataString(creds[0])}");
                parts.Add($"password={Uri.UnescapeDataString(creds[1])}");
            }
            else
            {
                parts.Add($"password={Uri.UnescapeDataString(creds[0])}");
            }
        }
        if (uri.Scheme == "rediss") parts.Add("ssl=true");
        parts.Add("abortConnect=false");
        return string.Join(',', parts);
    }
}
