using Microsoft.AspNetCore.Http;
using Xunit;

namespace Kobracharmer.Tests;

public class LanguagesTests
{
    [Theory]
    [InlineData("nl", "nl")]
    [InlineData("xx", "en")]
    [InlineData("../../settings", "en")]
    [InlineData(null, "en")]
    public void An_unknown_language_is_English(string? asked, string expected) => Assert.Equal(expected, Languages.Known(asked));

    [Fact]
    public void English_brings_no_dictionary_and_another_language_does()
    {
        var root = Path.Combine(Path.GetTempPath(), "kobra-lang-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "lang"));
        try
        {
            File.WriteAllText(Path.Combine(root, "lang", "nl.json"), "{ \"Save\": \"Opslaan\" }\n");
            File.WriteAllText(Path.Combine(root, "i18n.js"), "// translator");

            Assert.Equal("window.language = \"en\";\n", Languages.Script("en", root));
            Assert.Equal("window.language = \"nl\";\nwindow.translations = { \"Save\": \"Opslaan\" };\n// translator", Languages.Script("nl", root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void The_texts_are_there_before_the_login() => Assert.True(AuthGate.IsPublic(new PathString("/language.js")));

    [Fact]
    public void The_first_start_offers_every_language_and_keeps_the_choice()
    {
        var page = Pages.Setup(EffectiveAuth.Resolve(new AuthSettings(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()), "fr");
        Assert.Contains("<option value=\"fr\" selected>Français</option>", page);
        Assert.Contains("/language.js?lang=fr", page);
        Assert.All(Languages.All.Keys, id => Assert.Contains($"<option value=\"{id}\"", page));
    }
}
