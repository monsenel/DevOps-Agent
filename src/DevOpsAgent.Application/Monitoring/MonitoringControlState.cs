using DevOpsAgent.Application.Abstractions;

namespace DevOpsAgent.Application.Monitoring;

/// <summary>
/// Process-wide background watching state for a local workstation / VPN workflow:
/// allows pausing periodic SSH polling and detects whole-inventory VPN/link drops so transient
/// local disconnects do not flood server-unreachable alerts.
/// </summary>
public sealed class MonitoringControlState
{
    public const string PausedSettingKey = "monitoring.paused";
    public const string VpnGuardSettingKey = "monitoring.vpn-guard";

    private readonly Lock _gate = new();
    private bool _isPaused;
    private bool _vpnOutageGuardEnabled = true;
    private bool _vpnOutageDetected;
    private DateTimeOffset? _vpnOutageSinceUtc;
    private DateTimeOffset? _lastReachableUtc;

    public event Action? Changed;

    public bool IsPaused
    {
        get { lock (_gate) return _isPaused; }
    }

    public bool VpnOutageGuardEnabled
    {
        get { lock (_gate) return _vpnOutageGuardEnabled; }
    }

    public bool VpnOutageDetected
    {
        get { lock (_gate) return _vpnOutageDetected; }
    }

    public DateTimeOffset? VpnOutageSinceUtc
    {
        get { lock (_gate) return _vpnOutageSinceUtc; }
    }

    public DateTimeOffset? LastReachableUtc
    {
        get { lock (_gate) return _lastReachableUtc; }
    }

    public async Task LoadAsync(IAppSettingRepository settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var pausedRaw = await settings.GetAsync(PausedSettingKey, cancellationToken);
        var guardRaw = await settings.GetAsync(VpnGuardSettingKey, cancellationToken);

        bool changed;
        lock (_gate)
        {
            var nextPaused = string.Equals(pausedRaw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            var nextGuard = !string.Equals(guardRaw?.Trim(), "false", StringComparison.OrdinalIgnoreCase);
            changed = nextPaused != _isPaused || nextGuard != _vpnOutageGuardEnabled;
            _isPaused = nextPaused;
            _vpnOutageGuardEnabled = nextGuard;
            if (!nextGuard)
            {
                if (_vpnOutageDetected) changed = true;
                _vpnOutageDetected = false;
                _vpnOutageSinceUtc = null;
            }
        }

        if (changed) Changed?.Invoke();
    }

    public async Task SetPausedAsync(bool paused, IAppSettingRepository settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await settings.SetAsync(PausedSettingKey, paused ? "true" : "false", cancellationToken);

        bool changed;
        lock (_gate)
        {
            changed = _isPaused != paused;
            _isPaused = paused;
        }

        if (changed) Changed?.Invoke();
    }

    public async Task SetVpnOutageGuardAsync(bool enabled, IAppSettingRepository settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await settings.SetAsync(VpnGuardSettingKey, enabled ? "true" : "false", cancellationToken);

        bool changed;
        lock (_gate)
        {
            changed = _vpnOutageGuardEnabled != enabled;
            _vpnOutageGuardEnabled = enabled;
            if (!enabled && _vpnOutageDetected)
            {
                _vpnOutageDetected = false;
                _vpnOutageSinceUtc = null;
                changed = true;
            }
        }

        if (changed) Changed?.Invoke();
    }

    public bool RecordCycleReachability(int totalServers, int reachableCount, int networkFailureCount, DateTimeOffset nowUtc)
    {
        var notify = false;
        bool isVpnOutageNow;
        lock (_gate)
        {
            if (reachableCount > 0)
            {
                _lastReachableUtc = nowUtc;
                if (_vpnOutageDetected)
                {
                    _vpnOutageDetected = false;
                    _vpnOutageSinceUtc = null;
                    notify = true;
                }
                isVpnOutageNow = false;
            }
            else if (_vpnOutageGuardEnabled && totalServers >= 2 && networkFailureCount == totalServers)
            {
                if (!_vpnOutageDetected)
                {
                    _vpnOutageDetected = true;
                    _vpnOutageSinceUtc = nowUtc;
                    notify = true;
                }
                isVpnOutageNow = true;
            }
            else
            {
                if (_vpnOutageDetected)
                {
                    _vpnOutageDetected = false;
                    _vpnOutageSinceUtc = null;
                    notify = true;
                }
                isVpnOutageNow = false;
            }
        }

        if (notify) Changed?.Invoke();
        return isVpnOutageNow;
    }
}
