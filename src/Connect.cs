using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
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
    static string FilePath(int pid){
        IntPtr h=OpenProcess(0x1000,false,pid);
        if(h==IntPtr.Zero)return "";
        try{int n=4096;var b=new StringBuilder(n);return QueryFullProcessImageName(h,0,b,ref n)?b.ToString():"";}finally{CloseHandle(h);}
    }
    public static string Kind(string name){
        switch(name.ToLowerInvariant()){
            case "arknights":return "window";
            case "mumunxmain":case "mumuplayer":case "mumunxdevice":case "nemuplayer":case "mumuvmmheadless":return "mumu";
            case "ldplayer":case "dnplayer":return "ldplayer";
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
        foreach(var kind in new[]{"mumu","window"})if(!result.Any(x=>x.Game==kind))result.Add(new GameWindow{Game=kind});
        return result.OrderByDescending(q=>q.Exists).ThenBy(q=>q.Game).ThenBy(q=>q.Title).ThenBy(q=>q.Handle.ToInt64()).ToList();
    }
    public bool StillHere(){
        int pid;GetWindowThreadProcessId(Handle,out pid);
        return Handle!=IntPtr.Zero&&pid==Pid&&IsWindowVisible(Handle)&&!IsIconic(Handle);
    }
}

static class Preferences {
    static string FileName {get{return Path.Combine(Engine.Root,"config.json");}}
    public static Dictionary<string,object> Load(){
        if(!File.Exists(FileName))return new Dictionary<string,object>();
        return new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(FileName));
    }
    static string Read(Dictionary<string,object> cfg,string key){return cfg.ContainsKey(key)?Convert.ToString(cfg[key]):"";}
    public static string LastKind(){try{return Read(Load(),"type");}catch{return "";}}
    static string Stable(string path){
        return new string(path.Replace('/','\\').Select(ch=>ch>='A'&&ch<='Z'?char.ToLowerInvariant(ch):ch).ToArray());
    }
    static string MuRoot(string exe){
        if(string.IsNullOrWhiteSpace(exe))return "";
        var dir=Directory.GetParent(exe);
        while(dir!=null){
            if(File.Exists(Path.Combine(dir.FullName,@"nx_main\sdk\external_renderer_ipc.dll"))||
               File.Exists(Path.Combine(dir.FullName,@"nx_device\12.0\shell\sdk\external_renderer_ipc.dll")))return dir.FullName;
            dir=dir.Parent;
        }
        return "";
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
        var c=Load();string id=Fingerprint(win,c,several);
        if(c.Count==0)return false;
        c["auto_select_target"]=id!="";
        if(id!="")c["target_fingerprint"]=id;
        string tmp=FileName+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            File.WriteAllText(tmp,new JavaScriptSerializer().Serialize(c),new UTF8Encoding(false));
            File.Replace(tmp,FileName,null);
        }finally{if(File.Exists(tmp))File.Delete(tmp);}
        return id!="";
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

