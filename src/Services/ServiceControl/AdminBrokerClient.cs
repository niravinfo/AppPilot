using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using AppPilot.AdminBroker;
using AppPilot.Models;

namespace AppPilot.Services.ServiceControl;

public sealed class AdminBrokerClient : IAdminBrokerClient
{
    private readonly IBrokerProcessLauncher _launcher;
    private readonly IBrokerPipeClientFactory _pipeFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Process? _broker;
    private IBrokerPipeClient? _pipe;

    public AdminBrokerClient()
        : this(new DefaultBrokerProcessLauncher(), new DefaultBrokerPipeClientFactory())
    {
    }

    public AdminBrokerClient(IBrokerProcessLauncher launcher, IBrokerPipeClientFactory pipeFactory)
    {
        _launcher = launcher;
        _pipeFactory = pipeFactory;
    }

    public async Task<AdminBrokerResult> ExecuteAsync(
        BrokerOperation operation,
        ManagedServiceConfig config,
        CancellationToken cancellationToken = default)
    {
        // Dispose() blocks the WPF dispatcher on this gate during shutdown; the gate
        // must always be released off the dispatcher or the app hangs on exit.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!BrokerProtocol.IsValidServiceName(config.Name))
                return new AdminBrokerResult(false, "invalid_service_name", false);

            // A broker that exited while idle leaves a stale pipe behind. Tear it
            // down here so this action relaunches the broker and still runs the
            // operation, instead of failing once and needing a second click.
            if (IsExited(_broker))
                Reset();

            if (_pipe == null)
            {
                var startResult = StartBroker();
                if (!startResult.Success)
                    return startResult;
            }

            var request = new BrokerRequest
            {
                Operation = operation,
                Name = config.Name,
                DisplayName = config.DisplayName,
                ExecutablePath = config.ExecutablePath,
                Arguments = config.Arguments
            };

            try
            {
                var response = await _pipe!.SendAsync(request, cancellationToken).ConfigureAwait(false);
                return new AdminBrokerResult(response.Success, response.Error, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Reset();
                throw;
            }
            catch (OperationCanceledException)
            {
                // The broker's command timeout fired without the caller cancelling.
                // Treat it like any other lost connection so the next action gets a fresh broker.
                Reset();
                return new AdminBrokerResult(
                    false,
                    "The elevated helper did not respond in time. Please retry the action.",
                    false);
            }
            catch (TimeoutException)
            {
                // ConnectAsync timed out: the helper has not become ready yet. It may
                // still be starting, so keep the pipe and broker. The next action retries
                // the same elevated helper instead of launching a second one and showing
                // another UAC prompt. A helper that never gets a connection exits on its
                // own once its 30 s listen window expires; the IsExited check at the top
                // of the next action tears it down and relaunches then.
                return new AdminBrokerResult(
                    false,
                    "The elevated helper did not become ready in time. Please retry the action.",
                    false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Reset();
                return new AdminBrokerResult(
                    false,
                    "Connection to the elevated helper was lost. Please retry the action.",
                    false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsExited(Process? process)
    {
        if (process == null)
            return false;

        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            // An elevated broker may not be queryable from the unelevated app.
            // Treat it as alive so a healthy broker is never relaunched.
            return false;
        }
    }

    private AdminBrokerResult StartBroker()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        if (string.IsNullOrWhiteSpace(sid))
            return new AdminBrokerResult(false, "Could not determine the current user.", false);

        var pipeName = BrokerProtocol.PipePrefix +
                       Environment.ProcessId.ToString() + "." + Guid.NewGuid().ToString("N");
        var exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AppPilot.AdminBroker.exe");
        if (!File.Exists(exePath))
            return new AdminBrokerResult(
                false,
                "The elevated helper AppPilot.AdminBroker.exe was not found.",
                false);

        try
        {
            _broker = _launcher.Launch(exePath, pipeName, Environment.ProcessId, sid);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new AdminBrokerResult(
                false,
                "Administrator permission was declined. No changes were made.",
                true);
        }
        catch (Exception ex)
        {
            return new AdminBrokerResult(false, $"Could not start the elevated helper: {ex.Message}", false);
        }

        if (_broker == null)
            return new AdminBrokerResult(false, "Could not start the elevated helper.", false);

        _pipe = _pipeFactory.Create(pipeName);
        return new AdminBrokerResult(true, "", false);
    }

    private void Reset()
    {
        _pipe?.Dispose();
        _pipe = null;

        if (_broker != null && _broker.Id != Environment.ProcessId)
        {
            try
            {
                if (!_broker.HasExited)
                    _broker.Kill();
            }
            catch (Exception)
            {
                // Best effort.
            }
        }

        _broker = null;
    }

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_pipe != null)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    _pipe.SendAsync(
                            new BrokerRequest { Operation = BrokerOperation.Shutdown },
                            timeout.Token)
                        .GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    // Best effort; the broker also exits when this process ends.
                }
            }

            Reset();
        }
        finally
        {
            _gate.Release();
        }
    }
}

internal sealed class DefaultBrokerProcessLauncher : IBrokerProcessLauncher
{
    public Process? Launch(string exePath, string pipeName, int clientPid, string clientSid)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        startInfo.ArgumentList.Add("--pipe");
        startInfo.ArgumentList.Add(pipeName);
        startInfo.ArgumentList.Add("--client-pid");
        startInfo.ArgumentList.Add(clientPid.ToString());
        startInfo.ArgumentList.Add("--client-sid");
        startInfo.ArgumentList.Add(clientSid);

        return Process.Start(startInfo);
    }
}

internal sealed class DefaultBrokerPipeClientFactory : IBrokerPipeClientFactory
{
    public IBrokerPipeClient Create(string pipeName) => new BrokerPipeClient(pipeName);
}
