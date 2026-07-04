using System;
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
    ///     Minimal ElevenLabs REST client - no SDK dependency.
    ///     TTS returns raw PCM 16bit mono at the requested sample rate.
    ///     STT (Scribe) transcribes a WAV buffer to text.
    /// </summary>
    public class ElevenLabsAPI
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        public static readonly string DEFAULT_VOICE_ID = "21m00Tcm4TlvDq8ikWAM"; //Rachel
        public static readonly string DEFAULT_TTS_MODEL = "eleven_flash_v2_5";
        public static readonly string DEFAULT_STT_MODEL = "scribe_v1";

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        private readonly string apiKey;

        public ElevenLabsAPI(string apiKey)
        {
            this.apiKey = apiKey;
        }

        public async Task<byte[]> TextToSpeechAsync(string msg, string voiceId, int sampleRate, double speed = 1.0)
        {
            if (string.IsNullOrEmpty(voiceId))
            {
                voiceId = DEFAULT_VOICE_ID;
            }

            var url = $"https://api.elevenlabs.io/v1/text-to-speech/{voiceId}?output_format=pcm_{sampleRate}";

            //ElevenLabs accepts 0.7 - 1.2
            speed = Math.Clamp(speed, 0.7, 1.2);

            var body = JsonSerializer.Serialize(new
            {
                text = msg,
                model_id = DEFAULT_TTS_MODEL,
                voice_settings = new { speed }
            });

            using (var request = new HttpRequestMessage(HttpMethod.Post, url))
            {
                request.Headers.Add("xi-api-key", apiKey);
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");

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

        public async Task<string> SpeechToTextAsync(byte[] wavBytes)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, "https://api.elevenlabs.io/v1/speech-to-text"))
            {
                request.Headers.Add("xi-api-key", apiKey);

                var form = new MultipartFormDataContent();
                form.Add(new StringContent(DEFAULT_STT_MODEL), "model_id");

                var fileContent = new ByteArrayContent(wavBytes);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                form.Add(fileContent, "file", "transmission.wav");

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
