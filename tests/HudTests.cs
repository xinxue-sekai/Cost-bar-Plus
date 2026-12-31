using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using RulerPlus;

// White single-process HUD tests. They drive the real TimerOverlay / MapView
// with injected TimerView samples and an injected ITimerCore fake. No encoded
// wire packets, pipes, child processes, real DLL, or user data are involved.
class HudTests {
    static int failures;
    static void Must(bool ok,string label){
        if(!ok)throw new Exception("FAIL "+label);
        Console.WriteLine("PASS "+label);
    }
    static void Case(string name,Action body){
        try{body();Console.WriteLine("CASE PASS "+name);}
        catch(Exception ex){failures++;Console.WriteLine("CASE FAIL "+name+": "+ex);}
    }
    static FieldInfo FindField(Type t,string name){
        for(;t!=null;t=t.BaseType){
            var f=t.GetField(name,BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.DeclaredOnly);
            if(f!=null)return f;
        }
        return null;
    }
    static T Field<T>(object ob,string name){
        if(ob==null)throw new Exception("FAIL null target for field "+name);
        var f=FindField(ob.GetType(),name);
        if(f==null)throw new Exception("FAIL missing field "+ob.GetType().Name+"."+name);
        object v=f.GetValue(ob);
        if(v==null){if(typeof(T).IsValueType)throw new Exception("FAIL field "+name+" is null");return default(T);}
        if(!(v is T))throw new Exception("FAIL field "+name+" type "+v.GetType().Name+" is not "+typeof(T).Name);
        return (T)v;
    }
    static void SetField(object ob,string name,object value){
        var f=FindField(ob.GetType(),name);
        if(f==null)throw new Exception("FAIL missing field "+ob.GetType().Name+"."+name);
        f.SetValue(ob,value);
    }
    static object Call(object ob,string name,params object[] args){
        MethodInfo method=null;
        foreach(var cand in ob.GetType().GetMethods(BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public)){
            if(cand.Name!=name||cand.GetParameters().Length!=args.Length)continue;
            var ps=cand.GetParameters();bool ok=true;
            for(int i=0;i<args.Length;i++)if(args[i]!=null&&!ps[i].ParameterType.IsInstanceOfType(args[i])){ok=false;break;}
            if(ok){method=cand;break;}
        }
        if(method==null)throw new Exception("FAIL missing method "+ob.GetType().Name+"."+name+"/"+args.Length);
        try{return method.Invoke(ob,args);}
        catch(TargetInvocationException ex){if(ex.InnerException!=null)throw ex.InnerException;throw;}
    }
    static object StaticCall(Type t,string name,params object[] args){
        foreach(var m in t.GetMethods(BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public)){
            if(m.Name!=name||m.GetParameters().Length!=args.Length)continue;
            try{return m.Invoke(null,args);}catch(TargetInvocationException ex){if(ex.InnerException!=null)throw ex.InnerException;throw;}
        }
        throw new Exception("FAIL missing static "+t.Name+"."+name);
    }
    static void Pump(int ms){long start=Engine.Now;while(Engine.Now-start<ms){Application.DoEvents();Thread.Sleep(10);}}
    static void PumpUntil(Func<bool> done,int timeoutMs,string label){
        long start=Engine.Now;
        while(!done()){
            if(Engine.Now-start>=timeoutMs)throw new Exception("FAIL timeout waiting for "+label);
            Application.DoEvents();Thread.Sleep(10);
        }
        Application.DoEvents();
    }
    static string oldRoot=null;
    static void RunIsolated(string name,Action body){
        string temp=Path.Combine(oldRoot,name+"-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        Engine.Root=temp;
        try{body();}
        finally{
            Engine.Root=oldRoot;
            try{if(Directory.Exists(temp)&&Path.GetFullPath(temp).StartsWith(Path.GetFullPath(oldRoot),StringComparison.OrdinalIgnoreCase))Directory.Delete(temp,true);}catch{}
        }
    }

    sealed class FakeCore:ITimerCore {
        public readonly object Gate=new object();
        public int StartCalls,StopCalls;public int StartResult;
        public readonly List<string> Commands=new List<string>();
        public int Start(byte[] error,int cap){lock(Gate)StartCalls++;return StartResult;}
        public int Stop(){lock(Gate)StopCalls++;return 0;}
        public int Poll(byte req,int[] header,byte[] pixels,int cap){
            for(int i=0;i<header.Length;i++)header[i]=0;
            header[0]=0x33524341;header[1]=100;header[2]=10;header[3]=0;
            header[4]=1280;header[5]=720;header[6]=0;header[7]=1;
            header[8]=0;header[9]=0;header[10]=0;header[11]=-1;
            return 0;
        }
        public int Status(byte[] buf,int cap){return -1;}
        public int Command(byte[] json,int len){
            lock(Gate)Commands.Add(Encoding.UTF8.GetString(json,0,len));
            return 0;
        }
    }
    static bool HasCommand(FakeCore fake,string fragment){
        lock(fake.Gate){foreach(string c in fake.Commands)if(c.Contains(fragment))return true;}
        return false;
    }
    static int menuErrors;
    static void ClickItem(ContextMenuStrip menu,string text){
        var item=FindItem(menu.Items,text);
        if(item==null)throw new Exception("FAIL menu item missing: "+text);
        if(!item.Enabled)throw new Exception("FAIL menu item disabled: "+text);
        item.PerformClick();
    }
    static void WaitCommand(FakeCore fake,string fragment,int ms,string label){
        long start=Engine.Now;
        while(!HasCommand(fake,fragment)){
            if(Engine.Now-start>=ms){
                string all;
                lock(fake.Gate)all=string.Join(" | ",fake.Commands.ToArray());
                throw new Exception("FAIL timeout waiting for "+label+" ["+fragment+"] commands: "+all);
            }
            Application.DoEvents();Thread.Sleep(10);
        }
    }

    delegate bool EnumProc(IntPtr hwnd,IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc,IntPtr lParam);
    static ContextMenuStrip FindMenu(){
        ContextMenuStrip found=null;
        EnumWindows(delegate(IntPtr hwnd,IntPtr lp){
            try{
                var menu=Control.FromHandle(hwnd) as ContextMenuStrip;
                if(menu!=null&&menu.Visible){found=menu;return false;}
            }catch{}
            return true;
        },IntPtr.Zero);
        return found;
    }
    static ToolStripMenuItem FindItem(ToolStripItemCollection items,string text){
        foreach(ToolStripItem it in items){
            var mi=it as ToolStripMenuItem;if(mi==null)continue;
            if(mi.Text==text)return mi;
            var sub=FindItem(mi.DropDownItems,text);
            if(sub!=null)return sub;
        }
        return null;
    }
    static void WithMenu(TimerOverlay overlay,Action<ContextMenuStrip> body){
        using(var menu=(ContextMenuStrip)Call(overlay,"BuildContextMenu")){
            if(menu==null)throw new Exception("FAIL context menu factory returned null");
            body(menu);
        }
        Application.DoEvents();
    }

    static void TextAndLayout(){
        Must(HudText.NormalizeMode(null)==HudText.ModeBooting&&HudText.NormalizeMode("")==HudText.ModeBooting,"empty mode normalises to Booting");
        Must(HudText.NormalizeMode(" running ")==HudText.ModeRunning&&HudText.NormalizeMode("IDLE")==HudText.ModeIdle,"mode names are trimmed and case-insensitive");
        Must(HudText.NormalizeMode("precalibration")==HudText.ModePreCalibration&&HudText.NormalizeMode("CALIBRATING")==HudText.ModeCalibrating&&HudText.NormalizeMode("error")==HudText.ModeError,"all timer modes normalise");
        Must(HudText.ModeIndex(HudText.ModeBooting)==0&&HudText.ModeIndex(HudText.ModeIdle)==1&&HudText.ModeIndex(HudText.ModePreCalibration)==2&&
             HudText.ModeIndex(HudText.ModeCalibrating)==3&&HudText.ModeIndex(HudText.ModeRunning)==4&&HudText.ModeIndex(HudText.ModeError)==5,"mode indices map to the six HUD states");
        Must(HudText.IsRunning("Running")&&!HudText.IsRunning("Idle")&&!HudText.IsRunning("Error"),"IsRunning only accepts Running");
        Must(HudText.ResetLabel("Auto")=="行动开始"&&HudText.ResetLabel("manual")=="已重置计时器"&&HudText.ResetLabel("")=="已重置计时器"&&HudText.ResetLabel("keys")=="已重置计时器","reset labels for auto/manual/other");
        Must(HudText.ClampProgress(float.NaN)==0&&HudText.ClampProgress(float.PositiveInfinity)==0&&HudText.ClampProgress(-5)==0&&HudText.ClampProgress(150)==100,"progress clamps NaN/infinity and range");
        Must(HudText.ClampProgress(42.4f)==42&&HudText.ClampProgress(42.6f)==43&&HudText.ProgressText(42.6f)=="43%","progress text rounds percent");
        Must(HudText.CleanTotal(null)=="/--"&&HudText.CleanTotal("/29*")=="/29"&&HudText.CleanTotal(" /29 ")==" /29 ","total strips trailing negative marker");
        Must(HudText.CostNegative("/29*")&&!HudText.CostNegative("/29")&&!HudText.CostNegative(null),"negative total detection");
        Must(HudText.FrameText(null)=="--"&&HudText.FrameText("15")=="15","frame fallback text");
        Must(HudText.DisplayFrameMode("0_to_n")=="0/n"&&HudText.DisplayFrameMode("1_to_n")=="1/n"&&HudText.DisplayFrameMode("0_to_n-1")=="0/n-1"&&HudText.DisplayFrameMode("junk")=="0/n-1"&&HudText.DisplayFrameMode("0_TO_N")=="0/n","display mode captions");
        Must(Math.Abs(HudText.ScaleMultiplier(125)-1.25f)<0.001f&&Math.Abs(HudText.ScaleMultiplier(20)-1f)<0.001f&&Math.Abs(HudText.ScaleMultiplier(500)-1f)<0.001f,"scale clamp");
        Must(HudText.DefaultMessage("Idle")=="右键选择校准方案"&&HudText.DefaultMessage("PreCalibration")=="进入关卡后\n点击此处校准"&&
             HudText.DefaultMessage("Error")=="费用尺出错"&&HudText.DefaultMessage("Booting")=="正在启动费用尺…","default messages");
        Must(HudText.FormatTimerInput(0)=="00:00:00"&&HudText.FormatTimerInput(100)=="00:03:10"&&HudText.FormatTimerInput(-3)=="00:00:00","timer input formatting");
        int frames;
        Must(HudText.TryParseTimerInput("01:02:03",out frames)&&frames==((1*60)+2)*30+3,"parse MM:SS:FF");
        Must(HudText.TryParseTimerInput("75",out frames)&&frames==75&&HudText.TryParseTimerInput(" 0 ",out frames)&&frames==0,"parse bare frame count");
        Must(HudText.TryParseTimerInput("120:00:00",out frames)&&frames==120*60*30,"parse multi-digit minutes");
        Must(!HudText.TryParseTimerInput("01:60:00",out frames)&&!HudText.TryParseTimerInput("01:02:30",out frames)&&
             !HudText.TryParseTimerInput("1:2",out frames)&&!HudText.TryParseTimerInput("",out frames)&&
             !HudText.TryParseTimerInput("-1",out frames)&&!HudText.TryParseTimerInput("12a",out frames),"reject invalid timer input");
        Must(HudLayout.Width==420&&HudLayout.CardHeight==104&&HudLayout.CompactCardHeight==78&&HudLayout.HintHeight==88&&HudLayout.MapHeight==128&&HudLayout.ToolbarHeight==32,"HUD card dimensions");
        Must(HudLayout.HeightForMode(0)==104&&HudLayout.HeightForMode(1)==192&&HudLayout.HeightForMode(2)==232&&HudLayout.HeightForMode(9)==104,"height for each of the three modes");
        Must(HudLayout.HeightFor(0,false,false)==78&&HudLayout.HeightFor(0,true,false)==104&&HudLayout.HeightFor(1,false,false)==166&&
             HudLayout.HeightFor(2,false,true)==206&&HudLayout.HeightFor(2,false,false)==166,"compact/status/assist heights");
        var pure=HudSamples.Pure();
        Must(pure.mode==HudText.ModeRunning&&pure.time=="01:23:45"&&pure.frame=="15"&&pure.total=="/29"&&pure.lap==12&&
             pure.cycle==840&&pure.scale==100&&pure.profiles.Length==2&&pure.profiles[0].active&&!pure.profiles[1].active,"HudSamples pure running snapshot");
        Must(HudSamples.At658().time=="00:21:28"&&HudSamples.At658().frame=="28","HudSamples 658 frame snapshot");
        Must(HudSamples.Idle().mode==HudText.ModeIdle&&HudSamples.PreCalibration().mode==HudText.ModePreCalibration&&
             HudSamples.Calibrating(42.5f).mode==HudText.ModeCalibrating&&Math.Abs(HudSamples.Calibrating(42.5f).progress-42.5f)<0.01f,"HudSamples idle/precal/calibrating");
    }

    static void AssertView(TimerOverlay ov,TimerView sample,string label){
        Must(Field<string>(ov,"mode")==HudText.NormalizeMode(sample.mode),label+": mode applied");
        Must(Field<string>(ov,"time")==(string.IsNullOrEmpty(sample.time)?"00:00:00":sample.time),label+": time frame text applied");
        Must(Field<string>(ov,"frame")==(string.IsNullOrEmpty(sample.frame)?"--":sample.frame),label+": frame applied");
        Must(Field<string>(ov,"total")==(string.IsNullOrEmpty(sample.total)?"/--":sample.total),label+": total applied");
        Must(Field<int?>(ov,"lap")==sample.lap&&Field<bool>(ov,"undo")==sample.undo&&Field<bool>(ov,"blocked")==sample.blocked,label+": lap/undo/blocked applied");
        Must(Math.Abs(Field<float>(ov,"progress")-sample.progress)<0.01f&&Field<int>(ov,"cycle")==sample.cycle&&Field<int>(ov,"scale")==sample.scale,label+": progress/cycle/scale applied");
        Must(Field<string>(ov,"displayMode")==(sample.displayMode??"")&&Field<string>(ov,"resetKind")==(sample.resetKind??""),label+": display/reset metadata applied");
        var profiles=Field<TimerProfile[]>(ov,"profiles");
        var src=sample.profiles??new TimerProfile[0];
        Must(profiles.Length==src.Length,label+": profile count applied");
        for(int i=0;i<src.Length;i++)Must(profiles[i].filename==src[i].filename&&profiles[i].basename==src[i].basename&&profiles[i].active==src[i].active,label+": profile "+i+" applied");
    }
    static void AssertSize(TimerOverlay ov,int logical,float factor,string label){
        int w=Math.Max(1,(int)Math.Round(HudLayout.Width*factor));
        int h=Math.Max(1,(int)Math.Round(logical*factor));
        Must(ov.ClientSize.Width==w&&ov.ClientSize.Height==h,label+": client size "+ov.ClientSize+" expected "+w+"x"+h);
    }
    static Bitmap LoadPng(string path,string label){
        Must(File.Exists(path)&&new FileInfo(path).Length>0,label+": png written");
        return new Bitmap(path);
    }
    static double WhiteRatio(Bitmap bmp){
        int white=0,total=0;
        for(int y=0;y<bmp.Height;y+=3)for(int x=0;x<bmp.Width;x+=3){
            var c=bmp.GetPixel(x,y);total++;
            if(c.R>=245&&c.G>=245&&c.B>=245)white++;
        }
        return total==0?0:white/(double)total;
    }
    static bool HasDarkInk(Bitmap bmp){
        for(int y=0;y<bmp.Height;y+=2)for(int x=0;x<bmp.Width;x+=2){
            var c=bmp.GetPixel(x,y);
            if(c.R<110&&c.G<110&&c.B<110)return true;
        }
        return false;
    }

    static void ModesAndRendering(){
        RunIsolated("modes",delegate{
            var engine=new Engine();
            var ov=new TimerOverlay(engine,null,null);
            try{
                var pure=HudSamples.Pure();
                string p0=Path.Combine(Engine.Root,"m0.png");
                ov.LayoutSample(pure,0,p0);
                Must(ov.Location==new Point(-20000,-20000),"sample preview starts off-screen");
                float factor=Field<float>(ov,"factor");
                Must(factor>0.5f&&factor<4f,"scale factor is positive");
                Must(ov.Mode==0,"LayoutSample selects pure mode 0");
                AssertSize(ov,HudLayout.CompactCardHeight,factor,"mode0");
                var map=Field<MapView>(ov,"map");
                Must(!map.Visible,"mode0 hides the map view");
                AssertView(ov,pure,"pure sample");
                using(var b0=LoadPng(p0,"mode0")){
                    Must(b0.Width==Math.Max(1,ov.Width)&&b0.Height==Math.Max(1,ov.Height),"mode0 png matches overlay size");
                    Must(WhiteRatio(b0)>0.35&&HasDarkInk(b0),"mode0 paints a white HUD card with dark ink");
                }
                string p1=Path.Combine(Engine.Root,"m1.png");
                ov.LayoutSample(pure,1,p1);
                Must(ov.Mode==1&&!map.Visible,"mode1 adds hint block without map");
                AssertSize(ov,HudLayout.CompactCardHeight+HudLayout.HintHeight,factor,"mode1");
                using(var b1=LoadPng(p1,"mode1")){
                    Must(b1.Height>b0Height(p0),"mode1 is taller than mode0");
                    Must(WhiteRatio(b1)>0.35&&HasDarkInk(b1),"mode1 still paints white HUD");
                }
                var grid=new FieldGrid{rows=6,cols=9,aspect=16.0/9,vertices=true,u=new[]{.1,.9,.9,.1},v=new[]{.1,.1,.9,.9}};
                var pin=new Placement{x=.5,y=.5,aspect=16.0/9,direction="right"};
                var assist=new HudAssist{Status="记录中",Cue="提示行",Detail="2 行 3 列",Tail="接着",Urgent=false,Pin=pin,Board=grid,MapHint="部署预览"};
                ov.SetAssist(assist);
                string p2=Path.Combine(Engine.Root,"m2.png");
                ov.LayoutSample(pure,2,p2);
                Must(ov.Mode==2&&map.Visible,"mode2 shows the deployment map view");
                AssertSize(ov,HudLayout.CompactCardHeight+HudLayout.MapHeight,factor,"mode2");
                var expectedMap=new Rectangle((int)Math.Round(16*factor),(int)Math.Round((HudLayout.CompactCardHeight+16)*factor),
                    Math.Max(1,(int)Math.Round(164*factor)),Math.Max(1,(int)Math.Round(90*factor)));
                Must(map.Bounds==expectedMap,"map view sits at the mode2 preview bounds");
                Must(ReferenceEquals(Field<Placement>(map,"mark"),pin)&&ReferenceEquals(Field<FieldGrid>(map,"grid"),grid),"map view binds the assist pin and calibration grid");
                using(var b2=LoadPng(p2,"mode2")){
                    Must(WhiteRatio(b2)>0.30,"mode2 keeps the white HUD shell");
                    Must(!File.ReadAllBytes(p0).SequenceEqual(File.ReadAllBytes(p1))&&
                         !File.ReadAllBytes(p1).SequenceEqual(File.ReadAllBytes(p2))&&
                         !File.ReadAllBytes(p0).SequenceEqual(File.ReadAllBytes(p2)),"three modes render distinct white HUD layouts");
                }
                using(var mb=new Bitmap(Math.Max(1,map.Width),Math.Max(1,map.Height))){
                    map.DrawToBitmap(mb,new Rectangle(0,0,mb.Width,mb.Height));
                    Must(WhiteRatio(mb)<0.65,"mode2 map control paints visible map/grid content");
                }
                // Live mode switching keeps the geometry and map visibility in sync.
                ov.SetMode(0);Must(ov.Mode==0&&!map.Visible,"SetMode(0) hides map");AssertSize(ov,HudLayout.CardHeight,factor,"SetMode0");
                ov.SetMode(1);Must(ov.Mode==1&&!map.Visible,"SetMode(1) keeps map hidden");AssertSize(ov,HudLayout.CompactCardHeight+HudLayout.HintHeight,factor,"SetMode1");
                ov.SetMode(2);Pump(80);Must(ov.Mode==2&&map.Visible,"SetMode(2) shows map after tick");AssertSize(ov,HudLayout.CompactCardHeight+HudLayout.MapHeight,factor,"SetMode2");
                Must(ov.Location==new Point(-20000,-20000),"sample preview stays off-screen across mode/layout changes");
                // Explicit sample hover switch adds/removes exactly the 32px toolbar row.
                SetField(ov,"hover",true);Call(ov,"LayoutOverlay");
                AssertSize(ov,HudLayout.CompactCardHeight+HudLayout.MapHeight+HudLayout.ToolbarHeight,factor,"sample hover toolbar");
                Must(ov.Location==new Point(-20000,-20000),"sample hover layout does not clamp back to screen");
                SetField(ov,"hover",false);Call(ov,"LayoutOverlay");
                AssertSize(ov,HudLayout.CompactCardHeight+HudLayout.MapHeight,factor,"sample hover off");
                Pump(80);
                AssertSize(ov,HudLayout.CompactCardHeight+HudLayout.MapHeight,factor,"sample height independent of real cursor");
                // Timer frame updates repaint the white HUD.
                ov.SetMode(0);
                var next=HudSamples.Running("01:23:46","16","/29",12,false,100);
                ov.SetSample(next);Pump(100);
                AssertView(ov,next,"updated frame sample");
                string p3=Path.Combine(Engine.Root,"m3.png");ov.SaveLayoutPng(p3);
                Must(!File.ReadAllBytes(p0).SequenceEqual(File.ReadAllBytes(p3)),"changed time/frame repaints the HUD");
                // Blocked state paints its warning banner.
                var blocked=HudSamples.Running("01:23:45","15","/29",12,true,100);
                string p4=Path.Combine(Engine.Root,"m4.png");
                ov.LayoutSample(blocked,0,p4);
                Must(Field<bool>(ov,"blocked"),"blocked flag applied from sample");
                Must(!File.ReadAllBytes(p0).SequenceEqual(File.ReadAllBytes(p4)),"blocked warning changes the rendered HUD");
                // Scale changes geometry and factor.
                var scaled=HudSamples.Running("01:23:45","15","/29",12,false,125);
                string p5=Path.Combine(Engine.Root,"m5.png");
                ov.LayoutSample(scaled,0,p5);
                float scaledFactor=Field<float>(ov,"factor");
                Must(Math.Abs(scaledFactor/factor-1.25f)<0.01f,"125% scale multiplies layout factor");
                AssertSize(ov,HudLayout.CardHeight,scaledFactor,"scale125");
                // Reset pulse triggers the reset overlay label.
                ov.LayoutSample(pure,0,Path.Combine(Engine.Root,"m6.png"));
                var pulse=new TimerView{mode=HudText.ModeRunning,time="01:23:45",frame="15",total="/29",
                    displayMode="0_to_n-1",resetKind="Auto",lap=12,undo=true,blocked=false,progress=0f,cycle=840,
                    scale=100,resetPulse=2,profiles=pure.profiles};
                ov.SetSample(pulse);
                PumpUntil(delegate{return Field<uint>(ov,"resetPulse")==2;},1500,"reset pulse sample applied");
                Must(Field<long>(ov,"resetAt")>=0&&Field<string>(ov,"resetLabel")=="行动开始","changing resetPulse shows the auto reset label");
            }finally{ov.Dispose();}
        });
    }
    static int b0Height(string path){using(var b=new Bitmap(path))return b.Height;}

    static void CommandsAndCalibration(){
        RunIsolated("commands",delegate{
            var fake=new FakeCore();var engine=new Engine();engine.Core=fake;
            int expanded=0,closed=0;
            var ov=new TimerOverlay(engine,delegate{expanded++;},delegate{closed++;});
            try{
                Must(engine.Launch(),"launch injected timer core");
                PumpUntil(delegate{return engine.Online&&engine.Running;},3000,"fake core online");
                var running=HudSamples.Running("01:23:45","15","/29",12,false,100);
                string png=Path.Combine(Engine.Root,"cmd.png");
                ov.LayoutSample(running,0,png);Pump(60);
                // Toolbar gating and command names.
                Call(ov,"ActivateTool",0);Must(expanded==1,"tool 0 expands");
                Call(ov,"ActivateTool",1);WaitCommand(fake,"\"type\":\"adjustTimer\"",2000,"previous cycle command");
                WaitCommand(fake,"\"frames\":-840",2000,"previous cycle uses -cycle");
                Call(ov,"ActivateTool",5);WaitCommand(fake,"\"frames\":840",2000,"next cycle uses +cycle");
                Call(ov,"ActivateTool",3);WaitCommand(fake,"\"type\":\"resetTimer\"",2000,"reset timer command");
                Call(ov,"ActivateTool",4);WaitCommand(fake,"\"type\":\"toggleLapTimer\"",2000,"toggle lap command");
                Call(ov,"ActivateTool",2);WaitCommand(fake,"\"type\":\"undoResetTimer\"",2000,"undo reset command");
                var toolHits=Field<RectangleF[]>(ov,"toolHits");
                Must(toolHits.Length==6,"six toolbar hit regions laid out");
                for(int i=0;i<6;i++){
                    var center=Point.Round(new PointF(toolHits[i].X+toolHits[i].Width/2,toolHits[i].Y+toolHits[i].Height/2));
                    int hit=(int)Call(ov,"HitTool",center);
                    Must(hit==i,"toolbar hit region "+i+" maps to tool "+i);
                }
                int before=fake.Commands.Count;
                ov.SetSample(HudSamples.Idle());Pump(100);
                Call(ov,"ActivateTool",1);Call(ov,"ActivateTool",2);Call(ov,"ActivateTool",3);Call(ov,"ActivateTool",4);Call(ov,"ActivateTool",5);
                Pump(100);
                Must(fake.Commands.Count==before,"disabled tools send no commands without active profile, cycle or undo");
                // Context menu reflects running state and sends real commands.
                ov.LayoutSample(running,0,png);Pump(40);
                WithMenu(ov,delegate(ContextMenuStrip menu){
                    Must(FindItem(menu.Items,"校准方案")!=null&&FindItem(menu.Items,"帧数显示")!=null&&FindItem(menu.Items,"缩放")!=null,
                         "context menu exposes calibration, frame display and scale groups");
                    Must(FindItem(menu.Items,"上一周期 (−840 帧)")!=null&&FindItem(menu.Items,"下一周期 (+840 帧)")!=null,
                         "context menu uses the cycle length from status");
                    Must(FindItem(menu.Items,"清除计时点")!=null&&FindItem(menu.Items,"撤销复位")!=null,
                         "context menu reflects active lap and undo flags");
                    var prev=FindItem(menu.Items,"上一周期 (−840 帧)");
                    Must(prev!=null&&prev.Enabled,"cycle item enabled when active profile and cycle exist");
                    var undo=FindItem(menu.Items,"撤销复位");
                    Must(undo!=null&&undo.Enabled,"undo item enabled when undo flag is set");
                    var d0=FindItem(menu.Items,"0/n-1");
                    Must(d0!=null&&d0.Checked,"current display mode is checked");
                    var z100=FindItem(menu.Items,"100%");
                    Must(z100!=null&&z100.Checked,"current scale is checked");
                    var prof=FindItem(menu.Items,"标准回费 30 帧");
                    Must(prof!=null&&prof.Checked&&prof.Enabled,"active calibration profile is listed and checked");
                    var prof2=FindItem(menu.Items,"慢速回费校准");
                    Must(prof2!=null&&!prof2.Checked&&prof2.Enabled,"inactive calibration profile is listed");
                });
                WithMenu(ov,delegate(ContextMenuStrip menu){ClickItem(menu,"1/n");});
                WaitCommand(fake,"\"type\":\"setDisplayMode\"",2000,"display mode command");
                WaitCommand(fake,"\"displayMode\":\"1_to_n\"",2000,"display mode payload");
                WithMenu(ov,delegate(ContextMenuStrip menu){ClickItem(menu,"125%");});
                WaitCommand(fake,"\"type\":\"setOverlayScale\"",2000,"overlay scale command");
                WaitCommand(fake,"\"scale\":1.25",2000,"overlay scale payload");
                WithMenu(ov,delegate(ContextMenuStrip menu){ClickItem(menu,"慢速回费校准");});
                WaitCommand(fake,"\"type\":\"useProfile\"",2000,"use profile command");
                WaitCommand(fake,"\"filename\":\"slow_30f.json\"",2000,"use profile payload");
                WithMenu(ov,delegate(ContextMenuStrip menu){ClickItem(menu,"前进 1 帧");});
                WaitCommand(fake,"\"type\":\"adjustTimer\"",2000,"step frame command");
                WaitCommand(fake,"\"frames\":1",2000,"step frame payload");
                WithMenu(ov,delegate(ContextMenuStrip menu){ClickItem(menu,"返回主窗");});
                Must(expanded==2,"return-to-main menu invokes the expand callback");
                // Pre-calibration and calibrating menus expose the calibration commands.
                var pre=HudSamples.PreCalibration();
                ov.LayoutSample(pre,0,png);Pump(30);
                WithMenu(ov,delegate(ContextMenuStrip menu){
                    Must(FindItem(menu.Items,"开始校准")!=null,"pre-calibration menu offers start calibration");
                    Must(FindItem(menu.Items,"取消校准")==null,"pre-calibration menu has no cancel calibration");
                    var create=FindItem(menu.Items,"新建校准…");
                    Must(create!=null&&create.Enabled,"new calibration is always available");
                    ClickItem(menu,"开始校准");
                });
                WaitCommand(fake,"\"type\":\"startCalibration\"",2000,"start calibration command");
                WithMenu(ov,delegate(ContextMenuStrip menu){ClickItem(menu,"新建校准…");});
                WaitCommand(fake,"\"type\":\"prepareCalibration\"",2000,"prepare calibration command");
                var cal=new TimerView{mode=HudText.ModeCalibrating,message="正在采集校准画面…",time="00:00:00",frame="--",total="/--",
                    displayMode="0_to_n-1",resetKind="Manual",lap=null,undo=false,blocked=false,progress=42.5f,cycle=0,
                    scale=100,resetPulse=1,profiles=running.profiles};
                ov.LayoutSample(cal,0,png);Pump(30);
                Must(Field<float>(ov,"progress")>=42f&&Field<string>(ov,"mode")==HudText.ModeCalibrating,"calibrating sample applied");
                WithMenu(ov,delegate(ContextMenuStrip menu){
                    Must(FindItem(menu.Items,"取消校准")!=null,"calibrating menu offers cancel calibration");
                    Must(FindItem(menu.Items,"开始校准")==null,"calibrating menu has no duplicate start");
                    var prof=FindItem(menu.Items,"标准回费 30 帧");
                    Must(prof!=null&&!prof.Enabled,"profiles are disabled while calibrating");
                    ClickItem(menu,"取消校准");
                });
                WaitCommand(fake,"\"type\":\"cancelCalibration\"",2000,"cancel calibration command");
                WithMenu(ov,delegate(ContextMenuStrip menu){ClickItem(menu,"关闭费用尺");});
                Must(closed==1,"close timer menu invokes the close callback");
                int exp=expanded;
                ov.Close();Pump(40);
                Must(expanded==exp+1&&!ov.IsDisposed,"user close request expands instead of disposing the overlay");
                Must(menuErrors==0,"context menu items click without disposing their own handle");
            }finally{ov.Dispose();try{engine.Stop();}catch{}engine.WaitTimer(2000);}
        });
    }

    static void PositionAndClamp(){
        RunIsolated("position",delegate{
            File.WriteAllText(Path.Combine(Engine.Root,"config.json"),"{\"overlay_pos_x\":40,\"overlay_pos_y\":40,\"extra\":\"keep\"}");
            var engine=new Engine();
            var ov=new TimerOverlay(engine,null,null);
            try{
                var pure=HudSamples.Pure();
                ov.SetSample(pure);
                Call(ov,"PlaceInitial");
                var size=ov.Size;
                var expected=(Point)StaticCall(typeof(TimerOverlay),"ClampPoint",new Point(40,40),size);
                Must(ov.Location==expected,"saved overlay position is applied and clamped");
                var wa=Screen.PrimaryScreen.WorkingArea;
                if(wa.Left<=40&&wa.Top<=40&&40<=wa.Right-size.Width&&40<=wa.Bottom-size.Height)
                    Must(ov.Location==new Point(40,40),"in-bounds saved position is preserved exactly");
                var off=(Point)StaticCall(typeof(TimerOverlay),"ClampPoint",new Point(-9999,-9999),size);
                Must(Screen.AllScreens.Any(s=>s.WorkingArea.Contains(off)),"off-screen saved position clamps into a working area");
                var far=(Point)StaticCall(typeof(TimerOverlay),"ClampPoint",new Point(999999,999999),size);
                Must(Screen.AllScreens.Any(s=>s.WorkingArea.Contains(far)),"far right/bottom position clamps into a working area");
                var virt=(Point)StaticCall(typeof(TimerOverlay),"ClampVirtual",new Point(-999999,-999999),size);
                var vs=SystemInformation.VirtualScreen;
                Must(vs.Contains(virt)&&virt.X>=vs.Left&&virt.Y>=vs.Top,"drag clamp keeps overlay inside the virtual screen");
                ov.Location=new Point(-20000,-20000);ov.EnsureShown();
                var fake=new FakeCore();engine.Core=fake;
                Must(engine.Launch(),"launch fake core for placement command");
                PumpUntil(delegate{return engine.Online;},3000,"fake core online");
                Call(ov,"PersistPosition");
                WaitCommand(fake,"\"type\":\"saveOverlayPlacement\"",2000,"persist overlay placement command");
                WaitCommand(fake,"\"x\":-20000",2000,"persist overlay x");
                WaitCommand(fake,"\"y\":-20000",2000,"persist overlay y");
            }finally{ov.Dispose();try{engine.Stop();}catch{}engine.WaitTimer(2000);}
        });
    }

    [STAThread] static int Main(){
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        oldRoot=Engine.Root;
        try{Typeface.Init();}catch{}
        try{
            Case("TextAndLayout",TextAndLayout);
            Case("ModesAndRendering",ModesAndRendering);
            Case("CommandsAndCalibration",CommandsAndCalibration);
            Case("PositionAndClamp",PositionAndClamp);
            Console.WriteLine("failures="+failures);
            return failures==0?0:1;
        }catch(Exception ex){Console.WriteLine(ex.ToString());return 1;}
        finally{Engine.Root=oldRoot;}
    }
}
