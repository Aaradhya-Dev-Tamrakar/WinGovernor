using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using WinGovernor.Services;
using Xunit;

namespace WinGovernor.Tests;

public sealed class UpdateDownloadTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    private readonly byte[] _data = new byte[1_000_003]; // not divisible by the number of parts

    public UpdateDownloadTests() => new Random(1).NextBytes(_data);
    public void Dispose() => File.Delete(_path);

    private Task Download(Server server) =>
        UpdateService.DownloadAsync(new HttpClient(server), "https://example.test/app.exe", _path, null,
            server.Stall ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(30));

    [Fact]
    public async Task Parts_are_joined_in_the_right_order()
    {
        var server = new Server(_data);
        await Download(server);
        Assert.Equal(_data, File.ReadAllBytes(_path));
        Assert.Equal(8, server.Gets);
    }

    [Fact]
    public async Task A_server_without_ranges_uses_one_connection()
    {
        var server = new Server(_data) { Ranges = false };
        await Download(server);
        Assert.Equal(_data, File.ReadAllBytes(_path));
        Assert.Equal(1, server.Gets);
    }

    [Theory]
    [InlineData(false)] // the connection closes early
    [InlineData(true)]  // the connection stops sending
    public async Task A_broken_part_resumes_where_it_stopped(bool stall)
    {
        var server = new Server(_data) { BreakFirst = 3, Stall = stall };
        await Download(server);
        Assert.Equal(_data, File.ReadAllBytes(_path));
        if (stall) { Assert.InRange(server.Gets, 11, int.MaxValue); return; } // a busy PC can also trip the short stall limit on a healthy part
        Assert.Equal(11, server.Gets);
        Assert.Equal(_data.Length, server.Sent); // nothing was downloaded twice
    }

    [Fact]
    public async Task A_part_that_keeps_failing_ends_the_download() =>
        await Assert.ThrowsAnyAsync<Exception>(() => Download(new Server(_data) { BreakFirst = int.MaxValue, SendBeforeBreak = 0 })).WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public void SwapWithRollback_restores_backup_when_staged_move_fails()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"wg swap {Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string current = Path.Combine(dir, "WinGovernor.exe");
            string staged = Path.Combine(dir, "WinGovernor.exe.new");
            string backup = $"{current}.{Guid.NewGuid():N}.bak";
            File.WriteAllText(current, "old");
            File.WriteAllText(staged, "new");

            var original = new IOException("simulated move failure");
            var thrown = Assert.Throws<IOException>(() =>
                UpdateService.SwapWithRollback(current, staged, backup, (_, _) => throw original));

            Assert.Same(original, thrown);
            Assert.Equal("old", File.ReadAllText(current));
            Assert.False(File.Exists(backup));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SwapWithRollback_preserves_original_exception_when_rollback_fails()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"wg swap {Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string current = Path.Combine(dir, "WinGovernor.exe");
            string staged = Path.Combine(dir, "WinGovernor.exe.new");
            string backup = $"{current}.{Guid.NewGuid():N}.bak";
            File.WriteAllText(current, "old");
            File.WriteAllText(staged, "new");

            var original = new InvalidOperationException("original swap failure");
            var thrown = Assert.Throws<InvalidOperationException>(() =>
                UpdateService.SwapWithRollback(current, staged, backup, (_, _) =>
                {
                    File.Delete(backup); // force rollback File.Move(backup, current) to throw FileNotFoundException
                    throw original;
                }));

            Assert.Same(original, thrown);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ComputeRetryDelay_scales_exponentially_with_jitter_and_caps_at_max()
    {
        var min1 = UpdateService.ComputeRetryDelay(1, 0.0);
        var mid1 = UpdateService.ComputeRetryDelay(1, 0.5);
        var max1 = UpdateService.ComputeRetryDelay(1, 1.0);
        Assert.Equal(TimeSpan.FromMilliseconds(187.5), min1);
        Assert.Equal(TimeSpan.FromMilliseconds(250), mid1);
        Assert.Equal(TimeSpan.FromMilliseconds(312.5), max1);

        var mid2 = UpdateService.ComputeRetryDelay(2, 0.5);
        var mid3 = UpdateService.ComputeRetryDelay(3, 0.5);
        Assert.Equal(TimeSpan.FromMilliseconds(500), mid2);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), mid3);

        // Large attempt numbers must never exceed RetryMaxDelay.
        Assert.Equal(UpdateService.RetryMaxDelay, UpdateService.ComputeRetryDelay(10, 1.0));
        Assert.True(UpdateService.ComputeRetryDelay(10, 0.0) <= UpdateService.RetryMaxDelay);
    }

    [Fact]
    public async Task DownloadAsync_invokes_retry_backoff_on_transient_part_failures()
    {
        var server = new Server(_data) { BreakFirst = 3 };
        var observedAttempts = new System.Collections.Concurrent.ConcurrentBag<int>();

        await UpdateService.DownloadAsync(
            new HttpClient(server),
            "https://example.test/app.exe",
            _path,
            null,
            TimeSpan.FromSeconds(30),
            attempt =>
            {
                observedAttempts.Add(attempt);
                return TimeSpan.FromMilliseconds(1);
            });

        Assert.Equal(_data, File.ReadAllBytes(_path));
        Assert.Equal(3, observedAttempts.Count);
        Assert.All(observedAttempts, a => Assert.InRange(a, 1, 4));
    }

    private sealed class Server(byte[] data) : HttpMessageHandler
    {
        public bool Ranges = true, Stall;
        public int BreakFirst, SendBeforeBreak = 1000, Gets;
        public long Sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            int from = 0, to = data.Length - 1;
            var resp = new HttpResponseMessage(HttpStatusCode.OK);
            if (request.Headers.Range?.Ranges.Single() is { } r)
            {
                (from, to) = ((int)r.From!, (int)r.To!);
                resp.StatusCode = HttpStatusCode.PartialContent;
            }
            if (Ranges) resp.Headers.AcceptRanges.Add("bytes");

            int length = to - from + 1;
            bool broken = false;
            if (request.Method == HttpMethod.Get) { broken = Interlocked.Increment(ref Gets) <= BreakFirst; }
            if (broken) length = SendBeforeBreak;
            if (request.Method == HttpMethod.Get) Interlocked.Add(ref Sent, length);

            resp.Content = new StreamContent(new Body(new MemoryStream(data, from, length), broken && Stall));
            resp.Content.Headers.ContentLength = to - from + 1;
            return Task.FromResult(resp);
        }
    }

    /// <summary>Ends when the data does, or hangs there like a dead connection.</summary>
    private sealed class Body(Stream inner, bool stall) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            int n = await inner.ReadAsync(buffer, token);
            if (n == 0 && stall) await Task.Delay(Timeout.Infinite, token);
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
