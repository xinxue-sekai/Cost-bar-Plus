using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace RulerPlus {
internal sealed class SaveCompletion<T> {
    public long Id;
    public string Path;
    public T Value;
    public Exception Error;
}

internal enum SaveCloseDecision { Proceed, Waiting, TimedOut }

internal sealed class DashboardSaveClose {
    readonly long waitMilliseconds;
    long deadline;
    public bool Waiting{get;private set;}
    public bool ExitRequested{get;private set;}
    public void RequestExit(){ExitRequested=true;}
    public bool ShouldProcessUiTick(bool editing){return !editing&&(!ExitRequested||Waiting);}
    public DashboardSaveClose(long waitMilliseconds=5000){this.waitMilliseconds=Math.Max(1,waitMilliseconds);}
    public SaveCloseDecision Request(bool exitRequested,bool hasPending,bool discardPending,long now){
        ExitRequested|=exitRequested;
        if(discardPending||!hasPending){Waiting=false;return SaveCloseDecision.Proceed;}
        if(!Waiting){Waiting=true;deadline=now+waitMilliseconds;}
        return now>=deadline?SaveCloseDecision.TimedOut:SaveCloseDecision.Waiting;
    }
    public void ContinueWaiting(long now){Waiting=true;deadline=now+waitMilliseconds;}
    public void Reset(){Waiting=false;ExitRequested=false;deadline=0;}
}

internal sealed class SerialSaveQueue<T>:IDisposable {
    sealed class Request {
        public long Id;
        public string Path;
        public T Value;
    }
    readonly object gate=new object();
    readonly LinkedList<Request> requests=new LinkedList<Request>();
    readonly Dictionary<string,LinkedListNode<Request>> queued=new Dictionary<string,LinkedListNode<Request>>(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentQueue<SaveCompletion<T>> completed=new ConcurrentQueue<SaveCompletion<T>>();
    readonly ManualResetEventSlim idle=new ManualResetEventSlim(true);
    readonly Action<string,T> save;
    readonly TimeSpan retryDelay;
    readonly Thread worker;
    long nextId;
    bool active,accepting=true,stopWhenIdle,discardPending;

    public SerialSaveQueue(Action<string,T> writer,TimeSpan? retry=null){
        if(writer==null)throw new ArgumentNullException("writer");
        save=writer;retryDelay=retry??TimeSpan.FromSeconds(2);
        worker=new Thread(Work){IsBackground=true,Name="ruler-record-save"};worker.Start();
    }
    public long Enqueue(string path,T value){
        lock(gate){
            if(!accepting)throw new ObjectDisposedException("SerialSaveQueue");
            long id=++nextId;var request=new Request{Id=id,Path=path,Value=value};
            LinkedListNode<Request> existing;
            if(queued.TryGetValue(path,out existing))existing.Value=request;
            else{existing=requests.AddLast(request);queued[path]=existing;}
            idle.Reset();Monitor.PulseAll(gate);return id;
        }
    }
    public bool HasPending{get{lock(gate)return active||requests.Count>0;}}
    public bool WaitForIdle(TimeSpan timeout){return idle.Wait(timeout);}
    public bool TryDequeue(out SaveCompletion<T> result){return completed.TryDequeue(out result);}
    public bool Stop(bool drain,TimeSpan timeout){
        lock(gate){
            accepting=false;
            if(!drain){discardPending=true;requests.Clear();queued.Clear();}
            stopWhenIdle=drain;
            if(!active&&requests.Count==0){idle.Set();}
            Monitor.PulseAll(gate);
        }
        if(!WaitForIdle(timeout))return false;
        lock(gate){stopWhenIdle=true;Monitor.PulseAll(gate);}
        return worker.Join(timeout);
    }
    void Work(){
        while(true){
            Request request;
            lock(gate){
                while(requests.Count==0&&!stopWhenIdle&&!discardPending)Monitor.Wait(gate);
                if(discardPending||stopWhenIdle&&requests.Count==0)return;
                var node=requests.First;request=node.Value;requests.RemoveFirst();
                LinkedListNode<Request> indexed;
                if(queued.TryGetValue(request.Path,out indexed)&&ReferenceEquals(indexed,node))queued.Remove(request.Path);
                active=true;
            }
            Exception error=null;try{save(request.Path,request.Value);}catch(Exception ex){error=ex;}
            completed.Enqueue(new SaveCompletion<T>{Id=request.Id,Path=request.Path,Value=request.Value,Error=error});
            lock(gate){
                bool retry=error!=null&&!discardPending;
                if(retry)idle.Reset();
                active=false;
                if(retry){
                    LinkedListNode<Request> newer;
                    if(!queued.TryGetValue(request.Path,out newer)){
                        // Keep a queued newer snapshot for this path; otherwise retry the failed one.
                        newer=requests.AddFirst(request);queued[request.Path]=newer;
                    }
                    Monitor.Wait(gate,retryDelay);
                }
                if(requests.Count==0&&!active)idle.Set();
                Monitor.PulseAll(gate);
            }
        }
    }
    public void Dispose(){
        Stop(false,TimeSpan.FromMilliseconds(250));
        // Dispose the wait handle only once the worker has exited; after a stop
        // timeout an in-flight write may still call idle.Set() or WaitForIdle.
        if(worker.Join(0))idle.Dispose();
    }
}
}
