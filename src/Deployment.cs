using System;
using System.Collections.Generic;
using System.Drawing;
namespace RulerPlus {
// A compact description of the card under the pointer. Slot order is
// right-aligned. Comparing portraits tolerates raised cards and pause dimming.
internal sealed class SlotSample {
    public int Width,Height;
    public bool Cooling,Normal,Token;
    public int SlotIndex=-1,RaisedSlot=-1;
    public double Pitch;
    public SlotSample[] Bench;
    public byte[] Gray=new byte[15*18];
    public SlotSample For(float downX){
        if(Bench==null||Pitch<=0)return this;
        int index=Math.Max(0,Math.Min(Bench.Length-1,(int)((Width-downX)/Pitch)));
        return Bench[index];
    }
    public static SlotSample Read(Pixels p,float downX,Observation o){
        int w=p.W,h=p.H;
        double scale=Math.Min(h/720.0,w/1280.0);
        bool symbol=o!=null&&(o.Token||o.MapOnly&&p.TokenMark(o));
        // Cards are 96 panel units apart. A fixed 108 px step at 720p
        // can land a full slot away by the time we reach the first summon.
        // Keep that measurement after the panel closes to compare the SAME card.
        if(o!=null&&(o.Bar>0||symbol&&p.CardPitch==0)){
            double pitch=96*o.S;
            if(pitch>85*scale&&pitch<134*scale)p.CardPitch=pitch;
        }
        double side=p.CardPitch>85*scale&&p.CardPitch<134*scale?p.CardPitch:108*scale;
        int bright=0;
        for(int j=25;j<74;j+=2)for(int i=36;i<74;i+=2){
            int k=(int)(j*scale)*p.Stride+(w-1-(int)(i*scale))*4;
            if(p.Data[k]>190&&p.Data[k+1]>196&&p.Data[k+2]>196)bright++;
        }
        // A second press may arrive before this frame gets to the recognizer.
        // Keep tiny per-slot descriptors for that short overlap, never the frame.
        int raised=o==null?-1:p.RaisedSlot(side);
        var bench=new SlotSample[Math.Min(48,Math.Max(1,(int)Math.Ceiling(w/side)))];
        for(int slot=0;slot<bench.Length;slot++){
            var card=new SlotSample{Width=w,Height=h,Pitch=side,SlotIndex=slot,
                RaisedSlot=raised,Bench=bench,Token=symbol,Normal=bright>=58};
            card.Sample(p,w-(slot+.5)*side,side);bench[slot]=card;
        }
        return bench[0].For(downX);
    }
    void Sample(Pixels p,double cx,double side){
        int w=p.W,h=p.H,red=0,white=0;
        for(int row=0;row<18;row++)for(int col=0;col<15;col++){
            int x=Math.Max(0,Math.Min(w-1,(int)(cx+(col-7)*side/17)));
            int y=Math.Max(0,h-1-(int)((18-row)*side/19));
            int i=y*p.Stride+x*4;
            int b=p.Data[i],g=p.Data[i+1],r=p.Data[i+2];
            Gray[row*15+col]=(byte)((r+2*g+b)/4);
            if(r>53&&r>g*1.85&&r>b*1.6&&g<68)red++;
            if(r>188&&g>170&&b>145)white++;
        }
        Cooling=red>118&&white>3;
    }
    public double Similarity(SlotSample after){
        double best=-1;
        for(int dy=-1;dy<=3;dy++)for(int dx=-1;dx<=1;dx++){
            double sx=0,sy=0,xx=0,yy=0,xy=0,n=0;
            for(int y=2;y<15;y++)for(int x=2;x<13;x++){
                int a=Gray[y*15+x],b=after.Gray[(y+dy)*15+x+dx];
                sx+=a;sy+=b;xx+=a*a;yy+=b*b;xy+=a*b;n++;
            }
            double score=(xy-sx*sy/n)/Math.Sqrt(Math.Max(1,(xx-sx*sx/n)*(yy-sy*sy/n)));
            if(score>best)best=score;
        }
        return best;
    }
}
// Each press on a bench card owns a separate set of label votes. Nothing from
// an operator selected earlier is used to identify its summon.
internal sealed class Deployment {
    readonly Action<Entry> emit;
    public Deployment(Action<Entry> callback){emit=callback;}
    sealed class Waiting {
        public Entry Candidate;
        public bool AfterTap;
        public SlotSample Original,Replacement;
        public long ReplacementAt;
        public int Slot,Cooling,Width,Height;
        public long End,Last;
        public double Pitch;
    }
    readonly List<Waiting> waiting=new List<Waiting>();
    Gesture origin,drop,swipe;
    Observation pane;MapFrame picture;SlotSample before;
    int evidence,normal,changed,cooling,token,identified;
    long returned,afterDrop,lastCooling;
    bool aiming,highlight;
    PointF center,cancel;
    readonly CardIdentity identity=new CardIdentity();
    bool IsToken{get{return identity.HasSymbolEvidence?identity.IsToken:token>=2||token>0&&token*2>=evidence;}}
    public bool Active{get{return origin!=null;}}
    public string Name{get{var v=identity.Best;return v==null?"":v.Text;}}
    public void Reset(){waiting.Clear();ClearCurrent();identity.Forget();}
    void ClearCurrent(){
        origin=drop=swipe=null;pane=null;picture=null;before=null;identity.Reset();
        evidence=normal=changed=cooling=token=identified=0;
        returned=afterDrop=lastCooling=0;aiming=highlight=false;center=cancel=PointF.Empty;
    }
    static bool Near(PointF a,PointF b,double d){
        return !b.IsEmpty&&Math.Abs(a.X-b.X)<d&&Math.Abs(a.Y-b.Y)<d;
    }
    void Finish(){
        if(drop==null||pane==null||evidence==0||(!aiming&&swipe==null&&
           (normal<2||changed<2&&cooling<2))||aiming&&swipe==null){ClearCurrent();return;}
        var e=Candidate();ClearCurrent();emit(e);
    }
    Entry Candidate(bool awaitingCooldown=false){
        var label=identity.Best;
        string name=label==null?"待识别":label.Text;
        var t=swipe??drop;
        var pin=Placement.Capture(pane,drop,swipe,picture);
        if(swipe!=null&&Near(drop.Up,center,65*pane.S)){
            pin.Mark(center.X/pane.W,center.Y/pane.H);
            if(!Near(swipe.Down,center,19*pane.S))pin.direction=Placement.Swipe(new Gesture{Down=center,Up=swipe.Up});
        }
        // A very short drag may show its name for just one frame. Only
        // accept that reading when the summon mark, raised slot AND a
        // two-sample cooldown all agree. Deferred candidates can be
        // emitted solely through the same cooldown check below.
        bool verifiedToken=label!=null&&label.Token&&label.Confidence>=.96f&&
            swipe==null&&before!=null&&!before.Cooling&&before.SlotIndex>=0&&
            (label.Aligned&&before.RaisedSlot==before.SlotIndex||
            identity.SwitchedToken&&before.RaisedSlot<0)&&(awaitingCooldown||cooling>=2);
        bool review=label==null||label.Review&&!(verifiedToken&&identity.SwitchedToken)||label.Confidence<.78||
            (identified==0&&label.Count<2&&!verifiedToken)||pin.direction=="unknown";
        string why=swipe!=null?"选向滑动与放置位置匹配":cooling>=2?"卡片进入冷却，单次放置":"卡槽已更换，单次放置";
        var e=Entry.Make(t.Time,"deploy",name,"增强",why,review);
        e.placement=pin;e.inputAt=t.End;
        e.kind=IsToken?"summon":identified==0?"item":null;
        if(IsToken)e.detail="召唤标志 · "+why;
        return e;
    }
    // A new press is never proof of the preceding deployment. Keep the
    // earlier token's evidence separate until ITS slot goes on cooldown.
    // If the player retries this same slot, the later cooldown cannot be
    // attributed to the earlier drag. Drop that pending candidate.
    static bool SameSlot(Waiting w,float x){
        return (int)((w.Width-x)/w.Pitch)==w.Slot;
    }
    bool CanInspectAfterDrop {
        get {return IsToken||identified==0&&highlight&&identity.Best!=null&&
            !identity.Best.Review&&identity.Best.Count>=2&&identity.Best.Confidence>=.91f;}
    }
    void Defer(Gesture next){
        if(drop==null||pane==null||aiming||!cancel.IsEmpty||!(next.Press?IsToken:CanInspectAfterDrop)||
           before==null||before.Cooling||before.Bench==null||before.SlotIndex<0||
           before.Pitch<=0||next.Begin-drop.End>620||next.Begin<drop.End||
           next.Press&&before.For(next.Down.X).SlotIndex==before.SlotIndex)return;
        if(waiting.Count==3)waiting.RemoveAt(0);
        var label=identity.Best;
        bool spent=!next.Press&&label!=null&&label.Count>=2&&!label.Review&&label.Confidence>=.9f&&
            before.RaisedSlot==before.SlotIndex&&before.SlotIndex>0;
        waiting.Add(new Waiting{Candidate=Candidate(true),AfterTap=!next.Press,Slot=before.SlotIndex,Cooling=cooling,
            Original=spent?before:null,
            End=drop.End,Last=Math.Max(drop.End,lastCooling),Width=before.Width,Height=before.Height,Pitch=before.Pitch});
    }
    // A short drag can finish before the first panel reaches the queue.
    // Only claim that late panel if the raised card unambiguously matches
    // the first press. The next press still starts a clean identity vote.
    bool LatePanel(long ms,Observation o,SlotSample stamp,Gesture next,Rec reader){
        if(drop==null||pane!=null||swipe!=null||aiming||o==null||o.Selected||
           !o.Center.IsEmpty||!o.CancelAt.IsEmpty||stamp==null||stamp.Bench==null||
           !stamp.Token||ms<drop.End||ms-drop.End>110||next.Begin<drop.End||
           stamp.Width!=drop.Time.Width||stamp.Height!=drop.Time.Height)return false;
        var old=stamp.For(origin.Down.X);
        if(old.Cooling||old.SlotIndex<0||old.RaisedSlot!=old.SlotIndex||
           old.SlotIndex==stamp.For(next.Down.X).SlotIndex)return false;
        identity.Observe(o,true,ms,reader,true,old.SlotIndex,old.RaisedSlot);
        pane=o;picture=o.Map;before=old;token=evidence=1;identified=o.MapOnly?0:1;
        return true;
    }
    // A consumable can leave the bench entirely without turning red.
    // Require two matching views of its replacement, a stable neighbour
    // and an ordinary battlefield. Do not use this across another press.
    static bool Spent(Waiting w,long ms,SlotSample card){
        if(ms-w.End<100)return false;
        if(w.Original.Similarity(card)>=.40||
           w.Original.Bench[w.Slot-1].Similarity(card.Bench[w.Slot-1])<.76){
            w.Replacement=null;return false;
        }
        if(w.Replacement==null||w.Replacement.Similarity(card)<.78){
            w.Replacement=card;w.ReplacementAt=ms;return false;
        }
        return ms-w.End>=185&&ms-w.ReplacementAt>=40;
    }
    void ConfirmWaiting(long ms,SlotSample stamp,Observation panel,int phase){
        for(int i=waiting.Count-1;i>=0;i--){
            var w=waiting[i];
            if(ms-w.End>620){waiting.RemoveAt(i);continue;}
            if(w.AfterTap&&panel!=null&&(!panel.Center.IsEmpty||!panel.CancelAt.IsEmpty)){
                waiting.RemoveAt(i);continue;
            }
            if(stamp==null||stamp.Bench==null||w.Slot>=stamp.Bench.Length||
               stamp.Width!=w.Width||stamp.Height!=w.Height||
               Math.Abs(stamp.Pitch-w.Pitch)>w.Pitch*.035||ms-w.Last<8)continue;
            var card=stamp.Bench[w.Slot];
            if(w.AfterTap&&w.Original!=null&&!card.Cooling&&stamp.RaisedSlot<0&&
               phase==8&&panel==null&&Spent(w,ms,card)){
                waiting.RemoveAt(i);
                w.Candidate.detail="放置后原卡槽已更换，邻卡保持不变";
                emit(w.Candidate);continue;
            }
            if(!card.Cooling||stamp.RaisedSlot==w.Slot)continue;
            w.Last=ms;
            if(++w.Cooling<2)continue;
            waiting.RemoveAt(i);
            w.Candidate.detail=(w.Candidate.kind=="summon"?"召唤标志 · ":"")+"原卡槽进入冷却";
            emit(w.Candidate);
        }
    }
    // Return true only while the card interaction owns this sample.
    public bool Feed(long ms,Observation o,SlotSample stamp,int phase,bool held,List<Gesture> input,Rec reader){
        bool used=Active;
        if(input!=null)foreach(var g in input){
            // A queued frame can carry a cancel AND the next card press.
            // Consume the veto here without discarding the remaining gestures.
            if(g.Cancel){waiting.RemoveAll(w=>w.AfterTap);ClearCurrent();used=true;continue;}
            if(g.Press){
                if(drop!=null&&swipe==null&&pane!=null&&Near(g.Down,drop.Up,92*pane.S)&&aiming)continue;
                for(int i=waiting.Count-1;i>=0;i--){
                    if(SameSlot(waiting[i],g.Down.X))waiting.RemoveAt(i);
                    else waiting[i].AfterTap=false;
                }
                if(LatePanel(ms,o,stamp,g,reader))o=null;
                if(drop!=null&&(swipe!=null||cooling>=2||changed>=2))Finish();
                else Defer(g);
                ClearCurrent();origin=g;identity.Begin(g);used=true;continue;
            }
            if(!Active)continue;
            if(g.Time==null){ClearCurrent();used=true;continue;}
            if(drop==null){
                var w=g.Time.Width;var h=g.Time.Height;double s=Math.Min(h/580.0,w/1031.0);
                if(w<=0||h<=0||g.Up.Y>=h*.846||g.Up.Y<=h*.025||g.Length<52*s||g.Down.Y-g.Up.Y<24*s){
                    ClearCurrent();used=false;continue;
                }
                drop=g;afterDrop=ms;
            }else{
                double s=Math.Min(drop.Time.Width/1031.0,drop.Time.Height/580.0);
                // Pressing the cancel button is a veto even if the cursor
                // moves away before release, or a previous swipe fell short.
                if(Near(g.Down,cancel,34*s)||(Near(g.Down,cancel,60*s)&&Near(g.Up,cancel,62*s))||
                   (normal==0&&Near(g.Up,center,31*s))){
                    ClearCurrent();used=true;continue;
                }
                if(swipe!=null){Finish();used=false;continue;}
                // Players often tap pause or speed immediately after dropping
                // a token. Keep collecting proof of cooldown or slot change.
                // Never bypass a visible aim/cancel prompt.
                if(!aiming&&cancel.IsEmpty&&g.Length<38*s&&
                    Math.Min(g.Down.X,g.Up.X)>drop.Time.Width-190*s&&Math.Max(g.Down.Y,g.Up.Y)<90*s)continue;
                // A field tap may arrive before the first cooldown frame.
                // Pass it on for skill/retreat matching and require two
                // cooldown samples on the original card to credit the drop.
                if(!aiming&&cancel.IsEmpty&&CanInspectAfterDrop&&g.Length<38*s&&
                   (o==null||o.Center.IsEmpty&&o.CancelAt.IsEmpty)&&
                   g.Begin>=drop.End&&g.Down.Y<drop.Time.Height*.805){
                    if(cooling>=2)Finish();else {Defer(g);ClearCurrent();}
                    used=false;continue;
                }
                if(g.Length<38*s||Near(g.Up,center,31*s)||(!aiming&&!Near(g.Down,drop.Up,136*s))){
                    bool selected=!aiming&&o!=null&&o.Selected&&g.Length<38*s;
                    ClearCurrent();used=!selected;continue;
                }
                swipe=g;
            }
        }
        if(waiting.Count!=0)ConfirmWaiting(ms,stamp,o,phase);
        if(!Active)return used;
        if(stamp!=null)stamp=stamp.For(origin.Down.X);
        if(drop==null&&!held&&ms-origin.Begin>1800){ClearCurrent();return false;}
        bool board=phase==8||stamp!=null&&stamp.Normal;
        if(drop!=null&&o!=null&&o.Selected&&board&&!o.Token&&o.Center.IsEmpty){
            if(swipe!=null||changed>=2||cooling>=2)Finish();else ClearCurrent();return false;
        }
        if(o!=null&&(!o.Selected||o.Token||phase==4||drop==null)){
            bool symbol=o.Token||stamp!=null&&stamp.Token;
            if(drop==null||ms-drop.End<155||swipe==null&&!o.Center.IsEmpty)
                identity.Observe(o,symbol,ms,reader,drop!=null,stamp==null?-1:stamp.SlotIndex,stamp==null?-1:stamp.RaisedSlot);
            if(stamp!=null&&identity.IsResidualSlot(stamp.SlotIndex,stamp.RaisedSlot,ms)&&o.Center.IsEmpty)return true;
            if(symbol)token++;
            evidence++;if(!o.MapOnly)identified++;
            if(!o.MapOnly||pane==null)pane=o;
            if(o.Map!=null&&(picture==null||drop==null&&!o.Facing))picture=o.Map;
            highlight|=o.Green;
            if(!o.Center.IsEmpty){center=o.Center;aiming=true;}
            if(!o.CancelAt.IsEmpty)cancel=o.CancelAt;
        }
        if(drop==null){
            if(stamp!=null&&o!=null&&!stamp.Cooling)before=stamp;
            return true;
        }
        // A short drag can fit between two captures. Its last raised frame
        // is still a valid pre-deployment baseline, unlike a returned deck.
        if(before==null&&stamp!=null&&o!=null&&stamp.Token&&stamp.SlotIndex>=0&&
           stamp.RaisedSlot==stamp.SlotIndex&&!stamp.Cooling&&ms-drop.End<=100)before=stamp;
        // The dimmed HUD may also report phase 2 while simply holding an
        // undirected token. Require actual visual aim evidence.
        if(o!=null&&(phase==2&&!o.Token&&o.Facing||!o.Center.IsEmpty))aiming=true;
        if(o!=null&&o.Facing&&ms-drop.End>=20&&!o.Green&&!o.MapOnly)aiming=true;
        if(o==null&&board&&ms>=drop.End+8){
            if(normal++==0)returned=ms;
            if(stamp!=null){
                if(stamp.Cooling&&(before==null||!before.Cooling)&&(cooling==0||ms-lastCooling>=8)){
                    cooling++;lastCooling=ms;
                }
                if(before!=null&&before.Similarity(stamp)<.43)changed++;
            }
        }else if(o!=null){normal=0;returned=0;changed=cooling=0;}
        if(swipe!=null&&o==null&&phase!=2&&phase!=4&&ms>=swipe.End+42&&(normal>=1||ms>=swipe.End+110)){
            Finish();return true;
        }
        if(swipe==null&&!aiming&&normal>=2&&!held&&ms-returned>=80&&ms-drop.End>=145&&
           (cooling>=2||changed>=2&&(highlight||IsToken||identified>=2))){
            Finish();return true;
        }
        if(ms-afterDrop>860&&o==null&&phase!=2&&phase!=4){ClearCurrent();return false;}
        if(ms-origin.Begin>60000){ClearCurrent();return false;}
        return true;
    }
}
}
