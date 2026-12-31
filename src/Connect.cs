using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace RulerPlus {
static class Typeface {
    static readonly PrivateFontCollection Set=new PrivateFontCollection();
    static readonly Dictionary<string,Font> Cache=new Dictionary<string,Font>();
    static FontFamily ui,digits;
    [DllImport("gdi32.dll",CharSet=CharSet.Unicode)] static extern int AddFontResourceEx(string name,int flags,IntPtr res);
    public static void Init(){
        foreach(var file in new[]{"RulerRounded-Regular.ttf","RulerRounded-Bold.ttf","RulerDigits.ttf"}){
            var p=Path.Combine(Engine.Root,"fonts",file);
            if(!File.Exists(p))continue;
            AddFontResourceEx(p,16,IntPtr.Zero);
            Set.AddFontFile(p);
        }
        ui=Set.Families.FirstOrDefault(f=>f.Name=="Ruler Rounded SC");
        digits=Set.Families.FirstOrDefault(f=>f.Name=="RulerDigits");
    }
    public static Font Get(float size,bool bold=false,bool numeric=false){
        string key=size+"-"+bold+"-"+numeric;Font f;
        if(!Cache.TryGetValue(key,out f)){
            var face=numeric?digits:ui;
            var style=bold&&!numeric?FontStyle.Bold:FontStyle.Regular;
            if(face==null)f=new Font("Microsoft YaHei UI",size,style,GraphicsUnit.Pixel);
            else f=new Font(face,size,face.IsStyleAvailable(style)?style:FontStyle.Regular,GraphicsUnit.Pixel);
            Cache[key]=f;
        }
        return f;
    }
}
sealed class GameWindow {
    public IntPtr Handle; public int Pid;public string Game,Title,PathName,Class;
    public bool Minimized;
    public bool Exists {get{return Handle!=IntPtr.Zero;}}
    public string Key {get{return Game+":"+Handle.ToInt64();}}
    public string Label {get{return Game=="mumu"?"MuMu 模拟器":Game=="window"?"明日方舟 PC 版":"雷电模拟器";}}
    delegate bool EnumProc(IntPtr wnd,IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc,IntPtr data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr wnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr wnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr wnd,out int pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd,StringBuilder b,int size);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd,StringBuilder b,int size);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd,out WinBox box);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access,bool inherit,int pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr handle,uint flags,StringBuilder b,ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    internal static string FilePath(int pid){
        IntPtr h=OpenProcess(0x1000,false,pid);
        if(h==IntPtr.Zero)return "";
        try{int n=4096;var b=new StringBuilder(n);return QueryFullProcessImageName(h,0,b,ref n)?b.ToString():"";}finally{CloseHandle(h);}
    }
    public static string Kind(string name){
        switch(name.ToLowerInvariant()){
            case "arknights":return "window";
            case "mumunxmain":case "mumuplayer":case "mumunxdevice":case "nemuplayer":case "mumuvmmheadless":return "mumu";
            case "ldplayer":case "dnplayer":case "ld9boxheadless":case "ldboxheadless":case "ldvboxheadless":return "ldplayer";
        }
        return null;
    }
    public static List<GameWindow> Scan(){
        var result=new List<GameWindow>();
        EnumWindows(delegate(IntPtr h,IntPtr ignored){
            try{
                if(!IsWindowVisible(h))return true;
                WinBox b;
                if(!GetClientRect(h,out b)||b.R<400||b.B<230)return true;
                int pid;GetWindowThreadProcessId(h,out pid);
                string kind,name;
                using(var p=Process.GetProcessById(pid))name=p.ProcessName;kind=Kind(name);
                if(kind==null)return true;
                var title=new StringBuilder(512);var cl=new StringBuilder(260);
                GetWindowText(h,title,512);GetClassName(h,cl,260);
                if(title.Length==0||title.ToString().Contains("多开器"))return true;
                if(name.Equals("MuMuNxMain",StringComparison.OrdinalIgnoreCase)&&!title.ToString().Contains("明日方舟"))return true;
                result.Add(new GameWindow{Handle=h,Pid=pid,Title=title.ToString(),Game=kind,Class=cl.ToString(),PathName=FilePath(pid),Minimized=IsIconic(h)});
            }catch{}
            return true;
        },IntPtr.Zero);
        foreach(var kind in new[]{"mumu","ldplayer","window"})if(!result.Any(x=>x.Game==kind))result.Add(new GameWindow{Game=kind});
        return result.OrderByDescending(q=>q.Exists).ThenBy(q=>q.Game).ThenBy(q=>q.Title).ThenBy(q=>q.Handle.ToInt64()).ToList();
    }
    public bool StillHere(){
        int pid;GetWindowThreadProcessId(Handle,out pid);
        return Handle!=IntPtr.Zero&&pid==Pid&&IsWindowVisible(Handle)&&!IsIconic(Handle);
    }
}

