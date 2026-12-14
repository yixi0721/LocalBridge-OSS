using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

namespace LocalBridge.Windows;

internal sealed class WindowsActivation : IDisposable
{
    // A serialized Windows command line can grow to six bytes per UTF-16 code unit.
    private const int MaxRequestBytes = 256 * 1024;
    private readonly string _pipeName;
    private readonly Mutex? _primary;
    private readonly CancellationTokenSource _stop = new();
    private Task? _listener;

    internal WindowsActivation(string scope)
    {
        _pipeName = $"LocalBridge.Activation.{scope}";
        var mutex = new Mutex(false, $"Local\\{_pipeName}", out var created);
        if (created) _primary = mutex;
        else mutex.Dispose();
    }

    public bool IsPrimary => _primary is not null;

    public static WindowsActivation Open()
    {
        using var user = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        return new($"{user.User!.Value}.{process.SessionId}");
    }

    public static bool TryParse(string[] args, out string[] paths, out bool background)
    {
        paths = [];
        background = args is ["--background"];
        if (args.Length == 0 || background) return true;
        if (args is not ["--send", _, ..]) return false;
        paths = args[1..];
        return ValidPaths(paths);
    }

    public async Task<bool> ForwardAsync(string[] paths)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server)) AllowSetForegroundWindow(server);
            var body = JsonSerializer.SerializeToUtf8Bytes(paths);
            if (body.Length > MaxRequestBytes) return false;
            var length = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(length, body.Length);
            await pipe.WriteAsync(length, timeout.Token).ConfigureAwait(false);
            await pipe.WriteAsync(body, timeout.Token).ConfigureAwait(false);
            var accepted = new byte[1];
            await pipe.ReadExactlyAsync(accepted, timeout.Token).ConfigureAwait(false);
            return accepted[0] == 1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    public void Listen(Func<string[], Task<bool>> activate)
    {
        var stop = _stop.Token;
        _listener = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    var length = new byte[sizeof(int)];
                    await pipe.ReadExactlyAsync(length, timeout.Token).ConfigureAwait(false);
                    var size = BinaryPrimitives.ReadInt32LittleEndian(length);
                    if (size is <= 0 or > MaxRequestBytes) continue;
                    var body = new byte[size];
                    await pipe.ReadExactlyAsync(body, timeout.Token).ConfigureAwait(false);
                    var accepted = JsonSerializer.Deserialize<string[]>(body) is { } paths && ValidPaths(paths) &&
                        await activate(paths).WaitAsync(timeout.Token).ConfigureAwait(false);
                    await pipe.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or JsonException or OperationCanceledException) { }
            }
        }, stop);
    }

    private static bool ValidPaths(string[] paths) => paths.All(path =>
        path is { Length: > 0 } && path.IndexOf('\0') < 0 && Path.IsPathFullyQualified(path));

    public void Dispose()
    {
        _stop.Cancel();
        if (_listener is { } listener) _ = listener.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
        else _stop.Dispose();
        _primary?.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
