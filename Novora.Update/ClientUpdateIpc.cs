using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Novora.Update;

[SupportedOSPlatform("windows")]
public static class ClientUpdateIpc
{
    public const string ExitForUpdate = "exit-for-update";

    public static string PipeName(string application) =>
        $"Novora.{application}.{WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName}.{Process.GetCurrentProcess().SessionId}";

    public static async Task RequestExitAsync(string application, CancellationToken token)
    {
        using var client = new NamedPipeClientStream(".", PipeName(application), PipeDirection.Out,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(1500, token);
        await using var writer = new StreamWriter(client) { AutoFlush = true };
        await writer.WriteLineAsync(ExitForUpdate);
    }
}
