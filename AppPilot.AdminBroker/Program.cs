using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace AppPilot.AdminBroker;

internal static class NativeMethods
{
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool QueryFullProcessImageName(
        IntPtr hProcess,
        int dwFlags,
        StringBuilder lpExeName,
        ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr hObject);
}

internal static class Program
{
    internal const int CallerValidationFailedExitCode = 5;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<int> Main(string[] args)
    {
        if (!TryParseArgs(args, out var pipeName, out var clientPid, out var clientSid))
            return 2;

        // The legitimate client is always the AppPilot.exe sitting next to this
        // broker. Identity passed on the command line is not trusted here.
        var expectedCaller = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AppPilot.exe");
        var validator = new AppPilotCallerValidator(expectedCaller);

        return await RunAsync(pipeName, clientPid, clientSid!, validator);
    }

    /// <summary>
    /// Hosts the broker loop. The caller validator is injected so the elevated
    /// boundary check is exercised by tests without a production backdoor.
    /// </summary>
    internal static async Task<int> RunAsync(
        string pipeName,
        int assertedClientPid,
        string clientSid,
        IBrokerCallerValidator callerValidator,
        CancellationToken cancellationToken = default)
    {
        SecurityIdentifier callerSid;
        try
        {
            callerSid = new SecurityIdentifier(clientSid);
        }
        catch (Exception)
        {
            return 2;
        }

        // Explicit rights only: the client needs to read/write the pipe, not create
        // additional pipe instances (which PipeAccessRights.ReadWrite would allow).
        var clientRights = PipeAccessRights.ReadData |
                           PipeAccessRights.WriteData |
                           PipeAccessRights.ReadAttributes |
                           PipeAccessRights.ReadExtendedAttributes |
                           PipeAccessRights.WriteAttributes |
                           PipeAccessRights.WriteExtendedAttributes |
                           PipeAccessRights.ReadPermissions |
                           PipeAccessRights.Synchronize;
        var pipeSecurity = new PipeSecurity();
        pipeSecurity.AddAccessRule(new PipeAccessRule(
            callerSid, clientRights, AccessControlType.Allow));

        await using var server = NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0, 0,
            pipeSecurity);

        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await server.WaitForConnectionAsync(connectTimeout.Token);
        }
        catch (OperationCanceledException)
        {
            return 3;
        }

        if (!TryGetClientProcessId(server, out var connectedPid) || connectedPid != assertedClientPid)
            return 4;

        // The connecting process is identified by the OS, not by command-line
        // arguments. Fail closed before reading or dispatching any request.
        if (!callerValidator.IsAllowed(connectedPid))
            return CallerValidationFailedExitCode;

        using var watchCts = new CancellationTokenSource();
        var watcher = WatchParentProcessAsync(connectedPid, server, watchCts.Token);

        using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
        using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true)
        {
            AutoFlush = true
        };

        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync();
            }
            catch (IOException)
            {
                break;
            }

            if (line == null)
                break;

            BrokerRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<BrokerRequest>(line, JsonOptions);
            }
            catch (JsonException)
            {
                request = null;
            }

            if (request == null)
            {
                await WriteResponseAsync(writer, new BrokerResponse
                {
                    Success = false,
                    Error = "invalid_request"
                });
                continue;
            }

            if (request.Operation == BrokerOperation.Shutdown)
            {
                await WriteResponseAsync(writer, new BrokerResponse { Success = true });
                break;
            }

            var response = await ServiceOperations.ExecuteAsync(request);
            await WriteResponseAsync(writer, response);
        }

        watchCts.Cancel();
        try
        {
            await watcher;
        }
        catch (OperationCanceledException)
        {
            // Expected when the parent is still alive.
        }

        return 0;
    }

    private static bool TryGetClientProcessId(NamedPipeServerStream server, out int processId)
    {
        processId = 0;
        try
        {
            var handle = server.SafePipeHandle.DangerousGetHandle();
            if (!NativeMethods.GetNamedPipeClientProcessId(handle, out var nativePid))
                return false;

            processId = unchecked((int)nativePid);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task WatchParentProcessAsync(
        int parentPid,
        NamedPipeServerStream server,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(1000, cancellationToken);

            try
            {
                using var parent = Process.GetProcessById(parentPid);
                if (!parent.HasExited)
                    continue;
            }
            catch (ArgumentException)
            {
                // Parent no longer exists.
            }
            catch (InvalidOperationException)
            {
                break;
            }

            try
            {
                server.Disconnect();
            }
            catch (Exception)
            {
                // Already disconnected.
            }
            break;
        }
    }

    private static async Task WriteResponseAsync(StreamWriter writer, BrokerResponse response)
    {
        try
        {
            await writer.WriteLineAsync(
                JsonSerializer.Serialize(response, JsonOptions));
        }
        catch (IOException)
        {
            // Client went away; the loop will exit on the next read.
        }
    }

    private static bool TryParseArgs(
        string[] args,
        out string? pipeName,
        out int clientPid,
        out string? clientSid)
    {
        pipeName = null;
        clientPid = 0;
        clientSid = null;

        for (var i = 0; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--pipe":
                    pipeName = args[i + 1];
                    break;
                case "--client-pid":
                    if (!int.TryParse(args[i + 1], out clientPid))
                        return false;
                    break;
                case "--client-sid":
                    clientSid = args[i + 1];
                    break;
                default:
                    return false;
            }
        }

        return !string.IsNullOrWhiteSpace(pipeName) &&
               clientPid > 0 &&
               !string.IsNullOrWhiteSpace(clientSid);
    }
}
