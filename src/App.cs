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
        Accent=Color.FromArgb(0,111,106),Warn=Color.FromArgb(174,80,7),Blue=Color.FromArgb(28,89,161);
    public static Font F(float size,bool bold=false){return Typeface.Get(size,bold);}
    public static Label Text(Control parent,string txt,int x,int y,int w,int h,float size,Color color,bool bold=false){
        var lab=new Label{Text=txt,Bounds=new Rectangle(x,y,w,h),ForeColor=color,Font=F(size,bold),
            TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true,BackColor=Color.Transparent};
        parent.Controls.Add(lab);return lab;
    }
    public static Button Btn(Control parent,string txt,int x,int y,int w,int h,Action click,bool main=false){
        var b=new SoftButton{Primary=main,Text=txt,Bounds=new Rectangle(x,y,w,h),BackColor=main?Accent:Color.White,ForeColor=main?Color.White:Ink,
            FlatStyle=FlatStyle.Flat,Font=F(14,true),Cursor=Cursors.Hand,UseVisualStyleBackColor=false};
        b.FlatAppearance.BorderSize=main?0:1;b.FlatAppearance.BorderColor=Color.FromArgb(202,213,226);
        b.Click+=delegate{click();};parent.Controls.Add(b);return b;
    }
}
sealed class EditBox : Form {
    TextBox who;NumericUpDown at,rowNum,colNum;ComboBox kind,dir;Label stamp,coords;
    Entry row;Placement pos;FieldGrid grid;MapView map;Panel layout;
    bool resetting;
    public EditBox(Entry e,FieldGrid field){
        row=e;grid=field;pos=e.placement==null?new Placement{aspect=field==null?16.0/9:field.aspect}:e.placement.Copy();
        Text="核对操作";StartPosition=FormStartPosition.CenterParent;Font=Style.F(14);
        ClientSize=new Size(716,496);BackColor=Color.White;FormBorderStyle=FormBorderStyle.FixedDialog;
        AutoScaleMode=AutoScaleMode.None;MinimizeBox=MaximizeBox=false;
        Style.Text(this,"干员 / 召唤物 / 道具",22,10,270,26,14,Style.Sub,true);
        who=new TextBox{Text=e.@operator=="待识别"?"":e.@operator,Bounds=new Rectangle(22,40,251,28),MaxLength=32};Controls.Add(who);
        Style.Text(this,"操作",292,10,160,26,14,Style.Sub,true);
        kind=new ComboBox{Bounds=new Rectangle(292,39,146,29),DropDownStyle=ComboBoxStyle.DropDownList};
        kind.Items.AddRange(new object[]{"部署干员","开技能","关技能","蓄力 / 充能","撤退","部署召唤物","放置道具"});
        kind.SelectedIndex=e.action=="deploy"?(e.kind=="summon"?5:e.kind=="item"?6:0):e.action=="retreat"?4:e.action=="stop_skill"?2:e.charged?3:1;Controls.Add(kind);
        Style.Text(this,"累计帧",458,10,110,26,14,Style.Sub,true);
        at=new NumericUpDown{Bounds=new Rectangle(458,39,105,29),Minimum=0,Maximum=9999999,Value=e.elapsed_frames};Controls.Add(at);
        stamp=Style.Text(this,Clock.Show(e.elapsed_frames),577,39,125,27,16,Style.Accent,true);
        stamp.Font=Typeface.Get(21,false,true);at.Font=Typeface.Get(17,false,true);
        at.ValueChanged+=delegate{stamp.Text=Clock.Show((int)at.Value);};
        layout=new Panel{Bounds=new Rectangle(0,81,716,347),BackColor=Style.Tint};Controls.Add(layout);
        Style.Text(layout,"部署落点",22,5,160,33,16,Style.Ink,true);
        coords=Style.Text(layout,"",168,5,315,33,14,Style.Accent,true);coords.TextAlign=ContentAlignment.MiddleRight;
        map=new MapView(layout,22,42,462,256){Cursor=Cursors.Cross};
        map.Bind(pos,null,"点击定位");map.Pick=delegate(double x,double y){pos.Mark(x,y);ResetNumbers();};
        Style.Text(layout,"直接点图改落点。百分比从画面左上角起，依次为横向和纵向。",22,301,488,37,13,Style.Sub);
        Style.Text(layout,"朝向",506,8,160,28,14,Style.Sub,true);
        dir=new ComboBox{Bounds=new Rectangle(506,42,185,30),DropDownStyle=ComboBoxStyle.DropDownList};
        dir.Items.AddRange(Placement.Names);dir.SelectedIndex=Math.Max(0,Array.IndexOf(Placement.Directions,pos.direction));layout.Controls.Add(dir);
        dir.SelectedIndexChanged+=delegate{pos.direction=Placement.Directions[dir.SelectedIndex];UpdateMap();};
        Style.Text(layout,"手填格号（可选）",506,85,184,29,14,Style.Sub,true);
        rowNum=Number(506,pos.row);colNum=Number(601,pos.column);
        Style.Text(layout,"行",569,119,30,29,14,Style.Sub);Style.Text(layout,"列",664,119,30,29,14,Style.Sub);
        Style.Text(layout,"左上角是 1 行 1 列。\n两项填 0 恢复自动定位。",505,151,193,55,13,Style.Sub);
        rowNum.ValueChanged+=delegate{Numbers();};colNum.ValueChanged+=delegate{Numbers();};
        Style.Btn(layout,"清除落点",505,219,184,34,delegate{pos.Mark(-1,-1);ResetNumbers();});
        Style.Btn(layout,"移除缩略图",505,262,184,34,delegate{pos.photo=null;map.Bind(null,null,"");map.Bind(pos,null,"点击定位");UpdateMap();});
        Style.Text(this,e.detail??"",22,433,437,52,13,Style.Sub);
        CancelButton=Style.Btn(this,"取消",467,443,95,37,()=>Close());
        AcceptButton=Style.Btn(this,"确认记录",572,443,119,37,Accept,true);
        kind.SelectedIndexChanged+=delegate{Adjust();};Adjust();UpdateMap();
    }
    NumericUpDown Number(int x,int n){
        var a=new NumericUpDown{Minimum=0,Maximum=99,Value=n,Bounds=new Rectangle(x,120,61,27)};layout.Controls.Add(a);return a;
    }
    void Adjust(){
        bool deploy=kind.SelectedIndex==0||kind.SelectedIndex>=5;
        layout.Visible=deploy;
        int h=deploy?496:150;
        foreach(Control c in Controls)if(c.Top>80&&c!=layout)c.Top+=h-ClientSize.Height;
        ClientSize=new Size(716,h);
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
sealed class Mini : Form {
    Label status,cue,tail,info,backLabel;MapView map;
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h,int msg,IntPtr w,IntPtr l);
    public Mini(Action back){
        FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;TopMost=true;
        BackColor=Color.FromArgb(19,33,47);Opacity=.98;ClientSize=new Size(544,126);
        StartPosition=FormStartPosition.Manual;
        map=new MapView(this,9,9,187,108);
        status=Style.Text(this,"",208,3,281,23,13,Color.FromArgb(122,226,211),true);
        cue=Style.Text(this,"",207,26,328,39,19,Color.White,true);
        info=Style.Text(this,"",208,63,329,28,17,Color.FromArgb(131,239,219),true);
        tail=Style.Text(this,"",208,91,330,27,13,Color.FromArgb(192,211,223));
        backLabel=Style.Text(this,"展开",495,3,48,24,13,Color.White,true);
        backLabel.Cursor=Cursors.Hand;backLabel.Click+=delegate{back();};
        foreach(Control c in new Control[]{this,status,cue,info,tail,map}){
            c.Cursor=Cursors.SizeAll;
            c.MouseDown+=delegate(object sender,MouseEventArgs a){
                if(a.Button==MouseButtons.Left){ReleaseCapture();SendMessage(Handle,0xA1,(IntPtr)2,IntPtr.Zero);}
                if(a.Button==MouseButtons.Right)back();
            };
        }
        FormClosing+=delegate(object sender,FormClosingEventArgs a){if(a.CloseReason==CloseReason.UserClosing){a.Cancel=true;back();}};
    }
    public void PaintInfo(string top,string next,string sub,Color color,Placement p,FieldGrid grid,string location){
        bool show=p!=null;
        if(map.Visible!=show||status.Left!=(show?208:14)){
            map.Visible=show;
            int x=show?208:14;
            foreach(var l in new[]{status,cue,info,tail}){l.Left=x;l.Width=(l==status?487:534)-x;}
        }
        map.Bind(p,grid,"未定位");
        status.Text=top;cue.Text=next;cue.ForeColor=color;
        cue.Font=Style.F(next.Length>24&&show?16:19,true);
        info.Text=location;tail.Text=sub;info.Visible=show;
        cue.Top=show?26:32;tail.Top=show?91:78;
    }
}
sealed class Dashboard:Form {
    readonly Engine engine=new Engine();
    readonly System.Windows.Forms.Timer tick=new System.Windows.Forms.Timer{Interval=64};
    readonly bool layout;
    static readonly string folder=Path.Combine(Engine.Root,"增强记录"),referenceFile=Path.Combine(Engine.Root,"提示轴.json");
    readonly List<KeyValuePair<string,RunFile>> pendingWrites=new List<KeyValuePair<string,RunFile>>();
    RunFile run=new RunFile(),reference=new RunFile();
    RunFile pausedRun;string pausedDraft;int pausedGen=-1;
    readonly Queue<Engine.Notice> accepted=new Queue<Engine.Notice>();
    string draft="",note="每局独立保存，双击条目可修改。",refTitle="";
    int generation=-1;bool editing,savingError;long retry;
    Button locate;
    string lastSaved="";
    Label connection,mode,next,stats,footer,clock,refLabel;
    DataGridView list;
    Mini mini;Button launch,disable,saveRef;
    Button toggle,calibrate,freeze;bool refreshing;
    FieldGrid earlyGrid;Placement earlyMap;int earlyGen=-1;long pendingPhoto;
    Label nextPlace,previewText,previewTitle;MapView nextMap,selectedMap;CheckBox keep;
    NotifyIcon tray;
    ToolStripMenuItem trayToggle;
    bool exiting;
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
    readonly bool historyMode,quick;
    public Dashboard(bool test,bool history,bool auto){
        historyMode=history;quick=auto;
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);layout=test;Text="明日方舟费用尺  ·  操作记录";Font=Style.F(14);BackColor=Color.White;
        StartPosition=FormStartPosition.CenterScreen;FormBorderStyle=FormBorderStyle.FixedSingle;
        AutoScaleMode=AutoScaleMode.None;ClientSize=new Size(1000,633);MaximizeBox=false;
        var head=new Panel{Bounds=new Rectangle(0,0,1000,72),BackColor=Style.Ink};Controls.Add(head);
        Style.Text(head,"战斗记录",22,6,315,32,21,Color.White,true);
        connection=Style.Text(head,"正在连接本机费用尺…",23,36,710,27,14,Color.FromArgb(192,213,231));
        clock=Style.Text(head,"--:--:--",751,7,225,56,32,Color.FromArgb(130,228,216),true);
        clock.TextAlign=ContentAlignment.MiddleRight;clock.Font=Typeface.Get(39,false,true);
        var strip=new Panel{Bounds=new Rectangle(0,72,1000,127),BackColor=Style.Tint};Controls.Add(strip);
        nextMap=new MapView(strip,23,12,183,103);
        refLabel=Style.Text(strip,"下一步",225,9,475,25,13,Style.Sub,true);
        next=Style.Text(strip,"还没有设置提示轴",223,34,510,43,21,Style.Ink,true);
        nextPlace=Style.Text(strip,"",225,78,500,31,17,Style.Accent,true);
        disable=Style.Btn(strip,"停用提示",744,42,107,40,DisableReference);
        Style.Btn(strip,"悬浮模式",862,42,114,40,()=>Compact(),true);
        toggle=Style.Btn(this,"开启记录",23,210,115,35,()=>SetRecording(!engine.Recording,true),true);
        mode=Style.Text(this,"记录已关闭",152,209,260,36,14,Style.Accent,true);
        keep=new CheckBox{Bounds=new Rectangle(426,210,151,35),Text="保存落点缩略图",ForeColor=Style.Sub,Font=Style.F(14),
            Checked=layout||!File.Exists(Path.Combine(Engine.Root,"map-images.off"))};
        engine.KeepMap=keep.Checked;
        keep.CheckedChanged+=delegate{
            engine.KeepMap=keep.Checked;
            try{string path=Path.Combine(Engine.Root,"map-images.off");
                if(!keep.Checked)File.WriteAllText(path,"1");else if(File.Exists(path))File.Delete(path);
                note=keep.Checked?"新部署会在本机记录中附带一张游戏缩略图。":"新部署只保存坐标和朝向，不附带画面。";
            }catch{note="本次切换生效，但无法保存缩略图开关。";}
        };
        Controls.Add(keep);
        stats=Style.Text(this,"",601,208,374,38,14,Style.Sub);stats.TextAlign=ContentAlignment.MiddleRight;
        list=new DataGridView{Bounds=new Rectangle(23,255,692,240),AllowUserToAddRows=false,AllowUserToDeleteRows=false,
            AllowUserToResizeRows=false,AllowUserToResizeColumns=false,MultiSelect=false,ReadOnly=true,RowHeadersVisible=false,
            SelectionMode=DataGridViewSelectionMode.FullRowSelect,BorderStyle=BorderStyle.None,GridColor=Style.Tint,
            BackgroundColor=Color.FromArgb(248,250,252),CellBorderStyle=DataGridViewCellBorderStyle.SingleHorizontal,
            EnableHeadersVisualStyles=false,ColumnHeadersBorderStyle=DataGridViewHeaderBorderStyle.None,ColumnHeadersHeight=33};
        list.RowTemplate.Height=34;
        list.ColumnHeadersDefaultCellStyle.BackColor=Style.Tint;list.ColumnHeadersDefaultCellStyle.ForeColor=Style.Sub;
        list.ColumnHeadersDefaultCellStyle.Font=Style.F(13,true);
        list.DefaultCellStyle.Font=Style.F(14);list.DefaultCellStyle.BackColor=Color.White;list.DefaultCellStyle.ForeColor=Style.Ink;
        list.DefaultCellStyle.SelectionBackColor=Color.FromArgb(209,236,233);list.DefaultCellStyle.SelectionForeColor=Style.Ink;
        string[] titles={"  时间","帧","干员 / 物件","操作","落点","朝向","来源","状态"};int[] widths={94,52,106,96,133,64,53,69};
        for(int i=0;i<titles.Length;i++)list.Columns.Add(new DataGridViewTextBoxColumn{HeaderText=titles[i],Width=widths[i],SortMode=DataGridViewColumnSortMode.NotSortable});
        list.CellDoubleClick+=delegate(object sender,DataGridViewCellEventArgs a){if(a.RowIndex>=0)Edit(false);};
        list.Columns[0].DefaultCellStyle.Font=Typeface.Get(17,false,true);
        list.Columns[1].DefaultCellStyle.Font=Typeface.Get(16,false,true);
        list.Columns[4].DefaultCellStyle.Font=Style.F(13);
        list.Columns[5].DefaultCellStyle.Font=Style.F(14,true);
        Controls.Add(list);
        var side=new Panel{Bounds=new Rectangle(730,255,246,240),BackColor=Style.Tint};Controls.Add(side);
        previewTitle=Style.Text(side,"部署位置",10,3,228,29,14,Style.Ink,true);
        selectedMap=new MapView(side,10,34,226,127){Cursor=Cursors.Hand};selectedMap.Click+=delegate{if(Selected()==null&&earlyMap!=null)EditBoard(earlyMap,earlyGen);else Edit(false);};
        previewText=Style.Text(side,"",10,162,229,31,14,Style.Accent,true);
        freeze=Style.Btn(side,"暂停取图校准",9,196,122,35,FreezeMap,true);
        calibrate=Style.Btn(side,"用部署图",136,196,101,35,Calibrate);
        list.SelectionChanged+=delegate{ShowSelected();};
        Style.Btn(this,"补录",23,509,74,37,()=>Edit(true));Style.Btn(this,"核对",105,509,74,37,()=>Edit(false));
        Style.Btn(this,"删除",187,509,74,37,Remove);
        Style.Btn(this,"载入历史",272,509,106,37,LoadHistory);
        Style.Btn(this,"记录目录",388,509,104,37,()=>{Directory.CreateDirectory(folder);Process.Start("explorer.exe","\""+folder+"\"");});
        locate=Style.Btn(this,"定位上局文件",504,509,132,37,LocateLast);
        locate.Enabled=false;
        Style.Text(this,"双击可修改落点与朝向",646,509,168,35,14,Style.Sub);
        saveRef=Style.Btn(this,"设为提示轴",820,509,156,37,UseCurrent,true);
        launch=Style.Btn(this,"选择游戏窗口",23,556,146,34,Launch);
        Style.Text(this,"最小化可继续记录，点 × 停录并收起",185,556,340,34,14,Style.Sub);
        Style.Btn(this,"OBS 录制说明",700,556,139,34,()=>MessageBox.Show(this,
            "方法一  ·  窗口捕获\n先连接游戏，添加「窗口捕获」，选择\n[ruler-timer.exe] 明日方舟费用尺 - OBS。\n捕获方法选「自动」。若旧来源画面异常，请新建一个来源。\n\n"+
            "方法二  ·  浏览器来源（只显示计时）\n添加「浏览器」，勾选「本地文件」，选择费用尺目录中的\nOBS-clock.html，宽度填 480，高度填 128。\n计时器需保持运行，无需开启操作记录。\n\n"+
            "把来源放在游戏上方。费用条停走时，~ 表示按战斗速度估算。",
            "用 OBS 录制费用尺",MessageBoxButtons.OK,MessageBoxIcon.Information));
        Style.Btn(this,"退出费用尺",851,556,125,34,()=>{exiting=true;Close();});
        footer=Style.Text(this,note,23,593,952,35,13,Style.Sub);
        mini=new Mini(()=>Expand());
        tick.Tick+=delegate{UpdateScreen();};
        Shown+=delegate{Init();};
        FormClosing+=delegate(object sender,FormClosingEventArgs a){
            if(!layout&&!exiting&&a.CloseReason==CloseReason.UserClosing){
                a.Cancel=true;
                if(engine.Recording)SetRecording(false,true);
                mini.Hide();Hide();return;
            }
            if(!layout&&!editing)DrainNotices();
            if((pendingWrites.Count>0||savingError)&&MessageBox.Show("仍有未写入磁盘的记录，确定放弃并关闭？","未保存",MessageBoxButtons.YesNo)!=DialogResult.Yes){exiting=false;a.Cancel=true;return;}
            engine.Stop();tick.Stop();mini.Dispose();
            if(tray!=null){tray.Visible=false;tray.Icon.Dispose();tray.ContextMenuStrip.Dispose();tray.Dispose();}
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
            mini.Location=new Point(-20000,-20000);mini.Show();mini.Refresh();
            engine.Latest.Elapsed=658;engine.Latest.Seen=Engine.Now;UpdateScreen();
            using(var bmp=new Bitmap(mini.Width,mini.Height)){mini.DrawToBitmap(bmp,new Rectangle(0,0,mini.Width,mini.Height));bmp.Save("mini.png");}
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
        if(Running()){note="费用尺已启动。如需换窗口，请先从托盘退出计时器。";return;}
        editing=true;
        try{using(var pick=new Picker()){
            if(pick.ShowDialog(this)==DialogResult.OK&&!pick.History){SetRecording(Engine.Saved,false);StartRuler(pick.Auto);}
        }}finally{editing=false;}
    }
    void StartRuler(bool matched){
        try{
            if(Running())return;
            engine.Launch();
            note=matched?"正在连接所选窗口。请把游戏放在前台。":"请在连接窗口中选择游戏。";
        }catch(Exception ex){note="启动失败 · "+ex.Message;}
    }
    string NewDraft(){return Path.Combine(folder,DateTime.Now.ToString("yyyyMMdd_HHmmss_fff")+"_"+Guid.NewGuid().ToString("N").Substring(0,5)+".json");}
    bool Save(){
        if(draft=="")draft=NewDraft();
        try{
            run.Save(draft);savingError=false;
            note="已自动保存到 增强记录\\"+Path.GetFileName(draft);
            if(generation>=0&&run.result!=null&&lastSaved!=draft)SavedBattle();
            return true;
        }
        catch(Exception ex){note="保存失败 · "+ex.Message;savingError=true;retry=Engine.Now+2500;return false;}
    }
    void SavedBattle(){
        string label=BattleWatch.Caption(run.result);
        string named=Path.Combine(folder,Path.GetFileNameWithoutExtension(draft)+"_"+label+".json");
        // Rename the committed file, keeping the old name if a reader has it
        // open. Never delete the live autosave or create a duplicate log.
        try{File.Move(draft,named);draft=named;}catch(IOException){}catch(UnauthorizedAccessException){}
        lastSaved=draft;locate.Enabled=true;
        note=label+" · 已保存 "+run.events.Count+" 条操作至 增强记录\\"+Path.GetFileName(draft);
        if(tray!=null&&tray.Visible){
            try{tray.ShowBalloonTip(3500,"费用尺 · "+label,"已保存 "+run.events.Count+" 条操作。点击记录本的「定位上局文件」可查看。",ToolTipIcon.Info);}catch{}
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
        if(savingError&&!Save()){pendingWrites.Add(new KeyValuePair<string,RunFile>(draft,run));}
        generation=gen;run=new RunFile();draft=NewDraft();savingError=false;
        if(gen==earlyGen&&earlyGrid!=null){
            run.grid=earlyGrid.Copy();if(keep.Checked&&earlyMap!=null)run.mapPhoto=earlyMap.photo;
        }else{earlyGrid=null;earlyMap=null;earlyGen=-1;}
        note="本局自动记录，标为“待核”的操作可双击确认。";
    }
    void UpdateScreen(){
        if(editing||exiting)return;
        if(Interlocked.Exchange(ref engine.ShowRequested,0)!=0||(Program.Reopen!=null&&Program.Reopen.WaitOne(0)))Expand();
        if(Interlocked.Exchange(ref engine.TimerClosed,0)!=0){
            note="计时器已关闭。点击“选择游戏窗口”可重新连接。";
            if(!Visible&&!mini.Visible)Expand();
        }
        bool update=DrainNotices();
        if(Engine.Now>=retry){
            if(savingError)Save();
            if(pendingWrites.Count>0){
                retry=Engine.Now+3000;
                try{
                    pendingWrites[0].Value.Save(pendingWrites[0].Key);
                    if(!locate.Enabled){lastSaved=pendingWrites[0].Key;locate.Enabled=true;}
                    pendingWrites.RemoveAt(0);
                }catch{pendingWrites.Add(pendingWrites[0]);pendingWrites.RemoveAt(0);}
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
        bool hidden=(!Visible||WindowState==FormWindowState.Minimized)&&!mini.Visible;
        tick.Interval=hidden?180:engine.Active?75:180;
        if(hidden&&!layout)return;
        var t=engine.Latest;bool live=engine.Online&&Engine.Usable(t);
        bool current=generation>=0&&generation==engine.Generation;
        bool finished=current&&run.result!=null;
        clock.Text=live?Clock.Show(t.Elapsed):"00:00:00";
        connection.Text=engine.Online?"已连接  ·  "+engine.LogState+(engine.Active&&engine.Recording?"  ·  "+engine.Visual:""):
            Running()?"正在连接游戏，首次检查可能需要几秒钟":"未连接游戏  ·  可浏览历史记录";
        mode.Text=!engine.Recording?"记录已关闭  ·  计时和提示可用":engine.Active?"正在记录  ·  自动保存":"记录已开启  ·  等待战斗";
        if(engine.Recording&&finished&&!savingError)mode.Text=BattleWatch.Caption(run.result)+"  ·  本局已保存";
        mode.ForeColor=engine.Recording?Style.Accent:Style.Sub;
        launch.Enabled=!engine.Online&&!Running();
        footer.Text=pendingWrites.Count>0?"有历史记录未写入，正在重试。请勿关闭。":engine.Fault!=""?engine.Fault:engine.Recording&&engine.OcrError!=""?engine.OcrError:note;
        footer.ForeColor=savingError||engine.Fault!=""||engine.Recording&&engine.OcrError!=""?Style.Warn:Style.Sub;
        if(run.omitted_images>0&&!savingError&&pendingWrites.Count==0)footer.Text="文件较大，已略过 "+run.omitted_images+" 张缩略图，操作与坐标已保留。 "+footer.Text;
        int n=reference.events.Count;disable.Enabled=n>0;
        bool waiting=engine.Online&&engine.Generation>0&&(!engine.Active||!live);
        var upcoming=reference.events.Where(e=>!finished&&!waiting&&!e.review&&(!engine.Active||!live||e.elapsed_frames>=t.Elapsed-12)).Take(2).ToList();
        string prompt=n==0?(engine.Recording?"记录一局后，可设为提示轴":"可载入历史记录，设置提示轴"):upcoming.Count==0?"本轴操作已提示完毕":"";
        string line2=engine.Recording?"本局 "+run.events.Count+" 条  ·  待核 "+run.events.Count(e=>e.review)+" 条":"记录已关闭  ·  从费用尺或托盘可重新打开";
        bool soon=false;Entry shown=null;FieldGrid board=reference.grid;
        if(upcoming.Count>0){
            var a=upcoming[0];shown=a;prompt=Clock.Show(a.elapsed_frames)+"  "+a.@operator+"  "+a.Caption;
            if(engine.Active&&live){
                int d=a.elapsed_frames-t.Elapsed;soon=d<=60;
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
        mini.PaintInfo(clock.Text+"   "+shortState,prompt,line2,soon?Color.FromArgb(255,202,100):Color.White,pin,board,subtitle);
    }
    void Compact(){
        var bounds=Screen.FromControl(this).WorkingArea;
        mini.Location=new Point(bounds.Left+(bounds.Width-mini.Width)/2,bounds.Top+12);
        mini.Show();Hide();
    }
    void Expand(){mini.Hide();Show();WindowState=FormWindowState.Normal;BringToFront();Activate();}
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
                if(savingError&&!Save()){MessageBox.Show(this,"当前记录尚未写入，请检查记录目录后重试。","未切换记录");return;}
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
        try{r.Save(referenceFile);reference=r;refTitle="提示轴";note="已设置提示轴。切换到悬浮模式后，右键可展开。";}
        catch(Exception e){MessageBox.Show(e.Message,"更新失败");}
    }
    void DisableReference(){
        try{
            if(File.Exists(referenceFile))File.Move(referenceFile,NewDraft());
            reference=new RunFile();refTitle="";note="提示轴已移入增强记录。";
        }catch(Exception x){MessageBox.Show(x.Message);}
    }
}
}
