// Silent integration tests against the compiled executable. Do not touch user preferences.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

internal class Smoke {
    const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic |
                               BindingFlags.Instance | BindingFlags.Static;
    static Assembly app;

    static Type Component(string name) {
        return app.GetType("Skydive."+name, true);
    }
    static object New(string name, params object[] arguments) {
        return Activator.CreateInstance(Component(name), Flags & ~BindingFlags.Static, null, arguments, null);
    }
    static object Method(object obj, string name, params object[] arguments) {
        return (obj as Type ?? obj.GetType()).GetMethod(name, Flags)
            .Invoke(obj is Type ? null : obj, arguments);
    }
    static object Property(object obj, string name) {
        return obj.GetType().GetProperty(name, Flags).GetValue(obj, null);
    }
    static void Check(bool pass, string label) {
        if (!pass) throw new Exception("Failed: "+label);
        Console.WriteLine("OK  "+label);
    }
    static double CheckPcm(object audio) {
        var bytes=(byte[])audio.GetType().GetField("Bytes",Flags).GetValue(audio);
        double length=(double)Property(audio,"Duration");
        if(length<0.1 || !bytes.Any(b=>b>16))throw new Exception("No speech generated");
        return length;
    }

    [STAThread]
    static int Main(string[] args) {
        try {
            app=Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"SkydiveReader.exe"));
            Check(app.GetManifestResourceNames().Contains("Reader.xaml"),"Embedded interface");
            var split=Component("Reply");
            Check(!(bool)Method(split,"HasWords"," \r\n...!"),"Reject empty replies");
            string input="Dr. Jones replied at 4:30. The price was $12.50.\r\n"+new string('X',1200);
            var parts=(List<string>)Method(split,"Split",input);
            Check(parts[0].Contains("4:30") && parts.Any(s=>s.Contains("$12.50")),"Punctuation and numbers");
            Check(parts.All(s=>s.Length<=185) && parts.Sum(s=>s.Count(c=>c=='X'))==1200,"Bounded segments without lost text");
            var neuralParts=(List<string>)Method(split,"KokoroParts",
                "Yes. Dr. Jones arrived at 4:30. The price was $12.50. Was that right?");
            Check(neuralParts.Count==4 && neuralParts[0]=="Yes." &&
                neuralParts[1]=="Dr. Jones arrived at 4:30." && neuralParts[2].Contains("$12.50"),
                "Short openings, titles and decimal points");

            var voices=((IEnumerable)Method(Component("Voice"),"Installed")).Cast<object>().ToList();
            var local=voices.Where(v=>!(bool)Property(v,"Neural")).ToList();
            var neural=voices.Where(v=>(bool)Property(v,"Neural")).ToList();
            Console.WriteLine("Found "+local.Count+" Windows and "+neural.Count+" Kokoro voices.");
            Check(voices.Any(),"At least one English voice");
            foreach(var voice in local) {
                double previous=double.MaxValue;
                foreach(double rate in new[]{0.8,1.3}) {
                    using(var synth=(IDisposable)New("WindowsVoice",voice,rate)) {
                        double seconds=CheckPcm(Method(synth,"Speak","This is a short offline test.",CancellationToken.None));
                        Check(seconds<previous,voice+" at "+rate+"x");
                        previous=seconds;
                    }
                }
            }
            if(args.Contains("--kokoro")) {
                Check(neural.Count==3,"English model and helper available");
                using(var engine=(IDisposable)New("Kokoro")) {
                    bool fast=(bool)Component("Kokoro").GetField("Fast",Flags).GetValue(null);
                    object process=null;
                    foreach(var voice in neural) {
                        var timer=Stopwatch.StartNew();
                        object pcm=Method(engine,"Speak",voice,1.0,"Testing one, two, three.",CancellationToken.None);
                        double duration=CheckPcm(pcm);
                        Check(duration>0,voice+" ("+timer.ElapsedMilliseconds+" ms for "+duration.ToString("0.00")+" s)");
                        if(fast) {
                            var worker=Component("Kokoro").GetField("child",Flags).GetValue(engine);
                            if(process==null)process=worker;
                            Check(worker!=null && ReferenceEquals(process,worker),"Reuse the same model");
                            var quick=Method(engine,"Speak",voice,1.8,"Testing one, two, three.",CancellationToken.None);
                            Check(CheckPcm(quick)<duration,"Kokoro speed control");
                        }
                    }
                    if(fast) {
                        using(var job=(IDisposable)New("Reading",engine,neural[0],1.8,neuralParts,null)) {
                            var prepared=(Task<bool>)Property(job,"Prepared");
                            Check(prepared.Wait(30000) && prepared.Result && Property(job,"Device")==null,
                                "Silent prefetch without opening the audio device");
                        }
                        object again=Method(engine,"Speak",neural[2],1.0,"A different reply. Ready to listen.",
                                            CancellationToken.None);
                        Check(CheckPcm(again)>0.5 &&
                            ReferenceEquals(process,Component("Kokoro").GetField("child",Flags).GetValue(engine)),
                            "Cancel a preview and read multiple sentences without restarting Kokoro");
                    }
                }
            }
            return 0;
        } catch(Exception error) {
            Console.Error.WriteLine(error.GetBaseException());
            return 1;
        }
    }
}
