using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Windows.AI.MachineLearning;
using SherpaOnnx;

namespace Skydive {
    // The CPU handles text, pronunciation and timing. Windows ML receives only
    // numeric features and synthesizes the waveform on the local graphics card.
    internal sealed class Vocoder : IDisposable {
        readonly LearningModel model;
        LearningModelSession session;
        bool accelerated;

        internal Vocoder(bool cpuOnly) {
            model=LearningModel.LoadFromFilePath(Path.GetFullPath(@"Kokoro\vocoder.onnx"));
            if(!cpuOnly) {
                try {
                    Open(LearningModelDeviceKind.DirectXHighPerformance);
                    return;
                } catch(Exception) { /* Windows ML can also run on the CPU. */ }
            }
            Open(LearningModelDeviceKind.Cpu);
        }

        void Open(LearningModelDeviceKind kind) {
            if(session!=null)session.Dispose();
            session=new LearningModelSession(model,new LearningModelDevice(kind));
            accelerated=kind!=LearningModelDeviceKind.Cpu;
        }

        static TensorFloat Tensor(float[] values,int offset,int length,params long[] shape) {
            var data=new float[length];
            Array.Copy(values,offset,data,0,length);
            return TensorFloat.CreateFromArray(shape,data);
        }

        float[] Render(float[] values,int start,int frames) {
            int features=512*frames;
            var bindings=new LearningModelBinding(session);
            using(var acoustic=Tensor(values,start,features,1,512,frames))
            using(var style=Tensor(values,start+features,128,1,128))
            using(var pitch=Tensor(values,start+features+128,frames,1,frames)) {
                try {
                    bindings.Bind("/decoder/generator/LeakyRelu_output_0",acoustic);
                    bindings.Bind("/Slice_2_output_0",style);
                    bindings.Bind("/If_output_0",pitch);
                    var result=session.Evaluate(bindings,"");
                    using(var tensor=(TensorFloat)result.Outputs["audio"]) {
                        var audio=tensor.GetAsVectorView().ToArray();
                        if(audio.Length!=300*frames)throw new InvalidDataException();
                        foreach(float v in audio)
                            if(float.IsNaN(v) || float.IsInfinity(v))throw new InvalidDataException();
                        return audio;
                    }
                } finally {bindings.Clear();}
            }
        }

        float[] Waveform(float[] values,int start,int count) {
            if(count<=128 || (count-128)%513!=0 || start>values.Length-count)
                throw new InvalidDataException();
            int frames=(count-128)/513;
            if(frames>9600)throw new InvalidDataException();
            try {return Render(values,start,frames);}
            catch(Exception) {
                if(!accelerated)throw;
                // Device loss or unsupported GPU operation. Reuse the features.
                Open(LearningModelDeviceKind.Cpu);
                return Render(values,start,frames);
            }
        }

        internal byte[] Generate(OfflineTts engine,string text,float speed,int sid) {
            var config=new OfflineTtsGenerationConfig { Speed=speed, Sid=sid, SilenceScale=1 };
            config.Extra["lang"]=sid==2 ? "en" : "en-us";
            // sherpa can split even a short reply. Preserve every boundary while
            // the native callback is active, then evaluate on this worker thread.
            var lengths=new List<int>();
            var result=engine.GenerateWithConfig(text,config,(ptr,n,progress,arg)=>{
                lengths.Add(n);
                return 1;
            });
            float[] values;
            try {
                if(result==null || result.Handle==IntPtr.Zero || result.NumSamples==0)
                    return new byte[0];
                values=result.Samples;
            } finally {if(result!=null)result.Dispose();}
            int offset=0;
            using(var stream=new MemoryStream()) {
                foreach(int count in lengths) {
                    float[] samples=Waveform(values,offset,count);
                    offset+=count;
                    var pcm=VoiceWorker.ToPcm(samples,speed);
                    stream.Write(pcm,0,pcm.Length);
                }
                if(offset!=values.Length)throw new InvalidDataException();
                return stream.ToArray();
            }
        }

        internal bool Accelerated {get {return accelerated;}}
        public void Dispose() {
            if(session!=null)session.Dispose();
            model.Dispose();
        }
    }
}
