using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ElmSharp;
using Tizen.Applications;
using Tizen.Multimedia;

sealed class TvPlayer
{
    const double REPORT_SECONDS = 0.5;

    readonly Window window;
    readonly Action<object> send;
    readonly Action<bool> showVideo;
    Player player;
    AudioDiagnostics audioDiagnostics;
    CancellationTokenSource originalAudioRead;
    int loads;
    bool paused, buffering, seeking, loaded;
    bool pageSubtitles;
    int? nextSeek;
    float speed = 1;
    VideoStreamProperties? video;
    Tizen.Multimedia.Rectangle? frame;
    string fit = "fit";
    IntPtr reporter;

    public TvPlayer(Window window, Action<object> send, Action<bool> showVideo)
    {
        this.window = window;
        this.send = send;
        this.showVideo = showVideo;
    }

    public void Take(Dictionary<string, object> m)
    {
        switch (m.Text("type"))
        {
            case "player-load": _ = Load(m); break;
            case "player-set": Set(m); break;
            case "player-seek": _ = Seek((int)(m.Number("positionMs") ?? 0)); break;
            case "player-stop": Stop(); break;
            case "player-sync": Report(); break;
            case "player-style": Fit(m.Text("fit")); break;
        }
    }

    /// In the window's pixels.
    public void Place(Tizen.Multimedia.Rectangle? next)
    {
        frame = next;
        if (player != null) Show(player);
    }

    /// The page sends its style again for every change to the subtitles.
    void Fit(string next)
    {
        if (next == null || next == fit) return;
        fit = next;
        if (player != null) Show(player);
    }

    void Show(Player on)
    {
        try
        {
            if (frame is Tizen.Multimedia.Rectangle box)
            {
                on.DisplaySettings.Mode = PlayerDisplayMode.Roi;
                on.DisplaySettings.SetRoi(box);
            }
            else
                on.DisplaySettings.Mode = fit == "crop" ? PlayerDisplayMode.CroppedFull
                    : fit == "stretch" ? PlayerDisplayMode.FullScreen
                    : PlayerDisplayMode.LetterBox;
        }
        catch (Exception error) { Log.Write("player: frame: " + error.Message); }
    }

    async Task Load(Dictionary<string, object> m)
    {
        Close();
        int load = ++loads;
        string url = Loopback.Playable(m.Text("url"));
        int startMs = (int)(m.Number("startMs") ?? 0);
        // Its address can hold a key.
        Log.Write("player: loading from " + (Uri.TryCreate(url, UriKind.Absolute, out Uri from) ? from.Host : "?"));
        var next = new Player();
        player = next;
        var diagnostic = audioDiagnostics = new AudioDiagnostics(load, m, text =>
        {
            if (load == loads) ShowAudioDiagnostic(text);
        });
        ShowAudioDiagnostic("In attesa dei dati del lettore...");
        try
        {
            next.Display = new Display(window);
            Show(next);
            // The player takes these two headers alone.
            if (m.TryGetValue("headers", out object h) && h is Dictionary<string, object> headers)
            {
                foreach (var pair in headers)
                {
                    if (pair.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) next.UserAgent = pair.Value as string;
                    else if (pair.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) next.Cookie = pair.Value as string;
                }
            }
            next.BufferingProgressChanged += (s, e) => OnMain(load, () => { buffering = e.Percent < 100; Report(); });
            next.PlaybackCompleted += (s, e) => OnMain(load, () => Ended("eof", null));
            next.ErrorOccurred += (s, e) => OnMain(load, () =>
            {
                diagnostic.Error(e.Error);
                Ended("error", e.Error.ToString());
            });
            next.PlaybackInterrupted += (s, e) => OnMain(load, () => Ended("error", "interrupted: " + e.Reason));
            next.SubtitleUpdated += (s, e) => OnMain(load, () => send(new Dictionary<string, object>
            {
                ["type"] = "player-subtitle-text",
                ["text"] = e.Text,
                ["durationMs"] = (double)e.Duration,
            }));
            next.SetSource(new MediaUriSource(url));
            // A file of its own keeps it from the video's: reading a heavy ASS track stalls every call to it for seconds.
            if (pageSubtitles)
            {
                try { next.SetSubtitle(Path.Combine(Application.Current.DirectoryInfo.Resource, "blank.srt")); }
                catch (Exception error) { Log.Write("player: blank subtitles: " + error.Message); }
            }
            showVideo(true);
            buffering = true;
            Report();
            await next.PrepareAsync();
            if (load != loads) return;
            diagnostic.Capture(next, "prepared");
            if (startMs > 0) await next.SetPlayPositionAsync(startMs, false);
            if (load != loads) return;
            if (speed != 1) next.SetPlaybackRate(speed);
            if (!paused) next.Start();
            loaded = true;
            buffering = false;
            StartOriginalAudioRead(load, m, diagnostic);
            try { video = next.StreamInfo.GetVideoProperties(); }
            catch (Exception error) { Log.Write("player: video: " + error.Message); }
            string tracks = SendTracks();
            Log.Write($"player: loaded {video?.Size.Width}x{video?.Size.Height} at {video?.Fps} fps, {tracks}");
            Event("loaded");
            Event("restart");
            Report();
            reporter = EcoreMainloop.AddTimer(REPORT_SECONDS, () => { Report(); return true; });
        }
        catch (Exception error)
        {
            if (load == loads)
            {
                diagnostic.LoadException(error);
                Ended("error", error.Message);
            }
        }
    }

