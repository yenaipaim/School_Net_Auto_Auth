namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 进程内的直连失败计数。直连连续失败达到阈值后，本次运行不再尝试直连，
/// 避免每次认证都先白等一轮；「重试直连」按钮通过 <see cref="Reset"/> 复位。
/// </summary>
public sealed class PortalFallbackState(int threshold = 2)
{
    private int _consecutiveFailures;

    public int Threshold { get; } = threshold;

    public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

    public bool IsTemporarilyDegraded => ConsecutiveFailures >= Threshold;

    public void RecordSuccess() => Interlocked.Exchange(ref _consecutiveFailures, 0);

    public void RecordFailure() => Interlocked.Increment(ref _consecutiveFailures);

    public void Reset() => Interlocked.Exchange(ref _consecutiveFailures, 0);
}
