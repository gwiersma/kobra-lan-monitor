using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

public class PrintQueueTests
{
    private const string Printer = "p1";
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static PrinterObservation Idle(string state = "free") => new(true, state, true);
    private static PrinterObservation Busy(string state = "printing") => new(true, state, true);

    private static QueueJob Job(string id, string printer = Printer) => new()
    {
        Id = id, PrinterId = printer, FileName = id + ".gcode", AddedAt = T0,
    };

    private static QueueJob? Tick(PrintQueue q, PrinterObservation obs, DateTimeOffset? now = null) =>
        q.Observe(Printer, obs, now ?? T0, out _);

    [Fact]
    public void Never_starts_without_plate_confirmation()
    {
        var q = new PrintQueue([Job("a")]);

        Assert.Null(Tick(q, Idle()));
        Assert.Null(Tick(q, Idle("finished")));
        Assert.Equal(QueueJobStatus.Queued, q.Find("a")!.Status);
    }

    [Fact]
    public void Starts_top_job_once_plate_is_confirmed_and_printer_idle()
    {
        var q = new PrintQueue([Job("a"), Job("b")]);
        Assert.True(q.ConfirmPlateClear(Printer, Idle()));

        var next = Tick(q, Idle());

        Assert.Equal("a", next!.Id);
        Assert.Equal(QueueJobStatus.Uploading, next.Status);
        Assert.False(q.IsPlateClear(Printer)); // consumed by the start
    }

    [Fact]
    public void Plate_confirmation_is_refused_while_printing_or_disconnected()
    {
        var q = new PrintQueue();
        Assert.False(q.ConfirmPlateClear(Printer, Busy()));
        Assert.False(q.ConfirmPlateClear(Printer, Busy("paused")));
        Assert.False(q.ConfirmPlateClear(Printer, new PrinterObservation(false, "free", true)));
    }

    [Fact]
    public void Does_not_start_on_unknown_state_or_without_upload_url()
    {
        var q = new PrintQueue([Job("a")]);
        q.ConfirmPlateClear(Printer, Idle());

        Assert.Null(Tick(q, new PrinterObservation(true, "something_new", true)));
        Assert.Null(Tick(q, new PrinterObservation(true, "free", false)));
        Assert.Null(Tick(q, new PrinterObservation(true, null, true)));
        Assert.True(q.IsPlateClear(Printer));
    }

    [Fact]
    public void Full_cycle_then_waits_for_plate_again()
    {
        var q = new PrintQueue([Job("a"), Job("b")]);
        q.ConfirmPlateClear(Printer, Idle("finished")); // old print's state still showing

        var a = Tick(q, Idle("finished"))!;
        q.MarkStartSent(a, T0);

        // Still showing the previous print's "finished": must not complete the new job.
        Assert.Null(Tick(q, Idle("finished")));
        Assert.Equal(QueueJobStatus.Starting, a.Status);

        Tick(q, Busy());
        Assert.Equal(QueueJobStatus.Printing, a.Status);

        Assert.Null(Tick(q, Idle("finished")));
        Assert.Equal(QueueJobStatus.Completed, a.Status);
        Assert.NotNull(a.FinishedAt);

        // b waits for a fresh confirmation.
        Assert.Null(Tick(q, Idle("finished")));
        q.ConfirmPlateClear(Printer, Idle("finished"));
        Assert.Equal("b", Tick(q, Idle("finished"))!.Id);
    }

    [Fact]
    public void Failed_print_marks_job_failed()
    {
        var q = new PrintQueue([Job("a")]);
        q.ConfirmPlateClear(Printer, Idle());
        var a = Tick(q, Idle())!;
        q.MarkStartSent(a, T0);
        Tick(q, Busy());

        Tick(q, Idle("failed"));

        Assert.Equal(QueueJobStatus.Failed, a.Status);
        Assert.Contains("failed", a.Error);
    }

    [Fact]
    public void Start_times_out_if_printer_never_gets_busy()
    {
        var q = new PrintQueue([Job("a")]);
        q.ConfirmPlateClear(Printer, Idle());
        var a = Tick(q, Idle())!;
        q.MarkStartSent(a, T0);

        Tick(q, Idle(), T0 + TimeSpan.FromSeconds(30));
        Assert.Equal(QueueJobStatus.Starting, a.Status);

        Tick(q, Idle(), T0 + PrintQueue.StartTimeout + TimeSpan.FromSeconds(1));
        Assert.Equal(QueueJobStatus.Failed, a.Status);
    }

    [Fact]
    public void Disconnect_while_printing_keeps_job_printing()
    {
        var q = new PrintQueue([Job("a")]);
        q.ConfirmPlateClear(Printer, Idle());
        var a = Tick(q, Idle())!;
        q.MarkStartSent(a, T0);
        Tick(q, Busy());

        Tick(q, new PrinterObservation(false, null, false), T0 + TimeSpan.FromHours(3));

        Assert.Equal(QueueJobStatus.Printing, a.Status);
    }

