using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;

namespace Skydive {
    internal sealed class Voice {
        public string Name {get; private set;}
        public string Region {get; private set;}
        public string Engine {get {return Neural ? "Kokoro" : "Windows";}}
        public string Key {get; private set;}
        public bool Neural {get {return Sid >= 0;}}
        internal int Sid;
        internal VoiceInformation SystemVoice;
        internal string Locale { get {return Sid == 2 ? "en" : "en-us";} }
        public override string ToString() {return Name + " · " + Region + " · " + Engine;}
        internal static List<Voice> Installed() {
            var list = new List<Voice>();
            if (Kokoro.Ready) {
                string[] names={"Maple","Sol","Vale"};
                for (int i=0;i<3;i++) list.Add(new Voice { Name=names[i], Sid=i,
                    Region=i==2?"UK English":"US English", Key="kokoro-"+i });
            }
            try {
                foreach (var info in SpeechSynthesizer.AllVoices.Where(
                    x=>x.Language.StartsWith("en-", StringComparison.OrdinalIgnoreCase))) {
                    string tag=info.Language.Substring(3);
                    list.Add(new Voice { Name=Regex.Replace(info.DisplayName, "^Microsoft ",""),
                        Region=(tag=="GB"?"UK":tag)+" English", Sid=-1, SystemVoice=info,
                        Key="windows-"+info.Language+"-"+info.DisplayName });
                }
            } catch (Exception) { /* The neural voices are independent of Windows speech. */ }
            return list;
        }
    }

    internal class Pcm {
        internal readonly byte[] Bytes;
        internal readonly int Rate;
        internal Pcm(byte[] data, int rate) { Bytes=data; Rate=rate; }
        internal double Duration { get {return (double)Bytes.Length / (Rate*2);} }
    }

    internal sealed class WindowsVoice : IDisposable {
        readonly SpeechSynthesizer synth;
        internal WindowsVoice(Voice choice, double speed) {
            synth = new SpeechSynthesizer();
            synth.Voice = choice.SystemVoice;
            synth.Options.SpeakingRate = speed;
        }

        // Use WinRT directly. Neither SSML nor user-provided URLs are ever evaluated.
        internal Pcm Speak(string input, CancellationToken token) {
            var op = synth.SynthesizeTextToStreamAsync(input);
            try {
                while ((int)op.Status == 0) {
                    if (token.WaitHandle.WaitOne(8)) {op.Cancel(); token.ThrowIfCancellationRequested();}
                }
                using (var stream = op.GetResults())
                using (var reader = new DataReader(stream)) {
                    uint n=checked((uint)stream.Size);
                    var load=reader.LoadAsync(n);
                    try {
                        while ((int)load.Status == 0) {
                            if (token.WaitHandle.WaitOne(5)) {load.Cancel(); token.ThrowIfCancellationRequested();}
                        }
                        if (load.GetResults()!=n) throw new InvalidDataException();
                        var bytes=new byte[n];
                        reader.ReadBytes(bytes);
                        return ExtractWave(bytes);
                    } finally {load.Close();}
                }
            } finally {op.Close();}
        }

        static Pcm ExtractWave(byte[] data) {
            using (var br = new BinaryReader(new MemoryStream(data))) {
                if (br.ReadUInt32()!=0x46464952) throw new InvalidDataException();
                br.ReadUInt32();
                if (br.ReadUInt32()!=0x45564157) throw new InvalidDataException();
                int rate=0;
                while (br.BaseStream.Position+8<=data.Length) {
                    uint tag=br.ReadUInt32();
                    int len=br.ReadInt32();
                    long next=br.BaseStream.Position+len;
                    if (len<0 || next>data.Length) throw new InvalidDataException();
                    if (tag==0x20746D66 && len>=16) {
                        if (br.ReadInt16()!=1 || br.ReadInt16()!=1) throw new InvalidDataException();
                        rate=br.ReadInt32();
                        br.ReadInt32(); br.ReadInt16();
                        if (br.ReadInt16()!=16) throw new InvalidDataException();
                    } else if (tag==0x61746164 && rate>0 && len>0 && len%2==0) {
                        return new Pcm(br.ReadBytes(len),rate);
                    }
                    br.BaseStream.Position=next+(len%2);
                }
            }
            throw new InvalidDataException();
        }
        public void Dispose() {synth.Dispose();}
    }

    // Serialize access to one native model. Its working set can be reclaimed entirely
    // without restarting the editor. A dead or stuck child cannot take the UI with it.
    internal sealed class Kokoro : IDisposable {
        static readonly string Folder=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Speech");
        static readonly string Helper=Path.Combine(Folder,"SkydiveVoice.exe");
        internal static readonly bool Fast=File.Exists(Path.Combine(Folder,@"Kokoro\acoustic.onnx")) &&
            File.Exists(Path.Combine(Folder,@"Kokoro\vocoder.onnx"));
        internal static bool Ready {
            get {return (Fast || File.Exists(Path.Combine(Folder,@"Kokoro\model.int8.onnx"))) &&
                     new[]{ "SkydiveVoice.exe","sherpa-onnx.dll","sherpa-onnx-c-api.dll",
                     "onnxruntime.dll",@"Kokoro\voices.bin",
                     @"Kokoro\english.txt",@"Kokoro\espeak-ng-data\en_dict" }
                     .All(x=>File.Exists(Path.Combine(Folder,x))); }
        }
        readonly object gate=new object();
        readonly Timer idle;
        readonly Stopwatch inactivity=Stopwatch.StartNew();
        Process child;
        BinaryReader fromEngine;
        BinaryWriter toEngine;
        string language;
        volatile bool closing;
        volatile string selected;
        volatile bool foreground;
        const int IdleMs=120000;

