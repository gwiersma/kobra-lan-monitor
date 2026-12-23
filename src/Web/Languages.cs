using System.Security.Cryptography;
using System.Text;

namespace Kobracharmer;

/// <summary>
/// The language of the web pages. The pages are written in English; /language.js brings the dictionary
/// (wwwroot/lang) and the script that applies it (wwwroot/i18n.js), or nearly nothing for English.
/// </summary>
public static class Languages
{
    public const string Default = "en";

    /// <summary>Every language with its own name for itself.</summary>
    public static readonly IReadOnlyDictionary<string, string> All = new Dictionary<string, string>
    {
        ["en"] = "English", ["nl"] = "Nederlands", ["de"] = "Deutsch", ["fr"] = "Français", ["es"] = "Español",
    };

    public static string Known(string? language) => language != null && All.ContainsKey(language) ? language : Default;

    public static string Script(string language, string webRoot)
    {
        language = Known(language);
        var head = $"window.language = \"{language}\";\n";
        if (language == Default) return head;
        var dictionary = File.ReadAllText(Path.Combine(webRoot, "lang", language + ".json"));
        return $"{head}window.translations = {dictionary.TrimEnd()};\n{File.ReadAllText(Path.Combine(webRoot, "i18n.js"))}";
    }

    public static void MapLanguageEndpoints(this WebApplication app)
    {
        // Public: the login page and the first start use it too. ?lang= is for the first start, before anything is saved.
        app.MapGet("/language.js", (HttpContext context, string? lang, AppSettings settings, IWebHostEnvironment environment) =>
        {
            var script = Encoding.UTF8.GetBytes(Script(lang ?? settings.Language, environment.WebRootPath));
            context.Response.Headers.CacheControl = "no-cache";
            var tag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{Convert.ToHexString(SHA256.HashData(script))[..16]}\"");
            return Results.Bytes(script, "text/javascript; charset=utf-8", entityTag: tag);
        });

        app.MapGet("/api/settings/language", (AppSettings settings) =>
            Results.Ok(new { language = Known(settings.Language), languages = All.Select(l => new { id = l.Key, name = l.Value }) }));

        app.MapPut("/api/settings/language", (LanguageRequest request, AppSettings settings) =>
        {
            if (request.Language == null || !All.ContainsKey(request.Language)) return Results.BadRequest(new { error = "no such language" });
            settings.Language = request.Language;
            settings.Save();
            return Results.Ok(new { language = settings.Language });
        });
    }

    private record LanguageRequest(string? Language);
}
