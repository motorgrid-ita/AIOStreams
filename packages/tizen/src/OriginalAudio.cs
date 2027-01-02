using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

// Test-only, independent of Player.AudioTrackInfo. This reads the actual
// Matroska Tracks element (RFC 9559), never guesses codec/language from names.
sealed class OriginalAudioTrack
{
    public ulong Number;
    public string Language;
    public string Codec;
    public bool Enabled;
    public ulong? Channels;
    public bool DefaultLanguage;

    public bool Italian => Language != null && Regex.IsMatch(Language, @"\A(?:it|ita)(?:-|\z)", RegexOptions.IgnoreCase);
    public string Description => "#" + Number + " " + Language + " " + Codec
        + (Channels.HasValue ? " " + Channels.Value + "ch" : "")
        + (Enabled ? "" : " (disabilitata)")
        + (DefaultLanguage ? " (lingua predef.)" : "");
}

sealed class OriginalAudioResult
{
    public IReadOnlyList<OriginalAudioTrack> Tracks { get; }
    public string Status { get; }
    public int BytesRead { get; }
    public bool Redirected { get; }
    public long? TotalSize { get; }
    public bool Verified => Tracks != null;

    public OriginalAudioResult(string status, IReadOnlyList<OriginalAudioTrack> tracks = null, int bytesRead = 0,
        bool redirected = false, long? totalSize = null)
    { Status = status; Tracks = tracks; BytesRead = bytesRead; Redirected = redirected; TotalSize = totalSize; }
}

static class MatroskaAudio
{
    const uint Ebml = 0x1A45DFA3, Segment = 0x18538067, Tracks = 0x1654AE6B;
    const uint Entry = 0xAE, DocType = 0x4282;
    const int MaxEntries = 128;
    struct Element
    {
        public uint Id;
        public int Data;
        public ulong Size;
        public bool Unknown;
        public bool End(int limit, out int end)
        {
            end = 0;
            if (Unknown || Data > limit || Size > (ulong)(limit - Data)) return false;
            end = Data + (int)Size;
            return true;
        }
    }

    static int Width(byte b)
    {
        if (b == 0) return 0;
        int n = 1, bit = 128;
        while ((b & bit) == 0) { n++; bit >>= 1; }
        return n;
    }

    static bool Header(byte[] b, int at, int limit, out Element e)
    {
        e = default;
        if (at >= limit || at < 0) return false;
        int idWidth = Width(b[at]);
        if (idWidth == 0 || idWidth > 4 || idWidth > limit - at) return false;
        uint id = 0;
        for (int i = 0; i < idWidth; i++) id = (id << 8) | b[at++];
        if (at >= limit) return false;
        int width = Width(b[at]);
        if (width == 0 || width > 8 || width > limit - at) return false;
        ulong size = (ulong)(b[at++] & (0xFF >> width));
        for (int i = 1; i < width; i++) size = (size << 8) | b[at++];
        e = new Element { Id = id, Data = at, Size = size, Unknown = size == ((1UL << (7 * width)) - 1) };
        return true;
    }

    static bool UInt(byte[] b, Element e, out ulong value)
    {
        value = 0;
        if (e.Unknown || e.Size == 0 || e.Size > 8 || !e.End(b.Length, out int end)) return false;
        for (int i = e.Data; i < end; i++) value = (value << 8) | b[i];
        return true;
    }

    static string Ascii(byte[] b, Element e, int max)
    {
        if (e.Unknown || e.Size == 0 || e.Size > (ulong)max || !e.End(b.Length, out int end)) return null;
        for (int i = e.Data; i < end; i++) if (b[i] < 32 || b[i] > 126) return null;
        return Encoding.ASCII.GetString(b, e.Data, end - e.Data);
    }

    static string Lang(string value) => value != null && Regex.IsMatch(value, @"\A[A-Za-z]{2,8}(?:-[A-Za-z0-9]{1,8})*\z")
        ? value.ToLowerInvariant() : "?";
    static string Codec(string value) => value != null && Regex.IsMatch(value, @"\AA_[A-Za-z0-9_/.+\-]{1,60}\z")
        ? value : "?";

