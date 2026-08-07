namespace KoikatuManager.Core;

/// <summary>
/// 游戏进程内存超过阈值后的自动清理策略：默认 32 GB，触发冷却 10 分钟，
/// 避免内存一直高于阈值时每 2 秒重复请求 GC。
/// </summary>
public static class MemoryAutoCleanupPolicy
{
    public const long DefaultThresholdBytes = 32L * 1024 * 1024 * 1024;
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

    public static bool ShouldTrigger(
        long processPrivateBytes,
        long thresholdBytes,
        DateTimeOffset? lastTriggerAt,
        DateTimeOffset now) =>
        processPrivateBytes > thresholdBytes &&
        (lastTriggerAt is null || now - lastTriggerAt.Value >= Cooldown);
}
