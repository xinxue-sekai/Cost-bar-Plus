using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RulerPlus {
// Name evidence belongs to one press. The previous press contributes no
// votes: it can only veto the stale name during the panel cross-fade.
internal sealed class CardIdentity {
    internal sealed class Label {
        public string Text;
        public float Confidence;
        public int Count;
        public bool Review;
        internal int Symbols;
        internal bool Aligned,Aim;
        internal double Score;
        internal long Last;
        public bool Token {get{return Symbols>=2||Symbols*2>=Count;}}
    }
    readonly List<Label> votes=new List<Label>(5);
    Gesture touch;
    long previousAt,lastFrame,lastRead;
    float previousX;
    string previousName;
    bool previous,changed,sampledRelease,sampledAim;
    int previousSlot=-1,currentSlot=-1,reads,streak;
    Label latest;
    Patch lastCrop;
    bool raisedHere;
    // The bench can animate before the name plate. For a brief reading
    // without a visible rail, require an earlier matching rail, a clear
    // transition from the known old name, and no third competing label.
    public bool SwitchedToken {
        get {
            return changed&&raisedHere&&previousName!=null&&votes.Count==2&&
                Best!=null&&Best==latest&&Best.Text!=previousName&&Best.Token&&
                Best.Confidence>=.96f&&votes.Exists(v=>v.Text==previousName&&v.Last<Best.Last);
        }
    }
    public Label Best {get;private set;}
    public bool HasSymbolEvidence {get{return Best!=null&&votes.Count>0;}}
    public bool IsToken {get{return Best!=null&&Best.Token;}}
    public bool IsResidualSlot(int slot,int raised,long ms){
        return changed&&slot>=0&&raised>=0&&raised==previousSlot&&raised!=slot&&touch!=null&&ms-touch.Begin<185;
    }
    public void Forget(){
        Reset();previous=false;previousName=null;previousSlot=-1;
    }
    public void Reset(){
        if(touch!=null){
            previous=true;previousAt=Math.Max(lastFrame,touch.Begin);
            previousSlot=currentSlot;previousX=touch.Down.X;
            previousName=Best!=null?Best.Text:latest!=null?latest.Text:null;
        }
        touch=null;currentSlot=-1;reads=streak=0;lastFrame=lastRead=0;
        changed=sampledRelease=sampledAim=false;
        Best=latest=null;lastCrop=null;raisedHere=false;votes.Clear();
    }
    public void Begin(Gesture press){
        if(touch!=null)Reset();
        touch=press;
        if(press.Begin<previousAt-115||press.Begin-previousAt>650)previous=false;
    }
    static bool Good(string text,float confidence,bool mapOnly){
        if(string.IsNullOrWhiteSpace(text)||confidence<.62f)return false;
        if(!mapOnly)return true;
        return confidence>=.91f&&Regex.IsMatch(text,@"^[\u3400-\u9fff·]{2,10}$")&&
            !Regex.IsMatch(text,"攻击|防御|法术|阻挡|范围|技能|特性|天赋|部署|生命|自动|手动|演习|暂停|费用");
    }
    // Re-sample a changing label even when the previous card's OCR
    // appears stable. Comparing luminance is cheaper than invoking OCR
    // on every copy of the old panel.
    static bool TextChanged(Patch a,Patch b){
        if(a==null||b==null||a.W!=b.W||a.H!=b.H)return true;
        int remaining=Math.Max(4,a.W*a.H/96);
        for(int k=1;k<a.Bytes.Length;k+=6)
            if(Math.Abs(a.Bytes[k]-b.Bytes[k])>=62&&--remaining==0)return true;
        return false;
    }
    // Keep two reads in reserve for the release and the facing diamond.
    // A quick correction gets denser sampling, while a stable panel backs off.
    public void Observe(Observation o,bool symbol,long ms,Rec reader,bool released,int slot=-1,int raised=-1){
        if(touch==null||o==null||ms<touch.Begin-4)return;
        lastFrame=ms;
        if(slot>=0)currentSlot=slot;
        double pitch=o.S>0?o.S*96:Math.Max(1,o.H*.15);
        // A tap on the wrong card may start and end entirely between
        // frames. Its press location still identifies a stale raised card.
        if(previous&&previousSlot<0&&slot>=0&&o.W>0&&pitch>0&&previousX>=0&&previousX<o.W)
            previousSlot=(int)((o.W-previousX)/pitch);
        if(previous&&(Math.Abs(touch.Down.X-previousX)>pitch*.52||
           (previousSlot>=0&&currentSlot>=0&&previousSlot!=currentSlot&&Math.Abs(touch.Down.X-previousX)>pitch*.22)))changed=true;
        bool aim=released&&!o.Center.IsEmpty;
        // Require the old raised slot to be corroborated by a recent switch.
        // A noisy pitch estimate alone must not discard a valid card.
        if(IsResidualSlot(slot,raised,ms)&&!aim)return;
        raisedHere|=slot>=0&&raised==slot;
        if(reader==null||o.Name==null||reads>=(aim?8:released?7:6))return;
        bool edge=(released&&!sampledRelease)||(aim&&!sampledAim);
        bool uncertain=Best==null||Best.Count<2||latest!=Best;
        int gap=uncertain?(changed?26:43):reads<3?70:150;
        if(changed&&latest!=null&&latest.Text==previousName&&ms-touch.Begin<=340){
            if(!TextChanged(lastCrop,o.Name))gap=115;
            else gap=8;
        }
        if(reads>0&&ms-lastRead<(edge?10:gap))return;
        sampledRelease|=released;sampledAim|=aim;
        reads++;lastRead=ms;lastCrop=o.Name;
        float confidence;string text=reader.Name(o,out confidence);
        if(Good(text,confidence,o.MapOnly))
            Add(text,confidence,symbol,ms-touch.Begin,released,aim,slot>=0&&raised==slot);
    }
    void Add(string text,float confidence,bool symbol,long age,bool released,bool aim,bool aligned){
        Label v=null;
        foreach(var x in votes)if(x.Text==text){v=x;break;}
        if(v==null){v=new Label{Text=text};votes.Add(v);}
        bool stale=changed&&text==previousName;
        double factor=aim?1.65:released?1.25:1;
        if(!aim&&!aligned)factor*=age<55?.25:age<105?.62:1;
        if(stale&&age<225&&!aim)factor*=.10;
        if(aligned)factor*=1.12;
        v.Score+=confidence*confidence*factor;
        v.Confidence=Math.Max(v.Confidence,confidence);v.Count++;
        v.Aligned|=aligned;v.Aim|=aim;v.Last=age;
        if(symbol)v.Symbols++;
        streak=v==latest?streak+1:1;latest=v;
        Label winner=null;double top=-1;
        bool freshLabel=changed&&previousName!=null&&votes.Exists(x=>x.Text!=previousName&&
            x.Confidence>=.9f&&(x.Aligned||x.Aim||x.Count>=2||x==latest&&raisedHere&&x.Confidence>=.96f));
        foreach(var candidate in votes){
            if(freshLabel&&candidate.Text==previousName&&!candidate.Aim&&candidate.Last<225)continue;
            if(changed&&candidate.Text==previousName&&!candidate.Aim&&candidate.Last<225&&
                !(candidate.Token&&candidate.Aligned&&candidate.Count>=2&&candidate.Last>=100))continue;
            double score=candidate.Score;
            if(candidate==latest&&streak>=2&&confidence>=.81f)score*=1.55;
            if(candidate==latest&&aim&&confidence>.86f)score*=1.35;
            if(changed&&candidate.Text!=previousName&&candidate.Last>=80&&candidate.Confidence>=.84f)
                score*=1.25;
            if(score>top){winner=candidate;top=score;}
        }
        Best=winner;
        if(winner==null)return;
        // A lone reading obtained before the new panel could have arrived
        // cannot establish the identity of the deployed operator.
        winner.Review=changed&&winner.Last<85&&!winner.Aim&&!winner.Aligned||
            winner.Count==1&&votes.Count>1&&(!changed||winner.Confidence<.86f);
    }
}
}
