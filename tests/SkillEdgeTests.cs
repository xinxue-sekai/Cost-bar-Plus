using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Threading;
using RulerPlus;

// Feed the normal queued recognizer without a running game, OS input, or user
// screenshots. Synthetic panels have no name image, so entries must be marked
// for review. The tests check the action and exact original release time.
class SkillEdgeTests {
    const BindingFlags Private=BindingFlags.NonPublic|BindingFlags.Instance;
    readonly Engine engine=new Engine();
    readonly ConcurrentQueue<Gesture> input;
    readonly int context;
    readonly MethodInfo queue=typeof(Engine).GetMethod("QueueFrame",Private);
    int failed,count;
    SkillEdgeTests(){
        engine.Generation=1;engine.Change(true);engine.Active=true;
        input=(ConcurrentQueue<Gesture>)typeof(Engine).GetField("input",Private).GetValue(engine);
        context=(int)typeof(Engine).GetField("serial",Private).GetValue(engine);
    }
    void Feed(int ms,Observation panel=null,int phase=0,SlotSample card=null){
        queue.Invoke(engine,new object[]{panel,(long)ms,engine.Epoch,context,phase,card});
    }
    void Down(PointF p,int ms){
        input.Enqueue(new Gesture{Context=context,Down=p,Begin=ms,End=ms,Press=true});
    }
    void Release(PointF down,PointF up,int begin,int end){
        input.Enqueue(new Gesture{Context=context,Begin=begin,End=end,Down=down,Up=up,
            Time=new Clock{Width=1280,Height=720,Elapsed=300+end}});
    }
    void Cancel(int ms){
        input.Enqueue(new Gesture{Context=context,Cancel=true,Begin=ms,End=ms});
    }
    static Observation Panel(string state,int y){
        return new Observation{W=1280,H=720,S=1,Button=new PointF(810,y),
            Retreat=new PointF(581,y-172),Stop=state=="stop",StopMarker=state=="stop",
            Ready=state=="ready",Charge=state=="charge"||state=="description",
            IconMatch=state=="ready"||state=="charge"||state=="passive"};
    }
    void Check(string label,string expected,int release){
        // The trailing empty frame is a barrier for all preceding closures.
        Feed(1030);Feed(1100);Feed(1200);
        var buffer=(Engine.SampleBuffer)typeof(Engine).GetField("samples",Private).GetValue(engine);
        var worker=new Thread(delegate(){typeof(Engine).GetMethod("Recognize",Private).Invoke(engine,null);}){IsBackground=true};
        worker.Start();
        bool done=SpinWait.SpinUntil(()=>buffer.Count==0,3000);
        var list=engine.Messages.ToArray().Select(x=>x.Value).ToList();
        engine.Stop();buffer.Add(new Engine.Sampled());worker.Join(1000);
        bool valid=done&&engine.OcrError==""&&(expected=="none"?list.Count==0:list.Count==1&&
            list[0].review&&list[0].inputAt==release&&list[0].elapsed_frames==300+release&&
            (list[0].charged?"charged":list[0].action)==expected);
        Console.WriteLine((valid?"PASS ":"FAIL ")+label+" "+engine.OcrError);
        count++;if(!valid)failed++;
    }
    static void Trial(string label,string state,string expected,int y,string change){
        var t=new SkillEdgeTests();
        var panel=Panel(state,y);
        var point=state=="retreat"?panel.Retreat:panel.Button;
        if(change=="miss")point.X+=95;
        var select=new PointF(695,y-93);
        t.Release(select,select,3,10);
        t.Feed(21,panel);t.Feed(57,Panel(state,y));
        if(point.Y>=720*.805){
            t.Down(point,86);
            if(change=="hidden")t.Feed(89,new Observation{W=1280,H=720,S=1,Green=true});
            else if(change!="packed"&&change!="raised")t.Feed(89,Panel(state,y));
        }
        var up=change=="drag"?new PointF(653,262):point;
        t.Release(point,up,86,111);
        if(change=="next")t.Down(new PointF(210,677),121);
        if(change=="escape")t.Cancel(114);
        if(change=="faded")t.Feed(125,Panel("bare",y));
        if(change=="lives"){t.Feed(125,Panel("bare",y));t.Feed(152,Panel(state,y));t.Feed(640,Panel(state,y));}
        if(change=="drag")t.Feed(125,new Observation{W=1280,H=720,S=1,Green=true},4);
        if(change=="raised")t.Feed(125,null,8,new SlotSample{Width=1280,Height=720,SlotIndex=4,RaisedSlot=4});
        if(change=="stopAfterCard")t.Feed(125,Panel("stop",y));
        if(change=="clear"||change=="hidden")t.Feed(127);
        t.Feed(change=="lives"?691:194);t.Feed(change=="lives"?720:268);
        t.Check(label,expected,111);
        failures+=t.failed;trials+=t.count;
    }
    static void Drag(){
        var t=new SkillEdgeTests();
        var panel=Panel("ready",596);t.Feed(20,panel);t.Feed(55,Panel("ready",596));
        var tile=new PointF(620,288);
        t.Down(panel.Button,86);t.Feed(91);
        t.Feed(118,new Observation{S=1,W=1280,H=720,Green=true,Token=true},4);
        t.Release(panel.Button,tile,86,181);
        t.Feed(185,new Observation{S=1,W=1280,H=720,Facing=true,Center=tile},2);
        t.Release(tile,new PointF(800,288),197,245);t.Feed(250,null,8);t.Feed(310,null,8);t.Feed(380,null,8);
        t.Check("real drag from overlapping low control still deploys","deploy",245);
        failures+=t.failed;trials+=t.count;
    }
    static int failures,trials;
    static int Main(){
        foreach(var state in new[]{"ready","stop","charge","retreat"}){
            string expected=state=="ready"?"skill":state=="stop"?"stop_skill":state=="charge"?"charged":"retreat";
            Trial("regular "+state,state,expected,352,"clear");
            Trial("release before next card in one sample "+state,state,expected,352,"next");
            if(state=="retreat")continue;
            foreach(var path in new[]{"clear","packed","hidden","next"}){
                Trial("low "+state+" "+path,state,expected,596,path);
            }
        }
        Trial("READY fades just before panel closes","ready","skill",352,"faded");
        Trial("STOP disappears just before panel closes","stop","stop_skill",352,"faded");
        Trial("summon missing a button","bare","none",352,"clear");
        Trial("passive icon alone","passive","none",596,"clear");
        Trial("charge description alone","description","none",596,"clear");
        Trial("inactive before new card","bare","none",352,"next");
        Trial("release outside button","ready","none",352,"miss");
        Trial("cancel after tap","ready","none",352,"escape");
        Trial("cancel after low tap","stop","none",596,"escape");
        Trial("detector gap with retained panel","ready","none",352,"lives");
        Trial("bottom drag is not a skill","ready","none",596,"drag");
        Trial("raised card is not a skill","ready","none",596,"raised");
        Trial("card tap before unrelated STOP panel","bare","none",596,"stopAfterCard");
        Drag();
        Console.WriteLine("trials="+trials+" failures="+failures);
        return failures;
    }
}
