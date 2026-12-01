#if MAC_SANDBOX_XPC_PROBE
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodeBadger;

// Anonymous socketpair capability passed through authenticated XPC only. No
// listener/path, endpoint selection or credential is exposed to the worker.
internal sealed class MacSandboxProviderChannel : IDisposable
{
    [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)]
    private static extern int socketpair(int domain, int type, int protocol, int[] descriptors);
    private readonly Socket _host;
    private readonly Socket _worker;
    private readonly CancellationTokenSource _stop = new();
    public int WorkerDescriptor => checked((int)_worker.Handle);
    public int Requests { get; private set; }
    public Task Completion { get; }

    public MacSandboxProviderChannel(Services.MacSandboxProviderProtocol provider)
    {
        (_host, _worker) = CreatePair();
        Completion = ServeAsync(provider);
    }
    internal static (Socket Host, Socket Worker) CreatePair()
    {
        int[] fds = [-1, -1];
        if (socketpair(1, 1, 0, fds) != 0) throw new IOException("Provider socketpair refused.");
        return (new Socket(new SafeSocketHandle((IntPtr)fds[0], true)), new Socket(new SafeSocketHandle((IntPtr)fds[1], true)));
    }

    private async Task ServeAsync(Services.MacSandboxProviderProtocol provider)
    {
        using var stream = new NetworkStream(_host, ownsSocket: false);
        try
        {
            byte[] header = new byte[8];
            uint next = 1;
            while (true)
            {
                await stream.ReadExactlyAsync(header, _stop.Token);
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(header);
                uint count = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
                if (id != next++ || id > 100 || count is 0 or > Services.MacSandboxProviderProtocol.MaximumRequestBytes)
                    throw new InvalidDataException("Provider IPC IDs/limits invalid.");
                byte[] body = new byte[checked((int)count)];
                await stream.ReadExactlyAsync(body, _stop.Token);
                Requests++;
                string reply = await provider.HandleAsync(new UTF8Encoding(false, true).GetString(body), _stop.Token);
                byte[] bytes = Encoding.UTF8.GetBytes(reply);
                if (bytes.Length is 0 or > Services.MacSandboxProviderProtocol.MaximumResponseBytes)
                    throw new InvalidDataException("Provider response exceeds IPC limits.");
                BinaryPrimitives.WriteUInt32LittleEndian(header, id);
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)bytes.Length);
                await stream.WriteAsync(header, _stop.Token);
                await stream.WriteAsync(bytes, _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch { _host.Dispose(); throw; }
    }

    public void Stop()
    {
        _stop.Cancel();
        try { _host.Shutdown(SocketShutdown.Both); } catch (SocketException) { } catch (ObjectDisposedException) { }
    }
    public void Dispose() { _stop.Cancel(); _host.Dispose(); _worker.Dispose(); }
}
#endif
