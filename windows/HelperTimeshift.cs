using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AuraTV;

/// <summary>
/// A paused channel, kept in pieces of about 4 s and read back by the player, then followed as it comes. One channel at a
/// time: the provider sees one connection, this one. At most 60 minutes, 800 MB and half of the free space. The contract
/// is that of Android's Helper.java.
/// </summary>
internal sealed partial class HelperServer
{
    private const long PieceMs = 4000, KeepMs = 60 * 60_000L;
    internal long MaxRecordingBytes = 800L * 1024 * 1024;
    internal long MinFreeBytes = 64L * 1024 * 1024;
    internal int ReconnectMs = 2000, FirstBytesMs = 20_000;
    /// <summary>The free space where recordings go (tests give their own).</summary>
    internal Func<string, long> FreeSpace = dir => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace;

    private sealed class Piece
    {
        public int Number;
        public long At, Bytes;
        public bool Done;
        public string File = "";
    }

    private sealed class Recording(string id, string url, string dir, long max)
    {
        public readonly string Id = id, Url = url, Dir = dir;
        public readonly long Max = max;
        public readonly List<Piece> Pieces = new();
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource<string?> First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Completed and replaced each time something is added, so that readers wait without asking.</summary>
        public TaskCompletionSource Grew = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FileStream? Lock, Out;
        public int Next, Retries;
        public long Total, Started;
        public bool Live;
        public string Error = "";
    }

    private readonly object _tsLock = new();
    private Recording? _recording;
    private bool _tsClosed;
    private string RecordingsDir => Path.Combine(CacheDir, "timeshift");

    private async Task TimeshiftStart(Request r)
    {
        using var doc = JsonDocument.Parse(r.Body);
        string? url = doc.RootElement.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        if (!WebUrl(url)) { await r.Json(400, "{\"error\":\"no url\"}"); return; }
        Recording t;
        try { t = NewRecording(url!); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await r.Json(502, "{\"error\":\"disk unavailable\"}"); return; }
        string? why;
        try { why = await t.First.Task.WaitAsync(TimeSpan.FromMilliseconds(FirstBytesMs), r.Gone); }
        catch (TimeoutException) { why = "timeout"; }
        catch (OperationCanceledException) { why = "stopped"; }              // the page left before the first bytes
        if (why != null) { StopRecording(t); await r.Json(502, JsonSerializer.Serialize(new { error = why })); return; }
        await r.Json(200, InfoOf(t));
    }

    private Task TimeshiftInfo(Request r) => Find(r) is { } t ? r.Json(200, InfoOf(t)) : r.Json(404, "{\"error\":\"none\"}");

    private Task TimeshiftStop(Request r)
    {
        StopRecording();
        return r.Json(200, "{\"ok\":1}");
    }