        internal Kokoro() {
            idle=new Timer(_=>{
                lock(gate) {
                    if (!closing && !foreground && inactivity.ElapsedMilliseconds>=IdleMs-100)Release();
                }
            },null,Timeout.Infinite,Timeout.Infinite);
        }
        static void Interrupt(Process p) {
            try {if(p!=null && !p.HasExited)p.Kill();} catch(Exception) {}
        }
        void Release() {
            Process p=child;
            child=null;
            if(p==null)return;
            try {
                p.StandardInput.Close();
                if(!p.WaitForExit(600)) Interrupt(p);
            } catch (Exception) {Interrupt(p);}
            p.Dispose();
            toEngine=null; fromEngine=null;
        }
        void ResetIdle() {
            inactivity.Restart();
            if(!closing)idle.Change(IdleMs,Timeout.Infinite);
        }
        void Ensure(string lang, CancellationToken token) {
            if(Fast)lang="en-us"; // Fast workers select pronunciation per request.
            if(child!=null && !child.HasExited && language==lang)return;
            Release();
            token.ThrowIfCancellationRequested();
            if(closing)throw new OperationCanceledException();
            var start=new ProcessStartInfo(Helper,lang) {
                WorkingDirectory=Folder, UseShellExecute=false, CreateNoWindow=true,
                RedirectStandardOutput=true, RedirectStandardInput=true, RedirectStandardError=true
            };
            child=Process.Start(start);
            var p=child;
            // Discard native diagnostics. They can contain fragments of unpronounceable input.
            p.BeginErrorReadLine();
            language=lang;
            fromEngine=new BinaryReader(p.StandardOutput.BaseStream,Encoding.UTF8);
            toEngine=new BinaryWriter(p.StandardInput.BaseStream,Encoding.UTF8);
            using (token.Register(()=>Interrupt(p)))
            using (var timer=new Timer(_=>Interrupt(p),null,45000,Timeout.Infinite)) {
                if(fromEngine.ReadInt32()!=24000)throw new InvalidDataException();
            }
            ResetIdle();
        }

        // Keep just one model warm while the reader is in use. Switching to a
        // Windows voice releases it. Leaving the window gives it an idle timeout.
        internal void Select(Voice voice,bool active) {
            if(closing)return;
            selected=voice!=null && voice.Neural ? voice.Locale : null;
            foreground=active && selected!=null;
            if(!active) {
                idle.Change(IdleMs,Timeout.Infinite);
                return;
            }
            Task.Run(()=>{
                lock(gate) {
                    if(closing)return;
                    string lang=selected;
                    if(lang==null) {Release();return;}
                    if(!foreground)return;
                    try {Ensure(lang,CancellationToken.None);ResetIdle();}
                    catch(Exception) {Release();}
                }
            });
        }
        internal Pcm Speak(Voice choice,double speed,string input,CancellationToken token) {
            lock(gate) {
                token.ThrowIfCancellationRequested();
                if(closing)throw new OperationCanceledException();
                try {
                    // Stop playback immediately. Let one bounded fast render finish
                    // privately so the next edit doesn't pay for another cold start.
                    Ensure(choice.Locale,Fast ? CancellationToken.None : token);
                    token.ThrowIfCancellationRequested();
                    var p=child;
                    using (Fast ? default(CancellationTokenRegistration) : token.Register(()=>Interrupt(p)))
                    using (var timer=new Timer(_=>Interrupt(p),null,120000,Timeout.Infinite)) {
                        byte[] buf=Encoding.UTF8.GetBytes(input);
                        toEngine.Write(choice.Sid); toEngine.Write((float)speed);
                        toEngine.Write(buf.Length); toEngine.Write(buf); toEngine.Flush();
                        int n=fromEngine.ReadInt32();
                        if(n<=0 || n>120*48000 || n%2!=0)throw new InvalidDataException();
                        byte[] pcm=fromEngine.ReadBytes(n);
                        if(pcm.Length!=n)throw new EndOfStreamException();
                        ResetIdle();
                        return new Pcm(pcm,24000);
                    }
                } catch (OperationCanceledException) {
                    throw;
                } catch (Exception) {
                    Release();
                    token.ThrowIfCancellationRequested();
                    throw;
                }
            }
        }

        public void Dispose() {
            closing=true;
            idle.Dispose();
            // If native startup is still running, interrupt just our own process.
            if(!Monitor.TryEnter(gate,50)) {
                Interrupt(child);
                return;
            }
            try {Release();} finally {Monitor.Exit(gate);}
        }
    }
}
