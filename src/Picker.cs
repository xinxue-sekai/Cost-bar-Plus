using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Windows.Forms;
namespace RulerPlus {
static class PaintUI {
    public static Color Teal=Color.FromArgb(0,115,108), Light=Color.FromArgb(233,248,244),
        Ink=Color.FromArgb(23,42,58), Line=Color.FromArgb(218,227,232), Muted=Color.FromArgb(83,104,120);
    public static GraphicsPath Curve(Rectangle r,int radius){
        var p=new GraphicsPath();int d=radius*2;
        p.AddArc(r.Left,r.Top,d,d,180,90);p.AddArc(r.Right-d,r.Top,d,d,270,90);
        p.AddArc(r.Right-d,r.Bottom-d,d,d,0,90);p.AddArc(r.Left,r.Bottom-d,d,d,90,90);p.CloseFigure();return p;
    }
    public static void Box(Graphics g,Rectangle r,Color fill,int radius,Color border,float weight=1){
        using(var path=Curve(r,radius))using(var brush=new SolidBrush(fill)){
            g.FillPath(brush,path);if(border.A>0)using(var pen=new Pen(border,weight))g.DrawPath(pen,path);
        }
    }
    public static void Txt(Graphics g,string s,Rectangle r,int size,Color c,bool bold=false,bool center=false){
        TextRenderer.DrawText(g,s,Style.F(size,bold),r,c,TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|
            TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPadding|(center?TextFormatFlags.HorizontalCenter:TextFormatFlags.Left));
    }
    public static void Device(Graphics g,int x,int y,string kind,Color color) {
        using(var p=new Pen(color,1.9f)){
            p.StartCap=LineCap.Round;p.EndCap=LineCap.Round;p.LineJoin=LineJoin.Round;
            bool pc=kind=="window";
            using(var path=Curve(new Rectangle(x,y+(pc?0:1),26,pc?17:19),3))g.DrawPath(p,path);
            if(pc){g.DrawLine(p,x+13,y+18,x+13,y+22);g.DrawLine(p,x+6,y+23,x+20,y+23);}
            else{g.DrawLine(p,x+21,y+9,x+21,y+12);g.DrawLine(p,x+6,y+11,x+9,y+11);g.DrawLine(p,x+7.5f,y+9.5f,x+7.5f,y+12.5f);}
        }
    }
}
class SoftButton : Button {
    public bool Primary,Quiet; protected bool Over;
    public SoftButton(){
        FlatStyle=FlatStyle.Flat;FlatAppearance.BorderSize=0;BackColor=Color.White;Cursor=Cursors.Hand;
        SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint,true);
    }
    protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);Over=true;Invalidate();}
    protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);Over=false;Invalidate();}
    protected override void OnPaint(PaintEventArgs e){
        var g=e.Graphics;g.Clear(Parent.BackColor);g.SmoothingMode=SmoothingMode.AntiAlias;
        Color bg=Primary?(Enabled?(Over?Color.FromArgb(0,93,89):PaintUI.Teal):Color.FromArgb(218,227,230)):
            Over?PaintUI.Light:Parent.BackColor;
        Color ink=!Enabled?Color.FromArgb(102,120,130):Primary?Color.White:Quiet?PaintUI.Teal:PaintUI.Ink;
        PaintUI.Box(g,new Rectangle(1,1,Width-3,Height-3),bg,8,Focused&&ShowFocusCues?PaintUI.Teal:
            Quiet||Primary?Color.Transparent:PaintUI.Line);
        TextRenderer.DrawText(g,Text,Font,ClientRectangle,ink,TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|
            TextFormatFlags.HorizontalCenter|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding);
    }
}
sealed class WindowCard:SoftButton {
    public GameWindow W;public bool Selected;
    public WindowCard(GameWindow w){W=w;Text=w.Label;AccessibleName=w.Label+" "+w.Title;Height=88;}
    protected override void OnPaint(PaintEventArgs e){
        var g=e.Graphics;g.Clear(Color.White);g.SmoothingMode=SmoothingMode.AntiAlias;
        var c=Selected?PaintUI.Teal:PaintUI.Muted;
        PaintUI.Box(g,new Rectangle(2,2,Width-5,Height-5),Selected?PaintUI.Light:Over?Color.FromArgb(246,250,252):Color.White,11,
            Selected||Focused&&ShowFocusCues?PaintUI.Teal:PaintUI.Line,Selected?1.8f:1);
        PaintUI.Device(g,20,32,W.Game,c);
        PaintUI.Txt(g,W.Label,new Rectangle(63,14,Width-94,32),17,PaintUI.Ink,true);
        string sub=!W.Exists?"尚未打开":W.Minimized?"已最小化，请还原":W.Title;
        PaintUI.Txt(g,sub,new Rectangle(63,45,Width-96,26),14,PaintUI.Muted);
        if(Selected){
            using(var b=new SolidBrush(c))g.FillEllipse(b,Width-33,35,17,17);
            using(var p=new Pen(Color.White,1.9f))g.DrawLines(p,new[]{new Point(Width-29,43),new Point(Width-26,46),new Point(Width-20,40)});
        }
    }
}
sealed class PreviewSurface : Panel {
    public string Heading,Line; public bool Live;
    public PreviewSurface(){DoubleBuffered=true;BackColor=Color.White;}
    protected override void OnPaint(PaintEventArgs e){
        var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
        var r=new Rectangle(0,0,Width-1,Height-1);
        using(var outer=PaintUI.Curve(r,12)){
            g.SetClip(outer);
            using(var fill=new LinearGradientBrush(r,Color.FromArgb(29,53,71),Color.FromArgb(17,33,48),56))g.FillRectangle(fill,r);
            if(Live)return;
            int x=Width/2,y=Height/2-31;
            using(var p=new Pen(Color.FromArgb(17,148,194,203),1)){
                for(int a=0;a<Width;a+=24)g.DrawLine(p,a,0,a,Height);
                for(int b=0;b<Height;b+=24)g.DrawLine(p,0,b,Width,b);
            }
            using(var p=new Pen(Color.FromArgb(27,140,220,210),1)){
                g.DrawEllipse(p,x-95,y-95,190,190);g.DrawEllipse(p,x-68,y-68,136,136);
            }
            using(var p=new Pen(Color.FromArgb(155,235,218),2.8f)){
                p.LineJoin=LineJoin.Round;p.StartCap=p.EndCap=LineCap.Round;
                foreach(var a in new[]{-1,1})foreach(var b in new[]{-1,1}){
                    g.DrawLines(p,new[]{new Point(x+a*43,y+b*24),new Point(x+a*43,y+b*34),new Point(x+a*32,y+b*34)});
                }
                PaintUI.Box(g,new Rectangle(x-32,y-22,64,42),Color.FromArgb(32,73,84),5,Color.Transparent);
                using(var b=new SolidBrush(Color.FromArgb(92,176,171)))
                    g.FillPolygon(b,new[]{new Point(x-30,y+15),new Point(x-15,y-4),new Point(x,y+7),new Point(x+10,y-7),new Point(x+30,y+15)});
                using(var b=new SolidBrush(Color.FromArgb(255,208,127)))g.FillEllipse(b,x+13,y-16,9,9);
                g.DrawLine(p,x-53,y+1,x+53,y+1);
            }
            PaintUI.Txt(g,Heading??"",new Rectangle(8,y+58,Width-16,31),21,Color.White,true,true);
            PaintUI.Txt(g,Line??"",new Rectangle(6,y+92,Width-12,28),15,Color.FromArgb(193,216,224),false,true);
        }
    }
}
sealed class Picker:Form {
    readonly Preview mirror=new Preview();
    readonly Timer timer=new Timer{Interval=1800};
    readonly Panel cards=new Panel{AutoScroll=true,BackColor=Color.White};
    readonly PreviewSurface preview=new PreviewSurface();
    readonly List<WindowCard> tiles=new List<WindowCard>();
    string selected="",signature="",last=Preferences.LastKind();
    Label state,hint;SoftButton start,refresh;bool userPicked;
    public bool Auto,History;
    readonly CheckBox record=new CheckBox();
    public GameWindow Current {get{return tiles.Where(c=>c.Selected).Select(c=>c.W).FirstOrDefault();}}
    SoftButton ActionButton(string text,int x,int y,int w,int h,Action action,bool main=false,bool quiet=false){
        var b=new SoftButton{Text=text,Font=Style.F(main?19:15,true),Primary=main,Quiet=quiet,Bounds=new Rectangle(x,y,w,h)};
        b.Click+=delegate{action();};Controls.Add(b);return b;
    }
    public Picker(){
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);Text="明日方舟费用尺";ClientSize=new Size(980,660);BackColor=Color.White;
        MaximizeBox=true;MinimizeBox=true;MinimumSize=new Size(930,620);
        Font=Style.F(16);StartPosition=FormStartPosition.CenterScreen;AutoScaleMode=AutoScaleMode.Dpi;
        DoubleBuffered=true;FormBorderStyle=FormBorderStyle.Sizable;
        Style.Text(this,"选择游戏窗口",30,16,470,42,29,PaintUI.Ink,true);
        Style.Text(this,"选择你正在玩的窗口，确认右侧画面后再开始。",31,58,470,32,16,PaintUI.Muted);
        record.Bounds=new Rectangle(596,20,200,38);record.Text="同时记录操作";record.Checked=Engine.Saved;
        record.Font=Style.F(17,true);record.ForeColor=PaintUI.Teal;record.Anchor=AnchorStyles.Top|AnchorStyles.Right;Controls.Add(record);
        var explain=Style.Text(this,"",596,58,200,28,14,PaintUI.Muted);
        explain.Anchor=AnchorStyles.Top|AnchorStyles.Right;
        Action reflect=()=>{explain.Text=record.Checked?"进入战斗后自动记录":"仅计时和提示，可随时开启";};
        record.CheckedChanged+=delegate{reflect();};reflect();
        var history=ActionButton("查看历史记录",812,26,140,44,()=>{History=true;DialogResult=DialogResult.OK;});
        history.Anchor=AnchorStyles.Top|AnchorStyles.Right;
        Style.Text(this,"游戏窗口",31,110,150,34,17,PaintUI.Ink,true);
        refresh=ActionButton("重新查找",202,108,108,40,()=>Scan(true),false,true);
        cards.Anchor=AnchorStyles.Top|AnchorStyles.Bottom|AnchorStyles.Left;
        cards.Bounds=new Rectangle(28,153,276,305);Controls.Add(cards);
        var other=ActionButton("其他连接方式",28,470,276,44,()=>OpenManual(null));
        other.Anchor=AnchorStyles.Bottom|AnchorStyles.Left;
        var manual=Style.Text(this,"打开连接设置：模拟器、ADB、PC 窗口或录像",32,518,272,28,14,PaintUI.Muted);
        manual.Anchor=AnchorStyles.Bottom|AnchorStyles.Left;
        Style.Text(this,"画面预览",332,110,220,34,17,PaintUI.Ink,true);
        state=Style.Text(this,"",672,112,280,32,15,PaintUI.Teal,true);state.TextAlign=ContentAlignment.MiddleRight;
        state.Anchor=AnchorStyles.Top|AnchorStyles.Right;
        preview.Bounds=new Rectangle(332,153,620,391);
        preview.Anchor=AnchorStyles.Top|AnchorStyles.Bottom|AnchorStyles.Left|AnchorStyles.Right;
        preview.Resize+=delegate{if(preview.Live&&Current!=null)preview.Live=AttachPreview(Current);};
        Controls.Add(preview);
        hint=Style.Text(this,"",31,583,715,54,16,PaintUI.Muted);
        hint.Anchor=AnchorStyles.Bottom|AnchorStyles.Left|AnchorStyles.Right;
        start=ActionButton("开始识别",762,583,190,54,()=>Confirm(Current),true);
        start.Anchor=AnchorStyles.Bottom|AnchorStyles.Right;
        AcceptButton=start;
        timer.Tick+=delegate{Scan(false);};
        FormClosed+=delegate{timer.Stop();timer.Dispose();mirror.Dispose();};
        KeyPreview=true;KeyDown+=delegate(object sender,KeyEventArgs a){if(a.KeyCode==Keys.Escape)Close();};
    }
    bool AttachPreview(GameWindow window){
        if(window==null||!window.Exists||window.Minimized||IsDisposed)return false;
        var slot=preview.Bounds;slot.Inflate(-6,-6);
        return mirror.Attach(Handle,window.Handle,slot);
    }
    protected override void OnPaint(PaintEventArgs e){
        base.OnPaint(e);using(var p=new Pen(PaintUI.Line)){e.Graphics.DrawLine(p,0,100,Width,100);e.Graphics.DrawLine(p,0,Height-100,Width,Height-100);}
    }
    protected override void OnShown(EventArgs e){base.OnShown(e);Scan(false);timer.Start();}
    void Scan(bool force){
        var windows=GameWindow.Scan();string s=string.Join("|",windows.Select(w=>w.Key+"-"+w.Minimized+"-"+w.Title+"-"+w.Pid));
        if(s==signature&&!force)return;
        signature=s;
        var choice=windows.FirstOrDefault(w=>w.Key==selected);
        if(choice==null&&userPicked&&Current!=null)choice=windows.FirstOrDefault(w=>w.Game==Current.Game);
        if(choice==null||(!choice.Exists&&!userPicked&&windows.Any(w=>w.Exists)))
            choice=windows.FirstOrDefault(w=>w.Exists&&w.Game==last)??windows.FirstOrDefault(w=>w.Exists)
                ??windows.FirstOrDefault(w=>w.Game==last)??windows.First();
        cards.SuspendLayout();
        foreach(var button in tiles)button.Dispose();
        tiles.Clear();
        for(int i=0;i<windows.Count;i++){
            var win=windows[i];
            var card=new WindowCard(win){Left=0,Top=i*95,Width=windows.Count>2?250:273};
            card.Click+=delegate{userPicked=true;Choose(win);};
            tiles.Add(card);cards.Controls.Add(card);
        }
        cards.ResumeLayout();Choose(choice);
        if(force){refresh.Text="已刷新";var revert=new Timer{Interval=950};revert.Tick+=delegate{revert.Stop();revert.Dispose();if(!IsDisposed)refresh.Text="重新查找";};revert.Start();}
    }
    void Choose(GameWindow w){
        selected=w.Key;
        foreach(var btn in tiles){btn.Selected=btn.W==w;btn.Invalidate();}
        mirror.Dispose();preview.Live=false;
        bool multi=tiles.Count(c=>c.W.Exists&&c.W.Game==w.Game)>1;
        bool ready=w.Exists&&!w.Minimized;
        if(ready) preview.Live=AttachPreview(w);
        start.Enabled=ready;
        start.Text=multi&&ready?"选择实例":"开始识别";
        string app=w.Game=="mumu"?"MuMu":w.Game=="window"?"PC 客户端":"雷电模拟器";
        state.Text=!w.Exists?"等待打开游戏":w.Minimized?"窗口已最小化":preview.Live?"正在预览":"已找到窗口";
        state.ForeColor=ready?PaintUI.Teal:PaintUI.Muted;
        preview.Heading=!w.Exists?"等待 "+app+" 窗口":w.Minimized?"请还原游戏窗口":"暂时无法预览";
        preview.Line=!w.Exists?(w.Game=="window"?"打开《明日方舟》PC 版后，这里会自动更新。":"在 "+app+" 中打开《明日方舟》，这里会自动更新。"):
            w.Minimized?"从任务栏打开游戏，即可查看实时画面。":"仍可开始识别，连接时会再次检查画面。";
        hint.Text=!w.Exists?"已经打开游戏？点击“重新查找”，或使用其他连接方式。":
            w.Minimized?"请先从任务栏还原游戏，再开始识别。":multi?"检测到多个窗口。请在下一步核对模拟器实例或窗口名称。":
            "开始后请把游戏放在前台，可随时从费用尺打开操作记录。";
        preview.Invalidate();
    }
    void OpenManual(ManualSeed seed){
        try{
            using(var dialog=new ManualConnection(seed)){
                if(dialog.ShowDialog(this)==DialogResult.OK){
                    Auto=dialog.AutoSelected;
                    if(Engine.Saved!=record.Checked)Engine.Persist(record.Checked);
                    DialogResult=DialogResult.OK;
                }
            }
        }catch(Exception ex){MessageBox.Show(this,"无法打开连接设置。\n"+ex.Message,"连接未开始");}
    }
    void Confirm(GameWindow window){
        if(window==null){OpenManual(null);return;}
        if(!window.StillHere()){Scan(true);return;}
        try{
            if(window.Game=="mumu"||window.Game=="ldplayer"){
                var existing=GameWindow.Scan().Where(w=>w.Exists&&w.Game==window.Game).ToList();
                string root;int index;string reason;
                bool resolved=window.Game=="mumu"
                    ?TargetLocator.TryResolveMumu(window,out root,out index,out reason)
                    :TargetLocator.TryResolveLdPlayer(window,out root,out index,out reason);
                if(existing.Count!=1||!resolved){
                    var seed=new ManualSeed{Kind=window.Game,InstallPath=root??"",InstanceIndex=index>=0?index.ToString():"",WindowTitle=window.Title??""};
                    hint.Text=resolved?"检测到多个模拟器窗口，请手动核对安装目录和实例号。":"无法唯一确定模拟器实例，请手动选择安装目录和实例号。";
                    OpenManual(seed);
                    return;
                }
                var previous=Preferences.LoadOrDefault();
                string fingerprint=(window.Game=="mumu"?"mumu:":"ldplayer:")+Preferences.Stable(root)+":"+index.ToString();
                string device="";
                if(Preferences.Read(previous,"type")==window.Game&&Preferences.Read(previous,"target_fingerprint")==fingerprint)
                    device=Preferences.Read(previous,"device_id");
                if(window.Game=="ldplayer"&&string.IsNullOrWhiteSpace(device))device=TargetLocator.LdSerial(index);
                var target=new TargetConfigData{Type=window.Game,InstallPath=root,InstanceIndex=index,DeviceId=device,Fingerprint=fingerprint,Auto=true};
                Preferences.SaveTarget(previous,target);
                Auto=true;
                if(Engine.Saved!=record.Checked)Engine.Persist(record.Checked);
                DialogResult=DialogResult.OK;
                return;
            }
            if(window.Game=="window"){
                string fingerprint=TargetLocator.WindowFingerprint(window);
                var existing=GameWindow.Scan().Where(w=>w.Exists&&w.Game=="window").ToList();
                bool duplicate=existing.Count(w=>TargetLocator.WindowFingerprint(w)==fingerprint)>1;
                if(fingerprint==""||duplicate){
                    hint.Text="无法唯一确定 PC 窗口，请手动核对窗口标题。";
                    OpenManual(new ManualSeed{Kind="window",WindowTitle=window.Title??""});
                    return;
                }
                var previous=Preferences.LoadOrDefault();
                var target=new TargetConfigData{Type="window",WindowHandle=window.Handle.ToInt64(),WindowTitle=window.Title,WindowClass=window.Class,Fingerprint=fingerprint,Auto=true};
                Preferences.SaveTarget(previous,target);
                Auto=true;
                if(Engine.Saved!=record.Checked)Engine.Persist(record.Checked);
                DialogResult=DialogResult.OK;
                return;
            }
            OpenManual(new ManualSeed{Kind=window.Game,WindowTitle=window.Title??""});
        }catch(Exception ex){MessageBox.Show(this,"无法保存窗口选择。请检查配置文件。\n"+ex.Message,"连接未开始");}
    }
}
}
