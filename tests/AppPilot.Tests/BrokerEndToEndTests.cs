using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using AppPilot.AdminBroker;
using AppPilot.Services.ServiceControl;
using Xunit;

namespace AppPilot.Tests;

public class BrokerEndToEndTests
{
    [Fact]
    public async Task RealBroker_RejectsBadRequests_AndShutsDownCleanly()
    {
        var pipeName = BrokerProtocol.PipePrefix + "e2e." + Guid.NewGuid().ToString("N");
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        Assert.False(string.IsNullOrWhiteSpace(sid));

        // The broker identifies the connecting process itself and requires its image
        // to be the AppPilot.exe that sits next to the broker executable.
        string expectedImage;
        using (var process = Process.GetCurrentProcess())
        {
            expectedImage = process.MainModule?.FileName
                            ?? throw new InvalidOperationException("Current process image path is unavailable.");
        }

        var brokerTask = Program.RunAsync(
            pipeName,
            Environment.ProcessId,
            sid!,
            new AppPilotCallerValidator(expectedImage));

        using var client = new BrokerPipeClient(pipeName);

        var unknown = await client.SendAsync(
            new BrokerRequest { Operation = (BrokerOperation)99, Name = "AnyWorker" },
            CancellationToken.None);
        Assert.False(unknown.Success);
        Assert.Equal("unsupported_operation", unknown.Error);

        var invalidName = await client.SendAsync(
            new BrokerRequest { Operation = BrokerOperation.Start, Name = "bad;name" },
            CancellationToken.None);
        Assert.False(invalidName.Success);
        Assert.Equal("invalid_service_name", invalidName.Error);

        var shutdown = await client.SendAsync(
            new BrokerRequest { Operation = BrokerOperation.Shutdown },
            CancellationToken.None);
        Assert.True(shutdown.Success);

        var completed = await Task.WhenAny(brokerTask, Task.Delay(10_000));
        Assert.Equal(brokerTask, completed);
        Assert.Equal(0, await brokerTask);
    }
}
