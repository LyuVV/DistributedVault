using DistributedVault.Core;

namespace DistributedVault.Engine.Services;

internal sealed class ProviderHealthTracker
{
    private readonly ITimeProvider _time;
    private readonly TimeSpan _cooldown;
    private readonly Dictionary<string, DateTimeOffset> _unhealthyUntil = new(StringComparer.OrdinalIgnoreCase);

    public ProviderHealthTracker(ITimeProvider time)
    {
        _time = time;
        _cooldown = TimeSpan.FromMinutes(1);
    }

    public bool IsHealthy(string providerId)
    {
        lock (_unhealthyUntil)
            return !_unhealthyUntil.TryGetValue(providerId, out var until) || _time.UtcNow >= until;
    }

    public void Report(string providerId, bool success)
    {
        if (success)
        {
            _unhealthyUntil.Remove(providerId);
            return;
        }

        lock (_unhealthyUntil)
            _unhealthyUntil[providerId] = _time.UtcNow + _cooldown;
    }
}
