using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kobracharmer;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Kobracharmer.Tests;

/// <summary>
/// The rules that keep a printer safe when nobody is next to it, checked against thousands of random situations
/// instead of the ones somebody thought of. The seeds are fixed, so a failure always comes back.
/// </summary>
public class SafetyTests
{
    private const string Printer = "p1";
    private static readonly string?[] States =
    [
        null, "", "free", "FREE", "idle", "finished", "stopped", "stoped", "canceled", "failed", "printing", "paused", "pausing",
        "stopping", "preheating", "leveling", "busy", "nozzle_purging", "updating", "drying", "something_new", "free ", "0",
    ];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void The_queue_only_starts_a_print_when_everything_allows_it(int seed)
    {
        var random = new Random(seed);
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var queue = new PrintQueue();
        var printer = new PrinterObservation(true, "free", true);
        var plateConfirmed = false;   // since the last start, and since the printer was last busy
        var steps = new List<string>();
        var added = 0;

        for (var step = 0; step < 400; step++)
        {
            now = now.AddSeconds(random.Next(1, 90));
            var some = queue.Jobs.Count == 0 ? "none" : queue.Jobs[random.Next(queue.Jobs.Count)].Id;
            switch (random.Next(12))
            {
                case 0 or 1:
                    var status = random.Next(3) == 0 ? QueueJobStatus.Held : QueueJobStatus.Queued;
                    queue.Add(new QueueJob { Id = $"j{added++}", PrinterId = random.Next(5) == 0 ? "p2" : Printer, FileName = "a.gcode", AddedAt = now, Status = status, Copies = random.Next(1, 4) });
                    break;
                case 2 or 3 or 4: printer = new(random.Next(8) != 0, States[random.Next(States.Length)], random.Next(8) != 0); break;
                case 5 or 6: if (queue.ConfirmPlateClear(Printer, printer)) plateConfirmed = true; break;
                case 7: if (random.Next(3) == 0) queue.Pause(Printer); else queue.Resume(Printer); break;
                case 8: queue.Release(some); break;
                case 9: queue.Remove(some); break;
                case 10: queue.Requeue(some); break;
                case 11: queue.Move(some, random.Next(2) == 0 ? -1 : 1); break;
            }

            var before = queue.Jobs.ToDictionary(job => job.Id, job => job.Status);
            var activeBefore = queue.JobsFor(Printer).Any(job => job.IsActive);
            if (PrinterStates.IsBusy(printer.State)) plateConfirmed = false;
            var started = queue.Observe(Printer, printer, now, out _);
            steps.Add($"{printer} paused={queue.IsPaused(Printer)} plate={plateConfirmed} -> {started?.Id}");
            var story = string.Join('\n', steps.TakeLast(8));

            Assert.True(queue.JobsFor(Printer).Count(job => job.IsActive) <= 1, "two prints at once\n" + story);
            if (started == null) continue;
            Assert.True(printer is { Connected: true, CanUpload: true }, "no connection\n" + story);
            Assert.True(PrinterStates.IsIdle(printer.State) && !PrinterStates.IsBusy(printer.State), "the printer is not known to be free\n" + story);
            Assert.True(plateConfirmed, "nobody confirmed the plate\n" + story);
            Assert.False(queue.IsPaused(Printer), "the queue is paused\n" + story);
            Assert.False(activeBefore, "another print was active\n" + story);
            Assert.Equal(QueueJobStatus.Queued, before[started.Id]);   // never one that waits for an OK
            Assert.Equal(Printer, started.PrinterId);
            plateConfirmed = false;   // used up

            if (random.Next(4) == 0) queue.MarkFailed(started, "upload failed", now);
            else queue.MarkStartSent(started, now);
        }
        Assert.True(added > 0);
    }

    public static TheoryData<int> Seeds => new(Enumerable.Range(1, 40));

    // Values in places where the printer normally sends something else.
    private static readonly string[] Odd = ["null", "\"\"", "\"12\"", "12.5", "-1", "99999999999999", "true", "[]", "{}", "[null]", "[1,\"x\",{}]", "{\"state\":5}"];

