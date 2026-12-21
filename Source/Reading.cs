using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Skydive {
    internal static class Reply {
        static readonly Regex Abbreviation=new Regex(
            @"(?:\b(?:mr|mrs|ms|dr|prof|sr|jr|st|vs|etc|inc|no|e\.g|i\.e)|\b[a-z])\.$",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        internal static bool HasWords(string value) {
            for(int i=0;i<value.Length;i++)if(char.IsLetterOrDigit(value[i]))return true;
            return false;
        }

        // Give the first natural phrase a head start. Respect paragraphs, quoted
        // sentences, common titles and decimal points. Always bound unbroken input.
        internal static List<string> Split(string text) {
            return SplitCore(text,false);
        }
        internal static List<string> KokoroParts(string text) {
            return SplitCore(text,true);
        }
        static List<string> SplitCore(string text,bool neural) {
            var parts=new List<string>();
            string clean=text.Replace("\r\n","\n").Replace('\r','\n').Replace('\0',' ');
            foreach(string paragraph in clean.Split('\n')) {
                int i=0;
                while(i<paragraph.Length) {
                    while(i<paragraph.Length && char.IsWhiteSpace(paragraph[i]))i++;
                    if(i==paragraph.Length)break;
                    int limit=parts.Count==0?110:185;
                    bool early=parts.Count==0 || parts[parts.Count-1].Length<15;
                    if(neural)limit=early ? 90 : 145;
                    int end=i,soft=-1,space=-1,cost=0;
                    bool boundary=false;
                    while(end<paragraph.Length && end-i<limit && cost<255) {
                        char c=paragraph[end++];
                        cost+=char.IsDigit(c)?9:(char.IsLetter(c)||char.IsWhiteSpace(c)?1:3);
                        if(char.IsWhiteSpace(c)) {space=end;continue;}
                        if(end<paragraph.Length && !char.IsWhiteSpace(paragraph[end]))continue;
                        int mark=end-1;
                        while(mark>i && "\"')]}”’".IndexOf(paragraph[mark])>=0)mark--;
                        char last=paragraph[mark];
                        if(last==','||last==';'||last==':'||last=='—') {
                            soft=end;
                            if(neural && early && end-i>=22 && paragraph.Length-end>18) {
                                boundary=true;
                                break;
                            }
                        }
                        if((!neural && end-i<12) || ".!?…".IndexOf(last)<0)continue;
                        if(last=='.' && Abbreviation.IsMatch(paragraph.Substring(i,mark-i+1)))continue;
                        boundary=true;
                        break;
                    }
                    if(!boundary && end<paragraph.Length && (end-i>=limit || cost>=255)) {
                        if(soft>i+limit/3)end=soft;
                        else if(space>i+5)end=space;
                        if(end>i && char.IsHighSurrogate(paragraph[end-1]))end--;
                    }
                    if(end<=i)end=Math.Min(i+2,paragraph.Length);
                    string part=paragraph.Substring(i,end-i).Trim();
                    if(HasWords(part))parts.Add(part);
                    i=end;
                }
            }
            return parts;
        }
    }

    internal sealed class Reading : IDisposable {
        readonly BlockingCollection<Pcm> queue=new BlockingCollection<Pcm>(3);
        readonly CancellationTokenSource cancel=new CancellationTokenSource();
        readonly ManualResetEventSlim started=new ManualResetEventSlim(false);
        readonly TaskCompletionSource<bool> prepared=new TaskCompletionSource<bool>();
        internal Task<bool> Prepared {get {return prepared.Task;}}
        readonly Task producer;
        readonly List<Pcm> replay;
        readonly List<Pcm> collected=new List<Pcm>();
        int collectedBytes;
        bool overLimit, disposed;
        internal readonly int Count;
        internal readonly Voice Choice;
        internal int Added {get;private set;}
        internal bool Paused {get;private set;}
        internal bool Finished {get;private set;}
        internal Playback Device {get;private set;}
        internal Exception Failure {get;private set;}
        internal List<Pcm> Cache {get{return overLimit?null:(replay??collected);}}
        internal int PlayIndex {get{return IsPlaying?Device.Current.Index:Added;}}
        internal bool IsPlaying {get{return Device!=null && Device.Count!=0;}}
        internal double Elapsed {get {return Device==null ? 0 : Device.Seconds;}}
        internal double Fraction {
            get {
                if(Finished)return 1;
                if(!IsPlaying)return (double)Added/Count;
                var block=Device.Current;
                double amount=(Elapsed-block.Start)/block.Duration;
                return (block.Index+Math.Max(0,Math.Min(1,amount)))/Count;
            }
        }

        internal Reading(Kokoro kokoro, Voice choice, double speed, List<string> parts, List<Pcm> cached) {
            Choice=choice;
            Count=parts.Count;
            replay=cached;
            if(cached!=null) {
                producer=Task.FromResult(0);
                prepared.SetResult(true);
                return;
            }
            var token=cancel.Token;
            producer=Task.Run(()=>{
                try {
                    using(var windows=choice.Neural ? null : new WindowsVoice(choice,speed)) {
                        double buffered=0;
                        for(int i=0;i<parts.Count;i++) {
                            token.ThrowIfCancellationRequested();
                            // Prepare two pieces before Play, or three if both
                            // are very short. Only Tick may open the device.
                            if(i==3 || (i==2 && buffered>=1.4))started.Wait(token);
                            string part=parts[i];
                            Pcm audio=choice.Neural ? kokoro.Speak(choice,speed,part,token)
                                                  : windows.Speak(part,token);
                            queue.Add(audio,token);
                            buffered+=audio.Duration;
                            // A short "Yes." at high speed can finish before a long
                            // second sentence is ready. In that case, wait for
                            // both pieces before starting the device.
                            if(i>0 || buffered>=.65 || parts.Count==1 || !choice.Neural || !Kokoro.Fast)
                                prepared.TrySetResult(true);
                        }
                    }
                } catch (Exception error) { if(!token.IsCancellationRequested)Failure=error; }
                finally { queue.CompleteAdding();prepared.TrySetResult(false); }
            });
        }
        // A single UI timer drains at most two prepared segments to the device.
        // The producer blocks at three more even on exceptionally long replies.
        internal void Tick() {
            if(disposed || Finished || Paused)return;
            if(!started.IsSet)started.Set();
            if(!prepared.Task.IsCompleted)return;
            if(Device!=null)Device.Collect();
            while(Added<Count && (Device==null || Device.Count<2)) {
                Pcm next;
                if(replay!=null)next=replay[Added];
                else if(!queue.TryTake(out next))break;
                if(Device==null)Device=new Playback(next.Rate);
                Device.Add(next,Added++);
                if(replay==null && !overLimit) {
                    collectedBytes+=next.Bytes.Length;
                    if(collectedBytes>8*1024*1024) {overLimit=true;collected.Clear();}
                    else collected.Add(next);
                }
            }
            if(!IsPlaying && Added==Count) Finished=true;
            if(!IsPlaying && Added<Count && queue.IsCompleted && Failure!=null)throw Failure;
        }
        internal void TogglePause() {
            if(disposed || Finished)return;
            if(Device!=null) {
                if(Paused)Device.Resume();
                else Device.Pause();
            }
            Paused=!Paused;
        }
        public void Dispose() {
            if(disposed)return;
            disposed=true;
            if(Device!=null)Device.Dispose();
            cancel.Cancel();
            producer.ContinueWith(_=>{queue.Dispose();started.Dispose();cancel.Dispose();},TaskScheduler.Default);
        }
    }
}
