// Separate, on-demand x64 process. The only protocol is a pair of anonymous pipes.
// The command line carries a locale, never the text. No device, disk or network output.
using System;
using System.IO;
using System.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using SherpaOnnx;

[assembly:AssemblyTitle("Skydive Reader local voice")]
[assembly:AssemblyVersion("1.0.0.0")]
namespace Skydive {
    internal static class VoiceWorker {
        [DllImport("kernel32.dll")] static extern uint SetErrorMode(uint mode);

        static int Main(string[] args) {
            if (args.Length != 1 || (args[0] != "en-us" && args[0] != "en")
                || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
            SetErrorMode(0x8003); // Keep errors in this helper from opening modal Windows dialogs.
            try {
                using (var input = new BinaryReader(Console.OpenStandardInput(), Encoding.UTF8))
                using (var output = new BinaryWriter(Console.OpenStandardOutput(), Encoding.UTF8)) {
                    var c = new OfflineTtsConfig();
                    c.Model.Provider = "cpu";
                    c.Model.NumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
                    c.Model.Kokoro.Model = @"Kokoro\model.int8.onnx";
                    c.Model.Kokoro.Voices = @"Kokoro\voices.bin";
                    c.Model.Kokoro.Tokens = @"Kokoro\english.txt";
                    c.Model.Kokoro.DataDir = @"Kokoro\espeak-ng-data";
                    c.Model.Kokoro.Lang = args[0];
                    c.MaxNumSentences = 1;
                    using (var engine = new OfflineTts(c)) {
                        if (engine.SampleRate != 24000 || engine.NumSpeakers < 3) return 3;
                        output.Write(24000);
                        output.Flush();
                        while (true) {
                            int sid = input.ReadInt32();
                            float speed = input.ReadSingle();
                            int n = input.ReadInt32();
                            if (n < 1 || n > 16384 || sid < 0 || sid > 2 ||
                                !(speed >= 0.6f && speed <= 2.0f)) return 4;
                            var buf = input.ReadBytes(n);
                            if (buf.Length != n) return 0;
                            string text = Encoding.UTF8.GetString(buf);
                            var result = engine.Generate(text, speed, sid);
                            try {
                                if (result == null || result.Handle == IntPtr.Zero ||
                                    result.NumSamples == 0) {
                                    output.Write(0);
                                } else {
                                    var data = ToPcm(result.Samples);
                                    output.Write(data.Length);
                                    output.Write(data);
                                }
                                output.Flush();
                            } finally { if (result != null) result.Dispose(); }
                        }
                    }
                }
            } catch (EndOfStreamException) { return 0; }
              catch (Exception) { return 1; }
        }

        // Lift softly recorded voices toward a consistent level with peak headroom.
        static byte[] ToPcm(float[] samples) {
            double peak = 0, power = 0;
            foreach (float f in samples) {
                peak = Math.Max(peak, Math.Abs(f));
                power += f * f;
            }
            double rms = Math.Sqrt(power / samples.Length);
            double gain = 32767 * Math.Min(2.6, Math.Min(0.93 / Math.Max(peak, 0.001),
                                                        0.090 / Math.Max(rms, 0.001)));
            var bytes = new byte[samples.Length * 2];
            for (int i=0; i<samples.Length; i++) {
                int value = (int)Math.Round(samples[i] * gain);
                bytes[i*2] = (byte)value;
                bytes[i*2+1] = (byte)(value >> 8);
            }
            return bytes;
        }
    }
}
