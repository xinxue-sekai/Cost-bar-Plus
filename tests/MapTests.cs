using System;
using System.Drawing;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RulerPlus;
class MapTests {
    static List<Entry> made=new List<Entry>();static Tracker tracker=new Tracker(made.Add);
    static int failures;
    static void Test(bool ok,string name){if(!ok)failures++;Console.WriteLine((ok?"PASS ":"FAIL ")+name);}
    static MapFrame frame;
    static Observation Panel(bool aiming,bool anonymous=false){
        return new Observation{W=1280,H=720,S=1.24,Green=!aiming,Facing=aiming,Map=frame,MapOnly=anonymous};
    }
    static void Clear(){tracker.Reset();made.Clear();}
    static void See(int ms,int phase,string name="测试"){
        var o=phase==2||phase==4?Panel(phase==2,name==""):null;
        tracker.See(ms,o,name,name==""?0:.97f,phase==4,phase);
    }
    static void Drag(int ms,float x,float y,float x2,float y2,int time=210){
        tracker.Mouse(new Gesture{Down=new PointF(x,y),Up=new PointF(x2,y2),Begin=ms-35,End=ms,Time=Clock.Manual(time)});
    }
    static void First(string name="测试"){
        Clear();See(0,4,name);See(60,4,name);Drag(100,1033,660,640,360);
    }
    static void Return(int ms){See(ms,8);See(ms+35,8);See(ms+96,8);See(ms+197,8);See(ms+505,8);}
    static void Cancel(){
        int cases=0,wrong=0;
        foreach(int pause in new[]{0,100,250,900,3200,15000})foreach(int sel in new[]{0,1,2,3})
        foreach(int veto in new[]{0,1,2,3}){
            First(sel==3?"":"干员");
            if(sel==0)See(108,2);else if(sel==1)tracker.See(108,null,"",0,false,2);
            else See(108,0);
            See(140,0);
            if(pause>0&&sel<2)tracker.See(145+pause,null,"",0,false,2);
            int m=160+pause;
            if(veto==0)Drag(m,638,360,640,359);
            if(veto==1)Drag(m,491,223,492,224);
            if(veto==2)tracker.Mouse(new Gesture{Cancel=true,End=m,Begin=m});
            if(veto==3)Drag(m,653,370,623,360);
            Return(m+1);
            cases++;if(made.Count>0)wrong++;
        }
        Test(wrong==0,"cancel "+cases+" cases, accidental commits="+wrong);
        First();See(114,2);Drag(160,646,363,648,366);See(163,2);
        See(175,4,"新干员");Drag(222,1000,666,875,329);See(232,2,"新干员");
        Drag(284,873,328,870,504);Return(297);
        Test(made.Count==1&&made[0].@operator=="新干员"&&made[0].placement.direction=="down"&&
            made[0].placement.x>.68,"cancel then immediately deploy at a different tile");
        First();See(123,2);Return(152);Test(made.Count==0,"no directional commit on a vanished chooser");
        First();See(127,0);See(163,0);See(250,0);See(937,0);Test(made.Count==0,"capture gap alone never confirms a deployment");
        First();See(117,8);See(149,8);Test(made.Count==0,"single drop waits for a stable return");
        Drag(180,473,150,473,150);Return(192);Test(made.Count==0,"fast cancel after a transient battlefield frame");
        Clear();See(0,4);Drag(95,980,677,740,670);Return(114);Test(made.Count==0,"drag back to bench");
        First();See(128,2);tracker.Reset();Drag(210,631,354,850,354);Return(220);Test(made.Count==0,"stop and reset drop pending location");
        First();See(116,2);Drag(185,646,363,648,366);Return(190);
        var f=new RunFile();foreach(var e in made)f.Add(e);
        Test(f.events.Count==0&&f.Reference().events.Count==0,"cancel leaves neither a history event nor a reference");
    }
    static void RealCaptures(string folder){
        var px=new Pixels();var reader=new Rec(Path.GetFullPath("maa_resource"));
        var t=new System.Diagnostics.Stopwatch();int total=0,panels=0,aim=0,detected=0,falseCenter=0,cancels=0,deploy=0;
        foreach(string file in Directory.GetFiles(folder,"end_*.png").OrderBy(p=>p)){
            int id=int.Parse(Path.GetFileNameWithoutExtension(file).Substring(4));
            using(var b=new Bitmap(file))px.Copy(b);
            total++;t.Start();var o=px.Find(true);t.Stop();
            if(o==null)continue;
            float score;string name=reader.Name(o,out score);panels++;
            if(id==9){
                using(var b=new Bitmap(1835,774))using(var g=Graphics.FromImage(b))using(var input=new Bitmap(file)){
                    g.DrawImageUnscaled(input,0,46);g.FillRectangle(Brushes.Black,0,331,520,53);
                    g.FillRectangle(Brushes.LimeGreen,600,238,124,102);
                    var test=new Pixels();test.Copy(b);var tool=test.ToolSurface();float sc;
                    Test(tool!=null&&reader.Name(tool,out sc)=="德克萨斯","no-HP name line with synthetic green region and hidden badge");
                }
            }
            if(id!=273&&o.Facing){
                aim++;if(o.Center.IsEmpty)continue;detected++;
                float x=o.Center.X,y=o.Center.Y;
                for(int mode=0;mode<3;mode++){
                    Clear();var start=new Observation{W=o.W,H=o.H,S=o.S,Green=true,Map=new MapFrame(px)};
                    tracker.See(40,start,name,score,true,4);
                    Drag(96,850,521,x+18,y+12);tracker.See(115,o,name,score,false,2);
                    if(mode==0)Drag(176,x-105,y+25,x,y);
                    else if(mode==1){
                        PointF cancel=o.CancelAt.IsEmpty?new PointF(x-183,y-145):o.CancelAt;
                        Drag(176,cancel.X,cancel.Y,cancel.X+2,cancel.Y-2);
                    }else Drag(176,x,y,x+157,y-8);
                    tracker.See(177,o,name,score,false,2);Return(187);
                    if(mode<2&&made.Count==0)cancels++;
                    if(mode==2&&made.Count==1&&made[0].placement.direction=="right"&&
                       Math.Abs(made[0].placement.x*o.W-x)<1&&made[0].placement.photo!=null)deploy++;
                }
            }else if(!o.Center.IsEmpty)falseCenter++;
        }
        Console.WriteLine("frames={0} panels={1} diamonds={2}/{3} otherDiamonds={4} cancels={5} placed={6} analysisMs={7}",total,panels,detected,aim,falseCenter,cancels,deploy,t.ElapsedMilliseconds);
        Test(panels==61&&aim==13&&detected==aim&&falseCenter==0,"captured crops and visible aiming diamonds");
        Test(cancels==aim*2&&deploy==aim,"simulated cancel at X, return to centre and valid swipe on captured frames");
    }
    static int Main(string[] args){
        var px=new Pixels();
        using(var b=new Bitmap(1280,720))using(var g=Graphics.FromImage(b)){
            g.Clear(Color.FromArgb(25,40,60));px.Copy(b);Test(px.ToolSurface()==null,"reject plain no-HP frames");
            g.FillRectangle(Brushes.LimeGreen,560,270,160,148);px.Copy(b);
            Test(px.ToolSurface()!=null&&px.ToolSurface().MapOnly,"green tile without HP badge");
            frame=new MapFrame(px);
        }
        Cancel();
        string[] names={"干员","召唤物","道具"};int ok=0;
        foreach(var n in names)for(int d=0;d<4;d++){
            First(n);See(110,2,n);
            Drag(183,653,358,653+new[]{0,135,0,-135}[d],358+new[]{-125,0,125,0}[d],331);
            Return(195);
            if(made.Count==1&&made[0].placement.direction==Placement.Directions[2+d]&&
                made[0].placement.x==.5&&made[0].placement.y==.5&&made[0].elapsed_frames==331&&!made[0].review)ok++;
        }
        Test(ok==12,"12 directed drops across operator, summon and gadget, release location not swipe end");
        First("障碍物");Return(120);
        Test(made.Count==1&&!made[0].review&&made[0].placement.direction=="none"&&made[0].elapsed_frames==210,"single-stage item, no direction");
        Clear();
        for(int q=0;q<2;q++){
            var item=Panel(false,true);item.ReadLabel=true;
            tracker.See(20+q*55,item,"障碍物",.96f,true,4);
        }
        Drag(125,760,674,750,289);Return(156);
        Test(made.Count==1&&!made[0].review&&made[0].placement.direction=="none"&&made[0].@operator=="障碍物","named gadget corroborated without HP");
        First("");Return(120);Test(made.Count==1&&made[0].review&&made[0].placement.direction=="none"&&made[0].placement.photo!=null,"unnamed item keeps location for review");
        First("干员");See(123,2,"干员");Drag(196,638,352,813,519);Return(207);
        Test(made.Count==1&&made[0].placement.direction=="unknown"&&made[0].review,"ambiguous diagonal marked for review");
        First("干员");See(110,2,"干员");Drag(210,642,366,768,363);Return(217);
        if(made.Count!=1)return 1;
        var a=made[0];var grid=new FieldGrid{rows=7,cols=11,aspect=1280.0/720,u=new[]{.28,.84,.95,.21},v=new[]{.25,.13,.82,.89}};
        int matches=0;
        for(int r=0;r<grid.rows;r++)for(int c=0;c<grid.cols;c++){
            PointF q=grid.At(c,r);var p=new Placement{x=q.X,y=q.Y};int i,j;
            if(grid.Lookup(p,out i,out j)&&i==r+1&&j==c+1)matches++;
        }
        Test(matches==77,"perspective inversion across all 77 cells");
        int rr,cc;Test(!grid.Lookup(new Placement{x=.1,y=.9},out rr,out cc)&&
            !grid.Lookup(new Placement{x=.5,y=.5,aspect=2.4},out rr,out cc)&&!new FieldGrid().Valid(),"reject extrapolation, incompatible views and invalid calibration");
        var vg=new FieldGrid{rows=7,cols=11,aspect=1280.0/720,vertices=true,u=new[]{.25,.82,.95,.18},v=new[]{.20,.10,.82,.90}};
        int vmatches=0;
        for(int r=0;r<vg.rows;r++)for(int c=0;c<vg.cols;c++){
            PointF q=vg.At(c,r);var p=new Placement{x=q.X,y=q.Y};int i,j;
            if(vg.Lookup(p,out i,out j)&&i==r+1&&j==c+1)vmatches++;
        }
        Test(vmatches==77&&vg.Valid()&&vg.Copy().vertices,"vertex mode perspective inversion across all 77 cells and copy keeps mode");
        var rect=new FieldGrid{rows=4,cols=8,aspect=16.0/9,vertices=true,u=new[]{.1,.9,.9,.1},v=new[]{.1,.1,.9,.9}};
        var c00=rect.At(0,0);var c73=rect.At(7,3);var edge=rect.Boundary();
        Test(Math.Abs(c00.X-.15)<1e-4&&Math.Abs(c00.Y-.2)<1e-4&&Math.Abs(c73.X-.85)<1e-4&&Math.Abs(c73.Y-.8)<1e-4,
            "vertex mode cell centres divide outer quad by rows x cols");
        Test(Math.Abs(edge[0].X-.1)<1e-4&&Math.Abs(edge[0].Y-.1)<1e-4&&Math.Abs(edge[1].X-.9)<1e-4&&Math.Abs(edge[1].Y-.1)<1e-4&&
            Math.Abs(edge[2].X-.9)<1e-4&&Math.Abs(edge[2].Y-.9)<1e-4&&Math.Abs(edge[3].X-.1)<1e-4&&Math.Abs(edge[3].Y-.9)<1e-4,
            "vertex boundary returns outer quad corners");
        int vr,vc;bool inside=rect.Lookup(new Placement{x=.1001,y=.1001},out vr,out vc)&&vr==1&&vc==1&&
            rect.Lookup(new Placement{x=.9,y=.5},out vr,out vc)&&vr==3&&vc==8&&
            rect.Lookup(new Placement{x=.1,y=.5},out vr,out vc)&&vr==3&&vc==1&&
            rect.Lookup(new Placement{x=.5,y=.1},out vr,out vc)&&vr==1&&vc==5;
        bool outside=rect.Lookup(new Placement{x=.06,y=.5},out vr,out vc)||
            rect.Lookup(new Placement{x=.5,y=.06},out vr,out vc)||
            rect.Lookup(new Placement{x=.94,y=.5},out vr,out vc)||
            rect.Lookup(new Placement{x=.5,y=.94},out vr,out vc)||
            vg.Lookup(new Placement{x=.1,y=.9},out vr,out vc)||vg.Lookup(new Placement{x=.5,y=.05},out vr,out vc);
        Test(inside&&!outside&&!grid.vertices,"vertex mode accepts boundary points and strictly rejects exterior points");
        var run=new RunFile{grid=grid};run.Add(a);run.Add(a.Clone());
        Test(run.events.Count==1,"one drop coalesces a duplicate");
        var b2=a.Clone();b2.placement.Mark(.8,.65);run.Add(b2);
        Test(run.events.Count==2,"same unit same frame different tile kept");
        Test(MapFrame.ThumbnailBytes==125000&&MapFrame.CalibrationBytes==310000&&
            MapFrame.ThumbnailChars==170000&&MapFrame.CalibrationChars==415000,
            "image limits keep separate byte and encoded-character thresholds");
        var photoEdge=new Placement{photo="/9j/"+new string('A',169996)};
        var photoOver=new Placement{photo="/9j/"+new string('A',169997)};
        photoEdge.Check();photoOver.Check();
        Test(photoEdge.photo!=null&&photoOver.photo==null,"placement keeps 170000 encoded chars and rejects one more");
        Test(MapFrame.Decode(new string('A',415001))==null,"map photo decoder rejects over 415000 encoded chars");
        var refFile=run.Reference();refFile.events[0].placement.direction="left";refFile.grid.u[0]=.35;
        Test(a.placement.direction=="right"&&run.grid.u[0]==.28,"detached reference and grid");
        var path=Path.Combine(Path.GetTempPath(),"ruler-"+Guid.NewGuid().ToString("N")+".json");
        try{
            run.Save(path);var loaded=RunFile.Load(path);var saved=loaded.events[0].placement;
            using(var bmp=MapFrame.Decode(saved.photo)){
                Test(bmp!=null&&bmp.Width==480&&bmp.Height==270&&bmp.GetPixel(240,135).G>150&&
                    saved.direction=="right"&&saved.x==.5&&saved.Place(loaded.grid)==a.Place(grid),"portable record with image, grid, location and direction");
            }
            File.WriteAllText(path,"{\"format_version\":1,\"events\":[{\"action\":\"deploy\",\"operator\":\"旧记录\",\"elapsed_frames\":330}]}");
            var legacy=RunFile.Load(path);Test(legacy.events.Count==1&&legacy.events[0].placement==null&&legacy.Reference().events[0].Facing=="未记录","legacy timeline with absent coordinates");
            Test(MapFrame.Decode("/9j/AAAA")==null,"bad preview ignored");
        }finally{File.Delete(path);}
        if(args.Length>0)RealCaptures(args[0]);
        Console.WriteLine("failures="+failures);return failures;
    }
}
