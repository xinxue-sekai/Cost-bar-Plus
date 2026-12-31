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
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        string temp=null;string p=null;
        try{
            Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
            Typeface.Init();
            Must(Style.F(14).FontFamily.Name=="Ruler Rounded SC" && Style.F(14,true).Bold,"Regular and bold Chinese faces");
            Must(Typeface.Get(24,false,true).FontFamily.Name=="RulerDigits","Tabular digit face");
            var baseM=Dashboard.MeasureDashboard(1040,700,1f);
            Must(baseM.Font["body"]>=16f&&baseM.Font["body"]<19f,"Baseline table font enlarged");
            Must(baseM.Box["footer"].Bottom<=700f&&baseM.Box["list"].Bottom<=baseM.Box["row1_0"].Top&&baseM.Box["launch"].Bottom<=baseM.Box["footer"].Top,"Baseline lays out without overlap or clipped footer");
            var fullM=Dashboard.MeasureDashboard(1920,1000,1f);
            Must(fullM.Font["body"]>=20f&&fullM.Font["body"]<=28f,"Maximized table body 20-28px");
            Must(fullM.Font["btn"]>=18f&&fullM.Font["btn"]<=24f,"Maximized buttons 18-24px");
            float sideRatio=fullM.Box["side"].Width/(float)(fullM.Box["side"].Width+fullM.Box["list"].Width);
            Must(sideRatio>=0.24f&&sideRatio<=0.31f,"Maximized preview side panel is 25-30% of content width");
            Must(Math.Abs(fullM.Box["sideMap"].Width/(float)fullM.Box["sideMap"].Height-16f/9f)<0.06f,"Preview keeps image aspect ratio");
            Must(fullM.Box["sideText"].Top-fullM.Box["sideMap"].Bottom<=14f&&fullM.Box["freeze"].Top-fullM.Box["sideText"].Bottom<=16f&&fullM.Box["side"].Bottom-fullM.Box["freeze"].Bottom>10f,"Preview text and buttons hug the map, not the panel bottom");
            Must(fullM.ColumnMinSum<=fullM.Box["list"].Width,"Table columns can fill the wide table");
            var dpiM=Dashboard.MeasureDashboard(2880,1500,1.5f);
            Must(Math.Abs(dpiM.Font["body"]-1.5f*fullM.Font["body"])<0.05f,"DPI scale applied once to fonts");
            Must(Math.Abs(dpiM.Box["list"].Width-fullM.Box["list"].Width)<1f,"DPI keeps the same logical layout");
            var smallM=Dashboard.MeasureDashboard(1366,690,1f);
            Must(smallM.Box["footer"].Bottom<=690f&&smallM.Box["exit"].Bottom<=smallM.Box["footer"].Top&&smallM.Box["list"].Bottom<=smallM.Box["row1_0"].Top,"Small window keeps footer and bottom rows visible");
            var cfg=new Dictionary<string,object>{{"type","mumu"},{"auto_select_target",false},{"target_fingerprint","mumu:f:\\mumuplayer:0"},{"active_calibration_profile","sample.json"},{"telemetry_enabled",true},{"extra","保留设置"}};
            temp=Path.Combine(Environment.CurrentDirectory,"ui-test-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);Engine.Root=temp;
            p=Path.Combine(temp,"config.json");var serializer=new JavaScriptSerializer();
            string original=serializer.Serialize(cfg);File.WriteAllText(p,original);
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
            return 0;
        }catch(Exception ex){Console.WriteLine(ex);return 1;}
        finally{if(p!=null&&File.Exists(p))try{File.Delete(p);}catch{}if(temp!=null&&Directory.Exists(temp))try{Directory.Delete(temp);}catch{}}
    }
}
