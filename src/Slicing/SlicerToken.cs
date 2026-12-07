using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace KobraLanMonitor;

/// <summary>
/// The token the app sends to the slicer sidecar (#55): Slicer:Token, or a file at Slicer:TokenFile
/// that the app creates with a random token when it doesn't exist yet. Docker Compose shares that
/// file with the sidecar through a small volume; Helm puts a generated Secret in Slicer__Token.
/// Without either, no token is sent (the old behaviour).
/// </summary>
internal sealed class SlicerToken(IConfiguration configuration, ILogger<SlicerToken> logger)
{
    private readonly Lock _lock = new();
    private string? _fromFile;

    public string? Value
    {
        get
        {
            if (configuration["Slicer:Token"]?.Trim() is { Length: > 0 } token) return token;
            if (configuration["Slicer:TokenFile"]?.Trim() is not { Length: > 0 } path) return null;
            lock (_lock) return _fromFile ??= ReadOrCreate(path);
        }
    }

    private string? ReadOrCreate(string path)
    {
        try
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } existing) return existing;
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, token);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, path, overwrite: true);
            logger.LogInformation("Created the slicer token in {Path}", path);
            return token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not read or create the slicer token file {Path}", path);
            return null;
        }
    }
}

/// <summary>Adds "Authorization: Bearer token" to every request to the slicer sidecar.</summary>
internal sealed class SlicerTokenHandler(SlicerToken token) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (token.Value is { } value) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
        return base.SendAsync(request, ct);
    }
}
