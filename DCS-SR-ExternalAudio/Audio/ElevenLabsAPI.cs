using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using NLog;

namespace Ciribob.DCS.SimpleRadio.Standalone.ExternalAudioClient.Audio
{
    /// <summary>
    ///     Tuning for a single ElevenLabs TTS request. Everything the radio bot
    ///     wants to control per transmission, gathered so <see cref="ElevenLabsAPI"/>
    ///     stays free of the CLI option surface.
    /// </summary>
    public class TtsOptions
    {
        public string ModelId = ElevenLabsAPI.DEFAULT_TTS_MODEL;

        // ISO-639-1 code (e.g. "en"). Empty leaves the model to auto-detect.
        // Only honoured by the flash/turbo v2.5 models - multilingual_v2 rejects it.
        public string LanguageCode = "";

        // auto | on | off. "off" passes the text through verbatim so the caller's
        // spoken-form numbers ("two seven", "niner") survive - normalising would
        // turn "27" into "twenty-seven", which is wrong on the radio.
        public string Normalization = "auto";

        // ElevenLabs voice_settings. Speed is clamped to 0.7-1.2; the rest to 0-1.
        public double Stability = 0.5;
        public double SimilarityBoost = 0.75;
        public double Style = 0.0;
        public bool UseSpeakerBoost = true;
        public double Speed = 1.0;

        // Optional pronunciation dictionary (uploaded once to ElevenLabs) to fix
        // map place-names, aircraft types and phonetics. Empty = none.
        public string PronunciationDictionaryId = "";
        public string PronunciationDictionaryVersionId = "";
    }

    /// <summary>
    ///     Tuning for a single ElevenLabs STT (Scribe) request.
    /// </summary>
    public class SttOptions
    {
        public string ModelId = ElevenLabsAPI.DEFAULT_STT_MODEL;

        // ISO-639-1/3 code (e.g. "en"). Empty auto-detects. Pinning the language
        // is a big win on short, clipped, jargon-heavy radio calls where
        // auto-detect can slip to the wrong language and return noise.
        public string LanguageCode = "en";

        // Scribe tags non-speech sounds like "(clicks)"/"(radio static)" by
        // default; on an AM push-to-talk net that is just keying/squelch noise
        // piped into the transcript, so the bot turns it off.
        public bool TagAudioEvents = false;

        // Keyterm prompting biases recognition toward these words/phrases
        // (aviation phraseology + live callsigns). Scribe v2 only; ignored by the
        // caller for other models. Null/empty sends none.
        public IReadOnlyCollection<string> Keyterms;

        // When true the file part is raw 16-bit/16 kHz/mono/little-endian PCM with
        // no WAV header (file_format=pcm_s16le_16) - the lower-latency path, and
        // exactly what the listener already has in hand.
        public bool RawPcm16k = true;

        public bool SupportsKeyterms => ModelId != null && ModelId.StartsWith("scribe_v2");
    }

    /// <summary>
    ///     Minimal ElevenLabs REST client - no SDK dependency.
    ///     TTS returns raw PCM 16bit mono at the requested sample rate.
    ///     STT (Scribe) transcribes an audio buffer to text.
    /// </summary>
    public class ElevenLabsAPI
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        public static readonly string DEFAULT_VOICE_ID = "21m00Tcm4TlvDq8ikWAM"; //Rachel
        public static readonly string DEFAULT_TTS_MODEL = "eleven_flash_v2_5";
        // Scribe v2 is the current model and unlocks keyterm prompting; v1 remains
        // selectable via --sttModel.
        public static readonly string DEFAULT_STT_MODEL = "scribe_v2";

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        private readonly string apiKey;

        public ElevenLabsAPI(string apiKey)
        {
            this.apiKey = apiKey;
        }

