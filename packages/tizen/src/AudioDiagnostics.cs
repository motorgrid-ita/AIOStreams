using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Tizen.Multimedia;

/// Experimental observation only. The native player, its selection and its errors remain authoritative.
/// Optional API calls use reflection because the app must still target Tizen API 4.
sealed class AudioDiagnostics
{
    static readonly Lazy<string> codecClaims = new Lazy<string>(() => Read(() => List(
        Type.GetType("Tizen.Multimedia.MediaCodec.MediaCodec, Tizen.Multimedia.MediaCodec")
            ?.GetProperty("SupportedAudioCodecs", BindingFlags.Public | BindingFlags.Static)
            ?.GetValue(null) as IEnumerable)));

    readonly int load;
    readonly Action<string> display;
    int? previousPosition;
    string observedSelection;
    bool observed;
    bool confirmPending;
    int observedPosition;
    int snapshots;
    OriginalAudioResult original;
    string nativeDetail;
    List<string> nativeLanguages;
    int nativeCount;

    public AudioDiagnostics(int load, Dictionary<string, object> message, Action<string> display = null)
    {
        this.load = load;
        this.display = display;
        message.TryGetValue("audioLanguages", out object languages);
        Write("begin preferred=" + List(languages as IEnumerable<object>));
        // These are claims by the platform, not proof of decoding or HDMI passthrough.
        _ = Task.Run(() => Write("device claims=" + Read(() => codecClaims.Value)
            + " routes=" + Routes()));
    }

    public void Capture(Player player, string stage)
    {
        try
        {
            var info = player.AudioTrackInfo;
            int count = info.GetCount();
            int selected = count > 0 ? info.Selected : -1;
            var tracks = new List<string>();
            for (int i = 0; i < Math.Min(count, 64); i++)
            {
                int index = i;
                tracks.Add(index + ":" + Read(() => Safe(info.GetLanguageCode(index))));
            }
            // Codec and properties, when exposed, describe the current audio stream only.
            // Never guess that an omitted track has a particular codec.
            string codec = count > 0 ? Read(() => SafeCodec(Call(player.StreamInfo, "GetAudioCodec"))) : "?";
            object properties = null;
            if (count > 0)
            {
                try { properties = Call(player.StreamInfo, "GetAudioProperties"); }
                catch (Exception) { }
            }
            string channels = Property(properties, "Channels");
            string rate = Property(properties, "SampleRate");
            string bitrate = Property(properties, "BitRate");
            Write(stage + " native_count=" + count + " native_selected=" + selected
                + " native_tracks=[" + string.Join(",", tracks) + "] codec=" + codec
                + " channels=" + channels + " rate=" + rate + " bitrate=" + bitrate);
            if (stage.StartsWith("progress", StringComparison.Ordinal))
            {
                string language = selected >= 0 && selected < count
                    ? Read(() => Safe(info.GetLanguageCode(selected))) : "?";
                string selection = selected >= 0 && selected < count
                    ? (selected + 1) + "/" + count + " (" + Show(language) + ")" : "nessuna / " + count;
                nativeCount = count;
                nativeLanguages = tracks.Select(t => t.Substring(t.IndexOf(':') + 1)).ToList();
                nativeDetail = "Traccia nativa: " + selection + "\nCodec riportato: " + Show(codec)
                    + "\nCanali: " + Show(channels) + "  |  Hz: " + Show(rate)
                    + "\nBitrate audio (bit/s): " + Show(bitrate);
                Render();
            }
        }
        catch (Exception error)
        {
            Write(stage + " native_tracks=unknown (" + error.GetType().Name + ")");
            if (stage.StartsWith("progress", StringComparison.Ordinal))
            {
                nativeLanguages = null;
                nativeDetail = "Dati audio non disponibili (" + error.GetType().Name + ")";
                Render();
            }
        }
    }

    public void SetOriginal(OriginalAudioResult result)
    {
        original = result;
        Write("original " + result.Status + " bytes=" + result.BytesRead
            + " total_size=" + result.TotalSize + " redirect=" + result.Redirected + (result.Verified
                ? " tracks=[" + string.Join(", ", result.Tracks.Select(t => t.Description)) + "]" : ""));
        Render();
    }

    static bool Italian(string lang) => lang != null && Regex.IsMatch(lang, @"\A(?:it|ita)(?:-|\z)", RegexOptions.IgnoreCase);
    static bool Unknown(string lang) => string.IsNullOrEmpty(lang) || lang.StartsWith("?")
        || lang.Equals("und", StringComparison.OrdinalIgnoreCase) || lang.Equals("unknown", StringComparison.OrdinalIgnoreCase);

