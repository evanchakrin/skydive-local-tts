using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Skydive {
    // All calls are on the UI thread. winmm owns prepared headers until DONE/reset.
    internal sealed class Playback : IDisposable {
        [StructLayout(LayoutKind.Sequential,Pack=2)]
        struct Format {
            public ushort Tag, Channels;
            public uint Hz, BytesPerSecond;
            public ushort BlockAlign, Bits, Extra;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Header {
            public IntPtr Data;
            public uint Length, Recorded;
            public IntPtr User;
            public uint Flags, Loops;
            public IntPtr Next, Reserved;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Position { public uint Type, Value, Spare; }

        [DllImport("winmm.dll")] static extern uint waveOutOpen(out IntPtr h, uint device,
            ref Format fmt,IntPtr cb, IntPtr arg, uint flags);
        [DllImport("winmm.dll")] static extern uint waveOutPrepareHeader(IntPtr h,IntPtr header,int size);
        [DllImport("winmm.dll")] static extern uint waveOutWrite(IntPtr h,IntPtr header,int size);
        [DllImport("winmm.dll")] static extern uint waveOutUnprepareHeader(IntPtr h,IntPtr header,int size);
        [DllImport("winmm.dll")] static extern uint waveOutPause(IntPtr h);
        [DllImport("winmm.dll")] static extern uint waveOutRestart(IntPtr h);
        [DllImport("winmm.dll")] static extern uint waveOutReset(IntPtr h);
        [DllImport("winmm.dll")] static extern uint waveOutClose(IntPtr h);
        [DllImport("winmm.dll")] static extern uint waveOutGetPosition(IntPtr h,ref Position pos,int size);

        internal sealed class Block {
            internal IntPtr Ptr;
            internal GCHandle Pinned;
            internal double Start, Duration;
            internal int Index;
            internal bool Done {get {return (Marshal.ReadInt32(Ptr,FlagsOffset)&1)!=0;}}
            internal void Free() {
                if(Pinned.IsAllocated)Pinned.Free();
                Marshal.FreeHGlobal(Ptr);
                Ptr=IntPtr.Zero;
            }
        }
        static readonly int Size=Marshal.SizeOf(typeof(Header));
        static readonly int FlagsOffset=(int)Marshal.OffsetOf(typeof(Header),"Flags");
        static void Check(uint error) {if(error!=0)throw new AudioException(error);}

        readonly Queue<Block> queue=new Queue<Block>();
        readonly int rate;
        IntPtr device;
        double scheduled, completed;
        internal int Count {get {return queue.Count;}}
        internal Block Current {get {return queue.Count==0 ? null : queue.Peek();}}
        internal Playback(int hz) {
            rate=hz;
            var fmt=new Format { Tag=1,Channels=1,Hz=(uint)hz,BytesPerSecond=(uint)(hz*2),
                                 BlockAlign=2,Bits=16,Extra=0 };
            Check(waveOutOpen(out device,0xffffffff,ref fmt,IntPtr.Zero,IntPtr.Zero,0));
        }
        internal double Seconds {
            get {
                if(device==IntPtr.Zero || queue.Count==0)return completed;
                var p=new Position{Type=2};
                Check(waveOutGetPosition(device,ref p,12));
                double sec=p.Type==2 ? (double)p.Value/rate :
                           p.Type==4 ? (double)p.Value/(2*rate) : p.Value/1000.0;
                return Math.Min(scheduled,Math.Max(completed,sec));
            }
        }
        internal void Pause() {Check(waveOutPause(device));}
        internal void Resume() {Check(waveOutRestart(device));}

        internal void Add(Pcm audio,int index) {
            if(audio.Rate!=rate || audio.Bytes.Length==0)throw new AudioException(32);
            var b=new Block { Ptr=Marshal.AllocHGlobal(Size), Start=scheduled,
                              Duration=audio.Duration, Index=index };
            bool prepared=false;
            try {
                b.Pinned=GCHandle.Alloc(audio.Bytes,GCHandleType.Pinned);
                var h=new Header { Data=b.Pinned.AddrOfPinnedObject(), Length=(uint)audio.Bytes.Length };
                Marshal.StructureToPtr(h,b.Ptr,false);
                Check(waveOutPrepareHeader(device,b.Ptr,Size));
                prepared=true;
                Check(waveOutWrite(device,b.Ptr,Size));
                queue.Enqueue(b);
                scheduled+=audio.Duration;
            } catch {
                if(!prepared || waveOutUnprepareHeader(device,b.Ptr,Size)==0)b.Free();
                throw;
            }
        }
        internal void Collect() {
            while(queue.Count!=0 && queue.Peek().Done) {
                var b=queue.Peek();
                Check(waveOutUnprepareHeader(device,b.Ptr,Size));
                queue.Dequeue();
                completed=b.Start+b.Duration;
                b.Free();
            }
        }
        public void Dispose() {
            if(device==IntPtr.Zero)return;
            waveOutReset(device);
            while(queue.Count>0) {
                var b=queue.Dequeue();
                if(waveOutUnprepareHeader(device,b.Ptr,Size)==0)b.Free();
            }
            waveOutClose(device);
            device=IntPtr.Zero;
        }
    }
    internal sealed class AudioException:Exception {
        internal AudioException(uint code):base("Audio output error "+code) {}
    }
}
