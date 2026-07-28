namespace AppTun.Core.Runtime;

public enum StartupAttemptResult
{
    Success,
    RetryableFailure,
    NonRetryableFailure
}

public sealed record StartupRetryExecution(bool Succeeded, int AttemptsCompleted);

public static class StartupRetryPolicy
{
    public const int DefaultRetryCount = 3;
    public const int MaximumRetryCount = 10;

    public static TimeSpan GetDelay(int failedAttempt)
    {
        if (failedAttempt < 1) throw new ArgumentOutOfRangeException(nameof(failedAttempt));
        var seconds = failedAttempt switch
        {
            1 => 5,
            2 => 10,
            3 => 20,
            _ => 30
        };
        return TimeSpan.FromSeconds(seconds);
    }

    public static bool IsRetryable(Exception exception) =>
        exception is not InvalidDataException
            and not UnauthorizedAccessException
            and not PlatformNotSupportedException
            and not FileNotFoundException
            and not OperationCanceledException;

    public static async Task<StartupRetryExecution> ExecuteAsync(
        int retryCount,
        Func<int, int, CancellationToken, Task<StartupAttemptResult>> attemptAsync,
        Func<int, int, TimeSpan, Task> retryScheduledAsync,
        CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        if (retryCount is < 0 or > MaximumRetryCount)
            throw new ArgumentOutOfRangeException(nameof(retryCount));
        ArgumentNullException.ThrowIfNull(attemptAsync);
        ArgumentNullException.ThrowIfNull(retryScheduledAsync);
        delayAsync ??= static (delay, token) => Task.Delay(delay, token);

        var totalAttempts = checked(retryCount + 1);
        for (var attempt = 1; attempt <= totalAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await attemptAsync(attempt, totalAttempts, cancellationToken)
                .ConfigureAwait(false);
            if (result == StartupAttemptResult.Success)
                return new(true, attempt);
            if (result == StartupAttemptResult.NonRetryableFailure || attempt == totalAttempts)
                return new(false, attempt);

            var delay = GetDelay(attempt);
            await retryScheduledAsync(attempt + 1, totalAttempts, delay).ConfigureAwait(false);
            await delayAsync(delay, cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("The startup retry loop ended unexpectedly.");
    }
}