        public async Task<byte[]> TextToSpeechAsync(string msg, string voiceId, int sampleRate, TtsOptions opts)
        {
            opts ??= new TtsOptions();

            if (string.IsNullOrEmpty(voiceId))
            {
                voiceId = DEFAULT_VOICE_ID;
            }

            var url = $"https://api.elevenlabs.io/v1/text-to-speech/{voiceId}?output_format=pcm_{sampleRate}";

            var voiceSettings = new Dictionary<string, object>
            {
                //ElevenLabs accepts 0.7 - 1.2 for speed, 0 - 1 for the rest
                ["stability"] = Math.Clamp(opts.Stability, 0.0, 1.0),
                ["similarity_boost"] = Math.Clamp(opts.SimilarityBoost, 0.0, 1.0),
                ["style"] = Math.Clamp(opts.Style, 0.0, 1.0),
                ["use_speaker_boost"] = opts.UseSpeakerBoost,
                ["speed"] = Math.Clamp(opts.Speed, 0.7, 1.2)
            };

            var body = new Dictionary<string, object>
            {
                ["text"] = msg,
                ["model_id"] = string.IsNullOrEmpty(opts.ModelId) ? DEFAULT_TTS_MODEL : opts.ModelId,
                ["voice_settings"] = voiceSettings,
                ["apply_text_normalization"] =
                    string.IsNullOrEmpty(opts.Normalization) ? "auto" : opts.Normalization
            };

            //language_code is only valid on the flash/turbo v2.5 models
            if (!string.IsNullOrWhiteSpace(opts.LanguageCode))
                body["language_code"] = opts.LanguageCode;

            if (!string.IsNullOrWhiteSpace(opts.PronunciationDictionaryId))
            {
                var locator = new Dictionary<string, object>
                {
                    ["pronunciation_dictionary_id"] = opts.PronunciationDictionaryId
                };
                if (!string.IsNullOrWhiteSpace(opts.PronunciationDictionaryVersionId))
                    locator["version_id"] = opts.PronunciationDictionaryVersionId;

                body["pronunciation_dictionary_locators"] = new[] { locator };
            }

            using (var request = new HttpRequestMessage(HttpMethod.Post, url))
            {
                request.Headers.Add("xi-api-key", apiKey);
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

                using (var response = await Http.SendAsync(request))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        var error = await response.Content.ReadAsStringAsync();
                        throw new Exception($"ElevenLabs TTS failed: {response.StatusCode} - {error}");
                    }

                    return await response.Content.ReadAsByteArrayAsync();
                }
            }
        }

        /// <summary>
        ///     Transcribe an audio buffer. When <paramref name="opts"/>.RawPcm16k is
        ///     set the buffer must be raw 16-bit/16 kHz/mono/little-endian PCM;
        ///     otherwise a WAV (or other container) is expected.
        /// </summary>
        public async Task<string> SpeechToTextAsync(byte[] audioBytes, SttOptions opts)
        {
            opts ??= new SttOptions();

            using (var request = new HttpRequestMessage(HttpMethod.Post, "https://api.elevenlabs.io/v1/speech-to-text"))
            {
                request.Headers.Add("xi-api-key", apiKey);

                var form = new MultipartFormDataContent();
                form.Add(new StringContent(string.IsNullOrEmpty(opts.ModelId) ? DEFAULT_STT_MODEL : opts.ModelId),
                    "model_id");

                if (!string.IsNullOrWhiteSpace(opts.LanguageCode))
                    form.Add(new StringContent(opts.LanguageCode), "language_code");

                form.Add(new StringContent(opts.TagAudioEvents ? "true" : "false"), "tag_audio_events");

                //keyterms (Scribe v2) are sent as repeated form fields, one per term
                if (opts.SupportsKeyterms && opts.Keyterms != null)
                    foreach (var term in opts.Keyterms)
                        if (!string.IsNullOrWhiteSpace(term))
                            form.Add(new StringContent(term), "keyterms");

                var fileContent = new ByteArrayContent(audioBytes);
                if (opts.RawPcm16k)
                {
                    //raw PCM, no WAV header - the documented lower-latency path
                    form.Add(new StringContent("pcm_s16le_16"), "file_format");
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    form.Add(fileContent, "file", "transmission.pcm");
                }
                else
                {
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                    form.Add(fileContent, "file", "transmission.wav");
                }

                request.Content = form;

                using (var response = await Http.SendAsync(request))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        var error = await response.Content.ReadAsStringAsync();
                        throw new Exception($"ElevenLabs STT failed: {response.StatusCode} - {error}");
                    }

                    var json = await response.Content.ReadAsStringAsync();

                    using (var doc = JsonDocument.Parse(json))
                    {
                        if (doc.RootElement.TryGetProperty("text", out var text))
                        {
                            return text.GetString();
                        }
                    }

                    return "";
                }
            }
        }

        /// <summary>
        ///     Wraps raw 16bit mono PCM in a WAV (RIFF) header for upload.
        /// </summary>
        public static byte[] PcmToWav(byte[] pcm, int length, int sampleRate)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                var byteRate = sampleRate * 2; //16 bit mono

                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + length);
                writer.Write(Encoding.ASCII.GetBytes("WAVE"));
                writer.Write(Encoding.ASCII.GetBytes("fmt "));
                writer.Write(16);
                writer.Write((short)1); //PCM
                writer.Write((short)1); //mono
                writer.Write(sampleRate);
                writer.Write(byteRate);
                writer.Write((short)2); //block align
                writer.Write((short)16); //bits per sample
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(length);
                writer.Write(pcm, 0, length);

                return stream.ToArray();
            }
        }
    }
}
