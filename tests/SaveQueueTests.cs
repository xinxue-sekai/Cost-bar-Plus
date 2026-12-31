using System;
using System.Threading;
using System.Threading.Tasks;
using RulerPlus;

class SaveQueueTests {
    static void Must(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
    static int Main(){
        try{
            FailureRetriesWithoutBlockingCaller();
            NewerSnapshotSupersedesQueuedWrite();
            WaitForIdleTracksBackgroundCompletion();
            StopWaitsForWritesAndCanBeRetriedAfterTimeout();
            DisposeAfterSlowWriteDoesNotReleaseInFlightWaitHandle();
            DashboardExitWaitsForQueuedSaveEvenWhenExiting();
            DashboardTickContinuesDuringExitWait();
            DashboardExitCanAbandonAfterTimeout();
            RunFileSnapshotIsDetached();
            return 0;
        }catch(Exception ex){Console.WriteLine("FAIL "+ex);return 1;}
    }
    static void FailureRetriesWithoutBlockingCaller(){
        int attempts=0;var saved=new ManualResetEventSlim(false);
        using(var queue=new SerialSaveQueue<int>((path,value)=>{
            if(Interlocked.Increment(ref attempts)==1)throw new InvalidOperationException("first write fails");
            saved.Set();
        },TimeSpan.FromMilliseconds(30))){
            long id=queue.Enqueue("one.json",7);
            SaveCompletion<int> completion=null;var watch=System.Diagnostics.Stopwatch.StartNew();
            Must(SpinWait.SpinUntil(()=>queue.TryDequeue(out completion),1000),"failure result is reported asynchronously");
            Must(completion.Id==id&&completion.Error!=null&&watch.ElapsedMilliseconds<900,"failed save completes without blocking caller");
            Must(!queue.WaitForIdle(TimeSpan.FromMilliseconds(10)),"failed save remains pending during retry backoff");
            Must(saved.Wait(2000),"failed save is retried in background");
            Must(queue.WaitForIdle(TimeSpan.FromSeconds(1)),"queue becomes idle after retry");
            Must(Volatile.Read(ref attempts)==2,"one retry succeeds after transient failure");
        }
        saved.Dispose();
    }
    static void NewerSnapshotSupersedesQueuedWrite(){
        var entered=new ManualResetEventSlim(false);var release=new ManualResetEventSlim(false);
        int latest=0;var first=true;
        using(var queue=new SerialSaveQueue<int>((path,value)=>{
            if(first){first=false;entered.Set();release.Wait();}
            Interlocked.Exchange(ref latest,value);
        },TimeSpan.FromMilliseconds(20))){
            queue.Enqueue("same.json",1);Must(entered.Wait(1000),"first save enters writer");
            queue.Enqueue("same.json",2);queue.Enqueue("same.json",3);release.Set();
            Must(queue.WaitForIdle(TimeSpan.FromSeconds(2)),"coalesced queue drains");
            Must(Volatile.Read(ref latest)==3,"newest queued snapshot is persisted last");
        }
        entered.Dispose();release.Dispose();
    }
    static void WaitForIdleTracksBackgroundCompletion(){
        var entered=new ManualResetEventSlim(false);var release=new ManualResetEventSlim(false);
        using(var queue=new SerialSaveQueue<int>((path,value)=>{entered.Set();release.Wait();})){
            queue.Enqueue("close.json",1);Must(entered.Wait(1000),"close-wait save starts");
            Must(!queue.WaitForIdle(TimeSpan.FromMilliseconds(40)),"close wait reports pending background write");
            release.Set();Must(queue.WaitForIdle(TimeSpan.FromSeconds(1)),"close wait succeeds after write drains");
        }
        entered.Dispose();release.Dispose();
    }
    static void StopWaitsForWritesAndCanBeRetriedAfterTimeout(){
        var entered=new ManualResetEventSlim(false);var release=new ManualResetEventSlim(false);
        var queue=new SerialSaveQueue<int>((path,value)=>{entered.Set();release.Wait();});
        queue.Enqueue("stop.json",1);Must(entered.Wait(1000),"stop test writer starts");
        Must(!queue.Stop(true,TimeSpan.FromMilliseconds(30)),"drain stop reports timeout while writer is blocked");
        release.Set();Must(queue.Stop(true,TimeSpan.FromSeconds(1)),"drain stop resumes after timeout and joins worker");
        entered.Dispose();release.Dispose();
    }
    static void DisposeAfterSlowWriteDoesNotReleaseInFlightWaitHandle(){
        var entered=new ManualResetEventSlim(false);var release=new ManualResetEventSlim(false);
        int writes=0;
        var queue=new SerialSaveQueue<int>((path,value)=>{Interlocked.Increment(ref writes);entered.Set();release.Wait();});
        queue.Enqueue("slow.json",1);Must(entered.Wait(1000),"slow save enters writer");
        queue.Dispose();
        Must(Volatile.Read(ref writes)==1&&!release.IsSet,"dispose returns while slow write remains in flight");
        release.Set();
        Must(SpinWait.SpinUntil(()=>!queue.HasPending,2000),"slow save exits after dispose without touching released wait handle");
        Thread.Sleep(50);
        Must(Volatile.Read(ref writes)==1,"in-flight save is persisted once and not retried after dispose");
        entered.Dispose();release.Dispose();
    }
    static void DashboardExitWaitsForQueuedSaveEvenWhenExiting(){
        var close=new DashboardSaveClose(100);
        Must(close.Request(true,true,false,10)==SaveCloseDecision.Waiting,"explicit exit enters save-wait state");
        Must(close.Waiting&&close.ExitRequested,"exit intent remains set while waiting");
        Must(close.Request(close.ExitRequested,true,false,20)==SaveCloseDecision.Waiting,"exiting state keeps polling the save queue");
        Must(close.Request(close.ExitRequested,false,false,30)==SaveCloseDecision.Proceed,"queued save completion resumes close");
    }
    static void DashboardTickContinuesDuringExitWait(){
        var close=new DashboardSaveClose(100);
        close.RequestExit();
        Must(!close.ShouldProcessUiTick(false),"exit stops ordinary UI timer work before waiting");
        close.Request(true,true,false,0);
        Must(close.ShouldProcessUiTick(false),"exit wait keeps UI timer polling saves");
        Must(!close.ShouldProcessUiTick(true),"modal editing still blocks close polling");
        close.Reset();
        Must(close.ShouldProcessUiTick(false),"reset close gate restores ordinary UI timer processing");
    }
    static void DashboardExitCanAbandonAfterTimeout(){
        var close=new DashboardSaveClose(100);
        Must(close.Request(true,true,false,0)==SaveCloseDecision.Waiting,"close timer starts when writes remain");
        Must(close.Request(close.ExitRequested,true,false,100)==SaveCloseDecision.TimedOut,"stalled write prompts at deadline");
        close.ContinueWaiting(100);
        Must(close.Request(close.ExitRequested,true,true,120)==SaveCloseDecision.Proceed,"confirmed discard permits exit without deadlock");
    }
    static void RunFileSnapshotIsDetached(){
        var run=new RunFile();run.Add(Entry.Make(Clock.Manual(30),"skill","测试","手动","",false));
        var snapshot=run.Snapshot();run.Add(Entry.Make(Clock.Manual(60),"retreat","测试","手动","",false));
        Must(snapshot.events.Count==1&&run.events.Count==2,"background save snapshot does not observe later UI mutations");
    }
}
