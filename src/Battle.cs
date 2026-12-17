using System;
using System.Drawing;

namespace RulerPlus {
// The timer can briefly lose both HUD buttons. Only an observed outcome or
// a click followed by a transition closes the current attempt in that case.
internal sealed class BattleWatch {
    public const int Outside=16,Title=32,Playing=64,Black=128,Banner=256;
    public bool Finished {get;private set;}
    public bool Present {get;private set;}
    public bool Watching {get;private set;}
    public int Frames {get;private set;}
    public string Intent {get;private set;}
    long since=-1,readAt,shotAt=-1,clickAt=-1,stable=-1,finishedAt,blackAt=-1;
    bool left;
    int firstBlack;
    public readonly Pixels Screen=new Pixels();
    public void ClearMenu(){
        Watching=false;Intent=null;clickAt=blackAt=shotAt=since=-1;
        readAt=0;Screen.Data=null;
    }
    public void Begin(){
        ClearMenu();Present=Finished=left=false;Frames=0;stable=-1;
    }
    public bool NeedFrame(long now,bool press){
        return Watching&&!Finished&&stable<0&&(press||now>=readAt);
    }
    public bool ValidShot(long now){
        return Watching&&shotAt>=0&&now-shotAt<=1600&&Screen.Data!=null;
    }
    public void Received(long now){
        shotAt=now;
        // Prefer the short moving result banner. The same image is also
        // the pre-click reference for a menu. Never write these to disk.
        readAt=now+(now-since<2700?105:now-since<7500?320:1150);
    }
    public bool ScanText(long now){return since>=0&&now-since<8000;}
    public void Click(string label,long now){
        if(!Watching||Finished)return;
        if(label=="restart"||label=="quit"){
            Intent=label;clickAt=now;blackAt=-1;
        }else if(label=="yes"&&Intent!=null){
            clickAt=now;
        }else if(label=="cancel"){
            Intent=null;clickAt=-1;
        }
        readAt=0;
    }
    public string Transition(int hints,long now,int id=-1){
        if(Finished||Intent==null)return null;
        if(now-clickAt>12000){Intent=null;return null;}
        if((hints&Title)!=0)return Intent;
        if((hints&Black)!=0){
            if(blackAt<0){blackAt=now;firstBlack=id;}
            if(now-blackAt>=38&&(id<0||id!=firstBlack))return Intent;
        }else blackAt=-1;
        return null;
    }
    // Returns true only for a confirmed return to a new battle when the
    // loading title was missed (e.g. a quick restart on a fast emulator).
    public bool Observe(int hints,int elapsed,long now,bool on){
        bool game=(hints&Playing)!=0&&(hints&Banner)==0;
        bool missing=(hints&Outside)!=0;
        if(Finished){
            if(missing)left=true;
            if(!game)stable=-1;
            else if(stable<0)stable=now;
            return left&&stable>=0&&now-stable>=275&&now-finishedAt>=500;
        }
        if(game){
            Present=true;Frames=Math.Max(Frames,elapsed);
            if(stable<0)stable=now;
            if(now-stable>=150&&since>=0)ClearMenu();
        }else stable=-1;
        if(!on){if(Watching)ClearMenu();return false;}
        if(Present&&(missing||(hints&Banner)!=0)){
            if(since<0){since=now;readAt=now+20;}
            Watching=true;
        }
        return false;
    }
    public bool Seal(string result,long now){
        if(Finished||!Present||string.IsNullOrEmpty(result))return false;
        Finished=true;finishedAt=now;left=result=="restart"||result=="quit";stable=-1;
        ClearMenu();return true;
    }
    public static string Caption(string result){
        switch(result){
            case "win":return "作战完成";
            case "loss":return "作战失败";
            case "restart":return "重新开始";
            case "quit":return "退出作战";
            case "next":return "进入下一局";
            default:return "";
        }
    }
}
}
