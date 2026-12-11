using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

namespace NetzwerkInfo;

/// <summary>Speedtest gegen speed.cloudflare.com (Latenz, Download, Upload).</summary>
static class SpeedTest
{
    public const string Server = "speed.cloudflare.com";
    const string Base = "https://" + Server;
    const int Workers = 6;

    public static readonly HttpClient Http = CreateHttp();
    static readonly byte[] UploadPayload = CreatePayload(8_000_000);

    static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 16,
            AutomaticDecompression = DecompressionMethods.None,
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NetzwerkInfo/1.0");
        client.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        return client;
    }

    static byte[] CreatePayload(int size)
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        return data;
    }

    /// <summary>Misst Ping (Median) und Jitter in Millisekunden.</summary>
    public static async Task<(double ping, double jitter)> MeasureLatencyAsync(CancellationToken ct)
    {
        var samples = new List<double>();
        for (int i = 0; i < 14; i++)
        {
            var sw = Stopwatch.StartNew();
            using var resp = await Http.GetAsync($"{Base}/__down?bytes=0", HttpCompletionOption.ResponseHeadersRead, ct);
            sw.Stop();
            resp.EnsureSuccessStatusCode();
            double ms = sw.Elapsed.TotalMilliseconds - ServerDuration(resp);
            if (i >= 2) samples.Add(Math.Max(0.1, ms)); // die ersten beiden bauen die Verbindung auf
        }

        var sorted = samples.OrderBy(x => x).ToList();
        double median = sorted[sorted.Count / 2];
        double jitter = 0;
        for (int i = 1; i < samples.Count; i++) jitter += Math.Abs(samples[i] - samples[i - 1]);
        jitter /= samples.Count - 1;
        return (median, jitter);
    }

    /// <summary>Liest die Bearbeitungszeit des Servers aus dem Server-Timing-Header (falls vorhanden).</summary>
    static double ServerDuration(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("Server-Timing", out var values)) return 0;
        foreach (var v in values)
        {
            int i = v.IndexOf("dur=", StringComparison.OrdinalIgnoreCase);
            if (i < 0) continue;
            var num = new string(v[(i + 4)..].TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
            if (double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        }
        return 0;
    }

    /// <summary>Misst Durchsatz in Mbit/s über mehrere parallele Verbindungen.</summary>
    public static async Task<double> MeasureThroughputAsync(bool download, double seconds, CancellationToken userCt,
        Action<double> onRate, Action<double> onProgress)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(userCt);
        long bytes = 0;
        Exception? lastError = null;

        var tasks = Enumerable.Range(0, Workers).Select(_ => Task.Run(async () =>
        {
            var buffer = new byte[81920];
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    if (download)
                    {
                        using var resp = await Http.GetAsync($"{Base}/__down?bytes=25000000",
                            HttpCompletionOption.ResponseHeadersRead, cts.Token);
                        resp.EnsureSuccessStatusCode();
                        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                        int n;
                        while ((n = await stream.ReadAsync(buffer, cts.Token)) > 0)
                            Interlocked.Add(ref bytes, n);
                    }
                    else
                    {
                        using var content = new CountingContent(UploadPayload, n => Interlocked.Add(ref bytes, n));
                        using var resp = await Http.PostAsync($"{Base}/__up", content, cts.Token);
                        resp.EnsureSuccessStatusCode();
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) when (!cts.IsCancellationRequested)
                {
                    lastError = ex;
                    try { await Task.Delay(300, cts.Token); } catch (OperationCanceledException) { break; }
                }
            }
        })).ToArray();

        const double warmup = 1.5; // Anlaufphase (TCP Slow Start) wird nicht mitgezählt
        var sw = Stopwatch.StartNew();
        bool warmed = false;
        long warmBytes = 0;
        double warmTime = 0;

        double Rate()
        {
            double t = sw.Elapsed.TotalSeconds;
            long b = Interlocked.Read(ref bytes);
            if (!warmed && t >= warmup) { warmed = true; warmBytes = b; warmTime = t; }
            return warmed && t - warmTime > 0.3
                ? (b - warmBytes) * 8 / (t - warmTime) / 1e6
                : b * 8 / Math.Max(t, 0.001) / 1e6;
        }

        try
        {
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                await Task.Delay(200, userCt);
                onRate(Rate());
                onProgress(Math.Min(1.0, sw.Elapsed.TotalSeconds / seconds));
            }
            double result = Rate();
            if (Interlocked.Read(ref bytes) == 0)
                throw new InvalidOperationException($"{Server} nicht erreichbar" +
                    (lastError != null ? $" ({lastError.Message})" : "."));
            return result;
        }
        finally
        {
            cts.Cancel();
            try { await Task.WhenAll(tasks); } catch { /* Abbruch der Worker ignorieren */ }
        }
    }

    /// <summary>Upload-Inhalt, der gesendete Bytes laufend meldet.</summary>
    sealed class CountingContent : HttpContent
    {
        readonly byte[] data;
        readonly Action<int> onSent;

        public CountingContent(byte[] data, Action<int> onSent)
        {
            this.data = data;
            this.onSent = onSent;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            const int chunk = 65536;
            for (int off = 0; off < data.Length; off += chunk)
            {
                int n = Math.Min(chunk, data.Length - off);
                await stream.WriteAsync(data.AsMemory(off, n), ct);
                onSent(n);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = data.Length;
            return true;
        }
    }
}
