using RouterBalancing.Updater;

namespace router_balancing_test.Update;

/// <summary>
/// F5: production 2/1/2027 — readiness flake 60s trên VM load cao khiến attempt restart duy
/// nhất sau recovery fail và user bị bỏ với app chết (phải manual restart, lần manual đó cũng
/// trượt readiness một lần nữa). StartAppWithReadinessRetryAsync phải cho thử lại đúng một
/// lần trước khi tuyên bố thất bại.
/// </summary>
public sealed class SupervisedUpdateRestartRetryTests
{
    [Fact]
    public async Task StartAppWithReadinessRetry_WhenFirstAttemptFails_RetriesOnceAndSucceeds()
    {
        var attempts = 0;
        var result = await SupervisedUpdateRunner.StartAppWithReadinessRetryAsync(() =>
        {
            attempts++;
            return attempts == 1
                ? Task.FromException<bool>(new TimeoutException("readiness not acknowledged within 60s"))
                : Task.FromResult(true);
        });

        Assert.True(result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task StartAppWithReadinessRetry_WhenBothAttemptsFail_ThrowsAfterTwoAttempts()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<TimeoutException>(() =>
            SupervisedUpdateRunner.StartAppWithReadinessRetryAsync(() =>
            {
                attempts++;
                return Task.FromException<bool>(new TimeoutException("readiness not acknowledged within 60s"));
            }));

        // Đúng 2 attempt rồi thua — không retry vô hạn, không nuốt lỗi.
        Assert.Equal(2, attempts);
    }
}
