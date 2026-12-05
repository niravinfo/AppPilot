using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AppPilot.Domain.Enums;
using AppPilot.Models;
using AppPilot.Services;
using AppPilot.Services.Build;
using AppPilot.Services.HealthCheck;
using AppPilot.Services.ServiceControl;
using AppPilot.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AppPilot.Tests;

public class ServiceItemViewModelTests
{
    private const string DeclineMessage = "Administrator permission was declined. No changes were made.";

    [Fact]
    public async Task Stop_DeclinedElevation_ErrorMessageSurvivesStatusRefresh()
    {
        var harness = CreateHarness();
        harness.Controller.StopError = new InvalidOperationException(DeclineMessage);

        await harness.Main.StopServiceAsync(harness.Service);
        Assert.Equal(DeclineMessage, harness.Service.ErrorMessage);

        await harness.Main.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(ServiceStatus.Running, harness.Service.Status);
        Assert.Equal(DeclineMessage, harness.Service.ErrorMessage);
    }

    [Fact]
    public async Task Stop_DeclinedElevation_RestoresRunningStatusImmediately()
    {
        var harness = CreateHarness();
        harness.Controller.StopError = new InvalidOperationException(DeclineMessage);

        await harness.Main.StopServiceAsync(harness.Service);

        Assert.Equal(ServiceStatus.Running, harness.Service.Status);
    }

    [Fact]
    public async Task Uninstall_DeclinedElevation_ErrorMessageSurvivesStatusRefresh()
    {
        var harness = CreateHarness();
        harness.Controller.UninstallError = new InvalidOperationException(DeclineMessage);

        await harness.Service.UninstallAsync();
        Assert.Equal(DeclineMessage, harness.Service.ErrorMessage);

        await harness.Main.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(ServiceStatus.Running, harness.Service.Status);
        Assert.Equal(DeclineMessage, harness.Service.ErrorMessage);
    }

    private static Harness CreateHarness()
    {
        var config = new ManagedServiceConfig
        {
            Name = "MyWorker",
            DisplayName = "My Worker",
            Type = ServiceType.Worker,
            UseWindowsService = true
        };
        var controller = new FakeServiceController();
        var service = new ServiceItemViewModel(
            config, GroupInfo.Empty, controller,
            new FakeProcessService(), new FakeBuildService(), NullLogger.Instance);
        service.Status = ServiceStatus.Running;

        var main = new MainViewModel(
            null!, controller, new FakeProcessService(), new FakeHealthChecker(),
            NullLogger<MainViewModel>.Instance, null!, new FakeBuildService(), null!, null!);
        main.Services.Add(service);

        return new Harness(main, service, controller);
    }

    private sealed record Harness(MainViewModel Main, ServiceItemViewModel Service, FakeServiceController Controller);

    private sealed class FakeServiceController : IServiceController
    {
        public Exception? StopError { get; set; }
        public Exception? UninstallError { get; set; }
        public ServiceStatus CurrentStatus { get; set; } = ServiceStatus.Running;

        public Task<bool> InstallAsync(ManagedServiceConfig config, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> UninstallAsync(ManagedServiceConfig config, CancellationToken cancellationToken = default)
        {
            if (UninstallError != null) throw UninstallError;
            return Task.FromResult(true);
        }

        public Task<bool> StartAsync(ManagedServiceConfig config, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> StopAsync(ManagedServiceConfig config, CancellationToken cancellationToken = default)
        {
            if (StopError != null) throw StopError;
            CurrentStatus = ServiceStatus.Stopped;
            return Task.FromResult(true);
        }

        public ServiceStatus GetStatus(ManagedServiceConfig config) => CurrentStatus;
    }

    private sealed class FakeProcessService : IProcessService
    {
        public Process? Start(ManagedServiceConfig config) => null;
        public Task<bool> StopAsync(ManagedServiceConfig config, int processId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public bool IsRunning(ManagedServiceConfig config) => true;
        public int? GetProcessId(ManagedServiceConfig config) => 1;
        public ServiceStatus GetStatus(ManagedServiceConfig config) => ServiceStatus.Running;
        public string? GetPortOwner(int port) => null;
    }

    private sealed class FakeBuildService : IBuildService
    {
        public Task<int> LaunchBuildAsync(string projectPath, string displayName = "") => Task.FromResult(0);
    }

    private sealed class FakeHealthChecker : IHealthChecker
    {
        public Task<string?> CheckHealthAsync(string url) => Task.FromResult<string?>(null);
    }
}
