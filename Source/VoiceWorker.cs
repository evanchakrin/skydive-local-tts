// Separate x64 process. A pair of anonymous pipes carries text and audio.
// The command line contains only a locale or CPU mode. No audio device or file output.
using System;
using System.IO;
using System.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SherpaOnnx;

[assembly:AssemblyTitle("Skydive Reader local voice")]
[assembly:AssemblyVersion("1.1.0.0")]
namespace Skydive {
    internal static class VoiceWorker {
        [DllImport("kernel32.dll")] static extern uint SetErrorMode(uint mode);

        static int Main(string[] args) {
            if (args.Length != 1 || (args[0] != "en-us" && args[0] != "en" && args[0] != "cpu")
                || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
            SetErrorMode(0x8003); // Keep errors in this helper from opening modal Windows dialogs.
            try {
                using (var input = new BinaryReader(Console.OpenStandardInput(), Encoding.UTF8))
                using (var output = new BinaryWriter(Console.OpenStandardOutput(), Encoding.UTF8)) {
                    bool split=File.Exists(@"Kokoro\acoustic.onnx") && File.Exists(@"Kokoro\vocoder.onnx");
                    var loading=split ? Task.Run(()=>new Vocoder(args[0]=="cpu")) : null;
                    var c = new OfflineTtsConfig();
                    c.Model.Provider = "cpu";
                    c.Model.NumThreads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
                    c.Model.Kokoro.Model = split ? @"Kokoro\acoustic.onnx" : @"Kokoro\model.int8.onnx";
                    c.Model.Kokoro.Voices = @"Kokoro\voices.bin";
                    c.Model.Kokoro.Tokens = @"Kokoro\english.txt";
                    c.Model.Kokoro.DataDir = @"Kokoro\espeak-ng-data";
                    c.Model.Kokoro.Lang = split ? "en-us" : args[0];
                    if(split)c.SilenceScale=1; // Intermediate features must pass through unchanged.
                    c.MaxNumSentences = 1;
                    using (var engine = new OfflineTts(c))
                    using (var decoder = split ? loading.GetAwaiter().GetResult() : null) {
                        if (engine.SampleRate != 24000 || engine.NumSpeakers < 3) return 3;
                        if(split) {
                            // Compile device kernels before the first real request. No audio device.
                            if(decoder.Generate(engine,"Ready.",1,0).Length==0)return 3;
                            Console.Error.WriteLine(decoder.Accelerated ? "DirectML ready" : "CPU ready");
                        }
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
                            if(split) {
                                var pcm=decoder.Generate(engine,text,speed,sid);
                                output.Write(pcm.Length);
                                output.Write(pcm);
                                output.Flush();
                                continue;
                            }
                            var result = engine.Generate(text, speed, sid);
                            try {
                                if (result == null || result.Handle == IntPtr.Zero ||
                                    result.NumSamples == 0) {
                                    output.Write(0);
                                } else {
                                    var data = ToPcm(result.Samples,speed);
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

        // Find speech in 5 ms windows. Only shorten outer padding. Preserve
        // breaths, quiet consonants and all pauses inside an utterance.
        static int Edge(float[] samples,bool reverse) {
            const int size=120;
            // Some short outputs have a tiny isolated spike in their end
            // padding. Require 20 ms of sustained sound only at the trailing
            // edge. The remaining 90–190 ms guard protects soft word endings.
            int consecutive=0;
            for(int offset=0;offset+size<=samples.Length;offset+=size) {
                int start=reverse ? samples.Length-offset-size : offset;
                double power=0;
                for(int j=start;j<start+size;j++)power+=samples[j]*samples[j];
                if(power<=size*0.000004) {consecutive=0;continue;}
                if(!reverse)return offset;
                if(++consecutive==4)return offset-3*size;
            }
            return 0;
        }

        internal static byte[] ToPcm(float[] samples,float speed) {
            int start=Math.Max(0,Edge(samples,false)-720);
            int tail=(int)(24000*Math.Max(.09,Math.Min(.19,.135/speed)));
            int end=samples.Length-Math.Max(0,Edge(samples,true)-tail);
            if(end<=start)throw new InvalidDataException();
            double peak = 0, power = 0;
            for(int i=start;i<end;i++) {
                float f=samples[i];
                peak = Math.Max(peak, Math.Abs(f));
                power += f * f;
            }
            double rms = Math.Sqrt(power / (end-start));
            double gain = 32767 * Math.Min(2.6, Math.Min(0.93 / Math.Max(peak, 0.001),
                                                        0.090 / Math.Max(rms, 0.001)));
            var bytes = new byte[(end-start) * 2];
            for (int i=0; i<end-start; i++) {
                double fade=Math.Min(1.0,Math.Min(i,end-start-i-1)/120.0);
                int value = (int)Math.Round(samples[start+i] * gain * fade);
                bytes[i*2] = (byte)value;
                bytes[i*2+1] = (byte)(value >> 8);
            }
            return bytes;
        }
    }
}
