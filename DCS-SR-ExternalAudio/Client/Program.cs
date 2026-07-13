using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Tasks;
using Ciribob.DCS.SimpleRadio.Standalone.Common.Models.Player;
using CommandLine;
using NLog;


namespace Ciribob.DCS.SimpleRadio.Standalone.ExternalAudioClient.Client
{
    public class Program
    {
        const Int32 SW_MINIMIZE = 6;

        [DllImport("Kernel32.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("User32.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow([In] IntPtr hWnd, [In] Int32 nCmdShow);

        private static void MinimizeConsoleWindow()
        {
            IntPtr hWndConsole = GetConsoleWindow();
            ShowWindow(hWndConsole, SW_MINIMIZE);
        }

        private static void ConfigureLogging()
        {

            // If there is a configuration file then this will already be set
            if (LogManager.Configuration != null)
            {
                return;
            }

            var config = new NLog.Config.LoggingConfiguration();
            var logconsole = new NLog.Targets.ConsoleTarget("logconsole");
            logconsole.Layout = "${longdate}|${level:uppercase=true}|${message}";
            config.AddRule(LogLevel.Info, LogLevel.Fatal, logconsole);

            LogManager.Configuration = config;
        }

        public class Options
        {
            [Option('i', "file",
                SetName = "file",
                HelpText = "Full path to MP3 or Ogg - File must end .mp3 or .ogg",
                Required = true)]
            public string File { get; set; }

            [Option('t', "text",
                HelpText = "Text to say",
                SetName = "TTS",
                Required = true)]
            public string Text { get; set; }

            [Option('z', "ssml",
                HelpText = "Text is SSML - this is only for Google TTS",
                SetName = "TTS",
                Default = false,
                Required = false)]
            public bool SSML { get; set; }

            [Option('I', "textFile",
                SetName = "textFile",
                HelpText = "Path to text file for TTS ",
                Required = true)]
            public string TextFile { get; set; }

            [Option("listen",
                SetName = "listen",
                HelpText = "Radio bot mode - stay connected, transcribe incoming transmissions to botDir/stt-out/transcripts.jsonl (ElevenLabs STT) and transmit any text dropped into botDir/tts-in (ElevenLabs TTS). Requires --elevenLabsKey",
                Required = true)]
            public bool Listen { get; set; }

            [Option("botDir",
                HelpText = "Radio bot working directory - stt-out and tts-in folders are created inside it",
                Required = false,
                Default = "RadioBot")]
            public string BotDir { get; set; }

            [Option("emitRoster",
                HelpText = "Radio bot mode - periodically write botDir/stt-out/roster.json listing which connected clients are tuned to each covered frequency, so the companion bot can suppress proactive calls on a frequency nobody is on",
                Required = false,
                Default = true)]
            public bool EmitRoster { get; set; }

            [Option("rosterInterval",
                HelpText = "Seconds between roster.json refreshes in --listen mode",
                Required = false,
                Default = 5)]
            public int RosterInterval { get; set; }

            [Option('f', "freqs",
                HelpText = "Frequency in MHz comma separated - 251.0,252.0 or just 252.0 ",
                Required = true)]
            public string Freqs { get; set; }


            [Option('m', "modulations",
                HelpText = "Modulation AM or FM comma separated - AM,FM or just AM  ",
                Required = true)]
            public string Modulations { get; set; }
            
            [Option("ambient",
                HelpText = "Ambient Cockpit - UH1 FA18 etc",
                Default = "",
                Required = false)]
            public string AmbientCockpit { get; set; }
            
            [Option("ambientVolume",
                HelpText = "Ambient Cockpit Volume",
                Required = false)]
            public float AmbientCockpitVolume { get; set; }
            
            [Option('c', "coalition",
                HelpText = "Coalition - 0 is Spectator, 1 is Red, 2 is Blue",
                Required = true)]
            public int Coalition { get; set; }

            [Option('s', "speed",
                Default = 1,
                HelpText = "Speed - 1 is normal -10 to 10 is the range",
                Required = false)]
            public int speed { get; set; }

            [Option('p', "port",
                HelpText = "Port - 5002 is the default",
                Default = 5002,
                Required = false)]
            public int Port { get; set; }

            [Option('n', "name",
                HelpText = "Name - name of your transmitter - no spaces",
                Default = "DCS-STTS",
                Required = false)]
            public string Name { get; set; }

            [Option('v', "volume",
                HelpText = "Volume - 1.0 is max, 0.0 is silence",
                Default = 1.0f,
                Required = false)]
            public float Volume { get; set; }

            [Option('l', "culture",
                HelpText = "TTS culture - local for the voice",
                Required = false,
                Default = "en-GB")]
            public string Culture { get; set; }

            [Option('g', "gender",
                HelpText = "TTS Gender - male/female",
                Required = false,
                Default = "female")]
            public string Gender { get; set; }

            [Option('V', "voice",
                HelpText = "The voice NAME - see the list from --help or if using google see: https://cloud.google.com/text-to-speech/docs/voices ",
                Required = false)]
            public string Voice { get; set; }

            [Option('h', "minimise",
                HelpText = "Minimise the command line window on run",
                Required = false,
                Default = false)]
            public bool Minimise { get; set; }

            [Option('G', "googleCredentials",
                HelpText = "Full path to Google JSON Credentials file - see https://cloud.google.com/text-to-speech/docs/quickstart-client-libraries",
                Required = false)]
            public string GoogleCredentials { get; set; }

            [Option('a', "azureCredentials",
                HelpText = "Use your Azure AI Speech key and region, separated by semicolon",
                Required = false)]
            public string AzureCredentials { get; set; }

            [Option('E', "elevenLabsKey",
                HelpText = "ElevenLabs API key for TTS (and STT in --listen mode) - falls back to the ELEVENLABS_API_KEY environment variable. With ElevenLabs, --voice is the Voice ID from the ElevenLabs voice library",
                Required = false)]
            public string ElevenLabsKey { get; set; }

            [Option("elevenLabsSpeed",
                HelpText = "ElevenLabs speech speed, 0.7 to 1.2 (1.0 = normal). Around 1.1 gives a brisker radio cadence",
                Required = false, Default = 1.0)]
            public double ElevenLabsSpeed { get; set; }

            [Option("elevenLabsModel",
                HelpText = "ElevenLabs TTS model id. Default eleven_flash_v2_5 (low latency, supports --ttsLanguage). multilingual_v2 does NOT support language pinning",
                Required = false, Default = "eleven_flash_v2_5")]
            public string ElevenLabsModel { get; set; }

            [Option("ttsLanguage",
                HelpText = "ElevenLabs TTS language code (ISO-639-1, e.g. en) to force pronunciation/normalisation language. Empty = model auto-detect. Only honoured by flash/turbo v2.5 models",
                Required = false, Default = "")]
            public string TtsLanguage { get; set; }

            [Option("ttsNormalization",
                HelpText = "ElevenLabs text normalisation: auto | on | off. Use 'off' for ATC so spoken-form numbers (\"two seven\", \"niner\") are not turned into cardinals (\"twenty-seven\")",
                Required = false, Default = "auto")]
            public string TtsNormalization { get; set; }

            [Option("ttsStability",
                HelpText = "ElevenLabs voice stability 0.0-1.0. Higher is steadier/more monotone - good for a consistent controller voice (try 0.6)",
                Required = false, Default = 0.5)]
            public double TtsStability { get; set; }

            [Option("ttsSimilarityBoost",
                HelpText = "ElevenLabs voice similarity_boost 0.0-1.0",
                Required = false, Default = 0.75)]
            public double TtsSimilarityBoost { get; set; }

            [Option("ttsStyle",
                HelpText = "ElevenLabs voice style 0.0-1.0. Keep 0 for a flat radio delivery and lower latency",
                Required = false, Default = 0.0)]
            public double TtsStyle { get; set; }

            [Option("ttsSpeakerBoost",
                HelpText = "ElevenLabs use_speaker_boost. --ttsSpeakerBoost=false trims a little latency",
                Required = false, Default = true)]
            public bool TtsSpeakerBoost { get; set; }

            [Option("pronunciationDictionaryId",
                HelpText = "ElevenLabs pronunciation dictionary id (upload a .pls once) applied to TTS - fixes map place-names, aircraft types and phonetics. Empty = none",
                Required = false, Default = "")]
            public string PronunciationDictionaryId { get; set; }

            [Option("pronunciationDictionaryVersionId",
                HelpText = "Version id for --pronunciationDictionaryId (optional; latest if empty)",
                Required = false, Default = "")]
            public string PronunciationDictionaryVersionId { get; set; }

            [Option("sttModel",
                HelpText = "ElevenLabs STT (Scribe) model id for --listen. Default scribe_v2 (better, and required for --sttKeyterms). scribe_v1 also available",
                Required = false, Default = "scribe_v2")]
            public string SttModel { get; set; }

            [Option("sttLanguage",
                HelpText = "ElevenLabs STT language code (ISO-639-1/3, e.g. en) for --listen. Pinning it sharply improves accuracy on short, noisy radio calls. Empty = auto-detect",
                Required = false, Default = "en")]
            public string SttLanguage { get; set; }

            [Option("sttTagAudioEvents",
                HelpText = "Let Scribe tag non-speech sounds like (clicks)/(static) in transcripts. Off by default - on an AM net that is just keying noise",
                Required = false, Default = false)]
            public bool SttTagAudioEvents { get; set; }

            [Option("sttKeyterms",
                HelpText = "Path to a newline-delimited keyterm lexicon (aviation phraseology, airfield/waypoint names) to bias --listen STT. Requires a scribe_v2 --sttModel. Empty = none",
                Required = false, Default = "")]
            public string SttKeyterms { get; set; }

            [Option("sttRosterKeyterms",
                HelpText = "Also bias --listen STT toward the callsigns/names of currently connected clients (from the roster). --sttRosterKeyterms=false disables. Requires a scribe_v2 --sttModel",
                Required = false, Default = true)]
            public bool SttRosterKeyterms { get; set; }

            [Option("sttRawPcm",
                HelpText = "Send --listen audio to Scribe as raw pcm_s16le_16 (no WAV header) - lower latency. --sttRawPcm=false uploads a WAV instead",
                Required = false, Default = true)]
            public bool SttRawPcm { get; set; }

            [Option('L', "latitude",
                HelpText = "Latitude of transmission",
                Required = false, Default = 0.0)]
            public double Latitude { get; set; }

            [Option('O', "longitude",
                HelpText = "Longitude of transmission",
                Required = false, Default = 0.0)]
            public double Longitude { get; set; }

            [Option('A', "altitude",
                HelpText = "Altitude of transmission in meters above sea level",
                Required = false, Default = 0.0)]
            public double Altitude { get; set; }

            [Option('R', "Record",
                HelpText = "Allow audio sent by ExternalAudio to be recorded by clients",
                Required = false, Default = true)]
            public bool Record { get; set; }
            // //
            // // [Option( "IP",
            // //     HelpText = "",
            // //     Required = false, Default = "127.0.0.1")]
            // public string IP { get; set; } = "127.0.0.1";

            [Option("unitId",
                HelpText =
                    "Sets the Unit ID of the transmitter - if you set this to the same as an aircraft you can then communicate over intercom with that aircraft",
                Required = false, Default = 1000u)]
            public uint UnitId { get; set; }
        }
        public static async Task Main(string[] args)
        {
#if false
        // Useful to track down threading issues.
        if (!ThreadPool.SetMinThreads(1, 1))
        {
            Debug.Assert(false, "Unable to set min threads!");
        }

        if (!ThreadPool.SetMaxThreads(1, 1))
        {
            Debug.Assert(false, "Unable to set max threads!");
        }
#endif
            ConfigureLogging();
            var parser = Parser.Default.ParseArguments<Options>(args);

            await Task.WhenAll([parser.WithParsedAsync(ProcessArgsAsync), parser.WithNotParsedAsync(HandleParseErrorAsync)]);
        }

        private static async Task ProcessArgsAsync(Options opts)
        {
            if (opts.Minimise)
            {
                MinimizeConsoleWindow();
            }

            //process freqs
            var freqStr = opts.Freqs.Split(',');

            List<double> freqDouble = new List<double>();
            foreach (var s in freqStr)
            {
                freqDouble.Add(double.Parse(s, CultureInfo.InvariantCulture) * 1000000d);
            }

            var modulationStr = opts.Modulations.Split(',');

            List<Modulation> modulation = new List<Modulation>();
            foreach (var s in modulationStr)
            {
                Modulation mod;
                if (Modulation.TryParse(s.Trim().ToUpper(), out mod))
                {
                    modulation.Add(mod);
                }
            }

            if (modulation.Count != freqDouble.Count)
            {
                Console.WriteLine($"Number of frequencies ({freqDouble.Count}) does not match number of modulations ({modulation.Count}) - They must match!" +
                                  $"\n\nFor example: --freq=251.0,252.0 --modulations=AM,AM ");
                Console.WriteLine("QUITTING!");
            }

            //keep the key off the command line if preferred
            if (string.IsNullOrEmpty(opts.ElevenLabsKey))
            {
                opts.ElevenLabsKey = Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY");
            }

            if (opts.Listen)
            {
                if (string.IsNullOrEmpty(opts.ElevenLabsKey))
                {
                    Console.WriteLine("--listen requires an ElevenLabs API key - use --elevenLabsKey or set ELEVENLABS_API_KEY");
                    Console.WriteLine("QUITTING!");
                    return;
                }

                RadioBotClient bot = new RadioBotClient(freqDouble.ToArray(), modulation.ToArray(), opts);
                await bot.StartAsync();
            }
            else
            {
                ExternalAudioClient client = new ExternalAudioClient(freqDouble.ToArray(), modulation.ToArray(), opts);
                await client.StartAsync();
            }
        }

        private static async Task HandleParseErrorAsync(IEnumerable errs)
        {

            Console.WriteLine("");
            Console.WriteLine("Example:\n --file=\"C:\\FULL\\PATH\\TO\\File.mp3\" --freqs=251.0 --modulations=AM --coalition=1 --port=5002 --name=\"ciribob-robot\" --volume=0.5");
            Console.WriteLine("Example:\n --file=\"C:\\FULL\\PATH\\TO\\File.mp3\" --freqs=251.0 --modulations=AM --coalition=1 --port=5002 --name=\"ciribob-robot\" --volume=0.5 --latitude=50.82653 --longitude=-0.15210 --altitude=20");
            Console.WriteLine("Example:\n --text=\"I want this read out over this frequency - hello world! \" --freqs=251.0 --modulations=AM --coalition=1 --port=5002 --name=\"ciribob-robot\" --volume=0.5");
            Console.WriteLine("Example:\n --text=\"I want this read out over TWO frequencies - hello world! \" --freqs=251.0,252.0 --modulations=AM,AM --coalition=1 --port=5002 --name=\"ciribob-robot\" --volume=0.5");
            Console.WriteLine("Example:\n --text=\"ElevenLabs voice - hello world! \" --freqs=251.0 --modulations=AM --coalition=1 --elevenLabsKey=\"xxxxxxxx\" --voice=\"21m00Tcm4TlvDq8ikWAM\"");
            Console.WriteLine("Example (radio bot - transcribes to RadioBot\\stt-out, speaks files dropped in RadioBot\\tts-in):\n --listen --freqs=251.0 --modulations=AM --coalition=1 --name=\"AI-ATC\" --elevenLabsKey=\"xxxxxxxx\" --botDir=\"RadioBot\"");

            Console.WriteLine("");
            Console.WriteLine("Currently compatible voices on this system: \n");
            var synthesizer = new SpeechSynthesizer();
            foreach (var voice in synthesizer.GetInstalledVoices())
            {
                if (voice.Enabled)
                {
                    Console.WriteLine($"Name: {voice.VoiceInfo.Name}, Culture: {voice.VoiceInfo.Culture},  Gender: {voice.VoiceInfo.Gender}, Age: {voice.VoiceInfo.Age}, Desc: {voice.VoiceInfo.Description}");
                }
            }

            Console.WriteLine("");

            var first = synthesizer.GetInstalledVoices().First();
            Console.WriteLine($"Example:\n --text=\"I want a specific voice \" --freqs=251.0 --modulations=AM --coalition=1 --voice=\"{first.VoiceInfo.Name}\"");

            Console.WriteLine($"Example:\n --text=\"I want any female voice \" --freqs=251.0 --modulations=AM --coalition=1 --gender=female");

            Console.WriteLine($"Example:\n --text=\"I want any female voice at a location \" --freqs=251.0 --modulations=AM --coalition=1 --gender=female --latitude=50.82653 --longitude=-0.15210 --altitude=20");

            Console.WriteLine($"Example:\n --text=\"I want any male voice \" --freqs=251.0 --modulations=AM --coalition=1 --gender=male");

            Console.WriteLine("");
            Console.WriteLine("Google Cloud Text to Speech Examples - see locale and voices https://cloud.google.com/text-to-speech/docs/voices  : \n");

            Console.WriteLine($"Example:\n --text=\"Ahoj, jak se máš - Specific Czech voice\" --freqs=251.0 --modulations=AM --coalition=1 --googleCredentials=\"C:\\\\folder\\\\credentials.json\" --voice=\"cs-CZ-Wavenet-A\"");

            Console.WriteLine($"Example:\n --text=\"I want any female voice \" --freqs=251.0 --modulations=AM --coalition=1 --gender=female --googleCredentials=\"C:\\\\folder\\\\credentials.json\" ");

            Console.WriteLine($"Example:\n --text=\"I want any male voice \" --freqs=251.0 --modulations=AM --coalition=1 --gender=male --googleCredentials=\"C:\\\\folder\\\\credentials.json\" ");

            Console.WriteLine($"Example:\n --text=\"I want any male voice with a French accent \" --freqs=251.0 --modulations=AM --coalition=1 --gender=male --locale=fr-FR --googleCredentials=\"C:\\\\folder\\\\credentials.json\" ");

            Console.WriteLine($"Example:\n --text=\"I want any female voice with a German accent \" --freqs=251.0 --modulations=AM --coalition=1 --gender=male --locale=de-DE --googleCredentials=\"C:\\\\folder\\\\credentials.json\" ");

            Console.WriteLine($"Example:\n --text=\"I want any female voice with a German accent \" --freqs=251.0 --modulations=AM --coalition=1 --gender=male --locale=de-DE --googleCredentials=\"xxxxxxxxxxxxxxxxxx;westeurope\" ");


        }

    }
}
