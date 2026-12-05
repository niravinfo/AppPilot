using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AppPilot.AdminBroker;

namespace AppPilot.Services.ServiceControl;

public sealed class BrokerPipeClient : IBrokerPipeClient
{
    // The elevated helper listens for 30 s after its own cold start. Keep the
    // client window longer so a slow startup is not mistaken for a dead helper.
    private const int ConnectTimeoutMs = 35_000;
    // Uninstall can take ~80 s in the broker (sc stop 25 s + wait for Stopped
    // 30 s + sc delete 25 s). Stay above that so the client never gives up and
    // reports failure while the broker can still finish removing the service.
    private const int CommandTimeoutSeconds = 120;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _pipeName;
    private NamedPipeClientStream? _stream;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public BrokerPipeClient(string pipeName) => _pipeName = pipeName;

    public async Task<BrokerResponse> SendAsync(BrokerRequest request, CancellationToken cancellationToken)
    {
        // Callers run on the UI thread; pipe continuations must not be posted back to it.
        try
        {
            if (_stream == null)
            {
                _stream = new NamedPipeClientStream(
                    ".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await _stream.ConnectAsync(ConnectTimeoutMs, cancellationToken).ConfigureAwait(false);

                _reader = new StreamReader(_stream, Encoding.UTF8, leaveOpen: true);
                _writer = new StreamWriter(_stream, new UTF8Encoding(false), 1024, leaveOpen: true)
                {
                    AutoFlush = true
                };
            }

            var json = JsonSerializer.Serialize(request, JsonOptions);
            await _writer!.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(CommandTimeoutSeconds));
            var line = await _reader!.ReadLineAsync(timeout.Token).ConfigureAwait(false);

            if (line == null)
                throw new IOException("The elevated helper returned no response.");

            return JsonSerializer.Deserialize<BrokerResponse>(line, JsonOptions)
                   ?? throw new IOException("The elevated helper returned an invalid response.");
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    public void Dispose() => Disconnect();

    private void Disconnect()
    {
        // A rejected or crashed broker can close the pipe while the writer still
        // has a buffered flush pending. Cleanup must not mask the original error
        // or escape from Dispose().
        DisposeQuietly(_writer);
        DisposeQuietly(_reader);
        DisposeQuietly(_stream);
        _writer = null;
        _reader = null;
        _stream = null;
    }

    private static void DisposeQuietly(IDisposable? disposable)
    {
        try
        {
            disposable?.Dispose();
        }
        catch (IOException)
        {
            // The peer is gone; nothing left to flush.
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }
}
