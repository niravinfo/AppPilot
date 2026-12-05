using System;
using System.Reflection;
using AppPilot.AdminBroker;
using AppPilot.Services.ServiceControl;
using Xunit;

namespace AppPilot.Tests;

public class BrokerTimeoutTests
{
    [Fact]
    public void ClientCommandTimeout_ExceedsBrokerUninstallWorstCase()
    {
        // Uninstall runs three bounded steps: sc stop, wait for Stopped, sc delete.
        var scTimeout = ReadConstant<int>(typeof(ServiceOperations), "ScTimeoutSeconds");
        var waitTimeout = ReadConstant<int>(typeof(ServiceOperations), "TimeoutSeconds");
        var brokerWorstCase = scTimeout * 2 + waitTimeout;

        var clientTimeout = ReadConstant<int>(typeof(BrokerPipeClient), "CommandTimeoutSeconds");

        Assert.True(
            clientTimeout > brokerWorstCase,
            $"Client command timeout ({clientTimeout}s) must exceed the broker's " +
            $"uninstall worst case ({brokerWorstCase}s), otherwise the client reports " +
            "failure while the broker can still complete 'sc delete'.");
    }

    private static T ReadConstant<T>(Type type, string name)
    {
        var field = type.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
                    ?? throw new InvalidOperationException($"{type.Name}.{name} was not found.");
        return (T)field.GetRawConstantValue()!;
    }
}
