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
{"time":"2026-07-04T18:22:31.114Z","freqMhz":251.0,"modulation":"AM","from":"Viper 1-1","coalition":2,"unitId":16777472,"durationSec":4.2,"text":"Tower, Viper one one, ten miles east, inbound with information alpha."}
```

`unitId` is the DCS unit the sender is transmitting from (`0` if SRS has no unit
for the client). It lets a consumer tie a transmission to a specific aircraft
even when the pilot's name is blank, duplicated, or edited — a name is a
convenience label, `unitId` is the reliable key.

### TTS input — `[botDir]/tts-in/`

Drop a file; it is spoken on the radio and moved to `tts-in/processed/`:

- `anything.txt` — plain text, transmitted on the first configured frequency.
- `anything.json` — optional overrides:

```json
{"text":"Viper one one, Tower, report initial.","freq":251.0,"modulation":"AM","voice":"pNInz6obpgDQGcFmaJgB"}
```

Replies are transmitted one at a time (never talking over ourselves), while listening
continues concurrently.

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

- ElevenLabs model IDs (`eleven_flash_v2_5`, `scribe_v1`) and endpoints are current as of
  mid-2026 and hard-coded; a config knob would come with any real PR.
- Simultaneous transmissions from two players on the same frequency are transcribed as
  separate streams (keyed by sending client), not mixed — arguably a feature.
- Retransmitted/relayed packets are attributed to the original client; encryption is
  ignored (bot radios are unencrypted).
- No unit tests yet — the seams to test (transmission assembly, consent gate, reply file
  parsing) are isolated in `Client/RadioBotClient.cs`.