    void Set(Dictionary<string, object> m)
    {
        if (m.Flag("paused") is bool pause)
        {
            paused = pause;
            var state = State;
            // Until then Load plays it as `paused` says: started during Load's seek, it never ends the seek.
            try
            {
                if (loaded && state == PlayerState.Playing && pause) player.Pause();
                else if (loaded && (state == PlayerState.Paused || state == PlayerState.Ready) && !pause) player.Start();
            }
            catch (InvalidOperationException error)
            {
                paused = !pause;
                Log.Write("player: " + error.Message);
            }
        }
        if (m.Number("speed") is double rate)
        {
            speed = (float)rate;
            if (State is PlayerState state && state != PlayerState.Idle) player.SetPlaybackRate(speed);
        }
        if (player != null && int.TryParse(m.Text("audio"), out int audio))
        {
            audioDiagnostics?.Requested(audio - 1);
            player.AudioTrackInfo.Selected = audio - 1;
        }
        if (m.Flag("pageSubtitles") is bool page) pageSubtitles = page;
        // It has no way to show none, and the page takes none of its lines then.
        if (player != null && int.TryParse(m.Text("subtitle"), out int subtitle))
        {
            try { player.SubtitleTrackInfo.Selected = subtitle - 1; }
            catch (Exception error) { Log.Write("player: subtitle track: " + error.Message); }
        }
        Report();
    }

    /// The player takes one seek at a time.
    async Task Seek(int positionMs)
    {
        if (State is not PlayerState state || state == PlayerState.Idle) return;
        nextSeek = positionMs;
        if (seeking) return;
        int load = loads;
        seeking = true;
        Report();
        while (nextSeek is int target && load == loads)
        {
            nextSeek = null;
            try { await player.SetPlayPositionAsync(target, false); }
            catch (Exception error) { Log.Write("player: seek failed: " + error.Message); }
        }
        if (load != loads) return;
        seeking = false;
        Event("restart");
        Report();
    }

    void Stop()
    {
        // Closing holds up the page's next messages, the one that fills the video's hole among them.
        showVideo(false);
        Close();
    }

    void Close()
    {
        loads++;
        audioDiagnostics = null;
        if (originalAudioRead != null)
        {
            try { originalAudioRead.Cancel(); }
            catch (Exception) { }
            originalAudioRead.Dispose();
            originalAudioRead = null;
        }
        ShowAudioDiagnostic(null);
        (seeking, nextSeek, video, loaded) = (false, null, null, false);
        if (reporter != IntPtr.Zero) EcoreMainloop.RemoveTimer(reporter);
        reporter = IntPtr.Zero;
        if (player == null) return;
        var last = player;
        player = null;
        try
        {
            if (last.State == PlayerState.Playing || last.State == PlayerState.Paused) last.Stop();
            // One still preparing can only be let go of.
            if (last.State == PlayerState.Ready || last.State == PlayerState.Paused) last.Unprepare();
        }
        catch (Exception error) { Log.Write("player: closing: " + error.Message); }
        last.Dispose();
    }

