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

// Single-process white WinForms control tests. They replace Engine.Core with an
// injected ITimerCore fake before Launch, so no ruler_timer.dll, no child process
// and no named pipe are ever started. Every window is parked off-screen.
class ControlTests {
    static int failures;
    static void Must(bool ok,string msg){if(!ok)throw new Exception("FAIL "+msg);Console.WriteLine("PASS "+msg);}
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
        if(v==null){
            if(typeof(T).IsValueType)throw new Exception("FAIL field "+ob.GetType().Name+"."+name+" is null");
            return default(T);
        }
        if(!(v is T))throw new Exception("FAIL field "+ob.GetType().Name+"."+name+" type "+v.GetType().Name+" is not "+typeof(T).Name);
        return (T)v;
    }
    static void SetField(object ob,string name,object value){
        var f=FindField(ob.GetType(),name);
        if(f==null)throw new Exception("FAIL missing field "+ob.GetType().Name+"."+name);
        if(value!=null&&!f.FieldType.IsInstanceOfType(value))throw new Exception("FAIL field "+name+" type mismatch");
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
    static void Pump(int ms){long start=Engine.Now;while(Engine.Now-start<ms){Application.DoEvents();Thread.Sleep(10);}}
    static void PumpUntil(Func<bool> done,int timeoutMs,string label){
        long start=Engine.Now;
        while(!done()){
            if(Engine.Now-start>=timeoutMs)throw new Exception("FAIL timeout waiting for "+label);
            Application.DoEvents();Thread.Sleep(10);
        }
        Application.DoEvents();
    }
    static bool WaitUntil(Func<bool> done,int timeoutMs){
        long start=Engine.Now;
        while(!done()){if(Engine.Now-start>=timeoutMs)return false;Thread.Sleep(5);}
        return true;
    }
    static string oldRoot=null;
    static void RunIsolated(string name,Action body){
        string temp=Path.Combine(oldRoot==null?Engine.Root:oldRoot,name+"-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        Engine.Root=temp;
        try{body();}
        finally{
            Engine.Root=oldRoot??AppDomain.CurrentDomain.BaseDirectory;
            try{if(Directory.Exists(temp)&&Path.GetFullPath(temp).StartsWith(Path.GetFullPath(oldRoot??AppDomain.CurrentDomain.BaseDirectory),StringComparison.OrdinalIgnoreCase))Directory.Delete(temp,true);}catch{}
        }
    }
    static Dashboard OpenDashboard(){
        var f=new Dashboard(false,true,false);
        f.StartPosition=FormStartPosition.Manual;f.Location=new Point(-18000,-18000);
        f.Show();Pump(150);
        var tray=Field<NotifyIcon>(f,"tray");if(tray!=null)tray.Visible=false;
        return f;
    }
    static void CloseDashboard(Form f,Engine en){
        try{
            if(f!=null&&!f.IsDisposed){
                if(!Field<bool>(f,"exiting"))SetField(f,"exiting",true);
                f.Close();
                long start=Engine.Now;
                while(!f.IsDisposed&&Engine.Now-start<4000){Application.DoEvents();Thread.Sleep(10);}
                if(!f.IsDisposed){f.Close();Pump(80);}
            }
        }catch{}
        try{if(en!=null){en.Stop();en.WaitTimer(2000);}}catch{}
    }
    static Button Button(Form f,string caption){return f.Controls.OfType<Button>().Single(b=>b.Text==caption);}

    // ---- injected native timer core fake (no DLL, no process, no pipe) ----
    sealed class FakeCore:ITimerCore {
        readonly object gate=new object();
        public readonly ManualResetEventSlim StartGate=new ManualResetEventSlim(true);
        public readonly ManualResetEventSlim StopGate=new ManualResetEventSlim(true);
        public int StartCalls,StopCalls;
        public volatile int StartResult;
        public string StartError="";
        public volatile bool StopFinished;
        public readonly List<string> Commands=new List<string>();
        public int Start(byte[] error,int cap){
            lock(gate)StartCalls++;
            StartGate.Wait(20000);
            if(StartResult<0&&error!=null){
                byte[] text=Encoding.UTF8.GetBytes(StartError??"");
                int n=Math.Min(text.Length,Math.Max(0,cap-1));
                if(n>0)Array.Copy(text,0,error,0,n);
                if(cap>0)error[n]=0;
            }
            return StartResult;
        }
        public int Stop(){
            lock(gate)StopCalls++;
            StopGate.Wait(20000);
            StopFinished=true;
            return 0;
        }
        public int Poll(byte req,int[] header,byte[] pixels,int cap){
            for(int i=0;i<header.Length;i++)header[i]=0;
            header[0]=0x33524341;header[1]=100;header[2]=10;header[3]=0;
            header[4]=1280;header[5]=720;header[6]=0;header[7]=1;
            header[8]=0;header[9]=0;header[10]=0;header[11]=-1;
            return 0;
        }
        public int Status(byte[] buf,int cap){return -1;}
        public int Command(byte[] json,int len){
            lock(gate)Commands.Add(Encoding.UTF8.GetString(json,0,len));
            return 0;
        }
        public void ReleaseStart(){StartGate.Set();}
        public void ReleaseStop(){StopGate.Set();}
        public void Release(){StartGate.Set();StopGate.Set();}
    }
    static bool HasCommand(FakeCore fake,string fragment){
        lock(fake.Commands){
            foreach(string c in fake.Commands)if(c.Contains(fragment))return true;
        }
        return false;
    }
    static void WaitCommand(FakeCore fake,string fragment,int ms,string label){
        PumpUntil(delegate{return HasCommand(fake,fragment);},ms,label);
    }

    // ---- off-screen real ContextMenuStrip / click helpers ----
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
    static int menuErrors;
    static void ClickMenu(TimerOverlay overlay,string text){
        WithMenu(overlay,delegate(ContextMenuStrip menu){
            var item=FindItem(menu.Items,text);
            if(item==null)throw new Exception("FAIL menu item missing: "+text);
            if(!item.Enabled)throw new Exception("FAIL menu item disabled: "+text);
            item.PerformClick();
        });
    }

    // ======================= historical main-window flow =======================
    static void MainFlow(){
        RunIsolated("main",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");
                var overlay=Field<TimerOverlay>(f,"overlay");
                try{
                    Must(!Engine.Saved&&!en.Recording,"opt-in default");
                    en.Active=en.Online=true;en.Generation=1;
                    Must(Field<Button>(f,"freeze").Enabled&&Field<RunFile>(f,"run").events.Count==0,"calibration available before recording any placement");
                    var pix=new Pixels();string photo;
                    using(var map=new Bitmap(960,540)){pix.Copy(map);}
                    photo=new MapFrame(pix,true).Encode();
                    en.Snapshots.Enqueue(new Engine.Snapshot{Aspect=16.0/9,Photo=photo,Gen=1});
                    using(var press=new System.Windows.Forms.Timer{Interval=50}){
                        press.Tick+=delegate{
                            var dlg=Application.OpenForms.OfType<GridBox>().FirstOrDefault();
                            if(dlg==null)return;
                            press.Stop();var mv=Field<MapView>(dlg,"map");
                            mv.Pick(.2,.18);mv.Pick(.78,.18);mv.Pick(.88,.84);mv.Pick(.1,.84);
                            Field<Button>(dlg,"done").PerformClick();
                        };
                        press.Start();Pump(500);
                    }
                    Must(!en.Recording&&Field<FieldGrid>(f,"earlyGrid")!=null&&!Directory.GetFiles(Engine.Root,"*.json",SearchOption.AllDirectories).Any(),"paused capture creates no event or empty history file");
                    Button(f,"开启记录").PerformClick();Pump(50);
                    Must(en.Recording&&Engine.Saved,"dashboard enables and remembers");
                    en.Active=true;en.Online=true;en.Generation=1;
                    var clk=Clock.Manual(100);clk.Seen=Engine.Now;clk.Width=1280;clk.Height=720;en.Latest=clk;
                    var item=Entry.Make(clk,"deploy","测试","增强","test",false);
                    item.placement=new Placement{direction="right",x=.65,y=.44};
                    Action<int> add=epoch=>en.Messages.Enqueue(new Engine.Notice{Kind="add",Generation=1,Epoch=epoch,Value=item.Clone()});
                    add(en.Epoch);Pump(230);
                    var folder=Path.Combine(Engine.Root,"增强记录");
                    string file=Directory.GetFiles(folder,"*.json").Single();
                    var before=File.ReadAllBytes(file);
                    Must(RunFile.Load(file).events.Count==1,"enabled event saved once");
                    var grid=Field<DataGridView>(f,"list");
                    Must(RunFile.Load(file).grid.paused&&RunFile.Load(file).mapPhoto==photo,"first event inherits pause calibration");
                    Must(grid.Rows[0].Cells[4].Value.ToString().Contains("行")&&grid.Rows[0].Cells[5].Value.ToString().Contains("右"),"ledger shows position and facing");
                    var timeline=Field<RunFile>(f,"reference");timeline.Add(item.Clone());
                    clk.Seen=Engine.Now;Pump(220);
                    Must(Field<Label>(f,"nextPlace").Text.Contains("右"),"Next Step shows reference location");
                    var assist=Field<HudAssist>(overlay,"assist");
                    Must(assist!=null&&assist.Detail.Contains("右")&&assist.Detail.Contains("44%"),"overlay assist shares the same location");
                    var nextMap=Field<MapView>(f,"nextMap");
                    var mark=Field<Placement>(nextMap,"mark");
                    Must(mark!=null&&Math.Abs(mark.x-.65)<0.001&&Math.Abs(mark.y-.44)<0.001,"map preview pins the reference placement");
                    var check=Field<CheckBox>(f,"keep");check.Checked=false;Must(!en.KeepMap,"no-photo mode");check.Checked=true;
                    using(var d=new EditBox(item,null)){
                        d.StartPosition=FormStartPosition.Manual;d.Location=new Point(-17000,-17000);d.Show();
                        var pos=Field<Placement>(d,"pos");
                        Field<MapView>(d,"map").Pick(.25,.632);
                        Field<ComboBox>(d,"dir").SelectedIndex=1;
                        Must(pos.y==.632&&item.placement.y==.44,"unconfirmed edit leaves source untouched");
                        ((Button)d.AcceptButton).PerformClick();Pump(50);
                        Must(item.placement.direction=="none"&&item.placement.x==.25,"map correction and optional orientation");
                    }
                    using(var d=new EditBox(item,null)){
                        d.StartPosition=FormStartPosition.Manual;d.Location=new Point(-17000,-17000);d.Show();
                        Field<ComboBox>(d,"kind").SelectedIndex=1;
                        Must(!Field<Panel>(d,"layout").Visible&&((Button)d.AcceptButton).Bottom<=d.ClientSize.Height,"non-deployment editor contracts");
                        ((Button)d.AcceptButton).PerformClick();Pump(30);
                        Must(item.placement==null&&item.action=="skill","converting to skill removes location");
                    }
                    using(var d=new GridBox(new Placement{x=.5,y=.5},null)){
                        var mv=Field<MapView>(d,"map");
                        mv.Pick(.2,.2);mv.Pick(.8,.2);mv.Pick(.9,.8);mv.Pick(.1,.8);
                        Must(d.Result.Valid()&&Field<Button>(d,"done").Enabled,"four corner grid wizard");
                    }
                    int old=en.Epoch;Button(f,"停止记录").PerformClick();add(old);add(en.Epoch);Pump(270);
                    Must(!Engine.Saved&&!en.Recording&&en.Active&&en.Online&&en.Latest.Elapsed==100&&File.ReadAllBytes(file).SequenceEqual(before),"stop leaves clock on and rejects delayed events");
                    en.Active=false;en.Online=false;
                    Button(f,"开启记录").PerformClick();add(old);Pump(250);
                    Must(File.ReadAllBytes(file).SequenceEqual(before),"stale event still ignored after restart");
                    f.WindowState=FormWindowState.Minimized;Pump(80);
                    Must(en.Recording,"minimize keeps recording");
                    f.WindowState=FormWindowState.Normal;f.Close();Pump(70);
                    Must(!f.IsDisposed&&!f.Visible&&!Engine.Saved&&!en.Recording,"X stops and hides without disposal");
                    Call(f,"Expand");Pump(120);
                    Must(f.Visible&&!en.Recording&&Field<DataGridView>(f,"list").Rows.Count==1,"Expand retains history without starting");
                    f.Close();Program.Reopen.Set();Pump(260);
                    Must(f.Visible&&!en.Recording,"second launch restores");
                    f.Close();Field<ToolStripMenuItem>(f,"trayToggle").PerformClick();
                    Must(!f.Visible&&en.Recording,"tray enable without window");
                    Field<NotifyIcon>(f,"tray").ContextMenuStrip.Items[0].PerformClick();Pump(260);
                    Must(f.Visible&&en.Recording,"tray opens current window");
                    Field<ToolStripMenuItem>(f,"trayToggle").PerformClick();Must(!en.Recording&&!Engine.Saved,"tray stop");
                    en.Generation=2;en.Active=true;en.Online=true;Pump(260);
                    Must(Field<FieldGrid>(f,"earlyGrid")==null,"stale calibration not applied to another battle");
                    Button(f,"开启记录").PerformClick();
                    Field<NotifyIcon>(f,"tray").Visible=false;
                    int total=1;
                    foreach(string reason in new[]{"win","loss","restart","quit"}){
                        int gen=++en.Generation;
                        en.Messages.Enqueue(new Engine.Notice{Kind="start",Generation=gen,Epoch=en.Epoch});
                        if(reason!="quit")en.Messages.Enqueue(new Engine.Notice{Kind="add",Generation=gen,Epoch=en.Epoch,Value=item.Clone()});
                        var end=new Engine.Notice{Kind="finish",Result=reason,Frames=700,Generation=gen,Epoch=en.Epoch};
                        en.Messages.Enqueue(end);en.Messages.Enqueue(end);
                        Pump(240);
                        string saved=Field<string>(f,"lastSaved");
                        var loaded=RunFile.Load(saved);
                        Must(loaded.result==reason&&loaded.ended_at!=null&&loaded.end_frames==700&&
                             loaded.events.Count==(reason=="quit"?0:1)&&Path.GetFileName(saved).EndsWith("_"+BattleWatch.Caption(reason)+".json")&&
                             Directory.GetFiles(folder,"*.json").Length==++total&&Field<Button>(f,"locate").Enabled,
                             "single finalized file, duplicate notice ignored: "+reason);
                        Must(loaded.Reference().result==null,"reference omits battle result");
                    }
                    int oldGen=en.Generation;
                    en.Messages.Enqueue(new Engine.Notice{Kind="add",Generation=++en.Generation,Epoch=en.Epoch,Value=item.Clone()});
                    en.Messages.Enqueue(new Engine.Notice{Kind="finish",Result="loss",Generation=oldGen,Epoch=en.Epoch});
                    en.Messages.Enqueue(new Engine.Notice{Kind="finish",Result="restart",Generation=en.Generation,Epoch=en.Epoch});
                    string lastBefore=Field<string>(f,"lastSaved");
                    Button(f,"停止记录").PerformClick();
                    var saves=Field<SerialSaveQueue<RunFile>>(f,"saves");
                    PumpUntil(delegate{return !saves.HasPending&&!string.Equals(Field<string>(f,"lastSaved"),lastBefore,StringComparison.OrdinalIgnoreCase);},5000,"background save completion");
                    Must(RunFile.Load(Field<string>(f,"lastSaved")).result=="restart"&&
                         Directory.GetFiles(folder,"*.json").Length==total+1,"flush accepted events before stopping, reject stale finish");
                    Button(f,"退出费用尺").PerformClick();PumpUntil(delegate{return f.IsDisposed;},3000,"explicit exit");
                    Must(f.IsDisposed&&en.Quit,"explicit exit shuts down");
                }finally{CloseDashboard(f,en);}
            }
        });
    }

    // ---- single-instance reopen signal and overlay expand callback ----
    static void ReopenAndExpand(){
        RunIsolated("show",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                var fake=new FakeCore();en.Core=fake;
                try{
                    Call(f,"EnterFloat",1);
                    PumpUntil(delegate{return !f.Visible&&ov.Visible&&en.Online&&en.Running&&ov.Mode==1;},5000,"float mode1");
                    int conn=en.Connection,starts=fake.StartCalls;
                    Program.Reopen.Set();
                    PumpUntil(delegate{return f.Visible&&ov.Mode==0;},3000,"Program.Reopen expands");
                    Must(en.Online&&en.Running&&en.Connection==conn&&fake.StartCalls==starts,
                         "single-instance signal restores main and pure timing on the same timer");
                    Must(Application.OpenForms.OfType<Dashboard>().Count()==1,"single-instance signal does not open a second dashboard");
                    Call(f,"EnterFloat",2);
                    PumpUntil(delegate{return !f.Visible&&ov.Visible&&ov.Mode==2&&en.Online;},3000,"float mode2 again");
                    ClickMenu(ov,"返回主窗");
                    Pump(80);
                    Must(f.Visible&&ov.Mode==0&&en.Connection==conn&&fake.StartCalls==starts&&en.Running,
                         "overlay expand menu returns to main with pure timing and no relaunch");
                    Button(f,"退出费用尺").PerformClick();PumpUntil(delegate{return f.IsDisposed;},3000,"exit");
                }finally{fake.Release();CloseDashboard(f,en);}
            }
        });
    }

    static void MissingCore(){
        RunIsolated("nocore",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                try{
                    Call(f,"EnterFloat",1);Application.DoEvents();
                    PumpUntil(delegate{return !Field<bool>(f,"floatWaiting");},2500,"missing core resolved");
                    Must(f.Visible&&!ov.Visible&&!en.Running&&en.Connection==0&&!en.Quit,"missing core leaves no timer or overlay");
                    string note=Field<string>(f,"note");
                    Must(note.Contains("启动失败")&&note.Contains("计时核心"),"missing core gives clear launch error");
                    Button(f,"退出费用尺").PerformClick();PumpUntil(delegate{return f.IsDisposed;},3000,"exit");
                    Must(f.IsDisposed&&en.Quit,"missing core dashboard still exits");
                }finally{CloseDashboard(f,en);}
            }
        });
    }

    static void PendingTimeoutAndCancel(){
        RunIsolated("pending",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                var fake=new FakeCore();fake.StartGate.Reset();en.Core=fake;
                try{
                    Call(f,"EnterFloat",1);Application.DoEvents();Pump(40);
                    Must(Field<bool>(f,"floatWaiting")&&f.Visible&&ov.Visible&&ov.Mode==0&&en.Running&&fake.StartCalls==1&&en.Connection==1,
                         "pending launch shows the white booting overlay and keeps main visible");
                    Pump(180);
                    Must(f.Visible&&ov.Visible&&ov.Mode==0&&Field<bool>(f,"floatWaiting")&&en.Connection==1,"still connecting remains pending");
                    Call(f,"Expand");Application.DoEvents();Pump(30);
                    Must(f.Visible&&!Field<bool>(f,"floatWaiting")&&ov.Mode==0&&en.Connection==1&&fake.StartCalls==1,
                         "Expand cancels pending float request without relaunch");
                    Call(f,"EnterFloat",2);Application.DoEvents();Pump(30);
                    Must(Field<bool>(f,"floatWaiting")&&Field<int>(f,"floatMode")==2&&en.Connection==1&&fake.StartCalls==1,
                         "reselect during existing connection keeps last mode and does not launch duplicate");
                    SetField(f,"floatDeadline",Engine.Now-1);
                    PumpUntil(delegate{return !Field<bool>(f,"floatWaiting");},2500,"float timeout");
                    Must(f.Visible&&!ov.Visible&&!en.Online&&Field<string>(f,"note").Contains("超时"),
                         "timeout clears pending and keeps main with clear prompt");
                    Call(f,"EnterFloat",1);Application.DoEvents();Pump(30);
                    Must(Field<bool>(f,"floatWaiting"),"pending restored before main close");
                    f.Close();Pump(80);
                    Must(!Field<bool>(f,"floatWaiting")&&!f.IsDisposed&&!f.Visible,"main window close clears pending request");
                    Call(f,"Expand");Application.DoEvents();Pump(40);Must(f.Visible,"main reopens after close");
                    Call(f,"EnterFloat",1);Application.DoEvents();Pump(30);
                    Button(f,"退出费用尺").PerformClick();PumpUntil(delegate{return f.IsDisposed;},3000,"exit");
                    Must(f.IsDisposed&&en.Quit&&!Field<bool>(f,"floatWaiting"),"exit clears pending request and shuts down");
                }finally{fake.Release();CloseDashboard(f,en);}
            }
        });
    }

    static void StartFailureAndRetry(){
        RunIsolated("failure",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                var fake=new FakeCore{StartResult=-7,StartError="配置无效：缺少目标窗口"};en.Core=fake;
                try{
                    Call(f,"EnterFloat",1);
                    PumpUntil(delegate{return !Field<bool>(f,"floatWaiting")&&!en.Running&&!en.Busy;},3500,"launch failure resolved");
                    Must(f.Visible&&!ov.Visible&&Field<string>(f,"note").Contains("配置无效：缺少目标窗口"),
                         "core start failure keeps main with the UTF-8 error");
                    Must(en.Connection==1&&fake.StopCalls==0,"failed start closes its connection without Stop");
                    fake.StartResult=0;
                    Call(f,"EnterFloat",1);
                    PumpUntil(delegate{return !f.Visible&&ov.Visible&&en.Online&&en.Running&&ov.Mode==1;},5000,"retry float mode1");
                    Must(en.Connection==2&&fake.StartCalls==2,"retry starts a fresh connection after failure");
                    Call(f,"Expand");Pump(60);
                    Button(f,"退出费用尺").PerformClick();PumpUntil(delegate{return f.IsDisposed;},3000,"exit");
                }finally{fake.Release();CloseDashboard(f,en);}
            }
        });
    }

    static void RapidSelection(){
        RunIsolated("rapid",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                var fake=new FakeCore();fake.StartGate.Reset();en.Core=fake;
                try{
                    Call(f,"EnterFloat",0);Application.DoEvents();Pump(30);
                    int conn=en.Connection;
                    Must(en.Running&&conn==1&&fake.StartCalls==1&&f.Visible&&ov.Visible&&ov.Mode==0&&Field<bool>(f,"floatWaiting"),
                         "pending launch shows the white booting overlay and keeps main visible");
                    Call(f,"EnterFloat",2);Call(f,"EnterFloat",0);Call(f,"EnterFloat",2);Application.DoEvents();Pump(30);
                    Must(en.Connection==conn&&fake.StartCalls==1&&f.Visible&&ov.Visible&&ov.Mode==0,
                         "rapid repeated selection does not start a second timer");
                    Must(Field<bool>(f,"floatWaiting")&&Field<int>(f,"floatMode")==2,"latest selection is retained while connecting");
                    fake.ReleaseStart();
                    PumpUntil(delegate{return !f.Visible&&ov.Visible&&en.Online&&en.Running&&ov.Mode==2;},6000,"latest mode applies after connect");
                    Must(en.Connection==1&&fake.StartCalls==1&&ov.Mode==2&&!f.Visible,"latest selection applies on the single started timer");
                    Call(f,"Expand");Pump(60);
                    Button(f,"退出费用尺").PerformClick();PumpUntil(delegate{return f.IsDisposed;},3000,"exit");
                }finally{fake.Release();CloseDashboard(f,en);}
            }
        });
    }

    static void CloseFromOverlayReopenModes(){
        RunIsolated("reopen",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                var fake=new FakeCore();en.Core=fake;
                try{
                    Call(f,"EnterFloat",0);
                    PumpUntil(delegate{return !f.Visible&&ov.Visible&&en.Online&&en.Running&&ov.Mode==0;},5000,"initial float");
                    Must(fake.StartCalls==1&&en.Connection==1,"first selection starts one single-process timer");
                    foreach(int mode in new[]{0,1,2}){
                        ClickMenu(ov,"关闭费用尺");
                        PumpUntil(delegate{return f.Visible&&!ov.Visible&&!en.Running&&!en.Busy;},5000,"right-click close timer");
                        Must(Field<string>(f,"note").Contains("费用尺已关闭"),"right-click close reports timer closed");
                        Must(!Field<bool>(f,"floatWaiting")&&Application.OpenForms.Cast<Form>().Count(x=>x!=f&&x.Visible)==0,
                             "normal close restores main and shows no old window");
                        int oldConn=en.Connection,oldStarts=fake.StartCalls;
                        Pump(250);
                        Must(f.Visible&&!ov.Visible&&en.Connection==oldConn&&fake.StartCalls==oldStarts,
                             "right-click close does not relaunch the timer");
                        Call(f,"EnterFloat",mode);
                        PumpUntil(delegate{return !f.Visible&&ov.Visible&&en.Online&&en.Running&&ov.Mode==mode;},5000,"reopen mode "+mode);
                        Must(en.Connection==oldConn+1&&fake.StartCalls==oldStarts+1&&ov.Mode==mode,
                             "manual reopen mode "+mode+" starts one fresh connection");
                        Interlocked.Exchange(ref en.TimerClosedConnection,oldConn);
                        Interlocked.Exchange(ref en.TimerClosed,1);
                        Pump(180);
                        Must(!f.Visible&&ov.Visible&&ov.Mode==mode&&en.Online&&en.Running&&en.Connection==oldConn+1,
                             "stale TimerClosed from the old connection is ignored (mode "+mode+")");
                    }
                    int conn=en.Connection,starts=fake.StartCalls;
                    Call(f,"Expand");Pump(80);
                    Must(f.Visible&&ov.Mode==0&&en.Connection==conn&&fake.StartCalls==starts&&en.Running,
                         "Expand returns to main and restores pure timing without relaunch");
                    Button(f,"退出费用尺").PerformClick();PumpUntil(delegate{return f.IsDisposed;},3000,"exit");
                    Must(f.IsDisposed&&en.Quit&&ov.IsDisposed,"reopened dashboard exits cleanly and disposes overlay");
                    Must(menuErrors==0,"overlay context menu items click without disposing their own handle");
                }finally{fake.Release();CloseDashboard(f,en);}
            }
        });
    }

    static void NormalTimerClosed(){
        RunIsolated("normalclose",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                var fake=new FakeCore();en.Core=fake;
                try{
                    Call(f,"EnterFloat",2);
                    PumpUntil(delegate{return !f.Visible&&ov.Visible&&en.Online&&en.Running&&ov.Mode==2;},5000,"float mode2");
                    int conn=en.Connection;
                    en.StopTimer();
                    PumpUntil(delegate{return f.Visible&&!ov.Visible&&!en.Running&&!en.Busy&&en.Draining;},4000,"normal timer close");
                    Must(ov.Mode==0&&Field<string>(f,"note").Contains("计时器已关闭"),
                         "normal timer close hides overlay, restores pure timing and reports closed");
                    Must(Application.OpenForms.Cast<Form>().Count(x=>x!=f&&x.Visible)==0,"normal timer close shows no old window");
                    Pump(250);
                    Must(f.Visible&&!ov.Visible&&en.Connection==conn&&fake.StartCalls==1&&!en.Running,
                         "normal timer close stays closed until the user reopens float mode");
                    Button(f,"退出费用尺").PerformClick();PumpUntil(delegate{return f.IsDisposed;},3000,"exit");
                }finally{fake.Release();CloseDashboard(f,en);}
            }
        });
    }

    static void StopDrainWaitsBeforeRelaunch(){
        RunIsolated("drain",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                var fake=new FakeCore();en.Core=fake;
                try{
                    Call(f,"EnterFloat",1);
                    PumpUntil(delegate{return !f.Visible&&ov.Visible&&en.Online&&en.Running&&ov.Mode==1;},5000,"float mode1");
                    fake.StopGate.Reset();
                    int oldPidlessConn=en.Connection;
                    ClickMenu(ov,"关闭费用尺");
                    PumpUntil(delegate{return fake.StopCalls>=1&&f.Visible&&!ov.Visible&&en.Busy;},3000,"old core begins stopping");
                    Must(en.Running&&en.Connection==oldPidlessConn,"old timer still exiting while core Stop blocks");
                    Call(f,"EnterFloat",2);Application.DoEvents();Pump(120);
                    Must(Field<bool>(f,"floatWaiting")&&f.Visible&&!ov.Visible&&en.Connection==oldPidlessConn&&fake.StartCalls==1,
                         "waiting for old core exit does not relaunch concurrently or show overlay");
                    fake.ReleaseStop();
                    PumpUntil(delegate{return !f.Visible&&ov.Visible&&en.Online&&en.Running&&en.Connection==oldPidlessConn+1&&ov.Mode==2;},6000,"reopen after old core exits");
                    Must(fake.StopFinished&&fake.StartCalls==2,"old core stops before one fresh timer starts");
                    Call(f,"Expand");Pump(60);
                    Button(f,"退出费用尺").PerformClick();PumpUntil(delegate{return f.IsDisposed;},3000,"exit");
                }finally{fake.Release();CloseDashboard(f,en);}
            }
        });
    }

    static void DisposeLateTimerClosed(){
        RunIsolated("dispose",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset)){
                var f=OpenDashboard();
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                var fake=new FakeCore();fake.StartGate.Reset();en.Core=fake;
                try{
                    Call(f,"EnterFloat",1);Application.DoEvents();Pump(40);
                    Must(Field<bool>(f,"floatWaiting")&&f.Visible&&ov.Visible&&ov.Mode==0&&en.Running,"pending request before direct Dispose");
                    f.Dispose();
                    Must(f.IsDisposed&&!Field<bool>(f,"floatWaiting")&&ov.IsDisposed,"direct Dispose cancels pending request and disposes overlay");
                    Interlocked.Exchange(ref en.TimerClosedConnection,en.Connection);
                    Interlocked.Exchange(ref en.TimerClosed,1);
                    Pump(350);
                    Must(f.IsDisposed&&!Field<bool>(f,"floatWaiting")&&!Application.OpenForms.Cast<Form>().Contains(f),
                         "late TimerClosed and message pump do not revive disposed dashboard");
                }finally{fake.Release();CloseDashboard(f,en);}
            }
        });
    }

    static void SetWindowScan(Engine en,bool available){
        en.WindowScan=delegate{
            var list=new List<GameWindow>();
            if(available)list.Add(new GameWindow{Game="window",Handle=(IntPtr)0x1234,Title="测试游戏"});
            return list;
        };
    }

    static void WaitForWindowReopen(){
        RunIsolated("waitrecover",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                var fake=new FakeCore{StartResult=-5};en.Core=fake;
                en.WindowRetryDelays=new[]{25,25,25};SetWindowScan(en,false);
                try{
                    var connLabel=Field<Label>(f,"connection");var footer=Field<Label>(f,"footer");
                    var launchBtn=Button(f,"选择游戏窗口");
                    Call(f,"EnterFloat",2);
                    PumpUntil(delegate{return Field<bool>(f,"floatWaiting")&&en.WaitingForWindow&&ov.Visible&&ov.Mode==2;},3000,"wait for window state");
                    Application.DoEvents();Call(f,"PaintStatus");
                    Must(en.Running&&en.Busy&&!en.Online&&!en.Draining,"waiting keeps worker alive but not online");
                    Must(f.Visible&&launchBtn.Enabled&&connLabel.Text.Contains("等待游戏窗口")&&footer.Text.Contains("等待游戏窗口"),
                         "waiting main offers select entry and waiting text");
                    var assist=Field<HudAssist>(ov,"assist");
                    Must(assist!=null&&assist.Status.Contains("等待游戏窗口"),"waiting overlay shows waiting status");
                    SetField(f,"floatDeadline",Engine.Now-1);
                    Pump(120);Application.DoEvents();Call(f,"PaintStatus");
                    Must(Field<bool>(f,"floatWaiting")&&f.Visible&&ov.Visible&&en.WaitingForWindow&&ov.Mode==2,
                         "waiting ignores 15s deadline");
                    Interlocked.Exchange(ref en.TimerClosedConnection,en.Connection);
                    Interlocked.Exchange(ref en.TimerClosed,1);
                    Pump(120);Application.DoEvents();Call(f,"PaintStatus");
                    Must(Field<bool>(f,"floatWaiting")&&f.Visible&&ov.Visible&&en.WaitingForWindow&&ov.Mode==2,
                         "TimerClosed does not hide waiting overlay");
                    int starts=fake.StartCalls,conn=en.Connection;
                    Call(f,"EnterFloat",1);Call(f,"EnterFloat",2);Call(f,"EnterFloat",1);
                    Application.DoEvents();Pump(80);Call(f,"PaintStatus");
                    Must(fake.StartCalls==starts&&en.Connection==conn&&ov.Mode==1&&ov.Visible,
                         "repeated mode selection keeps one waiting timer in last mode");
                    fake.StartResult=0;SetWindowScan(en,true);
                    PumpUntil(delegate{return !f.Visible&&ov.Visible&&en.Online&&en.Running&&!en.WaitingForWindow&&!Field<bool>(f,"floatWaiting")&&ov.Mode==1;},5000,"recover from waiting");
                    Must(fake.StartCalls==starts+1&&!f.Visible,"recovery starts once and enters last float mode");
                    ClickMenu(ov,"关闭费用尺");
                    PumpUntil(delegate{return f.Visible&&!ov.Visible&&!en.Running&&!en.Busy;},4000,"close after recovery");
                    Button(f,"退出费用尺").PerformClick();PumpUntil(delegate{return f.IsDisposed;},3000,"exit");
                }finally{fake.Release();CloseDashboard(f,en);}
            }
        });
    }

    static void WaitCloseClearsPending(){
        RunIsolated("waitclose",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                var fake=new FakeCore{StartResult=-5};en.Core=fake;
                en.WindowRetryDelays=new[]{25,25,25};SetWindowScan(en,false);
                try{
                    Call(f,"EnterFloat",1);
                    PumpUntil(delegate{return Field<bool>(f,"floatWaiting")&&en.WaitingForWindow&&ov.Visible;},3000,"first wait");
                    int starts=fake.StartCalls;
                    ClickMenu(ov,"关闭费用尺");
                    PumpUntil(delegate{return f.Visible&&!ov.Visible&&!en.Running&&!en.Busy&&!Field<bool>(f,"floatWaiting");},4000,"close waiting");
                    Must(!en.WaitingForWindow&&Field<string>(f,"note").Contains("费用尺已关闭"),"right-click close clears waiting");
                    fake.StartResult=0;SetWindowScan(en,true);Pump(250);
                    Must(f.Visible&&!ov.Visible&&!en.Running&&fake.StartCalls==starts&&!Field<bool>(f,"floatWaiting"),
                         "closed waiting does not revive when game returns");
                    fake.StartResult=-5;SetWindowScan(en,false);
                    Call(f,"EnterFloat",2);
                    PumpUntil(delegate{return Field<bool>(f,"floatWaiting")&&en.WaitingForWindow&&ov.Visible;},3000,"second wait");
                    int starts2=fake.StartCalls;
                    f.Close();Pump(80);
                    Must(!f.IsDisposed&&!f.Visible&&!Field<bool>(f,"floatWaiting")&&!ov.Visible,"main X clears waiting overlay and hides");
                    PumpUntil(delegate{return !en.Running&&!en.Busy;},4000,"waiting stopped by main X");
                    fake.StartResult=0;SetWindowScan(en,true);Pump(250);
                    Must(!f.Visible&&!ov.Visible&&!en.Running&&fake.StartCalls==starts2,
                         "main X leaves no hidden waiting restart");
                    Call(f,"Expand");Pump(120);Must(f.Visible,"main reopens after X");
                    fake.StartResult=-5;SetWindowScan(en,false);
                    Call(f,"EnterFloat",1);
                    PumpUntil(delegate{return Field<bool>(f,"floatWaiting")&&en.WaitingForWindow&&ov.Visible;},3000,"third wait");
                    int starts3=fake.StartCalls;
                    Button(f,"退出费用尺").PerformClick();
                    PumpUntil(delegate{return f.IsDisposed;},4000,"exit during wait");
                    Must(en.Quit&&ov.IsDisposed&&!Field<bool>(f,"floatWaiting")&&fake.StartCalls==starts3,
                         "exit during wait clears pending request");
                }finally{fake.Release();CloseDashboard(f,en);}
            }
        });
    }

    static void WaitSwitchAndMaximize(){
        RunIsolated("waitmax",delegate{
            using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
            using(var f=OpenDashboard()){
                var en=Field<Engine>(f,"engine");var ov=Field<TimerOverlay>(f,"overlay");
                var fake=new FakeCore{StartResult=-5};en.Core=fake;
                en.WindowRetryDelays=new[]{25,25,25};SetWindowScan(en,false);
                try{
                    f.Opacity=0;f.ShowInTaskbar=false;f.WindowState=FormWindowState.Maximized;Pump(100);
                    Must(f.WindowState==FormWindowState.Maximized,"dashboard starts maximized for preservation check");
                    Call(f,"EnterFloat",2);
                    PumpUntil(delegate{return Field<bool>(f,"floatWaiting")&&en.WaitingForWindow&&ov.Visible&&ov.Mode==2;},3000,"maximized wait");
                    Must(f.WindowState==FormWindowState.Maximized&&f.Visible,"entering wait keeps maximized main");
                    int starts=fake.StartCalls,conn=en.Connection;
                    Call(f,"EnterFloat",0);Call(f,"EnterFloat",2);Call(f,"EnterFloat",1);Application.DoEvents();Pump(90);
                    Must(fake.StartCalls==starts&&en.Connection==conn&&ov.Mode==1&&ov.Visible&&f.WindowState==FormWindowState.Maximized,
                         "repeated waiting selections keep one timer and maximize");
                    Call(f,"Expand");Application.DoEvents();Pump(90);Call(f,"PaintStatus");
                    Must(f.Visible&&ov.Visible&&ov.Mode==0&&en.WaitingForWindow&&!Field<bool>(f,"floatWaiting")&&f.WindowState==FormWindowState.Maximized,
                         "expand returns main with pure timing and keeps maximized");
                    Call(f,"EnterFloat",2);
                    PumpUntil(delegate{return Field<bool>(f,"floatWaiting")&&ov.Mode==2&&ov.Visible;},2000,"reenter wait mode");
                    Application.DoEvents();Pump(60);
                    Must(fake.StartCalls==starts&&en.Connection==conn&&en.WaitingForWindow&&f.WindowState==FormWindowState.Maximized,
                         "re-selecting float reuses waiting timer");
                    Call(f,"Launch");
                    Must(Field<bool>(f,"reselectPending")&&!Field<bool>(f,"floatWaiting")&&!en.WaitingForWindow&&f.Visible&&f.WindowState==FormWindowState.Maximized,
                         "select window during wait cancels async and keeps maximized");
                    Must(!ov.Visible,"select window hides waiting overlay");
                    Call(f,"Launch");
                    Must(Field<bool>(f,"reselectPending")&&fake.StartCalls==starts&&en.Connection==conn,
                         "repeated select click while stopping does not launch twice");
                    SetField(f,"reselectPending",false);
                    PumpUntil(delegate{return !en.Running&&!en.Busy;},3000,"waiting stop after cancel");
                    Must(fake.StartCalls==starts,"cancelled waiting never starts a second timer");
                    Button(f,"退出费用尺").PerformClick();PumpUntil(delegate{return f.IsDisposed;},3000,"exit");
                }finally{fake.Release();CloseDashboard(f,en);}
            }
        });
    }

    [STAThread] static int Main(){
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        oldRoot=Engine.Root;
        try{Typeface.Init();}catch{}
        try{
            Case("MainFlow",MainFlow);
            Case("ReopenAndExpand",ReopenAndExpand);
            Case("MissingCore",MissingCore);
            Case("PendingTimeoutAndCancel",PendingTimeoutAndCancel);
            Case("StartFailureAndRetry",StartFailureAndRetry);
            Case("RapidSelection",RapidSelection);
            Case("CloseFromOverlayReopenModes",CloseFromOverlayReopenModes);
            Case("NormalTimerClosed",NormalTimerClosed);
            Case("StopDrainWaitsBeforeRelaunch",StopDrainWaitsBeforeRelaunch);
            Case("DisposeLateTimerClosed",DisposeLateTimerClosed);
            Case("WaitForWindowReopen",WaitForWindowReopen);
            Case("WaitCloseClearsPending",WaitCloseClearsPending);
            Case("WaitSwitchAndMaximize",WaitSwitchAndMaximize);
            Console.WriteLine("failures="+failures);
            return failures==0?0:1;
        }catch(Exception ex){Console.WriteLine(ex.ToString());return 1;}
        finally{Engine.Root=oldRoot;}
    }
}
