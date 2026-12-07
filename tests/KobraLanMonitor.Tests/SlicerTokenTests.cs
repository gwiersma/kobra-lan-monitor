using System.Net;
using KobraLanMonitor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace KobraLanMonitor.Tests;

public class SlicerTokenTests
{
    [Fact]
    public async Task Sends_the_configured_token_and_nothing_without_one()
    {
        Assert.Equal("Bearer abc", await SentHeader(new() { ["Slicer:Token"] = "abc" }));
        Assert.Null(await SentHeader(new()));
    }

    [Fact]
    public async Task Creates_a_token_file_once_and_reuses_it()
    {
        var directory = Directory.CreateTempSubdirectory("kobra-token-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "sub", "token");
            var first = await SentHeader(new() { ["Slicer:TokenFile"] = path });
            var stored = File.ReadAllText(path);
            Assert.Equal("Bearer " + stored, first);
            Assert.Equal(64, stored.Length);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(first, await SentHeader(new() { ["Slicer:TokenFile"] = path }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<string?> SentHeader(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var capture = new Capture();
        using var client = new HttpClient(new SlicerTokenHandler(new SlicerToken(configuration, NullLogger<SlicerToken>.Instance)) { InnerHandler = capture });
        await client.GetAsync("http://slicer/catalog");
        return capture.Authorization;
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