    // Test only. The original source is inspected separately, after successful
    // preparation; never delay native Start, change the URL, or share headers.
    void StartOriginalAudioRead(int load, Dictionary<string, object> message, AudioDiagnostics diagnostic)
    {
        if (message.Flag("live") == true || message.Flag("preview") == true)
        {
            diagnostic.SetOriginal(new OriginalAudioResult("anteprima/live non analizzato"));
            return;
        }
        string url = message.Text("url"), agent = null, cookie = null;
        if (message.TryGetValue("headers", out object h) && h is Dictionary<string, object> headers)
            foreach (var pair in headers)
                if (pair.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) agent = pair.Value as string;
                else if (pair.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) cookie = pair.Value as string;
        originalAudioRead = new CancellationTokenSource();
        var token = originalAudioRead.Token;
        _ = Task.Run(async () =>
        {
            if (token.IsCancellationRequested) return;
            OriginalAudioResult result;
            try { result = await OriginalAudioProbe.Read(url, agent, cookie, token); }
            catch (Exception error) { result = new OriginalAudioResult("lettura non disponibile (" + error.GetType().Name + ")"); }
            if (!token.IsCancellationRequested)
                OnMain(load, () => diagnostic.SetOriginal(result));
        });
    }

    // Test package only, private overlay. Never add, change or remove audio tracks.
    void ShowAudioDiagnostic(string text)
    {
        try
        {
            send(new Dictionary<string, object>
            {
                ["type"] = "audio-diagnostic-overlay",
                ["text"] = text,
            });
        }
        catch (Exception) { }
    }

    void Ended(string reason, string error)
    {
        if (error != null) Log.Write("player: " + error);
        send(new Dictionary<string, object> { ["type"] = "player-ended", ["reason"] = reason, ["error"] = error });
    }

    /// `restart` is the first frame after opening or seeking.
    void Event(string name) => send(new Dictionary<string, object> { ["type"] = "player-event", ["name"] = name });

    void Report()
    {
        var state = new Dictionary<string, object>
        {
            ["type"] = "player-state",
            ["paused"] = paused,
            ["buffering"] = buffering,
            ["seeking"] = seeking,
            ["speed"] = (double)speed,
            ["idle"] = player == null,
        };
        if (State is PlayerState now && now != PlayerState.Idle && now != PlayerState.Preparing)
        {
            // The player can change state between the check and these.
            try
            {
                state["positionMs"] = player.GetPlayPosition();
                state["durationMs"] = player.StreamInfo.GetDuration();
                state["audio"] = Selected(Count(player.AudioTrackInfo.GetCount), () => player.AudioTrackInfo.Selected);
                state["subtitle"] = Selected(Count(player.SubtitleTrackInfo.GetCount), () => player.SubtitleTrackInfo.Selected);
                if (now == PlayerState.Playing && !buffering && !seeking && state["positionMs"] is int position)
                    audioDiagnostics?.Observe(player, position, state["audio"] as string);
                if (video is VideoStreamProperties shown && shown.Size.Width > 0)
                {
                    state["videoWidth"] = (double)shown.Size.Width;
                    state["videoHeight"] = (double)shown.Size.Height;
                    if (shown.Fps > 0) state["frameRate"] = (double)shown.Fps;
                }
            }
            catch (InvalidOperationException) { }
        }
        send(state);
    }

    /// Null without a player or while it can't tell.
    PlayerState? State
    {
        get
        {
            try { return player?.State; }
            catch (InvalidOperationException) { return null; }
        }
    }

    static string Selected(int count, Func<int> selected) => count > 0 && selected() >= 0 ? (selected() + 1).ToString() : null;

    static int Count(Func<int> count)
    {
        try { return count(); }
        catch (InvalidOperationException) { return 0; }
    }

    /// Returns the tracks' languages for the log.
    string SendTracks()
    {
        var tracks = new List<object>();
        var summary = new List<string>();
        void Add(string type, int count, Func<int, string> language)
        {
            var codes = new List<string>();
            for (int i = 0; i < count; i++)
            {
                string code = language(i);
                codes.Add(string.IsNullOrEmpty(code) ? "?" : code);
                tracks.Add(new Dictionary<string, object>
                {
                    ["id"] = (i + 1).ToString(),
                    ["type"] = type,
                    ["language"] = code,
                    ["default"] = type == "audio" && i == 0,
                    ["forced"] = false,
                    ["hearingImpaired"] = false,
                    ["visualImpaired"] = false,
                    ["external"] = false,
                });
            }
            summary.Add($"{type} [{string.Join(", ", codes)}]");
        }
        Add("audio", Count(player.AudioTrackInfo.GetCount), player.AudioTrackInfo.GetLanguageCode);
        Add("subtitle", Count(player.SubtitleTrackInfo.GetCount), player.SubtitleTrackInfo.GetLanguageCode);
        send(new Dictionary<string, object> { ["type"] = "player-tracks", ["tracks"] = tracks });
        return string.Join(", ", summary);
    }

    void OnMain(int load, Action action) => EcoreMainloop.PostAndWakeUp(() =>
    {
        if (load == loads) action();
    });
}
