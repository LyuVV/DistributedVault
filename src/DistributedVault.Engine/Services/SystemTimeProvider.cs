using DistributedVault.Core;

namespace DistributedVault.Engine.Services;

internal sealed class SystemTimeProvider : ITimeProvider
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

internal sealed class LamportClock
{
    private long _value;

    public LamportClock(long initialValue = 0) => _value = initialValue;

    public long Observe(long observed)
    {
        if (observed > _value)
            Interlocked.Exchange(ref _value, observed);
        return _value;
    }

    public long Next() => Interlocked.Increment(ref _value);
}
