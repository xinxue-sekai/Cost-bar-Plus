using System;
using System.Collections.Generic;
using System.Drawing;
using RulerPlus;

// Two summons can share the same game-clock frame while paused. These tests
// drive the production recognizer with real card-row sampling and simulated
// click times. There is no source of operator names in the synthetic panels.
class BurstTests {
    static int failed;
    static readonly List<Entry> seen=new List<Entry>();
    static readonly Deployment d=new Deployment(seen.Add);
    static readonly Pixels pixels=new Pixels{W=1280,H=720,Stride=5120,CardPitch=108,Data=new byte[5120*720]};
    static void Test(bool ok,string label){
        Console.WriteLine((ok?"PASS ":"FAIL ")+label);if(!ok)failed++;
    }
    static int X(int slot){return 1280-54-slot*108;}
    static Gesture Start(int ms,int slot){
        return new Gesture{Press=true,Down=new PointF(X(slot),665),Begin=ms,End=ms};
    }
    static Gesture End(int ms,int slot,int x){
        return new Gesture{Down=new PointF(X(slot),665),Up=new PointF(x,340),
            Time=new Clock{Width=1280,Height=720,Elapsed=280},Begin=ms-95,End=ms};
    }
    static void Frame(int ms,int active,int raised,int cold,params Gesture[] actions){
        // Unchanged cards retain an asymmetric, textured white-on-dark icon.
        for(int slot=3;slot<=7;slot++){
            int left=X(slot)-54;
            bool red=(cold&(1<<slot))!=0;
            for(int y=612;y<720;y++)for(int x=0;x<108;x++){
                int i=y*5120+(left+x)*4;
                bool text=red?Math.Abs(y-664)<5&&Math.Abs(x-56)<19:(x/12+y/14+slot)%3==0;
                pixels.Data[i]=pixels.Data[i+1]=(byte)(text?248:18);
                pixels.Data[i+2]=(byte)(text?248:red?87:18);
            }
        }
        var o=raised<0?null:new Observation{W=1280,H=720,Bar=334,S=1.125,Token=true,Green=true};
        var stamp=SlotSample.Read(pixels,X(active),o);
        foreach(var sample in stamp.Bench)sample.RaisedSlot=raised;
        d.Feed(ms,o,stamp,raised<0?8:2,raised>=0,new List<Gesture>(actions),null);
    }
    static void Clear(){d.Reset();seen.Clear();}
    static void First(int slot=4){
        Clear();
        Frame(10,slot,slot,0,Start(10,slot));Frame(64,slot,slot,0);
        Frame(115,slot,slot,0,End(115,slot,448));
    }
    static void EndBattle(int slot,int cold,int time=350){
        for(int i=0;i<11;i++)Frame(time+i*48,slot,-1,cold);
    }
    static bool Ordered(){
        return seen.Count==2&&seen[0].inputAt==115&&seen[1].inputAt==260&&
            seen.TrueForAll(e=>e.elapsed_frames==280&&e.kind=="summon"&&e.placement.direction=="none")&&
            Math.Abs(seen[0].placement.x-.35)<.0001&&Math.Abs(seen[1].placement.x-.65)<.0001;
    }
    static void Ingestion(){
        // A full OCR queue must never move a press to the end of a later
        // drag. Also exercise the case where every sample carries input.
        foreach(int modulus in new[]{1,4}){
            var buffer=new Engine.SampleBuffer();
            for(int i=1;i<=70;i++){
                var m=new Engine.Sampled{At=i,Context=1};
                if(i%modulus==0)m.Clicks=new List<Gesture>{Start(i,i%8)};
                buffer.Add(m);
            }
            int prev=0;bool valid=buffer.Count<=24;
            Engine.Sampled current;
            while(buffer.TryTake(out current,0)){
                if(current.Clicks==null)continue;
                foreach(var g in current.Clicks){valid&=g.End==prev+modulus&&g.End<=current.At;prev=(int)g.End;}
            }
            Test(valid&&prev==70/modulus*modulus,"bounded OCR queue retains click order, stride "+modulus);
        }
        var r=new RunFile();
        Func<int,string,Entry> item=delegate(int time,string name){
            var e=Entry.Make(Clock.Manual(100),"deploy",name,"增强","",false);
            e.inputAt=time;e.kind="summon";e.placement=new Placement{x=.3,y=.41,direction="none"};return e;
        };
        r.Add(item(300,"棋子"));r.Add(item(210,"共振装置"));r.Add(item(120,"棋子"));r.Add(item(120,"棋子"));
        Test(r.events.Count==3&&r.events[0].inputAt==120&&r.events[1].inputAt==210&&r.events[2].inputAt==300,
            "same clock sorted by release, only the identical gesture deduplicated");
        string file=System.IO.Path.Combine(System.IO.Path.GetTempPath(),Guid.NewGuid().ToString("N")+".json");
        try{
            r.Save(file);var playback=RunFile.Load(file).Reference();
            Test(playback.events.Count==3&&playback.events[1].@operator=="共振装置"&&
                 !System.IO.File.ReadAllText(file).Contains("inputAt"),"reloaded Next Step order, no raw input time persisted");
        }finally{if(System.IO.File.Exists(file))System.IO.File.Delete(file);}
    }
    static int Main(){
        Ingestion();
        int a=1<<4,b=1<<5,c=1<<6;
        var inspect=new Gesture{Begin=130,End=149,Down=new PointF(448,340),Up=new PointF(449,340),
            Time=new Clock{Width=1280,Height=720,Elapsed=280}};
        First();Frame(150,4,-1,0,inspect);EndBattle(4,a);
        Test(seen.Count==1&&seen[0].inputAt==115&&seen[0].placement.direction=="none",
            "tap before first cooldown retains original release and position");
        First();Frame(150,4,-1,0,inspect);Frame(200,4,-1,a);EndBattle(4,b);
        Test(seen.Count==0,"no credit for one-frame red flash then neighbour cooldown");
        First();Frame(150,4,-1,0,inspect);Frame(190,4,-1,a,new Gesture{Cancel=true,End=187});EndBattle(4,a);
        Test(seen.Count==0,"cancel after a field tap discards unresolved placement");
        First();Frame(150,4,-1,0,inspect);
        d.Feed(180,new Observation{W=1280,H=720,S=1.125,Facing=true,Center=new PointF(448,340)},
            null,2,false,null,null);
        EndBattle(4,a);
        Test(seen.Count==0,"late chooser vetoes a field tap");
        Clear();Frame(157,5,4,0,Start(10,4),End(115,4,448),Start(153,5));
        Frame(200,5,5,a);Frame(260,5,5,a,End(260,5,832));EndBattle(5,a|b);
        Test(Ordered(),"lagged first panel belongs to the raised card in a coalesced sample");
        Clear();Frame(157,5,5,0,Start(10,4),End(115,4,448),Start(153,5));
        Frame(200,5,5,a);Frame(260,5,5,a,End(260,5,832));EndBattle(5,a|b);
        Test(seen.Count==1&&seen[0].inputAt==260,"never borrow second raised card for an unseen drop");
        Clear();Frame(300,5,4,0,Start(10,4),End(115,4,448),Start(293,5));
        Frame(350,5,-1,a,new Gesture{Cancel=true,End=330});EndBattle(5,a);
        Test(seen.Count==0,"expired first panel never fills a missing placement");
        foreach(bool reversed in new[]{false,true})foreach(int gap in new[]{0,1,2}){
            int one=reversed?5:4,two=reversed?4:5,cold=1<<one;
            First(one);
            for(int n=0;n<gap;n++)Frame(128+n*21,one,-1,cold);
            Frame(158,two,two,cold,Start(157,two));Frame(195,two,two,cold);
            Frame(260,two,two,cold,End(260,two,832));EndBattle(two,a|b);
            Test(Ordered(),"paused neighboring tokens, intermediate frames="+gap+" previous slot="+one);
        }
        Clear();Frame(10,4,4,0,Start(10,4));Frame(66,4,4,0);
        Frame(156,5,5,0,End(115,4,448),Start(154,5));
        Frame(187,5,5,a);Frame(227,5,5,a);Frame(260,5,5,a,End(260,5,832));EndBattle(5,a|b);
        Test(Ordered(),"coalesced release and next press, no intermediate battlefield image");
        Clear();Frame(115,4,4,0,Start(10,4),End(115,4,448));
        Frame(160,5,5,a,Start(153,5));Frame(200,5,5,a);
        Frame(260,5,5,a,End(260,5,832));EndBattle(5,a|b);
        Test(Ordered(),"last raised frame obtained at release still identifies the original slot");
        First();Frame(149,4,-1,a);
        Frame(150,5,5,a,Start(150,5));EndBattle(5,0);
        Test(seen.Count==0,"duplicate timestamp after reselect cannot count a second cooldown frame");
        First();Frame(150,5,5,0,Start(149,5));Frame(210,5,5,0);
        Frame(260,5,5,0,End(260,5,832));EndBattle(5,b|c);
        Test(seen.Count==1&&seen[0].inputAt==260,"cooldown on a different slot cannot credit the first drag");
        First();Frame(154,4,4,0,Start(153,4));Frame(259,4,4,0,End(259,4,832));EndBattle(4,a);
        Test(seen.Count==1&&seen[0].inputAt==259,"same-slot immediate retry cannot duplicate a drop");
        First();Frame(154,5,5,0,Start(153,5));Frame(187,4,4,0,Start(186,4));
        Frame(280,4,4,0,End(280,4,832));EndBattle(4,a);
        Test(seen.Count==1&&seen[0].inputAt==280,"revisiting an unresolved slot discards its earlier drag");
        First();Frame(155,5,5,0,Start(154,5));Frame(192,5,5,a);Frame(193,5,5,a);
        EndBattle(5,0);
        Test(seen.Count==0,"one transient cooldown cannot credit a drop");
        First();Frame(155,5,5,0,Start(154,5));EndBattle(5,a,900);
        Test(seen.Count==0,"unconfirmed first drop has a bounded lifetime");
        First();Frame(155,5,5,0,Start(154,5));d.Reset();EndBattle(5,a);
        Test(seen.Count==0,"session reset clears unconfirmed drops");
        First();Frame(154,5,5,0,new Gesture{Begin=150,End=150,Cancel=true},Start(153,5));
        Frame(260,5,5,a,End(260,5,832));EndBattle(5,a|b);
        Test(seen.Count==1&&seen[0].inputAt==260,"cancel in same input batch vetoes the first drop");
        First();Frame(154,5,5,a,Start(153,5));
        Frame(220,5,-1,a,new Gesture{Begin=217,End=217,Cancel=true});EndBattle(5,a);
        Test(seen.Count==1&&seen[0].inputAt==115,"canceling the second selection preserves a confirmed first summon");
        First();Frame(154,5,5,a,Start(153,5));
        Frame(223,5,5,a,End(223,5,830));Frame(235,6,6,a|b,Start(234,6));
        Frame(280,6,6,a|b);Frame(344,6,6,a|b,End(344,6,926));EndBattle(6,a|b|c,415);
        Test(seen.Count==3&&seen[0].inputAt==115&&seen[1].inputAt==223&&seen[2].inputAt==344,"three fast drops do not overwrite one another");
        Console.WriteLine("failures="+failed);return failed;
    }
}
