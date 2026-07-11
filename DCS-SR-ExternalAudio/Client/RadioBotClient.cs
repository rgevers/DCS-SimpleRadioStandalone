using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Caliburn.Micro;
using Ciribob.DCS.SimpleRadio.Standalone.Common.Audio.Opus.Core;
using Ciribob.DCS.SimpleRadio.Standalone.Common.Models;
using Ciribob.DCS.SimpleRadio.Standalone.Common.Models.EventMessages;
using Ciribob.DCS.SimpleRadio.Standalone.Common.Models.Player;
using Ciribob.DCS.SimpleRadio.Standalone.Common.Network.Client;
using Ciribob.DCS.SimpleRadio.Standalone.Common.Network.Singletons;
using Ciribob.DCS.SimpleRadio.Standalone.Common.Settings;
using Ciribob.DCS.SimpleRadio.Standalone.ExternalAudioClient.Audio;
using NLog;
using LogManager = NLog.LogManager;
using Timer = Cabhishek.Timers.Timer;

namespace Ciribob.DCS.SimpleRadio.Standalone.ExternalAudioClient.Client;

/// <summary>
///     Persistent "radio bot" mode (--listen).
///
///     Stays connected to the SRS server on the configured frequencies. Each completed
///     incoming transmission is transcribed via ElevenLabs STT and appended as one JSON
///     line to [botDir]/stt-out/transcripts.jsonl. Any .txt or .json file dropped into
///     [botDir]/tts-in is synthesised via ElevenLabs TTS, transmitted on the radio, and
///     then moved to [botDir]/tts-in/processed. An external process (for example an LLM)
///     closes the loop by tailing the transcript file and writing reply files.
///
///     Consent: a transmission is only transcribed when the sending client has
///     AllowRecord set - the same per-client flag the built-in transmission recorder
///     honours. Audio from non-consenting clients is discarded.
/// </summary>
public class RadioBotClient : IHandle<TCPClientStatusMessage>
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    //end of transmission is assumed after this much silence
    private static readonly TimeSpan TRANSMISSION_END_GAP = TimeSpan.FromMilliseconds(500);

    //ignore blips shorter than this - key clicks and squelch tails transcribe as noise
    private static readonly TimeSpan MIN_TRANSMISSION_LENGTH = TimeSpan.FromMilliseconds(400);

    private readonly string Guid = ShortGuid.NewGuid();

    private readonly double[] freq;
    private readonly Modulation[] modulation;
    private readonly byte[] modulationBytes;
    private readonly byte[] encryptionBytes;
    private readonly Program.Options opts;
    private readonly IPEndPoint endPoint;

    private readonly ElevenLabsAPI elevenLabs;

    private readonly string sttOutFile;
    private readonly string ttsInDir;
    private readonly string ttsProcessedDir;
    private readonly object transcriptFileLock = new();

    //serialises outgoing transmissions so replies never talk over each other
    private readonly SemaphoreSlim transmitLock = new(1, 1);

    private readonly ConcurrentDictionary<string, InboundTransmission> inbound = new();

    private readonly TaskCompletionSource completedTCS = new();
    private CancellationTokenSource finished;
    private UDPVoiceHandler udpVoiceHandler;
    private TCPClientHandler srsClientSyncHandler;
    private uint packetNumber = 1;

    private class InboundTransmission
    {
        public readonly MemoryStream Pcm = new();
        public readonly OpusDecoder Decoder = OpusDecoder.Create(AudioGenerator.INPUT_SAMPLE_RATE, 1);
        public long LastPacketTicks;
        public double Frequency;
        public Modulation Modulation;
        public string SenderName = "Unknown";
        public int SenderCoalition;
        public uint SenderUnitId;
        public bool AllowRecord;
        public bool ConsentChecked;
        public bool Finalized;
    }

    private class ReplyFile
    {
        public string Text { get; set; }
        public double? Freq { get; set; }
        public string Modulation { get; set; }
        public string Voice { get; set; }
    }

    public RadioBotClient(double[] freq, Modulation[] modulation, Program.Options opts)
    {
        this.freq = freq;
        this.modulation = modulation;
        this.opts = opts;

        modulationBytes = new byte[modulation.Length];
        for (var i = 0; i < modulationBytes.Length; i++) modulationBytes[i] = (byte)modulation[i];

        encryptionBytes = new byte[modulation.Length];
        for (var i = 0; i < encryptionBytes.Length; i++) encryptionBytes[i] = 0;

        endPoint = new IPEndPoint(IPAddress.Loopback, opts.Port);

        //the shared TCP handler disconnects clients that haven't transmitted
        //for IdleTimeOut seconds - a listener spends most of its life idle
        GlobalSettingsStore.Instance.SetClientSetting(GlobalSettingsKeys.IdleTimeOut, int.MaxValue);

        elevenLabs = new ElevenLabsAPI(opts.ElevenLabsKey);

        var botDir = Path.GetFullPath(opts.BotDir);
        var sttOutDir = Path.Combine(botDir, "stt-out");
        ttsInDir = Path.Combine(botDir, "tts-in");
        ttsProcessedDir = Path.Combine(ttsInDir, "processed");
        sttOutFile = Path.Combine(sttOutDir, "transcripts.jsonl");

        Directory.CreateDirectory(sttOutDir);
        Directory.CreateDirectory(ttsInDir);
        Directory.CreateDirectory(ttsProcessedDir);

        EventBus.Instance.SubscribeOnUIThread(this);
    }

    public async Task HandleAsync(TCPClientStatusMessage message, CancellationToken cancellationToken)
    {
        if (message.Connected)
            ReadyToListen();
        else
            completedTCS.TrySetResult();
    }

    public async Task StartAsync()
    {
        var radioInfoBase = new PlayerRadioInfoBase();

        //register every frequency we should hear - the server only routes audio
        //to clients with a matching radio (radio 0 is the intercom)
        for (var i = 0; i < freq.Length && i + 1 < radioInfoBase.radios.Length; i++)
        {
            radioInfoBase.radios[i + 1].modulation = modulation[i];
            radioInfoBase.radios[i + 1].freq = freq[i];
        }

        radioInfoBase.unitId = opts.UnitId;

        Logger.Info("Radio bot starting - listening on:");
        for (var i = 0; i < freq.Length; i++) Logger.Info($"Frequency: {freq[i]} Hz - {modulation[i]}");
        Logger.Info($"Transcripts (STT out): {sttOutFile}");
        Logger.Info($"Replies (TTS in): {ttsInDir}");

        var srClient = new SRClientBase
        {
            LatLngPosition = new LatLngPosition
            {
                alt = opts.Altitude,
                lat = opts.Latitude,
                lng = opts.Longitude
            },
            AllowRecord = opts.Record,
            ClientGuid = Guid,
            Coalition = opts.Coalition,
            Name = opts.Name,
            RadioInfo = radioInfoBase
        };

        srsClientSyncHandler = new TCPClientHandler(Guid, srClient);

        Console.CancelKeyPress += (sender, args) =>
        {
            args.Cancel = true;
            Logger.Info("Shutting down radio bot");
            completedTCS.TrySetResult();
        };

        using (finished = new CancellationTokenSource())
        {
            srsClientSyncHandler.TryConnect(endPoint);

            await completedTCS.Task;

            finished.Cancel();
        }

        Logger.Info("Finished - Closing");

        udpVoiceHandler?.RequestStop();
        srsClientSyncHandler?.RequestDisconnectAsync();
    }

    private void ReadyToListen()
    {
        if (udpVoiceHandler == null)
        {
            Logger.Info($"Connecting UDP VoIP {endPoint}");
            udpVoiceHandler = new UDPVoiceHandler(Guid, endPoint);
            udpVoiceHandler.Connect();

            _ = Task.Run(ReceiveLoop);
            _ = Task.Run(FinalizeLoopAsync);
            _ = Task.Run(WatchRepliesLoopAsync);
        }
    }

    private void ReceiveLoop()
    {
        var token = finished.Token;
        try
        {
            foreach (var encoded in udpVoiceHandler.EncodedAudio.GetConsumingEnumerable(token))
            {
                var packet = UDPVoicePacket.DecodeVoicePacket(encoded);

                if (packet?.AudioPart1Bytes == null) continue;

                //never process our own traffic
                if (packet.OriginalClientGuid == Guid || packet.Guid == Guid) continue;

                //the server already routes by radio - this guards against multi-frequency packets
                var matched = -1;
                for (var i = 0; i < packet.Frequencies.Length && matched < 0; i++)
                    for (var j = 0; j < freq.Length && matched < 0; j++)
                        if (RadioBase.FreqCloseEnough(packet.Frequencies[i], freq[j]) &&
                            packet.Modulations[i] == (byte)modulation[j])
                            matched = i;

                if (matched < 0) continue;

                //retry if we race with the finaliser marking this transmission complete -
                //the finaliser removes the entry under lock, so the next GetOrAdd is fresh
                var appended = false;
                while (!appended)
                {
                    var tx = inbound.GetOrAdd(packet.OriginalClientGuid, _ => new InboundTransmission());

                    lock (tx)
                    {
                        if (tx.Finalized) continue;

                        tx.LastPacketTicks = DateTime.UtcNow.Ticks;

                        if (!tx.ConsentChecked)
                        {
                            tx.ConsentChecked = true;
                            tx.Frequency = packet.Frequencies[matched];
                            tx.Modulation = (Modulation)packet.Modulations[matched];

                            if (ConnectedClientsSingleton.Instance.TryGetValue(packet.OriginalClientGuid,
                                    out var sender))
                            {
                                tx.AllowRecord = sender.AllowRecord;
                                tx.SenderName = sender.Name;
                                tx.SenderCoalition = sender.Coalition;
                                // The DCS unit the sender is transmitting from. This is the
                                // authoritative link to the aircraft in the mission export -
                                // unlike the name, it survives dynamic spawns (blank callsign),
                                // duplicate player names, and SRS/DCS name mismatches. 0 = none.
                                tx.SenderUnitId = sender.RadioInfo?.unitId ?? 0;
                            }

                            if (!tx.AllowRecord)
                                Logger.Info(
                                    $"Transmission from {tx.SenderName} discarded - client has not allowed recording (AllowRecord)");
                        }

                        if (tx.AllowRecord)
                        {
                            var pcm = tx.Decoder.Decode(packet.AudioPart1Bytes, packet.AudioPart1Length,
                                out var decodedLength);
                            if (decodedLength > 0) tx.Pcm.Write(pcm, 0, decodedLength);
                        }

                        appended = true;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Receive loop error");
        }
    }

    private async Task FinalizeLoopAsync()
    {
        var token = finished.Token;
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(150), token);

            var now = DateTime.UtcNow.Ticks;

            foreach (var pair in inbound)
            {
                var tx = pair.Value;
                lock (tx)
                {
                    if (tx.Finalized || now - tx.LastPacketTicks < TRANSMISSION_END_GAP.Ticks) continue;

                    tx.Finalized = true;
                    inbound.TryRemove(pair.Key, out _);

                    var pcmBytes = tx.Pcm.ToArray();
                    tx.Decoder.Dispose();

                    var duration =
                        TimeSpan.FromSeconds(pcmBytes.Length / 2.0 / AudioGenerator.INPUT_SAMPLE_RATE);

                    if (tx.AllowRecord && duration >= MIN_TRANSMISSION_LENGTH)
                        _ = Task.Run(() => TranscribeAsync(tx, pcmBytes, duration));
                }
            }
        }
    }

    private async Task TranscribeAsync(InboundTransmission tx, byte[] pcmBytes, TimeSpan duration)
    {
        try
        {
            var wav = ElevenLabsAPI.PcmToWav(pcmBytes, pcmBytes.Length, AudioGenerator.INPUT_SAMPLE_RATE);
            var text = await elevenLabs.SpeechToTextAsync(wav);

            if (string.IsNullOrWhiteSpace(text)) return;

            var record = JsonSerializer.Serialize(new
            {
                time = DateTime.UtcNow.ToString("o"),
                freqMhz = tx.Frequency / 1000000d,
                modulation = tx.Modulation.ToString(),
                from = tx.SenderName,
                coalition = tx.SenderCoalition,
                unitId = tx.SenderUnitId,
                durationSec = Math.Round(duration.TotalSeconds, 1),
                text
            });

            lock (transcriptFileLock)
            {
                File.AppendAllText(sttOutFile, record + Environment.NewLine);
            }

            Logger.Info($"[{tx.Frequency / 1000000d:F3} MHz] {tx.SenderName}: {text}");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to transcribe transmission");
        }
    }

    private async Task WatchRepliesLoopAsync()
    {
        var token = finished.Token;
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), token);

            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(ttsInDir)
                    .Where(f => f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    //let the writer finish - only pick up files untouched for a moment
                    .Where(f => DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromMilliseconds(250))
                    .OrderBy(File.GetCreationTimeUtc)
                    .ToList();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Unable to scan tts-in directory");
                continue;
            }

            foreach (var file in files)
            {
                if (token.IsCancellationRequested) break;

                try
                {
                    var reply = ParseReplyFile(file);

                    if (!string.IsNullOrWhiteSpace(reply?.Text)) await TransmitAsync(reply);

                    var processed = Path.Combine(ttsProcessedDir,
                        $"{DateTime.UtcNow:yyyy-MM-dd-HH-mm-ss-fff}-{Path.GetFileName(file)}");
                    File.Move(file, processed);
                }
                catch (IOException)
                {
                    //file is probably still being written - retry on the next scan
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"Failed to process reply file {file}");

                    //move it out of the way so a bad file can't wedge the queue
                    try
                    {
                        File.Move(file, Path.Combine(ttsProcessedDir,
                            $"failed-{DateTime.UtcNow:yyyy-MM-dd-HH-mm-ss-fff}-{Path.GetFileName(file)}"));
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }
    }

    private static ReplyFile ParseReplyFile(string file)
    {
        if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.Deserialize<ReplyFile>(File.ReadAllText(file),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        return new ReplyFile { Text = File.ReadAllText(file) };
    }

    private async Task TransmitAsync(ReplyFile reply)
    {
        await transmitLock.WaitAsync(finished.Token);
        try
        {
            //default to the first configured frequency unless the reply file overrides it
            var txFreq = freq[0];
            var txModulation = modulationBytes[0];

            if (reply.Freq.HasValue) txFreq = reply.Freq.Value * 1000000d;

            if (!string.IsNullOrEmpty(reply.Modulation) &&
                Enum.TryParse(reply.Modulation.Trim().ToUpper(), out Modulation parsedModulation))
                txModulation = (byte)parsedModulation;

            Logger.Info($"Transmitting reply on {txFreq / 1000000d:F3} MHz: {reply.Text}");

            //AudioGenerator reads the text + voice from the shared options - transmitLock
            //means only one transmission mutates them at a time
            var previousVoice = opts.Voice;
            opts.Text = reply.Text;
            if (!string.IsNullOrEmpty(reply.Voice)) opts.Voice = reply.Voice;

            List<byte[]> opusBytes;
            try
            {
                opusBytes = new AudioGenerator(opts).GetOpusBytes();
            }
            finally
            {
                opts.Voice = previousVoice;
            }

            if (opusBytes.Count == 0)
            {
                Logger.Error("TTS produced no audio - skipping transmission");
                return;
            }

            while (!udpVoiceHandler.Ready && !finished.IsCancellationRequested)
                await Task.Delay(TimeSpan.FromMilliseconds(100), finished.Token);

            var audioSentTCS = new TaskCompletionSource();
            var count = 0;

            var timer = new Timer(() =>
            {
                if (finished.IsCancellationRequested)
                {
                    audioSentTCS.TrySetCanceled();
                }
                else if (count < opusBytes.Count)
                {
                    udpVoiceHandler.Send(new UDPVoicePacket
                    {
                        AudioPart1Bytes = opusBytes[count],
                        AudioPart1Length = (ushort)opusBytes[count].Length,
                        Frequencies = [txFreq],
                        UnitId = opts.UnitId,
                        Encryptions = [(byte)0],
                        Modulations = [txModulation],
                        RetransmissionCount = 0,
                        PacketNumber = packetNumber++
                    });
                    count++;
                }
                else
                {
                    audioSentTCS.TrySetResult();
                }
            }, TimeSpan.FromMilliseconds(40));
            timer.Start();

            try
            {
                await audioSentTCS.Task;
            }
            finally
            {
                timer.Stop();
            }

            Logger.Info("Finished transmitting reply");
        }
        finally
        {
            transmitLock.Release();
        }
    }
}