    private Recording? Find(Request r)
    {
        string? id = r.Query["id"];
        lock (_tsLock)
            return _recording is { } t && id != null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(id), Encoding.UTF8.GetBytes(t.Id)) ? t : null;
    }

    private string InfoOf(Recording t)
    {
        lock (_tsLock)
            return JsonSerializer.Serialize(new
            {
                id = t.Id, live = t.Live, err = t.Error, from = t.Pieces.Count == 0 ? 0 : t.Pieces[0].At, to = Clock(),
                bytes = t.Total, segs = t.Pieces.Select(p => p.At)
            });
    }

    private Recording NewRecording(string url)
    {
        StopRecording();
        RemoveOldRecordings();
        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        string dir = Path.Combine(RecordingsDir, "rec-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant());
        Directory.CreateDirectory(dir);
        long free = FreeSpace(dir);
        var t = new Recording(id, url, dir, Math.Min(MaxRecordingBytes, free / 2)) { Started = Clock() };
        if (free < MinFreeBytes) { RemoveRecording(dir); throw new IOException("disk full"); }
        // Held while this program records. Left over from a crash, nobody holds it, and the next start removes the folder.
        t.Lock = new FileStream(Path.Combine(dir, "lock"), FileMode.Create, FileAccess.Write, FileShare.None);
        Recording? before;
        lock (_tsLock)
        {
            if (_tsClosed) { t.Lock.Dispose(); RemoveRecording(dir); throw new IOException("closing"); }
            (before, _recording) = (_recording, t);                 // two channels asked at once: the last one stays
        }
        if (before != null) EndRecording(before);
        _ = Task.Run(() => Record(t));
        return t;
    }

    private void StopRecording() => StopRecording(null);
    private void StopRecording(Recording? only)
    {
        Recording? t;
        lock (_tsLock)
        {
            if (_cts.IsCancellationRequested) _tsClosed = true;
            if (only != null && _recording != only) return;
            (t, _recording) = (_recording, null);
        }
        if (t != null) EndRecording(t);
    }

    private void EndRecording(Recording t)
    {
        t.Stop.Cancel();
        lock (_tsLock)
        {
            t.Live = false;
            CloseFile(t);
            t.Pieces.Clear();
            t.First.TrySetResult("stopped");
            t.Grew.TrySetResult();
            t.Lock?.Dispose();
        }
        RemoveRecording(t.Dir);
    }

    private static void CloseFile(Recording t)
    {
        try { t.Out?.Dispose(); } catch (IOException) { }           // a full disk, said once more while closing
        t.Out = null;
    }

    /// <summary>The files of this helper by their names, one by one. Anything else in the folder keeps it there.</summary>
    private static void RemoveRecording(string dir)
    {
        try
        {
            foreach (string f in Directory.EnumerateFiles(dir))
                if (Regex.IsMatch(Path.GetFileName(f), @"^(piece-\d+\.ts|lock)$")) File.Delete(f);
            Directory.Delete(dir, recursive: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void RemoveOldRecordings()
    {
        if (!Directory.Exists(RecordingsDir)) return;
        foreach (string dir in Directory.EnumerateDirectories(RecordingsDir, "rec-*").ToList())
        {
            try
            {
                string held = Path.Combine(dir, "lock");
                if (File.Exists(held)) new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }      // another Aura TV records there
            RemoveRecording(dir);
        }
    }

    private async Task Record(Recording t)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(188 * 1024);
        var stop = t.Stop.Token;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                string why;
                try
                {
                    using var got = await Ask(t.Url, null, stop);
                    NeedOk(got);
                    await using var s = await got.Content.ReadAsStreamAsync(stop);
                    int have = 0;
                    bool aligned = false;
                    while (true)
                    {
                        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        quiet.CancelAfter(20_000);
                        int n = await s.ReadAsync(buf.AsMemory(have, 188 * 1024 - have), quiet.Token);
                        if (n <= 0) break;
                        have += n;
                        int off = 0;
                        if (!aligned)                                         // start on a packet: 0x47 every 188 bytes
                        {
                            while (off + 376 < have && !(buf[off] == 0x47 && buf[off + 188] == 0x47 && buf[off + 376] == 0x47)) off++;
                            if (off + 376 >= have)
                            {
                                if (have > 100_000) throw new ProviderException("not MPEG-TS");
                                continue;
                            }
                            aligned = true;
                        }
                        int whole = (have - off) / 188 * 188;
                        if (whole == 0) continue;
                        if (!Keep(t, buf.AsSpan(off, whole))) return;
                        have -= off + whole;
                        Buffer.BlockCopy(buf, off + whole, buf, 0, have);
                        t.First.TrySetResult(null);
                    }
                    why = "the channel stopped";
                }
                catch (ProviderException e) { why = e.Message; }
                catch (OperationCanceledException) { why = "timeout"; }
                catch (Exception e) when (e is HttpRequestException or IOException) { why = "no answer"; }
                if (stop.IsCancellationRequested) return;
                lock (_tsLock)
                {
                    t.Live = false;
                    // Before the first bytes the page is told at once. It then frees the provider's connection and asks again.
                    if (t.First.TrySetResult(why) || ++t.Retries > 5) { Fail(t, why); return; }
                }
                await Task.Delay(ReconnectMs, stop);
            }
        }
        catch (OperationCanceledException) { }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    /// <summary>Call under _tsLock.</summary>
    private static void Fail(Recording t, string why)
    {
        t.Live = false;
        t.Error = why;
        CloseFile(t);
        if (t.Pieces.Count > 0) t.Pieces[^1].Done = true;
        t.Grew.TrySetResult();
    }

    /// <summary>False when the recording is over.</summary>
    private bool Keep(Recording t, ReadOnlySpan<byte> packets)
    {
        lock (_tsLock)
        {
            if (t.Stop.IsCancellationRequested) return false;
            long now = Clock();
            for (int attempt = 0; ; attempt++)
            {
                try { Write(t, packets, now); break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // The disk is full. The older half makes room once; the piece goes on where it was.
                    try { if (t.Out != null) { t.Out.SetLength(t.Pieces[^1].Bytes); t.Out.Position = t.Pieces[^1].Bytes; } }
                    catch (Exception x) when (x is IOException or ObjectDisposedException) { }
                    if (attempt > 0 || t.Pieces.Count < 4) { t.First.TrySetResult("disk full"); Fail(t, "disk full"); return false; }
                    for (int drop = t.Pieces.Count / 2; drop > 0; drop--) DropOldest(t);
                }
            }
            t.Live = true;
            t.Error = "";
            if (t.Retries > 0 && now - t.Started > 60_000) t.Retries = 0;
            while (t.Pieces.Count > 2 && (t.Total > t.Max || now - t.Pieces[0].At > KeepMs)) DropOldest(t);
            var grew = t.Grew;
            t.Grew = new(TaskCreationOptions.RunContinuationsAsynchronously);
            grew.TrySetResult();
            return true;
        }
    }

    private static void Write(Recording t, ReadOnlySpan<byte> packets, long now)
    {
        var last = t.Pieces.Count > 0 ? t.Pieces[^1] : null;
        if (last == null || t.Out == null || now - last.At >= PieceMs || now < last.At)
        {
            string file = Path.Combine(t.Dir, $"piece-{t.Next}.ts");
            var next = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete, 1);
            if (last != null) last.Done = true;
            CloseFile(t);
            t.Out = next;
            t.Pieces.Add(last = new Piece { Number = t.Next++, At = now, File = file });
        }
        t.Out!.Write(packets);
        t.Out.Flush();
        last.Bytes += packets.Length;
        t.Total += packets.Length;
    }

    private static void DropOldest(Recording t)
    {
        var p = t.Pieces[0];
        t.Pieces.RemoveAt(0);
        t.Total -= p.Bytes;
        try { File.Delete(p.File); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>From the piece of that moment, then the channel as it comes, until the player closes.</summary>
    private async Task TimeshiftStream(Request r)
    {
        if (Find(r) is not { } t) { await r.Json(404, "{\"error\":\"none\"}"); return; }
        if (!double.TryParse(r.Query["t"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double at)) at = Clock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(r.Gone, t.Stop.Token);
        int number;
        lock (_tsLock) number = (t.Pieces.LastOrDefault(p => p.At <= at) ?? t.Pieces.FirstOrDefault())?.Number ?? 0;
        await r.Stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"u8.ToArray(), stop.Token);
        byte[] buf = new byte[65536];
        long pos = 0;
        FileStream? f = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                Piece? p;
                Task grew;
                long size;
                bool done, over;
                lock (_tsLock)
                {
                    grew = t.Grew.Task;
                    over = t.Error.Length > 0;
                    p = t.Pieces.Find(x => x.Number >= number);              // the piece wanted, or the oldest still kept
                    (size, done) = p == null ? (0, false) : (p.Bytes, p.Done);
                    if (p != null && p.Number != number) { f?.Dispose(); f = null; (number, pos) = (p.Number, 0); }
                    if (p != null) f ??= new FileStream(p.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
                }
                if (f != null && pos < size)
                {
                    f.Position = pos;
                    int n = await f.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, size - pos)), stop.Token);
                    if (n <= 0) return;
                    await r.Stream.WriteAsync(buf.AsMemory(0, n), stop.Token);
                    pos += n;
                }
                else if (p != null && done) { f?.Dispose(); f = null; number++; pos = 0; }
                else if (over) return;
                else await grew.WaitAsync(stop.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally { f?.Dispose(); }
    }
}
