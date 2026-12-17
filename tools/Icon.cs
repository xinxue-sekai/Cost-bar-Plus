using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Collections.Generic;
// Small Windows application icon: stopwatch face with a row of cost ruler marks.
class IconBuild {
    static void Main(){
        int[] sizes={16,24,32,48,64,128,256};var images=new List<byte[]>();
        foreach(int size in sizes){
            using(var bmp=new Bitmap(size,size,PixelFormat.Format32bppArgb))using(var g=Graphics.FromImage(bmp)){
                g.SmoothingMode=SmoothingMode.AntiAlias;g.ScaleTransform(size/64f,size/64f);
                using(var shape=new GraphicsPath())using(var bg=new LinearGradientBrush(new Point(1,1),new Point(61,61),Color.FromArgb(0,149,136),Color.FromArgb(0,86,92))){
                    for(int j=0;j<4;j++)shape.AddArc((j==1||j==2)?33:1,j>=2?33:1,30,30,180+j*90,90);
                    shape.CloseFigure();g.FillPath(bg,shape);
                }
                using(var pen=new Pen(Color.White,5.4f)){
                    pen.StartCap=LineCap.Round;pen.EndCap=LineCap.Round;pen.LineJoin=LineJoin.Round;
                    g.DrawArc(pen,13,13,38,38,146,248);
                    g.DrawLines(pen,new Point[]{new Point(32,21),new Point(32,32),new Point(39,36)});
                }
                using(var p=new Pen(Color.FromArgb(143,249,213),4)){
                    for(int t=0;t<5;t++)g.DrawLine(p,16+8*t,t%2==0?44:48,16+8*t,53);
                }
                using(var mem=new MemoryStream()){bmp.Save(mem,ImageFormat.Png);images.Add(mem.ToArray());}
            }
        }
        using(var w=new BinaryWriter(File.Create(@"src\ruler.ico"))){
            w.Write((ushort)0);w.Write((ushort)1);w.Write((ushort)sizes.Length);
            int offset=6+sizes.Length*16;
            for(int i=0;i<sizes.Length;i++){w.Write((byte)sizes[i]);w.Write((byte)sizes[i]);w.Write((ushort)0);w.Write((ushort)1);w.Write((ushort)32);w.Write(images[i].Length);w.Write(offset);offset+=images[i].Length;}
            foreach(var data in images)w.Write(data);
        }
    }
}
