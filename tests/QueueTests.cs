using System;
using System.Drawing;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using RulerPlus;
class QueueTests {
    static readonly BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    static void Must(bool ok,string name){if(!ok)throw new Exception(name);Console.WriteLine("PASS "+name);}
    static int Main(string[] args){
        var e=new Engine();
        try{
            var picture=new Pixels();
            using(var bmp=new Bitmap(args[0]))picture.Copy(bmp);
            var api=typeof(Engine);
            api.GetField("rec",Private).SetValue(e,new Rec(Path.Combine(Engine.Root,"maa_resource")));
            var clicks=(ConcurrentQueue<Gesture>)api.GetField("input",Private).GetValue(e);
            var submit=api.GetMethod("Submit",Private);
            var serial=api.GetField("serial",Private);
            e.Generation=2;e.Change(true);e.Active=true;e.Start();
            int ctx=(int)serial.GetValue(e);
            Action<Observation,long> feed=(o,at)=>submit.Invoke(e,new object[]{o,at,e.Epoch,ctx});
            Action<PointF,int,int> click=(p,ms,frame)=>clicks.Enqueue(new Gesture{
                Begin=ms-8,End=ms,Time=Clock.Manual(frame),Down=p,Up=p,Context=ctx});
            var a=picture.Find(true);var b=picture.Find(true);
            Must(a.Selected&&a.Ready&&b.Button.X>0,"panel has distinct retreat and skill controls");
            click(new PointF(761,212),20,700);
            click(a.Retreat,61,701);
            feed(a,76);
            feed(null,95);feed(null,146);
            click(new PointF(763,211),165,705);
            feed(b,177);click(b.Button,194,706);
            feed(null,211);feed(null,249);
            long start=Engine.Now;
            while(e.Messages.Count<2&&Engine.Now-start<4000)Thread.Sleep(10);
            var list=e.Messages.ToArray();
            Must(list.Length==2&&list[0].Value.action=="retreat"&&list[1].Value.action=="skill","ordered OCR across two one-frame selections");
            Must(list[0].Value.elapsed_frames==701&&list[1].Value.elapsed_frames==706&&list.All(m=>m.Value.@operator=="凛御银灰"),"mouse-up timestamps and operator preserved");
            feed(picture.Find(true),300);click(a.Retreat,320,710);feed(null,338);feed(null,382);
            e.Change(false);Thread.Sleep(250);Must(e.Messages.IsEmpty,"stop discards queued and in-flight OCR");
            return 0;
        }catch(Exception ex){Console.Error.WriteLine(ex);Console.Error.WriteLine(e.OcrError);return 1;}
        finally{e.Stop();}
    }
}
