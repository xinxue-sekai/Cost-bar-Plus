using System;
using System.Collections.Generic;
using System.Text;

namespace RulerPlus {
// Shared white-HUD data passed from Dashboard (PaintStatus) to the WinForms
// TimerOverlay. Map preview is bound natively through MapView.Bind(pin, grid);
// no encoded thumbnails, pipes or disk files are involved here.
internal sealed class HudAssist {
    public string Status="",Cue="",Detail="",Tail="",MapHint="";
    public bool Urgent;
    public Placement Pin;
    public FieldGrid Board;
}
internal static class HudLayout {
    public const int Width=420,CardHeight=104,CompactCardHeight=78,HintHeight=88,MapHeight=128,ToolbarHeight=32;
    public static int HeightForMode(int mode){
        return CardHeight+(mode==1?HintHeight:mode==2?MapHeight:0);
    }
    public static int HeightFor(int mode,bool cardStatus,bool map){
        int card=cardStatus?CardHeight:CompactCardHeight;
        int block=mode==1?HintHeight:mode==2?(map?MapHeight:HintHeight):0;
        return card+block;
    }
}
internal static class HudText {
    public const string Title="明日方舟费用尺 - OBS";
    public const string ModeBooting="Booting",ModeIdle="Idle",ModePreCalibration="PreCalibration",
        ModeCalibrating="Calibrating",ModeRunning="Running",ModeError="Error";
    public static string NormalizeMode(string mode){
        if(string.IsNullOrEmpty(mode))return ModeBooting;
        string m=mode.Trim();
        if(string.Equals(m,ModeRunning,StringComparison.OrdinalIgnoreCase))return ModeRunning;
        if(string.Equals(m,ModeIdle,StringComparison.OrdinalIgnoreCase))return ModeIdle;
        if(string.Equals(m,ModePreCalibration,StringComparison.OrdinalIgnoreCase))return ModePreCalibration;
        if(string.Equals(m,ModeCalibrating,StringComparison.OrdinalIgnoreCase))return ModeCalibrating;
        if(string.Equals(m,ModeError,StringComparison.OrdinalIgnoreCase))return ModeError;
        if(string.Equals(m,ModeBooting,StringComparison.OrdinalIgnoreCase))return ModeBooting;
        return m;
    }
    public static int ModeIndex(string mode){
        switch(NormalizeMode(mode)){
            case ModeIdle:return 1;
            case ModePreCalibration:return 2;
            case ModeCalibrating:return 3;
            case ModeRunning:return 4;
            case ModeError:return 5;
            default:return 0;
        }
    }
    public static bool IsRunning(string mode){return ModeIndex(mode)==4;}
    public static string ResetLabel(string resetKind){
        string k=(resetKind??"").Trim().ToLowerInvariant();
        return k=="auto"?"行动开始":"已重置计时器";
    }
    public static int ClampProgress(float progress){
        if(float.IsNaN(progress)||float.IsInfinity(progress))return 0;
        return Math.Max(0,Math.Min(100,(int)Math.Round(progress)));
    }
    public static string ProgressText(float progress){return ClampProgress(progress)+"%";}
    public static string CleanTotal(string total){
        if(string.IsNullOrEmpty(total))return "/--";
        return total.TrimEnd('*');
    }
    public static bool CostNegative(string total){return !string.IsNullOrEmpty(total)&&total.EndsWith("*");}
    public static string FrameText(string frame){return string.IsNullOrEmpty(frame)?"--":frame;}
    public static string DisplayFrameMode(string displayMode){
        if(string.Equals(displayMode,"0_to_n",StringComparison.OrdinalIgnoreCase))return "0/n";
        if(string.Equals(displayMode,"1_to_n",StringComparison.OrdinalIgnoreCase))return "1/n";
        return "0/n-1";
    }
    public static float ScaleMultiplier(int percent){
        if(percent<50||percent>400)percent=100;
        return percent/100f;
    }
    public static string DefaultMessage(string mode){
        switch(ModeIndex(mode)){
            case 1:return "右键选择校准方案";
            case 2:return "进入关卡后\n点击此处校准";
            case 5:return "费用尺出错";
            default:return "正在启动费用尺…";
        }
    }
    public static string FormatTimerInput(int frames){
        if(frames<0)frames=0;
        return string.Format("{0:00}:{1:00}:{2:00}",frames/1800,frames/30%60,frames%30);
    }
    // Split Dashboard's combined cue ("0.5 秒  00:23:05  能天使  部署") so the
    // countdown/time and the operator/action render on separate lines.
    public static void SplitCue(string cue,out string lead,out string action){
        lead="";action=cue??"";
        string s=(cue??"").Trim();
        if(s.Length==0){action="";return;}
        int a=s.IndexOf("  ",StringComparison.Ordinal);
        if(a<=0)return;
        string first=s.Substring(0,a);
        string rest=s.Substring(a+2);
        if(IsTimeToken(first)){lead=first;action=rest;return;}
        if(first=="现在"||first.EndsWith(" 秒",StringComparison.Ordinal)){
            int b=rest.IndexOf("  ",StringComparison.Ordinal);
            if(b>0&&IsTimeToken(rest.Substring(0,b))){
                lead=first+"  "+rest.Substring(0,b);
                action=rest.Substring(b+2);
            }
        }
    }
    static bool IsTimeToken(string s){
        if(s==null||s.Length!=8||s[2]!=':'||s[5]!=':')return false;
        for(int i=0;i<8;i++){
            if(i==2||i==5)continue;
            if(s[i]<'0'||s[i]>'9')return false;
        }
        return true;
    }
    public static string DetailText(string detail){
        string d=(detail??"").Trim();
        while(d.Contains("    "))d=d.Replace("    ","  ·  ");
        return d;
    }
    public static string CommandErrorText(string error){
        string e=(error??"").Trim();
        return e.Length==0?"":"命令无效 · "+e;
    }
    // Matches ruler-app's parse_timer_input_frames: XX:XX:XX (minutes can be
    // several digits) or a bare non-negative frame count.
    public static bool TryParseTimerInput(string input,out int frames){
        frames=0;
        string text=(input??"").Trim();
        if(text.Length==0)return false;
        if(text.IndexOf(':')<0){
            long value;
            if(!AllDigits(text)||!long.TryParse(text,out value)||value<0||value>int.MaxValue)return false;
            frames=(int)value;return true;
        }
        string[] parts=text.Split(':');
        if(parts.Length!=3)return false;
        for(int i=0;i<3;i++)if(parts[i].Length==0||!AllDigits(parts[i]))return false;
        long minutes,seconds,logical;
        if(!long.TryParse(parts[0],out minutes)||!long.TryParse(parts[1],out seconds)||!long.TryParse(parts[2],out logical))return false;
        if(minutes<0||seconds<0||seconds>=60||logical<0||logical>=30)return false;
        long total=((minutes*60)+seconds)*30+logical;
        if(total<0||total>int.MaxValue)return false;
        frames=(int)total;return true;
    }
    static bool AllDigits(string s){
        for(int i=0;i<s.Length;i++)if(s[i]<'0'||s[i]>'9')return false;
        return true;
    }
}
// Sample TimerView builders used by --layout-check and by tests that want to
// inject a deterministic HUD state without starting the real application.
internal static class HudSamples {
    public static TimerProfile Profile(string filename,string basename,bool active){
        return new TimerProfile{filename=filename,basename=basename,active=active};
    }
    public static TimerView Running(string time,string frame,string total,int? lap,bool blocked,int scale){
        return new TimerView{
            mode=HudText.ModeRunning,
            message="",
            time=time,
            frame=frame,
            total=total,
            displayMode="0_to_n-1",
            resetKind="Manual",
            lap=lap,
            undo=true,
            blocked=blocked,
            progress=0f,
            cycle=840,
            scale=scale,
            resetPulse=0,
            profiles=new TimerProfile[]{
                Profile("standard_30f.json","标准回费 30 帧",true),
                Profile("slow_30f.json","慢速回费校准",false)
            }
        };
    }
    public static TimerView Pure(){
        return Running("01:23:45","15","/29",12,false,100);
    }
    public static TimerView At658(){
        return Running("00:21:28","28","/29",12,false,100);
    }
    public static TimerView Idle(){
        return new TimerView{mode=HudText.ModeIdle,message="",time="00:00:00",frame="--",total="/--",
            displayMode="0_to_n-1",resetKind="Manual",lap=null,undo=false,blocked=false,progress=0f,cycle=0,scale=100,resetPulse=0,
            profiles=new TimerProfile[0]};
    }
    public static TimerView PreCalibration(){
        return new TimerView{mode=HudText.ModePreCalibration,message="",time="00:00:00",frame="--",total="/--",
            displayMode="0_to_n-1",resetKind="Manual",lap=null,undo=false,blocked=false,progress=0f,cycle=0,scale=100,resetPulse=0,
            profiles=new TimerProfile[0]};
    }
    public static TimerView Calibrating(float progress){
        return new TimerView{mode=HudText.ModeCalibrating,message="正在采集校准画面…",time="00:00:00",frame="--",total="/--",
            displayMode="0_to_n-1",resetKind="Manual",lap=null,undo=false,blocked=false,progress=progress,cycle=0,scale=100,resetPulse=0,
            profiles=new TimerProfile[0]};
    }
}
}
