using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using RulerPlus;

class ResultVisionTests {
    static int fails;
    static Rec rec;
    static void Check(bool pass,string what){
        if(!pass)fails++;
        Console.WriteLine((pass?"PASS ":"FAIL ")+what);
    }
    static void Text(Graphics g,string s,int x,int y,int size,Color color){
        using(var font=new Font("Microsoft YaHei",size,FontStyle.Bold,GraphicsUnit.Pixel))
        using(var brush=new SolidBrush(color))
        using(var fmt=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center})
            g.DrawString(s,font,brush,x,y,fmt);
    }
    static Pixels Frame(Action<Graphics> draw,double scale){
        var p=new Pixels();
        using(var b=new Bitmap((int)(1280*scale),(int)(720*scale)))
        using(var g=Graphics.FromImage(b)){
            g.ScaleTransform((float)scale,(float)scale);g.Clear(Color.FromArgb(26,30,43));
            g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
            draw(g);
            p.Copy(b);
        }
        return p;
    }
    static string Menu(Pixels p,double scale,int x,int y){
        return ResultVision.Menu(p,rec,new PointF((float)(x*scale),(float)(y*scale)));
    }
    static void Sim(double scale){
        foreach(string title in new[]{"作战完成","任务完成","行动成功","作战失败","任务失败","行动失败","MISSION FAILED","MISSION ACCOMPLISHED","MISSION\nFAILED","MISSION\nACCOMPLISHED","作战开始","任务列表","PAUSE","MISSION","FAILED"}){
            var p=Frame(g=>{
                var color=title=="作战失败"?Color.IndianRed:Color.White;
                string[] rows=title.Split('\n');
                for(int i=0;i<rows.Length;i++)Text(g,rows[i],640,rows.Length==1?360:332+i*55,rows.Length>1?37:52,color);
            },scale);
            var outcome=ResultVision.Read(p,rec);
            var expect=title.Contains("失败")||title.Contains("MISSION")&&title.Contains("FAILED")?"loss":
                title.Contains("完成")||title.Contains("成功")||title.Contains("ACCOMPLISHED")?"win":null;
            Check(outcome==expect,scale+" "+title.Replace("\n","/")+" = "+outcome);
        }
        foreach(var row in new[]{"重新开始","再次挑战","放弃行动","退出作战","退出","确认","确定","取消","返回","继续作战","退出作战会损失理智"}){
            string expect=row.Contains("挑战")||row=="重新开始"?"restart":row=="退出"||row=="放弃行动"||row=="退出作战"?"quit":
                row=="确认"||row=="确定"?"yes":row.Contains("理智")?null:"cancel";
            bool dark=row=="退出"||row=="返回";
            var p=Frame(g=>{
                g.FillRectangle(dark?Brushes.White:Brushes.SteelBlue,710,420,320,75);
                Text(g,row,870,455,29,dark?Color.Black:Color.White);
                Text(g,"放弃行动",440,455,29,Color.White);
            },scale);
            string got=Menu(p,scale,874,460);
            Check(got==expect&&Menu(p,scale,700,397)==null,scale+" menu "+row+" = "+got);
        }
        foreach(string prompt in new[]{"是否确认重新开始","是否放弃本次行动","是否使用道具"}){
            var p=Frame(g=>{
                g.FillRectangle(Brushes.White,320,200,640,235);
                Text(g,prompt,640,320,31,Color.Black);
                g.FillRectangle(Brushes.Firebrick,320,435,320,76);
                g.FillRectangle(Brushes.DeepSkyBlue,640,435,320,76);
                Text(g,"×",480,474,34,Color.White);
                Text(g,"√",800,474,34,Color.White);
            },scale);
            string expect=prompt.Contains("重新")?"restart":prompt.Contains("放弃")?"quit":"yes";
            string got=Menu(p,scale,800,475);
            Check(got==expect&&Menu(p,scale,480,475)=="cancel"&&Menu(p,scale,645,357)==null,scale+" icon dialog "+prompt+" = "+got);
        }
    }
    public static int Main(string[] args){
        rec=new Rec(args[0]);
        Sim(1);Sim(2.0/3);
        if(args.Length>1){
            var p=new Pixels();int count=0,positive=0,wrong=0;long elapsed=0;var watch=new Stopwatch();
            foreach(string file in Directory.GetFiles(args[1],"end_*.png").OrderBy(s=>s)){
                int i=int.Parse(Path.GetFileNameWithoutExtension(file).Substring(4));
                if(args.Length>2&&i<324)continue;
                using(var bmp=new Bitmap(file)){p.Copy(bmp);}
                watch.Restart();
                string result=ResultVision.Read(p,rec);
                watch.Stop();elapsed+=watch.ElapsedMilliseconds;
                count++;
                if(result!=null){
                    if(i<327||result!="win")wrong++;else positive++;
                    Console.WriteLine("Recognized "+i+" "+result);
                }
            }
            Check(positive==2&&wrong==0,"historical banner crops. Samples="+count+" detected="+positive+" false="+wrong+" analysisMs="+elapsed);
        }
        Console.WriteLine("failures="+fails);return fails;
    }
}