    void Render()
    {
        var text = new List<string> { nativeDetail ?? "Dati nativi in attesa..." };
        if (nativeLanguages != null)
        {
            text.Add("Tizen (" + nativeCount + "): " + string.Join(", ", nativeLanguages.Take(16))
                + (nativeLanguages.Count > 16 || nativeCount > nativeLanguages.Count ? ", ..." : ""));
        }
        if (original == null) text.Add("\nFILE: lettura indipendente in corso...");
        else if (!original.Verified) text.Add("\nFILE: " + original.Status + " (non verificato)");
        else
        {
            var actual = original.Tracks;
            // Italian tracks first; the count includes every parsed audio TrackEntry.
            var visible = actual.OrderByDescending(t => t.Italian).Take(8).ToList();
            text.Add("\nFILE: " + actual.Count + " audio · Tracks MKV/WebM"
                + (original.TotalSize.HasValue ? " · " + (original.TotalSize.Value / 1073741824d).ToString("F2") + " GiB" : "")
                + (original.Redirected ? " · redirect" : ""));
            text.AddRange(visible.Select(t => t.Description));
            if (actual.Count > visible.Count) text.Add("+" + (actual.Count - visible.Count) + " altre tracce");
            if (nativeLanguages != null)
            {
                int fileIt = actual.Count(t => t.Italian && t.Enabled);
                int nativeIt = nativeLanguages.Count(Italian);
                text.Add("\nITA attive — file: " + fileIt + " | Tizen: " + nativeIt);
                if (fileIt > nativeIt)
                    text.Add(nativeLanguages.Any(Unknown) || nativeLanguages.Count < nativeCount
                        ? "ITA non tutte identificabili (etichette native ignote)"
                        : "Meno tracce ITA esposte da Tizen: causa da verificare");
                else if (fileIt == 0) text.Add("Nessuna traccia attiva etichettata ITA nel file");
            }
        }
        Publish(string.Join("\n", text));
    }

    // Only the first progressing playback and changes of selected track warrant an extra observation.
    // The existing reporting loop supplies the position; no additional timer or player is created.
    public void Observe(Player player, int position, string selection)
    {
        bool progressed = previousPosition.HasValue && position > previousPosition.Value;
        previousPosition = position;
        if (!progressed || snapshots >= 24) return;
        if (!observed || selection != observedSelection)
        {
            observed = true;
            observedSelection = selection;
            observedPosition = position;
            confirmPending = true;
            snapshots++;
            Capture(player, "progress");
            _ = Task.Run(() => Write("progress routes=" + Routes()));
        }
        else if (confirmPending && (long)position - observedPosition >= 1500)
        {
            // Some firmware exposes updated stream properties only after the new
            // track has been playing for a moment. Observe once more, never switch it.
            confirmPending = false;
            snapshots++;
            Capture(player, "progress-confirmed");
        }
    }

    public void Requested(int nativeIndex) => Write("audio_requested native_index=" + nativeIndex);
    public void Error(object code) => Write("native_error=" + Safe(code));
    public void LoadException(Exception error) => Write("load_exception=" + error.GetType().Name
        + " hresult=0x" + error.HResult.ToString("X8"));

    static string Routes() => Read(() =>
    {
        var manager = Type.GetType("Tizen.Multimedia.AudioManager, Tizen.Multimedia");
        var devices = manager?.GetMethod("GetConnectedDevices", Type.EmptyTypes)?.Invoke(null, null) as IEnumerable;
        if (devices == null) return "?";
        // Never log a device name, address, URL or request header.
        return "[" + string.Join(",", devices.Cast<object>().Take(32).Select(device =>
            Property(device, "Type") + "/" + Property(device, "IoDirection") + "/running="
            + Property(device, "IsRunning"))) + "]";
    });

    static object Call(object owner, string method) => owner?.GetType().GetMethod(method, Type.EmptyTypes)?.Invoke(owner, null);
    static string Property(object owner, string property) => Read(() => Safe(
        owner?.GetType().GetProperty(property)?.GetValue(owner)
        ?? owner?.GetType().GetField(property)?.GetValue(owner)));

    static string List(IEnumerable values) => values == null ? "?"
        : "[" + string.Join(",", values.Cast<object>().Take(64).Select(Safe)) + "]";

    static string Safe(object value)
    {
        if (value == null) return "?";
        string text = value.ToString();
        return text != null && Regex.IsMatch(text, @"\A[A-Za-z0-9 ._+\-]{1,48}\z") ? text : "?";
    }

    static string SafeCodec(object value)
    {
        string text = value as string;
        return text != null && Regex.IsMatch(text, @"\A(?:audio/)?[A-Za-z0-9 ._+:()\-]{1,64}\z", RegexOptions.IgnoreCase)
            ? text : "?";
    }

    static string Show(string value) => string.IsNullOrEmpty(value) || value.StartsWith("?") ? "non disponibile" : value;

    void Publish(string text)
    {
        try { display?.Invoke(text); }
        catch (Exception) { }
    }

    static string Read(Func<string> read)
    {
        try { return read() ?? "?"; }
        catch (Exception error) { return "?(" + error.GetType().Name + ")"; }
    }

    void Write(string line)
    {
        // Observation must never turn a valid playback into a failure.
        try { Log.Write("audio-diagnostic load=" + load + " " + line); }
        catch (Exception) { }
    }
}
