using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using RulerPlus;
// Drive the actual loop through an injectable timer-core fake: no game,
// mouse hook, real timer process, or user files.
class BattleTests {
    static void Must(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine("PASS "+label);}
    sealed class Wire:ITimerCore {
        public Engine en;public Pixels banner;public bool disabled;
        int n;bool data;
        public int requests;
        public int Start(byte[] error,int cap){return 0;}
        public int Stop(){return 0;}
        public int Poll(byte req,int[] header,byte[] pixels,int cap){
            data=req==(byte)'E';if(data)requests++;
            n++;
            if(n==3&&!disabled)en.Messages.Enqueue(new Engine.Notice{Generation=en.Generation,Epoch=en.Epoch,Kind="add",
                Value=Entry.Make(Clock.Manual(120),"skill","测试","增强","",false)});
            // Short gap, resumed combat, then a result held after the timer's
            // 1.8s grace expired, followed by duplicate opening-title frames.
            bool intro=n==1||n==13||n==14,game=n==2||n==4||n>=15;
            if(n>=16)en.Quit=true;
            int flags=intro?32:game?64:16;
            int[] fields={0x33524341,n>=13?0:152,0,30,banner.W,banner.H,n,n>=13?2:1,n>=5&&n<13?0:1,1,flags,data?banner.Data.Length:-1};
            Array.Copy(fields,0,header,0,12);
            if(data){
                if(pixels==null||cap<banner.Data.Length||pixels.Length<banner.Data.Length)throw new Exception("invalid wire data");
                Buffer.BlockCopy(banner.Data,0,pixels,0,banner.Data.Length);
            }
            return 0;
        }
        public int Status(byte[] buf,int cap){return -1;}
        public int Command(byte[] json,int len){return 0;}
    }
    static void Feed(Rec rec,Pixels pix,string result,bool off){
        var e=new Engine();
        typeof(Engine).GetField("rec",BindingFlags.Instance|BindingFlags.NonPublic).SetValue(e,rec);
        typeof(Engine).GetField("init",BindingFlags.Instance|BindingFlags.NonPublic).SetValue(e,1);
        var wire=new Wire{en=e,banner=pix,disabled=off};
        e.Core=wire;
        e.Change(!off);
        Must(e.Launch(),"inject fake timer core and launch");
        long started=Engine.Now;
        while(e.Running||e.Busy){
            if(Engine.Now-started>15000)throw new Exception("timed out waiting for fake timer worker");
            Thread.Sleep(5);
        }
        Must(e.WaitTimer(1000),"fake timer worker stopped");
        var records=e.Messages.ToArray();
        if(off)Must(records.Length==0&&wire.requests==0,"recording disabled: no end frames or history");
        else{
            Must(records.Length==4&&records[0].Kind=="start"&&records[1].Kind=="add"&&records[2].Kind=="finish"&&
                records[2].Generation==1&&records[2].Result==result&&records[3].Kind=="start"&&records[3].Generation==2,
                "pipe: stable session, end after HUD timeout, next battle separated, "+result);
        }
        e.Stop();
    }
    static void Choices(){
        var b=new BattleWatch();b.Begin();b.Observe(64,40,0,true);
        b.Observe(16,50,10,true);b.Observe(16,50,30000,true);
        Must(b.Present&&b.Watching&&b.Transition(144,30010)==null,"long menu and unarmed black screen do not end battle");
        b.Click("restart",30100);b.Click("cancel",30200);
        b.Observe(64,70,30500,true);b.Observe(64,80,31100,true);
        Must(!b.Watching&&b.Frames==80&&b.Intent==null&&!b.Finished,"cancel and resume preserve the battle");
        foreach(string why in new[]{"restart","quit"}){
            b.Begin();b.Observe(64,115,5,true);b.Observe(16,115,20,true);
            b.Click(why,8000);
            Must(b.Transition(16,9000)==null&&!b.Finished,"menu text not enough: "+why);
            b.Click("yes",9200);
            Must(b.Transition(144,9300,7)==null&&b.Transition(144,9350,7)==null&&b.Transition(144,9380,8)==why&&b.Seal(why,9380)&&
              !b.Seal(why,9420),"confirmed selection + blackout closes once: "+why);
            Must(!b.Observe(64,0,9500,true)&&b.Observe(64,3,10000,true),"new battle without title: "+why);
        }
        b.Begin();b.Observe(64,15,0,true);b.Observe(16,0,10,true);b.Click("restart",100);
        Must(b.Transition(32,130)=="restart","immediate restart confirmed by next title");
        b.Begin();b.Observe(64,200,10,true);b.Observe(320,205,30,true);
        Must(b.NeedFrame(65,false)&&b.Seal("win",72)&&!b.Observe(320,205,1200,true)&&
            !b.Observe(64,205,1500,true)&&!b.Observe(64,205,2100,true),"end banner with HUD still visible cannot start a duplicate battle");
    }
    static void Storage(){
        string root=Path.Combine(Path.GetTempPath(),"ACBR-regression-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{
            string file=Path.Combine(root,"valid.json");
            var r=new RunFile();
            r.Add(Entry.Make(Clock.Manual(5),"skill","望","原版","",false));
            r.Add(Entry.Make(Clock.Manual(5),"stop_skill","望","手动","",false));
            Must(r.events.Count==2,"hand-entered skills are not merged into an imported action");
            r.Save(file);File.SetLastWriteTimeUtc(file,DateTime.UtcNow.AddHours(-1));
            File.WriteAllText(Path.Combine(root,"bad.json"),"{corrupt");
            new RunFile().Save(Path.Combine(root,"empty.json"));
            string path;int skipped;
            Must(RunFile.Latest(root,out path,out skipped).events.Count==2&&path==file&&skipped==1,"skip broken and empty drafts at startup");
            var grid=new FieldGrid{rows=6,cols=9,aspect=16.0/9,u=new[]{.1,.85,.89,.08},v=new[]{.15,.15,.85,.85}};
            var pin=new Placement{x=.41,y=.65,direction="left"};
            pin.SetCell(2,3,grid);pin=pin.Copy();pin.SetCell(0,0,grid);
            Must(pin.x==.41&&pin.y==.65&&!pin.manualGrid,"clearing manual cell restores the real drop");
            using(var locked=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read)){
                r.result="loss";
                try{r.Save(file);throw new Exception("expected sharing violation");}catch(IOException){}
                Must(!Directory.GetFiles(root,"*.tmp").Any()&&RunFile.Load(file).result==null,"failed replacement leaves prior record intact");
            }
            r.Save(file);Must(RunFile.Load(file).result=="loss","retry after unlock commits the result");
            string photo="/9j/"+new string('A',149996);
            for(int n=0;n<225;n++){
                var e=Entry.Make(Clock.Manual(n+30),"deploy","棋子","增强","",false);
                e.placement=new Placement{photo=photo,direction="none",x=.22,y=.48};
                e.kind="summon";r.Add(e);
            }
            r.Save(file);var reloaded=RunFile.Load(file);
            Must(reloaded.events.Count==227&&reloaded.events.Last().placement.x==.22&&reloaded.result=="loss"&&
                reloaded.omitted_images>0&&reloaded.omitted_images<20&&new FileInfo(file).Length<=32000000,
                "oversized photos: preserve all actions, placements and outcome, "+reloaded.omitted_images+" images omitted");
            string future=Path.Combine(root,"future.json");
            string futureJson="{\"format_version\":3,\"events\":[]}";
            File.WriteAllText(future,futureJson);
            bool rejected=false;
            try{RunFile.Load(future);}catch(InvalidDataException ex){rejected=ex.Message.Contains("更新版本");}
            Must(rejected&&File.ReadAllText(future)==futureJson,"newer format rejected with upgrade message and file untouched");
            var unsupported=new RunFile{format_version=3};
            bool saveRejected=false;
            try{unsupported.Save(future);}catch(InvalidDataException ex){saveRejected=ex.Message.Contains("更新版本");}
            Must(saveRejected&&File.ReadAllText(future)==futureJson&&unsupported.format_version==3,"newer format cannot be overwritten by save");
            string legacy=Path.Combine(root,"legacy.json");
            File.WriteAllText(legacy,"{\"format_version\":1,\"events\":[{\"id\":1,\"elapsed_frames\":10,\"logical_frame\":10,\"total_frames_in_cycle\":30,\"operator\":\"测试\",\"action\":\"skill\",\"source\":\"原版\",\"detail\":\"\",\"review\":false}]}");
            var v1=RunFile.Load(legacy);
            Must(v1.format_version==1&&v1.events.Count==1&&v1.events[0].@operator=="测试"&&v1.events[0].action=="skill","version 1 records remain readable");
        }finally{Directory.Delete(root,true);}
    }
    static int Main(string[] args){
        try{
            Choices();Storage();
            var rec=new Rec(Path.Combine(Engine.Root,"maa_resource"));var p=new Pixels();
            using(var bmp=new Bitmap(1280,720)){
                using(var g=Graphics.FromImage(bmp))using(var font=new Font("Microsoft YaHei",52,FontStyle.Bold,GraphicsUnit.Pixel)){
                    g.Clear(Color.FromArgb(26,30,43));g.DrawString("作战失败",font,Brushes.White,505,320);
                }
                p.Copy(bmp);
            }
            Feed(rec,p,"loss",false);Feed(rec,p,"loss",true);
            if(args.Length>0){
                using(var bmp=new Bitmap(args[0]))p.Copy(bmp);
                Feed(rec,p,"win",false);
            }
            return 0;
        }catch(Exception ex){Console.WriteLine("FAIL "+ex);return 1;}
    }
}
