using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace RulerPlus {
// Snapshot of the dashboard visual layout for one client size and DPI scale.
// All Box rectangles are in logical pixels (client size / dpi scale); Font
// values are physical pixel sizes ready for Style.F / Typeface.Get.
internal sealed class DashboardMetrics {
    public float Scale,Density,Width,Height;
    public readonly Dictionary<string,float> Font=new Dictionary<string,float>();
    public readonly Dictionary<string,Rectangle> Box=new Dictionary<string,Rectangle>();
    public float RowHeight,ColumnHeaderHeight,ColumnMinSum;
}
sealed partial class Dashboard {
    const float LayoutBaseW=1040f,LayoutBaseH=700f;
    static readonly float[] ColumnWeights={90,48,100,92,154,62,52,64};
    static readonly int[] ColumnMinimums={76,44,90,80,110,54,50,60};
    Panel head,strip,side;
    Label title,editHint,minHint;
    Button compact,addEntry,checkEntry,removeEntry,historyBtn,folderBtn,obs,exitBtn;
    float lastDpiScale=0f;
    int lastRowHeight=-1;

    internal static float Clamp(float v,float lo,float hi){return v<lo?lo:v>hi?hi:v;}
    internal static float InitialDpiScale(){
        try{using(var g=Graphics.FromHwnd(IntPtr.Zero))return Clamp(g.DpiX/96f,0.75f,3f);}catch{return 1f;}
    }
    float DpiScale(){
        if(!IsHandleCreated)return InitialDpiScale();
        try{using(var g=Graphics.FromHwnd(Handle))return Clamp(g.DpiX/96f,0.75f,3f);}catch{return 1f;}
    }
    protected override void OnResize(EventArgs e){
        base.OnResize(e);
        if(WindowState==FormWindowState.Minimized)return;
        LayoutDashboard();
    }
    protected override void OnHandleCreated(EventArgs e){
        base.OnHandleCreated(e);
        LayoutDashboard();
    }
    static Rectangle Rc(float x,float y,float w,float h){
        return new Rectangle((int)Math.Round(x),(int)Math.Round(y),(int)Math.Max(1f,Math.Round(w)),(int)Math.Max(1f,Math.Round(h)));
    }
    static Rectangle ScaleRect(Rectangle r,float s){
        return new Rectangle((int)Math.Round(r.X*s),(int)Math.Round(r.Y*s),(int)Math.Max(1,Math.Round(r.Width*s)),(int)Math.Max(1,Math.Round(r.Height*s)));
    }
    static int ScaleInt(float v,float s){return (int)Math.Round(v*s);}
    internal static DashboardMetrics MeasureDashboard(int clientW,int clientH,float dpi){
        var m=new DashboardMetrics();
        float s=Clamp(dpi,0.75f,3f);
        m.Scale=s;
        float lw=Math.Max(320f,clientW/s),lh=Math.Max(240f,clientH/s);
        m.Width=lw;m.Height=lh;
        float t=Clamp(Math.Min(lw/LayoutBaseW,lh/LayoutBaseH),0.84f,1.60f);
        m.Density=t;
        // Reversible scale from the 1040x700 baseline; fonts are pixel-sized so
        // the single DPI factor is applied here and AutoScaleMode stays None.
        float fTitle=23*t,fConn=15*t,fClock=40*t,fRef=14*t,fNext=21*t,fPlace=16*t;
        float fBody=16*t,fHead=14.5f*t,fTime=18*t,fFrame=17*t;
        float fBtn=16*Math.Min(t,1.35f);
        float fSmall=14*t,fFoot=14*t,fPTitle=15*t,fPText=15*t;
        float fCheck=15*t,fStats=15*t,fMode=15*t;
        m.Font["title"]=fTitle*s;m.Font["conn"]=fConn*s;m.Font["clock"]=fClock*s;
        m.Font["ref"]=fRef*s;m.Font["next"]=fNext*s;m.Font["place"]=fPlace*s;
        m.Font["body"]=fBody*s;m.Font["head"]=fHead*s;m.Font["time"]=fTime*s;m.Font["frame"]=fFrame*s;
        m.Font["btn"]=fBtn*s;m.Font["small"]=fSmall*s;m.Font["foot"]=fFoot*s;
        m.Font["ptitle"]=fPTitle*s;m.Font["ptext"]=fPText*s;
        m.Font["check"]=fCheck*s;m.Font["stats"]=fStats*s;m.Font["mode"]=fMode*s;
        Func<string,float,bool,bool,float> tw=delegate(string text,float logical,bool bold,bool numeric){
            float px=Math.Max(1f,(float)Math.Round(logical*s));
            Font f=numeric?Typeface.Get(px,false,true):Style.F(px,bold);
            return TextRenderer.MeasureText(text,f,Size.Empty,TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding).Width/s;
        };
        float margin=22f,gap=14f,pad=12f;

        // Header band: title, connection subtitle, numeric clock.
        float headerH=(float)Math.Round(Math.Max(74f,44f*t+24f));
        float titleH=fTitle*1.35f,connH=fConn*1.5f;
        float hy=Math.Max(2f,(headerH-(titleH+connH-3f))/2f);
        float clockW=tw("00:00:00",fClock,false,true)+14f;
        float clockX=lw-margin-clockW;
        m.Box["head"]=Rc(0,0,lw,headerH);
        m.Box["title"]=Rc(margin,hy,Math.Max(60f,clockX-gap-margin),titleH);
        m.Box["connection"]=Rc(margin+1f,hy+titleH-3f,Math.Max(60f,clockX-gap-margin-1f),connH);
        m.Box["clock"]=Rc(clockX,0,clockW,headerH);

        // Prompt strip: map preview, next step, and grouped action buttons.
        float mapW=Clamp(200f*t,170f,300f);
        float mapH=mapW*9f/16f;
        float stripY=headerH;
        float stripH=(float)Math.Round(mapH+2f*pad);
        float btnH=(float)Math.Round(fBtn*1.30f+20f);
        float stripBtnY=stripY+(stripH-btnH)/2f;
        float compactW=Math.Max(106f,tw("悬浮模式",fBtn,true,false)+30f);
        float disableW=Math.Max(100f,tw("停用提示",fBtn,true,false)+30f);
        float compactX=lw-margin-compactW;
        float disableX=compactX-10f-disableW;
        float stripTextX=margin+mapW+16f;
        float stripTextW=Math.Max(100f,disableX-14f-stripTextX);
        float refH=fRef*1.6f,nextH=fNext*1.45f,placeH=fPlace*1.65f;
        float stripTextY=stripY+Math.Max(4f,(stripH-(refH+nextH+placeH))/2f);
        // Children of the strip are positioned relative to the strip panel.
        m.Box["strip"]=Rc(0,stripY,lw,stripH);
        m.Box["nextMap"]=Rc(margin,pad,mapW,mapH);
        m.Box["refLabel"]=Rc(stripTextX,stripTextY-stripY,stripTextW,refH);
        m.Box["next"]=Rc(stripTextX,stripTextY-stripY+refH,stripTextW,nextH);
        m.Box["nextPlace"]=Rc(stripTextX,stripTextY-stripY+refH+nextH,stripTextW,placeH);
        m.Box["disable"]=Rc(disableX,stripBtnY-stripY,disableW,btnH);
        m.Box["compact"]=Rc(compactX,stripBtnY-stripY,compactW,btnH);

        // Toolbar row: record toggle, status text, checkbox, stats.
        float toolY=stripY+stripH+10f;
        float toggleW=Math.Max(104f,tw("开启记录",fBtn,true,false)+34f);
        float keepW=24f+tw("保存落点缩略图",fCheck,false,false)+8f;
        float statsW=Math.Max(140f,tw("5 条操作    0 条待核",fStats,false,false)+18f);
        float statsX=lw-margin-statsW;
        float modeX=margin+toggleW+10f;
        float modeNeed=Math.Max(tw("记录已关闭  ·  计时和提示可用",fMode,true,false),
            tw("可点「选择游戏窗口」重新选择",fMode,true,false))+14f;
        float modeMax=Math.Max(100f,statsX-10f-keepW-12f-modeX);
        float modeW=Math.Max(150f,Math.Min(modeNeed,modeMax));
        float keepX=modeX+modeW+12f;
        if(keepX+keepW>statsX-8f)keepW=Math.Max(20f,statsX-8f-keepX);
        m.Box["toggle"]=Rc(margin,toolY,toggleW,btnH);
        m.Box["mode"]=Rc(modeX,toolY,modeW,btnH);
        m.Box["keep"]=Rc(keepX,toolY,keepW,btnH);
        m.Box["stats"]=Rc(statsX,toolY,statsW,btnH);

        // Bottom action rows and footer, anchored from the bottom up.
        float footH=(float)Math.Round(fFoot*1.9f);
        float footY=lh-8f-footH;
        float row2Y=footY-8f-btnH;
        float row1Y=row2Y-8f-btnH;
        float listTop=toolY+btnH+10f;
        float listH=Math.Max(60f,row1Y-10f-listTop);

        // Table and preview side panel share the middle region.
        float sideW=Math.Min(Clamp(lw*0.27f,250f,640f),lw*0.34f);
        float listW=Math.Max(300f,lw-2f*margin-gap-sideW);
        float sideX=lw-margin-sideW;
        m.Box["list"]=Rc(margin,listTop,listW,listH);
        m.Box["side"]=Rc(sideX,listTop,sideW,listH);

        // Side panel content stays tight below the preview, never sunk to bottom.
        float innerX=sideX+pad,innerW=sideW-2f*pad;
        float sTitleH=fPTitle*1.7f,sTextH=fPText*1.9f;
        float sBtnH=(float)Math.Round(fBtn*1.30f+16f);
        float sTitleY=listTop+8f;
        float sMapY=sTitleY+sTitleH+4f;
        float sMapW=innerW,sMapH=sMapW*9f/16f;
        float reserve=8f+sTitleH+4f+7f+sTextH+8f+sBtnH+10f;
        if(sMapH>listH-reserve){
            sMapH=Math.Max(40f,listH-reserve);
            sMapW=sMapH*16f/9f;
        }
        float sTextY=sMapY+sMapH+7f;
        float sBtnY=sTextY+sTextH+8f;
        float sGap=8f;
        float freezeW=(innerW-sGap)*0.60f;
        float calibrateW=innerW-sGap-freezeW;
        // Children of the side panel are positioned relative to that panel.
        m.Box["sideTitle"]=Rc(pad,sTitleY-listTop,innerW,sTitleH);
        m.Box["sideMap"]=Rc(pad,sMapY-listTop,sMapW,sMapH);
        m.Box["sideText"]=Rc(pad,sTextY-listTop,innerW,sTextH);
        m.Box["freeze"]=Rc(pad,sBtnY-listTop,freezeW,sBtnH);
        m.Box["calibrate"]=Rc(pad+freezeW+sGap,sBtnY-listTop,calibrateW,sBtnH);

        // Row 1 buttons, edit hint, and the right-aligned save button.
        float padX=14f,bGap=8f;
        string[] row1={"补录","核对","删除","载入历史","记录目录","定位上局文件"};
        float x=margin;
        for(int i=0;i<row1.Length;i++){
            float bw=Math.Max(56f,tw(row1[i],fBtn,true,false)+2f*padX);
            m.Box["row1_"+i]=Rc(x,row1Y,bw,btnH);
            x+=bw+bGap;
        }
        float saveW=Math.Max(108f,tw("设为提示轴",fBtn,true,false)+2f*padX);
        float saveX=lw-margin-saveW;
        float hintX=x+2f;
        float hintW=Math.Max(48f,saveX-10f-hintX);
        m.Box["editHint"]=Rc(hintX,row1Y,hintW,btnH);
        m.Box["saveRef"]=Rc(saveX,row1Y,saveW,btnH);

        // Row 2 buttons: window picker, hint, OBS guide, exit.
        float launchW=Math.Max(116f,tw("选择游戏窗口",fBtn,true,false)+2f*padX);
        float exitW=Math.Max(104f,tw("退出费用尺",fBtn,true,false)+2f*padX);
        float obsW=Math.Max(118f,tw("OBS 录制说明",fBtn,true,false)+2f*padX);
        float exitX=lw-margin-exitW;
        float obsX=exitX-bGap-obsW;
        float minX=margin+launchW+10f;
        float minW=Math.Max(60f,obsX-10f-minX);
        m.Box["launch"]=Rc(margin,row2Y,launchW,btnH);
        m.Box["minHint"]=Rc(minX,row2Y,minW,btnH);
        m.Box["obs"]=Rc(obsX,row2Y,obsW,btnH);
        m.Box["exit"]=Rc(exitX,row2Y,exitW,btnH);
        m.Box["footer"]=Rc(margin,footY,lw-2f*margin,footH);

        // Grid typography and row metrics.
        m.RowHeight=Math.Max(24f,(float)Math.Round(fBody*2.3f));
        m.ColumnHeaderHeight=Math.Max(26f,(float)Math.Round(fHead*2.2f+6f));
        float minScale=Math.Min(1.6f,Math.Max(1f,t*0.9f));
        float minSum=0f;
        for(int i=0;i<ColumnMinimums.Length;i++)minSum+=ColumnMinimums[i]*minScale;
        m.ColumnMinSum=minSum;
        return m;
    }
    static Font FontFor(DashboardMetrics m,string key,bool bold,bool numeric){
        float px=Math.Max(1f,(float)Math.Round(m.Font[key]));
        return numeric?Typeface.Get(px,false,true):Style.F(px,bold);
    }
    void ApplyMetrics(DashboardMetrics m){
        float s=m.Scale;
        Action<Control,string> place=delegate(Control c,string key){
            if(c==null)return;
            c.Anchor=AnchorStyles.Top|AnchorStyles.Left;
            c.Bounds=ScaleRect(m.Box[key],s);
        };
        // Header
        place(head,"head");place(title,"title");place(connection,"connection");place(clock,"clock");
        // Prompt strip
        place(strip,"strip");place(nextMap,"nextMap");place(refLabel,"refLabel");place(next,"next");
        place(nextPlace,"nextPlace");place(disable,"disable");place(compact,"compact");
        // Toolbar
        place(toggle,"toggle");place(mode,"mode");place(keep,"keep");place(stats,"stats");
        // Middle
        place(list,"list");place(side,"side");place(previewTitle,"sideTitle");place(selectedMap,"sideMap");
        place(previewText,"sideText");place(freeze,"freeze");place(calibrate,"calibrate");
        // Bottom rows and footer
        place(addEntry,"row1_0");place(checkEntry,"row1_1");place(removeEntry,"row1_2");
        place(historyBtn,"row1_3");place(folderBtn,"row1_4");place(locate,"row1_5");
        place(editHint,"editHint");place(saveRef,"saveRef");
        place(launch,"launch");place(minHint,"minHint");place(obs,"obs");place(exitBtn,"exit");
        place(footer,"footer");

        Font btnFont=FontFor(m,"btn",true,false);
        title.Font=FontFor(m,"title",true,false);
        connection.Font=FontFor(m,"conn",false,false);
        clock.Font=FontFor(m,"clock",false,true);
        refLabel.Font=FontFor(m,"ref",true,false);
        next.Font=FontFor(m,"next",true,false);
        nextPlace.Font=FontFor(m,"place",true,false);
        mode.Font=FontFor(m,"mode",true,false);
        keep.AutoSize=false;keep.Font=FontFor(m,"check",false,false);
        stats.Font=FontFor(m,"stats",false,false);
        previewTitle.Font=FontFor(m,"ptitle",true,false);
        previewText.Font=FontFor(m,"ptext",true,false);
        editHint.Font=FontFor(m,"small",false,false);
        minHint.Font=FontFor(m,"small",false,false);
        footer.Font=FontFor(m,"foot",false,false);
        var buttons=new Control[]{toggle,disable,compact,freeze,calibrate,addEntry,checkEntry,removeEntry,
            historyBtn,folderBtn,locate,saveRef,launch,obs,exitBtn};
        foreach(var b in buttons)if(b!=null)b.Font=btnFont;

        // Table: fill columns by weight, comfortable rows, ellipsis + tooltips.
        list.DefaultCellStyle.Font=FontFor(m,"body",false,false);
        list.DefaultCellStyle.Alignment=DataGridViewContentAlignment.MiddleLeft;
        list.ColumnHeadersDefaultCellStyle.Font=FontFor(m,"head",true,false);
        list.ColumnHeadersDefaultCellStyle.Alignment=DataGridViewContentAlignment.MiddleLeft;
        for(int i=0;i<list.Columns.Count&&i<ColumnWeights.Length;i++){
            var col=list.Columns[i];
            col.DefaultCellStyle.Font=FontFor(m,"body",false,false);
            col.AutoSizeMode=DataGridViewAutoSizeColumnMode.Fill;
            col.FillWeight=ColumnWeights[i];
            float minScale=Math.Min(1.6f,Math.Max(1f,m.Density*0.9f));
            int minW=ScaleInt(ColumnMinimums[i]*minScale,s);
            if(col.MinimumWidth!=minW)col.MinimumWidth=minW;
        }
        if(list.Columns.Count>0)list.Columns[0].DefaultCellStyle.Font=FontFor(m,"time",false,true);
        if(list.Columns.Count>1)list.Columns[1].DefaultCellStyle.Font=FontFor(m,"frame",false,true);
        if(list.Columns.Count>5)list.Columns[5].DefaultCellStyle.Font=FontFor(m,"body",true,false);
        list.AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill;
        int headH=ScaleInt(m.ColumnHeaderHeight,s);
        list.ColumnHeadersHeightSizeMode=DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        if(list.ColumnHeadersHeight!=headH)list.ColumnHeadersHeight=headH;
        int rowH=ScaleInt(m.RowHeight,s);
        if(list.RowTemplate.Height!=rowH)list.RowTemplate.Height=rowH;
        if(rowH!=lastRowHeight){
            lastRowHeight=rowH;
            foreach(DataGridViewRow row in list.Rows)if(row.Height!=rowH)row.Height=rowH;
        }
        list.Invalidate();
    }
    void LayoutDashboard(){
        if(title==null||head==null||strip==null||side==null||list==null||footer==null||editHint==null)return;
        if(WindowState==FormWindowState.Minimized)return;
        int cw=ClientSize.Width,ch=ClientSize.Height;
        if(cw<=0||ch<=0)return;
        float s=DpiScale();
        if(Math.Abs(s-lastDpiScale)>0.01f){
            lastDpiScale=s;
            var min=new Size(ScaleInt(1000f,s),ScaleInt(720f,s));
            if(MinimumSize!=min)MinimumSize=min;
        }
        ApplyMetrics(MeasureDashboard(cw,ch,s));
    }
}
}
