namespace KobraLanMonitor;

public record PrinterUploadResult(bool Ok, int StatusCode, string? PrinterResponse, string? Error);

/// <summary>
/// Uploads a file to the printer's own storage over its per-session HTTP upload URL (from the
/// "info" report). Shared by the manual upload endpoint and the print queue, which uploads each
/// job just-in-time when it's its turn.
/// </summary>
public static class PrinterFileUploader
{
    public static async Task<PrinterUploadResult> UploadAsync(
        string uploadUrl, string fileName, Stream content, long length, ILogger logger, CancellationToken ct)
    {
        // Real multipart shape, confirmed 16/09/2026 by packet-capturing an actual Slicer Next
        // upload: a plain text "filename" field alongside the file, and the file itself under field
        // name "gcode" -- not "file", which was an unverified guess (the printer's own form parser
        // likely never found the file content under that name at all).
        using var httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(fileName), "filename");
        using var streamContent = new StreamContent(content);
        form.Add(streamContent, "gcode", fileName);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = form };
            request.Headers.Add("X-File-Length", length.ToString());
            using var response = await httpClient.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            logger.LogInformation("Upload of {FileName} to printer ({Status}): {Body}", fileName, response.StatusCode, body);
            return new PrinterUploadResult(response.IsSuccessStatusCode, (int)response.StatusCode, body,
                response.IsSuccessStatusCode ? null : $"Printer answered {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Upload of {FileName} to printer failed", fileName);
            return new PrinterUploadResult(false, StatusCodes.Status502BadGateway, null, ex.Message);
        }
    }
}
