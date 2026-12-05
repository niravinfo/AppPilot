using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Threading.Tasks;
using AppPilot.AdminBroker;
using Xunit;

namespace AppPilot.Tests;

public class ServiceOperationsTests
{
    [Fact]
    public async Task StartAsync_ScFailure_ReturnsErrorWithoutWaiting()
    {
        var request = new BrokerRequest
        {
            Operation = BrokerOperation.Start,
            Name = "MyWorker",
            DisplayName = "My Worker"
        };
        var stopwatch = Stopwatch.StartNew();

        var result = await ServiceOperations.ExecuteAsync(
            request,
            _ => ServiceControllerStatus.Stopped,
            _ => Task.FromResult((false, "access denied")));

        stopwatch.Stop();
        Assert.False(result.Success);
        Assert.Contains("access denied", result.Error, StringComparison.Ordinal);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), "sc.exe failure was not surfaced immediately");
    }

    [Fact]
    public async Task StopAsync_MissingService_ReturnsFailure()
    {
        var request = new BrokerRequest
        {
            Operation = BrokerOperation.Stop,
            Name = "MissingWorker"
        };
        var runScCalled = false;

        var result = await ServiceOperations.ExecuteAsync(
            request,
            _ => null,
            _ =>
            {
                runScCalled = true;
                return Task.FromResult((true, ""));
            });

        Assert.False(result.Success);
        Assert.Contains("service_not_found", result.Error, StringComparison.Ordinal);
        Assert.False(runScCalled);
    }

    [Fact]
    public async Task RunScAsync_LaunchesScFromAbsoluteSystemPath()
    {
        ProcessStartInfo? launched = null;
        Func<ProcessStartInfo, Process?> start = info =>
        {
            launched = info;
            return Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c exit 0",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
        };

        var result = await ServiceOperations.RunScAsync(new[] { "start", "AnyWorker" }, start);

        Assert.True(result.Success);
        Assert.NotNull(launched);
        Assert.True(Path.IsPathRooted(launched!.FileName), "sc.exe must be launched by absolute path");
        Assert.Equal("sc.exe", Path.GetFileName(launched.FileName));
        Assert.True(Path.IsPathRooted(launched.WorkingDirectory),
            "sc.exe must not inherit an untrusted working directory");
        Assert.Equal(Path.GetDirectoryName(launched.FileName), launched.WorkingDirectory);
    }

    [Fact]
    public async Task RunScAsync_HungProcess_ReturnsTimeoutFailureAndKillsProcess()
    {
        var launchedPid = 0;
        Func<ProcessStartInfo, Process?> start = _ =>
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c ping -n 30 127.0.0.1",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            launchedPid = process!.Id;
            return process;
        };

        var stopwatch = Stopwatch.StartNew();
        var result = await ServiceOperations.RunScAsync(
            new[] { "start", "AnyWorker" }, start, timeoutSeconds: 2);
        stopwatch.Stop();

        Assert.False(result.Success);
        Assert.Contains("timed out", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            "Hung sc.exe was not killed promptly");

        var stillRunning = false;
        try
        {
            using var survivor = Process.GetProcessById(launchedPid);
            stillRunning = !survivor.HasExited;
        }
        catch (ArgumentException)
        {
            // The process is gone.
        }
        Assert.False(stillRunning, "Hung process was left running");
    }
}
