using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace RulerPlus {
internal sealed class Clock {
    public int Elapsed,Logical,Total,Width,Height; public long Seen; public bool Running;
    public string State;
    public static string Show(int f) {
        return string.Format("{0:00}:{1:00}:{2:00}",f/1800,f/30%60,f%30);
    }
    public static Clock Manual(int f){return new Clock{Elapsed=f,Logical=f%30,Total=30};}
}
internal sealed class Entry {
    public int id,elapsed_frames,logical_frame,total_frames_in_cycle;
    public string @operator,action,source,detail,kind;
    public bool review,charged;
    public Placement placement;
    public string Place(FieldGrid grid){return action!="deploy"?"—":placement==null?"未定位":placement.Place(grid);}
    [ScriptIgnore] public string Facing{get{return action!="deploy"?"—":placement==null?"未记录":placement.Facing;}}
    public string Location(FieldGrid grid){return placement==null?"":placement.Summary(grid);}
    [ScriptIgnore] public bool linked;
    // Distinct actions can share a game frame while paused. Confirmation
    // may arrive out of order, so use the release time only in memory.
    [ScriptIgnore] internal long inputAt;
    public static readonly Dictionary<string,string> Labels=new Dictionary<string,string>{
        {"deploy","部署"},{"skill","开技能"},{"stop_skill","关技能"},{"retreat","撤退"}};
    [ScriptIgnore] public string Caption {get{return action=="deploy"&&kind=="summon"?"部署召唤物":action=="deploy"&&kind=="item"?"放置道具":charged&&action=="skill"?"蓄力 / 充能":Labels.ContainsKey(action)?Labels[action]:"技能待辨";}}
    public static Entry Make(Clock t,string kind,string name,string origin,string why,bool verify) {
        return new Entry {elapsed_frames=t.Elapsed,logical_frame=t.Logical,total_frames_in_cycle=t.Total,
            action=kind,@operator=name,source=origin,detail=why,review=verify};
    }
    public static Entry FromLog(string line) {
        if(!line.Contains("timeline event accepted:"))return null;
        Match m=Regex.Match(line,@"timeline event accepted: elapsed=(\d+) frame=(\d+)/(\d+) action=(Deploy|Retreat|Skill|StopSkill) operator='(.*)'");
        if(!m.Success)return null;
        var t=new Clock{Elapsed=int.Parse(m.Groups[1].Value),Logical=int.Parse(m.Groups[2].Value),Total=int.Parse(m.Groups[3].Value)};
        string action=m.Groups[4].Value;
        return Make(t,action=="StopSkill"?"stop_skill":action.ToLowerInvariant(),m.Groups[5].Value,"原版","费用尺已确认",false);
    }
    public Entry Clone(){var e=(Entry)MemberwiseClone();if(placement!=null)e.placement=placement.Copy();return e;}
}
internal sealed class RunFile {
    public int format_version=2;
    const int CurrentFormat=2;
    const string UpgradeMessage="此记录由更新版本创建，请升级程序后再编辑。";
    // Optional metadata on a battle log, never copied to a Next Step axis.
    public string result,ended_at;
    public int end_frames,omitted_images;
    public FieldGrid grid;
    public string mapPhoto;
    const int Limit=32000000;
    static JavaScriptSerializer Serializer(){return new JavaScriptSerializer{MaxJsonLength=Limit,RecursionLimit=16};}
    public RunFile Reference(){
        return new RunFile{grid=grid==null?null:grid.Copy(),mapPhoto=mapPhoto,omitted_images=omitted_images,events=events.Where(e=>!e.review).Select(e=>e.Clone()).ToList()};
    }
    public List<Entry> events=new List<Entry>();
    public int NextId(){return events.Select(e=>e.id).DefaultIfEmpty(0).Max()+1;}
    public void Sort(){events=events.OrderBy(e=>e.elapsed_frames).ThenBy(e=>e.inputAt>0?e.inputAt:long.MaxValue).ThenBy(e=>e.id).ToList();}
    // Match at most one original and one independent observation. Never apply a
    // time-only debounce to different clicks, even when the battle clock is paused.
    public void Add(Entry e) {
        if(e.action=="deploy"&&e.source=="增强"&&e.@operator!="待识别"){
            var same=events.LastOrDefault(v=>v.action=="deploy"&&v.@operator==e.@operator&&
                v.elapsed_frames==e.elapsed_frames&&v.source=="增强"&&
                (e.inputAt<=0||v.inputAt<=0||e.inputAt==v.inputAt)&&
                (e.placement==null||v.placement==null||v.placement.Near(e.placement)));
            if(same!=null){
                if(same.placement==null||(e.placement!=null&&
                   ((same.placement.direction=="unknown"||same.placement.direction=="none")&&e.placement.direction!="unknown"&&e.placement.direction!="none"))){
                    same.placement=e.placement;
                }
                if(same.review&&!e.review){same.review=false;same.detail=e.detail;}
                return;
            }
        }
        bool original=e.source=="原版";
        var other=events.Where(v=>(original||e.source=="增强")&&!v.linked && v.source==(original?"增强":"原版")
            && (v.@operator==e.@operator||v.@operator=="待识别"||e.@operator=="待识别")
            && (v.action==e.action || ((v.action=="skill"||v.action=="stop_skill")&&(e.action=="skill"||e.action=="stop_skill")))
            && Math.Abs(v.elapsed_frames-e.elapsed_frames)<=12)
            .OrderBy(v=>Math.Abs(v.elapsed_frames-e.elapsed_frames)).FirstOrDefault();
        if(other!=null) {
            var raw=original?e:other;var aux=original?other:e;
            Entry joint=raw.Clone();joint.charged=aux.charged&&raw.action=="skill";
            if(joint.action=="deploy"&&aux.placement!=null){joint.placement=aux.placement.Copy();joint.kind=aux.kind;}
            joint.id=other.id;joint.linked=true;joint.source="双路";joint.detail=aux.detail+" · 原版确认";
            if(joint.@operator=="待识别")joint.@operator=aux.@operator;
            if(raw.action!=aux.action&&!aux.review) {
                joint.review=true;joint.detail="开关判断有分歧，请核对 · "+aux.detail;
            }
            events[events.IndexOf(other)]=joint;
        } else {e.id=NextId();events.Add(e);}
        Sort();
    }
    public static RunFile Load(string path) {
        if(new FileInfo(path).Length>Limit)throw new InvalidDataException("时间轴文件过大");
        var file=Serializer().Deserialize<RunFile>(File.ReadAllText(path));
        if(file==null)throw new InvalidDataException("无效时间轴");
        if(file.format_version>CurrentFormat)throw new InvalidDataException(UpgradeMessage);
        if(file.events==null||file.events.Count>10000)throw new InvalidDataException("无效时间轴");
        if(BattleWatch.Caption(file.result)=="")file.result=file.ended_at=null;
        if(file.grid!=null&&!file.grid.Valid())file.grid=null;
        if(file.grid==null||!file.grid.paused||file.mapPhoto!=null&&file.mapPhoto.Length>MapFrame.CalibrationChars)file.mapPhoto=null;
        int i=0;
        foreach(var e in file.events){
            if(e==null||e.elapsed_frames<0||e.elapsed_frames>9999999||string.IsNullOrWhiteSpace(e.@operator)
                ||e.action==null||!Entry.Labels.ContainsKey(e.action))throw new InvalidDataException("操作条目格式不正确");
            if(e.source==null)e.source="导入";
            if(e.action!="deploy")e.placement=null;
            if(e.action!="deploy"||(e.kind!="item"&&e.kind!="summon"))e.kind=null;
            if(e.placement!=null)e.placement.Check();
            e.id=++i;
        }
        file.Sort();return file;
    }
    public static RunFile Latest(string folder,out string path,out int skipped){
        skipped=0;path=null;
        foreach(string file in Directory.GetFiles(folder,"*.json").OrderByDescending(x=>File.GetLastWriteTimeUtc(x))){
            try{
                var loaded=Load(file);
                if(loaded.events.Count==0&&loaded.result==null)continue;
                path=file;return loaded;
            }catch(Exception){skipped++;}
        }
        return new RunFile();
    }
    // Keep the file readable even on unusually long runs. Reserve space
    // for all actions and anchors first, then fit thumbnails in order.
    string Encode(out List<Placement> skipped) {
        skipped=new List<Placement>();
        if(events.Count>10000)throw new InvalidDataException("操作超过一万条，请分段保存");
        var ser=Serializer();
        long size=events.Sum(v=>v.placement==null||v.placement.photo==null?0L:v.placement.photo.Length);
        if(size==0||size+events.Count*1536L+500000<Limit){
            try{
                string all=ser.Serialize(this);
                if(Encoding.UTF8.GetByteCount(all)<=Limit)return all;
            }catch(InvalidOperationException){if(size==0)throw;}
        }
        var copy=(RunFile)MemberwiseClone();
        copy.events=events.Select(e=>e.Clone()).ToList();
        foreach(var e in copy.events)if(e.placement!=null)e.placement.photo=null;
        int remain=Limit-Encoding.UTF8.GetByteCount(ser.Serialize(copy))-128;
        for(int i=0;i<events.Count;i++){
            var p=events[i].placement;
            if(p==null||p.photo==null)continue;
            if(p.photo.Length>remain){skipped.Add(p);continue;}
            remain-=p.photo.Length;copy.events[i].placement.photo=p.photo;
        }
        copy.omitted_images+=skipped.Count;
        string json=ser.Serialize(copy);
        if(Encoding.UTF8.GetByteCount(json)>Limit)throw new InvalidDataException("记录文件超过 32 MB");
        return json;
    }
    public RunFile Snapshot(){
        return new RunFile{format_version=format_version,result=result,ended_at=ended_at,end_frames=end_frames,
            omitted_images=omitted_images,grid=grid==null?null:grid.Copy(),mapPhoto=mapPhoto,
            events=events.Select(e=>e.Clone()).ToList()};
    }
    public int Save(string path) {
        if(format_version>CurrentFormat)throw new InvalidDataException(UpgradeMessage);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            format_version=CurrentFormat;
            List<Placement> skipped;
            string json=Encode(out skipped);
            File.WriteAllText(tmp,json,new UTF8Encoding(false));
            if(File.Exists(path))File.Replace(tmp,path,null);else File.Move(tmp,path);
            foreach(var p in skipped)p.photo=null;
            omitted_images+=skipped.Count;
            return skipped.Count;
        }finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
}
internal class Gesture {
    public int Context;public bool Cancel,Press;public long Begin,End; public PointF Down,Up;public Clock Time;
    public double Length {get{return Math.Sqrt(Math.Pow(Down.X-Up.X,2)+Math.Pow(Down.Y-Up.Y,2));}}
}
internal sealed class Tracker {
    class Selection {
        public string Name="";public float Confidence;public long First,Last;public int Count;
        public bool Facing,Green,WasHolding; public Observation Control,LastImage;
        public MapFrame Frame;public bool HasPanel,Aiming;public int TextHits;public PointF Center,CancelAt;
        public int Returns;public long FirstReturn;
        public long ControlAt,MissingSince;public int Missed;
        public Observation ClickControl;public Gesture Click;
        public Dictionary<string,double> Votes=new Dictionary<string,double>();
    }
    Selection sel;
    readonly List<Gesture> recent=new List<Gesture>(); readonly Action<Entry> emit;
    public Tracker(Action<Entry> output){emit=output;}
    public void Reset(){sel=null;recent.Clear();}
    public void Mouse(Gesture g){
        if(g.Cancel){Reset();return;}
        // During a confirmed tap READY may disappear one frame before the
        // retreat glyph. Save the evidence at release, scoped to this tap.
        var c=sel==null?null:sel.Control;
        if(c!=null&&c.Selected&&c.CanActivate&&!c.Token&&!c.MapOnly&&
           (c.IconMatch||c.ReadyText||c.ChargeText||c.StopMarker)&&
           g.Time!=null&&g.Begin>=sel.First&&g.End-sel.ControlAt<=125&&
           g.Length<40*c.S&&c.SkillHit(g.Down)&&c.SkillHit(g.Up)){
            sel.ClickControl=c;sel.Click=g;
        }
        recent.Add(g);if(recent.Count>48)recent.RemoveAt(0);
    }
    public bool LowButton(Gesture press){
        var c=sel==null?null:sel.Control;
        return c!=null&&c.Selected&&c.CanActivate&&!c.Token&&!c.MapOnly&&
            sel.Missed==0&&press.Begin>=sel.First&&press.Begin-sel.ControlAt<=160&&
            (c.StopMarker||c.IconMatch&&c.Button.Y>c.H*.78)&&c.SkillHit(press.Down);
    }
    static bool Card(Gesture g,Observation img){
        return g.Down.Y>=img.H*.765&&g.Up.Y<img.H*.827&&g.Up.Y>img.H*.037&&
           g.Up.X>img.Origin+110*img.S&&g.Length>60*img.S&&g.Down.Y-g.Up.Y>26*img.S;
    }
    public string Current{get{return sel==null?"":sel.Name;}}
    static bool Near(PointF p,PointF q,double radius){
        return !q.IsEmpty&&Math.Abs(p.X-q.X)<radius&&Math.Abs(p.Y-q.Y)<radius;
    }
    static bool CancelHit(Selection a,Gesture g){
        double s=a.LastImage.S;
        return (Near(g.Down,a.CancelAt,59*s)&&Near(g.Up,a.CancelAt,64*s))||
            (Near(g.Up,a.Center,32*s)&&(a.Facing||a.Aiming));
    }
    public void See(long ms,Observation o,string name,float confidence,bool held,int phase=0){
        // Do not equate a missing HP panel with a completed placement. The
        // player may still be choosing a facing direction or about to cancel.
        if(sel!=null&&sel.Control==null){
            var image=sel.LastImage;
            var card=recent.FirstOrDefault(g=>g.End>=sel.First-70&&Card(g,image));
            if(card!=null){
                var follow=recent.FirstOrDefault(g=>g!=card&&g.Begin>=card.End-5);
                if(follow!=null&&(follow.Length<40*image.S||CancelHit(sel,follow)||Card(follow,image)&&!sel.Aiming&&!sel.Facing&&
                    Math.Abs(follow.Down.X-card.Up.X)+Math.Abs(follow.Down.Y-card.Up.Y)>178*image.S)){
                    // A tap after dropping a card cancels, even when the panel
                    // detector missed every facing frame. Never reuse its drop.
                    recent.Remove(card);
                    if(!Card(follow,image)||CancelHit(sel,follow))recent.Remove(follow);
                    sel=null;
                    if(o==null||o.Facing||phase==2)return;
                }else{
                    if(phase==2||(o!=null&&o.Facing&&ms>=card.End-4))sel.Aiming=true;
                    // A confirmed chooser without an HP crop is still open.
                    if(o==null&&phase==2){sel.Last=ms;sel.Missed=0;return;}
                    if(o==null&&phase==8){
                        if(sel.Returns++==0)sel.FirstReturn=ms;
                    }else if(phase==2||phase==4||o!=null)sel.Returns=0;
                    if(o==null&&follow==null){
                        if(phase==4||held){sel.Last=ms;sel.Missed=0;return;}
                        if((sel.Returns<2||ms-sel.FirstReturn<90||ms-card.End<155)&&
                            ms-Math.Max(card.End,sel.Last)<810)return;
                        if(sel.Aiming||sel.Facing||sel.Returns<2){recent.Remove(card);sel=null;return;}
                        // Confirmed return to normal play without an aiming state.
                        Close(ms);return;
                    }
                }
            }
        }
        // A player can already be inspecting the next unit before the old
        // panel has been absent for a full debounce interval.
        if(sel!=null&&sel.Control==null&&o!=null&&o.Selected&&(sel.Facing||sel.Green))Close(ms);
        if(sel!=null&&o!=null&&sel.Control!=null){
            var c=sel.Control;
            bool moved=c.Selected&&o.Selected&&
                (Math.Abs(c.Retreat.X-o.Retreat.X)>44*o.S||Math.Abs(c.Retreat.Y-o.Retreat.Y)>44*o.S);
            bool nextCard=(o.Green||o.Facing)&&!o.Selected&&!o.Ready;
            if(moved||nextCard)Close(ms);
        }
        if(sel!=null&&o!=null&&sel.Control!=null&&o.Button.X>0
            && (sel.Name==name||name=="") && ms-sel.ControlAt<420){
            var prior=sel.Control;
            bool toggled=(prior.Stop&&o.Ready)||(prior.Ready&&o.Stop)||
                (prior.StopMarker&&!o.Stop&&o.Selected);
            var g=recent.LastOrDefault();
            if(toggled&&g!=null&&g.End>=sel.First&&g.End>=ms-300&&g.End<=ms&&prior.SkillHit(g.Up)){
                // A confirmed button change may occur without a closed panel.
                Close(ms);
            }
        }
        if(o==null){
            if(sel!=null){
                if(sel.Missed++==0)sel.MissingSince=ms;
                if(sel.Missed>=2&&ms-sel.Last>=64)Close(ms);
            }
            return;
        }
        // A switch to a different operator is a session boundary. A single weak
        // text sample cannot replace an established name.
        if(sel!=null&&ms-sel.Last>260&&sel.Missed>0)Close(ms);
        if(sel!=null&&name!=""&&name!=sel.Name&&sel.Name!=""&&confidence>=.9f
            && (sel.Confidence<.76f || Different(sel.Name,name) || sel.Missed>0))Close(ms);
        if(sel==null)sel=new Selection{First=ms};
        var a=sel;
        a.Missed=0;a.MissingSince=0;a.Count++;a.Last=ms;a.Facing|=o.Facing;a.Green|=o.Green;a.WasHolding|=held;
        a.LastImage=o;
        a.HasPanel|=!o.MapOnly;a.Aiming|=phase==2;
        if(!o.Center.IsEmpty&&(a.Center.IsEmpty||!o.CancelAt.IsEmpty))a.Center=o.Center;
        if(!o.CancelAt.IsEmpty)a.CancelAt=o.CancelAt;
        if(o.Map!=null&&(!o.Facing||a.Frame==null))a.Frame=o.Map;
        if(name!=""){
            if(o.MapOnly&&o.ReadLabel&&confidence>=.92f)a.TextHits=name==a.Name?a.TextHits+1:1;
            double v;a.Votes.TryGetValue(name,out v);a.Votes[name]=v+confidence*confidence;
            a.Name=a.Votes.OrderByDescending(z=>z.Value).First().Key;
            if(a.Name==name)a.Confidence=Math.Max(a.Confidence,confidence);
        }
        if(o.Button.X>0||o.Selected) {
            if(a.Control!=null&&o.Button.X>0&&Math.Abs(a.Control.Button.X-o.Button.X)<40*o.S&&ms-a.ControlAt<=160) {
                o.Charge|=a.Control.Charge;
                if(!a.Control.StopMarker)o.Stop|=a.Control.Stop&&!o.Ready;
                o.IconMatch|=a.Control.IconMatch;
                if(!o.Selected&&a.Control.Selected)o.Retreat=a.Control.Retreat;
            }
            a.Control=o;a.ControlAt=ms;
        }
    }
    static bool Different(string x,string y){
        if(x.Length!=y.Length)return true;
        int n=0;for(int i=0;i<x.Length;i++)if(x[i]!=y[i])n++;return n>=Math.Min(2,x.Length);
    }
    public void Close(long ms){
        var a=sel;sel=null;if(a==null)return;
        var img=a.LastImage;var c=a.Control;double s=img.S;
        string name=string.IsNullOrEmpty(a.Name)?"待识别":a.Name;
        bool weak=a.Confidence<.78f;
        long end=Math.Min(ms,a.MissingSince>0?Math.Min(a.Last+190,a.MissingSince+24):a.Last+125);
        var taps=recent.Where(g=>g.End>=a.First-70&&g.End<=end&&g.Time!=null).ToList();
        Gesture last=taps.LastOrDefault();
        if(last==null||ms-a.Last>650)return;
        if(c!=null&&c.Selected&&!c.CanActivate&&!c.Token&&!c.MapOnly&&
           a.Click==last&&a.Last-last.End<=140&&Near(c.Retreat,a.ClickControl.Retreat,28*s)&&
           (c.Button.IsEmpty||Near(c.Button,a.ClickControl.Button,32*s)))c=a.ClickControl;
        if(c!=null&&a.Last-a.ControlAt<450){
            // Match the actual control, not just the last mouse-up before close.
            // A short click may finish before the first visible panel frame.
            // In that case require a preceding selection tap, except for the
            // independently recognized red retreat glyph.
            var button=taps.LastOrDefault(g=>
                g.End>=a.Last-440&&g.Begin>=a.First-175&&g.Length<70*s&&
                ((c.RetreatHit(g.Up)&&c.RetreatHit(g.Down)&&g.End>=a.First-46)||
                 (c.CanActivate&&c.SkillHit(g.Down)&&c.SkillHit(g.Up)&&
                  (g.Down.Y<img.H*.80||c.StopMarker||(c.Button.Y>img.H*.78&&c.IconMatch))&&
                  (g.End>=a.First+6||(c.StopMarker&&g.End>=a.First-45)||recent.Any(t=>t.End<=g.Begin&&g.Begin-t.End<260&&t.Length<70*s)))));
            if(button!=null){
                bool retreat=c.RetreatHit(button.Up);
                var e=Entry.Make(button.Time,retreat?"retreat":c.Stop?"stop_skill":"skill",name,"增强",
                    retreat?"撤退图标与点击位置匹配":c.Stop?"停止标记及技能点击":
                    c.Charge?"蓄力或充能标记及技能点击":"就绪标记及技能点击",weak);
                e.inputAt=button.End;
                e.charged=!retreat&&!c.Stop&&c.Charge;
                emit(e);recent.Remove(button);return;
            }
            if(c.Selected||c.Ready||!a.Facing&&!a.Green)return;
        }
        // A card drag is identified by its start, never by the direction of
        // the initial swipe into the field. A following swipe selects facing.
        taps=recent.Where(g=>g.End>=a.First-70&&g.End<=ms+4&&g.Time!=null).ToList();
        Func<Gesture,bool> swipe=g=>g.Down.Y<img.H*.85&&g.Down.X>img.Origin+130*s&&g.Length>=40*s;
        Gesture card=taps.FirstOrDefault(g=>Card(g,img));
        // The first mouse-up fixes the position even if the second swipe
        // starts slightly off-centre or finishes outside the battlefield.
        Gesture facing=null;
        if(card!=null){
            facing=taps.LastOrDefault(g=>g!=card&&g.Begin>=card.End-5&&swipe(g)&&
                (a.Facing||a.Aiming||Math.Abs(g.Down.X-card.Up.X)+Math.Abs(g.Down.Y-card.Up.Y)<178*s));
            if(facing==null&&taps.Any(g=>g!=card&&g.Begin>=card.End&&g.Length<40*s)){
                // Cancel in the centre of the facing diamond.
                if(a.Facing)return;
            }
        }else if(a.Facing||a.Aiming){
            facing=taps.LastOrDefault(swipe);
        }
        Gesture finish=facing??card;
        if(finish==null||finish.End<a.Last-620)return;
        if(facing!=null&&(CancelHit(a,facing)||
            taps.Any(g=>g!=facing&&g.Begin>=facing.End-4&&Near(g.Up,a.CancelAt,57*s)&&Near(g.Down,a.CancelAt,57*s)))){
            recent.Remove(facing);if(card!=null)recent.Remove(card);return;
        }
        if(facing==null&&(card==null||a.Facing||a.Aiming||a.Returns<2||
            ms-a.FirstReturn<90||ms-card.End<155||!a.Green||taps.Any(g=>g!=card&&g.Begin>=card.End-5)))return;
        if(facing!=null&&!a.Facing&&!a.Aiming&&(!a.Green||card==null))return;
        var place=Placement.Capture(img,card,facing,a.Frame);
        // Lock a near-edge drop to the actual projection of the tile centre.
        // A distant or missing diamond can never rewrite the drop.
        if(facing!=null&&Near(card==null?facing.Down:card.Up,a.Center,62*s)){
            place.Mark(a.Center.X/img.W,a.Center.Y/img.H);
            if(!Near(facing.Down,a.Center,19*s))place.direction=Placement.Swipe(new Gesture{Down=a.Center,Up=facing.Up});
        }

        bool pending=weak||(!a.HasPanel&&a.TextHits<2)||place.direction=="unknown";
        string why=facing!=null?(card!=null?"卡片落点与朝向滑动":"从朝向滑动起点推算落点"):
            "已返回战场，单次放置无选向";
        if(!a.HasPanel)why=pending?"无生命条物件，请核对名称和落点":"物件名称与放置位置";
        var result=Entry.Make(finish.Time,"deploy",name,"增强",why,pending);
        result.placement=place;result.inputAt=finish.End;
        emit(result);
        if(card!=null)recent.Remove(card);
        if(facing!=null)recent.Remove(facing);
    }
}
}