    [Fact]
    public void Print_started_outside_the_queue_resets_plate_and_blocks_queue()
    {
        var q = new PrintQueue([Job("a")]);
        Tick(q, Idle());
        q.ConfirmPlateClear(Printer, Idle());

        // Someone starts a print from the file browser before the queue tick picks "a".
        Assert.Null(Tick(q, Busy()));
        Assert.False(q.IsPlateClear(Printer));
        Assert.Equal(QueueJobStatus.Queued, q.Find("a")!.Status);

        // After it finishes, the queue waits for a fresh confirmation.
        Assert.Null(Tick(q, Idle("finished")));
        q.ConfirmPlateClear(Printer, Idle("finished"));
        Assert.Equal("a", Tick(q, Idle("finished"))!.Id);
    }

    [Fact]
    public void Queues_are_per_printer()
    {
        var q = new PrintQueue([Job("other", printer: "p2"), Job("mine")]);
        q.ConfirmPlateClear(Printer, Idle());

        Assert.Equal("mine", Tick(q, Idle())!.Id);
        Assert.Single(q.JobsFor("p2"));
        Assert.False(q.IsPlateClear("p2"));
    }

    [Fact]
    public void Active_job_cannot_be_removed_but_queued_can()
    {
        var q = new PrintQueue([Job("a"), Job("b")]);
        q.ConfirmPlateClear(Printer, Idle());
        Tick(q, Idle());

        Assert.Equal(PrintQueue.RemoveResult.Active, q.Remove("a"));
        Assert.Equal(PrintQueue.RemoveResult.Removed, q.Remove("b"));
        Assert.Equal(PrintQueue.RemoveResult.NotFound, q.Remove("b"));
    }

    [Fact]
    public void Interrupted_upload_goes_back_to_queued_on_load()
    {
        var job = Job("a");
        job.Status = QueueJobStatus.Uploading;

        var q = new PrintQueue([job]);

        Assert.Equal(QueueJobStatus.Queued, q.Find("a")!.Status);
        Assert.False(q.IsPlateClear(Printer)); // unknown after restart
    }

    [Fact]
    public void Store_round_trips_jobs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kobra-queue-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PrintQueueStore(dir);
            var job = Job("a");
            job.Status = QueueJobStatus.Failed;
            job.Error = "boom";
            store.Save([job]);

            var loaded = Assert.Single(store.Load());
            Assert.Equal("a", loaded.Id);
            Assert.Equal(QueueJobStatus.Failed, loaded.Status);
            Assert.Equal("boom", loaded.Error);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}

public class HeldJobTests
{
    private const string Printer = "p1";
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly PrinterObservation Idle = new(true, "free", true);

    [Fact]
    public void Held_job_never_starts_even_with_clear_plate()
    {
        var q = new PrintQueue([new QueueJob { Id = "h", PrinterId = Printer, FileName = "h.gcode", Status = QueueJobStatus.Held }]);
        q.ConfirmPlateClear(Printer, Idle);

        Assert.Null(q.Observe(Printer, Idle, T0, out _));
        Assert.True(q.IsPlateClear(Printer));
    }

    [Fact]
    public void Released_job_starts_with_clear_plate()
    {
        var q = new PrintQueue([new QueueJob { Id = "h", PrinterId = Printer, FileName = "h.gcode", Status = QueueJobStatus.Held }]);
        q.ConfirmPlateClear(Printer, Idle);

        Assert.True(q.Release("h"));
        Assert.False(q.Release("h")); // no longer held

        Assert.Equal("h", q.Observe(Printer, Idle, T0, out _)!.Id);
    }

    [Fact]
    public void Held_job_can_be_removed()
    {
        var q = new PrintQueue([new QueueJob { Id = "h", PrinterId = Printer, FileName = "h.gcode", Status = QueueJobStatus.Held }]);
        Assert.Equal(PrintQueue.RemoveResult.Removed, q.Remove("h"));
    }
}

public class ApiKeyTests
{
    [Fact]
    public void Generated_key_verifies_against_its_hash_only()
    {
        var key = ApiKeys.Generate();
        var hash = ApiKeys.Hash(key);

        Assert.Equal(64, key.Length);
        Assert.True(ApiKeys.Verify(key, hash));
        Assert.False(ApiKeys.Verify(ApiKeys.Generate(), hash));
        Assert.False(ApiKeys.Verify(key, null));
        Assert.False(ApiKeys.Verify("", hash));
        Assert.False(ApiKeys.Verify(null, hash));
    }
}
