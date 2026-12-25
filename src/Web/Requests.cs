// Request bodies of the minimal-API endpoints (global namespace, as they were in Program.cs).
using Kobracharmer;

record HomeAssistantRequest(bool Enabled, string? Host, int Port, string? Username, string? Password, bool ClearPassword,
    bool UseTls, string? DiscoveryPrefix, string? BaseTopic);
record AddPrinterRequest(
    string Name,
    string Host,
    string? NetworkCameraHost = null,
    string? NetworkCameraUsername = null,
    string? NetworkCameraPassword = null,
    string? NetworkCameraRtspPath = null);
record TestPrinterRequest(string? Host);
record CameraSourceRequest(string Source); // "network" or "onboard"
record CameraRotationRequest(int RotationDeg); // 0, 90, 180 or 270 clockwise
record DeleteFileRequest(string Target, string? Path, string FileName);
/// <param name="Slots">Which ACE slot feeds each filament; null leaves it to the printer.</param>
/// <param name="JobId">The queue job this file came from: its G-code says which filaments it uses.</param>
record StartPrintRequest(string FileName, string? Path, string? Target = null, PrintStartOptions? StartOptions = null,
    List<SlotAssignment>? Slots = null, string? JobId = null);
record FeedRequest(int BoxId, int Slot, string? Action);
record CalibrationRequest(string[]? Items);
record AxisMoveRequest(string PrinterId, string Axis, int? DistanceMm);
record MoveJobRequest(string Direction);
record SetCopiesRequest(int Copies);
record LightRequest(bool On, int? Brightness, int? LightType);
record DryingRequest(bool On, int? TargetTemp, int? DurationMinutes, int? BoxId);
record PrintSettingsRequest(int? TargetNozzleTemp, int? TargetHotbedTemp, int? FanSpeedPct, int? PrintSpeedMode,
    int? AuxFanSpeedPct = null, int? BoxFanSpeedPct = null);
record SkipObjectsRequest(string? Print, string[]? Names);
record AutoFeedRequest(bool On, int BoxId);

internal record SlotMappingRequest(List<SlotAssignment>? Assignments);
