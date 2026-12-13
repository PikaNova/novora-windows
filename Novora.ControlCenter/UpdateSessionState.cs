using System.Text.Json.Serialization;

namespace Novora.ControlCenter;

public sealed record UpdateOperationState(
    [property: JsonPropertyName("item")]
    string Item,
    [property: JsonPropertyName("phase")]
    string Phase,
    [property: JsonPropertyName("progress")]
    double Progress,
    [property: JsonPropertyName("progressIndeterminate")]
    bool ProgressIndeterminate,
    [property: JsonPropertyName("canCancel")]
    bool CanCancel);

public sealed record UpdateHistoryState(
    [property: JsonPropertyName("heading")]
    string Heading,
    [property: JsonPropertyName("metadata")]
    string Metadata,
    [property: JsonPropertyName("detail")]
    string Detail);

public sealed record UpdateSessionState(
    [property: JsonPropertyName("currentVersion")]
    string CurrentVersion,
    [property: JsonPropertyName("channel")]
    string Channel,
    [property: JsonPropertyName("channelStatus")]
    string ChannelStatus,
    [property: JsonPropertyName("trustHint")]
    string TrustHint,
    [property: JsonPropertyName("resultTitle")]
    string ResultTitle,
    [property: JsonPropertyName("resultHint")]
    string ResultHint,
    [property: JsonPropertyName("releaseNotes")]
    string ReleaseNotes,
    [property: JsonPropertyName("progress")]
    double Progress,
    [property: JsonPropertyName("progressIndeterminate")]
    bool ProgressIndeterminate,
    [property: JsonPropertyName("progressText")]
    string ProgressText,
    [property: JsonPropertyName("busy")]
    bool Busy,
    [property: JsonPropertyName("canCheck")]
    bool CanCheck,
    [property: JsonPropertyName("canDownload")]
    bool CanDownload,
    [property: JsonPropertyName("canInstall")]
    bool CanInstall,
    [property: JsonPropertyName("canLater")]
    bool CanLater,
    [property: JsonPropertyName("canSetup")]
    bool CanSetup,
    [property: JsonPropertyName("canImport")]
    bool CanImport,
    [property: JsonPropertyName("canCancel")]
    bool CanCancel,
    [property: JsonPropertyName("historyVisible")]
    bool HistoryVisible,
    [property: JsonPropertyName("history")]
    IReadOnlyList<UpdateHistoryState> History,
    [property: JsonPropertyName("telemetryOptIn")]
    bool TelemetryOptIn,
    [property: JsonPropertyName("telemetryStatus")]
    string TelemetryStatus,
    [property: JsonPropertyName("operation")]
    UpdateOperationState? Operation);