    public static OriginalAudioResult Parse(byte[] b, bool redirected = false, long? totalSize = null)
    {
        OriginalAudioResult Fail(string status) => new OriginalAudioResult(status, bytesRead: b.Length, redirected: redirected);
        if (!Header(b, 0, b.Length, out var ebml) || ebml.Id != Ebml)
            return Fail("formato non MKV/WebM");
        if (!ebml.End(b.Length, out int at)) return Fail("intestazione EBML incompleta");
        string doc = null;
        for (int i = ebml.Data; i < at;)
        {
            if (!Header(b, i, at, out var e) || !e.End(at, out i)) return Fail("intestazione EBML non valida");
            if (e.Id == DocType) doc = Ascii(b, e, 16);
        }
        if (doc != "matroska" && doc != "webm") return Fail("formato non MKV/WebM");

        while (at < b.Length)
        {
            if (!Header(b, at, b.Length, out var e)) return Fail("segmento incompleto");
            if (e.Id != Segment)
            {
                if (!e.End(b.Length, out at)) return Fail("segmento non trovato nel limite");
                continue;
            }
            int limit = e.End(b.Length, out int end) ? end : b.Length;
            for (int i = e.Data; i < limit;)
            {
                if (!Header(b, i, limit, out var child)) return Fail("Tracks non trovato nel limite");
                if (!child.End(limit, out i)) return Fail("Tracks non interamente disponibile nel limite");
                if (child.Id != Tracks) continue;
                var list = ReadTracks(b, child, i);
                return list == null ? Fail("tabella Tracks non valida")
                    : new OriginalAudioResult("tabella Tracks letta (" + doc + ")", list, b.Length, redirected, totalSize);
            }
            return Fail("Tracks non trovato nel limite");
        }
        return Fail("segmento non trovato nel limite");
    }

    static List<OriginalAudioTrack> ReadTracks(byte[] b, Element tracks, int end)
    {
        var result = new List<OriginalAudioTrack>();
        var numbers = new HashSet<ulong>();
        int count = 0;
        for (int i = tracks.Data; i < end;)
        {
            if (!Header(b, i, end, out var e) || !e.End(end, out i)) return null;
            if (e.Id != Entry) continue;
            if (++count > MaxEntries) return null;
            if (!ReadEntry(b, e, i, out var number, out var audio) || !numbers.Add(number)) return null;
            if (audio != null) result.Add(audio);
        }
        return count == 0 ? null : result;
    }

    static bool ReadEntry(byte[] b, Element entry, int end, out ulong number, out OriginalAudioTrack audio)
    {
        audio = null; number = 0;
        ulong type = 0, enabled = 1;
        string codec = null, legacy = null, ietf = null;
        bool legacyPresent = false, ietfPresent = false;
        ulong? channels = null;
        var seen = new HashSet<uint>();
        for (int i = entry.Data; i < end;)
        {
            if (!Header(b, i, end, out var e) || !e.End(end, out i)) return false;
            if (e.Id is 0xD7 or 0x83 or 0xB9 or 0x86 or 0x22B59C or 0x22B59D or 0xE1)
                if (!seen.Add(e.Id)) return false;
            switch (e.Id)
            {
                case 0xD7: if (!UInt(b, e, out number)) return false; break;
                case 0x83: if (!UInt(b, e, out type)) return false; break;
                case 0xB9: if (!UInt(b, e, out enabled) || enabled > 1) return false; break;
                case 0x86: codec = Ascii(b, e, 64); break;
                case 0x22B59C: legacyPresent = true; legacy = Ascii(b, e, 64); break;
                case 0x22B59D: ietfPresent = true; ietf = Ascii(b, e, 64); break;
                case 0xE1:
                    for (int j = e.Data; j < i;)
                    {
                        if (!Header(b, j, i, out var f) || !f.End(i, out j)) return false;
                        if (f.Id == 0x9F)
                        {
                            if (!UInt(b, f, out var n) || n == 0) return false;
                            channels = n;
                        }
                    }
                    break;
            }
        }
        if (number == 0 || type == 0 || codec == null) return false;
        if (type != 2) return true;
        // RFC 9559: BCP47 supersedes the legacy language. With neither, the
        // legacy schema defaults to eng; label that fact, not inferred speech.
        audio = new OriginalAudioTrack {
            Number = number, Codec = Codec(codec), Enabled = enabled == 1, Channels = channels,
            Language = ietfPresent ? Lang(ietf) : legacyPresent ? Lang(legacy) : "eng",
            DefaultLanguage = !ietfPresent && !legacyPresent
        };
        return true;
    }
}

