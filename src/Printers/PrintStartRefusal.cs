using System.Text.Json;

namespace KobraLanMonitor;

/// <summary>
/// The printer's "no" to a print/start command, as captured on a real S1 Max (23/12/2026):
/// {"type":"print","action":"start","state":"failed","code":10101,"msg":"已存在打印任务","data":{"taskid":"-1"}}.
/// The message means "a print task already exists". The printer shows nothing on its own screen.
/// </summary>
public record PrintStartRefusal(int? Code, string? Message)
{
    public const int TaskExists = 10101;

    /// <summary>The printer still holds another task. Nothing is wrong with the job itself.</summary>
    public bool IsTaskExists => Code == TaskExists;

    public string Describe() => IsTaskExists
        ? $"The printer still has an old print task open and refuses new prints (code {TaskExists}). If it isn't printing, turn the printer off and on"
        : $"The printer refused to start the print: {(string.IsNullOrWhiteSpace(Message) ? "no reason given" : Message)}" +
          (Code is { } code ? $" (code {code})" : "");

    public static PrintStartRefusal? From(JsonElement report)
    {
        if (Text(report, "action") != "start" || Text(report, "state") != "failed") return null;
        return new PrintStartRefusal(int.TryParse(Text(report, "code"), out var code) ? code : null, Text(report, "msg"));
    }

    internal static string? Text(JsonElement report, string name) =>
        report.ValueKind == JsonValueKind.Object && report.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Null => null,
                _ => value.GetRawText(),
            }
            : null;
}
