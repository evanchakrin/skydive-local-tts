using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

[assembly:AssemblyTitle("Skydive Reader")]
[assembly:AssemblyProduct("Skydive Reader")]
[assembly:AssemblyDescription("Offline English text to speech")]
[assembly:AssemblyVersion("1.1.0.0")]

namespace Skydive {
    internal class Program {
        [STAThread]
        internal static void Main() {
            try {
                var app=new Application();
                var reader=new Reader();
                app.Run(reader.View);
            } catch(Exception) {
                MessageBox.Show("Skydive Reader couldn’t start. Keep its files together in the LocalTTS folder.",
                    "Skydive Reader",MessageBoxButton.OK,MessageBoxImage.Error);
            }
        }
    }

    internal sealed class Reader {
        internal readonly Window View;
        readonly TextBox editor;
        readonly TextBlock hint, count, keys, status, details, time, action;
        readonly Border progress, frame;
        readonly Grid progressBase;
        readonly ComboBox voices;
        readonly Slider speed;
        readonly Button play,stop,slower,faster,reset,clear;
        readonly System.Windows.Shapes.Path glyph;
        static readonly TimeSpan Starting=TimeSpan.FromMilliseconds(12);
        static readonly TimeSpan Playing=TimeSpan.FromMilliseconds(40);
        readonly DispatcherTimer ticker=new DispatcherTimer {Interval=Starting};
        readonly DispatcherTimer warmer=new DispatcherTimer();
        readonly DispatcherTimer counter=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(100)};
        readonly DispatcherTimer persist=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(400)};
        readonly Kokoro neural=new Kokoro();
        readonly string preferences;
        readonly Stopwatch waiting=new Stopwatch();
        readonly List<Voice> available;
        List<Pcm> replay;
        Reading current, preview;
        bool validText,dirty,complete,closed;
        double fraction;
        internal Voice Choice {get {return voices.SelectedItem as Voice;}}
        internal Reading Active {get{return current;}}
        internal bool Cached {get{return replay!=null;}}
        internal T Find<T>(string id) where T:class {return (T)View.FindName(id);}
        Button ButtonNamed(string name) {return Find<Button>(name);}
        static readonly Brush Focused=new SolidColorBrush(Color.FromRgb(93,139,226));
        static readonly Brush Idle=new SolidColorBrush(Color.FromRgb(191,207,229));
        static readonly Brush Normal=new SolidColorBrush(Color.FromRgb(20,37,68));
        static readonly Brush Warning=new SolidColorBrush(Color.FromRgb(165,52,36));
        static readonly Geometry PlayIcon=Geometry.Parse("M1,0 L14,8 L1,16 Z");
        static readonly Geometry PauseIcon=Geometry.Parse("M1,1 H5 V15 H1 Z M10,1 H14 V15 H10 Z");

        internal Reader(string settingsFile=null) {
            preferences=settingsFile??System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"preferences.txt");
            using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Reader.xaml")) {
                View=(Window)XamlReader.Load(stream);
            }
            var area=SystemParameters.WorkArea;
            View.Height=Math.Min(View.Height,Math.Max(View.MinHeight,area.Height-25));
            View.Width=Math.Min(View.Width,Math.Max(View.MinWidth,area.Width-25));
            editor=Find<TextBox>("Editor");
            hint=Find<TextBlock>("Hint"); count=Find<TextBlock>("Count"); keys=Find<TextBlock>("Keys");
            voices=Find<ComboBox>("Voices"); speed=Find<Slider>("Speed");
            play=ButtonNamed("Play"); stop=ButtonNamed("Stop"); clear=ButtonNamed("Clear");
            slower=ButtonNamed("Slower"); faster=ButtonNamed("Faster"); reset=ButtonNamed("Reset");
            status=Find<TextBlock>("Status"); details=Find<TextBlock>("Details");
            time=Find<TextBlock>("Time"); action=Find<TextBlock>("Action");
            glyph=Find<System.Windows.Shapes.Path>("PlayGlyph");
            frame=Find<Border>("EditorFrame"); progress=Find<Border>("Progress"); progressBase=Find<Grid>("ProgressBase");
            available=Voice.Installed();
            voices.ItemsSource=available;
            voices.SelectedItem=available.FirstOrDefault(x=>x.Name=="Mark" && !x.Neural)
                ?? available.FirstOrDefault(x=>!x.Neural) ?? available.FirstOrDefault();
            Restore();

            editor.TextChanged+=(s,e)=>Edited(e.Changes.Any(change=>change.AddedLength>1));
            editor.GotKeyboardFocus+=(s,e)=>frame.BorderBrush=Focused;
            editor.LostKeyboardFocus+=(s,e)=>frame.BorderBrush=Idle;
            ButtonNamed("Paste").Click+=(s,e)=>Paste();
            clear.Click+=(s,e)=>{
                if(current!=null)End(false);
                editor.Clear();
                editor.IsUndoEnabled=false;
                editor.IsUndoEnabled=true;
                editor.Focus();
            };
            voices.SelectionChanged+=(s,e)=>{OptionsChanged();neural.Select(Choice,true);};
            speed.ValueChanged+=(s,e)=>OptionsChanged();
            slower.Click+=(s,e)=>SetSpeed(speed.Value-.05);
            faster.Click+=(s,e)=>SetSpeed(speed.Value+.05);
            reset.Click+=(s,e)=>SetSpeed(1.0);
            play.Click+=(s,e)=>Toggle();
            stop.Click+=(s,e)=>End(false);
            ticker.Tick+=(s,e)=>Update();
            counter.Tick+=(s,e)=>{counter.Stop();CountWords();};
            warmer.Tick+=(s,e)=>Prepare();
            persist.Tick+=(s,e)=>Save();
            progressBase.SizeChanged+=(s,e)=>SetProgress(fraction);
            View.PreviewKeyDown+=OnKey;
            View.Loaded+=(s,e)=>editor.Focus();
            View.Activated+=(s,e)=>neural.Select(Choice,true);
            View.Deactivated+=(s,e)=>neural.Select(Choice,false);
            View.Closed+=(s,e)=>{
                closed=true;
                DropPreview();ticker.Stop();counter.Stop();Save();
                if(current!=null)current.Dispose();
                neural.Dispose();
            };
            Controls();
            Ready();
        }

        void Restore() {
            try {
                if(!File.Exists(preferences))return;
                var saved=File.ReadAllLines(preferences);
                if(saved.Length!=2)return;
                var choice=available.Find(v=>v.Key==saved[0]);
                if(choice!=null)voices.SelectedItem=choice;
                double value;
                if(double.TryParse(saved[1],NumberStyles.Float,CultureInfo.InvariantCulture,out value)
                   && value>=speed.Minimum && value<=speed.Maximum)SetSpeed(value);
            } catch(Exception) { /* Preferences are optional. */ }
        }
        void Save() {
            persist.Stop();
            if(!dirty || Choice==null)return;
            try {
                File.WriteAllLines(preferences,new[]{Choice.Key,speed.Value.ToString("0.00",CultureInfo.InvariantCulture)});
                dirty=false;
            } catch(Exception) { /* Keep the reader functional in read-only locations. */ }
        }
        void SetSpeed(double value) {
            speed.Value=Math.Max(speed.Minimum,Math.Min(speed.Maximum,Math.Round(value*20)/20));
        }
        static void Restart(DispatcherTimer timer) {timer.Stop();timer.Start();}
        void DropPreview() {
            warmer.Stop();
            if(preview==null)return;
            var stale=preview;
            preview=null;
            stale.Dispose();
        }
        void SchedulePreview(int milliseconds) {
            DropPreview();
            if(!validText || Choice==null || !Choice.Neural || !Kokoro.Fast)return;
            warmer.Interval=TimeSpan.FromMilliseconds(milliseconds);
            warmer.Start();
        }
        void PreviewFailed() {
            DropPreview();
            if(!closed && current==null)
                Show("Ready","Press Play to try this voice again.",false);
        }
        async void Prepare() {
            warmer.Stop();
            if(closed || current!=null || !validText || Choice==null || !Choice.Neural)return;
            try {
                var parts=Reply.KokoroParts(editor.Text);
                if(parts.Count==0) {PreviewFailed();return;}
                var job=new Reading(neural,Choice,speed.Value,parts,null);
                preview=job;
                bool ready=await job.Prepared;
                if(closed || job!=preview)return;
                if(ready)Show("Ready",Choice.Name+"  ·  Press Play to listen",false);
                else PreviewFailed();
            } catch(Exception) {PreviewFailed();}
        }
        void OptionsChanged() {
            if(current!=null)End(false);
            complete=false; replay=null; dirty=true;
            SetProgress(0); Controls(); Ready();
            Restart(persist);
            SchedulePreview(180);
        }
        void OnKey(object sender,KeyEventArgs e) {
            if(voices.IsDropDownOpen)return;
            if(e.Key==Key.Escape && current!=null) {
                End(false); e.Handled=true;
            } else if(e.Key==Key.Enter && Keyboard.Modifiers==ModifierKeys.Control) {
                e.Handled=true;
                if(!e.IsRepeat && play.IsEnabled)Toggle();
            }
        }
        void Paste() {
            editor.Focus();
            try {
                if(!Clipboard.ContainsText()) {
                    if(current==null)Show("No text to paste","Copy some text first.",false);
                    return;
                }
                editor.Paste();
            } catch(Exception) {
                if(current==null)Show("Clipboard busy","Try pasting again.",true);
            }
        }
        void Edited(bool pasted) {
            if(current!=null)End(false);
            replay=null; complete=false;
            hint.Visibility=editor.Text.Length==0 ? Visibility.Visible : Visibility.Hidden;
            validText=Reply.HasWords(editor.Text);
            Restart(counter);
            SetProgress(0); Controls(); Ready();
            SchedulePreview(pasted ? 1 : 350);
        }
        void CountWords() {
            string s=editor.Text; int n=0; bool inWord=false;
            foreach(char c in s) {
                if(char.IsWhiteSpace(c))inWord=false;
                else if(!inWord && char.IsLetterOrDigit(c)){inWord=true;n++;}
            }
            count.Text=n.ToString("N0",CultureInfo.CurrentCulture)+(n==1?" word":" words");
        }
        void Controls() {
            bool reading=current!=null;
            bool canChange=!reading && Choice!=null;
            voices.IsEnabled=canChange; speed.IsEnabled=canChange; reset.IsEnabled=canChange;
            slower.IsEnabled=canChange && speed.Value>speed.Minimum+.001;
            faster.IsEnabled=canChange && speed.Value<speed.Maximum-.001;
            reset.Content=speed.Value.ToString("0.00",CultureInfo.InvariantCulture)+"×";
            play.IsEnabled=validText && Choice!=null;
            stop.IsEnabled=reading;clear.IsEnabled=editor.Text.Length>0;
            string label=reading?(current.Paused?"Resume":"Pause"):(complete?"Replay":"Play");
            glyph.Data=reading && !current.Paused ? PauseIcon : PlayIcon;
            action.Text=label;
            keys.Text="Ctrl + Enter to "+label.ToLowerInvariant()+(reading?"    ·    Esc to stop":"");
            AutomationProperties.SetName(play,label);
        }
        void SetProgress(double value) {
            fraction=Math.Max(0,Math.Min(1,value));
            progress.Width=progressBase.ActualWidth*fraction;
        }
        void Show(string title,string detail,bool error) {
            status.Text=title; details.Text=detail;
            status.Foreground=error?Warning:Normal;
            time.Text="";
        }
        void Ready() {
            if(Choice==null)Show("No voices available","Check the Speech folder or installed English voices.",true);
            else if(editor.Text.Length>0 && !validText)Show("Add a word or number","There’s nothing to read yet.",false);
            else if(Choice.Neural && validText && Kokoro.Fast)
                Show("Preparing locally…","You can press Play now.",false);
            else if(Choice.Neural)Show("Ready","Kokoro  ·  Speech stays on this PC",false);
            else Show("Ready","Windows voice  ·  Fast playback",false);
        }

        void Toggle() {
            try {
                if(current!=null) {
                    current.TogglePause();
                    Controls();
                    if(current.Paused) {
                        ticker.Stop(); waiting.Stop();
                        status.Text="Paused"; details.Text="Resume from here or stop to start over.";
                    } else {waiting.Start();ticker.Start(); Update();}
                    return;
                }
                if(!validText || Choice==null)return;
                warmer.Stop();
                if(preview!=null && preview.Failure!=null)DropPreview();
                if(preview!=null) {
                    // Adopt the same producer, even if it is still rendering.
                    current=preview;
                    preview=null;
                } else {
                    List<string> parts=Choice.Neural && Kokoro.Fast ?
                        Reply.KokoroParts(editor.Text) : Reply.Split(editor.Text);
                    if(parts.Count==0)return;
                    if(replay!=null && replay.Count!=parts.Count)replay=null;
                    current=new Reading(neural,Choice,speed.Value,parts,replay);
                }
                complete=false;SetProgress(0);
                ticker.Interval=Starting;
                waiting.Restart(); Controls(); ticker.Start(); Update();
            } catch(Exception ex) {Failed(ex);}
        }
        static string Clock(double seconds) {
            int whole=(int)seconds;
            return (whole/60)+":"+(whole%60).ToString("00");
        }
        void Update() {
            if(current==null || current.Paused)return;
            try {
                current.Tick();
                if(current.Finished) {End(true);return;}
                SetProgress(current.Fraction);
                string part=current.Count>1?"   ·   Part "+(current.PlayIndex+1)+" of "+current.Count:"";
                if(current.IsPlaying) {
                    if(ticker.Interval!=Playing)ticker.Interval=Playing;
                    waiting.Reset();
                    Show("Playing",Choice.Name+"   ·   "+reset.Content+part,false);
                    time.Text=Clock(current.Elapsed);
                } else {
                    if(ticker.Interval!=Starting)ticker.Interval=Starting;
                    if(!waiting.IsRunning)waiting.Restart();
                    Show("Preparing speech…",Choice.Engine+"   ·   "+Choice.Name+part,false);
                    time.Text=Clock(waiting.Elapsed.TotalSeconds);
                }
            } catch(Exception ex) {Failed(ex);}
        }
        void Failed(Exception ex) {
            End(false);
            replay=null;
            if(ex is AudioException) Show("Audio unavailable","Check the Windows output device and try again.",true);
            else Show("Couldn’t read this reply", Choice!=null && Choice.Neural ?
                "Try a Windows voice or a shorter passage." : "Try another English voice.",true);
        }
        void End(bool success) {
            ticker.Stop();waiting.Reset();
            if(current==null)return;
            var job=current;
            current=null;
            double duration=0;
            try {
                if(success){duration=job.Elapsed;replay=job.Cache;}
            } finally {job.Dispose();}
            complete=success;
            SetProgress(success?1:0);
            Controls();
            if(success) {
                Show("Finished",replay!=null?"Ready to replay from memory.":"Press Replay to hear it again.",false);
                time.Text=Clock(duration);
            } else Show("Stopped","Press Play to start from the beginning.",false);
        }
    }
}