    [Fact]
    public void One_odd_value_never_hides_that_the_printer_is_printing()
    {
        string[] fields = ["progress", "curr_layer", "total_layers", "remain_time", "print_time", "filename", "task_id", "taskid"];
        foreach (var field in fields)
            foreach (var odd in Odd)
            {
                var state = new PrinterState { ConnectionStatus = "connected" };
                Apply(state, "info", """{"data":{"state":"free","project":{"state":"free"}}}""");
                Assert.Equal("free", state.State);
                Apply(state, "info", "{\"data\":{\"state\":\"busy\",\"project\":{\"" + field + "\":" + odd + ",\"state\":\"printing\"}}}");
                Assert.True(PrinterStates.IsBusy(state.State), $"{field} = {odd}: the app thinks the printer is {state.State}");
                Assert.False(state.Snapshot().CanMove);
            }
    }

    [Fact]
    public void No_report_from_the_printer_can_break_the_app()
    {
        Dictionary<string, string[]> reports = new()
        {
            ["info"] = ["state", "project", "urls", "version", "print_speed_mode"],
            ["tempature"] = ["curr_nozzle_temp", "target_nozzle_temp", "curr_hotbed_temp", "target_hotbed_temp"],
            ["fan"] = ["fan_speed_pct", "aux_fan_speed_pct", "box_fan_level", "print_speed_mode"],
            ["light"] = ["lights"],
            ["print"] = ["taskid", "settings"],
            ["multiColorBox"] = ["multi_color_box"],
            ["never_seen_before"] = ["x"],
        };
        var state = new PrinterState { ConnectionStatus = "connected" };
        foreach (var (type, fields) in reports)
        {
            foreach (var odd in Odd)
            {
                Apply(state, type, odd);
                Apply(state, type, "{\"data\":" + odd + "}");
                foreach (var field in fields) Apply(state, type, "{\"data\":{\"" + field + "\":" + odd + "}}");
            }
            state.Snapshot();
        }
        string[] box = ["id", "temp", "humidity", "loaded_slot", "auto_feed", "drying_status", "slots", "model_id"];
        string[] slot = ["index", "type", "color", "status", "sku", "consumables_percent", "edit_status"];
        foreach (var odd in Odd)
        {
            foreach (var field in box) Apply(state, "multiColorBox", Box("\"" + field + "\":" + odd));
            foreach (var field in slot) Apply(state, "multiColorBox", Box("\"id\":0,\"slots\":[{\"index\":0,\"" + field + "\":" + odd + "}]"));
            state.Snapshot();
        }
    }

    private static string Box(string fields) => "{\"action\":\"getInfo\",\"data\":{\"multi_color_box\":[{" + fields + "}]}}";

    private static void Apply(PrinterState state, string type, string json)
    {
        using var document = JsonDocument.Parse(json);
        var problem = Record.Exception(() => state.ApplyMessage(type, document.RootElement));
        Assert.True(problem == null, $"{type}: {json}\n{problem}");
    }

    // Reachable without a login. Think twice before adding something: it must not read or change anything private.
    private static readonly string[] OpenToEveryone =
        ["/setup", "/login", "/login/oidc", "/access-denied", "/healthz", "/language.js"];

    [Fact]
    public void Every_address_of_the_app_needs_a_login_or_a_key()
    {
        var source = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..");
        var files = Directory.EnumerateFiles(Path.Combine(source, "src"), "*.cs", SearchOption.AllDirectories).Append(Path.Combine(source, "Program.cs"));
        var addresses = files.SelectMany(file => Regex.Matches(File.ReadAllText(file), """\.Map(?:Get|Post|Put|Delete|Patch|Methods)\(\s*"([^"]+)""")
            .Select(match => match.Groups[1].Value)).Distinct().ToList();
        Assert.True(addresses.Count > 60, $"only {addresses.Count} addresses found: does this test still read them right?");

        var open = addresses.Where(address => ApiAuth.Classify(new PathString(address.Split('{')[0].TrimEnd('/') is { Length: > 0 } path ? path : "/")) == ApiAuth.Kind.None
            && AuthGate.IsPublic(new PathString(address.Split('{')[0])));
        Assert.Equal(OpenToEveryone.Order(), open.Order());
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
