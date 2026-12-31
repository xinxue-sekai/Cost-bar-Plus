using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using RulerPlus;
class ConnectionTests {
    static int fails=0;
    static void Check(bool ok,string label){Console.WriteLine((ok?"PASS ":"FAIL ")+label);if(!ok)fails++;}
    static Dictionary<string,object> Json(string path){return new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(path));}
    static void WriteJson(string path,Dictionary<string,object> cfg){File.WriteAllText(path,new JavaScriptSerializer().Serialize(cfg));}
    static string Value(Dictionary<string,object> cfg,string key){object v;if(cfg.TryGetValue(key,out v)&&v!=null)return Convert.ToString(v);return "";}
    static bool Flag(Dictionary<string,object> cfg,string key){object v;return cfg.TryGetValue(key,out v)&&v is bool&&(bool)v;}
    static ManualDraft Draft(string kind){
        return new ManualDraft{Kind=kind,Language="zh_CN",AutoSelect=false,Telemetry=false,RecordVideo=false,RecordCsv=false,Trace=false};
    }
    static string NewDir(string baseDir,string name){string p=Path.Combine(baseDir,name);Directory.CreateDirectory(p);return p;}
    [STAThread] static int Main(){
        Application.EnableVisualStyles();
        string baseDir=Path.Combine(Path.GetTempPath(),"acbr-connection-test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        try{
            // No config: defaults, replay config, atomic save, complete fields.
            string root=NewDir(baseDir,"replay");
            Engine.Root=root;
            var defaults=Preferences.LoadOrDefault();
            Check(Value(defaults,"language")=="zh_CN"&&!Flag(defaults,"telemetry_enabled")&&
                  !Flag(defaults,"debug_recording_enabled")&&Value(defaults,"frame_display_mode")=="0_to_n-1",
                  "missing config uses safe defaults");
            string video=Path.Combine(root,"clip.mkv");File.WriteAllText(video,"not a real video");
            var draft=Draft("replay");draft.ReplayPath=video;
            string err;var replay=ManualConnection.BuildConfig(draft,null,out err);
            Check(err==null&&replay!=null&&Value(replay,"type")=="replay"&&
                  Path.GetFullPath(Value(replay,"replay_video_path"))==video&&
                  Convert.ToDouble(replay["replay_fps"])==60.0&&!Flag(replay,"auto_select_target")&&
                  !Flag(replay,"telemetry_enabled")&&!Flag(replay,"debug_recording_enabled")&&
                  replay.ContainsKey("window_handle")&&replay.ContainsKey("replay_video_path")&&replay.ContainsKey("log_output_dir"),
                  "replay build writes complete default config");
            Preferences.SaveDictionary(replay);
            var loaded=Preferences.Load();
            Check(Value(loaded,"type")=="replay"&&Convert.ToDouble(loaded["replay_fps"])==60.0,"atomic save round-trips replay config");
            Check(Directory.GetFiles(root,".config.json.tmp*").Length==0,"atomic save leaves no temp files");
            var badFps=Draft("replay");badFps.ReplayPath=video;badFps.ReplayFps="abc";
            ManualConnection.BuildConfig(badFps,null,out err);Check(err!=null,"invalid replay fps rejected");
            badFps.ReplayFps="0";ManualConnection.BuildConfig(badFps,null,out err);Check(err!=null,"non-positive replay fps rejected");
            badFps.ReplayPath=Path.Combine(root,"missing.mkv");badFps.ReplayFps="";ManualConnection.BuildConfig(badFps,null,out err);Check(err!=null,"missing replay file rejected");

            // Corrupt config is never overwritten.
            string corruptRoot=NewDir(baseDir,"corrupt");Engine.Root=corruptRoot;
            string corruptPath=Path.Combine(corruptRoot,"config.json");File.WriteAllText(corruptPath,"{broken");
            bool threw=false;try{Preferences.Load();}catch{threw=true;}
            Check(threw,"corrupt config load fails");
            threw=false;try{Preferences.SaveDictionary(Preferences.Defaults());}catch{threw=true;}
            Check(threw&&File.ReadAllText(corruptPath)=="{broken","corrupt config is not overwritten");
            using(var badForm=new ManualConnection()){Check(File.ReadAllText(corruptPath)=="{broken","opening settings with corrupt config does not write");}

            // Existing fields/options are preserved.
            string preserveRoot=NewDir(baseDir,"preserve");Engine.Root=preserveRoot;
            var old=new Dictionary<string,object>{{"type","mumu"},{"install_path","D:\\MuMu"},{"device_id","127.0.0.1:16384"},
                {"active_calibration_profile","sample.json"},{"overlay_pos_x",12},{"overlay_scale",1.25},{"ui_scaler",0.9},
                {"log_output_dir","custom-log"},{"extra","保留设置"},{"telemetry_enabled",true},{"language","en_US"},
                {"debug_recording_video",true},{"debug_recording_csv",false},{"trace_logging_enabled",true}};
            WriteJson(Path.Combine(preserveRoot,"config.json"),old);
            string originalText=File.ReadAllText(Path.Combine(preserveRoot,"config.json"));
            using(var form=new ManualConnection()){form.Close();}
            Check(File.ReadAllText(Path.Combine(preserveRoot,"config.json"))==originalText,"cancel/close settings leaves config untouched");
            var prev=Preferences.Load();
            var keep=Draft("replay");keep.ReplayPath=video;keep.Language="en_US";keep.Telemetry=true;keep.RecordVideo=true;
            keep.RecordCsv=true;keep.Trace=true;keep.AutoSelect=true;
            var kept=ManualConnection.BuildConfig(keep,prev,out err);
            Check(err==null&&Value(kept,"extra")=="保留设置"&&Value(kept,"active_calibration_profile")=="sample.json"&&
                  Value(kept,"log_output_dir")=="custom-log"&&Convert.ToInt32(kept["overlay_pos_x"])==12&&
                  Math.Abs(Convert.ToDouble(kept["overlay_scale"])-1.25)<0.001&&Math.Abs(Convert.ToDouble(kept["ui_scaler"])-0.9)<0.001&&
                  Flag(kept,"telemetry_enabled")&&Value(kept,"language")=="en_US"&&Flag(kept,"trace_logging_enabled")&&
                  Flag(kept,"debug_recording_enabled")&&!Flag(kept,"auto_select_target"),
                  "manual build preserves existing values and unrelated fields");

            // MuMu layouts (nx_main, nx_device shell/sdk, shell/sdk) and validation.
            string mu=NewDir(baseDir,"mumu");
            string muDll=Path.Combine(mu,@"nx_device\12.0\shell\sdk\external_renderer_ipc.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(muDll));File.WriteAllText(muDll,"");
            string muExe=Path.Combine(mu,@"nx_device\12.0\shell\MuMuNxDevice.exe");File.WriteAllText(muExe,"");
            Check(TargetLocator.ResolveMuMuRoot(muExe)==mu&&TargetLocator.ResolveMuMuRoot(mu)==mu,"MuMu shell/sdk layout resolves install root");
            string mu2=NewDir(baseDir,"mumu2");string mu2Dll=Path.Combine(mu2,@"nx_main\sdk\external_renderer_ipc.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(mu2Dll));File.WriteAllText(mu2Dll,"");
            Check(TargetLocator.ResolveMuMuRoot(mu2)==mu2,"MuMu nx_main/sdk layout resolves install root");
            string mu3=NewDir(baseDir,"mumu3");string mu3Dll=Path.Combine(mu3,@"shell\sdk\external_renderer_ipc.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(mu3Dll));File.WriteAllText(mu3Dll,"");
            Check(TargetLocator.ResolveMuMuRoot(mu3)==mu3,"MuMu shell/sdk legacy layout resolves install root");
            Engine.Root=NewDir(baseDir,"mumu-config");
            var mumu=Draft("mumu");mumu.InstallPath=Path.Combine(mu,@"nx_device\12.0\shell");mumu.InstanceIndex="2";mumu.AutoSelect=true;
            var munuCfg=ManualConnection.BuildConfig(mumu,null,out err);
            Check(err==null&&Value(munuCfg,"type")=="mumu"&&Value(munuCfg,"install_path")==mu&&
                  Convert.ToInt32(munuCfg["instance_index"])==2&&Value(munuCfg,"target_fingerprint")=="mumu:"+Preferences.Stable(mu)+":2"&&
                  Flag(munuCfg,"auto_select_target")&&munuCfg.ContainsKey("window_handle")&&
                  Value(munuCfg,"window_title")==""&&Value(munuCfg,"replay_video_path")=="",
                  "manual MuMu build writes canonical fingerprint and clears other targets");
            mumu.InstallPath="";ManualConnection.BuildConfig(mumu,null,out err);Check(err!=null,"empty MuMu path rejected");
            mumu.InstallPath=Path.Combine(mu,"not-there");ManualConnection.BuildConfig(mumu,null,out err);Check(err!=null,"missing MuMu path rejected");
            mumu.InstallPath=mu;mumu.InstanceIndex="abc";ManualConnection.BuildConfig(mumu,null,out err);Check(err!=null,"invalid MuMu instance rejected");
            mumu.InstanceIndex="-1";ManualConnection.BuildConfig(mumu,null,out err);Check(err!=null,"negative MuMu instance rejected");

            // LDPlayer.
            string ld=NewDir(baseDir,"ldplayer");
            File.WriteAllText(Path.Combine(ld,"dnconsole.exe"),"");File.WriteAllText(Path.Combine(ld,"ldopengl64.dll"),"");
            Check(TargetLocator.ResolveLdPlayerRoot(ld)==ld,"LDPlayer install root resolves");
            var ldDraft=Draft("ldplayer");ldDraft.InstallPath=ld;ldDraft.InstanceIndex="1";ldDraft.AutoSelect=true;
            var ldCfg=ManualConnection.BuildConfig(ldDraft,null,out err);
            Check(err==null&&Value(ldCfg,"type")=="ldplayer"&&Value(ldCfg,"install_path")==ld&&
                  Convert.ToInt32(ldCfg["instance_index"])==1&&Value(ldCfg,"device_id")=="emulator-5556"&&
                  Value(ldCfg,"target_fingerprint")=="ldplayer:"+Preferences.Stable(ld)+":1",
                  "manual LDPlayer build derives default serial and fingerprint");
            ldDraft.InstallPath=Path.Combine(baseDir,"missing-ld");ManualConnection.BuildConfig(ldDraft,null,out err);Check(err!=null,"missing LDPlayer path rejected");
            ldDraft.InstallPath=ld;ldDraft.InstanceIndex="x";ManualConnection.BuildConfig(ldDraft,null,out err);Check(err!=null,"invalid LDPlayer instance rejected");

            // Generic ADB.
            var adb=Draft("adb");adb.DeviceId="127.0.0.1:16384";adb.AutoSelect=true;
            var adbCfg=ManualConnection.BuildConfig(adb,null,out err);
            Check(err==null&&Value(adbCfg,"type")=="adb"&&Value(adbCfg,"device_id")=="127.0.0.1:16384"&&
                  Value(adbCfg,"target_fingerprint")=="adb:127.0.0.1:16384"&&Value(adbCfg,"install_path")==""&&Value(adbCfg,"window_title")=="",
                  "manual ADB build writes serial and canonical fingerprint");
            adb.DeviceId="  ";ManualConnection.BuildConfig(adb,null,out err);Check(err!=null,"blank ADB serial rejected");
            adb.DeviceId="bad serial";ManualConnection.BuildConfig(adb,null,out err);Check(err!=null,"invalid ADB serial rejected");

            // PC window validation/fingerprint and full window config.
            var win=Draft("window");win.WindowTitle=" ";ManualConnection.BuildConfig(win,null,out err);Check(err!=null,"blank PC window title rejected");
            win.WindowTitle="不存在的窗口-"+Guid.NewGuid().ToString("N");ManualConnection.BuildConfig(win,null,out err);Check(err!=null,"unmatched PC window title rejected");
            var fakeWindow=new GameWindow{Handle=(IntPtr)456,Game="window",Title="明日方舟",Class="UnityWndClass",PathName=@"D:\Client\Arknights.exe"};
            string expectedWindowFp="window:"+Preferences.Stable(fakeWindow.PathName)+":明日方舟:UnityWndClass";
            Check(TargetLocator.WindowFingerprint(fakeWindow)==expectedWindowFp,"PC window fingerprint matches core format");
            string winRoot=NewDir(baseDir,"window-config");Engine.Root=winRoot;
            var windowTarget=new TargetConfigData{Type="window",WindowHandle=fakeWindow.Handle.ToInt64(),WindowTitle=fakeWindow.Title,
                WindowClass=fakeWindow.Class,Fingerprint=expectedWindowFp,Auto=true};
            var winCfg=Preferences.SaveTarget(new Dictionary<string,object>{{"extra","keep"},{"overlay_pos_x",7}},windowTarget);
            var winLoaded=Json(Path.Combine(winRoot,"config.json"));
            Check(Value(winLoaded,"type")=="window"&&Convert.ToInt64(winLoaded["window_handle"])==456&&
                  Value(winLoaded,"window_title")=="明日方舟"&&Value(winLoaded,"window_class")=="UnityWndClass"&&
                  Value(winLoaded,"target_fingerprint")==expectedWindowFp&&Flag(winLoaded,"auto_select_target")&&
                  Value(winLoaded,"extra")=="keep"&&Convert.ToInt32(winLoaded["overlay_pos_x"])==7&&
                  winLoaded.ContainsKey("install_path")&&Value(winLoaded,"install_path")=="",
                  "PC window auto target writes complete config and preserves fields");

            // Existing Preferences API for App and old callers.
            string legacyRoot=NewDir(baseDir,"legacy");Engine.Root=legacyRoot;
            var legacy=new Dictionary<string,object>{{"type","mumu"},{"auto_select_target",false},
                {"target_fingerprint","mumu:f:\\mumuplayer:0"},{"active_calibration_profile","sample.json"},
                {"telemetry_enabled",true},{"extra","保留设置"}};
            WriteJson(Path.Combine(legacyRoot,"config.json"),legacy);
            var memu=new GameWindow{Game="mumu",Handle=(IntPtr)123,PathName=@"F:\MuMuPlayer\nx_main\MuMuNxDevice.exe"};
            Check(Preferences.LastKind()=="mumu","LastKind preserved");
            Check(Preferences.Select(memu,false)&&Value(Preferences.Load(),"target_fingerprint")=="mumu:f:\\mumuplayer:0","legacy MuMu selection reuse preserved");
            Check(!Preferences.Select(memu,true)&&!Flag(Preferences.Load(),"auto_select_target"),"ambiguous legacy selection disables auto");
            Check(!Preferences.Select(null,false),"legacy manual marker returns false");
            var afterLegacy=Preferences.Load();
            Check(Value(afterLegacy,"extra")=="保留设置"&&Value(afterLegacy,"active_calibration_profile")=="sample.json"&&Flag(afterLegacy,"telemetry_enabled"),
                  "legacy selection preserves unrelated fields");
            Check(typeof(Picker).GetField("Auto")!=null&&typeof(Picker).GetField("History")!=null,"Picker exposes Auto and History for App");

            var rows=TargetLocator.ParseLdRows("0,name,top,1,0,1234,4321,0,0\n1,name2,top,1,0,5678,8765,0,0");
            Check(rows.Count==2&&rows[1].Index==1&&rows[1].PlayerPid==5678&&rows[1].VboxPid==8765,"LDPlayer list2 parsing");
        }finally{
            try{Directory.Delete(baseDir,true);}catch{}
        }
        Console.WriteLine("failures="+fails);
        return fails;
    }
}
