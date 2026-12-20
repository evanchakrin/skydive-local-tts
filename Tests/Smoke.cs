// Silent integration tests against the compiled executable. Do not touch user preferences.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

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
                    foreach(var voice in neural) {
                        object pcm=Method(engine,"Speak",voice,1.0,"Testing one, two, three.",CancellationToken.None);
                        Check(CheckPcm(pcm)>0,voice.ToString());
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