internal sealed class TargetConfigData {
    public string Type,InstallPath,DeviceId,WindowTitle,WindowClass,ReplayPath,Fingerprint;
    public long? InstanceIndex,WindowHandle;
    public double? ReplayFps;
    public bool Auto;
}
internal sealed class ProcInfo {
    public int Pid; public string Name,PathName,CommandLine;
}
internal sealed class LdInstanceRow {
    public long Index; public int PlayerPid,VboxPid;
}

static class Preferences {
    static string FileName {get{return Path.Combine(Engine.Root,"config.json");}}
    internal static string ConfigPath {get{return FileName;}}
    public static Dictionary<string,object> Load(){
        if(!File.Exists(FileName))return new Dictionary<string,object>();
        string text=File.ReadAllText(FileName);
        if(string.IsNullOrWhiteSpace(text))throw new InvalidDataException("config.json 为空或已损坏。");
        var parsed=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(text);
        if(parsed==null)throw new InvalidDataException("config.json 已损坏。");
        return parsed;
    }
    internal static string Read(Dictionary<string,object> cfg,string key){
        object value;
        if(cfg!=null&&cfg.TryGetValue(key,out value)&&value!=null)return Convert.ToString(value);
        return "";
    }
    public static string LastKind(){try{return Read(Load(),"type");}catch{return "";}}
    internal static string Stable(string path){
        return new string(path.Replace('/','\\').Select(ch=>ch>='A'&&ch<='Z'?char.ToLowerInvariant(ch):ch).ToArray());
    }
    internal static Dictionary<string,object> Defaults(){
        return new Dictionary<string,object>{
            {"uuid",null},{"telemetry_enabled",false},{"screenshot_delay_ms",null},
            {"type","mumu"},{"install_path",null},{"instance_index",null},{"device_id",null},
            {"window_handle",null},{"window_title",null},{"window_class",null},
            {"active_calibration_profile","standard_30f.json"},{"frame_display_mode","0_to_n-1"},
            {"language","zh_CN"},{"auto_select_target",false},{"target_fingerprint",null},
            {"overlay_pos_x",null},{"overlay_pos_y",null},{"overlay_scale",null},{"ui_scaler",null},
            {"debug_recording_enabled",false},{"debug_recording_video",false},{"debug_recording_csv",false},
            {"trace_logging_enabled",false},{"log_output_dir","log"},
            {"replay_video_path",null},{"replay_fps",null}
        };
    }
    internal static Dictionary<string,object> CompleteBase(Dictionary<string,object> existing){
        var cfg=Defaults();
        if(existing!=null)foreach(var pair in existing)cfg[pair.Key]=pair.Value;
        return cfg;
    }
    internal static Dictionary<string,object> LoadOrDefault(){
        if(!File.Exists(FileName))return Defaults();
        return Load();
    }
    static object BoxNumber(long value){
        if(value>=int.MinValue&&value<=int.MaxValue)return (int)value;
        return value;
    }
    internal static Dictionary<string,object> ApplyTarget(Dictionary<string,object> previous,TargetConfigData target){
        var cfg=CompleteBase(previous);
        cfg["type"]=target.Type;
        cfg["install_path"]=null;cfg["instance_index"]=null;cfg["device_id"]=null;
        cfg["window_handle"]=null;cfg["window_title"]=null;cfg["window_class"]=null;
        cfg["replay_video_path"]=null;cfg["replay_fps"]=null;
        if(target.Type=="mumu"||target.Type=="ldplayer"){
            cfg["install_path"]=target.InstallPath;
            cfg["instance_index"]=target.InstanceIndex.HasValue?BoxNumber(target.InstanceIndex.Value):null;
            cfg["device_id"]=string.IsNullOrWhiteSpace(target.DeviceId)?null:target.DeviceId.Trim();
        }else if(target.Type=="adb"){
            cfg["device_id"]=string.IsNullOrWhiteSpace(target.DeviceId)?null:target.DeviceId.Trim();
        }else if(target.Type=="window"){
            cfg["window_handle"]=target.WindowHandle.HasValue?(object)target.WindowHandle.Value:null;
            cfg["window_title"]=target.WindowTitle;
            cfg["window_class"]=target.WindowClass;
        }else if(target.Type=="replay"){
            cfg["replay_video_path"]=target.ReplayPath;
            cfg["replay_fps"]=target.ReplayFps.HasValue?(object)target.ReplayFps.Value:null;
        }
        cfg["auto_select_target"]=target.Auto;
        cfg["target_fingerprint"]=string.IsNullOrWhiteSpace(target.Fingerprint)?null:target.Fingerprint;
        return cfg;
    }
    internal static void SaveDictionary(Dictionary<string,object> cfg){
        if(cfg==null)throw new ArgumentNullException("cfg");
        if(File.Exists(FileName))Load();
        if(Directory.Exists(FileName))throw new IOException("config.json 路径被目录占用。");
        string json=new JavaScriptSerializer().Serialize(cfg);
        string dir=Path.GetDirectoryName(FileName);
        if(!string.IsNullOrEmpty(dir))Directory.CreateDirectory(dir);
        string tmp=Path.Combine(string.IsNullOrEmpty(dir)?".":dir,"."+Path.GetFileName(FileName)+".tmp-"+Process.GetCurrentProcess().Id+"-"+Guid.NewGuid().ToString("N"));
        try{
            using(var stream=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                byte[] bytes=new UTF8Encoding(false).GetBytes(json);
                stream.Write(bytes,0,bytes.Length);
                stream.Flush(true);
            }
            if(File.Exists(FileName))File.Replace(tmp,FileName,null,true);
            else File.Move(tmp,FileName);
        }finally{
            if(File.Exists(tmp)){try{File.Delete(tmp);}catch{}}
        }
    }
    internal static Dictionary<string,object> SaveTarget(Dictionary<string,object> previous,TargetConfigData target){
        var cfg=ApplyTarget(previous,target);
        SaveDictionary(cfg);
        return cfg;
    }
    static string MuRoot(string exe){
        if(string.IsNullOrWhiteSpace(exe))return "";
        var dir=Directory.GetParent(exe.Trim().Trim('"'));
        if(dir==null&&!exe.EndsWith("\\")&&!exe.EndsWith("/"))dir=new DirectoryInfo(exe.Trim().Trim('"'));
        string found="";
        while(dir!=null){
            if(File.Exists(Path.Combine(dir.FullName,@"nx_main\sdk\external_renderer_ipc.dll"))||
               File.Exists(Path.Combine(dir.FullName,@"nx_device\12.0\shell\sdk\external_renderer_ipc.dll"))||
               File.Exists(Path.Combine(dir.FullName,@"shell\sdk\external_renderer_ipc.dll")))found=dir.FullName;
            dir=dir.Parent;
        }
        return found;
    }
    // The core resolves a fresh window handle, device serial and latency when it starts.
    public static string Fingerprint(GameWindow win,Dictionary<string,object> cfg,bool several){
        if(win==null||!win.Exists||several)return "";
        string fp=Read(cfg,"target_fingerprint");
        if(win.Game=="window"&&!string.IsNullOrEmpty(win.PathName))
            return "window:"+Stable(win.PathName)+":"+win.Title+":"+win.Class;
        if(win.Game=="mumu"){
            string root=MuRoot(win.PathName);
            if(fp.StartsWith("mumu:")&&(root==""||fp.StartsWith("mumu:"+Stable(root)+":")))return fp;
            if(root!="")return "mumu:"+Stable(root)+":0";
        }
        if(win.Game=="ldplayer"&&fp.StartsWith("ldplayer:"))return fp;
        return "";
    }
    public static bool Select(GameWindow win,bool several){
        var c=Load();
        if(c.Count==0)return false;
        if(win!=null&&win.Game=="window"&&!several&&win.Exists){
            string windowId=Fingerprint(win,c,false);
            if(windowId!=""){
                var target=new TargetConfigData{Type="window",WindowHandle=win.Handle.ToInt64(),WindowTitle=win.Title,WindowClass=win.Class,Fingerprint=windowId,Auto=true};
                SaveDictionary(ApplyTarget(c,target));
                return true;
            }
        }
        string id=Fingerprint(win,c,several);
        c["auto_select_target"]=id!="";
        if(id!="")c["target_fingerprint"]=id;
        SaveDictionary(c);
        return id!="";
    }
}
static class TargetLocator {
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access,bool inherit,int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr handle,int infoClass,IntPtr buffer,int length,out int returnLength);
    [StructLayout(LayoutKind.Sequential)] struct UnicodeString {public ushort Length;public ushort MaximumLength;public IntPtr Buffer;}

    internal static string TrimText(string value){
        if(value==null)return "";
        string s=value.Trim().Trim('"');
        if(s.Length==0)return "";
        try{s=Environment.ExpandEnvironmentVariables(s);}catch{}
        return s;
    }
    internal static string CleanDirectory(string path){
        try{path=Path.GetFullPath(TrimText(path));}catch{}
        if(path.Length>3)path=path.TrimEnd('\\','/');
        return path;
    }
    static bool HasMuMuDll(string dir){
        return File.Exists(Path.Combine(dir,@"nx_device\12.0\shell\sdk\external_renderer_ipc.dll"))||
               File.Exists(Path.Combine(dir,@"nx_main\sdk\external_renderer_ipc.dll"))||
               File.Exists(Path.Combine(dir,@"shell\sdk\external_renderer_ipc.dll"));
    }
    internal static string ResolveMuMuRoot(string input){
        string p=TrimText(input);
        if(p=="")return "";
        string start="";
        if(Directory.Exists(p))start=CleanDirectory(p);
        else if(File.Exists(p)){try{start=Path.GetDirectoryName(Path.GetFullPath(p));}catch{}}
        if(string.IsNullOrEmpty(start))return "";
        string found="";
        while(!string.IsNullOrEmpty(start)){
            if(HasMuMuDll(start))found=start;
            var parent=Directory.GetParent(start);
            if(parent==null||string.Equals(parent.FullName,start,StringComparison.OrdinalIgnoreCase))break;
            start=parent.FullName;
        }
        return found;
    }
    internal static string ResolveLdPlayerRoot(string input){
        string p=TrimText(input);
        if(p=="")return "";
        string start="";
        if(Directory.Exists(p))start=CleanDirectory(p);
        else if(File.Exists(p)){try{start=Path.GetDirectoryName(Path.GetFullPath(p));}catch{}}
        if(string.IsNullOrEmpty(start))return "";
        while(!string.IsNullOrEmpty(start)){
            if(File.Exists(Path.Combine(start,"dnconsole.exe"))&&File.Exists(Path.Combine(start,"ldopengl64.dll")))return start;
            var parent=Directory.GetParent(start);
            if(parent==null||string.Equals(parent.FullName,start,StringComparison.OrdinalIgnoreCase))break;
            start=parent.FullName;
        }
        return "";
    }
    static string CommandLine(int pid){
        IntPtr h=OpenProcess(0x1000,false,pid);
        if(h==IntPtr.Zero)return "";
        try{
            int needed=0;
            NtQueryInformationProcess(h,60,IntPtr.Zero,0,out needed);
            if(needed<=0||needed>4*1024*1024)return "";
            IntPtr buffer=Marshal.AllocHGlobal(needed);
            try{
                int status=NtQueryInformationProcess(h,60,buffer,needed,out needed);
                if(status!=0)return "";
                var info=(UnicodeString)Marshal.PtrToStructure(buffer,typeof(UnicodeString));
                if(info.Buffer==IntPtr.Zero||info.Length==0)return "";
                return Marshal.PtrToStringUni(info.Buffer,info.Length/2);
            }finally{Marshal.FreeHGlobal(buffer);}
        }catch{return "";}finally{CloseHandle(h);}
    }
    internal static ProcInfo GetProcess(int pid){
        var info=new ProcInfo{Pid=pid};
        try{using(var p=Process.GetProcessById(pid))info.Name=p.ProcessName;}catch{}
        info.PathName=GameWindow.FilePath(pid);
        info.CommandLine=CommandLine(pid);
        return info;
    }
    static bool InterestingProcess(string name){
        string lower=(name??"").ToLowerInvariant();
        return lower.Contains("mumu")||lower.Contains("nemu")||lower.Contains("dnplayer")||lower.Contains("ldplayer")||
               lower.Contains("ld9box")||lower.Contains("ldbox")||lower.Contains("ldvbox")||lower.Contains("leidian")||lower.Contains("vbox");
    }
    internal static List<ProcInfo> ListRelatedProcesses(){
        var list=new List<ProcInfo>();
        Process[] all;
        try{all=Process.GetProcesses();}catch{return list;}
        foreach(var proc in all){
            try{
                string name="";
                try{name=proc.ProcessName;}catch{}
                if(!InterestingProcess(name))continue;
                var info=new ProcInfo{Pid=proc.Id,Name=name};
                info.PathName=GameWindow.FilePath(proc.Id);
                info.CommandLine=CommandLine(proc.Id);
                list.Add(info);
            }catch{}finally{proc.Dispose();}
        }
        return list;
    }
    static uint? FirstNumberAfter(string text){
        string digits="";bool seenSeparator=false;
        foreach(char ch in text){
            if(ch>='0'&&ch<='9')digits+=ch;
            else if(digits.Length==0&&(ch=='-'||ch=='_'||ch=='='||ch==':'||char.IsWhiteSpace(ch)))seenSeparator=true;
            else if(digits.Length>0)break;
            else if(seenSeparator)return null;
        }
        uint value;
        return uint.TryParse(digits,NumberStyles.None,CultureInfo.InvariantCulture,out value)?(uint?)value:null;
    }
    static uint? ParseNamedNumber(string text,string[] names){
        string lower=(text??"").ToLowerInvariant();
        foreach(string name in names){
            int index=lower.IndexOf(name,StringComparison.Ordinal);
            if(index>=0){
                var value=FirstNumberAfter(lower.Substring(index+name.Length));
                if(value.HasValue)return value;
            }
        }
        return null;
    }
    static uint? ParseTrailingSegmentNumber(string text,string marker){
        string lower=(text??"").ToLowerInvariant();
        string key=marker.ToLowerInvariant();
        int index=lower.LastIndexOf(key,StringComparison.Ordinal);
        if(index<0)return null;
        return FirstNumberAfter(lower.Substring(index+key.Length));
    }
    static uint? ParseMumuInstance(ProcInfo p){
        string text=(p.CommandLine??"")+" "+(p.PathName??"");
        return ParseNamedNumber(text,new[]{"instance","instance_index","index","playerid"})
            ??ParseTrailingSegmentNumber(text,"12.0-")
            ??ParseTrailingSegmentNumber(text,"mumu-");
    }
    static string ParseMumuInstanceName(ProcInfo p){
        string text=(p.CommandLine??"")+" "+(p.PathName??"");
        foreach(string part in text.Split(new char[]{' ','\t','"','\\','/'},StringSplitOptions.RemoveEmptyEntries)){
            if(part.StartsWith("MuMuPlayer-12.0-",StringComparison.OrdinalIgnoreCase))return part;
        }
        return null;
    }
    static bool IsMumuRelated(ProcInfo p,string instanceName){
        string lowerName=(p.Name??"").ToLowerInvariant();
        string lowerPath=(p.PathName??"").ToLowerInvariant();
        string line=p.CommandLine??"";
        if(!(lowerName.Contains("mumu")||lowerPath.Contains("mumu")||line.IndexOf("MuMuPlayer-12.0-",StringComparison.Ordinal)>=0||lowerName.Contains("nemu")))return false;
        if(string.IsNullOrEmpty(instanceName))return true;
        return line.IndexOf(instanceName,StringComparison.OrdinalIgnoreCase)>=0||
               lowerPath.IndexOf(instanceName.ToLowerInvariant(),StringComparison.Ordinal)>=0||
               lowerName=="mumunxdevice.exe";
    }
    internal static bool TryResolveMumu(GameWindow win,out string root,out int instance,out string error){
        root="";instance=-1;error="";
        if(win==null||!win.Exists){error="所选 MuMu 窗口不存在。";return false;}
        var self=GetProcess(win.Pid);
        if(string.IsNullOrEmpty(self.PathName))self.PathName=win.PathName??"";
        string instanceName=ParseMumuInstanceName(self);
        root=ResolveMuMuRoot(self.PathName);
        if(root==""){
            foreach(var p in ListRelatedProcesses()){
                if(!IsMumuRelated(p,instanceName))continue;
                string candidate=ResolveMuMuRoot(p.PathName);
                if(candidate!=""){root=candidate;break;}
            }
        }
        if(root==""){error="未找到 MuMu 安装目录（缺少 external_renderer_ipc.dll）。";return false;}
        uint? index=ParseMumuInstance(self);
        if(!index.HasValue){
            var found=new List<uint>();
            foreach(var p in ListRelatedProcesses()){
                if(!IsMumuRelated(p,instanceName))continue;
                var value=ParseMumuInstance(p);
                if(value.HasValue&&!found.Contains(value.Value))found.Add(value.Value);
            }
            if(found.Count==1)index=found[0];
            else if(found.Count==0&&!string.IsNullOrEmpty(instanceName))index=ParseTrailingSegmentNumber(instanceName,"12.0-");
        }
        if(!index.HasValue){error="无法唯一确定 MuMu 实例号，请手动选择安装目录和实例号。";return false;}
        if(index.Value>int.MaxValue){error="MuMu 实例号超出支持范围。";return false;}
        instance=(int)index.Value;
        return true;
    }
    static string RunDnConsoleList(string root){
        string exe=Path.Combine(root,"dnconsole.exe");
        if(!File.Exists(exe))return null;
        var output=new StringBuilder();
        try{
            using(var p=new Process()){
                p.StartInfo=new ProcessStartInfo(exe,"list2"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
                p.OutputDataReceived+=delegate(object sender,DataReceivedEventArgs e){if(e.Data!=null)output.AppendLine(e.Data);};
                p.ErrorDataReceived+=delegate(object sender,DataReceivedEventArgs e){};
                if(!p.Start())return null;
                p.BeginOutputReadLine();p.BeginErrorReadLine();
                if(!p.WaitForExit(1600)){try{p.Kill();}catch{}return null;}
                p.WaitForExit();
                return output.ToString();
            }
        }catch{return null;}
    }
    internal static List<LdInstanceRow> ParseLdRows(string output){
        var rows=new List<LdInstanceRow>();
        if(string.IsNullOrEmpty(output))return rows;
        foreach(string line in output.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries)){
            string[] parts=line.Split(',');
            if(parts.Length<7)continue;
            long idx;int player;int vbox;
            if(!long.TryParse(parts[0].Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out idx))continue;
            if(!int.TryParse(parts[5].Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out player))player=0;
            if(!int.TryParse(parts[6].Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out vbox))vbox=0;
            rows.Add(new LdInstanceRow{Index=idx,PlayerPid=player,VboxPid=vbox});
        }
        return rows;
    }
    internal static bool TryResolveLdPlayer(GameWindow win,out string root,out int instance,out string error){
        root="";instance=-1;error="";
        if(win==null||!win.Exists){error="所选雷电窗口不存在。";return false;}
        var self=GetProcess(win.Pid);
        if(string.IsNullOrEmpty(self.PathName))self.PathName=win.PathName??"";
        root=ResolveLdPlayerRoot(self.PathName);
        if(root==""){
            foreach(var p in ListRelatedProcesses()){
                string lower=(p.Name??"").ToLowerInvariant();
                if(!lower.Contains("dn")&&!lower.Contains("ld"))continue;
                string candidate=ResolveLdPlayerRoot(p.PathName);
                if(candidate!=""){root=candidate;break;}
            }
        }
        if(root==""){error="未找到雷电模拟器安装目录（需要 dnconsole.exe 和 ldopengl64.dll）。";return false;}
        var rows=ParseLdRows(RunDnConsoleList(root));
        if(rows.Count>0){
            var matches=rows.Where(r=>r.PlayerPid==win.Pid||r.VboxPid==win.Pid).GroupBy(r=>r.Index).Select(g=>g.Key).ToList();
            if(matches.Count!=1){error="无法将所选雷电窗口对应到唯一实例，请手动选择实例号。";return false;}
            if(matches[0]<0||matches[0]>int.MaxValue){error="雷电模拟器实例号超出支持范围。";return false;}
            instance=(int)matches[0];
            return true;
        }
        string text=(self.CommandLine??"")+" "+(self.PathName??"");
        uint? index=ParseNamedNumber(text,new[]{"instance","instance_index","index","playerid"})
            ??ParseTrailingSegmentNumber(text,"leidian-");
        if(!index.HasValue){error="无法唯一确定雷电模拟器实例号，请手动选择实例号。";return false;}
        if(index.Value>int.MaxValue){error="雷电模拟器实例号超出支持范围。";return false;}
        instance=(int)index.Value;
        return true;
    }
    internal static string LdSerial(long index){
        long port=5554L+index*2L;
        return "emulator-"+port.ToString(CultureInfo.InvariantCulture);
    }
    internal static string WindowFingerprint(GameWindow w){
        if(w==null||!w.Exists||string.IsNullOrEmpty(w.PathName)||string.IsNullOrEmpty(w.Title)||string.IsNullOrEmpty(w.Class))return "";
        return "window:"+Preferences.Stable(w.PathName)+":"+w.Title+":"+w.Class;
    }
    internal static GameWindow FindUniquePcWindow(string title,out string error){
        error="";
        string wanted=TrimText(title);
        if(wanted==""){error="请输入或选择明日方舟 PC 窗口标题。";return null;}
        var matches=GameWindow.Scan().Where(w=>w.Exists&&w.Game=="window"&&string.Equals(w.Title,wanted,StringComparison.Ordinal)).ToList();
        if(matches.Count==1)return matches[0];
        if(matches.Count>1){error="存在多个同名 PC 窗口，无法唯一确定目标。";return null;}
        error="未找到标题为“"+wanted+"”的明日方舟 PC 窗口。";
        return null;
    }
    internal static string ValidateSerial(string serial,bool required){
        string value=TrimText(serial);
        if(value==""){if(required)return "请输入 ADB 设备序列号。";return null;}
        if(value.Length>256)return "ADB 设备序列号过长。";
        foreach(char ch in value)if(char.IsWhiteSpace(ch)||char.IsControl(ch))return "ADB 设备序列号格式无效。";
        return null;
    }
    internal static bool TryParseInstance(string text,string label,out long value,out string error){
        value=0;error="";
        string s=TrimText(text);
        if(s=="")return true;
        uint parsed;
        if(!uint.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out parsed)){error=label+"必须是非负整数。";return false;}
        value=parsed;
        return true;
    }
}
[StructLayout(LayoutKind.Sequential)]struct WinBox{
    public int L,T,R,B;
    public WinBox(Rectangle rect){L=rect.Left;T=rect.Top;R=rect.Right;B=rect.Bottom;}
}
sealed class Preview : IDisposable {
    [StructLayout(LayoutKind.Sequential)]struct Props {
        public uint flags;public WinBox dest,src;public byte opacity;public int visible,client;
    }
    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest,IntPtr src,out IntPtr thumb);
    [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
    [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr thumb,out Size size);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb,ref Props p);
    IntPtr handle;
    public void Dispose(){if(handle!=IntPtr.Zero){DwmUnregisterThumbnail(handle);handle=IntPtr.Zero;}}
    public bool Attach(IntPtr form,IntPtr win,Rectangle slot){
        Dispose();
        try{
            if(DwmRegisterThumbnail(form,win,out handle)!=0)return false;
            Size s;if(DwmQueryThumbnailSourceSize(handle,out s)!=0||s.Width<=0||s.Height<=0){Dispose();return false;}
            double r=Math.Min((double)slot.Width/s.Width,(double)slot.Height/s.Height);
            int w=(int)(s.Width*r),h=(int)(s.Height*r);
            var rect=new Rectangle(slot.Left+(slot.Width-w)/2,slot.Top+(slot.Height-h)/2,w,h);
            var p=new Props{flags=1|4|8|16,dest=new WinBox(rect),opacity=255,visible=1,client=1};
            if(DwmUpdateThumbnailProperties(handle,ref p)==0)return true;
            Dispose();
        }catch{Dispose();}
        return false;
    }
}
}
