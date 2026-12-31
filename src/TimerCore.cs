using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace RulerPlus {
// Injectable boundary to the native timer core (ruler_timer.dll). Tests can
// assign Engine.Core before Launch to replace the native library with a fake.
internal interface ITimerCore {
    int Start(byte[] error,int cap);
    int Stop();
    int Poll(byte req,int[] header,byte[] pixels,int cap);
    int Status(byte[] buf,int cap);
    int Command(byte[] json,int len);
}
// Default implementation: loads ruler_timer.dll only from the main program
// directory (never the current working directory) and binds Cdecl exports.
internal sealed class NativeTimerCore : ITimerCore {
    const uint SearchDllLoadDir=0x00000100;
    const uint SearchSystem32=0x00000800;
    [DllImport("kernel32.dll",EntryPoint="LoadLibraryExW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern IntPtr LoadLibraryExW(string path,IntPtr file,uint flags);
    [DllImport("kernel32.dll",EntryPoint="GetProcAddress",CharSet=CharSet.Ansi,ExactSpelling=true,SetLastError=true)]
    static extern IntPtr GetProcAddress(IntPtr module,string name);
    [DllImport("kernel32.dll",EntryPoint="FreeLibrary",ExactSpelling=true,SetLastError=true)]
    static extern bool FreeLibrary(IntPtr module);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int StartFn([In,Out] byte[] error,int cap);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int StopFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int PollFn(byte req,[In,Out] int[] header,[In,Out] byte[] pixels,int cap);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int StatusFn([In,Out] byte[] buf,int cap);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int CommandFn([In] byte[] json,int len);
    readonly IntPtr module;
    readonly StartFn start;
    readonly StopFn stop;
    readonly PollFn poll;
    readonly StatusFn status;
    readonly CommandFn command;
    internal NativeTimerCore(){
        string path=System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"ruler_timer.dll");
        if(!System.IO.File.Exists(path))throw new InvalidOperationException("未找到计时核心 ruler_timer.dll");
        module=LoadLibraryExW(System.IO.Path.GetFullPath(path),IntPtr.Zero,SearchDllLoadDir|SearchSystem32);
        if(module==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error(),"无法加载计时核心 ruler_timer.dll");
        IntPtr pStart=GetProcAddress(module,"ruler_start");
        IntPtr pStop=GetProcAddress(module,"ruler_stop");
        IntPtr pPoll=GetProcAddress(module,"ruler_poll");
        IntPtr pStatus=GetProcAddress(module,"ruler_status");
        IntPtr pCommand=GetProcAddress(module,"ruler_command");
        if(pStart==IntPtr.Zero||pStop==IntPtr.Zero||pPoll==IntPtr.Zero||pStatus==IntPtr.Zero||pCommand==IntPtr.Zero){
            FreeLibrary(module);module=IntPtr.Zero;
            throw new EntryPointNotFoundException("计时核心缺少导出函数");
        }
        start=(StartFn)Marshal.GetDelegateForFunctionPointer(pStart,typeof(StartFn));
        stop=(StopFn)Marshal.GetDelegateForFunctionPointer(pStop,typeof(StopFn));
        poll=(PollFn)Marshal.GetDelegateForFunctionPointer(pPoll,typeof(PollFn));
        status=(StatusFn)Marshal.GetDelegateForFunctionPointer(pStatus,typeof(StatusFn));
        command=(CommandFn)Marshal.GetDelegateForFunctionPointer(pCommand,typeof(CommandFn));
    }
    public int Start(byte[] error,int cap){return start(error,cap);}
    public int Stop(){return stop();}
    public int Poll(byte req,int[] header,byte[] pixels,int cap){return poll(req,header,pixels,cap);}
    public int Status(byte[] buf,int cap){return status(buf,cap);}
    public int Command(byte[] json,int len){return command(json,len);}
}
internal sealed class TimerProfile {
    public string filename="";
    public string basename="";
    public bool active;
    public TimerProfile(){}
    internal TimerProfile(string filename,string basename,bool active){this.filename=filename;this.basename=basename;this.active=active;}
}
// Immutable snapshot published by the timer worker and read by the UI thread.
internal sealed class TimerView {
    public string mode="";
    public string message="";
    public string time="";
    public string frame="";
    public string total="";
    public string displayMode="";
    public string resetKind="";
    public int? lap;
    public bool undo;
    public bool blocked;
    public int cycle;
    public int scale;
    public float progress;
    public uint resetPulse;
    public TimerProfile[] profiles=new TimerProfile[0];
    internal static readonly TimerView Empty=new TimerView{
        mode="",message="",time="00:00:00",frame="--",total="/--",displayMode="0_to_n-1",resetKind="Manual",
        lap=null,undo=false,blocked=false,cycle=0,scale=100,progress=0f,resetPulse=0,
        profiles=new TimerProfile[0]
    };
    internal static TimerView FromStatus(TimerStatusDto dto){
        TimerProfileDto[] src=dto.profiles==null?new TimerProfileDto[0]:dto.profiles;
        var profiles=new TimerProfile[src.Length];
        for(int i=0;i<src.Length;i++){
            TimerProfileDto p=src[i];
            profiles[i]=p==null?new TimerProfile():new TimerProfile(p.filename??"",p.basename??"",p.active);
        }
        return new TimerView{
            mode=dto.mode??"",message=dto.message??"",time=dto.time??"",frame=dto.frame??"--",total=dto.total??"/--",
            displayMode=dto.displayMode??"",resetKind=dto.resetKind??"",lap=dto.lap,undo=dto.undo,
            blocked=dto.blocked,cycle=dto.cycle,scale=dto.scale,progress=dto.progress,
            resetPulse=dto.resetPulse,profiles=profiles
        };
    }
}
// Wire shape of ruler_status: UTF-8 JSON with these exact keys.
internal sealed class TimerStatusDto {
    public string mode;
    public string message;
    public string time;
    public string frame;
    public string total;
    public string displayMode;
    public string resetKind;
    public int? lap;
    public bool undo;
    public bool blocked;
    public int cycle;
    public int scale;
    public float progress;
    public uint resetPulse;
    public TimerProfileDto[] profiles;
}
internal sealed class TimerProfileDto {
    public string filename;
    public string basename;
    public bool active;
}
internal sealed class TimerStatusParser {
    readonly JavaScriptSerializer serializer=new JavaScriptSerializer{MaxJsonLength=65536};
    internal TimerView Parse(byte[] buf,int len){
        if(buf==null||len<=0||len>buf.Length)return null;
        string text=Encoding.UTF8.GetString(buf,0,len);
        TimerStatusDto dto=serializer.Deserialize<TimerStatusDto>(text);
        return dto==null?null:TimerView.FromStatus(dto);
    }
}
// Builds {"type":..., ...key/value pairs} UTF-8 bytes for ruler_command.
internal static class TimerCommands {
    static readonly object Gate=new object();
    static readonly JavaScriptSerializer Serializer=new JavaScriptSerializer{MaxJsonLength=16384};
    const int MaxBytes=16384;
    internal static byte[] Build(string type,object[] pairs,out string error){
        error=null;
        if(string.IsNullOrEmpty(type)||type.Trim().Length==0){error="缺少命令类型";return null;}
        object[] list=pairs??new object[0];
        if((list.Length&1)!=0){error="命令参数必须为键值对";return null;}
        var values=new Dictionary<string,object>();
        values["type"]=type;
        for(int i=0;i<list.Length;i+=2){
            string key=list[i] as string;
            if(string.IsNullOrEmpty(key)||values.ContainsKey(key)){error="命令参数名无效或重复";return null;}
            object value=list[i+1];
            if(!Supported(value)){error="不支持的命令参数值: "+key;return null;}
            values[key]=value;
        }
        string json;
        lock(Gate){json=Serializer.Serialize(values);}
        byte[] bytes=Encoding.UTF8.GetBytes(json);
        if(bytes.Length>MaxBytes){error="命令内容过大";return null;}
        return bytes;
    }
    static bool Supported(object value){
        if(value==null)return true;
        if(value is string||value is bool)return true;
        if(value is sbyte||value is byte||value is short||value is ushort||value is int||value is uint||value is long||value is ulong)return true;
        if(value is float){float f=(float)value;return !float.IsNaN(f)&&!float.IsInfinity(f);}
        if(value is double){double d=(double)value;return !double.IsNaN(d)&&!double.IsInfinity(d);}
        if(value is decimal)return true;
        return false;
    }
}
internal sealed class TimerCommandItem {
    public byte[] Json;
}
internal static class TimerText {
    internal static string Nul(byte[] buf){
        if(buf==null)return "";
        int n=Array.IndexOf(buf,(byte)0);
        if(n<0)n=buf.Length;
        return Encoding.UTF8.GetString(buf,0,n).Trim();
    }
    internal static string Clamp(string text,int max){
        if(string.IsNullOrEmpty(text))return "";
        if(text.Length<=max)return text;
        int n=max;
        if(n>0&&char.IsHighSurrogate(text[n-1]))n--;
        return text.Substring(0,n);
    }
}
}
