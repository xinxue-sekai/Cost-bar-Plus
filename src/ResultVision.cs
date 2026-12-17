using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text.RegularExpressions;

namespace RulerPlus {
// Read only short, aligned runs of glyphs. The end banner slides in from
// the left, so its English and Chinese lines cannot use fixed x offsets.
internal static class ResultVision {
    sealed class Line {
        public Rectangle Box;
        public int Count,Area;
        public double Scale;
        public Line(Rectangle box,int area){Box=box;Count=1;Area=area;Scale=box.Height;}
    }
    static int R(double n){return (int)Math.Round(n);}
    static bool Usable(Pixels p,Rec rec){
        return rec!=null&&p!=null&&p.W>=240&&p.H>=130&&p.W<=2560&&p.H<=1440&&
            p.Stride>=p.W*4&&p.Data!=null&&(long)p.Stride*p.H<=p.Data.Length;
    }
    static Rectangle Clip(Pixels p,int x,int y,int w,int h){
        return Rectangle.Intersect(new Rectangle(0,0,p.W,p.H),new Rectangle(x,y,w,h));
    }
    // Flood fill is limited to the selected area and discards the mask
    // immediately. No screenshot, OCR string or click is persisted.
    static List<Line> Lines(Pixels p,Rectangle region,bool dark,int minH,int maxH,bool allowRed=true){
        int stride=region.Width+2;
        var mask=new byte[stride*(region.Height+2)];
        var data=p.Data;
        for(int y=0;y<region.Height;y++){
            int j=(region.Top+y)*p.Stride+region.Left*4,m=(y+1)*stride+1;
            for(int x=0;x<region.Width;x++,j+=4,m++){
                int b=data[j],g=data[j+1],r=data[j+2];
                if(dark?(r<86&&g<86&&b<86):((r>=171&&g>=171&&b>=171)||(allowRed&&r>=158&&g*2<r&&b*2<r)))mask[m]=1;
            }
        }
        var parts=new List<Line>();
        var stack=new int[1024];
        int[] steps={-1,1,-stride,stride,-stride-1,-stride+1,stride-1,stride+1};
        for(int i=stride;i<mask.Length-stride;i++){
            if(mask[i]==0)continue;
            int top=i/stride,left=i%stride,right=left,bottom=top,count=0,n=1;
            stack[0]=i;mask[i]=0;
            while(n>0){
                int pos=stack[--n],y=pos/stride,x=pos-y*stride;
                if(y>bottom)bottom=y;if(x<left)left=x;if(x>right)right=x;count++;
                for(int k=0;k<8;k++){
                    int t=pos+steps[k];if(mask[t]==0)continue;
                    mask[t]=0;
                    if(n>=stack.Length)Array.Resize(ref stack,n*2);
                    stack[n++]=t;
                }
            }
            int width=right-left+1,height=bottom-top+1;
            if(height<minH||height>maxH||width>height*12||count<height*1.1||count*24<width*height)continue;
            parts.Add(new Line(new Rectangle(left-1+region.X,top-1+region.Y,width,height),count));
        }
        parts.Sort((a,b)=>a.Box.X.CompareTo(b.Box.X));
        var lines=new List<Line>();
        foreach(var glyph in parts){
            var g=glyph.Box;Line best=null;int nearest=int.MaxValue;
            for(int k=lines.Count-1;k>=0;k--){
                var row=lines[k];var b=row.Box;
                int gap=g.Left-b.Right;
                if(gap>row.Scale*.68||g.Height<row.Scale*.54||g.Height>row.Scale*1.7)continue;
                int dy=Math.Abs(g.Top+g.Bottom-b.Top-b.Bottom);
                if(dy>Math.Max(row.Scale,g.Height)*.70)continue;
                int score=dy+Math.Abs(gap);
                if(score<nearest){nearest=score;best=row;}
            }
            if(best==null){lines.Add(glyph);continue;}
            best.Box=Rectangle.Union(best.Box,g);
            best.Scale=(best.Scale*best.Count+g.Height)/(best.Count+1);
            best.Count++;best.Area+=glyph.Area;
        }
        // Chinese glyphs such as 完 and 弃 can split into short radicals.
        // Bridge those gaps only when full-height neighbours align.
        for(int i=0;i<lines.Count;i++){
            Line a=lines[i];
            for(int j=i+1;j<lines.Count;j++){
                Line b=lines[j];int h=Math.Max(a.Box.Height,b.Box.Height);
                if(b.Box.X-a.Box.Right>h*1.22)break;
                if(Math.Abs(a.Box.Top-b.Box.Top)>.18*h||Math.Abs(a.Box.Bottom-b.Box.Bottom)>.18*h)continue;
                a.Box=Rectangle.Union(a.Box,b.Box);a.Count+=b.Count;a.Area+=b.Area;
                lines.RemoveAt(j--);
            }
        }
        lines.RemoveAll(l=>l.Box.Width<l.Box.Height*1.25||l.Box.Width>l.Box.Height*21||
            l.Area*14<l.Box.Width*l.Box.Height||l.Area*10>l.Box.Width*l.Box.Height*9);
        return lines;
    }
    static string ReadLine(Pixels p,Rec rec,Rectangle b,out float score){
        int py=Math.Max(2,R(b.Height*.13)),px=Math.Max(3,R(b.Height*.17));
        string text=rec.Read(p.Crop(b.X-px,b.Y-py,b.Width+2*px,b.Height+2*py),out score);
        return Regex.Replace(text.ToUpperInvariant(),@"[^\u3400-\u9fffA-Z0-9]","");
    }
    static bool Pair(Rectangle top,Rectangle bottom){
        int gap=bottom.Top-top.Bottom;
        return gap>=-top.Height*.25&&gap<top.Height*1.34&&bottom.Height>top.Height*.56&&
            bottom.Height<top.Height*1.75&&Math.Min(top.Right,bottom.Right)-Math.Max(top.Left,bottom.Left)>.5*Math.Min(top.Width,bottom.Width);
    }
    // Lettering on the end banner is separated from the scene by a dark
    // wash. Ignore normal battlefield art before invoking the neural reader.
    static bool Banner(Pixels p,Rectangle b){
        int x=b.Left+b.Width/2,y=b.Top+b.Height/2;
        if(x<p.W*.1||x>p.W*.92||y<p.H*.31||y>p.H*.71)return false;
        int gap=Math.Max(2,b.Height/11),above=Math.Max(0,b.Top-gap),below=Math.Min(p.H-1,b.Bottom+gap);
        int dark=0;
        for(int i=b.Left;i<b.Right;i++){
            int a=above*p.Stride+4*i,z=below*p.Stride+4*i;
            if(p.Data[a]+p.Data[a+1]+p.Data[a+2]<340)dark++;
            if(p.Data[z]+p.Data[z+1]+p.Data[z+2]<340)dark++;
        }
        return dark>=b.Width*1.22;
    }
    public static string Read(Pixels p,Rec rec){
        if(!Usable(p,rec))return null;
        double scale=Math.Min(p.W/1280.0,p.H/720.0);
        var region=Clip(p,0,R(p.H*.26),p.W,R(p.H*.5));
        var lines=Lines(p,region,false,Math.Max(6,R(15*scale)),R(195*scale));
        lines.RemoveAll(l=>l.Box.Height<scale*18||l.Box.Width<scale*53||l.Box.Width<2.6*l.Box.Height||l.Count<3&&l.Box.Width<l.Box.Height*3.3||!Banner(p,l.Box));
        // A wide, multi-glyph line close to mid-screen is a stronger match
        // than HUD decoration. Limit OCR work even on very noisy frames.
        Comparison<Line> order=(a,b)=>{
            double sa=a.Count*2+a.Box.Width/65.0-Math.Abs(a.Box.Top+a.Box.Bottom-p.H)*.032;
            double sb=b.Count*2+b.Box.Width/65.0-Math.Abs(b.Box.Top+b.Box.Bottom-p.H)*.032;
            return sb.CompareTo(sa);
        };
        lines.Sort(order);
        Rectangle mission=Rectangle.Empty,failed=Rectangle.Empty,success=Rectangle.Empty;
        for(int i=0;i<Math.Min(6,lines.Count);i++){
            Rectangle b=lines[i].Box;
            float prob;string s=ReadLine(p,rec,b,out prob);
            if(prob<.65f)continue;
            if(Regex.IsMatch(s,@"^(任务|行动|作战|战斗)(完成|成功|胜利)$"))return "win";
            if(Regex.IsMatch(s,@"^(任务|行动|作战|战斗)失败$"))return "loss";
            if(Regex.IsMatch(s,@"^(M[I1]SS[I1][O0]N)?ACC[O0]MPL[I1]SHED$")&&prob>=.76f)return "win";
            if(Regex.IsMatch(s,@"^M[I1]SS[I1][O0]NFA[I1]LED$"))return "loss";
            if(Regex.IsMatch(s,@"^M[I1]SS[I1][O0]N$"))mission=b;
            if(Regex.IsMatch(s,@"^FA[I1]LED$"))failed=b;
            if(Regex.IsMatch(s,@"^ACC[O0]MPL[I1]SHED$"))success=b;
        }
        if(!mission.IsEmpty){
            if(!failed.IsEmpty&&Pair(mission,failed))return "loss";
            if(!success.IsEmpty&&Pair(mission,success))return "win";
        }
        return null;
    }
    static string Label(string s){
        if(Regex.IsMatch(s,@"^(重新开始|重新挑战|再次挑战|重新行动|重新作战|重试|重开|RESTART|RETRY)$"))return "restart";
        if(Regex.IsMatch(s,@"^(放弃(行动|作战|挑战|本次行动)?|退出(行动|作战|挑战|关卡|战斗)?|撤离|QUIT|EXIT|GIVEUP)$"))return "quit";
        if(Regex.IsMatch(s,@"^(确认|确定|是的|YES|OK|CONFIRM)$"))return "yes";
        if(Regex.IsMatch(s,@"^(取消|返回|继续行动|继续作战|继续战斗|继续游戏|CANCEL|NO|BACK|RESUME)$"))return "cancel";
        return null;
    }
    // The supplied tap uses the pixel coordinates of this pre-click frame.
    // Never act on restart/exit text elsewhere on the overlay.
    public static string Menu(Pixels p,Rec rec,PointF tap){
        if(!Usable(p,rec)||!(tap.X>=0&&tap.Y>=0&&tap.X<p.W&&tap.Y<p.H))return null;
        double scale=Math.Min(p.W/1280.0,p.H/720.0);
        int dx=R(245*scale),dy=R(86*scale);
        var region=Clip(p,R(tap.X)-dx,R(tap.Y)-dy,dx*2,dy*2);
        var lines=Lines(p,region,false,Math.Max(5,R(9*scale)),R(58*scale),false);
        lines.AddRange(Lines(p,region,true,Math.Max(5,R(9*scale)),R(58*scale)));
        var hits=new List<Line>();
        foreach(var line in lines){
            var r=line.Box;
            int px=R(Math.Min(54*scale,r.Height*1.7)),py=R(Math.Min(19*scale,r.Height*.62));
            r.Inflate(px,py);
            if(line.Box.Width>=line.Box.Height*7.2||!r.Contains(R(tap.X),R(tap.Y)))continue;
            // A cropped question ("是否…") must not become a button label.
            bool partial=false;
            foreach(var fragment in lines){
                var b=fragment.Box;int gap=line.Box.Left-b.Right;
                if(gap<0||gap>line.Box.Height*.38||b.Width<line.Box.Height*1.4)continue;
                if(b.Top>=line.Box.Top-2&&b.Bottom<=line.Box.Bottom+2){partial=true;break;}
            }
            if(!partial)hits.Add(line);
        }
        hits.Sort((a,b)=>Distance(a.Box,tap).CompareTo(Distance(b.Box,tap)));
        for(int i=0;i<Math.Min(hits.Count,4);i++){
            float prob;string text=ReadLine(p,rec,hits[i].Box,out prob);
            if(prob<.76f)continue;
            var label=Label(text);
            if(label!=null)return label;
        }
        return Confirmation(p,rec,tap,scale);
    }
    // Some confirmation dialogs show an X and a checkmark instead of
    // button text. Require a click inside a paired strip of contrasting
    // buttons, then read the question directly above that strip.
    static bool Blue(Pixels p,int x,int y){
        int k=y*p.Stride+x*4;
        return p.Data[k]>115&&p.Data[k]>p.Data[k+2]+56&&p.Data[k+1]>p.Data[k+2]+24;
    }
    static string Confirmation(Pixels p,Rec rec,PointF tap,double s){
        if(tap.Y<p.H*.48||tap.Y>p.H*.84||Math.Abs(tap.X-p.W*.5)>440*s)return null;
        int cx=p.W/2,cy=(int)tap.Y;
        int right=(int)(tap.X<cx?p.W-1-tap.X:tap.X),left=p.W-1-right;
        int rows=0;
        for(int y=cy-R(6*s);y<=cy+R(6*s);y+=Math.Max(1,R(3*s))){
            int blue=0,contrast=0,pairs=0;
            for(int x=R(17*s);x<R(157*s);x+=Math.Max(1,R(5*s))){
                pairs++;if(Blue(p,cx+x,y))blue++;
                int k=y*p.Stride+(cx-x)*4;
                if(p.Data[k]+p.Data[k+1]+p.Data[k+2]<300||
                    (p.Data[k+2]>148&&p.Data[k+1]+55<p.Data[k+2]))contrast++;
            }
            if(blue>=.72*pairs&&contrast>=.72*pairs)rows++;
        }
        if(rows<2)return null;
        // Only accept taps over the strip itself, including its white icon.
        int hits=0;
        for(int x=Math.Max(cx+1,right-R(32*s));x<=Math.Min(p.W-1,right+R(32*s));x++)
            if(Blue(p,x,cy))hits++;
        if(hits<R(12*s))return null;
        if(tap.X<cx){
            if(Blue(p,left,cy))return null;
            return "cancel";
        }
        int w=R(760*s);
        var area=Clip(p,cx-w/2,cy-R(292*s),w,R(248*s));
        var rowsText=Lines(p,area,true,Math.Max(6,R(12*s)),R(51*s));
        rowsText.AddRange(Lines(p,area,false,Math.Max(6,R(12*s)),R(51*s),false));
        rowsText.RemoveAll(l=>l.Box.Width<l.Box.Height*3);
        rowsText.Sort((a,b)=>b.Box.Width.CompareTo(a.Box.Width));
        for(int i=0;i<Math.Min(rowsText.Count,4);i++){
            float score;string msg=ReadLine(p,rec,rowsText[i].Box,out score);
            if(score<.72f)continue;
            if(Regex.IsMatch(msg,@"^((是否|确认|确定|要).{0,5})?(重新开始|重新挑战|再次挑战|重新行动|重新作战|重试)"))return "restart";
            if(Regex.IsMatch(msg,@"^((是否|确认|确定|要).{0,5})?(放弃|退出).{0,4}(行动|作战|战斗|挑战|关卡)"))return "quit";
        }
        return "yes";
    }
    static double Distance(Rectangle r,PointF p){
        return Math.Abs(r.Left+r.Width*.5-p.X)+Math.Abs(r.Top+r.Height*.5-p.Y)*3;
    }
}
}
