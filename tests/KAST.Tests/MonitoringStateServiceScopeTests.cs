using KAST.Core.Interfaces;
using KAST.Core.Models;
using KAST.Infrastructure.Data;
using KAST.UI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;

namespace KAST.Tests;

/// <summary>
/// Regression tests for #113: the circuit-scoped monitoring poll must not
/// reuse the circuit's scoped <see cref="IServerInstanceService"/> or
/// <see cref="KastDbContext"/> while UI actions use them concurrently.
/// </summary>
public class MonitoringStateServiceScopeTests
{
    private sealed class ScopeMarker
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    private sealed class PollRecorder
    {
        public TaskCompletionSource<(Guid Marker, KastDbContext Db)> ServerSeen { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<(Guid Marker, KastDbContext Db)> MonitoringSeen { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var databaseName = "monitoring-scope-" + Guid.NewGuid().ToString("N");
        services.AddDbContext<KastDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddScoped<ScopeMarker>();
        services.AddSingleton<PollRecorder>();

        services.AddScoped<IServerInstanceService>(sp =>
        {
            var db = sp.GetRequiredService<KastDbContext>();
            var marker = sp.GetRequiredService<ScopeMarker>();
            var recorder = sp.GetRequiredService<PollRecorder>();
            var service = Substitute.For<IServerInstanceService>();
            service.GetAllInstancesAsync(Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    recorder.ServerSeen.TrySetResult((marker.Id, db));
                    return Task.FromResult<IReadOnlyList<ServerInstance>>([]);
                });
            return service;
        });

        services.AddScoped<IMonitoringService>(sp =>
        {
            var db = sp.GetRequiredService<KastDbContext>();
            var marker = sp.GetRequiredService<ScopeMarker>();
            var recorder = sp.GetRequiredService<PollRecorder>();
            var service = Substitute.For<IMonitoringService>();
            service.GetHostMetricsAsync(Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    recorder.MonitoringSeen.TrySetResult((marker.Id, db));
                    return Task.FromResult(new HostMetrics());
                });
            service.GetAllInstanceMetricsAsync(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<InstanceMetrics>>([]));
            return service;
        });

        services.AddHealthChecks();
        services.AddScoped<MonitoringStateService>();
        return services.BuildServiceProvider();
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, TimeSpan timeout)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeout));
        Assert.Same(task, completed);
        return await task;
    }

    [Fact]
    public async Task PollingUsesFreshScopeAndDbContext_NotCircuitScope()
    {
        await using var provider = BuildProvider();
        var recorder = provider.GetRequiredService<PollRecorder>();
        await using var circuitScope = provider.CreateAsyncScope();
        var circuitMarker = circuitScope.ServiceProvider.GetRequiredService<ScopeMarker>().Id;
        var circuitDb = circuitScope.ServiceProvider.GetRequiredService<KastDbContext>();
        var state = circuitScope.ServiceProvider.GetRequiredService<MonitoringStateService>();

        state.EnsureStarted();
        var timeout = TimeSpan.FromSeconds(10);
        var serverSeen = await WaitAsync(recorder.ServerSeen.Task, timeout);
        var monitoringSeen = await WaitAsync(recorder.MonitoringSeen.Task, timeout);

        Assert.NotEqual(circuitMarker, serverSeen.Marker);
        Assert.NotEqual(circuitMarker, monitoringSeen.Marker);
        Assert.NotSame(circuitDb, serverSeen.Db);
        Assert.NotSame(circuitDb, monitoringSeen.Db);
    }
}
