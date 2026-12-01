using System.Net;
using System.Text.Json;
using DevOpsAgent.Application.Abstractions;
using DevOpsAgent.Application.Agent;
using DevOpsAgent.Application.Discovery;
using DevOpsAgent.Application.Monitoring;
using DevOpsAgent.Application.Updates;
using DevOpsAgent.Domain.Agent;
using DevOpsAgent.Domain.Discovery;
using DevOpsAgent.Domain.Monitoring;
using DevOpsAgent.Domain.Servers;
using DevOpsAgent.Infrastructure.Collectors;
using DevOpsAgent.Infrastructure.Monitoring;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DevOpsAgent.Tests;

public sealed class VpnWatchdogTests
{
    [Fact]
    public async Task MonitoringControlState_PersistsPauseAndVpnGuard_AndClearsOutageOnReachability()
    {
        var settings = new InMemorySettings();
        var control = new MonitoringControlState();

        Assert.False(control.IsPaused);
        Assert.True(control.VpnOutageGuardEnabled);

        await control.SetPausedAsync(true, settings, CancellationToken.None);
        await control.SetVpnOutageGuardAsync(false, settings, CancellationToken.None);

        var reloaded = new MonitoringControlState();
        await reloaded.LoadAsync(settings, CancellationToken.None);
        Assert.True(reloaded.IsPaused);
        Assert.False(reloaded.VpnOutageGuardEnabled);

        await reloaded.SetVpnOutageGuardAsync(true, settings, CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        Assert.True(reloaded.RecordCycleReachability(totalServers: 3, reachableCount: 0, networkFailureCount: 3, now));
        Assert.True(reloaded.VpnOutageDetected);

        Assert.False(reloaded.RecordCycleReachability(totalServers: 3, reachableCount: 1, networkFailureCount: 2, now.AddSeconds(30)));
        Assert.False(reloaded.VpnOutageDetected);
    }

    [Fact]
    public async Task AlertSignalSource_SuppressesOutageStormWhenAllServersDropOverVpn()
    {
        var s1 = new Server("edge-nginx", "10.0.0.1", 22, "dva", "k", "prod");
        var s2 = new Server("app-node", "10.0.0.2", 22, "dva", "k", "prod");
        var ssh = new FailingSshRunner();
        var control = new MonitoringControlState();
        var source = CreateSource([s1, s2], ssh, new FakeSnapshots(), control);

        var evaluation = await source.EvaluateSignalsAsync(CancellationToken.None);

        Assert.DoesNotContain(evaluation.Conditions, c => c.Rule == "server-unreachable");
        var vpnAlert = Assert.Single(evaluation.Conditions, c => c.Rule == AlertSignalSource.VpnOutageRule);
        Assert.Equal(AlertSeverity.Low, vpnAlert.Severity);
        Assert.Contains(evaluation.HeldScopes, h => h.ServerId == s1.Id && h.Rule == "server-unreachable");
        Assert.Contains(evaluation.HeldScopes, h => h.ServerId == s2.Id && h.Rule == "server-unreachable");
        Assert.True(control.VpnOutageDetected);
    }

    [Fact]
    public async Task AlertSignalSource_EmitsIndividualOutageWhenOnlySomeServersFail()
    {
        var s1 = new Server("edge-nginx", "10.0.0.1", 22, "dva", "k", "prod");
        var s2 = new Server("app-node", "10.0.0.2", 22, "dva", "k", "prod");
        var ssh = new PartialSshRunner(reachableId: s1.Id);
        var control = new MonitoringControlState();
        var source = CreateSource([s1, s2], ssh, new FakeSnapshots(), control);

        var evaluation = await source.EvaluateSignalsAsync(CancellationToken.None);

        Assert.DoesNotContain(evaluation.Conditions, c => c.Rule == AlertSignalSource.VpnOutageRule);
        var unreachable = Assert.Single(evaluation.Conditions, c => c.Rule == "server-unreachable");
        Assert.Equal(s2.Id, unreachable.ServerId);
        Assert.False(control.VpnOutageDetected);
    }

    [Fact]
    public async Task AlertSignalSource_AlertsOnExpiringDiscoveredTlsCertificates()
    {
        var server = new Server("edge-nginx", "10.0.0.1", 22, "dva", "k", "prod");
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var snapshot = new Snapshot([server.Id], now.AddMinutes(-5));
        snapshot.Complete(now.AddMinutes(-4), 1, 0);

        var tlsPayload = JsonSerializer.Serialize(new TlsDiscoveryResult(
        [
            new TlsCertificateInfo("/etc/letsencrypt/live/example.test/fullchain.pem", "CN=example.test", "CN=R3",
                now.AddDays(-80), now.AddDays(5), ["example.test"], false),
            new TlsCertificateInfo("/etc/letsencrypt/live/ok.ir/fullchain.pem", "CN=ok.ir", "CN=R3",
                now.AddDays(-10), now.AddDays(60), ["ok.ir"], false)
        ]));
        var run = new CollectorRun(snapshot.Id, server.Id, "tls", CollectorRunStatus.Succeeded,
            string.Empty, string.Empty, 0, null, tlsPayload, TimeSpan.FromSeconds(1), now);

        var ssh = new PartialSshRunner(reachableId: server.Id);
        var source = CreateSource([server], ssh, new FakeSnapshots([snapshot], [run]), null, new FixedTimeProvider(now));

        var conditions = await source.GetActiveConditionsAsync(CancellationToken.None);

        var certAlert = Assert.Single(conditions, c => c.Rule == "discovered-tls-expiring");
        Assert.Equal(AlertSeverity.Medium, certAlert.Severity);
        Assert.Equal(server.Id, certAlert.ServerId);
        Assert.Contains("5 day(s)", certAlert.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TrustedOperatorCidrs_RefusesBanningConfiguredVpnIpAndRejectsInvalidInput()
    {
        var settings = new InMemorySettings();
        var trusted = new TrustedOperatorCidrsService(settings);

        await Assert.ThrowsAsync<ArgumentException>(() => trusted.SaveAsync("not-an-ip", CancellationToken.None));

        var canonical = await trusted.SaveAsync("10.8.0.0/24, 198.51.100.7", CancellationToken.None);
        Assert.Equal("10.8.0.0/24\n198.51.100.7", canonical);

        var guard = new BanTargetGuard(new EmptyProtectedAddresses(), new EmptyOperatorRegistry(), trusted);
        var refusalVpn = await guard.GetRefusalAsync("10.8.0.42", [], CancellationToken.None);
        var refusalSingle = await guard.GetRefusalAsync("198.51.100.7", [], CancellationToken.None);
        var allowedOther = await guard.GetRefusalAsync("198.51.100.99", [], CancellationToken.None);

        Assert.NotNull(refusalVpn);
        Assert.NotNull(refusalSingle);
        Assert.Null(allowedOther);
    }

    [Fact]
    public void ToolCommandBuilder_SupportsApkListUpdatesAlpineRebootAndDryRunSimulation()
    {
        var registry = new ToolRegistry();
        var builder = new ToolCommandBuilder(registry);

        var listCmd = builder.BuildReadOnly("list_updates", new ListUpdatesArgs([Guid.NewGuid()]));
        Assert.Contains("command -v apk", listCmd.Command, StringComparison.Ordinal);

        var applyArgs = JsonSerializer.SerializeToElement(new { packages = new[] { "nginx" }, serverIds = new[] { Guid.NewGuid() } });
        var applyCmd = builder.Build(new ActionRecord("apply_updates", "prod", "[]", applyArgs.GetRawText(), null, DateTimeOffset.UtcNow));
        Assert.Contains("/lib/modules/$(uname -r)", applyCmd.Command, StringComparison.Ordinal);

        var sim = ToolCommandBuilder.BuildSimulateUpdates(["nginx", "openssl"]);
        Assert.Contains("apt-get install -s -- 'nginx' 'openssl'", sim, StringComparison.Ordinal);
        Assert.Contains("dnf upgrade --assumeno -- 'nginx' 'openssl'", sim, StringComparison.Ordinal);
        Assert.Contains("apk add --upgrade --simulate --no-cache -- 'nginx' 'openssl'", sim, StringComparison.Ordinal);
    }

    [Fact]
    public void UpdateRiskClassifier_IdentifiesHighImpactProductionPackages()
    {
        Assert.True(UpdateRiskClassifier.IsHighImpact("linux-image-6.8.0-45-generic"));
        Assert.True(UpdateRiskClassifier.IsHighImpact("docker-ce"));
        Assert.True(UpdateRiskClassifier.IsHighImpact("nginx"));
        Assert.True(UpdateRiskClassifier.IsHighImpact("openssh-server"));
        Assert.False(UpdateRiskClassifier.IsHighImpact("curl"));
        Assert.False(UpdateRiskClassifier.IsHighImpact("tzdata"));
    }

    [Fact]
    public async Task LiveVmProbe_TailLogsAsync_RunsQuotedReadOnlyCommandAndRedactsOutput()
    {
        var server = new Server("app-node", "10.0.0.2", 22, "dva", "k", "prod");
        var runner = new CaptureSshRunner("line 1\nBearer secret-token-123\n");
        var probe = new LiveVmProbe(runner, TimeProvider.System);

        var dockerLogs = await probe.TailLogsAsync(server, "docker", "web-app", 50, CancellationToken.None);
        Assert.True(dockerLogs.Succeeded);
        Assert.Equal("docker logs --tail 50 --timestamps -- 'web-app' 2>&1", runner.LastCommand);
        Assert.False(runner.LastOptions.UseSudo);
        Assert.DoesNotContain("secret-token-123", dockerLogs.Content, StringComparison.Ordinal);

        var systemdLogs = await probe.TailLogsAsync(server, "systemd", "nginx.service", 500, CancellationToken.None);
        Assert.True(systemdLogs.Succeeded);
        Assert.Equal("journalctl -u 'nginx.service' -n 200 --no-pager 2>&1", runner.LastCommand);
    }

    private static AlertSignalSource CreateSource(
        Server[] servers,
        ISshRunner ssh,
        ISnapshotRepository snapshots,
        MonitoringControlState? control,
        TimeProvider? timeProvider = null)
    {
        var tp = timeProvider ?? TimeProvider.System;
        var scanner = new AuthLogScanner(ssh, new InMemorySettings(), Options.Create(new SecurityMonitoringOptions()), tp);
        return new AlertSignalSource(
            new InMemoryServers(servers),
            new EmptyMetrics(),
            new EmptyHealthChecks(),
            snapshots,
            ssh,
            scanner,
            new DriftService(snapshots, null!),
            new ContainerRestartMonitor(new InMemorySettings(), tp, NullLogger<ContainerRestartMonitor>.Instance),
            tp,
            monitoringControl: control);
    }

    private sealed class InMemorySettings : IAppSettingRepository
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public Task<string?> GetAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(_values.TryGetValue(key, out var val) ? val : null);
        public Task SetAsync(string key, string value, CancellationToken cancellationToken)
        {
            _values[key] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryServers(params Server[] items) : IServerRepository
    {
        public Task<IReadOnlyList<Server>> ListAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Server>>(items);
        public Task<Server?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(items.FirstOrDefault(x => x.Id == id));
        public Task AddAsync(Server server, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SaveAsync(Server server, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteAsync(Server server, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FailingSshRunner : ISshRunner
    {
        public Task<RemoteCommandResult> RunAsync(Guid serverId, string command, SshRunOptions options, CancellationToken cancellationToken) =>
            Task.FromResult(new RemoteCommandResult(1, string.Empty, "Connection timed out", TimeSpan.Zero));
    }

    private sealed class PartialSshRunner(Guid reachableId) : ISshRunner
    {
        public Task<RemoteCommandResult> RunAsync(Guid serverId, string command, SshRunOptions options, CancellationToken cancellationToken)
        {
            if (serverId == reachableId)
            {
                return Task.FromResult(new RemoteCommandResult(0, "__DVA_DOCKER__\n__DVA_SYSTEMD__\n", string.Empty, TimeSpan.Zero));
            }
            return Task.FromResult(new RemoteCommandResult(1, string.Empty, "Connection timed out", TimeSpan.Zero));
        }
    }

    private sealed class CaptureSshRunner(string output) : ISshRunner
    {
        public string LastCommand { get; private set; } = string.Empty;
        public SshRunOptions LastOptions { get; private set; } = new(TimeSpan.Zero);

        public Task<RemoteCommandResult> RunAsync(Guid serverId, string command, SshRunOptions options, CancellationToken cancellationToken)
        {
            LastCommand = command;
            LastOptions = options;
            return Task.FromResult(new RemoteCommandResult(0, output, string.Empty, TimeSpan.FromMilliseconds(10)));
        }
    }

    private sealed class EmptyProtectedAddresses : IProtectedAddressSource
    {
        public Task<IReadOnlyCollection<IPAddress>> GetAsync(IReadOnlyList<Server> inventory, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyCollection<IPAddress>>([]);
    }

    private sealed class EmptyOperatorRegistry : IOperatorAddressRegistry
    {
        public void Record(IPAddress address) { }
        public IReadOnlyCollection<IPAddress> Snapshot() => [];
    }

    private sealed class EmptyMetrics : IMetricRepository
    {
        public Task AddSamplesAsync(IReadOnlyCollection<MetricSample> samples, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<MetricSample>> GetRecentAsync(Guid serverId, DateTimeOffset sinceUtc, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<MetricSample>>([]);
        public Task<IReadOnlyList<MetricSample>> GetLatestAsync(Guid serverId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<MetricSample>>([]);
        public Task<IReadOnlyList<MetricSample>> GetUnrolledAsync(DateTimeOffset beforeUtc, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<MetricSample>>([]);
        public Task SaveRollupsAsync(IReadOnlyCollection<MetricRollup> rollups, DateTimeOffset rawPruneBeforeUtc, DateTimeOffset rollupPruneBeforeUtc, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class EmptyHealthChecks : IHealthCheckRepository
    {
        public Task<IReadOnlyList<HealthCheck>> ListAsync(Guid serverId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<HealthCheck>>([]);
        public Task<IReadOnlyList<HealthCheck>> ListEnabledAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<HealthCheck>>([]);
        public Task<HealthCheck?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<HealthCheck?>(null);
        public Task AddAsync(HealthCheck healthCheck, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteAsync(HealthCheck healthCheck, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeSnapshots(IReadOnlyList<Snapshot>? items = null, IReadOnlyList<CollectorRun>? runs = null) : ISnapshotRepository
    {
        private readonly IReadOnlyList<Snapshot> _items = items ?? [];
        private readonly IReadOnlyList<CollectorRun> _runs = runs ?? [];
        public Task<Snapshot?> GetLatestAsync(CancellationToken cancellationToken) => Task.FromResult(_items.FirstOrDefault());
        public Task<Snapshot?> GetLatestRunAsync(CancellationToken cancellationToken) => Task.FromResult(_items.FirstOrDefault());
        public Task<IReadOnlyList<Snapshot>> ListAsync(CancellationToken cancellationToken) => Task.FromResult(_items);
        public Task<IReadOnlyList<CollectorRun>> ListCollectorRunsAsync(Guid snapshotId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CollectorRun>>(_runs.Where(r => r.SnapshotId == snapshotId).ToArray());
        public Task<Snapshot> CreateAsync(IReadOnlyCollection<Guid> serverIds, DateTimeOffset startedAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CompleteAsync(Snapshot snapshot, IReadOnlyCollection<CollectorRun> collectorRuns, DateTimeOffset finishedAtUtc, int succeededServerCount, int failedServerCount, bool cancelled, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task FailAsync(Snapshot snapshot, IReadOnlyCollection<CollectorRun> collectorRuns, DateTimeOffset finishedAtUtc, int succeededServerCount, int failedServerCount, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
