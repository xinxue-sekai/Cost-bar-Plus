using System;
using System.Diagnostics;
using System.Web.Script.Serialization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Drawing;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RulerPlus {
internal sealed class Target {
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int L,T,R,B; }
    delegate bool EnumProc(IntPtr hwnd,IntPtr value);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd,out Rect r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd,ref Point p);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out int pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr hwnd,EnumProc proc,IntPtr value);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
    public IntPtr Root;
    public Rectangle Area;
    public int Width,Height;
    static Rectangle Box(IntPtr h) {
        Rect r;var p=new Point();
        if(!GetClientRect(h,out r)||!ClientToScreen(h,ref p))return Rectangle.Empty;
        return new Rectangle(p.X,p.Y,r.R-r.L,r.B-r.T);
    }
    public static Target Resolve(Clock t,string type,long expected){
        IntPtr root=GetForegroundWindow();if(root==IntPtr.Zero)return null;
        int pid;GetWindowThreadProcessId(root,out pid);
        string name;
        try{using(var p=Process.GetProcessById(pid))name=p.ProcessName.ToLowerInvariant();}catch{return null;}
        bool pc=name=="arknights";
        bool mumu=Regex.IsMatch(name,@"^(mumunxdevice|mumuplayer|mumunxmain|mumuvmmheadless|nemuplayer|mumumultiplayer)$");
        bool other=Regex.IsMatch(name,@"^(dnplayer|ldplayer|ldvboxheadless|hd-player|nox|noxplayer|memu|memuheadless)$");
        if(!(pc||mumu||other))return null;
        if(type=="mumu"&&!mumu||type=="ldplayer"&&!other||(type=="window"||type=="windows")&&!pc)return null;
        if(pc&&expected!=0&&root.ToInt64()!=expected)return null;
        Rectangle client=Box(root),area=client;
        if(client.Width<480||client.Height<260)return null;
        double ratio=t.Width>0&&t.Height>0?(double)t.Width/t.Height:(double)client.Width/client.Height;
        if(ratio<1.2||ratio>4)ratio=(double)client.Width/client.Height;
        if(!pc){
            double best=0;
            EnumChildWindows(root,delegate(IntPtr wnd,IntPtr unused){
                if(!IsWindowVisible(wnd))return true;
                Rectangle b=Rectangle.Intersect(client,Box(wnd));
                if(b.Width<client.Width*.63||b.Height<client.Height*.63)return true;
                double diff=Math.Abs(b.Width/(double)b.Height/ratio-1);
                double score=b.Width*(double)b.Height/(client.Width*client.Height)-diff*5;
                if(diff<.035&&score>best){best=score;area=b;}
                return true;
            },IntPtr.Zero);
        }
        return new Target{Root=root,Area=area,Width=t.Width,Height=t.Height};
    }
    public PointF Map(Point p){return new PointF((float)(p.X-Area.X)*Width/Area.Width,(float)(p.Y-Area.Y)*Height/Area.Height);}
}
internal sealed class Engine {
    public static readonly Stopwatch Timer=Stopwatch.StartNew();
    public static long Now {get{return Timer.ElapsedMilliseconds;}}
    public static string Root=AppDomain.CurrentDomain.BaseDirectory;
    static string Setting {get{return Path.Combine(Root,"recording.enabled");}}
    public static bool Saved {get{try{return File.Exists(Setting)&&File.ReadAllText(Setting).Trim()=="1";}catch{return false;}}}
    public static void Persist(bool on){File.WriteAllText(Setting,on?"1":"0");}
    public volatile bool Quit,Active,Online;
    public volatile Clock Latest;
    public volatile string Visual="等待战斗",Fault="",LogState="等待连接",OcrError="";
    public int TimerClosed,TimerClosedConnection;
    public volatile int Generation;
    volatile TimerView timerUi=TimerView.Empty;
    volatile string timerCommandError="";
    public TimerView TimerUi{get{return timerUi;}}
    public string TimerCommandError{get{return timerCommandError;}}
    readonly ConcurrentQueue<TimerCommandItem> timerCommands=new ConcurrentQueue<TimerCommandItem>();
    int timerCommandCount;
    const int MaxTimerCommands=128;
    public readonly ConcurrentQueue<Notice> Messages=new ConcurrentQueue<Notice>();
    internal sealed class Notice {public string Kind,Result; public Entry Value; public int Generation,Epoch,Frames;}
    volatile bool menuWatch;
    int menuPress;
    readonly ConcurrentQueue<Gesture> menuClicks=new ConcurrentQueue<Gesture>();
    readonly ConcurrentQueue<Gesture> input=new ConcurrentQueue<Gesture>();
    volatile Target target;
    volatile bool recording;
    public bool Recording{get{return recording;}}
    int epoch;
    readonly AutoResetEvent wake=new AutoResetEvent(false), enable=new AutoResetEvent(false), controlWake=new AutoResetEvent(false);
    public int Epoch{get{return Volatile.Read(ref epoch);}}
    long activity,deckUntil,denseUntil;
    volatile bool deckHeld;
    volatile float deckX;
    int capture;long captureTime;
    public sealed class Snapshot {public string Photo,Error;public double Aspect;public int Gen;}
    public readonly ConcurrentQueue<Snapshot> Snapshots=new ConcurrentQueue<Snapshot>();
    public bool RequestMap(){
        if(!Active||!Online||!Usable(Latest)||Volatile.Read(ref capture)!=0)return false;
        Interlocked.Exchange(ref captureTime,Now);Interlocked.Exchange(ref capture,1);wake.Set();return true;
    }
    public volatile bool KeepMap=true;
    volatile bool hold;
    string type="";long expected;
    // Injectable timer core. Tests set Core before Launch; otherwise the
    // single timer worker lazily creates NativeTimerCore on its own thread.
    volatile ITimerCore core;
    readonly ManualResetEvent workerDone=new ManualResetEvent(false);
    volatile bool timerRunning,draining,stopTimer,waitingForWindow;
    int linkId;
    internal int[] WindowRetryDelays=new[]{2000,4000,8000};
    internal Func<List<GameWindow>> WindowScan=GameWindow.Scan;
    readonly object launchGate=new object();
    public int Connection{get{return Volatile.Read(ref linkId);}}
    public bool Draining{get{return draining;}}
    public bool WaitingForWindow{get{return waitingForWindow&&timerUi!=null&&timerUi.mode=="WaitingForWindow";}}
    public bool Running{get{return timerRunning;}}
    public bool Busy{get{return timerRunning;}}
    public ITimerCore Core{
        get{return core;}
        set{lock(launchGate){if(timerRunning)throw new InvalidOperationException("计时器运行中不能替换核心");core=value;}}
    }
    // Wait briefly for the single timer worker to finish native shutdown.
    public bool WaitTimer(int ms){if(!timerRunning)return true;return workerDone.WaitOne(Math.Max(0,ms));}
    void ThreadFor(ThreadStart work){new Thread(work){IsBackground=true}.Start();}
    public void Start(){ThreadFor(Sample);ThreadFor(Recognize);}
    public void Change(bool on){
        if(recording==on)return;
        recording=false;Interlocked.Increment(ref epoch);
        ResetInput();
        Notice discard;while(Messages.TryDequeue(out discard)){}
        recording=on;Visual=on?"等待游戏操作":"记录已关";
        wake.Set();enable.Set();
    }
    // Stop only the current timer connection; a later Launch() may reopen it.
    // Mark the retiring instance immediately so it cannot be reused or fed
    // commands while the worker drains into native Stop.
    public void StopTimer(){draining=true;waitingForWindow=false;Online=false;Active=false;stopTimer=true;wake.Set();enable.Set();}
    public void Stop(){Quit=true;draining=true;waitingForWindow=false;Online=false;Active=false;stopTimer=true;Change(false);wake.Set();enable.Set();}
    void ResetInput(){
        menuWatch=false;Interlocked.Exchange(ref menuPress,0);
        Gesture tap;while(menuClicks.TryDequeue(out tap)){}
        Interlocked.Increment(ref serial);target=null;hold=deckHeld=false;Interlocked.Exchange(ref activity,0);Interlocked.Exchange(ref deckUntil,0);
        Interlocked.Exchange(ref denseUntil,0);samples.Clear();
        Gesture stale;while(input.TryDequeue(out stale)){}
    }
    public bool Launch(bool waitForWindow=false){
        lock(launchGate){
            if(Quit||timerRunning)return false;
            int id=Interlocked.Increment(ref linkId);
            Interlocked.Exchange(ref TimerClosed,0);
            Fault="";Online=false;Active=false;draining=false;stopTimer=false;waitingForWindow=false;Latest=null;
            timerUi=TimerView.Empty;timerCommandError="";
            TimerCommandItem discard;while(timerCommands.TryDequeue(out discard)){}
            Interlocked.Exchange(ref timerCommandCount,0);
            ResetInput();
            workerDone.Reset();
            timerRunning=true;
            ThreadFor(delegate{TimerWorker(id,waitForWindow);});
            return true;
        }
    }
    // Builds an API command from key/value pairs (e.g. "frames",75) and
    // queues it for the single timer worker. Validation errors are reported
    // immediately; native command errors land in TimerCommandError.
    public bool TimerCommand(string type,params object[] pairs){
        string error;
        byte[] json=TimerCommands.Build(type,pairs,out error);
        if(json==null){timerCommandError=error??"命令无效";return false;}
        if(Quit||draining||!timerRunning||waitingForWindow){timerCommandError=waitingForWindow?"等待游戏窗口":"计时器未运行";return false;}
        if(Interlocked.Increment(ref timerCommandCount)>MaxTimerCommands){
            Interlocked.Decrement(ref timerCommandCount);
            timerCommandError="命令队列已满";return false;
        }
        timerCommands.Enqueue(new TimerCommandItem{Json=json});
        timerCommandError="";
        controlWake.Set();
        return true;
    }
    // Owned by the single timer worker: reusable pixel/header/status buffers
    // plus independent fast status refresh (20 ms) and command dispatch.
    sealed class LocalTimer {
        public ITimerCore Call;
        public readonly byte[] Pixels=new byte[2560*720*4];
        public readonly int[] Header=new int[12];
        readonly byte[] statusBuf=new byte[32768];
        readonly TimerStatusParser parser=new TimerStatusParser();
        readonly WaitHandle[] handles;
        long nextStatus;
        const int StatusIntervalMs=20;
        public LocalTimer(Engine e){handles=new WaitHandle[]{e.wake,e.controlWake};}
        public void Pump(Engine e){
            TimerCommandItem item;
            while(e.timerCommands.TryDequeue(out item)){
                Interlocked.Decrement(ref e.timerCommandCount);
                try{
                    int rc=Call.Command(item.Json,item.Json.Length);
                    if(rc<0)e.timerCommandError="命令执行失败（错误码 "+rc+"）";
                }catch(Exception ex){e.timerCommandError="命令执行失败 · "+ex.Message;}
            }
            long now=Engine.Now;
            if(now<nextStatus)return;
            nextStatus=now+StatusIntervalMs;
            try{
                int rc=Call.Status(statusBuf,statusBuf.Length);
                if(rc>0&&rc<=statusBuf.Length){
                    TimerView view=parser.Parse(statusBuf,rc);
                    if(view!=null)e.timerUi=view;
                }
            }catch{}
        }
        // Fast status/command pumping happens here without changing the
        // original frame request cadence; an external wake still returns early.
        public void Wait(Engine e,int ms){
            long deadline=Engine.Now+Math.Max(1,ms);
            while(true){
                Pump(e);
                if(e.Quit||e.stopTimer)return;
                long now=Engine.Now;
                if(now>=deadline)return;
                long left=deadline-now;
                long due=nextStatus-now;
                int wait=(int)Math.Min(left,due>0?due:1);
                if(wait<1)wait=1;
                int signal=WaitHandle.WaitAny(handles,wait);
                if(signal==0)return;
            }
        }
    }
    static readonly string WaitingMessage="等待游戏窗口，打开或还原游戏后会自动连接；可展开重新选择";
    static TimerView WaitingView(){return new TimerView{mode="WaitingForWindow",message=WaitingMessage,time="00:00:00",frame="--",total="/--",displayMode="0_to_n-1",resetKind="Manual",lap=null,undo=false,blocked=false,cycle=0,scale=100,progress=0f,resetPulse=0,profiles=new TimerProfile[0]};}
    void EnterWaitingForWindow(){
        Online=false;Active=false;Latest=null;Fault="";LogState="等待游戏窗口";
        TimerCommandItem discard;while(timerCommands.TryDequeue(out discard)){}
        Interlocked.Exchange(ref timerCommandCount,0);
        timerUi=WaitingView();waitingForWindow=true;
    }
    int WaitingDelay(int attempt){
        int[] delays=WindowRetryDelays;if(delays==null||delays.Length==0)delays=new[]{2000,4000,8000};
        int ms=delays[Math.Min(Math.Max(0,attempt),delays.Length-1)];return ms<1?1:ms;
    }
    bool HasAvailableGameWindow(){
        try{
            Func<List<GameWindow>> scan=WindowScan;List<GameWindow> windows=scan!=null?scan():GameWindow.Scan();
            if(windows==null)return false;
            foreach(var w in windows){if(w==null||!w.Exists||w.Minimized)continue;if(w.Game=="window")return true;}
        }catch{return true;}
        return false;
    }
    bool WaitCancellable(int ms){
        long deadline=Now+Math.Max(0,ms);
        while(true){
            if(Quit||stopTimer)return false;long left=deadline-Now;if(left<=0)return true;
            int wait=(int)Math.Min(left,1000);if(wake.WaitOne(wait))continue;
        }
    }
    void TimerWorker(int id,bool allowWait){
        ITimerCore call=null;
        var s=new LocalTimer(this);
        bool started=false;
        try{
            try{
                call=core;
                if(call==null){call=new NativeTimerCore();core=call;}
            }catch(Exception ex){Fault=TimerText.Clamp("计时核心不可用 · "+ex.Message,240);return;}
            s.Call=call;
            var err=new byte[1024];
            bool waitingNow=false;int attempt=0;
            while(true){
                if(Quit||stopTimer)return;
                if(waitingNow&&!HasAvailableGameWindow()){
                    if(!WaitCancellable(WaitingDelay(attempt++)))return;
                    continue;
                }
                int rc;
                try{rc=call.Start(err,err.Length);}
                catch(Exception ex){Fault=TimerText.Clamp("计时核心启动失败 · "+ex.Message,240);return;}
                if(rc==-5&&allowWait){
                    if(Quit||stopTimer)return;
                    if(!waitingNow){waitingNow=true;EnterWaitingForWindow();}
                    if(!WaitCancellable(WaitingDelay(attempt++)))return;
                    continue;
                }
                if(rc<0){
                    string detail=TimerText.Nul(err);
                    Fault=TimerText.Clamp(detail==""?"计时核心启动失败（错误码 "+rc+"）":detail,240);
                    return;
                }
                started=true;break;
            }
            timerUi=TimerView.Empty;LogState="等待连接";waitingForWindow=false;Online=true;
            RunLocal(s);
        }catch(Exception ex){
            if(!Quit&&!stopTimer)Fault=TimerText.Clamp("计时核心中断 · "+ex.Message,240);
        }finally{
            bool current=Volatile.Read(ref linkId)==id;
            if(current){
                draining=true;
                Online=false;Active=false;Latest=null;timerUi=TimerView.Empty;
                waitingForWindow=false;
                ResetInput();
            }
            if(call!=null&&started){try{call.Stop();}catch{}}
            if(current&&!Quit){
                Interlocked.Exchange(ref TimerClosedConnection,id);
                Interlocked.Exchange(ref TimerClosed,1);
            }
            workerDone.Set();
            timerRunning=false;
        }
    }
    void Config(){
        expected=0;type="";
        try {
            var c=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(Path.Combine(Root,"config.json")));
            if(c.ContainsKey("type"))type=Convert.ToString(c["type"]);
            if(c.ContainsKey("window_handle"))expected=Convert.ToInt64(c["window_handle"]);
        }catch{}
    }
    // Keep polling scoped to the chosen game. A high-resolution wait avoids
    // the 15.6 ms sleep quantum on machines with coarse system timers.
    sealed class PollDelay:IDisposable {
        [DllImport("kernel32.dll",EntryPoint="CreateWaitableTimerExW")] static extern IntPtr Create(IntPtr attrs,IntPtr name,uint flags,uint access);
        [DllImport("kernel32.dll")] static extern bool SetWaitableTimer(IntPtr timer,ref long due,int period,IntPtr fn,IntPtr arg,bool resume);
        [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle,uint ms);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        IntPtr handle;
        public PollDelay(){try{handle=Create(IntPtr.Zero,IntPtr.Zero,2,0x100002);}catch(EntryPointNotFoundException){}}
        public void Wait(){
            long due=-30000;
            if(handle==IntPtr.Zero||!SetWaitableTimer(handle,ref due,0,IntPtr.Zero,IntPtr.Zero,false))Thread.Sleep(3);
            else WaitForSingleObject(handle,18);
        }
        public void Dispose(){if(handle!=IntPtr.Zero)CloseHandle(handle);}
    }
    void Sample(){
        bool down=false,cancelling=false;Gesture g=null;int seen=-1;
        using(var delay=new PollDelay())while(!Quit){
            var w=target;int context=Volatile.Read(ref serial);
            if(!recording||(!Active&&!menuWatch)||w==null||Target.GetForegroundWindow()!=w.Root){
                g=null;deckHeld=hold=down=false;enable.WaitOne(recording&&(Active||menuWatch)?25:500);continue;
            }
            if(seen!=context){seen=context;g=null;deckHeld=hold=down=false;}
            bool pressed=(Target.GetAsyncKeyState(1)&0x8000)!=0;
            // Cancellation is used only as a veto. Neither key nor pointer is saved.
            bool abort=(Target.GetAsyncKeyState(2)&0x8000)!=0||(Target.GetAsyncKeyState(27)&0x8000)!=0;
            if(abort&&!cancelling){
                g=null;hold=deckHeld=false;Interlocked.Exchange(ref deckUntil,0);
                input.Enqueue(new Gesture{Cancel=true,Begin=Now,End=Now,Context=context});
                Interlocked.Exchange(ref activity,Now+440);wake.Set();
            }
            cancelling=abort;
            if(abort){down=pressed;delay.Wait();continue;}
            if(down!=pressed){
                Point p;
                if(Target.GetCursorPos(out p)&&recording&&context==Volatile.Read(ref serial)){
                    if(pressed){
                        g=w.Area.Contains(p)?new Gesture{Begin=Now,Down=w.Map(p),Context=context}:null;
                        if(g!=null&&menuWatch)Interlocked.Exchange(ref menuPress,1);
                    }
                    else if(g!=null&&w.Area.Contains(p)){
                        g.End=Now;g.Up=w.Map(p);g.Time=Latest;
                        if(g.Time!=null&&g.End-g.Time.Seen<500){
                            if(menuWatch&&g.Length<w.Height*.055&&g.End-g.Begin<1800)menuClicks.Enqueue(g);
                            if(Active)input.Enqueue(g);
                        }
                        g=null;
                    }
                    if(deckHeld&&!pressed){
                        Interlocked.Exchange(ref deckUntil,Now+645);
                        Interlocked.Exchange(ref denseUntil,Now+185);
                    }
                    hold=pressed&&g!=null;
                    deckHeld=hold&&g.Down.Y>=w.Height*.805;
                    if(deckHeld){
                        deckX=g.Down.X;
                        Interlocked.Exchange(ref denseUntil,g.Begin+150);
                        input.Enqueue(new Gesture{Press=true,Context=context,Down=g.Down,End=g.Begin,Begin=g.Begin});
                    }
                    Interlocked.Exchange(ref activity,Now+950);wake.Set();
                }
                down=pressed;
            }
            delay.Wait();
        }
    }
    public static bool Usable(Clock t){return t!=null&&Now-t.Seen<800&&t.Width>0&&t.Height>0;}
    volatile Rec rec;
    int init;
    void Prepare(){
        if(Interlocked.Exchange(ref init,1)!=0)return;
        ThreadFor(delegate{
            try{rec=new Rec(Path.Combine(Root,"maa_resource"));}
            catch(Exception x){OcrError="识字不可用 · "+x.Message;}
        });
    }
    // Queue small panel crops and ordered gestures only. OCR must never
    // block the clock/pixel channel or hold an entire game screenshot.
    internal sealed class Sampled {
        public int Context,Epoch,Generation,Phase;
        public long At;
        public Observation Panel;
        public SlotSample Stamp;
        public bool Held;
        public List<Gesture> Clicks;
    }
    int serial;
    // OCR can lag behind a burst. Drop redundant pictures before input
    // boundaries. Never attach an old press to the tail of the queue.
    internal sealed class SampleBuffer {
        const int Limit=24;
        readonly List<Sampled> queue=new List<Sampled>(Limit);
        public int Count{get{lock(queue)return queue.Count;}}
        public void Clear(){lock(queue)queue.Clear();}
        static bool Similar(Sampled x,Sampled y){
            if(x.Context!=y.Context||x.Phase!=y.Phase||x.Held!=y.Held||
               (x.Panel==null)!=(y.Panel==null)||(x.Stamp==null)!=(y.Stamp==null))return false;
            if(x.Panel!=null&&(x.Panel.Selected!=y.Panel.Selected||x.Panel.Facing!=y.Panel.Facing||
                x.Panel.Token!=y.Panel.Token||x.Panel.Center.IsEmpty!=y.Panel.Center.IsEmpty))return false;
            return x.Stamp==null||x.Stamp.SlotIndex==y.Stamp.SlotIndex&&x.Stamp.RaisedSlot==y.Stamp.RaisedSlot&&
                x.Stamp.Cooling==y.Stamp.Cooling;
        }
        public void Add(Sampled item){
            lock(queue){
                if(queue.Count==Limit){
                    int first=-1,remove=-1;
                    for(int i=0;i<Limit;i++){
                        var q=queue[i];
                        if(q.Clicks!=null)continue;
                        if(first<0)first=i;
                        if(i>0&&i<Limit-1&&Similar(queue[i-1],q)&&Similar(q,queue[i+1])){
                            remove=i;break;
                        }
                    }
                    if(remove<0)remove=first;
                    if(remove<0){
                        remove=0;
                        if(queue[0].Context==queue[1].Context)queue[1].Clicks.InsertRange(0,queue[0].Clicks);
                    }
                    queue.RemoveAt(remove);
                }
                queue.Add(item);Monitor.Pulse(queue);
            }
        }
        public bool TryTake(out Sampled item,int timeout){
            lock(queue){
                if(queue.Count==0&&timeout>0)Monitor.Wait(queue,timeout);
                if(queue.Count==0){item=null;return false;}
                item=queue[0];queue.RemoveAt(0);return true;
            }
        }
    }
    readonly SampleBuffer samples=new SampleBuffer();
    int inputContext=-1;bool sampledDown;
    void Submit(Observation panel,long at,int version,int context){QueueFrame(panel,at,version,context,0);}
    void QueueFrame(Observation panel,long at,int version,int context,int phase,SlotSample stamp=null){
        if(!recording||version!=Epoch||context!=Volatile.Read(ref serial))return;
        var item=new Sampled{At=at,Panel=panel,Stamp=stamp,Held=hold,Phase=phase,Epoch=version,Generation=Generation,Context=context};
        if(inputContext!=context){sampledDown=false;inputContext=context;}
        Gesture g;
        while(input.TryPeek(out g)&&g.End<=at+4){
            if(input.TryDequeue(out g)&&g.Context==context){
                if(item.Clicks==null)item.Clicks=new List<Gesture>();
                item.Clicks.Add(g);
                sampledDown=g.Press;
            }
        }
        // Use the down/up state at the capture timestamp for a deck drag,
        // rather than the state of a second press that may already be in flight.
        item.Held=sampledDown||hold&&!deckHeld;
        samples.Add(item);
    }
    bool Current(Sampled m){
        return !Quit&&recording&&m.Epoch==Epoch&&m.Generation==Generation&&m.Context==Volatile.Read(ref serial);
    }
    // Low buttons overlap the card row. Hold a matching down event until the
    // tap ends or the first card/drag evidence arrives. In the latter case
    // restore the original down time and let deployment consume the gesture.
    static void RouteLowButton(Sampled m,Tracker tracker,ref Gesture pending){
        var o=m.Panel;
        bool card=o!=null&&!o.Selected&&(o.Green&&!m.Held||o.Facing||o.Token||o.MapOnly)||
            m.Stamp!=null&&m.Stamp.SlotIndex>=0&&m.Stamp.SlotIndex==m.Stamp.RaisedSlot;
        var actions=m.Clicks;
        if(pending==null&&!card&&actions!=null&&actions.Count>0&&
           actions[0].Press&&tracker.LowButton(actions[0])){
            pending=actions[0];actions.RemoveAt(0);
        }
        if(pending==null)return;
        var up=actions!=null&&actions.Count>0?actions[0]:null;
        if(up==null&&!card&&m.At-pending.Begin<=1400)return;
        if(card||up==null||!up.Cancel&&(up.Press||up.Time==null||up.Begin!=pending.Begin||
           up.Down!=pending.Down||up.Length>=32*Math.Min(up.Time.Width/1031.0,up.Time.Height/580.0))){
            if(actions==null)m.Clicks=actions=new List<Gesture>();
            actions.Insert(0,pending);
        }
        pending=null;
    }
    void Recognize(){
        Sampled m=null;
        Gesture pendingButton=null;
        int context=-1,readCount=0;
        long read=0,labels=0;
        string name="";float confidence=0;
        bool stop=false,charged=false,ready=false,readyText=false,chargeText=false;
        Observation prev=null;
        Action<Entry> emit=delegate(Entry e){
            if(Current(m))Messages.Enqueue(new Notice{Kind="add",Generation=m.Generation,Epoch=m.Epoch,Value=e});
        };
        var tracker=new Tracker(emit);
        var placement=new Deployment(emit);
        while(!Quit){
            if(!samples.TryTake(out m,300)||!Current(m))continue;
            try{
                if(m.Context!=context){tracker.Reset();placement.Reset();context=m.Context;prev=null;pendingButton=null;}
                var o=m.Panel;
                long now=m.At;
                if(!placement.Active)RouteLowButton(m,tracker,ref pendingButton);
                // Deck-mode frames skip control detection while the button
                // is down. Do not let that temporary gap close its panel.
                if(pendingButton!=null&&(o==null||!o.Selected))continue;
                bool wasPlacing=placement.Active;
                int first=m.Clicks==null?-1:m.Clicks.FindIndex(g=>g.Press);
                if(first>=0){
                    // A release and the next card press can be part of one
                    // capture. Close the old panel only after that release.
                    if(!placement.Active)for(int i=0;i<first;i++)tracker.Mouse(m.Clicks[i]);
                    tracker.Close(m.Clicks[first].Begin);tracker.Reset();prev=null;
                }
                if(placement.Feed(now,o,m.Stamp,m.Phase,m.Held,m.Clicks,rec)){
                    if(Current(m))Visual=placement.Active?(placement.Name==""?"正在确认放置":placement.Name+" · 放置中"):"等待操作";
                    prev=null;tracker.Reset();continue;
                }
                bool moved=prev!=null&&o!=null&&prev.Selected&&o.Selected&&
                    (Math.Abs(prev.Retreat.X-o.Retreat.X)>44*o.S||Math.Abs(prev.Retreat.Y-o.Retreat.Y)>44*o.S);
                if(prev==null||o==null||moved||o.Selected!=prev.Selected){
                    read=labels=0;readCount=0;name="";confidence=0;stop=charged=readyText=chargeText=false;
                }
                if(m.Clicks!=null)for(int i=first+1;i<m.Clicks.Count;i++){
                    var g=m.Clicks[i];
                    // A deck tap that did not become a drag belongs to the
                    // deck, even when a STOP panel appears in the same frame.
                    if(g.Press||(wasPlacing||first>=0)&&g.Time!=null&&g.Time.Height>0&&g.Down.Y>=g.Time.Height*.805)continue;
                    tracker.Mouse(g);
                }
                if(o!=null){
                    var reader=rec;
                    if(o.Name!=null&&reader!=null&&now>=read){
                        float score;string next=reader.Name(o,out score);
                        if(o.MapOnly&&(score<.92f||!Regex.IsMatch(next,@"^[\u3400-\u9fff·]{2,10}$")||
                            Regex.IsMatch(next,"攻击|防御|法术|阻挡|范围|技能|特性|天赋|部署|再部署|生命|自动|手动|演习|暂停|费用")))next="";
                        if(o.MapOnly&&next!="")o.ReadLabel=true;
                        if(next!=name&&next!=""){labels=0;stop=charged=readyText=chargeText=false;readCount=0;}
                        if(next!=""){name=next;confidence=score;}
                        read=now+(++readCount<3?100:name==""?260:780);
                    }
                    if(!Current(m))continue;
                    if(o.StopMarker){
                        // A fresh visual switch supersedes all cached text, including READY.
                        o.Stop=true;o.Ready=o.ReadyText=false;
                        labels=0;ready=charged=stop=readyText=chargeText=false;
                    }else if(o.Button.X>0&&reader!=null){
                        if(now>=labels||o.Ready!=ready){
                            ready=o.Ready;reader.Labels(o);stop=o.Stop;charged=o.Charge;
                            readyText=o.ReadyText;chargeText=o.ChargeText;labels=now+(o.Stop?150:o.Ready?560:215);
                        }else{
                            o.Stop|=stop&&!o.Ready;o.Charge|=charged;
                            o.ReadyText|=readyText;o.ChargeText|=chargeText;o.Ready|=readyText;
                        }
                    }else{labels=0;stop=charged=readyText=chargeText=false;}
                }
                if(!Current(m))continue;
                prev=o;tracker.See(now,o,name,confidence,m.Held,m.Phase);
                Visual=o==null?"等待操作":tracker.Current+" · "+(o.Stop?"关技能":o.Ready?"技能就绪":o.Selected?"场上干员":o.Facing?"选择朝向":"干员面板");
            }catch(Exception ex){tracker.Reset();placement.Reset();prev=null;pendingButton=null;OcrError="识别异常 · "+ex.Message;}
        }
    }
    void RunLocal(LocalTimer s){
        int seen=-1,session=-1,started=-1;
        var battle=new BattleWatch();
        var pix=new Pixels();
        var fields=s.Header;
        byte req;
        long resolve=0,panel=0,priorAt=0,nextDrag=0,nextPreview=0;
        Action reset=delegate{ResetInput();pix.CardPitch=0;resolve=panel=priorAt=nextDrag=nextPreview=0;};
        Action<string,int> finish=delegate(string reason,int epoch){
            if(recording&&Epoch==epoch&&started==Generation&&battle.Seal(reason,Now)){
                reset();
                Messages.Enqueue(new Notice{Kind="finish",Result=reason,Frames=battle.Frames,Generation=Generation,Epoch=epoch});
            }
        };
        while(!Quit&&!stopTimer){
            s.Pump(this);
            if(Quit||stopTimer)break;
            long now=Now;int version=Epoch;
            if(seen!=version){reset();battle.ClearMenu();seen=version;}
            bool on=recording;
            var currentTarget=target;
            bool focus=on&&currentTarget!=null&&currentTarget.Root==Target.GetForegroundWindow();
            bool front=Active&&focus;
            long until=Interlocked.Read(ref activity);
            bool recent=hold||now<until;
            bool burst=front&&(hold||now<until-570||now<Interlocked.Read(ref deckUntil));
            int context=Volatile.Read(ref serial);
            bool want=front&&(recent||now<panel);
            bool deck=burst&&(deckHeld||now<Interlocked.Read(ref deckUntil));
            // Around mouse-down/up retain each new frame even without HP.
            // Outside those short windows go back to rate-limited probes.
            bool dense=deck&&now<Interlocked.Read(ref denseUntil);
            bool drag=deck&&(dense||now>=nextDrag);
            bool snapshot=Volatile.Read(ref capture)!=0;
            bool press=Interlocked.Exchange(ref menuPress,0)!=0;
            bool inspect=!snapshot&&on&&!deck&&battle.NeedFrame(now,press);
            req=(byte)(snapshot?'S':!on?'C':inspect?'E':drag?'D':burst?'M':want?'P':'R');
            int rc=s.Call.Poll(req,fields,s.Pixels,s.Pixels.Length);
            if(Quit||stopTimer)break;
            if(rc==1)break;
            if(rc<0){Fault="计时核心轮询失败（错误码 "+rc+"）";break;}
            int width=fields[4],height=fields[5],len=fields[11];
            // A request between captured frames returns -1. Counting it as a
            // card sample can starve the short post-drop confirmation window.
            if(drag&&!snapshot&&len>0)nextDrag=now+(dense?23:deckHeld?48:39);
            if(fields[0]!=0x33524341||width<0||height<0||width>2560||height>720||len< -1||len>s.Pixels.Length||
                (len>0&&(!want&&!snapshot&&!inspect||len!=width*height*4)))throw new InvalidDataException("计时画面无效");
            // Read menu clicks against the frame BEFORE the release. A long
            // press can request another reference while the button is down.
            Gesture released;
            bool freshClick=inspect&&len>0&&press&&(!battle.ValidShot(now)||!menuClicks.TryPeek(out released)||released.End>=now);
            if(!freshClick)ReadMenuClicks(battle,context,version,now);
            if(len>0&&inspect){
                var screen=battle.Screen;screen.W=width;screen.H=height;screen.Stride=width*4;
                if(screen.Data==null||screen.Data.Length!=len)screen.Data=new byte[len];
                Buffer.BlockCopy(s.Pixels,0,screen.Data,0,len);
                if(freshClick){
                    battle.Received(now);
                    ReadMenuClicks(battle,context,version,now);
                }
            }else if(len>0){
                pix.W=width;pix.H=height;pix.Stride=width*4;
                if(pix.Data==null||pix.Data.Length!=len)pix.Data=new byte[len];
                Buffer.BlockCopy(s.Pixels,0,pix.Data,0,len);
            }
            if(Quit||stopTimer)break;
            bool fresh=fields[9]!=0,active=fields[8]!=0&&fresh;
            var t=new Clock{Elapsed=fields[1],Logical=fields[2],Total=fields[3],Width=width,Height=height,
                Seen=Now,Running=active,State=active?"battle":"idle"};
            Latest=fresh?t:null;Online=true;
            int hints=fields[10]&496;
            bool enabled=recording&&on&&Epoch==version;
            if(enabled)Prepare();
            if(fresh&&enabled&&battle.Watching){
                if(inspect&&len>0){
                    battle.Received(now);
                    if((hints&(BattleWatch.Outside|BattleWatch.Banner))!=0&&(hints&BattleWatch.Black)==0&&battle.ScanText(now)&&rec!=null){
                        try{
                            string result=ResultVision.Read(battle.Screen,rec);
                            if(result!=null)finish(result,version);
                        }catch(Exception ex){OcrError="结算文字识别失败 · "+ex.Message;}
                    }
                }
                string outcome=battle.Transition(hints,now,(fields[10]>>10)&65535);
                if(outcome!=null)finish(outcome,version);
            }
            bool boundary=active&&session!=fields[7];
            if(boundary){
                if(session!=-1&&enabled)finish(battle.Intent??"next",version);
                battle.Begin();
            }
            bool resume=fresh&&battle.Observe(hints,t.Elapsed,now,enabled);
            if(boundary||resume){
                if(resume){battle.Begin();battle.Observe(hints,t.Elapsed,now,enabled);}
                reset();session=fields[7];Generation++;Config();
            }
            bool monitor=enabled&&fresh&&battle.Watching&&!battle.Finished;
            if(!active&&Active&&!monitor)reset();
            if(menuWatch!=monitor){menuWatch=monitor;enable.Set();}
            active=active&&!battle.Finished;
            Active=active;LogState=!fresh?"等待游戏画面":active?"战斗中":"等待战斗";
            if(snapshot){
                if(active&&len>0&&(fields[10]&14)==8){
                    var image=new MapFrame(pix,true);int gen=Generation;
                    Interlocked.Exchange(ref capture,0);
                    ThreadFor(delegate{
                        try{Snapshots.Enqueue(new Snapshot{Photo=image.Encode(),Aspect=image.Aspect,Gen=gen});}
                        catch(Exception ex){Snapshots.Enqueue(new Snapshot{Error=ex.Message});}
                    });
                }else if(!active||Now-Interlocked.Read(ref captureTime)>1800){
                    Interlocked.Exchange(ref capture,0);
                    Snapshots.Enqueue(new Snapshot{Error="没有获取到战场。请暂停游戏、收起干员面板后重试。"});
                }else s.Wait(this,42);
                continue;
            }
            if(!recording||!on||version!=Epoch||(!active&&!monitor)||!Usable(t)){
                Visual=recording?"等待战斗":"记录已关";
                s.Wait(this,active?44:recording?62:140);continue;
            }
            if(started!=Generation&&battle.Present){started=Generation;Messages.Enqueue(new Notice{Kind="start",Generation=Generation,Epoch=version});}
            try{
                if(now>=resolve||(target!=null&&!focus)){
                    var w=Target.Resolve(t,type,expected);
                    if(currentTarget!=null&&(w==null||w.Root!=currentTarget.Root||w.Area!=currentTarget.Area||width!=currentTarget.Width||height!=currentTarget.Height)){
                        reset();len=-1;
                    }
                    bool entering=target==null&&w!=null;
                    if(!recording||version!=Epoch)continue;
                    target=w;resolve=now+(w==null?80:650);
                    if(entering)enable.Set();
                }
                var win=target;
                if(inspect||!active){s.Wait(this,25);continue;}
                if(win==null){Visual="请将游戏切到前台";s.Wait(this,42);continue;}
                if(len>=0&&Target.GetForegroundWindow()==win.Root){
                    Point pos;var cursor=Target.GetCursorPos(out pos)&&win.Area.Contains(pos)?win.Map(pos):PointF.Empty;
                    bool dragging=deck&&((fields[10]&14)!=8||deckHeld);
                    var o=len==0?null:pix.Find(false,cursor,dragging);
                    if(o==null&&drag&&len>0&&dragging)o=pix.ToolSurface();
                    var stamp=deck&&len>0?SlotSample.Read(pix,deckX,o):null;
                    if(o!=null&&(fields[10]&14)==2&&!o.Selected&&!o.Facing&&!o.Token&&!o.Green){
                        pix.AimGeometry(o);o.Facing=!o.Center.IsEmpty;
                    }
                    if(o!=null){
                        panel=now+330;
                        if(KeepMap&&!o.Selected&&!o.Ready&&(deck||o.Facing||o.Green)&&now>=nextPreview){
                            o.Map=new MapFrame(pix);nextPreview=now+82;
                        }
                    }
                    long at=Math.Max(priorAt,now-(burst?Math.Min(115,Math.Max(0,fields[6])):0));
                    priorAt=at;
                    QueueFrame(o,at,version,context,fields[10]&14,stamp);
                }else if(!want)Visual="等待操作";
                Fault="";
            }catch(Exception x){Fault="画面识别暂停 · "+x.Message;reset();s.Wait(this,400);}
            int interval=burst?(fields[6]>14?1:dense?9:12):want?(recent?31:100):50;
            s.Wait(this,Math.Max(1,interval-(int)(Now-now)));
        }
    }
    void ReadMenuClicks(BattleWatch battle,int context,int version,long now){
        Gesture tap;
        while(menuClicks.TryDequeue(out tap)){
            if(tap.Context!=context||version!=Epoch||!recording||!battle.ValidShot(now)||rec==null)continue;
            try{battle.Click(ResultVision.Menu(battle.Screen,rec,tap.Up),tap.End);}
            catch(Exception ex){OcrError="结算菜单识别失败 · "+ex.Message;}
        }
    }
}
}
