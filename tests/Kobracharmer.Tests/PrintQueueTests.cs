using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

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
    public void A_job_refused_for_an_old_task_stays_first_in_line_and_pauses_the_queue()
    {
        var q = new PrintQueue([Job("a"), Job("b")]);
        q.ConfirmPlateClear(Printer, Idle());
        var job = Tick(q, Idle())!;
        q.MarkStartSent(job, T0);

        Assert.True(q.StartRefused(job, new PrintStartRefusal(10101, "x"), T0));

        Assert.Equal(QueueJobStatus.Queued, job.Status);
        Assert.Contains("10101", job.Error);
        Assert.Null(job.StartedAt);
        Assert.True(q.IsPaused(Printer));
        Assert.Equal("a", q.NextQueued(Printer)!.Id);

        q.Resume(Printer);
        Assert.Null(job.Error);
        Assert.Null(Tick(q, Idle()));   // the plate needs a fresh confirmation
        q.ConfirmPlateClear(Printer, Idle());
        Assert.Equal("a", Tick(q, Idle())!.Id);
    }

    [Fact]
    public void Another_refusal_fails_the_job_and_a_running_print_ignores_refusals()
    {
        var q = new PrintQueue([Job("a")]);
        q.ConfirmPlateClear(Printer, Idle());
        var job = Tick(q, Idle())!;
        q.MarkStartSent(job, T0);
        Assert.True(q.StartRefused(job, new PrintStartRefusal(10999, "no file"), T0));
        Assert.Equal(QueueJobStatus.Failed, job.Status);
        Assert.Contains("no file (code 10999)", job.Error);

        job.Status = QueueJobStatus.Printing;
        Assert.False(q.StartRefused(job, new PrintStartRefusal(10101, null), T0));
        Assert.Equal(QueueJobStatus.Printing, job.Status);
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
    public void Storage_adds_up_every_file_of_a_job()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kobra-storage-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PrintQueueStore(dir);
            Assert.Equal(0, store.Storage().UsedBytes);   // no folder yet
            Directory.CreateDirectory(store.FilesDirectory);
            File.WriteAllBytes(store.PathFor("a"), new byte[1000]);
            File.WriteAllBytes(store.LayersPathFor("a"), new byte[200]);
            File.WriteAllBytes(store.LayerIndexPathFor("a"), new byte[30]);
            File.WriteAllBytes(store.PathFor("b"), new byte[5]);

            var storage = store.Storage();
            Assert.Equal((1235, 1230, 5), (storage.UsedBytes, storage.Jobs["a"], storage.Jobs["b"]));
            Assert.InRange(storage.FreeBytes!.Value, 1, storage.TotalBytes!.Value);

            store.DeleteFile("a");
            Assert.Equal(5, store.Storage().UsedBytes);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Store_round_trips_jobs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kobra-queue-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PrintQueueStore(dir);
            var job = Job("a");
            job.Copies = 3;
            job.CopiesDone = 1;
            var q = new PrintQueue([job]);
            q.MarkFailed(job, "boom", T0);
            store.Save(q);

            var (jobs, paused) = store.Load();
            var loaded = Assert.Single(jobs);
            Assert.Equal("a", loaded.Id);
            Assert.Equal(QueueJobStatus.Failed, loaded.Status);
            Assert.Equal("boom", loaded.Error);
            Assert.Equal(3, loaded.Copies);
            Assert.Equal(1, loaded.CopiesDone);
            Assert.Equal([Printer], paused);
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

public class QueueManagementTests
{
    private const string Printer = "p1";
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly PrinterObservation Idle = new(true, "free", true);
    private static readonly PrinterObservation Finished = new(true, "finished", true);
    private static readonly PrinterObservation Printing = new(true, "printing", true);

    private static QueueJob Job(string id, string printer = Printer) => new()
    {
        Id = id, PrinterId = printer, FileName = id + ".gcode", AddedAt = T0,
    };

    /// <summary>Confirms the plate, starts the next job and drives it to the given end state.</summary>
    private static QueueJob RunOne(PrintQueue q, PrinterObservation end)
    {
        Assert.True(q.ConfirmPlateClear(Printer, Idle));
        var job = q.Observe(Printer, Idle, T0, out _)!;
        q.MarkStartSent(job, T0);
        q.Observe(Printer, Printing, T0, out _);
        q.Observe(Printer, end, T0.AddHours(1), out _);
        return job;
    }

    private static string[] PendingOrder(PrintQueue q) =>
        q.JobsFor(Printer).Where(j => j.IsPending).Select(j => j.Id).ToArray();

    [Fact]
    public void Failed_print_pauses_the_queue_until_resumed()
    {
        var q = new PrintQueue([Job("a"), Job("b")]);
        var a = RunOne(q, new PrinterObservation(true, "failed", true));

        Assert.Equal(QueueJobStatus.Failed, a.Status);
        Assert.True(q.IsPaused(Printer));

        // Even with a confirmed plate, a paused queue starts nothing.
        q.ConfirmPlateClear(Printer, Idle);
        Assert.Null(q.Observe(Printer, Idle, T0, out _));

        q.Resume(Printer);
        Assert.Equal("b", q.Observe(Printer, Idle, T0, out _)!.Id);
    }

    [Fact]
    public void Failed_start_pauses_the_queue()
    {
        var q = new PrintQueue([Job("a")]);
        q.ConfirmPlateClear(Printer, Idle);
        var a = q.Observe(Printer, Idle, T0, out _)!;

        q.MarkFailed(a, "Upload failed", T0);

        Assert.True(q.IsPaused(Printer));
    }

    [Fact]
    public void Manual_pause_blocks_starts()
    {
        var q = new PrintQueue([Job("a")]);
        q.Pause(Printer);
        q.ConfirmPlateClear(Printer, Idle);

        Assert.Null(q.Observe(Printer, Idle, T0, out _));
        Assert.True(q.IsPlateClear(Printer)); // confirmation kept for when it's resumed
    }

    [Fact]
    public void Copies_each_need_their_own_plate_confirmation()
    {
        var a = Job("a");
        a.Copies = 2;
        var q = new PrintQueue([a, Job("b")]);

        RunOne(q, Finished);
        Assert.Equal(QueueJobStatus.Queued, a.Status);
        Assert.Equal(1, a.CopiesDone);
        Assert.Null(q.Observe(Printer, Finished, T0, out _)); // waits for the plate

        var second = RunOne(q, Finished);
        Assert.Same(a, second); // the second copy comes before "b"
        Assert.Equal(QueueJobStatus.Completed, a.Status);
        Assert.Equal(2, a.CopiesDone);
        Assert.Equal(T0, a.StartedAt); // duration covers both copies
    }

    [Fact]
    public void Copies_cannot_go_below_what_is_printed_or_in_progress()
    {
        var a = Job("a");
        a.Copies = 3;
        var q = new PrintQueue([a]);
        RunOne(q, Finished); // 1 done

        Assert.False(q.SetCopies("a", 1));
        Assert.True(q.SetCopies("a", 2));
        Assert.False(q.SetCopies("a", 0));
        Assert.False(q.SetCopies("a", PrintQueue.MaxCopies + 1));
    }

    [Fact]
    public void Move_reorders_pending_jobs_only()
    {
        var q = new PrintQueue([Job("a"), Job("b"), Job("c")]);

        Assert.True(q.Move("c", -1));
        Assert.Equal(["a", "c", "b"], PendingOrder(q));
        Assert.False(q.Move("a", -1)); // already first
        Assert.False(q.Move("b", 1));  // already last
        Assert.True(q.Move("a", 1));
        Assert.Equal(["c", "a", "b"], PendingOrder(q));

        // The next start follows the new order.
        q.ConfirmPlateClear(Printer, Idle);
        Assert.Equal("c", q.Observe(Printer, Idle, T0, out _)!.Id);
        Assert.False(q.Move("c", 1)); // running jobs don't move
    }

    [Fact]
    public void Move_ignores_other_printers_jobs()
    {
        var q = new PrintQueue([Job("a"), Job("x", printer: "p2"), Job("b")]);

        Assert.True(q.Move("b", -1));

        Assert.Equal(["b", "a"], PendingOrder(q));
        Assert.False(q.Move("x", -1));
    }

    [Fact]
    public void Retry_puts_a_failed_job_first_and_keeps_its_done_copies()
    {
        var a = Job("a");
        a.Copies = 3;
        var q = new PrintQueue([a, Job("b")]);
        RunOne(q, Finished);                                   // copy 1 ok
        RunOne(q, new PrinterObservation(true, "stoped", true)); // copy 2 cancelled

        Assert.True(q.Requeue("a"));

        Assert.Equal(["a", "b"], PendingOrder(q));
        Assert.Equal(QueueJobStatus.Queued, a.Status);
        Assert.Equal(1, a.CopiesDone);
        Assert.Null(a.Error);
        Assert.True(q.IsPaused(Printer)); // retrying doesn't resume by itself
    }

    [Fact]
    public void Print_again_puts_a_completed_job_last_from_scratch()
    {
        var q = new PrintQueue([Job("a"), Job("b")]);
        var a = RunOne(q, Finished);

        Assert.True(q.Requeue("a"));

        Assert.Equal(["b", "a"], PendingOrder(q));
        Assert.Equal(0, a.CopiesDone);
        Assert.Null(a.FinishedAt);
        Assert.False(q.Requeue("b")); // not finished
    }

    [Fact]
    public void Store_reads_the_original_array_format()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kobra-queue-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "queue.json"),
                """[{"Id":"a","PrinterId":"p1","FileName":"a.gcode","SizeBytes":1,"AddedAt":"2026-12-06T12:00:00+00:00","Status":"Queued"}]""");

            var (jobs, paused) = new PrintQueueStore(dir).Load();

            Assert.Equal("a", Assert.Single(jobs).Id);
            Assert.Equal(1, jobs[0].Copies);
            Assert.Empty(paused);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public class ClearQueueTests
{
    private static QueueJob Job(string id, QueueJobStatus status, string printer = "p1") => new()
    {
        Id = id, PrinterId = printer, FileName = id + ".gcode", Status = status,
    };

    [Fact]
    public void Clears_queued_and_held_jobs_of_one_printer_only()
    {
        var q = new PrintQueue([
            Job("queued", QueueJobStatus.Queued), Job("held", QueueJobStatus.Held),
            Job("printing", QueueJobStatus.Printing), Job("uploading", QueueJobStatus.Uploading),
            Job("starting", QueueJobStatus.Starting), Job("done", QueueJobStatus.Completed),
            Job("failed", QueueJobStatus.Failed), Job("other", QueueJobStatus.Queued, printer: "p2"),
        ]);
        // The constructor puts jobs that were uploading at startup back in line; set it afterwards.
        q.Find("uploading")!.Status = QueueJobStatus.Uploading;

        var removed = q.ClearPending("p1");

        Assert.Equal(["queued", "held"], removed);
        Assert.Equal(["printing", "uploading", "starting", "done", "failed"], q.JobsFor("p1").Select(j => j.Id));
        Assert.Single(q.JobsFor("p2"));
    }

    [Fact]
    public void Clearing_an_empty_queue_removes_nothing() =>
        Assert.Empty(new PrintQueue([Job("done", QueueJobStatus.Completed)]).ClearPending("p1"));
}
