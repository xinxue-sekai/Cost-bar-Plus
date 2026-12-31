using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using RulerPlus;

// Isolated tests for the injectable timer layer. They replace Engine.Core with
// a lightweight fake before Launch and never touch the real DLL, game or disk.
class TimerCoreTests {
    static void Must(bool ok,string msg){if(!ok)throw new Exception("FAIL "+msg);Console.WriteLine("PASS "+msg);}
    static bool WaitUntil(Func<bool> done,int timeoutMs){
        long start=Engine.Now;
        while(!done()){
            if(Engine.Now-start>timeoutMs)return false;
            Thread.Sleep(5);
        }
        return true;
    }
    static List<GameWindow> Windows(bool available){
        var list=new List<GameWindow>();
        if(available)list.Add(new GameWindow{Handle=(IntPtr)777,Game="window",Title="明日方舟",Minimized=false});
        else list.Add(new GameWindow{Game="window"});
        return list;
    }
    static List<GameWindow> WindowsNoPc(){
        var list=new List<GameWindow>();
        list.Add(new GameWindow{Handle=(IntPtr)888,Game="mumu",Title="MuMu模拟器",Minimized=false});
        list.Add(new GameWindow{Handle=(IntPtr)889,Game="window",Title="明日方舟",Minimized=true});
        list.Add(new GameWindow{Game="window"});
        return list;
    }
    sealed class FakeCore : ITimerCore {
        public readonly object Gate=new object();
        public int StartCalls,StopCalls,StatusCalls,PollCount;
        public int StartResult,PollResult,CommandResult;
        public string StartError="";
        public string StatusJson="";
        public bool BlockStop;
        public readonly ManualResetEvent StopEntered=new ManualResetEvent(false);
        public readonly ManualResetEvent StopGate=new ManualResetEvent(false);
        public readonly List<byte> Requests=new List<byte>();
        public readonly List<string> Commands=new List<string>();
        public readonly Queue<int> StartSequence=new Queue<int>();
        public int StatusCount(){lock(Gate)return StatusCalls;}
        public int Start(byte[] error,int cap){
            lock(Gate){
                StartCalls++;
                int result=StartSequence.Count>0?StartSequence.Dequeue():StartResult;
                if(result<0){
                    byte[] text=Encoding.UTF8.GetBytes(StartError);
                    int n=Math.Min(text.Length,Math.Max(0,cap-1));
                    if(n>0&&error!=null)Array.Copy(text,0,error,0,n);
                    if(error!=null&&cap>0)error[n]=0;
                }
                return result;
            }
        }
        public int Stop(){
            StopEntered.Set();
            if(BlockStop)StopGate.WaitOne(2000);
            lock(Gate)StopCalls++;
            return 0;
        }
        public int Poll(byte req,int[] header,byte[] pixels,int cap){
            lock(Gate){
                PollCount++;Requests.Add(req);
                if(PollResult!=0)return PollResult;
                for(int i=0;i<header.Length;i++)header[i]=0;
                header[0]=0x33524341;
                header[1]=123;header[2]=45;header[3]=90;
                header[4]=0;header[5]=0;header[7]=1;
                header[8]=1;header[9]=1;header[11]=-1;
                return 0;
            }
        }
        public int Status(byte[] buf,int cap){
            lock(Gate){
                StatusCalls++;
                if(StatusJson==null||StatusJson.Length==0)return -1;
                byte[] text=Encoding.UTF8.GetBytes(StatusJson);
                if(text.Length>cap)return -1;
                Array.Copy(text,0,buf,0,text.Length);
                return text.Length;
            }
        }
        public int Command(byte[] json,int len){
            lock(Gate){
                Commands.Add(Encoding.UTF8.GetString(json,0,len));
                return CommandResult;
            }
        }
        public void SetStatus(string json){lock(Gate)StatusJson=json;}
    }
    static string SampleJson(string mode,string message,string time,string frame,string total){
        return "{\"mode\":\""+mode+"\",\"message\":\""+message+"\",\"time\":\""+time+"\","+
            "\"frame\":\""+frame+"\",\"total\":\""+total+"\",\"displayMode\":\"0_to_n-1\","+
            "\"resetKind\":\"Manual\",\"lap\":null,\"undo\":false,\"blocked\":false,"+
            "\"cycle\":30,\"scale\":100,\"progress\":42.5,\"resetPulse\":3,"+
            "\"profiles\":[{\"filename\":\"standard_30f.json\",\"basename\":\"standard_30f\",\"active\":true},"+
            "{\"filename\":\"alt.json\",\"basename\":\"alt\",\"active\":false}]}";
    }
    static void ParseStatusUtf8(){
        string json=SampleJson("Running","战斗中 · 中文提示","00:01:23","45","/90");
        byte[] bytes=Encoding.UTF8.GetBytes(json);
        var view=new TimerStatusParser().Parse(bytes,bytes.Length);
        Must(view!=null,"status parser accepts UTF8 JSON");
        Must(view.mode=="Running"&&view.message=="战斗中 · 中文提示"&&view.time=="00:01:23"&&
             view.frame=="45"&&view.total=="/90","status parser maps string fields");
        Must(view.displayMode=="0_to_n-1"&&view.resetKind=="Manual"&&view.lap==null&&
             !view.undo&&!view.blocked&&view.cycle==30&&view.scale==100&&
             Math.Abs(view.progress-42.5f)<0.01f&&view.resetPulse==3,"status parser maps scalar fields");
        Must(view.profiles.Length==2&&view.profiles[0].filename=="standard_30f.json"&&
             view.profiles[0].basename=="standard_30f"&&view.profiles[0].active&&
             view.profiles[1].filename=="alt.json"&&!view.profiles[1].active,"status parser maps profiles");
        string withLap=json.Replace("\"lap\":null","\"lap\":12");
        byte[] lapBytes=Encoding.UTF8.GetBytes(withLap);
        var lap=new TimerStatusParser().Parse(lapBytes,lapBytes.Length);
        Must(lap!=null&&lap.lap==12,"status parser reads nullable lap");
    }
    static void CommandsBuild(){
        string err;
        byte[] cmd=TimerCommands.Build("setTimer",new object[]{"frames",75},out err);
        Must(cmd!=null&&err==null,"command builds from pairs");
        string json=Encoding.UTF8.GetString(cmd);
        Must(json.Contains("\"type\":\"setTimer\"")&&json.Contains("\"frames\":75"),"command carries type and number");
        cmd=TimerCommands.Build("useProfile",new object[]{"filename","档案 1.json"},out err);
        Must(cmd!=null&&Encoding.UTF8.GetString(cmd).Contains("档案 1.json"),"command encodes UTF8 strings");
        cmd=TimerCommands.Build("setOverlayScale",new object[]{"scale",1.25},out err);
        Must(cmd!=null&&Encoding.UTF8.GetString(cmd).Contains("1.25"),"command serializes decimals");
        Must(TimerCommands.Build("setTimer",new object[]{"frames"},out err)==null&&err!=null,"odd pair count rejected");
        Must(TimerCommands.Build("",new object[0],out err)==null&&err!=null,"empty type rejected");
        Must(TimerCommands.Build("resetTimer",null,out err)!=null,"null pairs accepted");
        Must(TimerCommands.Build("x",new object[]{"x",new object()},out err)==null&&err!=null,"unsupported value rejected");
        Must(TimerCommands.Build("x",new object[]{"type",1},out err)==null&&err!=null,"duplicate type key rejected");
    }
    static void TimerIntegration(){
        var fake=new FakeCore();
        fake.SetStatus(SampleJson("Running","计时中","00:00:01","10","/90"));
        var e=new Engine();
        Must(!e.TimerCommand("resetTimer"),"command before launch is rejected");
        Must(e.TimerCommandError!="","command error is exposed before launch");
        e.Core=fake;
        try{
            Must(e.Launch(),"Launch starts asynchronously");
            Must(e.Running&&e.Busy,"Launch marks running");
            Must(!e.Launch(),"Launch is anti-reentrant");
            bool threw=false;
            try{e.Core=new FakeCore();}catch(InvalidOperationException){threw=true;}
            Must(threw,"Core cannot be replaced while running");
            Must(WaitUntil(delegate{return e.Online&&e.TimerUi.mode=="Running";},2000),
                 "worker starts core and refreshes status");
            Must(e.TimerUi.message=="计时中"&&e.TimerUi.time=="00:00:01"&&e.TimerUi.profiles.Length==2&&
                 e.TimerUi.profiles[0].active,"TimerUi exposes parsed snapshot");
            Must(WaitUntil(delegate{return e.Latest!=null;},1000)&&e.Latest.Elapsed==123,"poll header updates Latest");
            Must(WaitUntil(delegate{return fake.PollCount>=3;},1000),"worker keeps polling samples");
            byte[] reqs=fake.Requests.ToArray();
            foreach(byte b in reqs)
                Must(b=='C'||b=='S'||b=='E'||b=='D'||b=='M'||b=='P'||b=='R',"only C/S/E/D/M/P/R requests are sent");
            Must(e.TimerCommand("setTimer","frames",75),"command enqueued from pairs");
            Must(!e.TimerCommand("setTimer","frames"),"invalid command rejected");
            Must(!string.IsNullOrEmpty(e.TimerCommandError),"command validation error exposed");
            Must(e.TimerCommand("setDisplayMode","displayMode","0_to_n"),"second command enqueued");
            Must(WaitUntil(delegate{return fake.Commands.Count>=2;},1000),"worker dispatches queued commands");
            Must(fake.Commands[0].Contains("\"type\":\"setTimer\"")&&fake.Commands[0].Contains("\"frames\":75"),
                 "first command JSON sent to core");
            Must(fake.Commands[1].Contains("\"displayMode\":\"0_to_n\""),"second command JSON sent to core");
            fake.SetStatus(SampleJson("Running","计时中","00:00:09","90","/90"));
            Must(WaitUntil(delegate{return e.TimerUi.time=="00:00:09"&&e.TimerUi.frame=="90";},1000),
                 "fast status refresh updates snapshot");
            int conn=e.Connection;
            e.StopTimer();
            Must(WaitUntil(delegate{return !e.Running&&!e.Busy;},2000),"StopTimer drains worker");
            Must(e.TimerClosed==1&&e.TimerClosedConnection==conn,"StopTimer reports closed connection");
            Must(e.Draining&&fake.StopCalls>=1,"StopTimer stops core and marks draining");
            Must(e.WaitTimer(100),"WaitTimer returns after stop");
            e.Core=fake;
            Must(e.Launch(),"relaunch after StopTimer is allowed");
            Must(e.Connection==conn+1,"relaunch increments connection id");
            Must(WaitUntil(delegate{return e.Online&&fake.StartCalls==2;},2000),"second start on same fake");
            e.Stop();
            Must(e.Quit&&e.WaitTimer(2000),"Stop finalizes worker");
            Must(!e.Running&&!e.Busy,"worker stopped after final Stop");
            Must(fake.StopCalls>=2,"final Stop calls core.Stop");
            Must(!e.Launch(),"cannot relaunch after final Stop");
        }finally{e.Stop();e.WaitTimer(1000);}
    }
    static void StartupFailure(){
        var fake=new FakeCore();
        fake.StartResult=-7;
        fake.StartError="配置无效：缺少目标窗口";
        var e=new Engine();
        e.Core=fake;
        try{
            Must(e.Launch(),"Launch begins failed start asynchronously");
            Must(WaitUntil(delegate{return !e.Running&&!e.Busy;},2000),"failed start ends worker");
            Must(e.Fault.Contains("配置无效：缺少目标窗口"),"UTF8 start error surfaces in Fault");
            Must(e.TimerClosed==1&&e.TimerClosedConnection==1,"failed start closes its connection");
            Must(fake.StartCalls==1&&fake.StopCalls==0,"failed start does not call Stop");
            Must(e.Launch(),"failed timer can be relaunched");
            e.Stop();
            Must(e.WaitTimer(2000),"Stop cleans failed relaunch");
        }finally{e.Stop();e.WaitTimer(1000);}
    }
    static void RetiringStateAndReopen(){
        var fake=new FakeCore();
        fake.SetStatus(SampleJson("Running","计时中","00:00:01","10","/90"));
        fake.BlockStop=true;
        var e=new Engine();
        e.Core=fake;
        try{
            Must(e.Launch(),"launch for retiring state");
            Must(WaitUntil(delegate{return e.Online&&e.TimerUi.mode=="Running";},2000),"online before stop");
            int conn=e.Connection;
            e.StopTimer();
            Must(e.Draining&&!e.Online&&!e.Active,"StopTimer immediately marks draining and offline");
            Must(!e.TimerCommand("resetTimer"),"command rejected while retiring");
            Must(!string.IsNullOrEmpty(e.TimerCommandError),"retiring command error exposed");
            Must(fake.StopEntered.WaitOne(1000),"worker enters native Stop");
            Must(e.Draining&&!e.Online&&!e.Active,"flags cleared before native Stop returns");
            Must(e.Running&&e.Busy,"worker remains busy while native Stop blocks");
            Must(!e.WaitTimer(60),"WaitTimer waits for blocked native Stop");
            Must(!e.Launch(),"cannot relaunch while retiring");
            fake.StopGate.Set();
            Must(WaitUntil(delegate{return !e.Running&&!e.Busy;},2000),"retiring worker completes after native Stop");
            Must(e.TimerClosed==1&&e.TimerClosedConnection==conn,"retiring connection reports closed");
            Must(e.WaitTimer(100),"WaitTimer returns after retire");
            fake.BlockStop=false;
            e.Core=fake;
            Must(e.Launch(),"reopen allowed after previous timer closed");
            Must(e.Connection==conn+1&&e.Core==fake,"reopen keeps injected instance and increments connection");
            Must(WaitUntil(delegate{return e.Online&&fake.StartCalls==2;},2000),"reopened timer starts again");
            e.Stop();
            Must(e.WaitTimer(2000),"final stop after reopen");
        }finally{e.Stop();fake.StopGate.Set();e.WaitTimer(1000);}
    }
    static void StatusFailureKeepsWorkerAlive(){
        var fake=new FakeCore();
        var e=new Engine();
        e.Core=fake;
        try{
            Must(e.Launch(),"launch for status failure");
            Must(WaitUntil(delegate{return e.Online&&fake.StatusCount()>=3;},1000),"status failure does not stop worker");
            Must(e.Running&&e.TimerUi.mode=="","failed status keeps empty snapshot and worker alive");
            int calls=fake.StatusCount();
            fake.SetStatus("{not valid json");
            Must(WaitUntil(delegate{return fake.StatusCount()>=calls+3;},1000),"invalid status JSON is retried");
            Must(e.Running&&e.TimerUi.mode=="","invalid status keeps previous snapshot and worker alive");
            fake.SetStatus(SampleJson("Running","恢复","00:00:02","2","/90"));
            Must(WaitUntil(delegate{return e.TimerUi.mode=="Running"&&e.TimerUi.message=="恢复";},1000),
                 "status refresh recovers after failures");
            e.Stop();
            Must(e.WaitTimer(2000),"stop after status recovery");
        }finally{e.Stop();e.WaitTimer(1000);}
    }
    static void PollExitAndFailure(){
        var exit=new FakeCore();
        exit.PollResult=1;
        var e=new Engine();
        e.Core=exit;
        try{
            Must(e.Launch(),"launch for poll exit request");
            Must(WaitUntil(delegate{return !e.Running&&!e.Busy;},2000),"poll exit request ends worker");
            Must(e.TimerClosed==1&&exit.StopCalls>=1&&e.Fault=="","poll exit closes cleanly without fault");
            e.Stop();
        }finally{e.Stop();e.WaitTimer(1000);}
        var fail=new FakeCore();
        fail.PollResult=-5;
        var bad=new Engine();
        bad.Core=fail;
        try{
            Must(bad.Launch(),"launch for poll failure");
            Must(WaitUntil(delegate{return !bad.Running&&!bad.Busy;},2000),"poll failure ends worker");
            Must(bad.TimerClosed==1&&bad.Fault.Contains("轮询失败")&&fail.StopCalls>=1,
                 "poll failure reports fault and stops core");
            bad.Stop();
        }finally{bad.Stop();bad.WaitTimer(1000);}
    }
    static void WaitingRecoversAndPausesLocalTimer(){
        var fake=new FakeCore();fake.StartResult=-5;fake.StartError="未找到目标窗口";
        fake.SetStatus(SampleJson("Running","恢复","00:00:03","3","/90"));
        var e=new Engine();e.Core=fake;e.WindowRetryDelays=new[]{1000,1000};
        e.WindowScan=delegate{return Windows(true);};
        try{
            Must(e.Launch(true),"explicit wait launch starts asynchronously");
            int conn=e.Connection;
            Must(WaitUntil(delegate{return e.WaitingForWindow;},1000),"start -5 enters WaitingForWindow");
            Must(e.Running&&e.Busy&&!e.Online&&!e.Active&&e.Latest==null,"waiting is not online or active");
            Must(e.TimerUi.mode=="WaitingForWindow"&&e.TimerUi.message.Contains("等待游戏窗口")&&e.TimerUi.message.Contains("重新选择"),"TimerUi shows waiting message");
            Must(fake.PollCount==0&&fake.StatusCount()==0,"waiting pauses local polling and status");
            Must(!e.TimerCommand("resetTimer"),"commands rejected while waiting");
            Must(fake.Commands.Count==0,"rejected command not queued");
            Must(!e.Launch(),"concurrent plain launch rejected while waiting");
            Must(!e.Launch(true),"concurrent wait launch rejected while waiting");
            Must(e.Connection==conn&&fake.StartCalls==1,"concurrent launch does not create another worker");
            fake.StartResult=0;
            Must(WaitUntil(delegate{return e.Online&&!e.WaitingForWindow&&fake.StartCalls>=2;},3000),"retry succeeds on same worker");
            Must(e.TimerClosed==0&&e.Connection==conn,"recovery keeps same connection");
            Must(WaitUntil(delegate{return e.TimerUi.mode=="Running";},1000),"TimerUi returns to core status");
            Must(e.TimerCommand("resetTimer"),"commands accepted after recovery");
            Must(WaitUntil(delegate{return fake.Commands.Count>=1;},1000),"recovered worker dispatches commands");
            Must(fake.StopCalls==0,"recovery does not stop core");
            e.Stop();Must(e.WaitTimer(2000),"stop after recovery");
        }finally{e.Stop();e.WaitTimer(1000);}
    }
    static void WaitingCancelsWithoutRestart(){
        var fake=new FakeCore();fake.StartResult=-5;
        var e=new Engine();e.Core=fake;e.WindowRetryDelays=new[]{5000,5000};
        e.WindowScan=delegate{return Windows(true);};
        try{
            Must(e.Launch(true),"launch waiting for StopTimer");
            Must(WaitUntil(delegate{return e.WaitingForWindow;},1000),"waiting before StopTimer");
            int conn=e.Connection;long at=Engine.Now;e.StopTimer();
            Must(WaitUntil(delegate{return !e.Running&&!e.Busy;},1000),"StopTimer wakes waiting immediately");
            Must(Engine.Now-at<1000,"StopTimer does not wait full backoff");
            Must(!e.WaitingForWindow&&fake.StartCalls==1&&fake.StopCalls==0,"cancel never restarts or stops unstarted core");
            Must(e.TimerClosed==1&&e.TimerClosedConnection==conn,"cancelled wait closes connection");
            Thread.Sleep(120);Must(fake.StartCalls==1&&!e.Running,"cancelled worker stays stopped");
            fake.StartResult=0;
            Must(e.Launch(true),"explicit relaunch after cancellation allowed");
            Must(WaitUntil(delegate{return e.Online&&!e.WaitingForWindow;},2000),"relaunch connects normally");
            Must(fake.StartCalls==2&&e.Connection==conn+1,"relaunch uses new connection");
            e.Stop();
        }finally{e.Stop();e.WaitTimer(1000);}
        var stopFake=new FakeCore();stopFake.StartResult=-5;
        var quit=new Engine();quit.Core=stopFake;quit.WindowRetryDelays=new[]{5000,5000};
        quit.WindowScan=delegate{return Windows(true);};
        try{
            Must(quit.Launch(true),"launch waiting for final Stop");
            Must(WaitUntil(delegate{return quit.WaitingForWindow;},1000),"waiting before Stop");
            long at=Engine.Now;quit.Stop();
            Must(WaitUntil(delegate{return !quit.Running&&!quit.Busy;},1000),"Stop wakes waiting immediately");
            Must(Engine.Now-at<1000,"Stop cancels without full backoff");
            Must(!quit.WaitingForWindow&&stopFake.StartCalls==1&&stopFake.StopCalls==0,"Stop never restarts waiting core");
            Must(!quit.Launch(),"cannot relaunch after final Stop");
            Must(!quit.Launch(true),"cannot wait-relaunch after final Stop");
            Thread.Sleep(80);Must(stopFake.StartCalls==1,"stopped worker does not restart");
        }finally{quit.Stop();quit.WaitTimer(1000);}
    }
    static void WaitingSkipsStartWithoutWindow(){
        var fake=new FakeCore();fake.StartResult=-5;
        fake.SetStatus(SampleJson("Running","已连接","00:00:01","1","/90"));
        var e=new Engine();e.Core=fake;e.WindowRetryDelays=new[]{30,30};
        int[] available=new int[1];
        e.WindowScan=delegate{return Volatile.Read(ref available[0])!=0?Windows(true):WindowsNoPc();};
        try{
            Must(e.Launch(true),"launch waiting with no window");
            Must(WaitUntil(delegate{return e.WaitingForWindow;},1000),"waiting state with no window");
            Thread.Sleep(180);
            Must(e.Running&&e.WaitingForWindow&&fake.StartCalls==1,"missing PC window skips expensive native retries");
            fake.StartResult=0;Volatile.Write(ref available[0],1);
            Must(WaitUntil(delegate{return e.Online&&!e.WaitingForWindow&&fake.StartCalls>=2;},2000),"window appearing resumes native start");
            Must(WaitUntil(delegate{return e.TimerUi.mode=="Running";},1000),"status after delayed window");
            e.Stop();Must(e.WaitTimer(2000),"stop after delayed window");
        }finally{e.Stop();e.WaitTimer(1000);}
    }
    static void NonWaitAndOtherErrorsDoNotRetry(){
        var normal=new FakeCore();normal.StartResult=-5;normal.StartError="未找到目标窗口";
        var e=new Engine();e.Core=normal;e.WindowRetryDelays=new[]{30,30};
        e.WindowScan=delegate{return Windows(true);};
        try{
            Must(e.Launch(),"plain launch with -5");
            Must(WaitUntil(delegate{return !e.Running&&!e.Busy;},1500),"plain -5 ends worker without waiting");
            Thread.Sleep(120);
            Must(normal.StartCalls==1&&!e.WaitingForWindow&&!e.Online,"plain Launch never retries -5");
            Must(e.Fault!=""&&normal.StopCalls==0,"plain -5 reports fault and does not stop");
            Must(e.Launch(),"plain failure can be relaunched");
            Must(WaitUntil(delegate{return !e.Running&&!e.Busy;},1500),"relaunch -5 ends");
            e.Stop();
        }finally{e.Stop();e.WaitTimer(1000);}
        var other=new FakeCore();other.StartResult=-7;other.StartError="配置无效";
        var wait=new Engine();wait.Core=other;wait.WindowRetryDelays=new[]{30,30};
        wait.WindowScan=delegate{return Windows(true);};
        try{
            Must(wait.Launch(true),"wait launch with non -5 error");
            Must(WaitUntil(delegate{return !wait.Running&&!wait.Busy;},1500),"non -5 error ends worker");
            Thread.Sleep(120);
            Must(other.StartCalls==1&&!wait.WaitingForWindow&&!wait.Online,"non -5 error is not retried even with wait=true");
            Must(wait.Fault.Contains("配置无效")&&other.StopCalls==0,"non -5 start error keeps original meaning");
            wait.Stop();
        }finally{wait.Stop();wait.WaitTimer(1000);}
    }
    static int Main(){
        try{
            ParseStatusUtf8();
            CommandsBuild();
            TimerIntegration();
            RetiringStateAndReopen();
            StatusFailureKeepsWorkerAlive();
            StartupFailure();
            PollExitAndFailure();
            WaitingRecoversAndPausesLocalTimer();
            WaitingCancelsWithoutRestart();
            WaitingSkipsStartWithoutWindow();
            NonWaitAndOtherErrorsDoNotRetry();
            Console.WriteLine("ALL PASS");
            return 0;
        }catch(Exception ex){
            Console.WriteLine(ex.ToString());
            return 1;
        }
    }
}
