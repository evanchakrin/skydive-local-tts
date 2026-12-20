using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Collections.Generic;

// Build a multiresolution Windows icon from the same waveform as the reader.
internal static class MakeIcon {
    static void Main(string[] a) {
        int[] sizes={16,20,24,32,40,48,64,128,256};
        var frames=new List<byte[]>();
        foreach(int size in sizes) {
            using(var bmp=new Bitmap(size,size,PixelFormat.Format32bppArgb))
            using(var g=Graphics.FromImage(bmp))
            using(var path=new GraphicsPath())
            using(var paint=new LinearGradientBrush(new RectangleF(0,0,64,64),
                Color.FromArgb(69,136,247),Color.FromArgb(23,69,185),45))
            using(var pen=new Pen(Color.White,4.5f))
            using(var png=new MemoryStream()) {
                g.SmoothingMode=SmoothingMode.AntiAlias;
                g.ScaleTransform(size/64f,size/64f);
                path.AddArc(2,2,31,31,180,90);
                path.AddArc(31,2,31,31,270,90);
                path.AddArc(31,31,31,31,0,90);
                path.AddArc(2,31,31,31,90,90);
                path.CloseFigure();
                g.FillPath(paint,path);
                pen.StartCap=pen.EndCap=LineCap.Round;
                int[] height={4,12,18,10,4};
                for(int j=0;j<5;j++)g.DrawLine(pen,15+j*8.5f,32-height[j],15+j*8.5f,32+height[j]);
                bmp.Save(png,ImageFormat.Png);
                frames.Add(png.ToArray());
            }
        }
        using(var writer=new BinaryWriter(File.Create(a[0]))) {
            writer.Write((short)0);writer.Write((short)1);writer.Write((short)sizes.Length);
            int offset=6+16*sizes.Length;
            for(int j=0;j<sizes.Length;j++) {
                byte size=(byte)sizes[j];
                writer.Write(size);writer.Write(size);writer.Write((short)0);
                writer.Write((short)1);writer.Write((short)32);
                writer.Write(frames[j].Length); writer.Write(offset); offset+=frames[j].Length;
            }
            foreach(byte[] frame in frames)writer.Write(frame);
        }
    }
}
