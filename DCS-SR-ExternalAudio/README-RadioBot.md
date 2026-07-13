# ExternalAudio Radio Bot mode (`--listen`) — ElevenLabs STT/TTS prototype

**Status: local prototype / RFC.** This branch exists to demonstrate the concept before
proposing anything upstream. Nothing here is final — see [Design options](#design-options--how-this-could-pivot)
for the shapes this could take depending on maintainer preference.

## What it does

Adds a persistent "radio bot" mode to the ExternalAudio tool so an **external LLM process
can hold a conversation on an SRS radio net**:

```
players on SRS radios
        │  (normal SRS voice traffic)
        ▼
SRS Server ◄──────────────────────────────┐
        │                                 │
        ▼                                 │
ExternalAudio --listen (this tool)        │
        │ per-transmission Opus→PCM       │ TTS audio (Opus, 40ms frames)
        │ ElevenLabs STT                  │ ElevenLabs TTS
        ▼                                 │
[botDir]/stt-out/transcripts.jsonl   [botDir]/tts-in/*.txt|*.json
        │                                 ▲
        └────────► your LLM bot ──────────┘
              (tails transcripts, writes replies)
```

The tool stays connected as a normal (headless) SRS client on the configured
frequencies. The LLM side is deliberately **out of scope**: any process that can tail a
file and write a file can drive the radio — no SRS internals knowledge needed.

## Usage

```
DCS-SR-ExternalAudio.exe --listen --freqs=251.0 --modulations=AM --coalition=2 ^
    --name="AI-ATC" --elevenLabsKey="xi-..." --botDir="RadioBot"
```

- `--elevenLabsKey` may be omitted if the `ELEVENLABS_API_KEY` environment variable is
  set (keeps the key out of shell history and screen recordings).
- `--voice` is the ElevenLabs **Voice ID** (defaults to a stock voice).
- Multiple frequencies work as elsewhere in the tool: `--freqs=251.0,30.0 --modulations=AM,FM`.

One-shot TTS (the tool's existing behaviour) also gains ElevenLabs as a provider,
selected ahead of Google/Azure/Windows whenever a key is present:

```
DCS-SR-ExternalAudio.exe --text="Radio check" --freqs=251.0 --modulations=AM ^
    --coalition=2 --elevenLabsKey="xi-..." --voice="21m00Tcm4TlvDq8ikWAM"
```

### STT output — `[botDir]/stt-out/transcripts.jsonl`

One JSON object per completed transmission (a transmission ends after ~500 ms of
silence; blips under 400 ms are ignored):

```json
{"time":"2026-07-04T18:22:31.114Z","freqMhz":251.0,"modulation":"AM","from":"Viper 1-1","coalition":2,"durationSec":4.2,"text":"Tower, Viper one one, ten miles east, inbound with information alpha."}
```

### Presence roster — `[botDir]/stt-out/roster.json`

Refreshed every `--rosterInterval` seconds (default 5; disable with `--emitRoster=false`),
this is an aggregate snapshot of **which connected clients are tuned to each covered
frequency** — the same thing the SRS client's "tuned count" shows. The companion bot uses
it to stay off a net nobody is on: no listeners on a frequency means no unprompted
(proactive) calls there, resuming the moment someone tunes in.

```json
{"time":"2026-07-04T18:22:30.006Z","freqs":[
  {"freqMhz":251.0,"modulation":"AM","count":1,"listeners":[
    {"guid":"aB3...","name":"Viper 1-1","coalition":2,"unit":"F-16C_50","allowRecord":true}]},
  {"freqMhz":264.0,"modulation":"AM","count":0,"listeners":[]}
]}
```

Tuning is tested with the same `CanHearTransmission` the SRS client uses, so 1 kHz
tolerance, guard/secondary frequencies and disabled radios behave identically. The bot's
own client is never listed. `allowRecord` is reported but **not** required to count as
present — a pilot who hasn't opted into recording still *hears* the bot. Written
atomically (temp-then-rename) so a reader never sees a half-written file.

### TTS input — `[botDir]/tts-in/`

Drop a file; it is spoken on the radio and moved to `tts-in/processed/`:

- `anything.txt` — plain text, transmitted on the first configured frequency.
- `anything.json` — optional overrides:

```json
{"text":"Viper one one, Tower, report initial.","freq":251.0,"modulation":"AM","voice":"pNInz6obpgDQGcFmaJgB","speed":1.0}
```

`voice` and `speed` (ElevenLabs speech rate, 0.7-1.2) are per-reply overrides;
each falls back to the `--voice` / `--elevenLabsSpeed` default when omitted, so a
caller can give each persona its own voice and rate.

Replies are transmitted one at a time (never talking over ourselves), while listening
continues concurrently.

## Tuning STT/TTS quality for radio

Both directions default to settings suited to an aviation radio net; every one is
overridable. The defaults below are what you get with no extra flags.

### Speech-to-text (Scribe, `--listen`)

| Flag | Default | Why |
|------|---------|-----|
| `--sttModel` | `scribe_v2` | Current Scribe model; **required** for keyterm prompting. `scribe_v1` still selectable. |
| `--sttLanguage` | `en` | Pins the language. Auto-detect slips badly on short, clipped, noisy radio calls; pinning is the single biggest accuracy win. Empty re-enables auto-detect. |
| `--sttTagAudioEvents` | `false` | Scribe otherwise injects `(clicks)`/`(radio static)` for keying and squelch noise straight into the transcript. |
| `--sttKeyterms` | *(none)* | Path to a newline-delimited lexicon (aviation phraseology, airfield/waypoint names) biasing recognition. `#` comments and blank lines ignored. Needs a `scribe_v2` model. |
| `--sttRosterKeyterms` | `true` | Also biases toward the callsigns/names of currently connected clients, so live callsigns transcribe correctly. `--sttRosterKeyterms=false` to disable. |
| `--sttRawPcm` | `true` | Sends the transmission as raw `pcm_s16le_16` (no WAV header) — the documented lower-latency path, and exactly what the listener already holds. |

Keyterms carry a 20% STT surcharge and, above 100 terms per request, a 20 s minimum
billable duration — so the bot de-duplicates and caps the combined lexicon + live-callsign
list at 100. A keyterm request that errors is retried once **without** keyterms, so a
keyterm/model mismatch can never black out transcription.

### Text-to-speech

| Flag | Default | Why |
|------|---------|-----|
| `--elevenLabsModel` | `eleven_flash_v2_5` | Low-latency; supports `--ttsLanguage`. `multilingual_v2` does **not**. |
| `--ttsLanguage` | *(empty)* | ISO-639-1 (e.g. `en`) to force pronunciation/normalisation language. For an ATC deployment set `en`. |
| `--ttsNormalization` | `auto` | Set `off` for ATC so spoken-form numbers (`two seven`, `niner`) pass through verbatim instead of becoming cardinals (`twenty-seven`). Relies on the caller emitting radio phraseology. |
| `--ttsStability` | `0.5` | Raise (≈`0.6`) for a steadier, more consistent controller voice. |
| `--ttsSimilarityBoost` | `0.75` | ElevenLabs `similarity_boost`. |
| `--ttsStyle` | `0.0` | Keep `0` for flat radio delivery and lower latency. |
| `--ttsSpeakerBoost` | `true` | `--ttsSpeakerBoost=false` trims a little latency. |
| `--pronunciationDictionaryId` (`…VersionId`) | *(none)* | An uploaded ElevenLabs pronunciation dictionary applied to every reply — fixes map place-names, aircraft types and phonetics. |

These TTS flags apply to one-shot TTS too; their defaults match the ElevenLabs API
defaults, so existing one-shot behaviour is unchanged unless you set them.

## Recording consent

Transcription is treated exactly like recording, because it is one. The bot honours the
same **per-client `AllowRecord` flag** that SRS's built-in transmission recorder uses
(`AudioRecordingManager` checks it per transmission segment; clients toggle it in client
settings and it syncs to all clients via the server). Transmissions from clients that
have not opted in are **discarded before any audio leaves the machine** — they are never
buffered for STT, never sent to ElevenLabs. The bot's own transmissions default to
recordable (`--Record=true`), matching existing tool behaviour.

## Why the prototype lives here

- ExternalAudio is already a headless SRS client with a text→TTS→Opus→UDP pipeline and
  three TTS providers (Google, Azure, Windows) — ElevenLabs is a natural fourth.
- The UDP voice handler (`Common/Network/Client/UDPVoiceHandler`) already surfaces
  received voice packets; the tool simply never consumed them until now.
- Zero changes to the client, server, or protocol. The whole prototype is additive and
  contained in this one project (plus this README).

## Design options — how this could pivot

Questions we'd want maintainer input on before any PR, roughly in ascending order of
invasiveness:

1. **Stay here, behind `--listen`** (current shape). Smallest diff, but ExternalAudio has
   historically been transmit-only; the name gets a bit dishonest.
2. **Split into a `DCS-SR-RadioBot` project.** Same code, own executable and name, shares
   `Common`/`SharedAudio`. Cleaner story, slightly bigger solution.
3. **Provider abstraction.** `AudioGenerator` currently if/else's over providers; an
   `ITextToSpeech`/`ISpeechToText` interface pair would let Google/Azure/ElevenLabs/local
   Whisper coexist symmetrically. Worth doing if upstream wants more providers; overkill
   for a prototype.
4. **Client-side integration.** Tap `RadioMixingProvider` next to the existing
   `AudioRecordingManager` hook inside the real SRS client, with UI toggles. Best audio
   fidelity (post-jitter-buffer, per-radio) and reuses the consent plumbing directly, but
   touches the flagship client and ties the bot to a running player client.
5. **Server-side transcription.** Hook `UDPVoiceRouter` on the server. Hears everything
   without occupying a client slot, but is the most invasive, raises the consent stakes
   (server operator vs. player choice) and adds cloud dependencies to the server.
6. **Transport alternatives to the file interface.** Files are trivially debuggable and
   language-agnostic, which is why the prototype uses them. If upstream prefers:
   stdin/stdout JSON lines, a named pipe, or a small WebSocket would all slot behind the
   same transcribe/speak seams.
7. **Streaming STT.** Per-transmission batch STT (current) adds ~1–2 s latency after each
   transmission ends — fine for radio etiquette. ElevenLabs/others offer websocket
   streaming STT if sub-second turnarounds ever matter.

## Known prototype limitations

- ElevenLabs model IDs default to `eleven_flash_v2_5` (TTS) and `scribe_v2` (STT), current
  as of mid-2026, and are now overridable via `--elevenLabsModel` / `--sttModel`; endpoints
  remain hard-coded.
- Simultaneous transmissions from two players on the same frequency are transcribed as
  separate streams (keyed by sending client), not mixed — arguably a feature.
- Retransmitted/relayed packets are attributed to the original client; encryption is
  ignored (bot radios are unencrypted).
- No unit tests yet — the seams to test (transmission assembly, consent gate, reply file
  parsing) are isolated in `Client/RadioBotClient.cs`.
