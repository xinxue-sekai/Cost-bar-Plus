using System;
using System.Drawing;
using System.Windows.Forms;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Collections.Generic;
using RulerPlus;
class UITests {
    static void Must(bool result,string label){
        if(!result)throw new Exception("FAIL "+label);Console.WriteLine("PASS "+label);
    }
    [STAThread] static int Main(){
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        Typeface.Init();
        Must(Style.F(14).FontFamily.Name=="Ruler Rounded SC" && Style.F(14,true).Bold,"Regular and bold Chinese faces");
        Must(Typeface.Get(24,false,true).FontFamily.Name=="RulerDigits","Tabular digit face");
        var cfg=new Dictionary<string,object>{{"type","mumu"},{"auto_select_target",false},{"target_fingerprint","mumu:f:\\mumuplayer:0"},{"active_calibration_profile","sample.json"},{"telemetry_enabled",true},{"extra","保留设置"}};
        string temp=Path.Combine(Environment.CurrentDirectory,"ui-test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);Engine.Root=temp;
        string p=Path.Combine(temp,"config.json");var serializer=new JavaScriptSerializer();
        string original=serializer.Serialize(cfg);File.WriteAllText(p,original);
        try{
            using(var menu=new Picker()){
                menu.StartPosition=FormStartPosition.Manual;menu.Location=new Point(-14000,-14000);
                menu.Show();Application.DoEvents();
                var rows=menu.Controls.OfType<Panel>().SelectMany(item=>item.Controls.OfType<WindowCard>()).ToList();
                Must(rows.Any(i=>i.W.Game=="mumu")&&rows.Any(i=>i.W.Game=="window"),"Both target families listed");
                var card=rows.First(i=>i.W.Game=="window");
                card.PerformClick();Application.DoEvents();
                Must(menu.Current.Game=="window","Select PC");
                if(!card.W.Exists)Must(!menu.Controls.OfType<Button>().First(x=>x.Text=="开始识别").Enabled,"Missing game not startable");
                menu.Controls.OfType<Button>().First(b=>b.Text=="重新查找"||b.Text=="已刷新").PerformClick();
                Must(menu.Current.Game=="window","Refresh preserves selection");
                menu.Controls.OfType<Button>().First(b=>b.Text=="查看历史记录").PerformClick();
                Must(menu.History&&original==File.ReadAllText(p),"History does not write the game configuration");menu.Close();
            }
            var m=new GameWindow{Game="mumu",Handle=(IntPtr)123,PathName=@"F:\MuMuPlayer\nx_main\MuMuNxDevice.exe"};
            Must(Preferences.Select(m,false)&&Convert.ToString(Preferences.Load()["target_fingerprint"])==Convert.ToString(cfg["target_fingerprint"]),"Reuse saved MuMu device");
            var win=new GameWindow{Game="window",Handle=(IntPtr)456,Title="明日方舟",Class="UnityWndClass",PathName=@"D:\Client\Arknights.exe"};
            Must(Preferences.Select(win,false)&&Convert.ToString(Preferences.Load()["target_fingerprint"])==@"window:d:\client\arknights.exe:明日方舟:UnityWndClass","PC target ID");
            Must(!Preferences.Select(m,true)&&!(bool)Preferences.Load()["auto_select_target"],"Multi-instance selection needs explicit device");
            Must(!Preferences.Select(null,false),"Manual selection");
            var after=Preferences.Load();
            Must((string)after["extra"]=="保留设置" &&(string)after["active_calibration_profile"]=="sample.json" && (bool)after["telemetry_enabled"],"Configuration roundtrip preserves unrelated fields");
            using(var a=new Form())using(var b=new Form())using(var thumb=new Preview()){
                a.StartPosition=b.StartPosition=FormStartPosition.Manual;a.Location=new Point(-20000,-20000);b.Location=new Point(-17000,-17000);a.Show();b.Show();
                bool live=thumb.Attach(a.Handle,b.Handle,new Rectangle(10,10,180,112));
                Console.WriteLine(live?"PASS DWM preview from local test window":"DWM unavailable, check fallback");a.Close();b.Close();
            }
        }finally{if(File.Exists(p))File.Delete(p);Directory.Delete(temp);}
        return 0;
    }
}
