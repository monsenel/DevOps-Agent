using DevOpsAgent.Application.Abstractions;
using DevOpsAgent.Application.Discovery;
using DevOpsAgent.Application.Monitoring;
using DevOpsAgent.Application.Notifications;
using DevOpsAgent.Domain.Monitoring;
using DevOpsAgent.Domain.Servers;
using DevOpsAgent.Infrastructure.Collectors;
using DevOpsAgent.Infrastructure.Monitoring;
using DevOpsAgent.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DevOpsAgent.Tests;

public sealed class ProductionOpsImprovementsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AlertTriagePromptBuilder_FormatsReadOnlyPromptAndRedactsSecrets()
    {
        var alert = new AlertDto(
            Guid.NewGuid(),
            AlertSignalSource.DiskWarningRule,
            AlertSeverity.Medium,
            AlertState.Open,
            Guid.NewGuid(),
            "srv-app-1",
            "srv-app-1: Disk usage is at least 80%",
            "Latest disk_percent value is 84.5. Authorization: Bearer supersecret-token-value-12345 DB_PASSWORD=hunter2",
            Start.AddMinutes(-5),
            Start,
            null,
            null,
            2);

        var prompt = AlertTriagePromptBuilder.BuildPrompt(alert);
        Assert.Contains("Medium", prompt, StringComparison.Ordinal);
        Assert.Contains(AlertSignalSource.DiskWarningRule, prompt, StringComparison.Ordinal);
        Assert.Contains("srv-app-1", prompt, StringComparison.Ordinal);
        Assert.Contains("Disk usage is at least 80%", prompt, StringComparison.Ordinal);
        Assert.Contains("84.5", prompt, StringComparison.Ordinal);
        Assert.Contains("read-only", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("without executing any mutating actions automatically", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("supersecret-token-value-12345", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", prompt, StringComparison.Ordinal);

        var url = AlertTriagePromptBuilder.BuildChatUrl(alert);
        Assert.StartsWith("/agent-chat?prompt=", url, StringComparison.Ordinal);
        var unescaped = Uri.UnescapeDataString(url["/agent-chat?prompt=".Length..]);
        Assert.Equal(prompt, unescaped);
    }

    [Fact]
    public async Task AlertSignalSource_TransitionsBetweenDiskWarning80AndDiskHigh90WithoutDuplicates()
    {
        await using var db = await CreateDatabaseAsync();
        var server = new Server("srv-disk-warn", "10.88.10.30", 22, "dva", "id_ed25519", "staging");
        db.Context.Servers.Add(server);
        db.Context.MetricSamples.Add(new MetricSample(server.Id, "disk_percent", 84.0, Start));
        await db.Context.SaveChangesAsync();

        var clock = new MutableTimeProvider(Start.AddSeconds(20));
        var ssh = new HealthyProbeSshRunner();
        var notifications = new RecordingNotifications();
        var source = CreateSource(db.Context, ssh, clock);
        var alertService = new AlertService(new AlertRepository(db.Context), source, clock, notifications, NullLogger<AlertService>.Instance);

        // 84% -> opens threshold-disk-warning (Medium), no threshold-disk (High).
        await alertService.EvaluateAsync(CancellationToken.None);
        var at84 = await alertService.ListAsync(AlertState.Open, CancellationToken.None);
        var warnAlert = Assert.Single(at84, item => item.Rule == AlertSignalSource.DiskWarningRule);
        Assert.Equal(AlertSeverity.Medium, warnAlert.Severity);
        Assert.Contains("80%", warnAlert.Title, StringComparison.Ordinal);
        Assert.DoesNotContain(at84, item => item.Rule == "threshold-disk");

        // Rises to 92% -> threshold-disk (High) takes over, threshold-disk-warning resolves (no duplicate open disk alerts).
        clock.Advance(TimeSpan.FromMinutes(1));
        db.Context.MetricSamples.Add(new MetricSample(server.Id, "disk_percent", 92.0, clock.GetUtcNow()));
        await db.Context.SaveChangesAsync();

        await alertService.EvaluateAsync(CancellationToken.None);
        var at92 = await alertService.ListAsync(AlertState.Open, CancellationToken.None);
        var highAlert = Assert.Single(at92, item => item.Rule == "threshold-disk");
        Assert.Equal(AlertSeverity.High, highAlert.Severity);
        Assert.DoesNotContain(at92, item => item.Rule == AlertSignalSource.DiskWarningRule);
        Assert.Contains(notifications.Resolved, item => item.Rule == AlertSignalSource.DiskWarningRule);

        // Drops to 85% -> threshold-disk resolves, threshold-disk-warning reopens.
        clock.Advance(TimeSpan.FromMinutes(1));
        db.Context.MetricSamples.Add(new MetricSample(server.Id, "disk_percent", 85.0, clock.GetUtcNow()));
        await db.Context.SaveChangesAsync();

        await alertService.EvaluateAsync(CancellationToken.None);
        var at85 = await alertService.ListAsync(AlertState.Open, CancellationToken.None);
        Assert.Single(at85, item => item.Rule == AlertSignalSource.DiskWarningRule);
        Assert.DoesNotContain(at85, item => item.Rule == "threshold-disk");

        // Drops to 75% -> all disk alerts resolve.
        clock.Advance(TimeSpan.FromMinutes(1));
        db.Context.MetricSamples.Add(new MetricSample(server.Id, "disk_percent", 75.0, clock.GetUtcNow()));
        await db.Context.SaveChangesAsync();

        await alertService.EvaluateAsync(CancellationToken.None);
        var at75 = await alertService.ListAsync(AlertState.Open, CancellationToken.None);
        Assert.DoesNotContain(at75, item => item.Rule is "threshold-disk" or AlertSignalSource.DiskWarningRule);
    }

    [Fact]
    public async Task AlertSignalSource_HoldsDiskWarning80WhenMetricSamplesAreStale()
    {
        await using var db = await CreateDatabaseAsync();
        var server = new Server("srv-disk-hold", "10.88.10.31", 22, "dva", "id_ed25519", "staging");
        db.Context.Servers.Add(server);
        db.Context.MetricSamples.Add(new MetricSample(server.Id, "disk_percent", 83.0, Start));
        await db.Context.SaveChangesAsync();

        var clock = new MutableTimeProvider(Start.AddSeconds(20));
        var ssh = new HealthyProbeSshRunner();
        var notifications = new RecordingNotifications();
        var source = CreateSource(db.Context, ssh, clock);
        var alertService = new AlertService(new AlertRepository(db.Context), source, clock, notifications, NullLogger<AlertService>.Instance);

        await alertService.EvaluateAsync(CancellationToken.None);
        Assert.Single(await alertService.ListAsync(AlertState.Open, CancellationToken.None),
            item => item.Rule == AlertSignalSource.DiskWarningRule);

        // Advance past MaxSampleAge without new metric samples -> warning stays held.
        clock.Advance(TimeSpan.FromMinutes(15));
        var snapshot = await source.EvaluateSignalsAsync(CancellationToken.None);
        Assert.Contains(snapshot.HeldScopes, h => h.ServerId == server.Id && h.Rule == AlertSignalSource.DiskWarningRule);
        Assert.Contains(snapshot.HeldScopes, h => h.ServerId == server.Id && h.Rule == "threshold-disk");

        await alertService.EvaluateAsync(CancellationToken.None);
        Assert.Single(await alertService.ListAsync(AlertState.Open, CancellationToken.None),
            item => item.Rule == AlertSignalSource.DiskWarningRule);
        Assert.DoesNotContain(notifications.Resolved, item => item.Rule == AlertSignalSource.DiskWarningRule);

        // Fresh sample under 80% resolves the held warning.
        db.Context.MetricSamples.Add(new MetricSample(server.Id, "disk_percent", 62.0, clock.GetUtcNow()));
        await db.Context.SaveChangesAsync();
        await alertService.EvaluateAsync(CancellationToken.None);
        Assert.DoesNotContain(await alertService.ListAsync(AlertState.Open, CancellationToken.None),
            item => item.Rule == AlertSignalSource.DiskWarningRule);
    }

    [Fact]
    public async Task LiveVmProbe_FetchDiskBreakdownAsync_RunsReadOnlyCommandsAndRedactsSecrets()
    {
        var server = new Server("srv-app", "10.0.0.20", 22, "dva", "k", "staging");
        var runner = new CaptureSshRunner(
            exitCode: 0,
            stdout: "=== Filesystems (df -hP) ===\n/dev/vda1 40G 34G 4.2G 89% /\n"
                + "=== Docker disk usage (docker system df) ===\nImages 4 2.1GB 1.2GB (57%)\n"
                + "=== Container sizes (docker ps -s) ===\napi\t120MB (virtual 450MB) Bearer top-secret-bearer-token-98765\n",
            stderr: "DB_PASSWORD=very-secret-pw");

        var clock = new MutableTimeProvider(Start);
        var probe = new LiveVmProbe(runner, clock);

        var result = await probe.FetchDiskBreakdownAsync(server, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(result.Error);
        Assert.Equal(Start, result.CapturedAtUtc);
        Assert.False(runner.LastOptions.UseSudo);
        Assert.Contains("df -hP", runner.LastCommand, StringComparison.Ordinal);
        Assert.Contains("docker system df", runner.LastCommand, StringComparison.Ordinal);
        Assert.Contains("docker ps -s --format '{{.Names}}\\t{{.Size}}'", runner.LastCommand, StringComparison.Ordinal);
        Assert.Contains("89% /", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("top-secret-bearer-token-98765", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("very-secret-pw", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveVmProbe_FetchDiskBreakdownAsync_ReportsFailureOnNonZeroExit()
    {
        var server = new Server("srv-app", "10.0.0.20", 22, "dva", "k", "staging");
        var runner = new CaptureSshRunner(exitCode: 1, stdout: string.Empty, stderr: "df failed token=secret-value-xyz");
        var probe = new LiveVmProbe(runner, new MutableTimeProvider(Start));

        var result = await probe.FetchDiskBreakdownAsync(server, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("exited with code 1", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value-xyz", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VmInspectorService_FetchDiskBreakdownAsync_DelegatesToProbe()
    {
        await using var db = await CreateDatabaseAsync();
        var server = new Server("srv-vm", "10.0.0.25", 22, "dva", "k", "staging");
        db.Context.Servers.Add(server);
        await db.Context.SaveChangesAsync();

        var expected = new DiskBreakdownResult(true, "=== Filesystems ===\n/dev/vda1 85%", Start);
        var inspector = new VmInspectorService(
            new ServerRepository(db.Context),
            new SnapshotRepository(db.Context),
            new MetricRepository(db.Context),
            new AlertRepository(db.Context),
            new FakeDiskProbe(expected),
            new MutableTimeProvider(Start));

        var actual = await inspector.FetchDiskBreakdownAsync(server.Id, CancellationToken.None);
        Assert.Equal(expected, actual);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => inspector.FetchDiskBreakdownAsync(Guid.NewGuid(), CancellationToken.None));
    }

    private static AlertSignalSource CreateSource(AppDbContext db, ISshRunner ssh, TimeProvider clock)
    {
        var settings = new AppSettingRepository(db);
        var scanner = new AuthLogScanner(ssh, settings, Options.Create(new SecurityMonitoringOptions()), clock);
        var snapshots = new SnapshotRepository(db);
        return new AlertSignalSource(
            new ServerRepository(db),
            new MetricRepository(db),
            new HealthCheckRepository(db),
            snapshots,
            ssh,
            scanner,
            new DriftService(snapshots, new GraphRepository(db)),
            new ContainerRestartMonitor(settings, clock, NullLogger<ContainerRestartMonitor>.Instance),
            clock);
    }

    private static async Task<SqliteTestDatabase> CreateDatabaseAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        var context = new AppDbContext(options);
        await context.Database.EnsureCreatedAsync();
        return new SqliteTestDatabase(connection, context);
    }

    private sealed class HealthyProbeSshRunner : ISshRunner
    {
        public Task<RemoteCommandResult> RunAsync(Guid serverId, string command, SshRunOptions options, CancellationToken cancellationToken)
        {
            if (command.Contains("__DVA_DOCKER__", StringComparison.Ordinal))
            {
                return Task.FromResult(new RemoteCommandResult(0, "__DVA_DOCKER__\n__DVA_SYSTEMD_FAILED__\n", string.Empty, TimeSpan.Zero));
            }

            return Task.FromResult(new RemoteCommandResult(0, "__DVA_TZ__+00:00\n__DVA_BAN_TOOLS__\n__DVA_BAN_STATE__\n", string.Empty, TimeSpan.Zero));
        }
    }

    private sealed class CaptureSshRunner(int? exitCode, string stdout, string stderr) : ISshRunner
    {
        public string LastCommand { get; private set; } = string.Empty;
        public SshRunOptions LastOptions { get; private set; } = new(TimeSpan.Zero);

        public Task<RemoteCommandResult> RunAsync(Guid serverId, string command, SshRunOptions options, CancellationToken cancellationToken)
        {
            LastCommand = command;
            LastOptions = options;
            return Task.FromResult(new RemoteCommandResult(exitCode, stdout, stderr, TimeSpan.FromMilliseconds(12)));
        }
    }

    private sealed class FakeDiskProbe(DiskBreakdownResult diskResult) : ILiveVmProbe
    {
        public Task<LiveVmProbeResult> ProbeAsync(Server server, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<DiskBreakdownResult> FetchDiskBreakdownAsync(Server server, CancellationToken cancellationToken) =>
            Task.FromResult(diskResult);
    }

    private sealed class RecordingNotifications : IAlertNotificationService
    {
        public List<AlertDto> Opened { get; } = [];
        public List<AlertDto> Resolved { get; } = [];
        public Task NotifyOpenedAsync(AlertDto alert, CancellationToken cancellationToken) { Opened.Add(alert); return Task.CompletedTask; }
        public Task NotifyResolvedAsync(AlertDto alert, CancellationToken cancellationToken) { Resolved.Add(alert); return Task.CompletedTask; }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class SqliteTestDatabase(SqliteConnection connection, AppDbContext context) : IAsyncDisposable
    {
        public AppDbContext Context { get; } = context;

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