static class OriginalAudioProbe
{
    public const int Cap = 2 * 1024 * 1024;
    // At most a single bounded body, after up to five header-only redirects.
    // No headers/addresses/URLs are surfaced in the diagnostic result.
    public static async Task<OriginalAudioResult> Read(string url, string userAgent, string cookie,
        CancellationToken cancel, HttpMessageHandler testHandler = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var origin) || !HttpUri(origin))
            return new OriginalAudioResult("URL non HTTP(S)");
        if (origin.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            || origin.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase))
            return new OriginalAudioResult("manifesto streaming non analizzato");

        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        using (var client = new HttpClient(testHandler ?? new HttpClientHandler
        { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None }))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var token = deadline.Token;
            Uri target = origin;
            int received = 0;
            bool redirected = false;
            try
            {
                for (int hop = 0; hop <= 5; hop++)
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, target))
                    {
                        request.Headers.Range = new RangeHeaderValue(0, Cap - 1);
                        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                        if (HeaderSafe(userAgent)) request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                        if (SameOrigin(origin, target) && HeaderSafe(cookie)) request.Headers.TryAddWithoutValidation("Cookie", cookie);
                        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                        {
                            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                            {
                                var location = response.Headers.Location;
                                if (location == null || !Uri.TryCreate(target, location, out var next) || !HttpUri(next)
                                    || (target.Scheme == "https" && next.Scheme != "https"))
                                    return new OriginalAudioResult("redirect non utilizzabile");
                                target = next; redirected = true; continue;
                            }
                            // Never download a full body from servers ignoring or misreporting ranges.
                            if (response.StatusCode != HttpStatusCode.PartialContent)
                                return new OriginalAudioResult("Range non disponibile (HTTP " + (int)response.StatusCode + ")");
                            var range = response.Content.Headers.ContentRange;
                            if (range == null || range.Unit != "bytes" || range.From != 0
                                || !range.To.HasValue || range.To.Value < 0 || range.To.Value >= Cap
                                || !range.Length.HasValue || range.Length.Value <= range.To.Value
                                || response.Content.Headers.ContentEncoding.Any(x => !x.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                                return new OriginalAudioResult("risposta Range non valida");
                            int length = (int)range.To.Value + 1;
                            if (response.Content.Headers.ContentLength is long declared && declared != length)
                                return new OriginalAudioResult("lunghezza Range non coerente");
                            var bytes = new byte[length];
                            using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                while (received < length)
                                {
                                    int n = await stream.ReadAsync(bytes, received, length - received, token).ConfigureAwait(false);
                                    if (n == 0) return new OriginalAudioResult("Range interrotto", bytesRead: received);
                                    received += n;
                                }
                            return MatroskaAudio.Parse(bytes, redirected, range.Length.Value);
                        }
                    }
                }
                return new OriginalAudioResult("troppi redirect");
            }
            catch (OperationCanceledException) { return new OriginalAudioResult("lettura annullata/scaduta", bytesRead: received); }
            catch (Exception error) { return new OriginalAudioResult("lettura non disponibile (" + error.GetType().Name + ")", bytesRead: received); }
        }
    }
    static bool HttpUri(Uri uri) => (uri.Scheme == "https" || uri.Scheme == "http") && string.IsNullOrEmpty(uri.UserInfo);
    static bool SameOrigin(Uri a, Uri b) => a.Scheme == b.Scheme && a.Host == b.Host && a.Port == b.Port;
    static bool HeaderSafe(string value) => !string.IsNullOrEmpty(value) && value.Length <= 16384 && !value.Contains("\r") && !value.Contains("\n");
}
