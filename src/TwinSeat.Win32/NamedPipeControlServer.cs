using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using TwinSeat.Core.Services;

namespace TwinSeat.Win32;

/// <summary>
/// User-SID ACL-restricted Named Pipe IPC between Host-agent (--host) and Seat-agent (--seat).
/// </summary>
public sealed class NamedPipeControlServer(string pipeName = TwinSeatPaths.PipeName) : IDisposable
{
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public bool IsConnected { get; private set; }
    public DateTimeOffset? LastHeartbeatUtc { get; private set; }

    public void Start(Func<string, Task<string>> onCommand)
    {
        if (_loopTask is not null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _loopTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var security = CreateCurrentUserPipeSecurity();
                    await using var server = NamedPipeServerStreamAcl.Create(
                        pipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        inBufferSize: 4096,
                        outBufferSize: 4096,
                        pipeSecurity: security);

                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                    IsConnected = true;

                    using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                    using var writer = new StreamWriter(server, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

                    while (server.IsConnected && !token.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                        if (line is null) break;
                        LastHeartbeatUtc = DateTimeOffset.UtcNow;
                        var reply = await onCommand(line).ConfigureAwait(false);
                        await writer.WriteLineAsync(reply).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(500, token).ConfigureAwait(false);
                }
                finally
                {
                    IsConnected = false;
                }
            }
        }, token);
    }

    public static async Task<string?> SendCommandAsync(string command, string pipeName = TwinSeatPaths.PipeName, int timeoutMs = 1500)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeoutMs).ConfigureAwait(false);
            using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync(command).ConfigureAwait(false);
            return await reader.ReadLineAsync().ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static PipeSecurity CreateCurrentUserPipeSecurity()
    {
        var security = new PipeSecurity();
        var userSid = WindowsIdentity.GetCurrent().User;
        if (userSid is not null)
        {
            security.AddAccessRule(new PipeAccessRule(
                userSid,
                PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
                AccessControlType.Allow));
        }
        return security;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
    }
}
