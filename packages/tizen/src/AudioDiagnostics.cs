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
    int? previousPosition;
    string observedSelection;
    bool observed;
    int snapshots;

    public AudioDiagnostics(int load, Dictionary<string, object> message)
    {
        this.load = load;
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
            string codec = count > 0 ? Read(() => Safe(Call(player.StreamInfo, "GetAudioCodec"))) : "?";
            string properties = count > 0 ? Read(() =>
            {
                object p = Call(player.StreamInfo, "GetAudioProperties");
                return "channels=" + Property(p, "Channels") + " rate=" + Property(p, "SampleRate")
                    + " bitrate=" + Property(p, "BitRate");
            }) : "channels=? rate=? bitrate=?";
            Write(stage + " native_count=" + count + " native_selected=" + selected
                + " native_tracks=[" + string.Join(",", tracks) + "] codec=" + codec + " " + properties);
        }
        catch (Exception error) { Write(stage + " native_tracks=unknown (" + error.GetType().Name + ")"); }
    }

    // Only the first progressing playback and changes of selected track warrant an extra observation.
    // The existing reporting loop supplies the position; no additional timer or player is created.
    public void Observe(Player player, int position, string selection)
    {
        bool progressed = previousPosition.HasValue && position > previousPosition.Value;
        previousPosition = position;
        if (!progressed || snapshots >= 12 || (observed && selection == observedSelection)) return;
        observed = true;
        observedSelection = selection;
        snapshots++;
        Capture(player, "progress");
        _ = Task.Run(() => Write("progress routes=" + Routes()));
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
    static string Property(object owner, string property) => Read(() => Safe(owner?.GetType().GetProperty(property)?.GetValue(owner)));

    static string List(IEnumerable values) => values == null ? "?"
        : "[" + string.Join(",", values.Cast<object>().Take(64).Select(Safe)) + "]";

    static string Safe(object value)
    {
        if (value == null) return "?";
        string text = value.ToString();
        return text != null && Regex.IsMatch(text, @"\A[A-Za-z0-9 ._+\-]{1,48}\z") ? text : "?";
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
