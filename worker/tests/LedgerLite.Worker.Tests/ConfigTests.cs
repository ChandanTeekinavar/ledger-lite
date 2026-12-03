using LedgerLite.Worker.Data;
using LedgerLite.Worker.Jobs;
using Npgsql;

namespace LedgerLite.Worker.Tests;

public class ConfigTests
{
    [Theory]
    [InlineData("postgresql+psycopg://ledger:s%40cret@db.internal:6543/ledgerlite?sslmode=require")]
    [InlineData("postgresql://ledger:s%40cret@db.internal:6543/ledgerlite?sslmode=require")]
    [InlineData("postgres://ledger:s%40cret@db.internal:6543/ledgerlite?sslmode=require")]
    public void Database_url_is_converted_to_npgsql(string url)
    {
        var b = new NpgsqlConnectionStringBuilder(ConnectionStrings.ToNpgsql(url));
        Assert.Equal("db.internal", b.Host);
        Assert.Equal(6543, b.Port);
        Assert.Equal("ledgerlite", b.Database);
        Assert.Equal("ledger", b.Username);
        Assert.Equal("s@cret", b.Password);
        Assert.Equal(SslMode.Require, b.SslMode);
    }

    [Fact]
    public void Native_npgsql_string_passes_through()
    {
        var b = new NpgsqlConnectionStringBuilder(ConnectionStrings.ToNpgsql("Host=h;Username=u;Password=p;Database=d"));
        Assert.Equal("h", b.Host);
        Assert.Equal(5432, b.Port);
    }

    [Theory]
    [InlineData("redis://127.0.0.1:6379/0", "127.0.0.1:6379,defaultDatabase=0,abortConnect=false")]
    [InlineData("redis://:pw@valkey:6380/2", "valkey:6380,defaultDatabase=2,password=pw,abortConnect=false")]
    [InlineData("rediss://user:pw@cache", "cache:6379,user=user,password=pw,ssl=true,abortConnect=false")]
    public void Redis_url_is_converted(string url, string expected)
    {
        Assert.Equal(expected, ConnectionStrings.ToStackExchangeRedis(url));
    }

    [Fact]
    public void Settings_read_from_environment_and_validated()
    {
        var env = new Dictionary<string, string>
        {
            ["CLOUD_PROVIDER"] = "GCP",
            ["GCP_PROJECT_ID"] = "p1",
            ["PUBSUB_SUBSCRIPTION"] = "jobs-sub",
            ["MAX_ATTEMPTS"] = "5",
        };
        var s = WorkerSettings.FromEnvironment(k => env.GetValueOrDefault(k));
        Assert.Equal("gcp", s.CloudProvider);
        Assert.Equal(5, s.MaxAttempts);
        Assert.Equal(8081, s.Port);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("azure")]
    [InlineData("oracle")]
    public void Settings_reject_incomplete_config(string provider)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            WorkerSettings.FromEnvironment(k => k == "CLOUD_PROVIDER" ? provider : null));
        Assert.Contains(provider == "oracle" ? "Unsupported" : "required", ex.Message);
    }

    [Fact]
    public void Job_message_round_trips_and_rejects_garbage()
    {
        var id = Guid.NewGuid();
        var job = JobMessage.TryParse($$"""{"job_id":"j1","type":"receipt.pdf","receipt_id":"{{id}}","attempt":2}""");
        Assert.NotNull(job);
        Assert.Equal(id, job!.ReceiptId);
        Assert.Equal(2, job.Attempt);
        Assert.Contains("\"receipt_id\"", job.ToJson());

        Assert.Null(JobMessage.TryParse("not json"));
        Assert.Null(JobMessage.TryParse("""{"job_id":"x"}"""));
    }
}
