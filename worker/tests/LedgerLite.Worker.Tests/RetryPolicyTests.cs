using LedgerLite.Worker.Jobs;

namespace LedgerLite.Worker.Tests;

public class RetryPolicyTests
{
    private readonly RetryPolicy _policy = new(maxAttempts: 3, baseDelay: TimeSpan.FromSeconds(5));

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    public void Retries_with_exponential_backoff_below_max(int delivery, int expectedSeconds)
    {
        var d = _policy.Decide(delivery, permanent: false);
        Assert.Equal(FailureAction.Retry, d.Action);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), d.Delay);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    public void Dead_letters_at_or_after_max_attempts(int delivery)
    {
        Assert.Equal(FailureAction.DeadLetter, _policy.Decide(delivery, permanent: false).Action);
    }

    [Fact]
    public void Permanent_errors_dead_letter_immediately()
    {
        Assert.Equal(FailureAction.DeadLetter, _policy.Decide(1, permanent: true).Action);
    }

    [Fact]
    public void Delay_is_capped()
    {
        var p = new RetryPolicy(20, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60));
        Assert.Equal(TimeSpan.FromSeconds(60), p.Decide(10, false).Delay);
    }
}
