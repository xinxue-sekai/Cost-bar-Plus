using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Security.Cryptography;
using RulerPlus;
class Checks {
    static int fails=0;static void Check(bool ok,string label){Console.WriteLine((ok?"PASS ":"FAIL ")+label);if(!ok)fails++;}
    static Gesture G(int time,int frame,float x,float y,float x2,float y2) {
        return new Gesture{Begin=time-60,End=time,Time=Clock.Manual(frame),Down=new PointF(x,y),Up=new PointF(x2,y2)};
    }
    static void Gone(Tracker t,int time){ t.See(time+25,null,"",0,false);t.See(time+121,null,"",0,false); }
    static void Read(Tracker t,int ms,Observation o,string name){t.See(ms,o,name,.97f,false);}
    static void Sequences(Observation open,Observation drag,Observation face) {
        var list=new List<Entry>();var tr=new Tracker(list.Add);
        Read(tr,0,drag,"凛御银灰");tr.Mouse(G(80,102,760,390,610,200));Read(tr,100,face,"凛御银灰");
        tr.Mouse(G(180,129,620,212,812,205));Read(tr,170,face,"凛御银灰");Gone(tr,185);
        Check(list.Count==1&&list[0].action=="deploy"&&list[0].elapsed_frames==129&&!list[0].review,"card → direction → deployment at mouse release");
        var dedup=new RunFile();dedup.Add(list[0].Clone());dedup.Add(list[0].Clone());
        Check(dedup.events.Count==1,"same operator same-frame duplicate deployment removed");
        list.Clear();tr.Reset();
        Read(tr,0,drag,"阿斯卡纶");tr.Mouse(G(80,88,860,390,805,385));Gone(tr,84);
        Read(tr,300,face,"逻各斯");tr.Mouse(G(395,113,620,215,628,216));Gone(tr,401);
        Check(list.Count==0,"drag back to bench and cancel at tile centre");
        tr.Reset();
        Read(tr,10,drag,"阿斯卡纶");Read(tr,112,drag,"逻各斯");Read(tr,133,face,"逻各斯");
        tr.Mouse(G(200,169,620,212,812,205));Gone(tr,210);
        Check(list.Count==1&&list[0].@operator=="逻各斯","operator switch without stale name");
        list.Clear();tr.Reset();
        Read(tr,0,open,"凛御银灰");Read(tr,35,open,"凛御银灰");tr.Mouse(G(95,304,888,306,890,305));Gone(tr,100);
        Check(list.Count==1&&list[0].action=="skill"&&!list[0].review,"READY and tap; one entry");
        list.Clear();tr.Reset();
        Read(tr,0,open,"凛御银灰");tr.Mouse(G(120,85,740,177,745,179));Gone(tr,121);
        Read(tr,320,open,"凛御银灰");Gone(tr,326);
        Check(list.Count==0,"inspection and click outside button");
        tr.Reset();Read(tr,0,open,"凛御银灰");tr.Mouse(G(97,195,660,125,660,125));Gone(tr,103);
        Check(list.Count==1&&list[0].action=="retreat","retreat excluded from skill events");
        list.Clear();tr.Reset();
        open.Ready=open.ReadyText=false;open.Stop=true;
        Read(tr,0,open,"凛御银灰");tr.Mouse(G(110,161,877,301,878,300));Gone(tr,120);
        Check(list.Count==1&&list[0].action=="stop_skill"&&!list[0].review,"simulated STOP state and click");
        list.Clear();tr.Reset();open.Stop=false;open.Charge=true;
        for(int j=0;j<2;j++){
            Read(tr,300*j,open,"凛御银灰");tr.Mouse(G(300*j+116,166,910,303,911,304));Gone(tr,300*j+120);
        }
        Check(list.Count==2&&list.All(e=>e.charged&&!e.review&&e.action=="skill"),"two charged clicks at same clock frame, simulated tag");
        var run=new RunFile();foreach(var e in list)run.Add(e);
        run.Add(Entry.Make(Clock.Manual(167),"skill","凛御银灰","原版","",false));run.Add(Entry.Make(Clock.Manual(166),"skill","凛御银灰","原版","",false));
        Check(run.events.Count==2&&run.events.All(e=>e.source=="双路"&&e.charged),"one-to-one cross-source pairing");
        list.Clear();tr.Reset();open.Charge=false;
        Read(tr,0,open,"逻各斯");tr.Mouse(G(100,101,902,303,904,302));Gone(tr,105);
        Check(list.Count==0,"unlabelled summon slot is not a skill even with thumbnail match");
        tr.Reset();list.Clear();Read(tr,10,face,"凛御银灰");tr.Mouse(G(76,21,620,212,812,205));
        tr.Mouse(G(117,22,748,212,748,212));Read(tr,127,open,"凛御银灰");
        tr.Mouse(G(164,24,660,125,660,125));Gone(tr,165);
        Check(list.Count==2&&list[0].action=="deploy"&&list[1].action=="retreat","deploy to instant retreat without an empty sample");
        var bare=new Observation{Button=open.Button,Retreat=open.Retreat,S=open.S,W=open.W,H=open.H};
        tr.Reset();list.Clear();Read(tr,100,bare,"召唤物");tr.Mouse(G(210,133,892,302,892,302));Gone(tr,215);
        Check(list.Count==0,"summon without an active control ignored");
        tr.Reset();list.Clear();bare.Charge=true;Read(tr,100,bare,"召唤物");tr.Mouse(G(220,135,892,302,892,302));Gone(tr,224);
        Check(list.Count==0,"description alone cannot turn a summon into a skill");
        var onlyRetreat=new Observation{Retreat=open.Retreat,S=open.S,W=open.W,H=open.H};
        tr.Reset();list.Clear();Read(tr,100,onlyRetreat,"逻各斯");
        tr.Mouse(G(108,303,660,125,660,125));Gone(tr,115);
        Check(list.Count==1&&list[0].action=="retreat","single panel frame without a visible skill button");
        tr.Reset();list.Clear();tr.Mouse(G(55,307,747,214,747,214));tr.Mouse(G(98,308,660,125,660,125));
        Read(tr,124,open,"凛御银灰");Gone(tr,129);
        Check(list.Count==1&&list[0].action=="retreat"&&list[0].elapsed_frames==308,"rapid retreat 26 ms before first sampled panel");
        tr.Reset();list.Clear();Read(tr,200,open,"凛御银灰");
        tr.Mouse(G(243,319,660,125,660,125));tr.See(250,null,"",0,false);
        tr.Mouse(G(296,320,420,175,420,175));Gone(tr,303);
        Check(list.Count==1&&list[0].action=="retreat"&&list[0].elapsed_frames==319,"next click cannot overwrite a retreat");
        tr.Reset();list.Clear();Read(tr,100,open,"凛御银灰");
        tr.Mouse(G(168,400,660,125,660,125));
        var next=new Observation{Retreat=new PointF(527,117),S=open.S,W=open.W,H=open.H};
        Read(tr,186,next,"煌");tr.Mouse(G(215,401,527,117,527,117));Gone(tr,221);
        Check(list.Count==2&&list[0].@operator=="凛御银灰"&&list[1].@operator=="煌","two retreats without intermediate blank frame");
        tr.Reset();list.Clear();open.Ready=true;tr.Mouse(G(99,92,888,305,888,305));Read(tr,115,open,"召唤物");Gone(tr,120);
        Check(list.Count==0,"opening tap not reused as a skill");
        tr.Reset();list.Clear();Read(tr,120,open,"凛御银灰");
        tr.Mouse(G(188,190,960,309,960,309));Gone(tr,192);
        Check(list.Count==0,"click outside skill diamond ignored");
        list.Clear();tr.Reset();open.Ready=true;
        Read(tr,0,open,"凛御银灰");tr.Mouse(G(100,89,888,305,888,305));tr.See(112,null,"",0,false);Read(tr,145,open,"凛御银灰");
        Read(tr,895,open,"凛御银灰");Gone(tr,905);
        Check(list.Count==0,"brief detector gap and stale click do not commit");
        list.Clear();tr.Reset();Read(tr,0,open,"凛御银灰");tr.Mouse(G(92,155,888,305,888,305));tr.Reset();Gone(tr,102);
        Check(list.Count==0,"battle boundary discards incomplete selection");
        tr.Reset();
        var stop=new Observation{Button=open.Button,Retreat=open.Retreat,Stop=true,S=open.S,W=open.W,H=open.H};
        Read(tr,0,open,"凛御银灰");tr.Mouse(G(94,120,888,305,888,305));Read(tr,110,stop,"凛御银灰");
        tr.Mouse(G(230,121,888,305,888,305));Gone(tr,235);
        Check(list.Count==2&&list[0].action=="skill"&&list[1].action=="stop_skill","open then stop without losing the operator panel");
    }
    static void StopSwitch(){
        var trEvents=new List<Entry>();var tr=new Tracker(trEvents.Add);
        Func<bool,Observation> panel=marked=>new Observation{
            W=1280,H=720,S=1,Button=new PointF(811,352),Retreat=new PointF(581,180),
            StopMarker=marked,Stop=marked
        };
        Read(tr,30,panel(true),"测试");tr.Mouse(G(111,108,810,357,809,356));Read(tr,126,panel(false),"测试");
        Gone(tr,146);
        Check(trEvents.Count==1&&trEvents[0].action=="stop_skill"&&trEvents[0].elapsed_frames==108,"switch vanishes but panel stays open");
        trEvents.Clear();tr.Reset();
        Read(tr,30,panel(true),"测试");tr.Mouse(G(130,121,700,291,701,291));Gone(tr,132);
        Check(trEvents.Count==0,"unrelated tap never stops a skill");
        tr.Reset();tr.Mouse(G(97,132,810,357,809,356));Read(tr,116,panel(true),"测试");Gone(tr,128);
        Check(trEvents.Count==1&&trEvents[0].action=="stop_skill","quick click on stop marker");
        var px=new Pixels();
        using(var b=new Bitmap(180,130))using(var g=Graphics.FromImage(b))using(var brush=new SolidBrush(Color.FromArgb(252,108,2))){
            g.Clear(Color.Black);g.FillRectangle(brush,58,38,70,42);px.Copy(b);
            Check(!px.HasStopMarker(90,60,1.5),"plain orange block ignored");
            g.DrawRectangle(new Pen(Color.White,3),78,45,15,29);
            g.FillRectangle(Brushes.White,82,56,8,15);px.Copy(b);
            Check(px.HasStopMarker(90,60,1.5),"white switch outline with orange backing");
        }
    }
    static void SyntheticText(Rec rec) {
        foreach(string text in new string[]{"STOP","蓄力","READY"}){
            using(var b=new Bitmap(154,46)){
                using(var g=Graphics.FromImage(b))using(var font=new Font("Microsoft YaHei UI",32,FontStyle.Bold,GraphicsUnit.Pixel)){
                    g.Clear(Color.FromArgb(49,49,49));g.DrawString(text,font,Brushes.White,5,1);
                }
                var pix=new Pixels();pix.Copy(b);
                var o=new Observation();o.Banners.Add(pix.Crop(0,0,b.Width,b.Height));rec.Labels(o);
                Check(text=="STOP"?o.Stop:text=="蓄力"?o.Charge:o.Ready,"recognize synthetic text "+text);
            }
        }
    }
    static int Main(string[] args) {
        if(args.Length==0){
            var open=new Observation{W=960,H=412,S=1,Button=new PointF(889,302),Retreat=new PointF(660,125),Ready=true,IconMatch=true};
            Sequences(open,new Observation{W=960,H=412,S=1,Green=true},new Observation{W=960,H=412,S=1,Facing=true});
            StopSwitch();SyntheticText(new Rec(Path.GetFullPath("maa_resource")));
            Console.WriteLine("failures="+fails);return fails;
        }
        string root=Path.GetFullPath(args[0]);
        var folder=Directory.GetDirectories(Path.Combine(root,"log")).First(p=>Directory.Exists(Path.Combine(p,"battle_end_ocr")));
        Rec rec=new Rec(Path.Combine(root,"maa_resource"));
        var px=new Pixels();int total=0,panels=0,ready=0,face=0,wrong=0,missing=0,selected=0;
        var cache=new Dictionary<int,Observation>();
        var sw=new Stopwatch();
        foreach(var path in Directory.GetFiles(Path.Combine(folder,"battle_end_ocr"),"end_*.png").OrderBy(p=>p)){
            int id=int.Parse(Path.GetFileNameWithoutExtension(path).Substring(4));
            string want=(id>=9&&id<=13||id==21||id==22||id>=63&&id<=66||id>=76&&id<=79)?"凛御银灰":
                (id>=35&&id<=37||id>=40&&id<=42||id>=87&&id<=89)?"逻各斯":id==34?"阿斯卡纶":"";
            using(var b=new Bitmap(path))px.Copy(b);
            total++;
            sw.Start();var o=px.Find(true);
            if(o==null){sw.Stop();if(want!="")missing++;continue;}
            cache[id]=o;float conf;string name=rec.Name(o,out conf);panels++;
            if(want!=name)wrong++;
            rec.Labels(o);if(o.Ready)ready++;if(o.Facing)face++;if(o.Selected)selected++;
            sw.Stop();
        }
        Console.WriteLine("frames={0}, panels={1}, wrong={2}, missed={3}, READY={4}, facing={5}, selected={6}, analysis={7} ms",total,panels,wrong,missing,ready,face,selected,sw.ElapsedMilliseconds);
        Check(total==200&&panels==25&&wrong==0&&missing==0,"saved game image crops and names");
        Check(ready==6&&face==4&&selected==6,"visual states in saved crops");
        int ok=0,n=0;foreach(int h in new[]{480,580,720,840})foreach(int width in new[]{(int)Math.Round(h*16.0/9), (int)Math.Round(h*3440.0/1440)})
        foreach(double size in new[]{1.0,.90,.95,1.02})foreach(int id in new[]{9,12,21,34,35,42,65,76,87}){
            string path=Path.Combine(folder,"battle_end_ocr",string.Format("end_{0:000000}.png",id));
            using(var raw=new Bitmap(path))using(var render=new Bitmap(width,h)){
                using(var g=Graphics.FromImage(render)){
                    g.InterpolationMode=InterpolationMode.HighQualityBilinear;
                    g.DrawImage(raw,new Rectangle(size==1?0:3,(int)(h*(size==1?.06:.09)),(int)Math.Round(raw.Width*h/580.0*size),(int)Math.Round(raw.Height*h/580.0*size)));
                }
                px.Copy(render);
            }
            n++;var o=px.Find(false);var expect=cache[id];float a=0,b=0;
            string text=o==null?"--":rec.Name(o,out a);
            if(o!=null&&text==rec.Name(expect,out b)&&o.Ready==expect.Ready&&o.Facing==expect.Facing&&o.Selected==expect.Selected)ok++;
            else Console.WriteLine("resized {0}x{1} / {2} name={3} s={4} ready={5} face={6} sel={7}",width,h,id,text,o==null?0:o.S,o!=null&&o.Ready,o!=null&&o.Facing,o!=null&&o.Selected);
        }
        Check(ok==n,"simulated viewports (crop placement and scale) "+ok+"/"+n);
        var ev=File.ReadLines(Path.Combine(folder,"app.log")).Where(s=>s.Contains("timeline event accepted:")).Select(Entry.FromLog).Where(x=>x!=null).ToList();
        Check(ev.Count==3&&ev.Select(v=>v.elapsed_frames).SequenceEqual(new int[]{129,304,569})&&ev[1].total_frames_in_cycle==31,"read legacy events including 31-frame cycle");
        var run=new RunFile();foreach(var it in ev)run.Add(it);
        string save=Path.Combine(Environment.CurrentDirectory,"acbr-test-"+Guid.NewGuid().ToString("N")+".json");
        try{run.Save(save);run.Save(save);Check(RunFile.Load(save).events[1].@operator=="凛御银灰","draft round trip and atomic update");}finally{if(File.Exists(save))File.Delete(save);}
        Check(cache[21].IconMatch,"skill thumbnail and button correlation");
        Sequences(cache[21],cache[9],cache[12]);
        StopSwitch();
        SyntheticText(rec);
        Console.WriteLine("failures="+fails);return fails;
    }
}
