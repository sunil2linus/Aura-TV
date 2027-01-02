using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;

namespace AuraTV;

/// <summary>A provider's refusal in words that are safe to show: never its address.</summary>
internal sealed class ProviderException(string why) : Exception(why);

/// <summary>One load for everybody who asks for it. It stops when the last of them has left.</summary>
internal sealed class SharedLoad<T>(Func<CancellationToken, Task<T>> load)
{
    private readonly object _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private Task<T>? _task;
    private int _waiting;
    private bool _dropped;

    /// <summary>False when everybody had left: the caller starts a new load.</summary>
    public bool TryJoin(CancellationToken gone, out Task<T> result)
    {
        lock (_lock)
        {
            if (_dropped) { result = null!; return false; }
            _waiting++;
            _task ??= Task.Run(() => load(_stop.Token));
            result = Wait(_task, gone);
            return true;
        }
    }

    private async Task<T> Wait(Task<T> task, CancellationToken gone)
    {
        try { return await task.WaitAsync(gone); }
        finally
        {
            lock (_lock)
                if (--_waiting == 0 && !task.IsCompleted) { _dropped = true; _stop.Cancel(); }
        }
    }
}

internal sealed partial class HelperServer
{
    private const string VlcAgent = "VLC/3.0.21 LibVLC/3.0.21";
    private readonly HttpClient _noRedirect = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    }) { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>The PC's clock and where this helper may keep files (tests give their own).</summary>
    internal Func<long> Clock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal string CacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraTV", "helper");

    private async Task<HttpResponseMessage> Ask(string url, string? agent, CancellationToken stop)
    {
        using var m = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(agent) && agent.Length < 200)
        {
            m.Headers.UserAgent.Clear();
            m.Headers.TryAddWithoutValidation("User-Agent", agent);
        }
        return await _http.SendAsync(m, HttpCompletionOption.ResponseHeadersRead, stop);
    }

    private static void NeedOk(HttpResponseMessage m)
    {
        if (m.StatusCode != HttpStatusCode.OK) throw new ProviderException("HTTP " + (int)m.StatusCode);
    }

    /// <summary>Everything that the stream holds, or a refusal once it is more than the limit.</summary>
    private static async Task<byte[]> ReadUpTo(Stream s, int max, CancellationToken stop)
    {
        using var all = new MemoryStream();
        byte[] buf = new byte[65536];
        for (int n; (n = await s.ReadAsync(buf, stop)) > 0;)
        {
            if (all.Length + n > max) throw new ProviderException("too big");
            all.Write(buf, 0, n);
        }
        return all.ToArray();
    }

    /// <summary>A .gz file as its content, whatever the server calls it. Anything else unchanged.</summary>
    private static async Task<Stream> Opened(Stream s, CancellationToken stop)
    {
        byte[] head = new byte[2];
        int n = await s.ReadAtLeastAsync(head, 2, throwOnEndOfStream: false, stop);
        Stream all = new Joined(head.AsMemory(0, n), s);
        return n == 2 && head[0] == 0x1F && head[1] == 0x8B ? new GZipStream(all, CompressionMode.Decompress) : all;
    }

    /// <summary>Bytes already read, then the rest of the stream.</summary>
    private sealed class Joined(ReadOnlyMemory<byte> head, Stream rest) : Stream
    {
        private ReadOnlyMemory<byte> _head = head;
        public override async ValueTask<int> ReadAsync(Memory<byte> to, CancellationToken stop = default)
        {
            if (_head.Length == 0) return await rest.ReadAsync(to, stop);
            int n = Math.Min(_head.Length, to.Length);
            _head[..n].CopyTo(to);
            _head = _head[n..];
            return n;
        }
        public override Task<int> ReadAsync(byte[] b, int at, int n, CancellationToken stop) => ReadAsync(b.AsMemory(at, n), stop).AsTask();
        public override int Read(byte[] b, int at, int n) => ReadAsync(b.AsMemory(at, n)).AsTask().GetAwaiter().GetResult();
        protected override void Dispose(bool disposing) { if (disposing) rest.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int at, int n) => throw new NotSupportedException();
    }
}
