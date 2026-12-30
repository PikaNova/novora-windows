using System.Text.Json.Nodes;
using Novora.MaintenanceCore;

namespace Novora.Updater;

internal static class ClientLaunchEvidence
{
    internal static bool Matches(JsonObject evidence, MaintenanceCheckpoint checkpoint, string version)
    {
        var status = evidence["clientLaunchStatus"]?.GetValue<string>() ?? evidence["status"]?.GetValue<string>();
        return status is "succeeded" or "failed" &&
            string.Equals(evidence["attemptId"]?.GetValue<string>(), checkpoint.AttemptId, StringComparison.OrdinalIgnoreCase) &&
            evidence["version"]?.GetValue<string>() == version &&
            evidence["buildId"]?.GetValue<string>() == checkpoint.BuildId &&
            evidence["manifestSha256"]?.GetValue<string>() == checkpoint.ManifestSha256 &&
            string.Equals(evidence["installRoot"]?.GetValue<string>(), checkpoint.InstallRoot, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(evidence["dataRoot"]?.GetValue<string>(), checkpoint.DataRoot, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(evidence["attemptRoot"]?.GetValue<string>(), checkpoint.AttemptRoot, StringComparison.OrdinalIgnoreCase);
    }
}
