using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace RulerPlus {
internal sealed class ManualSeed {
    public string Kind,InstallPath,InstanceIndex,DeviceId,WindowTitle,ReplayPath,ReplayFps;
}
internal sealed class ManualDraft {
    public string Kind,InstallPath,InstanceIndex,DeviceId,WindowTitle,ReplayPath,ReplayFps,Language;
    public bool AutoSelect,Telemetry,RecordVideo,RecordCsv,Trace;
}
sealed class ManualRow {
    public Panel Box; public Label Label; public Control Input; public Control Side; public string KindMask;
    public bool VisibleFor(string kind){
        if(string.IsNullOrEmpty(KindMask))return true;
        return Array.IndexOf(KindMask.Split(','),kind)>=0;
    }
    public void Layout(int width){
        Box.Width=width;
        int labelW=184;
        Label.Bounds=new Rectangle(0,6,labelW,30);
        int sideW=Side==null?0:96;
        int inputX=labelW+8;
        int inputW=Math.Max(160,width-inputX-sideW-(Side==null?0:8));
        Input.Bounds=new Rectangle(inputX,5,inputW,32);
        if(Side!=null)Side.Bounds=new Rectangle(width-sideW,3,sideW,38);
    }
}
sealed class ManualConnection : Form {
    static readonly string[] KindKeys={"mumu","ldplayer","adb","window","replay"};
    static readonly string[] KindLabels={"MuMu 模拟器","雷电模拟器","通用 ADB 设备","明日方舟 PC 窗口","录像回放"};
    readonly Panel body=new Panel();
    readonly Panel header=new Panel();
    readonly Panel footer=new Panel();
    readonly List<ManualRow> rows=new List<ManualRow>();
    readonly Dictionary<string,object> previous;
    readonly Exception loadError;
    readonly ManualSeed seed;
    ComboBox kind,language,serial,pcWindow;
    TextBox install,instance,replayPath,fps;
    SoftButton browseInstall,browseReplay,refreshWindows,save,cancel;
    CheckBox auto,telemetry,video,csv,trace;
    Label error;
    ManualRow serialRow;
    string currentKind="mumu";
    bool loading;

    public Dictionary<string,object> Result;
    public bool AutoSelected;
    public string SavedType="";

    public ManualConnection() : this(null) {}
    public ManualConnection(ManualSeed seed){
        this.seed=seed;
        BuildUi();
        try{previous=Preferences.LoadOrDefault();loadError=null;}
        catch(Exception ex){previous=Preferences.Defaults();loadError=ex;}
        PopulateFrom(previous);
        if(seed!=null)ApplySeed(seed);
        if(loadError!=null){
            save.Enabled=false;
            SetError("config.json 已损坏，已保留原文件；修复或备份后才能保存。");
        }
        OnKindChanged();
    }
    SoftButton Button(string text,int w,int h,bool primary,bool quiet){
        return new SoftButton{Text=text,Primary=primary,Quiet=quiet,Font=Style.F(15,primary?true:false),BackColor=Color.White};
    }
    TextBox InputBox(){
        return new TextBox{Font=Style.F(15),BackColor=Color.White,ForeColor=Style.Ink,BorderStyle=BorderStyle.FixedSingle};
    }
    ComboBox DropCombo(bool editable){
        return new ComboBox{DropDownStyle=editable?ComboBoxStyle.DropDown:ComboBoxStyle.DropDownList,Font=Style.F(15),BackColor=Color.White,ForeColor=Style.Ink};
    }
    CheckBox Option(string text){
        return new CheckBox{Text=text,BackColor=Color.White,ForeColor=Style.Ink,Font=Style.F(14),AutoSize=false};
    }
    ManualRow AddRow(string label,Control input,Control side,string mask,int height){
        var box=new Panel{BackColor=Color.White,Height=height};
        var lab=new Label{Text=label,BackColor=Color.White,ForeColor=Style.Sub,Font=Style.F(14,true),AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
        box.Controls.Add(lab);
        box.Controls.Add(input);
        if(side!=null)box.Controls.Add(side);
        body.Controls.Add(box);
        var row=new ManualRow{Box=box,Label=lab,Input=input,Side=side,KindMask=mask};
        rows.Add(row);
        return row;
    }
    void BuildUi(){
        Text="连接设置";ClientSize=new Size(860,700);MinimumSize=new Size(760,560);BackColor=Color.White;
        Font=Style.F(15);StartPosition=FormStartPosition.CenterParent;FormBorderStyle=FormBorderStyle.Sizable;
        MaximizeBox=true;MinimizeBox=true;AutoScaleMode=AutoScaleMode.Dpi;DoubleBuffered=true;
        try{Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);}catch{}
        header.BackColor=Color.White;header.Dock=DockStyle.Fill;
        Style.Text(header,"连接设置",24,12,620,38,26,PaintUI.Ink,true);
        Style.Text(header,"手动选择模拟器、ADB 设备、PC 窗口或录像回放；取消不会修改现有配置。",26,50,760,28,14,PaintUI.Muted);
        body.BackColor=Color.White;body.Dock=DockStyle.Fill;body.AutoScroll=true;
        body.Resize+=delegate{Relayout();};
        footer.BackColor=Color.White;footer.Dock=DockStyle.Fill;
        footer.Resize+=delegate{LayoutFooter();};
        error=new Label{Text="",BackColor=Color.White,ForeColor=Style.Warn,Font=Style.F(14,true),AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
        footer.Controls.Add(error);
        cancel=Button("取消",96,44,false,true);cancel.Click+=delegate{Close();};footer.Controls.Add(cancel);
        save=Button("保存并连接",136,44,true,false);save.Click+=delegate{Confirm();};footer.Controls.Add(save);
        CancelButton=cancel;AcceptButton=save;
        KeyPreview=true;
        var root=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,BackColor=Color.White};
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,84));
        root.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute,84));
        root.Controls.Add(header,0,0);root.Controls.Add(body,0,1);root.Controls.Add(footer,0,2);
        Controls.Add(root);
        LayoutFooter();

        kind=DropCombo(false);
        foreach(string item in KindLabels)kind.Items.Add(item);
        kind.SelectedIndex=0;
        AddRow("目标类型",kind,null,null,48);

        install=InputBox();
        browseInstall=Button("浏览…",88,38,false,true);
        AddRow("模拟器安装目录",install,browseInstall,"mumu,ldplayer",48);

        instance=InputBox();
        AddRow("实例号",instance,null,"mumu,ldplayer",48);

        serial=DropCombo(true);
        serialRow=AddRow("设备序列号（可选）",serial,null,"mumu,ldplayer,adb",48);

        pcWindow=DropCombo(true);
        refreshWindows=Button("刷新列表",88,38,false,true);
        AddRow("PC 窗口标题",pcWindow,refreshWindows,"window",48);

        replayPath=InputBox();
        browseReplay=Button("浏览…",88,38,false,true);
        AddRow("录像文件",replayPath,browseReplay,"replay",48);

        fps=InputBox();
        AddRow("回放帧率（留空 60）",fps,null,"replay",48);

        language=DropCombo(false);
        language.Items.Add("zh_CN");language.Items.Add("en_US");
        AddRow("界面语言",language,null,null,48);

        auto=Option("下次自动选择该目标（推荐使用已检测到的可靠目标）");
        AddRow("自动选择",auto,null,null,44);
        telemetry=Option("发送匿名统计数据（默认关闭）");
        AddRow("遥测",telemetry,null,null,44);
        video=Option("录制一次截图视频（MKV，体积较大）");
        AddRow("调试录制",video,null,null,44);
        csv=Option("录制分析数据（CSV）");
        AddRow("调试录制",csv,null,null,44);
        trace=Option("开启超级详细日志（trace）");
        AddRow("调试日志",trace,null,null,44);

        kind.SelectedIndexChanged+=delegate{OnKindChanged();};
        browseInstall.Click+=delegate{
            using(var dlg=new FolderBrowserDialog()){dlg.Description="选择模拟器安装目录";dlg.ShowNewFolderButton=false;
                if(dlg.ShowDialog(this)==DialogResult.OK){install.Text=dlg.SelectedPath;SetError("");}}
        };
        browseReplay.Click+=delegate{
            using(var dlg=new OpenFileDialog()){dlg.Title="选择录像文件";dlg.CheckFileExists=true;
                dlg.Filter="视频文件|*.mkv;*.mp4;*.mov;*.avi;*.webm;*.flv;*.ts;*.m4v|所有文件|*.*";
                if(dlg.ShowDialog(this)==DialogResult.OK){replayPath.Text=dlg.FileName;SetError("");}}
        };
        refreshWindows.Click+=delegate{RefreshWindowList(true);};
        FormClosing+=delegate(object sender,FormClosingEventArgs e){if(DialogResult==DialogResult.Cancel)SetError("");};
    }
    void LayoutFooter(){
        if(error==null||cancel==null||save==null)return;
        int w=footer.ClientSize.Width;
        error.Bounds=new Rectangle(24,14,Math.Max(120,w-320),52);
        save.Bounds=new Rectangle(Math.Max(160,w-160),24,136,44);
        cancel.Bounds=new Rectangle(Math.Max(54,w-268),24,96,44);
    }
    static string TextOf(Dictionary<string,object> cfg,string key){
        object value;
        if(cfg!=null&&cfg.TryGetValue(key,out value)&&value!=null)return Convert.ToString(value,CultureInfo.InvariantCulture);
        return "";
    }
    static bool BoolOf(Dictionary<string,object> cfg,string key,bool fallback){
        object value;
        if(cfg!=null&&cfg.TryGetValue(key,out value)&&value!=null){
            if(value is bool)return (bool)value;
            bool parsed;
            if(bool.TryParse(Convert.ToString(value),out parsed))return parsed;
        }
        return fallback;
    }
    void PopulateFrom(Dictionary<string,object> cfg){
        loading=true;
        string type=TextOf(cfg,"type").ToLowerInvariant();
        if(type=="minicap")type="adb";
        int idx=Array.IndexOf(KindKeys,type);if(idx<0)idx=0;
        kind.SelectedIndex=idx;
        install.Text=TextOf(cfg,"install_path");
        instance.Text=TextOf(cfg,"instance_index");
        string device=TextOf(cfg,"device_id");
        serial.Items.Clear();
        if(device!="")serial.Items.Add(device);
        serial.Text=device;
        string oldWindow=TextOf(cfg,"window_title");
        RefreshWindowList(false);
        if(oldWindow!="")pcWindow.Text=oldWindow;
        replayPath.Text=TextOf(cfg,"replay_video_path");
        fps.Text=TextOf(cfg,"replay_fps");
        string lang=TextOf(cfg,"language");
        if(lang!=""&&!language.Items.Contains(lang))language.Items.Add(lang);
        if(lang=="")lang="zh_CN";
        language.SelectedItem=lang;
        if(language.SelectedIndex<0)language.SelectedIndex=0;
        auto.Checked=BoolOf(cfg,"auto_select_target",false);
        telemetry.Checked=BoolOf(cfg,"telemetry_enabled",false);
        video.Checked=BoolOf(cfg,"debug_recording_video",false);
        csv.Checked=BoolOf(cfg,"debug_recording_csv",false);
        trace.Checked=BoolOf(cfg,"trace_logging_enabled",false);
        error.Text="";
        loading=false;
        OnKindChanged();
    }
    void ApplySeed(ManualSeed s){
        if(s==null)return;
        loading=true;
        if(!string.IsNullOrEmpty(s.Kind)){
            int idx=Array.IndexOf(KindKeys,s.Kind.ToLowerInvariant());
            if(idx>=0)kind.SelectedIndex=idx;
        }
        if(!string.IsNullOrEmpty(s.InstallPath))install.Text=s.InstallPath;
        if(!string.IsNullOrEmpty(s.InstanceIndex))instance.Text=s.InstanceIndex;
        if(!string.IsNullOrEmpty(s.DeviceId)){serial.Text=s.DeviceId;if(!serial.Items.Contains(s.DeviceId))serial.Items.Add(s.DeviceId);}
        if(!string.IsNullOrEmpty(s.WindowTitle)){pcWindow.Text=s.WindowTitle;if(!pcWindow.Items.Contains(s.WindowTitle))pcWindow.Items.Add(s.WindowTitle);}
        if(!string.IsNullOrEmpty(s.ReplayPath))replayPath.Text=s.ReplayPath;
        if(!string.IsNullOrEmpty(s.ReplayFps))fps.Text=s.ReplayFps;
        loading=false;
        OnKindChanged();
    }
    void RefreshWindowList(bool preserve){
        string current=preserve?pcWindow.Text:"";
        var titles=GameWindow.Scan().Where(w=>w.Exists&&w.Game=="window"&&!string.IsNullOrEmpty(w.Title))
            .Select(w=>w.Title).Distinct().ToList();
        pcWindow.BeginUpdate();
        pcWindow.Items.Clear();
        foreach(string title in titles)pcWindow.Items.Add(title);
        if(current!=""&&!pcWindow.Items.Contains(current))pcWindow.Items.Add(current);
        pcWindow.EndUpdate();
        pcWindow.Text=current;
    }
    void OnKindChanged(){
        if(loading||kind==null||kind.SelectedIndex<0)return;
        currentKind=KindKeys[kind.SelectedIndex];
        if(serialRow!=null)serialRow.Label.Text=currentKind=="adb"?"设备序列号（必填）":"设备序列号（可选）";
        if(currentKind=="replay"){auto.Checked=false;auto.Enabled=false;}
        else auto.Enabled=true;
        if(currentKind=="window")RefreshWindowList(true);
        Relayout();
    }
    void Relayout(){
        if(body==null||rows.Count==0)return;
        int width=Math.Max(560,body.ClientSize.Width-36);
        int y=16;
        foreach(var row in rows){
            bool visible=row.VisibleFor(currentKind);
            row.Box.Visible=visible;
            if(!visible)continue;
            row.Box.Location=new Point(18,y);
            row.Layout(width);
            y+=row.Box.Height+8;
        }
        body.AutoScrollMinSize=new Size(0,y+16);
    }
    void SetError(string message){
        if(error!=null){error.Text=message??"";error.ForeColor=Style.Warn;}
    }
    protected override void OnShown(EventArgs e){
        base.OnShown(e);
        Relayout();
    }
    void Confirm(){
        if(loadError!=null){SetError("config.json 已损坏，已保留原文件，无法覆盖保存。");return;}
        try{
            string lang=Convert.ToString(language.SelectedItem);
            if(string.IsNullOrEmpty(lang))lang="zh_CN";
            var draft=new ManualDraft{
                Kind=currentKind,InstallPath=install.Text,InstanceIndex=instance.Text,DeviceId=serial.Text,
                WindowTitle=pcWindow.Text,ReplayPath=replayPath.Text,ReplayFps=fps.Text,Language=lang,
                AutoSelect=auto.Checked,Telemetry=telemetry.Checked,RecordVideo=video.Checked,
                RecordCsv=csv.Checked,Trace=trace.Checked
            };
            string message;
            var cfg=BuildConfig(draft,previous,out message);
            if(!string.IsNullOrEmpty(message)){SetError(message);return;}
            Preferences.SaveDictionary(cfg);
            Result=cfg;
            SavedType=Convert.ToString(cfg["type"]);
            object autoValue;
            AutoSelected=cfg.TryGetValue("auto_select_target",out autoValue)&&autoValue is bool&&(bool)autoValue;
            DialogResult=DialogResult.OK;
        }catch(Exception ex){SetError("无法保存配置："+ex.Message);}
    }
    internal static Dictionary<string,object> BuildConfig(ManualDraft draft,Dictionary<string,object> previous,out string error){
        error=null;
        if(draft==null){error="缺少连接参数。";return null;}
        string kind=(draft.Kind??"").Trim().ToLowerInvariant();
        if(kind=="minicap")kind="adb";
        if(Array.IndexOf(KindKeys,kind)<0){error="不支持的目标类型。";return null;}
        var baseCfg=Preferences.CompleteBase(previous);
        TargetConfigData target=null;
        if(kind=="mumu"){
            string input=TargetLocator.TrimText(draft.InstallPath);
            if(input==""){error="请选择 MuMu 模拟器安装目录。";return null;}
            string root=TargetLocator.ResolveMuMuRoot(input);
            if(root==""){error="未在所选目录找到 MuMu 模拟器（缺少 external_renderer_ipc.dll）。";return null;}
            long index;string parseError;
            if(!TargetLocator.TryParseInstance(draft.InstanceIndex,"MuMu 实例号",out index,out parseError)){error=parseError;return null;}
            string serialError=TargetLocator.ValidateSerial(draft.DeviceId,false);
            if(serialError!=null){error=serialError;return null;}
            target=new TargetConfigData{Type="mumu",InstallPath=root,InstanceIndex=index,DeviceId=TargetLocator.TrimText(draft.DeviceId),
                Fingerprint="mumu:"+Preferences.Stable(root)+":"+index.ToString(CultureInfo.InvariantCulture),Auto=draft.AutoSelect};
        }else if(kind=="ldplayer"){
            string input=TargetLocator.TrimText(draft.InstallPath);
            if(input==""){error="请选择雷电模拟器安装目录。";return null;}
            string root=TargetLocator.ResolveLdPlayerRoot(input);
            if(root==""){error="未在所选目录找到雷电模拟器（需要 dnconsole.exe 和 ldopengl64.dll）。";return null;}
            long index;string parseError;
            if(!TargetLocator.TryParseInstance(draft.InstanceIndex,"雷电模拟器实例号",out index,out parseError)){error=parseError;return null;}
            string serialError=TargetLocator.ValidateSerial(draft.DeviceId,false);
            if(serialError!=null){error=serialError;return null;}
            string device=TargetLocator.TrimText(draft.DeviceId);
            if(device=="")device=TargetLocator.LdSerial(index);
            target=new TargetConfigData{Type="ldplayer",InstallPath=root,InstanceIndex=index,DeviceId=device,
                Fingerprint="ldplayer:"+Preferences.Stable(root)+":"+index.ToString(CultureInfo.InvariantCulture),Auto=draft.AutoSelect};
        }else if(kind=="adb"){
            string device=TargetLocator.TrimText(draft.DeviceId);
            string serialError=TargetLocator.ValidateSerial(device,true);
            if(serialError!=null){error=serialError;return null;}
            target=new TargetConfigData{Type="adb",DeviceId=device,Fingerprint="adb:"+device,Auto=draft.AutoSelect};
        }else if(kind=="window"){
            string title=TargetLocator.TrimText(draft.WindowTitle);
            if(title==""){error="请输入或选择明日方舟 PC 窗口标题。";return null;}
            string findError;
            var window=TargetLocator.FindUniquePcWindow(title,out findError);
            if(window==null){error=findError;return null;}
            string fingerprint=TargetLocator.WindowFingerprint(window);
            if(fingerprint==""){error="无法识别所选 PC 窗口的进程信息，请确认窗口属于游戏进程。";return null;}
            target=new TargetConfigData{Type="window",WindowHandle=window.Handle.ToInt64(),WindowTitle=window.Title,
                WindowClass=window.Class,Fingerprint=fingerprint,Auto=draft.AutoSelect};
        }else{ // replay
            string input=TargetLocator.TrimText(draft.ReplayPath);
            if(input==""){error="请选择录像文件。";return null;}
            string fullPath;
            try{fullPath=Path.GetFullPath(input);}catch{error="录像文件路径无效。";return null;}
            if(!File.Exists(fullPath)){error="录像文件不存在："+fullPath;return null;}
            double replayFps=60.0;
            string fpsText=TargetLocator.TrimText(draft.ReplayFps);
            if(fpsText!=""){
                if(!double.TryParse(fpsText,NumberStyles.Float,CultureInfo.InvariantCulture,out replayFps)||
                   double.IsNaN(replayFps)||double.IsInfinity(replayFps)||replayFps<=0||replayFps>1000){
                    error="回放帧率必须是大于 0 且不超过 1000 的数字。";return null;
                }
            }
            target=new TargetConfigData{Type="replay",ReplayPath=fullPath,ReplayFps=replayFps,
                Fingerprint="manual:replay:"+fullPath,Auto=false};
        }
        var cfg=Preferences.ApplyTarget(baseCfg,target);
        string language=TargetLocator.TrimText(draft.Language);
        if(language=="")language=Preferences.Read(baseCfg,"language");
        if(language=="")language="zh_CN";
        cfg["language"]=language;
        cfg["telemetry_enabled"]=draft.Telemetry;
        cfg["debug_recording_video"]=draft.RecordVideo;
        cfg["debug_recording_csv"]=draft.RecordCsv;
        cfg["debug_recording_enabled"]=draft.RecordVideo||draft.RecordCsv;
        cfg["trace_logging_enabled"]=draft.Trace;
        return cfg;
    }
}
}
