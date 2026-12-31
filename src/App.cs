using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace RulerPlus {
static class Program {
    internal static EventWaitHandle Reopen;
    internal const string ReopenName=@"Local\ACBR_Plus_Open_20261213";
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [STAThread] static void Main(string[] args){
        try{SetProcessDpiAwarenessContext((IntPtr)(-4));}catch{}
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        Directory.SetCurrentDirectory(Engine.Root);
        Typeface.Init();
        bool layout=args.Contains("--layout-check");
        bool first;
        using(Reopen=new EventWaitHandle(false,EventResetMode.AutoReset,ReopenName+(layout?"_test":"")))
        using(var mutex=new Mutex(true,"Local\\ACBR_Plus_20261213"+(layout?"_test":""),out first)){
            if(!first){Reopen.Set();return;}
            try{
                bool history=false, auto=false;
                {
                    using(var p=new Picker()){
                        if(layout){
                            p.Shown+=delegate{
                                p.BeginInvoke(new Action(delegate{
                                    using(var bmp=new Bitmap(p.Width,p.Height)){p.DrawToBitmap(bmp,new Rectangle(0,0,p.Width,p.Height));bmp.Save("picker.png");}
                                    p.Close();
                                }));
                            };
                        }
                        var decision=p.ShowDialog();
                        if(!layout&&decision!=DialogResult.OK)return;
                        history=p.History;auto=p.Auto;
                    }
                }
                Application.Run(new Dashboard(layout,history,auto));
            }
            catch(Exception ex){MessageBox.Show(ex.Message,"启动失败");}
        }
    }
}
static class Style {
    public static Color Ink=Color.FromArgb(26,39,57),Sub=Color.FromArgb(77,97,120),Tint=Color.FromArgb(237,243,249),
        Accent=Color.FromArgb(0,111,106),Teal=Color.FromArgb(0,115,108),Warn=Color.FromArgb(174,80,7),Blue=Color.FromArgb(28,89,161);
    public static Font F(float size,bool bold=false){return Typeface.Get(size,bold);}
    public static Label Text(Control parent,string txt,int x,int y,int w,int h,float size,Color color,bool bold=false){
        var lab=new Label{Text=txt,Bounds=new Rectangle(x,y,w,h),ForeColor=color,Font=F(size,bold),
            TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true,BackColor=Color.Transparent};
        parent.Controls.Add(lab);return lab;
    }
    public static Button Btn(Control parent,string txt,int x,int y,int w,int h,Action click,bool main=false){
        var b=new SoftButton{Primary=main,Text=txt,Bounds=new Rectangle(x,y,w,h),BackColor=main?Accent:Color.White,ForeColor=main?Color.White:Ink,
            FlatStyle=FlatStyle.Flat,Font=F(15,true),Cursor=Cursors.Hand,UseVisualStyleBackColor=false};
        b.FlatAppearance.BorderSize=main?0:1;b.FlatAppearance.BorderColor=Color.FromArgb(202,213,226);
        b.Click+=delegate{click();};parent.Controls.Add(b);return b;
    }
}
sealed class EditBox : Form {
    TextBox who;NumericUpDown at,rowNum,colNum;ComboBox kind,dir;Label stamp,coords;
    Label whoLabel,kindLabel,framesLabel,detail,mapTitle,dirLabel,cellLabel,rowLabel,colLabel,cellHint,mapNote;
    Button accept,cancel,clear,removePhoto;
    Entry row;Placement pos;FieldGrid grid;MapView map;Panel layout;
    bool resetting,deployed=true;int deployHeight=580;
    public EditBox(Entry e,FieldGrid field){
        row=e;grid=field;pos=e.placement==null?new Placement{aspect=field==null?16.0/9:field.aspect}:e.placement.Copy();
        Text="核对操作";StartPosition=FormStartPosition.CenterParent;Font=Style.F(15);
        ClientSize=new Size(820,580);BackColor=Color.White;
        AutoScaleMode=AutoScaleMode.Dpi;FormBorderStyle=FormBorderStyle.Sizable;MinimizeBox=MaximizeBox=true;
        MinimumSize=new Size(800,590);
        whoLabel=Style.Text(this,"干员 / 召唤物 / 道具",24,10,248,28,15,Style.Sub,true);
        who=new TextBox{Text=e.@operator=="待识别"?"":e.@operator,Bounds=new Rectangle(24,40,248,32),MaxLength=32,Font=Style.F(16)};Controls.Add(who);
        kindLabel=Style.Text(this,"操作",292,10,152,28,15,Style.Sub,true);
        kind=new ComboBox{Bounds=new Rectangle(292,40,152,32),DropDownStyle=ComboBoxStyle.DropDownList,Font=Style.F(15)};
        kind.Items.AddRange(new object[]{"部署干员","开技能","关技能","蓄力 / 充能","撤退","部署召唤物","放置道具"});
        kind.SelectedIndex=e.action=="deploy"?(e.kind=="summon"?5:e.kind=="item"?6:0):e.action=="retreat"?4:e.action=="stop_skill"?2:e.charged?3:1;Controls.Add(kind);
        framesLabel=Style.Text(this,"累计帧",476,10,112,28,15,Style.Sub,true);
        at=new NumericUpDown{Bounds=new Rectangle(476,40,112,32),Minimum=0,Maximum=9999999,Value=e.elapsed_frames};Controls.Add(at);
        stamp=Style.Text(this,Clock.Show(e.elapsed_frames),596,38,140,34,23,Style.Accent,true);
        stamp.Font=Typeface.Get(23,false,true);at.Font=Typeface.Get(18,false,true);
        at.ValueChanged+=delegate{stamp.Text=Clock.Show((int)at.Value);};
        layout=new Panel{Bounds=new Rectangle(0,82,820,422),BackColor=Style.Tint};Controls.Add(layout);
        mapTitle=Style.Text(layout,"部署落点",24,8,160,34,17,Style.Ink,true);
        coords=Style.Text(layout,"",184,8,320,34,15,Style.Accent,true);coords.TextAlign=ContentAlignment.MiddleRight;
        map=new MapView(layout,24,44,520,300){Cursor=Cursors.Cross};
        map.Bind(pos,null,"点击定位");map.Pick=delegate(double x,double y){pos.Mark(x,y);ResetNumbers();};
        mapNote=Style.Text(layout,"直接点图改落点。百分比从画面左上角起，依次为横向和纵向。",24,368,520,40,14,Style.Sub);
        dirLabel=Style.Text(layout,"朝向",590,8,206,30,15,Style.Sub,true);
        dir=new ComboBox{Bounds=new Rectangle(590,42,206,34),DropDownStyle=ComboBoxStyle.DropDownList,Font=Style.F(15)};
        dir.Items.AddRange(Placement.Names);dir.SelectedIndex=Math.Max(0,Array.IndexOf(Placement.Directions,pos.direction));layout.Controls.Add(dir);
        dir.SelectedIndexChanged+=delegate{pos.direction=Placement.Directions[dir.SelectedIndex];UpdateMap();};
        cellLabel=Style.Text(layout,"手填格号（可选）",590,88,206,30,15,Style.Sub,true);
        rowNum=Number(590,pos.row);colNum=Number(590,pos.column);
        rowLabel=Style.Text(layout,"行",654,118,28,30,15,Style.Sub);colLabel=Style.Text(layout,"列",750,118,28,30,15,Style.Sub);
        cellHint=Style.Text(layout,"左上角是 1 行 1 列。\n两项填 0 恢复自动定位。",590,156,206,58,14,Style.Sub);
        rowNum.ValueChanged+=delegate{Numbers();};colNum.ValueChanged+=delegate{Numbers();};
        clear=Style.Btn(layout,"清除落点",590,222,206,40,delegate{pos.Mark(-1,-1);ResetNumbers();});
        removePhoto=Style.Btn(layout,"移除缩略图",590,268,206,40,delegate{pos.photo=null;map.Bind(null,null,"");map.Bind(pos,null,"点击定位");UpdateMap();});
        detail=Style.Text(this,e.detail??"",24,510,514,56,14,Style.Sub);
        cancel=Style.Btn(this,"取消",554,510,100,42,()=>Close());
        accept=Style.Btn(this,"确认记录",666,510,130,42,Accept,true);
        CancelButton=cancel;AcceptButton=accept;
        Resize+=delegate{LayoutBox();};
        kind.SelectedIndexChanged+=delegate{Adjust();};
        LayoutBox();Adjust();UpdateMap();
    }
    NumericUpDown Number(int x,int n){
        var a=new NumericUpDown{Minimum=0,Maximum=99,Value=n,Bounds=new Rectangle(x,120,62,34),Font=Style.F(15)};layout.Controls.Add(a);return a;
    }
    void LayoutBox(){
        if(who==null||map==null||detail==null)return;
        int w=ClientSize.Width,h=ClientSize.Height,margin=24,gap=20;
        int stampW=140,framesW=112,kindW=152;
        int stampX=Math.Max(margin,w-margin-stampW);
        int framesX=stampX-gap-framesW;
        int kindX=framesX-gap-kindW;
        int whoW=Math.Max(220,kindX-gap-margin);
        whoLabel.SetBounds(margin,10,whoW,28);
        who.SetBounds(margin,40,whoW,32);
        kindLabel.SetBounds(kindX,10,kindW,28);
        kind.SetBounds(kindX,40,kindW,32);
        framesLabel.SetBounds(framesX,10,framesW,28);
        at.SetBounds(framesX,40,framesW,32);
        stamp.SetBounds(stampX,38,stampW,34);
        int btnH=42,bottom=18;
        int btnY=Math.Max(80,h-bottom-btnH);
        int acceptW=130,cancelW=100;
        int acceptX=Math.Max(margin,w-margin-acceptW);
        int cancelX=acceptX-12-cancelW;
        accept.SetBounds(acceptX,btnY,acceptW,btnH);
        cancel.SetBounds(cancelX,btnY,cancelW,btnH);
        int detailY=Math.Max(76,btnY-10);
        detail.SetBounds(margin,detailY,Math.Max(120,cancelX-gap-margin),56);
        if(deployed){
            int panelTop=82;
            int panelH=Math.Max(220,btnY-16-panelTop);
            layout.SetBounds(0,panelTop,w,panelH);
            int rightW=206;
            int rightX=Math.Max(margin+220,w-margin-rightW);
            int mapLeft=margin,mapTop=44;
            int mapW=Math.Max(160,rightX-20-mapLeft);
            mapTitle.SetBounds(mapLeft,8,160,34);
            coords.SetBounds(mapLeft+160,8,Math.Max(60,mapW-160),34);
            int noteH=40;
            int noteY=Math.Max(mapTop+120,panelH-12-noteH);
            int mapH=Math.Max(120,noteY-8-mapTop);
            map.SetBounds(mapLeft,mapTop,mapW,mapH);
            mapNote.SetBounds(mapLeft,noteY,mapW,noteH);
            dirLabel.SetBounds(rightX,8,rightW,30);
            dir.SetBounds(rightX,42,rightW,34);
            cellLabel.SetBounds(rightX,88,rightW,30);
            rowNum.SetBounds(rightX,118,62,34);
            rowLabel.SetBounds(rightX+64,118,28,30);
            colNum.SetBounds(rightX+96,118,62,34);
            colLabel.SetBounds(rightX+160,118,28,30);
            cellHint.SetBounds(rightX,156,rightW,58);
            clear.SetBounds(rightX,222,rightW,40);
            removePhoto.SetBounds(rightX,268,rightW,40);
        }
    }
    void Adjust(){
        bool deploy=kind.SelectedIndex==0||kind.SelectedIndex>=5;
        if(deployed==deploy){LayoutBox();return;}
        deployed=deploy;
        if(deploy){
            MinimumSize=new Size(800,590);
            layout.Visible=true;
            if(WindowState==FormWindowState.Normal)
                ClientSize=new Size(Math.Max(ClientSize.Width,820),Math.Max(deployHeight,560));
        }else{
            if(WindowState==FormWindowState.Normal)deployHeight=Math.Max(ClientSize.Height,560);
            MinimumSize=new Size(800,240);
            layout.Visible=false;
            if(WindowState==FormWindowState.Normal)ClientSize=new Size(ClientSize.Width,176);
        }
        LayoutBox();
    }
    void ResetNumbers(){resetting=true;rowNum.Value=colNum.Value=0;resetting=false;UpdateMap();}
    void Numbers(){
        if(resetting)return;
        pos.SetCell((int)rowNum.Value,(int)colNum.Value,grid);
        UpdateMap();
    }
    void UpdateMap(){
        coords.Text=(pos.row>0&&pos.column>0?pos.Place(grid)+"   ":"")+pos.Percent;
        map.Invalidate();
    }
    void Accept(){
        string name=who.Text.Trim();
        if(name.Length==0||name=="待识别"){MessageBox.Show("请填写干员、召唤物或道具名。");return;}
        int k=kind.SelectedIndex;
        bool deploy=k==0||k>=5;
        if(deploy&&((pos.row==0)!=(pos.column==0))){MessageBox.Show("请同时填写行和列，或都设为 0。");return;}
        if(deploy&&grid!=null&&(pos.row>grid.rows||pos.column>grid.cols)){MessageBox.Show("手填格号超出本局地图，请检查行和列。");return;}
        row.@operator=name;
        row.kind=k==5?"summon":k==6?"item":null;
        row.action=deploy?"deploy":k==2?"stop_skill":k==4?"retreat":"skill";row.charged=k==3;
        row.placement=deploy?pos:null;
        if(row.elapsed_frames!=(int)at.Value){
            row.elapsed_frames=(int)at.Value;row.total_frames_in_cycle=0;row.logical_frame=0;
        }
        row.review=false;row.source="手动";row.detail="已人工确认";row.linked=true;DialogResult=DialogResult.OK;
    }
}
sealed partial class Dashboard:Form {
    readonly Engine engine=new Engine();
    readonly System.Windows.Forms.Timer tick=new System.Windows.Forms.Timer{Interval=64};
    readonly bool layout;
    static readonly string folder=Path.Combine(Engine.Root,"增强记录"),referenceFile=Path.Combine(Engine.Root,"提示轴.json");
    readonly SerialSaveQueue<RunFile> saves=new SerialSaveQueue<RunFile>(delegate(string path,RunFile snapshot){snapshot.Save(path);});
    readonly Dictionary<string,long> saveVersions=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string,string> saveLabels=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
    string saveFailure="";
    RunFile run=new RunFile(),reference=new RunFile();
    RunFile pausedRun;string pausedDraft;int pausedGen=-1;
    readonly Queue<Engine.Notice> accepted=new Queue<Engine.Notice>();
    string draft="",note="每局独立保存，双击条目可修改。",refTitle="";
    int generation=-1;bool editing,savingError,waitingToClose,discardingSaves;
    Button locate;
    string lastSaved="";
    Label connection,mode,next,stats,footer,clock,refLabel;
    DataGridView list;
    Button launch,disable,saveRef;
    TimerOverlay overlay;
    bool floatWaiting,floatLaunched,floatWaitWindow,reselectPending;int floatMode,floatIgnoredConnection;long floatDeadline;
    const int FloatWaitMs=15000;
    ContextMenuStrip floatMenu;
    Button toggle,calibrate,freeze;bool refreshing;
    FieldGrid earlyGrid;Placement earlyMap;int earlyGen=-1;long pendingPhoto;
    Label nextPlace,previewText,previewTitle;MapView nextMap,selectedMap;CheckBox keep;
    NotifyIcon tray;
    ToolStripMenuItem trayToggle;
    bool exiting;
    readonly DashboardSaveClose saveClose=new DashboardSaveClose();
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    static Icon TrayImage(bool on){
        using(var bitmap=new Bitmap(32,32))using(var g=Graphics.FromImage(bitmap)){
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using(var b=new SolidBrush(on?Color.FromArgb(206,74,50):Style.Accent))g.FillEllipse(b,1,1,30,30);
            if(on)g.FillRectangle(Brushes.White,10,10,12,12);
            else for(int i=0;i<3;i++)g.FillRectangle(Brushes.White,9,9+6*i,i==2?9:14,3);
            IntPtr h=bitmap.GetHicon();
            try{using(var tmp=Icon.FromHandle(h))return (Icon)tmp.Clone();}finally{DestroyIcon(h);}
        }
    }
    void SetRecording(bool on,bool persist){
        if(!on&&engine.Recording){
            CacheNotices();
            if(!editing&&DrainNotices())RefreshList();
        }
        if(on&&pausedRun!=null){
            if(pausedGen==engine.Generation&&!savingError){
                run=pausedRun;draft=pausedDraft;generation=pausedGen;RefreshList();
            }
            pausedRun=null;pausedDraft=null;pausedGen=-1;
        }
        engine.Change(on);
        toggle.Text=on?"停止记录":"开启记录";
        if(tray!=null){
            trayToggle.Text=toggle.Text;
            tray.Text=on?"费用尺 · 已开启记录":"费用尺 · 记录已关闭";
            var old=tray.Icon;tray.Icon=TrayImage(on);if(old!=null)old.Dispose();
        }
        note=on?"已开启记录。最小化可在后台记录，点右上角 × 会停止记录并收起窗口。":"记录已关闭。计时和提示照常运行，点击费用尺上的“记录”可重新打开本窗口。";
        if(persist)try{Engine.Persist(on);}catch{note="本次切换已生效，但无法保存开关设置。";}
        UpdateScreen();
    }
    void CreateTray(){
        var menu=new ContextMenuStrip{Font=Style.F(14)};
        menu.Items.Add("打开操作记录",null,delegate{Expand();});
        trayToggle=new ToolStripMenuItem("开启记录");menu.Items.Add(trayToggle);
        trayToggle.Click+=delegate{SetRecording(!engine.Recording,true);};
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出费用尺",null,delegate{exiting=true;Close();});
        tray=new NotifyIcon{ContextMenuStrip=menu};
        tray.MouseClick+=delegate(object s,MouseEventArgs e){if(e.Button==MouseButtons.Left)Expand();};
    }
    void ReleaseResources(){
        if(floatMenu!=null){floatMenu.Dispose();floatMenu=null;}
        if(tray==null)return;
        tray.Visible=false;
        if(tray.Icon!=null)tray.Icon.Dispose();
        if(tray.ContextMenuStrip!=null)tray.ContextMenuStrip.Dispose();
        tray.Dispose();tray=null;
    }
    readonly bool historyMode,quick;
    public Dashboard(bool test,bool history,bool auto){
        historyMode=history;quick=auto;
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);layout=test;Text="明日方舟费用尺  ·  操作记录";Font=Style.F(15);BackColor=Color.White;
        StartPosition=FormStartPosition.CenterScreen;FormBorderStyle=FormBorderStyle.Sizable;
        AutoScaleMode=AutoScaleMode.None;float startScale=InitialDpiScale();
        ClientSize=new Size(ScaleInt(1040f,startScale),ScaleInt(700f,startScale));MaximizeBox=true;MinimizeBox=true;
        MinimumSize=new Size(ScaleInt(1000f,startScale),ScaleInt(720f,startScale));
        head=new Panel{Bounds=new Rectangle(0,0,1040,76),BackColor=Style.Ink,Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right};Controls.Add(head);
        title=Style.Text(head,"战斗记录",22,8,315,34,22,Color.White,true);
        connection=Style.Text(head,"正在连接本机费用尺…",23,40,732,29,15,Color.FromArgb(192,213,231));
        connection.Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right;
        clock=Style.Text(head,"--:--:--",771,8,245,58,32,Color.FromArgb(130,228,216),true);
        clock.TextAlign=ContentAlignment.MiddleRight;clock.Font=Typeface.Get(40,false,true);
        clock.Anchor=AnchorStyles.Top|AnchorStyles.Right;
        strip=new Panel{Bounds=new Rectangle(0,76,1040,134),BackColor=Style.Tint,Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right};Controls.Add(strip);
        nextMap=new MapView(strip,23,11,200,112);
        refLabel=Style.Text(strip,"下一步",240,8,506,24,14,Style.Sub,true);
        refLabel.Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right;
        next=Style.Text(strip,"还没有设置提示轴",238,32,508,44,22,Style.Ink,true);
        next.Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right;
        nextPlace=Style.Text(strip,"",240,76,506,34,17,Style.Accent,true);
        nextPlace.Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right;
        disable=Style.Btn(strip,"停用提示",762,45,116,44,DisableReference);
        disable.Anchor=AnchorStyles.Top|AnchorStyles.Right;
        compact=Style.Btn(strip,"悬浮模式",890,45,126,44,delegate{},true);
        compact.Click+=delegate{ShowFloatMenu(compact);};
        compact.Anchor=AnchorStyles.Top|AnchorStyles.Right;
        toggle=Style.Btn(this,"开启记录",23,218,128,42,()=>SetRecording(!engine.Recording,true),true);
        toggle.Anchor=AnchorStyles.Top|AnchorStyles.Left;
        mode=Style.Text(this,"记录已关闭",163,218,250,42,15,Style.Accent,true);
        mode.Anchor=AnchorStyles.Top|AnchorStyles.Left;
        keep=new CheckBox{Bounds=new Rectangle(426,220,160,38),Text="保存落点缩略图",ForeColor=Style.Sub,Font=Style.F(15),
            Checked=layout||!File.Exists(Path.Combine(Engine.Root,"map-images.off")),Anchor=AnchorStyles.Top|AnchorStyles.Left};
        engine.KeepMap=keep.Checked;
        keep.CheckedChanged+=delegate{
            engine.KeepMap=keep.Checked;
            try{string path=Path.Combine(Engine.Root,"map-images.off");
                if(!keep.Checked)File.WriteAllText(path,"1");else if(File.Exists(path))File.Delete(path);
                note=keep.Checked?"新部署会在本机记录中附带一张游戏缩略图。":"新部署只保存坐标和朝向，不附带画面。";
            }catch{note="本次切换生效，但无法保存缩略图开关。";}
        };
        Controls.Add(keep);
        stats=Style.Text(this,"",676,218,340,42,15,Style.Sub);stats.TextAlign=ContentAlignment.MiddleRight;
        stats.Anchor=AnchorStyles.Top|AnchorStyles.Right;
        list=new DataGridView{Bounds=new Rectangle(23,276,732,264),AllowUserToAddRows=false,AllowUserToDeleteRows=false,
            AllowUserToResizeRows=false,AllowUserToResizeColumns=false,MultiSelect=false,ReadOnly=true,RowHeadersVisible=false,
            SelectionMode=DataGridViewSelectionMode.FullRowSelect,BorderStyle=BorderStyle.None,GridColor=Style.Tint,
            BackgroundColor=Color.FromArgb(248,250,252),CellBorderStyle=DataGridViewCellBorderStyle.SingleHorizontal,
            EnableHeadersVisualStyles=false,ColumnHeadersBorderStyle=DataGridViewHeaderBorderStyle.None,ColumnHeadersHeight=38,
            Anchor=AnchorStyles.Top|AnchorStyles.Bottom|AnchorStyles.Left|AnchorStyles.Right};
        list.RowTemplate.Height=38;
        list.ColumnHeadersDefaultCellStyle.BackColor=Style.Tint;list.ColumnHeadersDefaultCellStyle.ForeColor=Style.Sub;
        list.ColumnHeadersDefaultCellStyle.Font=Style.F(14,true);
        list.DefaultCellStyle.Font=Style.F(15);list.DefaultCellStyle.BackColor=Color.White;list.DefaultCellStyle.ForeColor=Style.Ink;
        list.DefaultCellStyle.SelectionBackColor=Color.FromArgb(209,236,233);list.DefaultCellStyle.SelectionForeColor=Style.Ink;
        string[] titles={"  时间","帧","干员 / 物件","操作","落点","朝向","来源","状态"};int[] widths={94,52,106,96,133,64,53,69};
        for(int i=0;i<titles.Length;i++)list.Columns.Add(new DataGridViewTextBoxColumn{HeaderText=titles[i],Width=widths[i],SortMode=DataGridViewColumnSortMode.NotSortable});
        list.CellDoubleClick+=delegate(object sender,DataGridViewCellEventArgs a){if(a.RowIndex>=0)Edit(false);};
        list.Columns[0].DefaultCellStyle.Font=Typeface.Get(17,false,true);
        list.Columns[1].DefaultCellStyle.Font=Typeface.Get(16,false,true);
        list.Columns[4].DefaultCellStyle.Font=Style.F(14);
        list.Columns[5].DefaultCellStyle.Font=Style.F(15,true);
        Controls.Add(list);
        side=new Panel{Bounds=new Rectangle(770,276,246,264),BackColor=Style.Tint,Anchor=AnchorStyles.Top|AnchorStyles.Bottom|AnchorStyles.Right};Controls.Add(side);
        previewTitle=Style.Text(side,"部署位置",10,4,226,30,15,Style.Ink,true);
        selectedMap=new MapView(side,10,38,226,130){Cursor=Cursors.Hand,Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right};
        selectedMap.Click+=delegate{if(Selected()==null&&earlyMap!=null)EditBoard(earlyMap,earlyGen);else Edit(false);};
        previewText=Style.Text(side,"",10,174,226,32,15,Style.Accent,true);
        previewText.Anchor=AnchorStyles.Bottom|AnchorStyles.Left|AnchorStyles.Right;
        freeze=Style.Btn(side,"暂停取图校准",9,214,122,38,FreezeMap,true);
        freeze.Anchor=AnchorStyles.Bottom|AnchorStyles.Left;
        calibrate=Style.Btn(side,"用部署图",136,214,101,38,Calibrate);
        calibrate.Anchor=AnchorStyles.Bottom|AnchorStyles.Right;
        list.SelectionChanged+=delegate{ShowSelected();};
        addEntry=Style.Btn(this,"补录",23,554,76,42,()=>Edit(true));addEntry.Anchor=AnchorStyles.Bottom|AnchorStyles.Left;
        checkEntry=Style.Btn(this,"核对",107,554,76,42,()=>Edit(false));checkEntry.Anchor=AnchorStyles.Bottom|AnchorStyles.Left;
        removeEntry=Style.Btn(this,"删除",191,554,76,42,Remove);removeEntry.Anchor=AnchorStyles.Bottom|AnchorStyles.Left;
        historyBtn=Style.Btn(this,"载入历史",275,554,110,42,LoadHistory);historyBtn.Anchor=AnchorStyles.Bottom|AnchorStyles.Left;
        folderBtn=Style.Btn(this,"记录目录",393,554,110,42,()=>{Directory.CreateDirectory(folder);Process.Start("explorer.exe","\""+folder+"\"");});folderBtn.Anchor=AnchorStyles.Bottom|AnchorStyles.Left;
        locate=Style.Btn(this,"定位上局文件",511,554,138,42,LocateLast);locate.Anchor=AnchorStyles.Bottom|AnchorStyles.Left;
        locate.Enabled=false;
        editHint=Style.Text(this,"双击可修改落点与朝向",659,554,181,42,15,Style.Sub);
        editHint.Anchor=AnchorStyles.Bottom|AnchorStyles.Left|AnchorStyles.Right;
        saveRef=Style.Btn(this,"设为提示轴",856,554,160,42,UseCurrent,true);
        saveRef.Anchor=AnchorStyles.Bottom|AnchorStyles.Right;
        launch=Style.Btn(this,"选择游戏窗口",23,604,150,40,Launch);
        launch.Anchor=AnchorStyles.Bottom|AnchorStyles.Left;
        minHint=Style.Text(this,"最小化可继续记录，点 × 停录并收起",185,604,527,40,15,Style.Sub);
        minHint.Anchor=AnchorStyles.Bottom|AnchorStyles.Left|AnchorStyles.Right;
        obs=Style.Btn(this,"OBS 录制说明",728,604,148,40,()=>MessageBox.Show(this,
            "方法一  ·  窗口捕获\n先连接游戏，添加「窗口捕获」，选择\n[ruler-app.exe] 明日方舟费用尺 - OBS。\n捕获方法选「自动」。若旧来源画面异常，请新建一个来源。\n在「悬浮模式」选择 纯计时 / 计时与提示 / 完整辅助（含部署图），\n主窗隐藏后窗口捕获跟随统一白色 HUD；返回主窗恢复纯计时。\n\n"+
            "方法二  ·  浏览器来源（纯计时，仍为星空背景）\n添加「浏览器」，勾选「本地文件」，选择费用尺目录中的\nOBS-clock.html，宽度填 480，高度填 128。\n纯计时仍可用此页面，计时器保持运行，无需开启操作记录。\n\n"+
            "把来源放在游戏上方。费用条停走时，~ 表示按战斗速度估算。",
            "用 OBS 录制费用尺",MessageBoxButtons.OK,MessageBoxIcon.Information));
        obs.Anchor=AnchorStyles.Bottom|AnchorStyles.Right;
        exitBtn=Style.Btn(this,"退出费用尺",888,604,128,40,()=>{exiting=true;Close();});
        exitBtn.Anchor=AnchorStyles.Bottom|AnchorStyles.Right;
        footer=Style.Text(this,note,23,652,994,36,14,Style.Sub);
        footer.Anchor=AnchorStyles.Bottom|AnchorStyles.Left|AnchorStyles.Right;
        LayoutDashboard();
        overlay=new TimerOverlay(engine,Expand,CloseTimerFromOverlay);
        tick.Tick+=delegate{UpdateScreen();};
        Shown+=delegate{Init();};
        FormClosing+=delegate(object sender,FormClosingEventArgs a){
            if(exiting)CancelFloatRequest();
            if(!layout&&!exiting&&a.CloseReason==CloseReason.UserClosing){
                a.Cancel=true;
                bool pending=floatWaiting||engine.WaitingForWindow||reselectPending;
                CancelFloatRequest();reselectPending=false;
                if(pending){
                    int oldConnection=engine.Connection;
                    if(oldConnection>0)floatIgnoredConnection=oldConnection;
                    try{engine.StopTimer();}catch{}
                    if(overlay!=null&&overlay.Visible)overlay.Hide();
                }
                if(engine.Recording)SetRecording(false,true);
                Hide();return;
            }
            if(!layout&&!editing)DrainNotices();
            if(exiting&&!saveClose.ExitRequested&&!discardingSaves){
                saveClose.RequestExit();
                if(engine.Recording)SetRecording(false,true);
                CacheNotices();
                DrainNotices();
                engine.Stop();
            }
            if(exiting)saveClose.Request(true,saves.HasPending,discardingSaves,Engine.Now);
            var closeDecision=saveClose.Request(false,saves.HasPending,discardingSaves,Engine.Now);
            exiting=saveClose.ExitRequested;
            waitingToClose=closeDecision!=SaveCloseDecision.Proceed;
            if(closeDecision!=SaveCloseDecision.Proceed){
                a.Cancel=true;
                if(closeDecision==SaveCloseDecision.TimedOut){
                    if(MessageBox.Show(this,"仍有记录未写入。放弃后台队列并退出？","未保存",MessageBoxButtons.YesNo,MessageBoxIcon.Warning)==DialogResult.Yes){
                        discardingSaves=true;saveClose.Reset();BeginInvoke(new Action(Close));return;
                    }
                    saveClose.ContinueWaiting(Engine.Now);
                }
                note="正在后台保存记录…";tick.Start();return;
            }
            if(discardingSaves)saves.Stop(false,TimeSpan.FromMilliseconds(50));
            else saves.Stop(true,TimeSpan.FromMilliseconds(50));
            saveClose.Reset();waitingToClose=false;
            engine.Stop();if(exiting)engine.WaitTimer(500);
            tick.Stop();
            if(overlay!=null&&!overlay.IsDisposed)overlay.Dispose();
            overlay=null;
            ReleaseResources();
        };
    }
    void Init(){
        if(layout){
            string image=null;double ratio=16.0/9;
            if(File.Exists("layout-field.png"))using(var bmp=new Bitmap("layout-field.png")){
                var pix=new Pixels();pix.Copy(bmp);var frame=new MapFrame(pix);image=frame.Encode();ratio=frame.Aspect;
            }
            Func<string,string,int,double,double,Entry> demo=delegate(string name,string facing,int t,double u,double v){
                var x=Entry.Make(Clock.Manual(t),"deploy",name,"增强","放置与朝向已记录",false);
                x.placement=new Placement{photo=image,aspect=ratio,x=u,y=v,direction=facing};return x;
            };
            run.Add(demo("德克萨斯","right",129,.53,.457));
            run.Add(Entry.Make(Clock.Manual(304),"skill","德克萨斯","增强","",false));
            var token=demo("棋子","none",453,.608,.386);token.kind="summon";run.Add(token);
            var item=demo("障碍物","none",569,.723,.571);item.kind="item";run.Add(item);
            run.Add(demo("能天使","left",695,.872,.232));
            RefreshList();reference=run.Reference();reference.events.RemoveAll(e=>e.elapsed_frames<569);
            refTitle="提示轴";SetRecording(false,false);
            engine.Latest=Clock.Manual(515);engine.Latest.Seen=Engine.Now;engine.Latest.Width=1280;engine.Latest.Height=720;
            engine.Online=engine.Active=true;engine.LogState="战斗中";UpdateScreen();
            using(var bmp=new Bitmap(Width,Height)){DrawToBitmap(bmp,new Rectangle(0,0,Width,Height));bmp.Save("layout.png");}
            overlay.LayoutSample(HudSamples.Pure(),0,"timer-pure.png");
            engine.Latest.Elapsed=658;engine.Latest.Seen=Engine.Now;UpdateScreen();
            overlay.LayoutSample(HudSamples.At658(),1,"timer-hint.png");
            overlay.LayoutSample(HudSamples.At658(),2,"timer-map.png");
            using(var dialog=new EditBox(run.events.Last(),null)){
                dialog.StartPosition=FormStartPosition.Manual;dialog.Location=new Point(-19000,-19000);dialog.Show();
                using(var bmp=new Bitmap(dialog.Width,dialog.Height)){dialog.DrawToBitmap(bmp,new Rectangle(0,0,dialog.Width,dialog.Height));bmp.Save("position.png");}
            }
            Close();return;
        }
        string warning="";
        try{
            if(File.Exists(referenceFile)){reference=RunFile.Load(referenceFile);refTitle="提示轴";}
        }catch(Exception){warning="提示轴无法读取，已保留原文件。";}
        try{
            Directory.CreateDirectory(folder);
            string last;int skipped;
            run=RunFile.Latest(folder,out last,out skipped);
            if(skipped>0)warning+="已跳过 "+skipped+" 份无法读取的记录。";
            if(last!=null){
                draft="";lastSaved=last;locate.Enabled=true;
            }
        }catch(Exception e){warning+="读取历史记录失败 · "+e.Message;}
        RefreshList();CreateTray();engine.Start();SetRecording(Engine.Saved,false);tray.Visible=true;tick.Start();
        if(historyMode)note="你可以浏览或修改记录。点击“选择游戏窗口”连接游戏。";
        else StartRuler(quick);
        if(warning!="")note=warning+" "+note;
    }
    bool Running(){return engine.Running;}
    void Launch(){
        if(reselectPending){note="正在停止等待，请稍候再选择游戏窗口。";PaintStatus();return;}
        if(engine.WaitingForWindow||(floatWaiting&&floatWaitWindow)){RequestReselect();return;}
        if(Running()){note="费用尺正在运行。如需换窗口，请在计时尺上右键选择「关闭费用尺」，再点「选择游戏窗口」。";PaintStatus();return;}
        bool history=false,auto=false;
        editing=true;
        try{using(var pick=new Picker()){
            if(pick.ShowDialog(this)!=DialogResult.OK)return;
            history=pick.History;auto=pick.Auto;
        }}finally{editing=false;}
        if(history){LoadHistory();return;}
        SetRecording(Engine.Saved,false);StartRuler(auto);
    }
    bool StartRuler(bool matched,bool waitForWindow=false){
        try{
            if(Running()){note="费用尺正在连接或退出，请稍候再试。";return false;}
            if(engine.Core==null&&!File.Exists(Path.Combine(Engine.Root,"ruler_timer.dll"))){note="启动失败 · 未找到计时核心。";return false;}
            if(!engine.Launch(waitForWindow)){note="启动失败 · 费用尺未能启动。";return false;}
            if(overlay!=null){overlay.SetMode(0);if(!overlay.Visible)overlay.EnsureShown();}
            note=matched?"正在连接所选窗口。请把游戏放在前台。":waitForWindow?"正在重新连接费用尺，查找游戏窗口…":"正在连接费用尺，请稍候。";
            return true;
        }catch(Exception ex){note="启动失败 · "+ex.Message;return false;}
    }
    void RequestReselect(){
        if(layout||reselectPending)return;
        CancelFloatRequest();
        if(overlay!=null&&overlay.Visible)overlay.Hide();
        RestoreMain(false);
        int oldConnection=engine.Connection;
        if(oldConnection>0)floatIgnoredConnection=oldConnection;
        try{engine.StopTimer();}catch{}
        reselectPending=true;
        note="正在停止等待，随后选择游戏窗口…";
        try{if(!tick.Enabled)tick.Start();}catch{}
        PaintStatus();
    }
    void PumpReselect(){
        if(!reselectPending)return;
        if(engine.Busy||engine.Running)return;
        if(!engine.WaitTimer(0))return;
        reselectPending=false;
        note="请选择游戏窗口。";
        Launch();
    }
    string NewDraft(){return Path.Combine(folder,DateTime.Now.ToString("yyyyMMdd_HHmmss_fff")+"_"+Guid.NewGuid().ToString("N").Substring(0,5)+".json");}
    bool Save(){
        if(draft=="")draft=NewDraft();
        try{
            string path=draft;long id=saves.Enqueue(path,run.Snapshot());
            saveVersions[path]=id;
            string label=run.result==null?null:BattleWatch.Caption(run.result);
            if(!string.IsNullOrEmpty(label))saveLabels[path]=label;
            savingError=false;saveFailure="";
            note="正在后台保存到 增强记录\\"+Path.GetFileName(path);
            return true;
        }catch(Exception ex){note="无法加入保存队列 · "+ex.Message;savingError=true;saveFailure=ex.Message;return false;}
    }
    void DrainSaveCompletions(){
        SaveCompletion<RunFile> result;
        while(saves.TryDequeue(out result)){
            long latest;
            if(!saveVersions.TryGetValue(result.Path,out latest)||result.Id!=latest)continue;
            if(result.Error!=null){
                savingError=true;saveFailure=result.Error.Message;
                saveVersions[result.Path]=result.Id;
                if(string.Equals(draft,result.Path,StringComparison.OrdinalIgnoreCase))note="保存失败，后台将重试 · "+saveFailure;
                continue;
            }
            if(string.Equals(draft,result.Path,StringComparison.OrdinalIgnoreCase)){
                run.omitted_images=result.Value.omitted_images;
                var savedEvents=result.Value.events.ToDictionary(e=>e.id);
                foreach(var current in run.events){
                    Entry saved;
                    if(savedEvents.TryGetValue(current.id,out saved)&&current.placement!=null&&saved.placement!=null&&saved.placement.photo==null)
                        current.placement.photo=null;
                }
            }
            savingError=false;saveFailure="";
            string label;
            if(saveLabels.TryGetValue(result.Path,out label)){
                string named=Path.Combine(folder,Path.GetFileNameWithoutExtension(result.Path)+"_"+label+".json");
                string committed=result.Path;
                try{if(!string.Equals(result.Path,named,StringComparison.OrdinalIgnoreCase)){File.Move(result.Path,named);committed=named;}}
                catch(IOException){}catch(UnauthorizedAccessException){}
                saveLabels.Remove(result.Path);saveVersions.Remove(result.Path);
                if(string.Equals(draft,result.Path,StringComparison.OrdinalIgnoreCase))draft=committed;
                lastSaved=committed;locate.Enabled=true;
                note=label+" · 已保存 "+result.Value.events.Count+" 条操作至 增强记录\\"+Path.GetFileName(committed);
                if(tray!=null&&tray.Visible){try{tray.ShowBalloonTip(3500,"费用尺 · "+label,"已保存 "+result.Value.events.Count+" 条操作。点击记录本的「定位上局文件」可查看。",ToolTipIcon.Info);}catch{}}
            }else{
                note="已自动保存到 增强记录\\"+Path.GetFileName(result.Path);
                if(string.Equals(draft,result.Path,StringComparison.OrdinalIgnoreCase))lastSaved=result.Path;
                locate.Enabled=File.Exists(result.Path)||string.Equals(draft,result.Path,StringComparison.OrdinalIgnoreCase);
            }
        }
    }
    void LocateLast(){
        if(!File.Exists(lastSaved)){note="上局文件已移走或删除，可打开记录目录查看其他对局。";locate.Enabled=false;return;}
        try{Process.Start("explorer.exe","/select,\""+lastSaved+"\"");}catch(Exception e){note="打开记录目录失败 · "+e.Message;}
    }
    void FinishBattle(string result,int frames){
        if(generation<0||run.result!=null||BattleWatch.Caption(result)=="")return;
        if(result=="next"&&run.events.Count==0)return;
        run.result=result;run.ended_at=DateTimeOffset.Now.ToString("o");
        run.end_frames=Math.Max(frames,run.events.Count==0?0:run.events.Last().elapsed_frames);
        Save();
    }
    void ShowSelected(){
        if(refreshing)return;
        var e=Selected();
        var p=e==null?null:e.placement;
        if(e==null&&earlyMap!=null&&earlyGen==engine.Generation){
            previewTitle.Text="本局暂停画面";
            previewText.Text=earlyGrid==null?"点击图片重新校准":earlyGrid.rows+" 行 "+earlyGrid.cols+" 列  ·  已校准";
            selectedMap.Bind(earlyMap,earlyGrid,"本局地图");calibrate.Enabled=true;calibrate.Text="调整地图";return;
        }
        bool deploy=e!=null&&e.action=="deploy";
        previewTitle.Text=e==null?"部署位置":e.@operator+"   ·   "+e.Caption;
        previewText.Text=deploy?(p==null?"旧记录，可点图补录":p.Summary(run.grid)):"可先暂停游戏，取图校准";
        selectedMap.Bind(p,run.grid,deploy?"点击补录位置":"部署位置");
        calibrate.Enabled=run.grid!=null||run.events.Any(v=>v.placement!=null&&v.placement.photo!=null);
        calibrate.Text=run.grid==null||run.grid.paused&&e!=null&&e.placement!=null&&e.placement.photo!=null?"用部署图":"调整地图";
    }
    void FreezeMap(){
        if(!engine.RequestMap()){
            note="请先连接游戏，进入关卡后暂停并收起干员面板，再点「暂停取图校准」。无需开启记录。";UpdateScreen();return;
        }
        pendingPhoto=Engine.Now+3800;freeze.Enabled=false;freeze.Text="正在取图";
        note="正在读取所选游戏的战场画面…";
    }
    void CheckPhoto(){
        Engine.Snapshot shot;
        if(engine.Snapshots.TryDequeue(out shot)){
            pendingPhoto=0;freeze.Enabled=true;freeze.Text="暂停取图校准";
            if(shot.Error!=null||shot.Photo==null||shot.Gen!=engine.Generation||!engine.Active){
                note=shot.Error??"游戏画面已变化，请重新取图。";return;
            }
            EditBoard(new Placement{photo=shot.Photo,aspect=shot.Aspect},shot.Gen);
        }else if(pendingPhoto!=0&&Engine.Now>pendingPhoto){
            pendingPhoto=0;freeze.Enabled=true;freeze.Text="暂停取图校准";note="取图超时，请确认计时器仍在接收战斗画面。";
        }
    }
    void EditBoard(Placement board,int gen){
        if(gen!=engine.Generation||board==null)return;
        var prior=earlyGen==gen?earlyGrid:generation==gen?run.grid:null;
        editing=true;
        try{using(var box=new GridBox(board,prior!=null&&prior.paused?prior:null,true)){
            if(box.ShowDialog(this)!=DialogResult.OK)return;
            if(gen!=engine.Generation){note="已切换战斗，本次校准没有应用。";return;}
            earlyGen=gen;earlyGrid=box.Result;earlyMap=earlyGrid==null?null:board;
            if(generation==gen){
                run.grid=earlyGrid;run.mapPhoto=earlyMap!=null&&keep.Checked?earlyMap.photo:null;
                if(run.events.Count>0)Save();
            }
            note=earlyGrid==null?"已取消本局地图校准。":"暂停画面已校准。首次部署后可对照格号，有偏差时可用部署图重校。";
            RefreshList(Selected());
        }}finally{editing=false;}
    }
    void Calibrate(){
        Entry e=Selected();
        if(e==null&&earlyMap!=null&&earlyGen==engine.Generation){EditBoard(earlyMap,earlyGen);return;}
        if((e==null||e.placement==null||e.placement.photo==null)&&run.grid!=null&&run.grid.paused&&run.mapPhoto!=null){
            var saved=new Placement{aspect=run.grid.aspect,photo=run.mapPhoto};
            editing=true;
            try{using(var box=new GridBox(saved,run.grid,true)){
                if(box.ShowDialog(this)==DialogResult.OK){
                    run.grid=box.Result;if(run.grid==null)run.mapPhoto=null;
                    if(generation==engine.Generation){earlyGrid=run.grid;earlyMap=run.grid==null?null:saved;}
                    if(run.events.Count>0)Save();RefreshList(e);
                }
            }}finally{editing=false;}return;
        }
        if(e==null||e.placement==null||e.placement.photo==null)
            e=run.events.FirstOrDefault(v=>v.placement!=null&&v.placement.photo!=null);
        if(e==null){
            if(run.grid!=null&&MessageBox.Show("清除本局格号校准，保留原始落点？","地图校准",MessageBoxButtons.YesNo)==DialogResult.Yes){
                run.grid=null;Save();RefreshList();
            }
            return;
        }
        editing=true;
        try{using(var box=new GridBox(e.placement,run.grid!=null&&!run.grid.paused?run.grid:null)){
            if(box.ShowDialog(this)==DialogResult.OK){
                run.grid=box.Result;run.mapPhoto=null;
                if(generation==engine.Generation){earlyGrid=null;earlyMap=null;earlyGen=-1;}
                Save();RefreshList(e);
            }
        }}finally{editing=false;}
    }
    void RefreshList(Entry selected=null){
        refreshing=true;
        list.Rows.Clear();foreach(var e in run.events){
            int i=list.Rows.Add("  "+Clock.Show(e.elapsed_frames),e.elapsed_frames,e.@operator,e.Caption,e.Place(run.grid),e.Facing,e.source,e.review?"待核":"已记录");
            var row=list.Rows[i];row.Tag=e;
            if(e.review)row.Cells[7].Style.ForeColor=Style.Warn;
            if(e.placement!=null)row.Cells[5].Style.ForeColor=Style.Accent;
            string detail=e.@operator+"  "+e.Caption+"  "+(e.placement==null?"":e.placement.Summary(run.grid)+"  ·  "+e.placement.Percent+"  ")+(e.detail??"");
            foreach(DataGridViewCell cell in row.Cells)cell.ToolTipText=detail;
        }
        if(list.Rows.Count>0){
            int i=selected==null?-1:run.events.IndexOf(selected);if(i<0)i=list.Rows.Count-1;
            list.CurrentCell=list.Rows[i].Cells[0];if(i>=6)list.FirstDisplayedScrollingRowIndex=i-5;
        }
        refreshing=false;ShowSelected();
        int pending=run.events.Count(e=>e.review);
        stats.Text=run.events.Count+" 条操作     "+pending+" 条待核";stats.ForeColor=pending>0?Style.Warn:Style.Sub;
        saveRef.Enabled=run.events.Any(e=>!e.review);
    }
    void NewBattle(int gen){
        FinishBattle("next",0);
        generation=gen;run=new RunFile();draft=NewDraft();savingError=false;saveFailure="";
        if(gen==earlyGen&&earlyGrid!=null){
            run.grid=earlyGrid.Copy();if(keep.Checked&&earlyMap!=null)run.mapPhoto=earlyMap.photo;
        }else{earlyGrid=null;earlyMap=null;earlyGen=-1;}
        note="本局自动记录，标为“待核”的操作可双击确认。";
    }
    void UpdateScreen(){
        if(IsDisposed||Disposing)return;
        if(!saveClose.ShouldProcessUiTick(editing))return;
        if(Program.Reopen!=null&&Program.Reopen.WaitOne(0))Expand();
        if(Interlocked.Exchange(ref engine.TimerClosed,0)!=0){
            int closed=engine.TimerClosedConnection;
            bool stale=closed!=engine.Connection;
            bool ignored=closed==floatIgnoredConnection;
            if(ignored)floatIgnoredConnection=0;
            if(!stale&&!ignored&&!floatWaiting&&!engine.WaitingForWindow&&!reselectPending){
                CancelFloatRequest();
                if(overlay!=null&&overlay.Visible){overlay.SetMode(0);overlay.Hide();}
                note="计时器已关闭。点击“选择游戏窗口”可重新连接。";
                RestoreMain(true);
                PaintStatus();
            }
        }
        PumpFloatRequest();
        PumpReselect();
        bool update=DrainNotices();
        DrainSaveCompletions();
        if(saveClose.Waiting){
            var closeDecision=saveClose.Request(saveClose.ExitRequested,saves.HasPending,discardingSaves,Engine.Now);
            if(closeDecision==SaveCloseDecision.Proceed){
                waitingToClose=false;exiting=true;BeginInvoke(new Action(Close));return;
            }
            if(closeDecision==SaveCloseDecision.TimedOut){
                if(MessageBox.Show(this,"记录仍未能写入磁盘。放弃未完成保存并退出？","保存仍在重试",MessageBoxButtons.YesNo,MessageBoxIcon.Warning)==DialogResult.Yes){
                    discardingSaves=true;saveClose.Reset();exiting=true;BeginInvoke(new Action(Close));return;
                }
                saveClose.ContinueWaiting(Engine.Now);
            }
        }
        if(earlyGen!=-1&&earlyGen!=engine.Generation){earlyGen=-1;earlyGrid=null;earlyMap=null;update=true;}
        if(update)RefreshList();
        PaintStatus();
    }
    void CacheNotices(){
        Engine.Notice m;
        while(engine.Messages.TryDequeue(out m)){
            if(engine.Recording&&engine.Epoch==m.Epoch)accepted.Enqueue(m);
        }
    }
    bool DrainNotices(){
        bool update=false;
        CacheNotices();
        while(accepted.Count>0){
            var m=accepted.Dequeue();
            if(m.Generation<generation)continue;
            if((m.Kind=="start"||m.Kind=="add")&&generation!=m.Generation){NewBattle(m.Generation);update=true;}
            if(m.Generation!=generation)continue;
            if(m.Kind=="finish"){FinishBattle(m.Result,m.Frames);update=true;continue;}
            if(m.Kind=="add"){
                if(!engine.KeepMap&&m.Value.placement!=null)m.Value.placement.photo=null;
                run.Add(m.Value);update=true;Save();
            }
        }
        return update;
    }
    void PaintStatus(){
        CheckPhoto();
        bool hidden=(!Visible||WindowState==FormWindowState.Minimized)&&!(overlay!=null&&overlay.Visible);
        tick.Interval=hidden?180:engine.Active?75:180;
        if(hidden&&!layout)return;
        var t=engine.Latest;bool live=engine.Online&&Engine.Usable(t);
        bool current=generation>=0&&generation==engine.Generation;
        bool finished=current&&run.result!=null;
        bool gameWaiting=!layout&&engine.WaitingForWindow;
        clock.Text=live?Clock.Show(t.Elapsed):"00:00:00";
        connection.Text=gameWaiting?"等待游戏窗口  ·  打开游戏后自动连接":
            engine.Online?"已连接  ·  "+engine.LogState+(engine.Active&&engine.Recording?"  ·  "+engine.Visual:""):
            Running()?"正在连接游戏，首次检查可能需要几秒钟":"未连接游戏  ·  可浏览历史记录";
        mode.Text=gameWaiting?"可点「选择游戏窗口」重新选择":
            !engine.Recording?"记录已关闭  ·  计时和提示可用":engine.Active?"正在记录  ·  自动保存":"记录已开启  ·  等待战斗";
        if(engine.Recording&&finished&&!savingError)mode.Text=BattleWatch.Caption(run.result)+"  ·  本局已保存";
        mode.ForeColor=engine.Recording&&!gameWaiting?Style.Accent:Style.Sub;
        launch.Enabled=!engine.Online&&(!Running()||gameWaiting)&&!reselectPending;
        footer.Text=saves.HasPending?(savingError?"保存失败，后台重试中 · "+saveFailure:"正在后台保存记录…"):engine.Fault!=""?engine.Fault:engine.Recording&&engine.OcrError!=""?engine.OcrError:
            gameWaiting?"等待游戏窗口 · 打开游戏后将自动进入悬浮模式，也可点「选择游戏窗口」重新选择。":reselectPending?"正在停止等待，随后选择游戏窗口…":note;
        footer.ForeColor=savingError||engine.Fault!=""||engine.Recording&&engine.OcrError!=""?Style.Warn:Style.Sub;
        if(run.omitted_images>0&&!savingError&&!saves.HasPending)footer.Text="文件较大，已略过 "+run.omitted_images+" 张缩略图，操作与坐标已保留。 "+footer.Text;
        int n=reference.events.Count;disable.Enabled=n>0;
        bool waiting=engine.Online&&engine.Generation>0&&(!engine.Active||!live);
        var upcoming=reference.events.Where(e=>!finished&&!waiting&&!e.review&&(!engine.Active||!live||e.elapsed_frames>=t.Elapsed-12)).Take(2).ToList();
        string prompt=n==0?(engine.Recording?"记录一局后，可设为提示轴":"可载入历史记录，设置提示轴"):upcoming.Count==0?"本轴操作已提示完毕":"";
        string line2=engine.Recording?"本局 "+run.events.Count+" 条  ·  待核 "+run.events.Count(e=>e.review)+" 条":"记录已关闭  ·  从费用尺或托盘可重新打开";
        bool soon=false;Entry shown=null;FieldGrid board=reference.grid;string countdown=null;
        if(upcoming.Count>0){
            var a=upcoming[0];shown=a;prompt=Clock.Show(a.elapsed_frames)+"  "+a.@operator+"  "+a.Caption;
            if(engine.Active&&live){
                int d=a.elapsed_frames-t.Elapsed;soon=d<=60;
                countdown=d<=0?"现在":string.Format("{0:0.0} 秒",d/30.0);
                prompt+=d<=0?"  现在":string.Format("  {0:0.0} 秒",d/30.0);
            }
            if(upcoming.Count>1){
                var b=upcoming[1];line2="接着  "+Clock.Show(b.elapsed_frames)+"  "+b.@operator+"  "+b.Caption+(b.placement==null?"":"  "+b.Location(board));
            }
        }else if(finished){
            prompt=BattleWatch.Caption(run.result)+(savingError?" · 等待保存":" · 已保存 "+run.events.Count+" 条操作");
        }else if(waiting&&n>0){
            prompt="等待战场画面";
        }else if(run.events.Count>0&&n==0&&engine.Recording&&current){
            var a=run.events.Last();shown=a;board=run.grid;prompt="已记  "+a.@operator+"  "+a.Caption+(a.review?"  ·  待核":"");
        }
        refLabel.Text=n==0?"操作记录":("下一步  ·  "+refTitle+"  ·  "+n+" 条");
        var pin=shown==null?null:shown.placement;
        string subtitle=shown==null?(n==0?(earlyMap!=null?"已按暂停画面校准，本局首条部署即可查看格号":"开局暂停后，可点右下方「暂停取图校准」"):"可重新开始战斗"):shown.action!="deploy"?"":pin==null?"这条记录没有部署位置":pin.Summary(board);
        if(finished)subtitle="点「定位上局文件」查看记录";
        else if(waiting&&n>0)subtitle="返回战场后继续提示";
        nextMap.Bind(shown==null&&n==0&&!finished?earlyMap:pin,board,shown==null?"部署预览":shown.action=="deploy"?"未记录位置":shown.Caption);
        nextPlace.Text=subtitle;next.Text=prompt;next.ForeColor=soon?Style.Warn:Style.Ink;
        string shortState=!engine.Recording?"记录已关":engine.Active?"记录中 · "+engine.Visual:"等待战斗";
        if(engine.Recording&&finished&&!savingError)shortState=BattleWatch.Caption(run.result)+" · 已保存";
        string cue=prompt;
        if(upcoming.Count>0&&countdown!=null){
            var a=upcoming[0];cue=countdown+"  "+Clock.Show(a.elapsed_frames)+"  "+a.@operator+"  "+a.Caption;
        }
        if(gameWaiting){
            prompt="等待游戏窗口";subtitle="打开游戏后自动进入悬浮模式；也可点「选择游戏窗口」重新选择";soon=false;
            nextPlace.Text=subtitle;next.Text=prompt;next.ForeColor=Style.Ink;
            shortState="等待游戏窗口";cue="等待游戏窗口";
        }
        if(overlay!=null)overlay.SetAssist(new HudAssist{Status=shortState,Cue=cue,Detail=subtitle,Tail=line2,Urgent=soon,Pin=gameWaiting?null:pin,Board=board,
            MapHint=gameWaiting?"等待游戏窗口":shown==null?"部署预览":shown.action=="deploy"?"未记录位置":shown.Caption});
    }
    void ShowFloatMenu(Control anchor){
        if(floatMenu==null){
            floatMenu=new ContextMenuStrip{Font=Style.F(14)};
            string[] caps={"纯计时","计时与提示","完整辅助（含部署图）"};
            for(int i=0;i<caps.Length;i++){
                int mode=i;var item=new ToolStripMenuItem(caps[i]);
                item.Click+=delegate{EnterFloat(mode);};
                floatMenu.Items.Add(item);
            }
        }
        floatMenu.Show(anchor,new Point(0,anchor.Height));
    }
    bool FloatReady(){return !layout&&engine.Online&&!engine.WaitingForWindow&&!engine.Draining&&(engine.Connection==0||engine.Running);}
    void CancelFloatRequest(){floatWaiting=false;floatLaunched=false;floatWaitWindow=false;floatDeadline=0;}
    void RestoreMain(bool activate){
        if(IsDisposed||Disposing)return;
        if(!Visible)Show();
        if(WindowState==FormWindowState.Minimized)WindowState=FormWindowState.Normal;
        BringToFront();
        if(activate)Activate();
    }
    void ApplyFloat(int mode){
        CancelFloatRequest();
        floatMode=Math.Max(0,Math.Min(2,mode));
        overlay.SetMode(floatMode);
        if(!overlay.Visible)overlay.EnsureShown();
        PaintStatus();
        Hide();
    }
    void FailFloat(string message){
        if(engine.Connection>0&&(engine.Draining||!engine.Busy))floatIgnoredConnection=engine.Connection;
        CancelFloatRequest();
        note=message;engine.Fault="";
        if(overlay!=null&&overlay.Visible)overlay.Hide();
        RestoreMain(true);
        PaintStatus();
    }
    void PumpFloatRequest(){
        if(!floatWaiting)return;
        if(layout){CancelFloatRequest();return;}
        if(FloatReady()){ApplyFloat(floatMode);return;}
        if(engine.WaitingForWindow){
            floatLaunched=true;floatWaitWindow=true;floatDeadline=0;
            if(overlay!=null&&!overlay.IsDisposed){
                if(overlay.Mode!=floatMode)overlay.SetMode(floatMode);
                if(!overlay.Visible)overlay.EnsureShown();
            }
            return;
        }
        if(floatLaunched&&!engine.Busy){
            FailFloat(engine.Fault!=""?engine.Fault:"费用尺连接已结束，未能进入悬浮模式。");return;
        }
        if(floatDeadline==0)floatDeadline=Engine.Now+FloatWaitMs;
        if(Engine.Now>=floatDeadline){FailFloat("连接费用尺超时，已保留主窗口。");return;}
        if(!floatLaunched&&!engine.Busy){
            if(StartRuler(false,true)){
                floatLaunched=true;floatWaitWindow=true;floatDeadline=Engine.Now+FloatWaitMs;
                note="正在重新连接费用尺，连接就绪后将进入悬浮模式。";
            }else FailFloat(note!=""?note:"启动费用尺失败，已保留主窗口。");
        }
    }
    void EnterFloat(int mode){
        mode=Math.Max(0,Math.Min(2,mode));
        if(layout){
            overlay.SetMode(mode);
            if(!overlay.Visible){overlay.Location=new Point(-20000,-20000);overlay.EnsureShown();}
            Hide();PaintStatus();return;
        }
        reselectPending=false;
        if(FloatReady()&&!floatWaiting){ApplyFloat(mode);return;}
        if(!floatWaiting){
            floatWaiting=true;floatLaunched=false;floatMode=mode;floatDeadline=Engine.Now+FloatWaitMs;
            note="正在连接费用尺，连接就绪后将进入悬浮模式。";
        }else floatMode=mode;
        RestoreMain(false);
        PumpFloatRequest();
        PaintStatus();
    }
    void CloseTimerFromOverlay(){
        CancelFloatRequest();reselectPending=false;
        int connection=engine.Connection;
        try{engine.StopTimer();}catch{}
        if(connection>0)floatIgnoredConnection=connection;
        if(overlay!=null&&overlay.Visible)overlay.Hide();
        RestoreMain(true);
        note="费用尺已关闭。需要时在主窗选择「悬浮模式」可重新开启。";
        PaintStatus();
    }
    void Expand(){
        if(IsDisposed||Disposing)return;
        reselectPending=false;
        CancelFloatRequest();
        if(overlay!=null&&overlay.Visible)overlay.SetMode(0);
        RestoreMain(true);
        PaintStatus();
    }
    Entry Selected(){return list.CurrentRow==null?null:list.CurrentRow.Tag as Entry;}
    void Edit(bool add){
        var t=engine.Latest;var e=add?Entry.Make(engine.Active&&t!=null?t:Clock.Manual(run.events.Count==0?0:run.events.Last().elapsed_frames),"skill","","手动","按操作发生时的累计帧填写。",false):Selected();
        if(e==null)return;
        editing=true;
        try{
            using(var dialog=new EditBox(e,run.grid))if(dialog.ShowDialog(this)==DialogResult.OK){
                if(add)run.Add(e);else run.Sort(); 
                Save();RefreshList(e);
            }
        }finally{editing=false;}
    }
    void Remove(){
        var e=Selected();if(e==null)return;editing=true;
        try{if(MessageBox.Show("删除 "+Clock.Show(e.elapsed_frames)+"  "+e.@operator+"  "+e.Caption+"？","删除一条记录",MessageBoxButtons.YesNo)==DialogResult.Yes){run.events.Remove(e);Save();RefreshList();}}
        finally{editing=false;}
    }
    void LoadHistory(){
        editing=true;
        try{
            using(var d=new OpenFileDialog{InitialDirectory=folder,Filter="时间轴文件|*.json",Title="打开历史记录或原版时间轴"}){
                if(d.ShowDialog(this)!=DialogResult.OK)return;
                var other=RunFile.Load(d.FileName);
                if(DrainNotices())RefreshList();
                if(savingError||saves.HasPending){MessageBox.Show(this,"当前记录仍在后台保存或重试。完成后再载入历史记录。","未切换记录");return;}
                bool same=engine.Online&&generation>=0&&generation==engine.Generation&&run.result==null;
                if(engine.Recording&&(engine.Active||same)){StoreReference(other);return;}
                if(same){pausedRun=run;pausedDraft=draft;pausedGen=generation;}
                run=other;generation=-1;draft="";note="正在查看 "+Path.GetFileName(d.FileName)+"。修改后另存一份。";RefreshList();
            }
        }catch(Exception e){MessageBox.Show(e.Message,"载入失败");}
        finally{editing=false;}
    }
    void UseCurrent(){editing=true;try{StoreReference(run);}finally{editing=false;}}
    void StoreReference(RunFile source){
        var r=source.Reference();
        if(r.events.Count==0){MessageBox.Show("请先核对至少一条记录。");return;}
        string msg="使用 "+r.events.Count+" 条记录提示下一步？\n将跳过 "+(source.events.Count-r.events.Count)+" 条待核操作。历史记录保持不变。";
        if(MessageBox.Show(msg,"设置增强提示轴",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
        try{r.Save(referenceFile);reference=r;refTitle="提示轴";note="已设置提示轴。切换到悬浮模式后，可点「展开」或从托盘返回。";}
        catch(Exception e){MessageBox.Show(e.Message,"更新失败");}
    }
    void DisableReference(){
        try{
            if(File.Exists(referenceFile))File.Move(referenceFile,NewDraft());
            reference=new RunFile();refTitle="";note="提示轴已移入增强记录。";
        }catch(Exception x){MessageBox.Show(x.Message);}
    }
    protected override void Dispose(bool disposing){
        if(disposing){
            CancelFloatRequest();reselectPending=false;
            if(tick!=null){tick.Stop();tick.Dispose();}
            if(overlay!=null&&!overlay.IsDisposed)overlay.Dispose();
            overlay=null;
            ReleaseResources();
        }
        base.Dispose(disposing);
    }
}
}
