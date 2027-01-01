using System.Reflection;
using System.Text.Json;
using System.Net.Http;
using Microsoft.Win32;
using WinGovernor.Native;
using WinGovernor.Services;

namespace WinGovernor.Tests;

public sealed class TelemetryServiceTests : IDisposable
{
    private readonly string _key = $@"Software\WinGovernor.Tests\{Guid.NewGuid():N}";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wg-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_key, throwOnMissingSubKey: false);
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private TelemetryService Create(string endpoint = "https://example.test/exec") => new(Registry.CurrentUser, _key, _dir, endpoint);

    private string Queue => Path.Combine(_dir, "telemetry-queue.jsonl");

    [Fact]
    public void Nothing_is_recorded_before_the_user_chooses()
    {
        var t = Create();
        t.Track("tweak", new() { ["id"] = "X" });
        t.Count("quickclean");
        t.TrackCrash(new InvalidOperationException("C:\\Users\\someone\\secret.txt"), "ui");

        Assert.False(t.HasAnswered);
        Assert.False(File.Exists(Queue));
        Assert.Null(t.InstallId);
    }

    [Fact]
    public void Declining_records_nothing_and_creates_no_id()
    {
        var t = Create();
        t.SetConsent(enabled: false, appNames: true);
        t.Track("hang", appName: "chrome.exe");

        Assert.True(t.HasAnswered);
        Assert.False(t.Enabled);
        Assert.False(t.ShareAppNames);
        Assert.Null(t.InstallId);
        Assert.False(File.Exists(Queue));
    }

    [Fact]
    public void App_names_need_their_own_choice()
    {
        var t = Create();
        t.SetConsent(enabled: true, appNames: false);
        t.Track("hang", appName: "chrome.exe");
        Assert.DoesNotContain("chrome", t.PendingText());

        t.SetConsent(enabled: true, appNames: true);
        t.Track("hang", appName: @"C:\Users\someone\AppData\chrome.exe");
        Assert.Contains("\"app\":\"chrome.exe\"", t.PendingText());
        Assert.DoesNotContain("someone", t.PendingText());
    }

    [Fact]
    public void Crash_reports_type_and_methods_but_not_the_message()
    {
        var t = Create();
        t.SetConsent(true, false);
        try { throw new InvalidOperationException(@"Could not open C:\Users\someone\notes.txt"); }
        catch (Exception ex) { t.TrackCrash(ex, "ui"); }

        string queued = t.PendingText();
        Assert.Contains("System.InvalidOperationException", queued);
        Assert.Contains(nameof(Crash_reports_type_and_methods_but_not_the_message), queued);
        Assert.DoesNotContain("someone", queued);
        Assert.DoesNotContain("notes.txt", queued);
    }

    [Fact]
    public void Background_crash_reports_the_cause_not_the_wrapper()
    {
        var t = Create();
        t.SetConsent(true, false);
        t.TrackCrash(new AggregateException(new AggregateException(new InvalidOperationException("secret"))), "task");

        Assert.Contains("System.InvalidOperationException", t.PendingText());
        Assert.DoesNotContain("AggregateException", t.PendingText());
        Assert.DoesNotContain("secret", t.PendingText());
    }

    [Fact]
    public void Device_profile_contains_only_the_documented_fields()
    {
        // The model name can legitimately resemble a PC name (SFG16 on a Swift SFG16-72), so check the fields, not substrings.
        var t = Create();
        t.SetConsent(true, true);

        using var doc = JsonDocument.Parse(t.PendingText().Split('\n')[0]);
        var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray();
        string[] allowed = ["appVersion", "cpu", "edition", "gpu", "language", "maker", "model", "ramGB", "t", "threads", "ts", "windows", "wifi"];
        Assert.Equal(allowed.Order().ToArray(), keys);
    }

    [Fact]
    public void DeviceProfile_Collect_reads_memory_without_constructing_RamOptimizerService()
    {
        var method = typeof(DeviceProfile).GetMethod(nameof(DeviceProfile.Collect), BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        byte[] il = method!.GetMethodBody()!.GetILAsByteArray()!;

        bool referencesMemoryStatusReader = false;
        bool referencesRamOptimizer = false;
        var module = method.Module;

        for (int i = 0; i < il.Length; i++)
        {
            byte opcode = il[i];
            int tokenOffset = -1;
            if (opcode == 0x28 || opcode == 0x6F || opcode == 0x73) // call, callvirt, newobj
            {
                tokenOffset = i + 1;
                i += 4;
            }
            else if (opcode == 0xFE && i + 1 < il.Length)
            {
                i++;
                continue;
            }

            if (tokenOffset >= 0 && tokenOffset + 4 <= il.Length)
            {
                int token = BitConverter.ToInt32(il, tokenOffset);
                try
                {
                    var target = module.ResolveMethod(token);
                    if (target?.DeclaringType == typeof(RamOptimizerService))
                        referencesRamOptimizer = true;
                    if (target?.DeclaringType == typeof(MemoryStatusReader) && target.Name == nameof(MemoryStatusReader.Read))
                        referencesMemoryStatusReader = true;
                }
                catch { }
            }
        }

        Assert.False(referencesRamOptimizer);
        Assert.True(referencesMemoryStatusReader);

        var profile = DeviceProfile.Collect();
        double expectedGb = Math.Round(MemoryStatusReader.Read().TotalPhysicalGB);
        Assert.Equal(expectedGb, Convert.ToDouble(profile["ramGB"]));
    }

    [Fact]
    public void Turning_it_off_deletes_the_queue_and_the_install_id()
    {
        var t = Create();
        t.SetConsent(true, false);
        t.Count("quickclean");
        string id = t.InstallId!;
        Assert.NotEmpty(id);
        Assert.True(File.Exists(Queue));

        t.SetConsent(false, false);
        Assert.Null(t.InstallId);
        Assert.False(File.Exists(Queue));
        Assert.Equal(32, id.Length);
    }

    [Fact]
    public void Insider_needs_sharing_and_ends_with_it()
    {
        var t = Create();
        t.SetInsider(true);
        Assert.False(t.Insider);

        t.SetConsent(true, false);
        Assert.False(t.Insider); // sharing alone does not join
        t.SetInsider(true);
        Assert.True(t.Insider);

        t.SetConsent(false, false);
        Assert.False(t.Insider);
        t.SetConsent(true, false);
        Assert.False(t.Insider); // sharing again does not rejoin
    }

    [Fact]
    public void Queue_is_capped()
    {
        var t = Create();
        t.SetConsent(true, false);
        for (int i = 0; i < 250; i++) t.Track("tweak", new() { ["n"] = i });

        var lines = File.ReadAllLines(Queue);
        Assert.Equal(200, lines.Length);
        Assert.Contains("\"n\":249", lines[^1]);
    }

    [Fact]
    public async Task Events_leave_the_queue_only_when_the_receiver_says_ok()
    {
        var t = Create();
        t.SetConsent(true, false);
        t.Track("boost", new() { ["ok"] = true });
        int before = File.ReadAllLines(Queue).Length;

        Assert.False(await t.FlushAsync(_ => Task.FromResult("<html>error page</html>")));
        Assert.Equal(before, File.ReadAllLines(Queue).Length);

        Assert.False(await t.FlushAsync(_ => throw new HttpRequestException("offline")));
        Assert.Equal(before, File.ReadAllLines(Queue).Length);

        string? sent = null;
        Assert.True(await t.FlushAsync(p => { sent = p; return Task.FromResult("ok"); }));
        Assert.Empty(File.ReadAllLines(Queue));
        using var doc = JsonDocument.Parse(sent!);
        Assert.Equal(before, doc.RootElement.GetProperty("events").GetArrayLength());
        Assert.Equal(t.InstallId, doc.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Nothing_is_sent_while_the_endpoint_is_blank_or_sharing_is_off()
    {
        bool called = false;
        Func<string, Task<string>> post = _ => { called = true; return Task.FromResult("ok"); };

        var blank = Create(endpoint: "");
        blank.SetConsent(true, false);
        blank.Track("boost");
        Assert.False(await blank.FlushAsync(post));

        var off = Create();
        off.SetConsent(false, false);
        Assert.False(await off.FlushAsync(post));
        Assert.False(called);
    }

    [Fact]
    public async Task Feedback_works_with_sharing_off_and_sends_only_what_was_chosen()
    {
        var t = Create();
        string? sent = null;
        Func<string, Task<string>> post = p => { sent = p; return Task.FromResult("ok"); };

        Assert.Equal(FeedbackResult.Sent, await t.SendFeedbackAsync("bug", " It froze ", null, " ", includePc: false, post));
        using (var doc = JsonDocument.Parse(sent!))
        {
            var fb = doc.RootElement.GetProperty("feedback");
            Assert.Equal("It froze", fb.GetProperty("message").GetString());
            foreach (var name in new[] { "rating", "contact", "id", "device" }) Assert.Equal(JsonValueKind.Null, fb.GetProperty(name).ValueKind);
            Assert.False(doc.RootElement.TryGetProperty("batch", out _)); // an older receiver must reject it
        }
        Assert.False(t.HasAnswered);

        t.SetConsent(true, false);
        await t.SendFeedbackAsync("idea", "Add X", 4, "someone", includePc: true, post);
        using (var doc = JsonDocument.Parse(sent!))
        {
            var fb = doc.RootElement.GetProperty("feedback");
            Assert.Equal(4, fb.GetProperty("rating").GetInt32());
            Assert.Equal("someone", fb.GetProperty("contact").GetString());
            Assert.Equal(t.InstallId, fb.GetProperty("id").GetString());
            Assert.True(fb.GetProperty("device").TryGetProperty("cpu", out _));
        }
    }

    [Theory]
    [InlineData("ok", FeedbackResult.Sent)]
    [InlineData("full", FeedbackResult.Full)]
    [InlineData("rejected", FeedbackResult.Failed)]
    [InlineData("<html>error page</html>", FeedbackResult.Failed)]
    public async Task Feedback_counts_as_sent_only_when_the_receiver_stored_it(string reply, FeedbackResult expected) =>
        Assert.Equal(expected, await Create().SendFeedbackAsync("bug", "x", null, null, false, _ => Task.FromResult(reply)));

    [Fact]
    public async Task Feedback_reports_failure_when_offline_or_unconfigured()
    {
        Assert.Equal(FeedbackResult.Failed, await Create().SendFeedbackAsync("bug", "x", null, null, false, _ => throw new HttpRequestException("offline")));
        Assert.Equal(FeedbackResult.Failed, await Create(endpoint: "").SendFeedbackAsync("bug", "x", null, null, false, _ => Task.FromResult("ok")));
    }

    [Fact]
    public void Existing_users_are_asked_again_if_the_consent_version_rises()
    {
        var t = Create();
        using (var key = Registry.CurrentUser.CreateSubKey(_key)) key.SetValue("TelemetryConsentVersion", TelemetryService.ConsentVersion - 1);
        Assert.False(t.HasAnswered);
    }

    [Theory]
    [InlineData(@"C:\Program Files\App\chrome.exe", "chrome.exe")]
    [InlineData("<script>alert(1)</script>.exe", "script.exe")]
    public void App_names_are_reduced_to_plain_file_names(string input, string expected) =>
        Assert.Equal(expected, TelemetryService.SanitizeName(input));

    [Fact]
    public async Task FlushAsync_preserves_unsent_events_when_queue_overflows_during_in_flight_post()
    {
        var t = Create();
        t.SetConsent(true, false);
        // SetConsent queues 1 device profile event; add 179 more so total is 180.
        for (int i = 0; i < 179; i++) t.Track("evt", new() { ["n"] = i });
        Assert.Equal(180, File.ReadAllLines(Queue).Length);

        // FlushAsync snapshots batch of 100 (device + n=0..98).
        // While POST is in flight, enqueue 50 more (n=179..228), overflowing MaxQueued (200) by 30.
        bool ok = await t.FlushAsync(_ =>
        {
            for (int i = 179; i < 229; i++) t.Track("evt", new() { ["n"] = i });
            return Task.FromResult("ok");
        });

        Assert.True(ok);
        var remaining = File.ReadAllLines(Queue);
        // Unsent events are n=99..228 => 130 events.
        Assert.Equal(130, remaining.Length);
        var nums = remaining.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("n").GetInt32()).ToArray();
        Assert.Equal(Enumerable.Range(99, 130).ToArray(), nums);
    }

    [Fact]
    public async Task FlushAsync_preserves_events_from_re_opt_in_during_in_flight_post()
    {
        var t = Create();
        t.SetConsent(true, false);
        t.Track("old", new() { ["tag"] = "before" });

        bool ok = await t.FlushAsync(_ =>
        {
            t.SetConsent(false, false);
            t.SetConsent(true, false);
            t.Track("fresh", new() { ["tag"] = "after" });
            return Task.FromResult("ok");
        });

        Assert.True(ok);
        Assert.Contains("\"tag\":\"after\"", t.PendingText());
    }
}
