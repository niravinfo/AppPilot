using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AppPilot.AdminBroker;
using AppPilot.Models;
using AppPilot.Services.ServiceControl;
using Xunit;

namespace AppPilot.Tests;

public class AdminBrokerClientTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task SendAsync_ReturnsBrokerResponse()
    {
        var pipeName = "AppPilot.AdminBroker.Test." + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };

            var line = await reader.ReadLineAsync();
            var request = JsonSerializer.Deserialize<BrokerRequest>(line!, JsonOptions);

            Assert.NotNull(request);
            Assert.Equal(BrokerOperation.Start, request.Operation);
            Assert.Equal("MyWorker", request.Name);

            await writer.WriteLineAsync(JsonSerializer.Serialize(
                new BrokerResponse { Success = true }, JsonOptions));
        });

        using var client = new BrokerPipeClient(pipeName);
        var response = await client.SendAsync(
            new BrokerRequest { Operation = BrokerOperation.Start, Name = "MyWorker" },
            CancellationToken.None);

        Assert.True(response.Success);
        await serverTask;
    }

    [Fact]
    public async Task SendAsync_WaitsForSlowBrokerStartup()
    {
        // The broker listens for 30 s after its own cold start. A 10 s client
        // window can expire while the broker is still initializing.
        var pipeName = "AppPilot.AdminBroker.Test." + Guid.NewGuid().ToString("N");
        using var serverCts = new CancellationTokenSource();

        var serverTask = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(12), serverCts.Token);
            await using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await server.WaitForConnectionAsync(serverCts.Token);
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };

            await reader.ReadLineAsync();
            await writer.WriteLineAsync(JsonSerializer.Serialize(
                new BrokerResponse { Success = true }, JsonOptions));
        });

        using var client = new BrokerPipeClient(pipeName);
        try
        {
            var response = await client.SendAsync(
                new BrokerRequest { Operation = BrokerOperation.Start, Name = "MyWorker" },
                CancellationToken.None);

            Assert.True(response.Success);
            await serverTask;
        }
        finally
        {
            serverCts.Cancel();
        }
    }

    [Fact]
    public async Task PipeFailure_ResetsBroker()
    {
        var failingPipe = new FakePipe(() => throw new IOException("pipe closed"));
        var workingPipe = new FakePipe(() => new BrokerResponse { Success = true });
        var factory = new FakePipeFactory(failingPipe, workingPipe);
        var launcher = new FakeLauncher(() => Process.GetCurrentProcess());

        using var client = new AdminBrokerClient(launcher, factory);
        var config = new ManagedServiceConfig { Name = "MyWorker", DisplayName = "My Worker" };

        var first = await client.ExecuteAsync(BrokerOperation.Start, config, CancellationToken.None);
        var second = await client.ExecuteAsync(BrokerOperation.Start, config, CancellationToken.None);

        Assert.False(first.Success);
        Assert.True(second.Success);
        Assert.Equal(2, factory.CreateCount);
        Assert.Equal(2, launcher.Calls);
    }

    [Fact]
    public async Task BrokerExitedBetweenActions_RelaunchesWithinSameAction()
    {
        // Establish a working broker, let it die while idle, then verify the
        // next action relaunches it and still executes instead of failing once.
        using var dyingBroker = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start the stand-in broker.");
        var launchCount = 0;
        var launcher = new FakeLauncher(() =>
            Interlocked.Increment(ref launchCount) == 1
                ? dyingBroker
                : Process.GetCurrentProcess());

        var sendCount = 0;
        var usedPipe = new FakePipe(() =>
            Interlocked.Increment(ref sendCount) == 1
                ? new BrokerResponse { Success = true }
                : throw new IOException("pipe closed"));
        var freshPipe = new FakePipe(() => new BrokerResponse { Success = true });
        var factory = new FakePipeFactory(usedPipe, freshPipe);

        using var client = new AdminBrokerClient(launcher, factory);
        var config = new ManagedServiceConfig { Name = "MyWorker" };

        var first = await client.ExecuteAsync(
            BrokerOperation.Start, config, CancellationToken.None);
        Assert.True(first.Success);

        Assert.True(dyingBroker.WaitForExit(10_000), "Stand-in broker should exit while idle.");
        var second = await client.ExecuteAsync(
            BrokerOperation.Start, config, CancellationToken.None);

        Assert.True(second.Success);
        Assert.Equal(2, launcher.Calls);
        Assert.Equal(2, factory.CreateCount);
    }

    [Fact]
    public async Task CanceledElevation_IsReportedWithoutStartingPipe()
    {
        var factory = new FakePipeFactory();
        var launcher = new FakeLauncher(() => throw new Win32Exception(1223));

        using var client = new AdminBrokerClient(launcher, factory);
        var config = new ManagedServiceConfig { Name = "MyWorker", DisplayName = "My Worker" };

        var result = await client.ExecuteAsync(BrokerOperation.Install, config, CancellationToken.None);

        Assert.True(result.WasCancelled);
        Assert.False(result.Success);
        Assert.Contains("declined", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, factory.CreateCount);
    }

    [Fact]
    public async Task InvalidServiceName_DoesNotStartBroker()
    {
        var factory = new FakePipeFactory();
        var launcher = new FakeLauncher(() => Process.GetCurrentProcess());
        using var client = new AdminBrokerClient(launcher, factory);
        var config = new ManagedServiceConfig { Name = "bad;name" };

        var result = await client.ExecuteAsync(BrokerOperation.Start, config, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("invalid_service_name", result.Error, StringComparison.Ordinal);
        Assert.Equal(0, launcher.Calls);
    }

    [Fact]
    public async Task Cancellation_ResetsBroker()
    {
        var cts = new CancellationTokenSource();
        var cancelingPipe = new FakePipe(() =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var workingPipe = new FakePipe(() => new BrokerResponse { Success = true });
        var factory = new FakePipeFactory(cancelingPipe, workingPipe);
        var launcher = new FakeLauncher(() => Process.GetCurrentProcess());
        using var client = new AdminBrokerClient(launcher, factory);
        var config = new ManagedServiceConfig { Name = "MyWorker" };

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => client.ExecuteAsync(BrokerOperation.Start, config, cts.Token));
        var second = await client.ExecuteAsync(
            BrokerOperation.Start, config, CancellationToken.None);

        Assert.True(second.Success);
        Assert.Equal(2, factory.CreateCount);
    }

    [Fact]
    public async Task TimeoutCancellation_ResetsBrokerAndReturnsClearError()
    {
        using var timeoutCts = new CancellationTokenSource();
        var timingOutPipe = new FakePipe(() => throw new OperationCanceledException(timeoutCts.Token));
        var workingPipe = new FakePipe(() => new BrokerResponse { Success = true });
        var factory = new FakePipeFactory(timingOutPipe, workingPipe);
        var launcher = new FakeLauncher(() => Process.GetCurrentProcess());
        using var client = new AdminBrokerClient(launcher, factory);
        var config = new ManagedServiceConfig { Name = "MyWorker" };

        var first = await client.ExecuteAsync(BrokerOperation.Start, config, CancellationToken.None);
        var second = await client.ExecuteAsync(BrokerOperation.Start, config, CancellationToken.None);

        Assert.False(first.Success);
        Assert.Contains("did not respond", first.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(second.Success);
        Assert.Equal(2, factory.CreateCount);
    }

    [Fact]
    public async Task ConnectTimeout_ReportsNotReady_AndLeavesBrokerRunning()
    {
        // A connect timeout means the helper has not become ready, not that the
        // connection was lost. Killing it here would abort a cold start.
        using var broker = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start the stand-in broker process.");

        var timingOutPipe = new FakePipe(() => throw new TimeoutException());
        var workingPipe = new FakePipe(() => new BrokerResponse { Success = true });
        var factory = new FakePipeFactory(timingOutPipe, workingPipe);
        var launcher = new FakeLauncher(() => broker);
        using var client = new AdminBrokerClient(launcher, factory);
        var config = new ManagedServiceConfig { Name = "MyWorker" };

        try
        {
            var first = await client.ExecuteAsync(BrokerOperation.Start, config, CancellationToken.None);

            Assert.False(first.Success);
            Assert.Contains("did not become ready", first.Error, StringComparison.OrdinalIgnoreCase);
            broker.WaitForExit(1000);
            Assert.False(broker.HasExited,
                "A broker that is merely still starting must not be killed on connect timeout");
        }
        finally
        {
            if (!broker.HasExited)
                broker.Kill();
        }
    }

    [Fact]
    public async Task ConnectTimeout_RetriesSameBrokerInsteadOfReprompting()
    {
        // A connect timeout can leave a slow-starting broker alive. The retry
        // must attach to that same helper: launching another one would trigger
        // a second UAC prompt in the same session.
        var sendCount = 0;
        var retryPipe = new FakePipe(() =>
            Interlocked.Increment(ref sendCount) == 1
                ? throw new TimeoutException()
                : new BrokerResponse { Success = true });
        var unusedFreshPipe = new FakePipe(() => new BrokerResponse { Success = true });
        var factory = new FakePipeFactory(retryPipe, unusedFreshPipe);
        var launcher = new FakeLauncher(() => Process.GetCurrentProcess());
        using var client = new AdminBrokerClient(launcher, factory);
        var config = new ManagedServiceConfig { Name = "MyWorker" };

        var first = await client.ExecuteAsync(BrokerOperation.Start, config, CancellationToken.None);
        var second = await client.ExecuteAsync(BrokerOperation.Start, config, CancellationToken.None);

        Assert.False(first.Success);
        Assert.Contains("did not become ready", first.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(second.Success);
        Assert.Equal(1, launcher.Calls);
        Assert.Equal(1, factory.CreateCount);
    }

    [Fact]
    public async Task ConnectTimeout_BrokerExitedBeforeRetry_RelaunchesOnNextAction()
    {
        // Retaining the broker is only valid while it is still alive. Once its
        // listen window has expired and it has exited, the next action starts a
        // fresh helper.
        using var dyingBroker = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start the stand-in broker process.");
        var launchCount = 0;
        var launcher = new FakeLauncher(() =>
            Interlocked.Increment(ref launchCount) == 1
                ? dyingBroker
                : Process.GetCurrentProcess());

        var timingOutPipe = new FakePipe(() => throw new TimeoutException());
        var freshPipe = new FakePipe(() => new BrokerResponse { Success = true });
        var factory = new FakePipeFactory(timingOutPipe, freshPipe);
        using var client = new AdminBrokerClient(launcher, factory);
        var config = new ManagedServiceConfig { Name = "MyWorker" };

        var first = await client.ExecuteAsync(BrokerOperation.Start, config, CancellationToken.None);
        Assert.False(first.Success);
        Assert.True(dyingBroker.WaitForExit(10_000), "Stand-in broker should exit while idle.");
        var second = await client.ExecuteAsync(BrokerOperation.Start, config, CancellationToken.None);

        Assert.True(second.Success);
        Assert.Equal(2, launcher.Calls);
        Assert.Equal(2, factory.CreateCount);
    }

    [Fact]
    public async Task Dispose_WaitsForInFlightCall()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipe = new BlockingPipe(entered, release);
        var factory = new FakePipeFactory(pipe);
        var launcher = new FakeLauncher(() => Process.GetCurrentProcess());
        var client = new AdminBrokerClient(launcher, factory);
        var config = new ManagedServiceConfig { Name = "MyWorker" };

        var execute = Task.Run(() => client.ExecuteAsync(
            BrokerOperation.Start, config, CancellationToken.None));
        await entered.Task;

        var dispose = Task.Run(() => client.Dispose());
        await Task.Delay(100);
        Assert.False(dispose.IsCompleted, "Dispose must not tear down the pipe mid-request");

        release.SetResult();
        await dispose;
        var result = await execute;

        Assert.True(result.Success);
    }

    [Fact]
    public async Task Dispose_OnDispatcherThread_DoesNotDeadlockWithInFlightCall()
    {
        var pipeName = "AppPilot.AdminBroker.Test." + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        var requestReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var respond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };
            await reader.ReadLineAsync();
            requestReceived.TrySetResult();
            await respond.Task;
            await writer.WriteLineAsync(JsonSerializer.Serialize(
                new BrokerResponse { Success = true }, JsonOptions));
        });

        var context = new SingleThreadSynchronizationContext();
        var dispatcher = new Thread(context.Run) { IsBackground = true, Name = "TestDispatcher" };
        dispatcher.Start();

        var client = new AdminBrokerClient(
            new FakeLauncher(() => Process.GetCurrentProcess()),
            new FakePipeFactory(new BrokerPipeClient(pipeName)));
        var config = new ManagedServiceConfig { Name = "MyWorker" };

        Task<AdminBrokerResult>? execute = null;
        var executeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ =>
        {
            execute = client.ExecuteAsync(BrokerOperation.Start, config, CancellationToken.None);
            executeStarted.TrySetResult();
        }, null);

        await executeStarted.Task;
        await requestReceived.Task;

        var disposeDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ =>
        {
            client.Dispose(); // emulates _host.Dispose() inside WPF OnExit on the UI thread
            disposeDone.TrySetResult();
        }, null);

        var early = await Task.WhenAny(disposeDone.Task, Task.Delay(150)) == disposeDone.Task;
        Assert.False(early, "Dispose must wait for the in-flight call");

        respond.TrySetResult();
        var completed = await Task.WhenAny(disposeDone.Task, Task.Delay(3000)) == disposeDone.Task;
        Assert.True(completed,
            "Dispose deadlocked: it blocked the dispatcher whose continuation releases the gate");
        Assert.True((await execute!).Success);

        context.Stop();
        await serverTask;
    }

    private sealed class SingleThreadSynchronizationContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback, object?)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public void Run()
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                callback(state);
        }

        public void Stop() => _queue.CompleteAdding();
    }

    private sealed class BlockingPipe : IBrokerPipeClient
    {
        private readonly TaskCompletionSource _entered;
        private readonly TaskCompletionSource _release;
        private int _calls;

        public BlockingPipe(TaskCompletionSource entered, TaskCompletionSource release)
        {
            _entered = entered;
            _release = release;
        }

        public async Task<BrokerResponse> SendAsync(BrokerRequest request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                _entered.TrySetResult();
                await _release.Task;
            }

            return new BrokerResponse { Success = true };
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeLauncher : IBrokerProcessLauncher
    {
        private readonly Func<Process> _start;

        public FakeLauncher(Func<Process> start) => _start = start;

        public int Calls { get; private set; }

        public Process? Launch(string exePath, string pipeName, int clientPid, string clientSid)
        {
            Calls++;
            return _start();
        }
    }

    private sealed class FakePipeFactory : IBrokerPipeClientFactory
    {
        private readonly Queue<IBrokerPipeClient> _clients;

        public FakePipeFactory(params IBrokerPipeClient[] clients) => _clients = new Queue<IBrokerPipeClient>(clients);

        public int CreateCount { get; private set; }

        public IBrokerPipeClient Create(string pipeName)
        {
            CreateCount++;
            return _clients.Dequeue();
        }
    }

    private sealed class FakePipe : IBrokerPipeClient
    {
        private readonly Func<BrokerResponse> _send;

        public FakePipe(Func<BrokerResponse> send) => _send = send;

        public Task<BrokerResponse> SendAsync(BrokerRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(_send());

        public void Dispose()
        {
        }
    }
}
