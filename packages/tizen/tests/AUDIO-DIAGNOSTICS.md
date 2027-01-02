# Temporary Tizen native audio diagnostics

This experiment observes the existing player; it does not transcode, switch audio automatically,
make a codec support decision, change the normal source URL, or alter the web app. It targets the
same Tizen API 4 as the main app. The package ID and label are deliberately different
(`io.github.motorgridita.aiodiagnostics`, **AIOStreams Audio Test**) so that it can coexist with the
daily app; it needs the same server sign-in once in the test app. Do not merge the test identity
or the artifact-only workflow into upstream.

## Build and check

Use the existing pinned renderer, .NET 8 and pnpm from the workspace. Run:

```sh
bash packages/tizen/tests/run-audio-diagnostics-tests.sh
pnpm -F @aiostreams/tizen build:inspectable
```

Sign the generated `packages/tizen/out/io.github.motorgridita.aiodiagnostics-0.19.2.tpk` for the
test TV using the same developer certificate as for other TV packages. The inspectable variant's
existing inspection endpoint is on the TV's loopback only. Close the daily app before launching
the Audio Test app. Test with your authorized media.

Version 0.19.1 also shows the local, read-only AUDIO TEST panel while playback runs.
It reports the native selected track's number/language, the codec returned by StreamInfo,
and audio channel count, sample rate and bitrate where exposed by the firmware. After a
track change the panel is refreshed on advancing playback and once more after 1.5 seconds
of playback. Unknown values stay unknown. Photograph the panel while listening to
the selected language; no PC or log forwarding is needed. It disappears when playback stops.
The codec API is stream-wide and firmware-dependent; the value alone is not proof of the
codec of an omitted track or of decoded/passthrough output. Verify the original track
metadata independently as below.

### Original file comparison (0.19.2)

The test app now reads the actual Matroska/WebM header independently of Tizen and
displays the audio TrackEntry numbers, declared language, raw CodecID, channels if
declared, and disabled flags. BCP47 overrides the legacy language; schema-default
English is marked as a default, not confirmed spoken language. The panel compares
the number of enabled Italian-tagged tracks to the number exposed with Italian
labels by the native player, flagging unknown labels instead of inventing a mapping.
Codec IDs such as A_DTS do not establish the DTS core/HD profile without a frame probe.
Every parsed track is counted; the panel prioritizes Italian and shows up to eight
entries (all are recorded in the filtered local log).

The independent request starts after the native player has prepared and started;
it uses the same input URL, at most 2 MiB via a verified HTTP 206 Range response,
a 10-second cancellation deadline, and up to five redirects. It is cancelled when
the load closes. Cookies are not forwarded across origins, HTTPS downgrade is
refused, and URLs/headers are not shown or logged by the probe. No playback path,
audio selection, or video data is changed. Because a redirecting/failover service
may serve different content to a separate request, check the reported file size and
source identity before drawing conclusions. A native list discrepancy is not itself
proof that a decoder rejected a particular codec.

If Tracks cannot be completely read in the bounded prefix, the server refuses
Range, or the container is not MKV/WebM, the panel explicitly says "non verificato".
It never treats incomplete metadata as zero tracks. MP4/MOV, HLS and other formats
are not supported in this diagnostic phase; SeekHead-directed additional reads and
frame-level audio profile probes are also not implemented.

## On-device observations

Use short sessions, ideally one test file per run. Independently verify the audio tracks in the
original file (e.g. MediaInfo or ffprobe on a computer); stream badges and inferred metadata are
not proof. In particular, use these known cases:

| Test | Original audio tracks | What to check |
| --- | --- | --- |
| A | Italian AC3 / E-AC3 | Audible Italian, native selection and progress |
| B | Italian DTS + English AC3 | Does the native list omit Italian? Is English audible? |
| C | Italian DTS only | Empty list, explicit audio error or silent playback? |
| D | Italian TrueHD + compatible alternate | Observe without assuming incompatibility |
| E | Two Italian tracks with distinct codecs | Can the two native indices be distinguished? |
| F | Repeat A–D with soundbar/eARC (where available) | Observe route and actual output format on the soundbar |

The user must record whether sound is actually heard and, with a receiver, the incoming format.
`SupportedAudioCodecs` and device routes are advisory; a progressing player clock or a listed track
is NOT proof that audio is audible or passed through losslessly. Optional API queries return unknown
where the firmware doesn't expose them. A zero native count is not an exception.

To read the **existing** inspectable logs locally (do not send the full host/renderer logs to a
server), connect the TV with SDB and forward its loopback port:

```powershell
sdb forward tcp:8124 tcp:8124
$client = [System.Net.Sockets.TcpClient]::new("127.0.0.1",8124)
try {
  $stream = $client.GetStream()
  $stream.ReadTimeout = 10000
  $stream.WriteByte(10)
  $reader = [System.IO.StreamReader]::new($stream)
  $reader.ReadToEnd() -split "\r?\n" | Select-String "audio-diagnostic"
} finally {
  $client.Dispose()
  sdb forward --remove tcp:8124
}
```

Keep only the `audio-diagnostic` lines and manually verify them before sharing. They contain session
numbers, language codes, native track indices, optional selected codec/channel details and route
types, not media URLs, auth headers, names of connected devices or raw exception messages.
**Never** interpret an omitted track's exact codec from the native index alone. After testing, exit
or uninstall the isolated Audio Test package; leave the production app in place.

## Scope of the next phase

Use these results before designing a conditional, device-local audio fallback. Do not implement
global codec exclusions, duplicate network reads for already working sources, forced conversion,
or any video decoding/re-encoding. A future fallback must remain compatible with the player
lifecycle in upstream PRs, preserve subtitle/seek/resume behavior, and handle missing/ambiguous
original track metadata conservatively. This branch is not the finished fallback.
