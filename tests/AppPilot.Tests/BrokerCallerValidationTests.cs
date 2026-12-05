using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using AppPilot.AdminBroker;
using AppPilot.Services.ServiceControl;
using Xunit;

namespace AppPilot.Tests;

public class BrokerCallerValidationTests
{
    [Fact]
    public void CallerValidator_AllowsProcessRunningFromExpectedImage()
    {
        var validator = new AppPilotCallerValidator(GetCurrentImagePath());

        Assert.True(validator.IsAllowed(Environment.ProcessId));
    }

    [Fact]
    public void CallerValidator_RejectsProcessRunningFromDifferentImage()
    {
        var unexpected = Path.Combine(Path.GetTempPath(), "not-apppilot.exe");
        var validator = new AppPilotCallerValidator(unexpected);

        Assert.False(validator.IsAllowed(Environment.ProcessId));
    }

    [Fact]
    public void CallerValidator_RejectsProcessThatCannotBeOpened()
    {
        var validator = new AppPilotCallerValidator(GetCurrentImagePath());

        Assert.False(validator.IsAllowed(int.MaxValue));
    }

    [Fact]
    public async Task Broker_RejectsConnectionFromProcessWithUnexpectedImage()
    {
        var pipeName = BrokerProtocol.PipePrefix + "validation." + Guid.NewGuid().ToString("N");
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        Assert.False(string.IsNullOrWhiteSpace(sid));

        var unexpected = Path.Combine(Path.GetTempPath(), "not-apppilot.exe");
        var validator = new AppPilotCallerValidator(unexpected);

        var brokerTask = Program.RunAsync(pipeName, Environment.ProcessId, sid!, validator);

        using var client = new BrokerPipeClient(pipeName);
        await Assert.ThrowsAsync<IOException>(() => client.SendAsync(
            new BrokerRequest { Operation = BrokerOperation.Start, Name = "AnyWorker" },
            CancellationToken.None));

        Assert.Equal(Program.CallerValidationFailedExitCode, await brokerTask);
    }

    [Fact]
    public async Task BrokerPipeClient_DisposeAfterBrokerDisconnect_DoesNotThrow()
    {
        var pipeName = BrokerProtocol.PipePrefix + "dispose." + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            server.Dispose();
        });

        var client = new BrokerPipeClient(pipeName);
        await Assert.ThrowsAsync<IOException>(() => client.SendAsync(
            new BrokerRequest { Operation = BrokerOperation.Shutdown }, CancellationToken.None));
        await serverTask;

        var exception = Record.Exception(() => client.Dispose());
        Assert.Null(exception);
    }

    private static string GetCurrentImagePath()
    {
        using var process = Process.GetCurrentProcess();
        return process.MainModule?.FileName
               ?? throw new InvalidOperationException("Current process image path is unavailable.");
    }
}
