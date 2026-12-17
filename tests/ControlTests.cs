using System;
using System.Threading;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using System.IO;
using System.Linq;
using RulerPlus;
class ControlTests {
 static T Field<T>(object ob,string name){return (T)ob.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic).GetValue(ob);}
 static void Must(bool ok,string msg){if(!ok)throw new Exception("FAIL "+msg);Console.WriteLine("PASS "+msg);}
 static void Pump(int ms){long start=Engine.Now;while(Engine.Now-start<ms){Application.DoEvents();Thread.Sleep(10);}}
 static Button Button(Form f,string caption){return f.Controls.OfType<Button>().Single(b=>b.Text==caption);}
 [STAThread] static int Main(){
   Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Typeface.Init();
   string root=Engine.Root;string temp=Path.Combine(root,"controls-test-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(temp);
   Engine.Root=temp;
   try{
    using(Program.Reopen=new EventWaitHandle(false,EventResetMode.AutoReset))
    using(var f=new Dashboard(false,true,false)){
      f.StartPosition=FormStartPosition.Manual;f.Location=new Point(-18000,-18000);
      f.Show();Pump(200);
      var en=Field<Engine>(f,"engine");
      Must(!Engine.Saved&&!en.Recording,"opt-in default");
      en.Active=en.Online=true;en.Generation=1;
      Must(Field<Button>(f,"freeze").Enabled&&Field<RunFile>(f,"run").events.Count==0,"calibration available before recording any placement");
      var pix=new Pixels();
      using(var map=new System.Drawing.Bitmap(960,540)){pix.Copy(map);}
      var photo=new MapFrame(pix,true).Encode();
      en.Snapshots.Enqueue(new Engine.Snapshot{Aspect=16.0/9,Photo=photo,Gen=1});
      using(var press=new System.Windows.Forms.Timer{Interval=50}){
        press.Tick+=delegate{
            var dlg=Application.OpenForms.OfType<GridBox>().FirstOrDefault();
            if(dlg==null)return;
            press.Stop();var mv=Field<MapView>(dlg,"map");
            mv.Pick(.2,.18);mv.Pick(.78,.18);mv.Pick(.88,.84);mv.Pick(.1,.84);
            Field<Button>(dlg,"done").PerformClick();
        };
        press.Start();Pump(500);
      }
      Must(!en.Recording&&Field<FieldGrid>(f,"earlyGrid")!=null&&!Directory.GetFiles(temp,"*.json",SearchOption.AllDirectories).Any(),"paused capture creates no event or empty history file");
      Button(f,"开启记录").PerformClick();Pump(50);
      Must(en.Recording&&Engine.Saved,"dashboard enables and remembers");
      en.Active=true;en.Online=true;en.Generation=1;
      var clk=Clock.Manual(100);clk.Seen=Engine.Now;clk.Width=1280;clk.Height=720;en.Latest=clk;
      var item=Entry.Make(clk,"deploy","测试","增强","test",false);
      item.placement=new Placement{direction="right",x=.65,y=.44};
      Action<int> add=epoch=>en.Messages.Enqueue(new Engine.Notice{Kind="add",Generation=1,Epoch=epoch,Value=item.Clone()});
      add(en.Epoch);Pump(230);
      var folder=Path.Combine(temp,"增强记录");string file=Directory.GetFiles(folder,"*.json").Single();var before=File.ReadAllBytes(file);
      Must(RunFile.Load(file).events.Count==1,"enabled event saved once");
      var grid=Field<DataGridView>(f,"list");
      Must(RunFile.Load(file).grid.paused&&RunFile.Load(file).mapPhoto==photo,"first event inherits pause calibration");
      Must(grid.Rows[0].Cells[4].Value.ToString().Contains("行")&&grid.Rows[0].Cells[5].Value.ToString().Contains("右"),"ledger shows position and facing");
      var timeline=Field<RunFile>(f,"reference");timeline.Add(item.Clone());
      clk.Seen=Engine.Now;Pump(220);
      Must(Field<Label>(f,"nextPlace").Text.Contains("右")&&Field<Label>(Field<Mini>(f,"mini"),"info").Text.Contains("44%"),"Next Step and mini share the same location");
      var check=Field<CheckBox>(f,"keep");check.Checked=false;Must(!en.KeepMap,"no-photo mode");check.Checked=true;
      using(var d=new EditBox(item,null)){
        d.StartPosition=FormStartPosition.Manual;d.Location=new Point(-17000,-17000);d.Show();
        var pos=Field<Placement>(d,"pos");Field<MapView>(d,"map").Pick(.25,.632);Field<ComboBox>(d,"dir").SelectedIndex=1;
        Must(pos.y==.632&&item.placement.y==.44,"unconfirmed edit leaves source untouched");
        ((Button)d.AcceptButton).PerformClick();Pump(50);
        Must(item.placement.direction=="none"&&item.placement.x==.25,"map correction and optional orientation");
      }
      using(var d=new EditBox(item,null)){
        d.StartPosition=FormStartPosition.Manual;d.Location=new Point(-17000,-17000);d.Show();
        Field<ComboBox>(d,"kind").SelectedIndex=1;
        Must(!Field<Panel>(d,"layout").Visible&&((Button)d.AcceptButton).Bottom<=d.ClientSize.Height,"non-deployment editor contracts");
        ((Button)d.AcceptButton).PerformClick();Pump(30);
        Must(item.placement==null&&item.action=="skill","converting to skill removes location");
      }
      using(var d=new GridBox(new Placement{x=.5,y=.5},null)){
        var mv=Field<MapView>(d,"map");mv.Pick(.2,.2);mv.Pick(.8,.2);mv.Pick(.9,.8);mv.Pick(.1,.8);
        Must(d.Result.Valid()&&Field<Button>(d,"done").Enabled,"four corner grid wizard");
      }
      int old=en.Epoch;Button(f,"停止记录").PerformClick();add(old);add(en.Epoch);Pump(270);
      Must(!Engine.Saved&&!en.Recording&&en.Active&&en.Online&&en.Latest.Elapsed==100&&File.ReadAllBytes(file).SequenceEqual(before),"stop leaves clock on and rejects delayed events");
      en.Active=false;en.Online=false;
      Button(f,"开启记录").PerformClick();add(old);Pump(250);
      Must(File.ReadAllBytes(file).SequenceEqual(before),"stale event still ignored after restart");
      f.WindowState=FormWindowState.Minimized;Pump(80);
      Must(en.Recording,"minimize keeps recording");
      f.WindowState=FormWindowState.Normal;f.Close();Pump(70);
      Must(!f.IsDisposed&&!f.Visible&&!Engine.Saved&&!en.Recording,"X stops and hides without disposal");
      en.ShowRequested=1;Pump(280);
      Must(f.Visible&&!en.Recording&&Field<DataGridView>(f,"list").Rows.Count==1,"HUD restore retains history without starting");
      f.Close();Program.Reopen.Set();Pump(260);
      Must(f.Visible&&!en.Recording,"second launch restores");
      f.Close();Field<ToolStripMenuItem>(f,"trayToggle").PerformClick();
      Must(!f.Visible&&en.Recording,"tray enable without window");
      Field<NotifyIcon>(f,"tray").ContextMenuStrip.Items[0].PerformClick();Pump(260);
      Must(f.Visible&&en.Recording,"tray opens current window");
      Field<ToolStripMenuItem>(f,"trayToggle").PerformClick();Must(!en.Recording&&!Engine.Saved,"tray stop");
      en.Generation=2;en.Active=true;en.Online=true;Pump(260);
      Must(Field<FieldGrid>(f,"earlyGrid")==null,"stale calibration not applied to another battle");
      Button(f,"开启记录").PerformClick();
      // Disable notifications for the simulated battles.
      Field<NotifyIcon>(f,"tray").Visible=false;
      int total=1;
      foreach(string reason in new[]{"win","loss","restart","quit"}){
          int gen=++en.Generation;
          en.Messages.Enqueue(new Engine.Notice{Kind="start",Generation=gen,Epoch=en.Epoch});
          if(reason!="quit")en.Messages.Enqueue(new Engine.Notice{Kind="add",Generation=gen,Epoch=en.Epoch,Value=item.Clone()});
          var end=new Engine.Notice{Kind="finish",Result=reason,Frames=700,Generation=gen,Epoch=en.Epoch};
          en.Messages.Enqueue(end);en.Messages.Enqueue(end);
          Pump(240);
          string saved=Field<string>(f,"lastSaved");var loaded=RunFile.Load(saved);
          Must(loaded.result==reason&&loaded.ended_at!=null&&loaded.end_frames==700&&
               loaded.events.Count==(reason=="quit"?0:1)&&Path.GetFileName(saved).EndsWith("_"+BattleWatch.Caption(reason)+".json")&&
               Directory.GetFiles(folder,"*.json").Length==++total&&Field<Button>(f,"locate").Enabled,
               "single finalized file, duplicate notice ignored: "+reason);
          Must(loaded.Reference().result==null,"reference omits battle result");
      }
      int oldGen=en.Generation;
      en.Messages.Enqueue(new Engine.Notice{Kind="add",Generation=++en.Generation,Epoch=en.Epoch,Value=item.Clone()});
      en.Messages.Enqueue(new Engine.Notice{Kind="finish",Result="loss",Generation=oldGen,Epoch=en.Epoch});
      en.Messages.Enqueue(new Engine.Notice{Kind="finish",Result="restart",Generation=en.Generation,Epoch=en.Epoch});
      Button(f,"停止记录").PerformClick();
      Must(RunFile.Load(Field<string>(f,"lastSaved")).result=="restart"&&
           Directory.GetFiles(folder,"*.json").Length==total+1,"flush accepted events before stopping, reject stale finish");
      Button(f,"退出费用尺").PerformClick();Pump(60);
      Must(f.IsDisposed&&en.Quit,"explicit exit shuts down");
    }
    return 0;
   }catch(Exception ex){Console.WriteLine(ex);return 1;}
   finally{Engine.Root=root;if(Path.GetFullPath(temp).StartsWith(Path.Combine(root,"controls-test-")))Directory.Delete(temp,true);}
 }
}
