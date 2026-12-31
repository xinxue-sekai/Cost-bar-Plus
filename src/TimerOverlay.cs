using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RulerPlus {
// Single white WinForms timer overlay. It replaces both the old Mini window
// and the old Rust/Slint HUD. The timer engine feeds TimerView snapshots
// through Engine.TimerUi; this window paints itself and sends commands back
// through Engine.TimerCommand using the public protocol names verbatim.
internal sealed class TimerOverlay : Form {
    const int WS_EX_TOOLWINDOW=0x80,WS_EX_APPWINDOW=0x40000,WS_EX_NOACTIVATE=0x08000000;
    const uint SWP_NOSIZE=0x1,SWP_NOMOVE=0x2,SWP_NOACTIVATE=0x10;
    static readonly IntPtr HWND_TOPMOST=new IntPtr(-1);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int cx,int cy,uint flags);
    static readonly Color Line=Color.FromArgb(208,220,232),SoftLine=Color.FromArgb(226,234,242),
        Tint=Color.FromArgb(237,243,249),TealSoft=Color.FromArgb(232,244,242),
        AmberSoft=Color.FromArgb(252,235,208),AmberInk=Color.FromArgb(174,80,7),
        Muted=Color.FromArgb(120,139,156),Dim=Color.FromArgb(166,180,192);

    readonly Engine engine;
    readonly Action onExpand,onClose;
    readonly System.Windows.Forms.Timer tick=new System.Windows.Forms.Timer{Interval=33};
    readonly MapView map;
    readonly string[] toolLabels={"展开","−周期","撤销","复位","计时点","+周期"};
    readonly int[] toolWidths={50,58,44,44,58,58};

    TimerProfile[] profiles=new TimerProfile[0];
    TimerView sample;bool useSample,sampleMode;
    HudAssist assist=new HudAssist();
    int assistMode;
    string mode=HudText.ModeBooting,message="",time="00:00:00",frame="--",total="/--",
        displayMode="0_to_n-1",resetKind="Manual";
    int? lap;bool undo,blocked;float progress;int cycle,scale=100;uint resetPulse;
    long resetAt=-1;string resetLabel="";
    string commandError="";
    float factor=1f;int cardLogical=HudLayout.CompactCardHeight;
    bool placed;Point? initialPos;bool hasSavedPos;
    bool hover;int hoverButton=-1;
    ContextMenuStrip activeMenu,pendingMenu;
    RectangleF expandHit,toolbarRect;RectangleF[] toolHits=new RectangleF[6];
    bool pressing,moved,expandPress;int pressedButton=-1;
    Point pressCursor,pressLocation;

    public TimerOverlay(Engine engine,Action onExpand,Action onClose){
        this.engine=engine;this.onExpand=onExpand;this.onClose=onClose;
        Text=HudText.Title;FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=true;TopMost=true;
        StartPosition=FormStartPosition.Manual;BackColor=Color.White;DoubleBuffered=true;
        AutoScaleMode=AutoScaleMode.None;Cursor=Cursors.SizeAll;
        SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint|ControlStyles.UserPaint,true);
        map=new MapView(this,0,0,10,10){Visible=false};
        map.MouseDown+=delegate(object s,MouseEventArgs e){OverlayMouseDown(e);};
        map.MouseMove+=delegate(object s,MouseEventArgs e){OverlayMouseMove(e);};
        map.MouseUp+=delegate(object s,MouseEventArgs e){OverlayMouseUp(e);};
        try{
            var cfg=Preferences.Load();object ox,oy;
            if(cfg!=null&&cfg.TryGetValue("overlay_pos_x",out ox)&&cfg.TryGetValue("overlay_pos_y",out oy)){
                initialPos=new Point(Convert.ToInt32(Convert.ToDouble(ox)),Convert.ToInt32(Convert.ToDouble(oy)));
                hasSavedPos=true;
            }
        }catch(Exception){hasSavedPos=false;initialPos=null;}
        tick.Tick+=delegate{if(!IsDisposed&&!Disposing)UpdateTick();};
        FormClosing+=delegate(object s,FormClosingEventArgs e){
            if(e.CloseReason==CloseReason.UserClosing){
                e.Cancel=true;
                if(onExpand!=null)onExpand();
            }
        };
        LayoutOverlay();
    }
    protected override bool ShowWithoutActivation{get{return true;}}
    protected override CreateParams CreateParams{
        get{var cp=base.CreateParams;cp.ExStyle&=~WS_EX_TOOLWINDOW;cp.ExStyle|=WS_EX_APPWINDOW|WS_EX_NOACTIVATE;return cp;}
    }
    protected override void OnVisibleChanged(EventArgs e){
        base.OnVisibleChanged(e);
        if(Visible)tick.Start();else tick.Stop();
    }
    protected override void OnHandleCreated(EventArgs e){
        base.OnHandleCreated(e);
        SetWindowPos(Handle,HWND_TOPMOST,0,0,0,0,SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE);
    }
    internal TimerProfile[] Profiles{get{return profiles;}}
    internal int Mode{get{return assistMode;}}
    internal void SetMode(int value){
        value=Math.Max(0,Math.Min(2,value));
        if(assistMode==value)return;
        assistMode=value;LayoutOverlay();
    }
    internal void SetAssist(HudAssist value){
        assist=value??new HudAssist();
        LayoutOverlay();
    }
    internal void SetSample(TimerView value){useSample=true;sampleMode=true;sample=value;}
    internal void ClearSample(){useSample=false;sampleMode=false;sample=null;}
    internal void EnsureShown(){
        if(IsDisposed||Disposing)return;
        if(!Visible){LayoutOverlay();PlaceInitial();Show();}
        SetWindowPos(Handle,HWND_TOPMOST,0,0,0,0,SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE);
        Invalidate();
    }
    internal void LayoutSample(TimerView ui,int modeIndex,string path){
        useSample=true;sampleMode=true;sample=ui;hover=false;hoverButton=-1;
        SyncCommandError();
        assistMode=Math.Max(0,Math.Min(2,modeIndex));
        placed=true;Location=new Point(-20000,-20000);
        if(ui!=null){
            factor=HudText.ScaleMultiplier(ui.scale>0?ui.scale:100)*CurrentDpi();
            ApplyView(ui,true);
        }else LayoutOverlay();
        EnsureShown();SyncMap();Refresh();
        if(map.Visible)map.Refresh();
        using(var bmp=new Bitmap(Math.Max(1,Width),Math.Max(1,Height))){
            DrawToBitmap(bmp,new Rectangle(0,0,Math.Max(1,Width),Math.Max(1,Height)));
            bmp.Save(path);
        }
    }
    internal void SaveLayoutPng(string path){
        Refresh();
        using(var bmp=new Bitmap(Math.Max(1,Width),Math.Max(1,Height))){
            DrawToBitmap(bmp,new Rectangle(0,0,Math.Max(1,Width),Math.Max(1,Height)));
            bmp.Save(path);
        }
    }
    float CurrentDpi(){
        int dpi=96;
        try{dpi=DeviceDpi;}catch(Exception){dpi=96;}
        if(dpi<72)dpi=96;
        return dpi/96f;
    }
    void PlaceInitial(){
        if(placed)return;
        placed=true;
        if(hasSavedPos&&initialPos.HasValue)Location=ClampPoint(initialPos.Value,Size);
        else{
            var wa=Screen.PrimaryScreen.WorkingArea;
            Location=ClampPoint(new Point(wa.Right-Width-24,wa.Top+24),Size);
        }
    }
    static Point ClampPoint(Point p,Size size){
        Screen best=null;long bestDist=long.MaxValue;
        foreach(var screen in Screen.AllScreens){
            var r=screen.Bounds;
            long dx=p.X<r.Left?r.Left-p.X:p.X>=r.Right?p.X-r.Right+1:0;
            long dy=p.Y<r.Top?r.Top-p.Y:p.Y>=r.Bottom?p.Y-r.Bottom+1:0;
            long d=dx*dx+dy*dy;
            if(d<bestDist){bestDist=d;best=screen;if(d==0)break;}
        }
        if(best==null)best=Screen.PrimaryScreen;
        var wa=best.WorkingArea;
        int maxX=wa.Right-size.Width,maxY=wa.Bottom-size.Height;
        int x=maxX<wa.Left?wa.Left:Math.Max(wa.Left,Math.Min(maxX,p.X));
        int y=maxY<wa.Top?wa.Top:Math.Max(wa.Top,Math.Min(maxY,p.Y));
        return new Point(x,y);
    }
    static Point ClampVirtual(Point p,Size size){
        var v=SystemInformation.VirtualScreen;
        int maxX=v.Right-size.Width,maxY=v.Bottom-size.Height;
        int x=maxX<v.Left?v.Left:Math.Max(v.Left,Math.Min(maxX,p.X));
        int y=maxY<v.Top?v.Top:Math.Max(v.Top,Math.Min(maxY,p.Y));
        return new Point(x,y);
    }
    Rectangle Rp(float x,float y,float w,float h){
        return new Rectangle((int)Math.Round(x*factor),(int)Math.Round(y*factor),
            Math.Max(1,(int)Math.Round(w*factor)),Math.Max(1,(int)Math.Round(h*factor)));
    }
    RectangleF Rf(float x,float y,float w,float h){
        return new RectangleF(x*factor,y*factor,w*factor,h*factor);
    }
    Rectangle ToRect(RectangleF r){
        return new Rectangle((int)Math.Round(r.X),(int)Math.Round(r.Y),
            Math.Max(1,(int)Math.Round(r.Width)),Math.Max(1,(int)Math.Round(r.Height)));
    }
    float FontSize(float logical){
        float v=logical*factor;if(v<6f)v=6f;if(v>220f)v=220f;return v;
    }
    void Txt(Graphics g,string s,Rectangle r,float size,Color color,bool bold,bool numeric,bool center,bool wrap){
        if(string.IsNullOrEmpty(s)||r.Width<=0||r.Height<=0)return;
        var flags=TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.EndEllipsis;
        flags|=center?TextFormatFlags.HorizontalCenter:TextFormatFlags.Left;
        flags|=wrap?TextFormatFlags.WordBreak|TextFormatFlags.Top:TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter;
        TextRenderer.DrawText(g,s,Typeface.Get(FontSize(size),bold,numeric),r,color,flags);
    }
    string CardStatusText(){
        if(!string.IsNullOrEmpty(commandError))return HudText.CommandErrorText(commandError);
        if(assistMode==0&&assist!=null&&!string.IsNullOrEmpty(assist.Status))return assist.Status;
        return "";
    }
    bool ShowCardStatus(){return !string.IsNullOrEmpty(CardStatusText());}
    bool ShowAssistMap(){
        return assistMode==2&&assist!=null&&assist.Pin!=null&&assist.Pin.Located;
    }
    int AssistLogical(){
        if(assistMode==0)return 0;
        if(assistMode==1)return HudLayout.HintHeight;
        return ShowAssistMap()?HudLayout.MapHeight:HudLayout.HintHeight;
    }
    int LayoutKey(){
        int f=(int)Math.Round(factor*1000f);
        return assistMode*1000000+(ShowCardStatus()?100000:0)+(ShowAssistMap()?10000:0)+f;
    }
    void LayoutOverlay(){
        cardLogical=ShowCardStatus()?HudLayout.CardHeight:HudLayout.CompactCardHeight;
        int baseLogical=cardLogical+AssistLogical();
        int totalLogical=baseLogical+(hover?HudLayout.ToolbarHeight:0);
        int w=Math.Max(1,(int)Math.Round(HudLayout.Width*factor));
        int h=Math.Max(1,(int)Math.Round(totalLogical*factor));
        if(ClientSize.Width!=w||ClientSize.Height!=h){
            ClientSize=new Size(w,h);
            if(Visible&&!sampleMode)Location=ClampPoint(Location,Size);
        }
        expandHit=Rf(HudLayout.Width-74,10,62,26);
        float tbX=HudLayout.Width-14-336,tbY=baseLogical+2;
        toolbarRect=Rf(tbX,tbY,336,28);
        float x=tbX+7;
        for(int i=0;i<6;i++){
            toolHits[i]=Rf(x,tbY+3,toolWidths[i],22);
            x+=toolWidths[i]+2;
        }
        UpdateMapBounds();
        Invalidate();
    }
    void UpdateMapBounds(){
        if(map==null)return;
        bool show=ShowAssistMap();
        if(map.Visible!=show)map.Visible=show;
        if(show)map.Bounds=Rp(16,cardLogical+16,164,90);
    }
    void SyncMap(){
        if(map==null)return;
        bool show=ShowAssistMap();
        if(map.Visible!=show)map.Visible=show;
        if(!show)return;
        Placement pin=assist.Pin;FieldGrid board=assist.Board;
        string hint=string.IsNullOrEmpty(assist.MapHint)?"部署预览":assist.MapHint;
        map.Bind(pin,board,hint);
        UpdateMapBounds();
    }
    void SyncCommandError(){
        string next=engine==null?"":(engine.TimerCommandError??"");
        if(next==commandError)return;
        commandError=next;LayoutOverlay();
    }
    void UpdateTick(){
        SyncCommandError();
        if(!pressing){
            TimerView ui=useSample?sample:engine.TimerUi;
            if(ui!=null)ApplyView(ui,false);
            if(sampleMode){
                if(hoverButton!=-1){hoverButton=-1;Invalidate();}
            }else{
                Point cp=PointToClient(Cursor.Position);
                bool inside=Visible&&ClientRectangle.Contains(cp);
                if(inside!=hover){hover=inside;hoverButton=-1;LayoutOverlay();}
                else if(hover){
                    int btn=HitTool(cp);
                    if(btn!=hoverButton){hoverButton=btn;Invalidate();}
                }
            }
        }
        if(resetAt>=0){
            if(Engine.Now-resetAt>780){resetAt=-1;Invalidate();}
            else Invalidate();
        }
    }
    void ApplyView(TimerView ui,bool force){
        if(ui==null)return;
        int oldLayout=LayoutKey();
        string nextMode=HudText.NormalizeMode(ui.mode);
        int nextScale=ui.scale;
        if(nextScale<50||nextScale>400)nextScale=100;
        float nextFactor=HudText.ScaleMultiplier(nextScale)*CurrentDpi();
        bool changed=false;
        scale=nextScale;factor=nextFactor;
        if(mode!=nextMode){mode=nextMode;changed=true;}
        string nextMessage=ui.message??"";
        if(message!=nextMessage){message=nextMessage;changed=true;}
        string nextTime=string.IsNullOrEmpty(ui.time)?"00:00:00":ui.time;
        if(time!=nextTime){time=nextTime;changed=true;}
        string nextFrame=string.IsNullOrEmpty(ui.frame)?"--":ui.frame;
        if(frame!=nextFrame){frame=nextFrame;changed=true;}
        string nextTotal=string.IsNullOrEmpty(ui.total)?"/--":ui.total;
        if(total!=nextTotal){total=nextTotal;changed=true;}
        string nextDisplay=ui.displayMode??"";
        if(displayMode!=nextDisplay){displayMode=nextDisplay;changed=true;}
        string nextReset=ui.resetKind??"";
        if(resetKind!=nextReset){resetKind=nextReset;changed=true;}
        if(lap!=ui.lap){lap=ui.lap;changed=true;}
        if(undo!=ui.undo){undo=ui.undo;changed=true;}
        if(blocked!=ui.blocked){blocked=ui.blocked;changed=true;}
        if(progress!=ui.progress){progress=ui.progress;changed=true;}
        if(cycle!=ui.cycle){cycle=ui.cycle;changed=true;}
        if(resetPulse!=ui.resetPulse){
            resetPulse=ui.resetPulse;
            if(ui.resetPulse!=0){
                resetAt=Engine.Now;
                resetLabel=HudText.ResetLabel(nextReset);
            }else resetAt=-1;
            changed=true;
        }
        if(!SameProfiles(profiles,ui.profiles)){profiles=ui.profiles??new TimerProfile[0];changed=true;}
        bool layoutChanged=force||oldLayout!=LayoutKey();
        if(layoutChanged)LayoutOverlay();
        else if(changed)Invalidate();
        if(ShowAssistMap())SyncMap();
    }
    static bool SameProfiles(TimerProfile[] a,TimerProfile[] b){
        if(ReferenceEquals(a,b))return true;
        if(a==null||b==null||a.Length!=b.Length)return false;
        for(int i=0;i<a.Length;i++){
            if(a[i]==null||b[i]==null){if(a[i]!=b[i])return false;continue;}
            if(a[i].filename!=b[i].filename||a[i].basename!=b[i].basename||a[i].active!=b[i].active)return false;
        }
        return true;
    }
    protected override void OnPaint(PaintEventArgs e){DrawAll(e.Graphics);}
    Color StateAccent(int index){
        if(HudText.NormalizeMode(mode)==HudText.ModeError)return AmberInk;
        if(blocked&&index==4)return AmberInk;
        if(index==4)return Style.Teal;
        if(index==3)return Style.Accent;
        if(index==2)return Style.Teal;
        return Color.FromArgb(156,176,194);
    }
    void DrawAll(Graphics g){
        int w=ClientSize.Width,h=ClientSize.Height;
        if(w<2||h<2)return;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        g.Clear(Color.White);
        int cardH=Math.Max(1,(int)Math.Round(cardLogical*factor));
        int state=HudText.ModeIndex(mode);
        bool cardStatus=ShowCardStatus();
        if(blocked&&state==4){
            int sh=Math.Max(1,(int)Math.Round(22*factor));
            using(var b=new SolidBrush(AmberSoft))g.FillRectangle(b,1,1,w-2,sh-1);
            Txt(g,"不要遮挡费用条",new Rectangle(0,0,w,sh),13,AmberInk,true,false,true,false);
        }else{
            int sh=Math.Max(2,(int)Math.Round(3*factor));
            using(var b=new SolidBrush(StateAccent(state)))g.FillRectangle(b,1,1,w-2,sh);
        }
        if(state==4)DrawRunning(g,w,cardH,cardStatus);
        else if(state==3)DrawCalibrating(g,w,cardH,cardStatus);
        else DrawMessage(g,w,cardH,state,cardStatus);
        if(resetAt>=0)DrawReset(g,w,cardH);
        DrawExpand(g);
        if(assistMode>=1)DrawAssist(g,w,cardLogical);
        if(hover&&!pressing)DrawToolbar(g,cardLogical+AssistLogical());
        using(var pen=new Pen(Line,1f))g.DrawRectangle(pen,0,0,w-1,h-1);
    }
    void DrawRunning(Graphics g,int w,int cardH,bool cardStatus){
        float baseY=blocked?24f:4f;
        Txt(g,string.IsNullOrEmpty(time)?"00:00:00":time,Rp(14,baseY,226,blocked?50f:66f),blocked?36f:44f,Style.Ink,true,true,false,false);
        Txt(g,HudText.FrameText(frame),Rp(238,blocked?30f:12f,44,34),blocked?21f:23f,Style.Ink,true,true,true,false);
        bool negative=HudText.CostNegative(total);
        Txt(g,HudText.CleanTotal(total),Rp(280,blocked?38f:26f,58,blocked?20:22),14.5f,negative?AmberInk:Style.Sub,true,true,false,false);
        if(lap.HasValue)Txt(g,"+"+lap.Value.ToString(),Rp(280,blocked?61f:48f,64,blocked?14:16),12.5f,AmberInk,true,true,false,false);
        if(cardStatus){
            float sepY=cardLogical-28f;
            int sy=(int)Math.Round(sepY*factor);
            using(var pen=new Pen(SoftLine,1f))g.DrawLine(pen,1,sy,w-2,sy);
            string st=CardStatusText();
            Txt(g,st,Rp(14,sepY+3,Width-28,20),12,string.IsNullOrEmpty(commandError)?Style.Sub:AmberInk,false,false,false,false);
        }
    }
    void DrawCalibrating(Graphics g,int w,int cardH,bool cardStatus){
        int pct=HudText.ClampProgress(progress);
        float bottom=cardLogical-(cardStatus?28f:0f);
        Txt(g,pct+"%",Rp(14,4,132,Math.Max(30f,bottom-8f)),33,Style.Teal,true,true,false,false);
        string msg=string.IsNullOrEmpty(message)?"正在校准…":message;
        Txt(g,msg,Rp(150,8,184,Math.Max(30f,bottom-14f)),12.5f,Style.Sub,false,false,false,true);
        int trackY=(int)Math.Round((bottom-9f)*factor);
        int trackX=(int)Math.Round(14*factor);
        int trackW=Math.Max(1,w-trackX*2);
        int trackH=Math.Max(2,(int)Math.Round(5*factor));
        PaintUI.Box(g,new Rectangle(trackX,trackY,trackW,trackH),Color.FromArgb(226,235,242),trackH/2,Color.Transparent);
        if(pct>0){
            int fillW=Math.Max(2,(int)Math.Round(trackW*pct/100.0));
            PaintUI.Box(g,new Rectangle(trackX,trackY,fillW,trackH),Style.Teal,trackH/2,Color.Transparent);
        }
    }
    void DrawMessage(Graphics g,int w,int cardH,int state,bool cardStatus){
        string msg=string.IsNullOrEmpty(message)?HudText.DefaultMessage(mode):message;
        Color color=state==5?AmberInk:state==2?Style.Teal:Style.Sub;
        bool bold=state==2||state==5;
        float bottom=cardLogical-(cardStatus?28f:0f);
        Txt(g,msg,Rp(16,7,Width-104,Math.Max(30f,bottom-12f)),bold?15.5f:14,color,bold,false,true,true);
    }
    void DrawReset(Graphics g,int w,int cardH){
        long elapsed=Engine.Now-resetAt;
        if(elapsed<0||elapsed>780)return;
        float p=elapsed/780f;
        float cover=p<0.18f?p/0.18f:1f;
        float alpha=p<0.72f?1f:Math.Max(0f,1f-(p-0.72f)/0.28f);
        int ch=Math.Max(1,(int)Math.Round(cardH*cover));
        int a=Math.Max(0,Math.Min(255,(int)Math.Round(255*alpha)));
        if(a<=0)return;
        using(var b=new SolidBrush(Color.FromArgb(a,Style.Teal)))g.FillRectangle(b,1,1,w-2,ch-1);
        float textFade=p<0.72f?1f:Math.Max(0f,1f-(p-0.72f)/0.28f);
        int textAlpha=Math.Max(0,Math.Min(255,(int)Math.Round(255*textFade)));
        if(textAlpha>0)
            TextRenderer.DrawText(g,string.IsNullOrEmpty(resetLabel)?HudText.ResetLabel(resetKind):resetLabel,
                Typeface.Get(FontSize(18),true),new Rectangle(0,0,w,cardH),Color.FromArgb(textAlpha,Color.White),
                TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.SingleLine);
    }
    void DrawExpand(Graphics g){
        bool over=expandHit.Contains(PointToClient(Cursor.Position));
        var r=ToRect(expandHit);
        PaintUI.Box(g,r,over?Color.FromArgb(220,242,237):TealSoft,8,Color.FromArgb(188,214,224),1f);
        Txt(g,"展开",r,12.5f,Style.Teal,true,false,true,false);
    }
    void DrawAssist(Graphics g,int w,int baseLogical){
        HudAssist a=assist??new HudAssist();
        bool urgent=a.Urgent,hasMap=ShowAssistMap();
        int blockH=AssistLogical();
        Color bar=urgent?AmberInk:Style.Teal;
        int barY=(int)Math.Round(baseLogical*factor);
        int barH=Math.Max(1,(int)Math.Round(blockH*factor));
        using(var b=new SolidBrush(bar))g.FillRectangle(b,1,barY,Math.Max(2,(int)Math.Round(3*factor)),barH);
        using(var pen=new Pen(SoftLine,1f))g.DrawLine(pen,1,barY,w-2,barY);
        string lead,action;
        HudText.SplitCue(a.Cue,out lead,out action);
        string detail=HudText.DetailText(a.Detail);
        if(!hasMap){
            Txt(g,a.Status,Rp(16,baseLogical+5,Width-32,18),11.5f,Style.Accent,true,false,false,false);
            if(lead.Length>0){
                Txt(g,lead,Rp(16,baseLogical+24,Width-32,20),13.5f,urgent?AmberInk:Style.Teal,true,false,false,false);
                Txt(g,action,Rp(16,baseLogical+44,Width-32,22),16.5f,urgent?AmberInk:Style.Ink,true,false,false,false);
            }else Txt(g,action,Rp(16,baseLogical+23,Width-32,42),15.5f,urgent?AmberInk:Style.Ink,true,false,false,true);
            Txt(g,a.Tail,Rp(16,baseLogical+68,Width-32,16),12.5f,Style.Sub,false,false,false,false);
            return;
        }
        var mapFrame=Rp(14,baseLogical+14,168,94);
        PaintUI.Box(g,mapFrame,Tint,8,Color.FromArgb(204,218,230),1f);
        int tx=194,tw=212;
        Txt(g,a.Status,Rp(tx,baseLogical+5,tw,18),11.5f,Style.Accent,true,false,false,false);
        if(lead.Length>0){
            Txt(g,lead,Rp(tx,baseLogical+24,tw,20),13.5f,urgent?AmberInk:Style.Teal,true,false,false,false);
            Txt(g,action,Rp(tx,baseLogical+44,tw,22),15.5f,urgent?AmberInk:Style.Ink,true,false,false,false);
        }else Txt(g,action,Rp(tx,baseLogical+23,tw,42),15.0f,urgent?AmberInk:Style.Ink,true,false,false,true);
        Txt(g,detail,Rp(tx,baseLogical+68,tw,20),12.5f,Style.Accent,true,false,false,false);
        Txt(g,a.Tail,Rp(tx,baseLogical+90,tw,18),12.5f,Style.Sub,false,false,false,false);
    }
    bool TimerAvailable(){
        if(HudText.ModeIndex(mode)==4)return true;
        if(profiles!=null)for(int i=0;i<profiles.Length;i++)if(profiles[i]!=null&&profiles[i].active)return true;
        return false;
    }
    bool HasActiveProfile(){
        if(profiles!=null)for(int i=0;i<profiles.Length;i++)if(profiles[i]!=null&&profiles[i].active)return true;
        return false;
    }
    void DrawToolbar(Graphics g,int baseLogical){
        int w=ClientSize.Width;
        int top=(int)Math.Round(baseLogical*factor);
        using(var pen=new Pen(SoftLine,1f))g.DrawLine(pen,1,top,w-2,top);
        bool canTimer=TimerAvailable(),canCycle=canTimer&&cycle>0;
        for(int i=0;i<6;i++){
            bool enabled=i==0||(i==1&&canCycle)||(i==2&&undo)||(i==3&&canTimer)||(i==4&&canTimer)||(i==5&&canCycle);
            var br=ToRect(toolHits[i]);
            if(hoverButton==i&&enabled)PaintUI.Box(g,br,TealSoft,6,Color.Transparent);
            Txt(g,toolLabels[i],br,12,enabled?Style.Teal:Dim,true,false,true,false);
        }
    }
    int HitTool(Point p){
        for(int i=0;i<6;i++)if(toolHits[i].Contains(p))return i;
        return -1;
    }
    void ActivateTool(int index){
        bool canTimer=TimerAvailable(),canCycle=canTimer&&cycle>0;
        if(index==0){Expand();return;}
        if(index==1){if(canCycle)Cmd("adjustTimer","frames",-cycle);return;}
        if(index==2){if(undo)Cmd("undoResetTimer");return;}
        if(index==3){if(canTimer)Cmd("resetTimer");return;}
        if(index==4){if(canTimer)Cmd("toggleLapTimer");return;}
        if(index==5){if(canCycle)Cmd("adjustTimer","frames",cycle);return;}
    }
    void Cmd(string type,params object[] pairs){
        bool ok=engine.TimerCommand(type,pairs);
        string err=engine.TimerCommandError??"";
        commandError=!ok?(string.IsNullOrEmpty(err)?"命令未执行":err):err;
        LayoutOverlay();Invalidate();
    }
    void Expand(){
        if(onExpand!=null)onExpand();
    }
    void PersistPosition(){
        engine.TimerCommand("saveOverlayPlacement","x",Left,"y",Top);
    }
    void OverlayMouseDown(MouseEventArgs e){
        if(e.Button==MouseButtons.Right){ShowContextMenu();return;}
        if(e.Button!=MouseButtons.Left)return;
        Point cp=PointToClient(Cursor.Position);
        pressedButton=hover&&toolbarRect.Contains(cp)?HitTool(cp):-1;
        if(pressedButton>=0){Capture=true;return;}
        if(expandHit.Contains(cp)){expandPress=true;moved=false;Capture=true;return;}
        pressing=true;moved=false;pressCursor=Cursor.Position;pressLocation=Location;Capture=true;
    }
    void OverlayMouseMove(MouseEventArgs e){
        if(!pressing)return;
        Point now=Cursor.Position;
        int dx=now.X-pressCursor.X,dy=now.Y-pressCursor.Y;
        if(!moved&&(Math.Abs(dx)>3||Math.Abs(dy)>3))moved=true;
        if(moved)Location=ClampVirtual(new Point(pressLocation.X+dx,pressLocation.Y+dy),Size);
    }
    void OverlayMouseUp(MouseEventArgs e){
        if(e.Button!=MouseButtons.Left)return;
        Point cp=PointToClient(Cursor.Position);
        if(pressedButton>=0){
            Capture=false;
            int pressed=pressedButton;pressedButton=-1;
            if(hover&&toolbarRect.Contains(cp)&&HitTool(cp)==pressed)ActivateTool(pressed);
            return;
        }
        if(expandPress){
            expandPress=false;Capture=false;
            if(expandHit.Contains(cp))Expand();
            return;
        }
        if(!pressing)return;
        pressing=false;Capture=false;
        if(moved){PersistPosition();return;}
        if(HudText.ModeIndex(mode)==2&&cp.Y<=Math.Max(1,(int)Math.Round(cardLogical*factor))){
            Cmd("startCalibration");
        }
    }
    protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);OverlayMouseDown(e);}
    protected override void OnMouseMove(MouseEventArgs e){base.OnMouseMove(e);OverlayMouseMove(e);}
    protected override void OnMouseUp(MouseEventArgs e){base.OnMouseUp(e);OverlayMouseUp(e);}
    // ---------- native WinForms context menu (covers the old Rust menu) ----------
    internal ContextMenuStrip BuildContextMenu(){
        var menu=new ContextMenuStrip{Font=Style.F(14)};
        bool calibrating=HudText.ModeIndex(mode)==3,precal=HudText.ModeIndex(mode)==2;
        bool timerAvailable=TimerAvailable(),canCycle=timerAvailable&&cycle>0;
        TimerProfile[] list=profiles??new TimerProfile[0];
        var calibration=new ToolStripMenuItem("校准方案");
        var choose=new ToolStripMenuItem("选择方案");
        for(int i=0;i<list.Length;i++){
            TimerProfile p=list[i];if(p==null)continue;
            var item=new ToolStripMenuItem(string.IsNullOrEmpty(p.basename)?p.filename:p.basename);
            item.Checked=p.active;item.Enabled=!calibrating&&!string.IsNullOrEmpty(p.filename);
            item.Click+=delegate{string file=p.filename;Cmd("useProfile","filename",file);};
            choose.DropDownItems.Add(item);
        }
        if(choose.DropDownItems.Count==0)choose.DropDownItems.Add(new ToolStripMenuItem("（无校准方案）"){Enabled=false});
        calibration.DropDownItems.Add(choose);
        var rename=new ToolStripMenuItem("重命名方案…");
        for(int i=0;i<list.Length;i++){
            TimerProfile p=list[i];if(p==null)continue;
            var item=new ToolStripMenuItem(string.IsNullOrEmpty(p.basename)?p.filename:p.basename);
            item.Enabled=!calibrating&&!string.IsNullOrEmpty(p.filename);
            item.Click+=delegate{
                string file=p.filename;string oldName=string.IsNullOrEmpty(p.basename)?p.filename:p.basename;
                string name=PromptText("重命名校准方案","新名称：",oldName);
                if(name!=null&&name.Trim().Length>0)Cmd("renameProfile","old",file,"newBase",name.Trim());
            };
            rename.DropDownItems.Add(item);
        }
        if(rename.DropDownItems.Count==0)rename.DropDownItems.Add(new ToolStripMenuItem("（无校准方案）"){Enabled=false});
        calibration.DropDownItems.Add(rename);
        var remove=new ToolStripMenuItem("删除方案…");
        for(int i=0;i<list.Length;i++){
            TimerProfile p=list[i];if(p==null)continue;
            var item=new ToolStripMenuItem(string.IsNullOrEmpty(p.basename)?p.filename:p.basename);
            item.Enabled=!calibrating&&!string.IsNullOrEmpty(p.filename);
            item.Click+=delegate{
                string file=p.filename;string label=string.IsNullOrEmpty(p.basename)?p.filename:p.basename;
                if(MessageBox.Show(this,"确定删除校准方案「"+label+"」？\n此操作会删除该配置文件。","删除校准方案",
                    MessageBoxButtons.YesNo,MessageBoxIcon.Warning)==DialogResult.Yes)
                    Cmd("deleteProfile","filename",file);
            };
            remove.DropDownItems.Add(item);
        }
        if(remove.DropDownItems.Count==0)remove.DropDownItems.Add(new ToolStripMenuItem("（无校准方案）"){Enabled=false});
        calibration.DropDownItems.Add(remove);
        calibration.DropDownItems.Add(new ToolStripSeparator());
        var create=new ToolStripMenuItem("新建校准…");
        create.Click+=delegate{Cmd("prepareCalibration");};
        calibration.DropDownItems.Add(create);
        if(precal){
            var start=new ToolStripMenuItem("开始校准");
            start.Click+=delegate{Cmd("startCalibration");};
            calibration.DropDownItems.Add(start);
        }
        if(calibrating){
            var cancel=new ToolStripMenuItem("取消校准");
            cancel.Click+=delegate{Cmd("cancelCalibration");};
            calibration.DropDownItems.Add(cancel);
        }
        menu.Items.Add(calibration);
        menu.Items.Add(new ToolStripSeparator());
        string cycleText=canCycle?cycle.ToString():"0";
        menu.Items.Add(Item("上一周期 (−"+cycleText+" 帧)",delegate{Cmd("adjustTimer","frames",-cycle);},canCycle));
        menu.Items.Add(Item("后退 1 帧",delegate{Cmd("adjustTimer","frames",-1);},timerAvailable));
        menu.Items.Add(Item("前进 1 帧",delegate{Cmd("adjustTimer","frames",1);},timerAvailable));
        menu.Items.Add(Item("下一周期 (+"+cycleText+" 帧)",delegate{Cmd("adjustTimer","frames",cycle);},canCycle));
        menu.Items.Add(Item("编辑分秒帧…",delegate{EditTimer();},timerAvailable));
        menu.Items.Add(Item("复位计时器",delegate{Cmd("resetTimer");},timerAvailable));
        menu.Items.Add(Item("撤销复位",delegate{Cmd("undoResetTimer");},undo));
        menu.Items.Add(Item(lap.HasValue?"清除计时点":"记录计时点",delegate{Cmd("toggleLapTimer");},timerAvailable));
        menu.Items.Add(new ToolStripSeparator());
        var display=new ToolStripMenuItem("帧数显示");
        string[] modes={"0_to_n-1","0_to_n","1_to_n"};
        string[] captions={"0/n-1","0/n","1/n"};
        for(int i=0;i<modes.Length;i++){
            string value=modes[i];
            var item=new ToolStripMenuItem(captions[i]);
            item.Checked=string.Equals(displayMode,value,StringComparison.OrdinalIgnoreCase);
            item.Click+=delegate{Cmd("setDisplayMode","displayMode",value);};
            display.DropDownItems.Add(item);
        }
        menu.Items.Add(display);
        var zoom=new ToolStripMenuItem("缩放");
        int[] percents={75,100,125,150};
        for(int i=0;i<percents.Length;i++){
            int pct=percents[i];
            var item=new ToolStripMenuItem(pct+"%");
            item.Checked=Math.Abs(scale-pct)<=1;
            item.Click+=delegate{Cmd("setOverlayScale","scale",(float)(pct/100.0));};
            zoom.DropDownItems.Add(item);
        }
        menu.Items.Add(zoom);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("返回主窗",delegate{Expand();},true));
        menu.Items.Add(Item("关闭费用尺",delegate{if(onClose!=null)onClose();},true));
        return menu;
    }
    void DisposeClosedMenu(){
        if(pendingMenu==null)return;
        ContextMenuStrip old=pendingMenu;
        pendingMenu=null;
        old.Dispose();
    }
    void ShowContextMenu(){
        DisposeClosedMenu();
        var menu=BuildContextMenu();
        activeMenu=menu;
        menu.Closed+=delegate{
            if(ReferenceEquals(activeMenu,menu))activeMenu=null;
            pendingMenu=menu;
        };
        menu.Show(Cursor.Position);
    }
    ToolStripMenuItem Item(string text,Action click,bool enabled){
        var item=new ToolStripMenuItem(text);
        item.Enabled=enabled;
        if(click!=null)item.Click+=delegate{click();};
        return item;
    }
    void EditTimer(){
        string current=string.IsNullOrEmpty(time)?HudText.FormatTimerInput(0):time;
        while(true){
            string input=PromptText("编辑计时器","分:秒:帧 或 帧数：",current);
            if(input==null)return;
            int frames;
            if(HudText.TryParseTimerInput(input,out frames)){Cmd("setTimer","frames",frames);return;}
            MessageBox.Show(this,"请输入 分:秒:帧（如 01:02:03，秒小于 60、帧小于 30）或纯数字帧数。",
                "时间格式",MessageBoxButtons.OK,MessageBoxIcon.Information);
            current=input;
        }
    }
    string PromptText(string title,string label,string value){
        using(var dialog=new HudPromptDialog(title,label,value))return dialog.ShowDialog(this)==DialogResult.OK?dialog.Value:null;
    }
    protected override void Dispose(bool disposing){
        if(disposing){
            ContextMenuStrip active=activeMenu;activeMenu=null;
            ContextMenuStrip oldPending=pendingMenu;pendingMenu=null;
            if(active!=null){active.Close();active.Dispose();}
            if(oldPending!=null&&!ReferenceEquals(oldPending,active))oldPending.Dispose();
            ContextMenuStrip closedDuring=pendingMenu;pendingMenu=null;
            if(closedDuring!=null&&!ReferenceEquals(closedDuring,active)&&!ReferenceEquals(closedDuring,oldPending))closedDuring.Dispose();
            tick.Stop();tick.Dispose();
            if(map!=null&&!map.IsDisposed)map.Dispose();
        }
        base.Dispose(disposing);
    }
}
// Small white native dialog used for rename/edit actions.
internal sealed class HudPromptDialog : Form {
    readonly TextBox box;
    public string Value{get{return box.Text;}}
    public HudPromptDialog(string title,string label,string value){
        Text=title;StartPosition=FormStartPosition.CenterParent;FormBorderStyle=FormBorderStyle.FixedDialog;
        MinimizeBox=false;MaximizeBox=false;ShowInTaskbar=false;TopMost=true;BackColor=Color.White;
        ClientSize=new Size(380,146);Font=Style.F(14);AutoScaleMode=AutoScaleMode.Dpi;
        Style.Text(this,label,18,14,344,26,14,Style.Sub,true);
        box=new TextBox{Bounds=new Rectangle(18,44,344,32),Text=value??"",Font=Style.F(16),BorderStyle=BorderStyle.FixedSingle};
        Controls.Add(box);
        var cancel=Style.Btn(this,"取消",160,92,96,38,()=>Close());
        cancel.DialogResult=DialogResult.Cancel;
        var ok=Style.Btn(this,"确定",268,92,94,38,delegate{
            if(box.Text.Trim().Length==0){MessageBox.Show(this,"内容不能为空。");return;}
            DialogResult=DialogResult.OK;
        },true);
        CancelButton=cancel;AcceptButton=ok;
        Shown+=delegate{box.SelectAll();box.Focus();};
    }
}
}
