using System;
using System.Text;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RulerPlus {
internal sealed class Rec {
    [DllImport("FastRec.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern int rec_init(string dll,string model);
    [DllImport("FastRec.dll")] static extern int rec_run(byte[] p,int w,int h,[Out] int[] ids,out float score,int count);
    [DllImport("FastRec.dll")] static extern IntPtr rec_error();
    string[] keys;
    public Rec(string folder) {
        string m=Path.Combine(folder,@"model\ocr");
        keys=File.ReadAllLines(Path.Combine(m,"keys.txt"),Encoding.UTF8);
        if(rec_init(Path.GetFullPath(Path.Combine(folder,"onnxruntime_maa.dll")),Path.GetFullPath(Path.Combine(m,"rec.onnx")))==0)
            throw new ApplicationException(Marshal.PtrToStringAnsi(rec_error()));
    }
    public string Read(Patch p,out float score) {
        score=0;if(p==null)return "";
        int[] ids=new int[64];
        int n=rec_run(p.Bytes,p.W,p.H,ids,out score,ids.Length);
        if(n<0)throw new ApplicationException(Marshal.PtrToStringAnsi(rec_error()));
        var b=new StringBuilder();
        for(int i=0;i<n;i++) if(ids[i]>0&&ids[i]<=keys.Length)b.Append(keys[ids[i]-1]);
        return b.ToString().Trim();
    }
    // Transparent operator art sometimes looks like letters to OCR. A name
    // starts at the left margin and has no broad blank gaps between glyphs.
    static Patch TightName(Patch p){
        if(p==null)return null;
        int last=-1,first=-1,gap=Math.Max(5,(int)Math.Round(p.H*.38));
        for(int x=0;x<p.W;x++){
            int n=0;
            for(int y=1;y<p.H-1;y++){
                int i=3*(y*p.W+x),b=p.Bytes[i],g=p.Bytes[i+1],r=p.Bytes[i+2];
                int lo=Math.Min(r,Math.Min(g,b)),hi=Math.Max(r,Math.Max(g,b));
                if(lo>=130&&hi-lo<=42)n++;
            }
            if(n>=2){last=x;if(first<0)first=x;}
            else if(last>=0&&x-last>gap)break;
        }
        int w=Math.Min(p.W,last+1+Math.Max(4,p.H/5));
        if(first<0||first>p.H||last-first<p.H*.34||w>=p.W-5)return p;
        var tight=new Patch{W=w,H=p.H,Bytes=new byte[w*p.H*3]};
        for(int y=0;y<p.H;y++)Buffer.BlockCopy(p.Bytes,y*p.W*3,tight.Bytes,y*w*3,w*3);
        return tight;
    }
    public string Name(Observation o,out float confidence) {
        string name=Read(o.Name,out confidence);
        if(confidence<.90f||Regex.IsMatch(name,@"[\u3400-\u9fff][a-zA-Z0-9]+$")){
            var tight=TightName(o.Name);
            if(tight!=o.Name){
                float score;var shorter=Read(tight,out score);
                if(shorter.Length>0&&score>=.76f&&score>=confidence-.06f&&
                    (name.StartsWith(shorter,StringComparison.Ordinal)||score>=confidence+.06f)){
                    name=shorter;confidence=score;
                }
            }
        }
        name=Regex.Replace(name,@"[^\u3400-\u9fffa-zA-Z0-9·\-]","").Trim('-','·');
        if(name.Length==0||name.Length>13||confidence<0.57f||Regex.IsMatch(name,@"^\d+$"))return "";
        return name;
    }
    public void Labels(Observation o) {
        if(o.Stop){o.Ready=o.ReadyText=false;return;}
        float prob;
        foreach(var bar in o.Banners) {
            string s=Regex.Replace(Read(bar,out prob).ToUpperInvariant(),@"[\s._\-]","");
            if(prob<0.53f)continue;
            if(Regex.IsMatch(s,"[S5][T7][O0][PＰ]|终止|停止|关闭|结束|取消技能")) {o.Stop=true;o.Ready=o.ReadyText=false;return;}
            if(Regex.IsMatch(s,"READY|READ[YV]|R[EＦ]AD|就绪")) {o.Ready=true;o.ReadyText=true;break;}
            if(Regex.IsMatch(s,"蓄力|充能|CHARGE|OVERDRIVE")) {o.Charge=o.ChargeText=true;break;}
        }
        foreach(var line in o.Description) {
            string s=Read(line,out prob);
            if(prob>0.6f && (s.Contains("蓄力")||s.Contains("充能")||s.Contains("过载"))) {o.Charge=true;break;}
        }
    }
}
internal class Patch {public int W,H; public byte[] Bytes;}
internal class Observation {
    public Patch Name;
    public MapFrame Map;
    public bool MapOnly,ReadLabel,Token;
    public List<Patch> Banners=new List<Patch>(),Description=new List<Patch>();
    public bool Ready,Stop,StopMarker,Charge,Facing,Green,IconMatch,ReadyText,ChargeText;
    // A retreat glyph predicts where a skill would be, but that slot can be
    // empty (summons) or contain a passive skill. Never use geometry alone.
    public bool CanActivate {
        get {return Button.X>0 && !Facing && (Stop||
                   (Ready&&(ReadyText||IconMatch||Selected))||
                   (Charge&&(ChargeText||(IconMatch&&Selected))));}
    }
    public double S,Origin,Bar; public int W,H;
    public PointF Retreat,Button,Center,CancelAt;
    public bool Selected {get{return Retreat.X>0;}}
    public bool SkillHit(PointF p) {
        double dx=Math.Abs(p.X-Button.X),dy=Math.Abs(p.Y-Button.Y-7*S);
        return Button.X>0&&dx<68*S&&dy<72*S&&dx+dy<94*S;
    }
    public bool RetreatHit(PointF p) {
        double dx=Math.Abs(p.X-Retreat.X),dy=Math.Abs(p.Y-Retreat.Y);
        return Selected&&dx<56*S&&dy<56*S&&dx+dy<76*S;
    }
}
// Coordinates throughout this class refer to the actual captured game image.
// UI scale and origin are recovered from the HP panel, independently of aspect ratio.
internal sealed class Pixels {
    public int W,H,Stride; public byte[] Data;
    // A capture stream may use a different UI scale for the same resolution.
    // Keep the card pitch measured from a visible badge across its disappearance.
    public double CardPitch;
    // A selected card rises by roughly one tenth of its width. Look for
    // the thin top/bottom borders and both vertical rails at that height.
    // An unselected card, an isolated cost label or a bright portrait is
    // insufficient. Return -1 on ties and when the frame is too dim.
    int Rail(int x,int y,int extent,bool vertical){
        int hit=0,delta=vertical?4:Stride;
        int off=At(x,y),step=vertical?Stride:4;
        int gap=delta*(extent>=64?3:2);
        for(int n=0;n<extent;n++,off+=step){
            int a=Data[off+1];
            if(a<111||Data[off]<95||Data[off+2]<95)continue;
            if(a-Math.Min(Data[off-gap+1],Data[off+gap+1])>=44)hit++;
        }
        return hit*100/extent;
    }
    public int RaisedSlot(double pitch){
        if(pitch<24||pitch>H*.28||pitch>W*.45)return -1;
        int edge=R(pitch*.09),size=R(pitch*.82),dy=R(pitch*.055);
        int top=H-R(pitch*1.145),bot=H-R(pitch*.11);
        int first=top+R(pitch*.1),second=R(pitch*.85);
        int index=-1,score=0,runner=0;
        for(int k=0;k<Math.Min(48,(int)Math.Ceiling(W/pitch));k++){
            int left=W-R((k+1)*pitch),right=W-R(k*pitch);
            int start=Math.Max(0,left+edge),length=Math.Min(size,right-edge-start);
            if(length<size*.7)continue;
            int u=0,d=0,l=0,r=0;
            for(int y=top-dy;y<=top+dy;y++)u=Math.Max(u,Rail(start,y,length,false));
            for(int y=bot-dy;y<=Math.Min(H-4,bot+dy);y++)d=Math.Max(d,Rail(start,y,length,false));
            if(u<23&&d<46)continue;
            int dx=R(pitch*.095);
            for(int x=Math.Max(3,left-dx);x<=Math.Min(W-4,left+dx);x++)l=Math.Max(l,Rail(x,first,second,true));
            for(int x=Math.Max(3,right-dx);x<=Math.Min(W-4,right+dx);x++)r=Math.Max(r,Rail(x,first,second,true));
            int both=Math.Min(l,r),one=Math.Max(l,r);
            if(one<48||u+d<68&&both<59||u+d<25)continue;
            int total=u+d+both+one;
            if(total>score){runner=score;score=total;index=k;}
            else runner=Math.Max(runner,total);
        }
        return score>=155&&score-runner>=36?index:-1;
    }
    public void Copy(Bitmap b) {
        W=b.Width; H=b.Height;
        var d=b.LockBits(new Rectangle(0,0,W,H),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        try {
            Stride=d.Stride;
            if(Data==null||Data.Length!=Stride*H)Data=new byte[Stride*H];
            Marshal.Copy(d.Scan0,Data,0,Data.Length);
        } finally { b.UnlockBits(d); }
    }
    public void FromWire(byte[] bytes,int w,int h,int fmt) {
        W=w;H=h;Stride=w*4;
        if(Data==null||Data.Length!=Stride*h) Data=new byte[Stride*h];
        int step=fmt==1?3:4;
        for(int y=0;y<h;y++) {
            int src=(h-1-y)*w*step,dst=y*Stride;
            if(fmt==2)Buffer.BlockCopy(bytes,src,Data,dst,Stride);
            else for(int x=0;x<w;x++,src+=step,dst+=4){
                Data[dst]=bytes[src+(fmt==0?2:0)];Data[dst+1]=bytes[src+1];Data[dst+2]=bytes[src+(fmt==0?0:2)];
            }
        }
    }
    int At(int x,int y){return y*Stride+x*4;}
    public Patch Crop(double x,double y,double w,double h) {
        int l=Math.Max(0,(int)Math.Round(x)),t=Math.Max(0,(int)Math.Round(y));
        int r=Math.Min(W,(int)Math.Round(x+w)),b=Math.Min(H,(int)Math.Round(y+h));
        if(r-l<5||b-t<4)return null;
        var p=new Patch{W=r-l,H=b-t,Bytes=new byte[(r-l)*(b-t)*3]};
        int dst=0;
        for(int j=t;j<b;j++){
            int src=At(l,j);
            for(int i=l;i<r;i++,src+=4){p.Bytes[dst++]=Data[src];p.Bytes[dst++]=Data[src+1];p.Bytes[dst++]=Data[src+2];}
        }
        return p;
    }
    bool Blue(int x,int y) {
        if(x<0||x>=W||y<0||y>=H)return false;
        int i=At(x,y),b=Data[i],g=Data[i+1],r=Data[i+2];
        return b>=106&&b-r>89&&g-r>47&&Math.Abs(8*(g-r)-5*(b-r))<132&&r<90;
    }
    bool Red(int x,int y) {
        if(x<0||x>=W||y<0||y>=H)return false;
        int i=At(x,y),b=Data[i],g=Data[i+1],r=Data[i+2];
        return r>93&&r<239&&r-g>68&&r-b>68&&g<100&&Math.Abs(g-b)<39;
    }
    bool Orange(int x,int y){
        if(x<0||x>=W||y<0||y>=H)return false;
        int i=At(x,y),b=Data[i],g=Data[i+1],r=Data[i+2];
        return r>=145&&g>45&&g<195&&r-g>54&&g-b>26&&b<105;
    }
    bool Light(int x,int y){
        if(x<0||x>=W||y<0||y>=H)return false;
        int i=At(x,y);
        return Data[i]>143&&Data[i+1]>170&&Data[i+2]>175;
    }
    // A STOP badge can contain only an orange switch symbol. Check the
    // hollow upper part, white lower slider, border and orange surround.
    // This is independent of the lettering and of the operator thumbnail.
    bool SwitchAt(int x,int y,double z,double skew){
        int side=R(8.4*z),edge=R(5.1*z);
        if(!Orange(x-side,y)||!Orange(x+side,y))return false;
        int top=y-R(6*z),bot=y+R(4*z);
        int tx=x-R(skew*6*z),bx=x+R(skew*4*z);
        if(!Orange(tx,top)||!Light(bx,bot))return false;
        int border=0,surround=0,inside=0;
        for(int k=-7;k<=7;k+=2){
            int cy=y+R(k*z),cx=x+R(k*skew*z);
            if(Orange(cx-side,cy))surround++;
            if(Orange(cx+side,cy))surround++;
            if(Light(cx-edge,cy)||Light(cx-edge+1,cy))border++;
            if(Light(cx+edge,cy)||Light(cx+edge-1,cy))border++;
            if(k<=-5?Orange(cx,cy):k>=-1&&Light(cx,cy))inside++;
        }
        if(surround<12||inside<6||border<10)return false;
        int caps=0;
        for(int k=-3;k<=3;k++){
            int u=x+R((k-skew*10)*z),v=x+R((k+skew*9)*z);
            if(Light(u,y-R(10*z))||Light(u,y-R(9*z)))caps++;
            if(Light(v,y+R(9*z))||Light(v,y+R(8*z)))caps++;
        }
        return caps>=9;
    }
    internal bool HasStopMarker(double x,double y,double s){
        int left=Math.Max(1,R(x-109*s)),right=Math.Min(W-2,R(x+94*s));
        int top=Math.Max(1,R(y-80*s)),bottom=Math.Min(H-2,R(y+112*s));
        int step=Math.Max(1,R(.8*s)),d=Math.Max(4,R(9*s));
        for(int j=top;j<=bottom;j+=step)for(int i=left;i<=right;i+=step){
            if(!Light(i,j)||(!Orange(i-d,j)&&!Orange(i+d,j)))continue;
            for(int k=0;k<=6;k++){
                double z=s*(.76+k*.10);
                if(SwitchAt(i,j,z,0)||SwitchAt(i,j,z,.15)||SwitchAt(i,j,z,-.15))return true;
            }
        }
        return false;
    }
    // Some deployable tools have no HP plate. Look for a connected patch
    // of highlighted ground rather than a few green pixels on a card.
    public Observation ToolSurface(){
        double s=Math.Min(H/580.0,W/1031.0);
        int d=Math.Max(2,R(7*s));
        for(int y=R(H*.12);y<H*.78;y+=2*d)for(int x=R(W*.22);x<W*.93;x+=2*d){
            if(!FieldGreen(x,y))continue;
            int n=0;
            for(int j=-2;j<=2;j++)for(int k=-2;k<=2;k++)
                if(FieldGreen(x+k*d,y+j*d))n++;
            if(n>=21)return new Observation{W=W,H=H,S=s,Green=true,MapOnly=true,Name=UnanchoredName(s)};
        }
        return null;
    }
    // No HP anchor on disposable items. Look for a line of large white
    // letters on the left, excluding the smaller stats and the item art.
    Patch UnanchoredName(double s){
        int left=R(12*s),right=Math.Min(W,R(100*s)),start=-1,peak=0,top=0,bottom=0,best=0;
        int end=R(H*.40),target=R(H*.26);
        for(int y=R(H*.12);y<end;y++){
            int n=0;
            for(int x=left;x<right;x++){
                int i=At(x,y);
                if(Data[i]>152&&Data[i+1]>152&&Data[i+2]>152&&
                   Math.Abs(Data[i]-Data[i+2])<35&&Math.Abs(Data[i]-Data[i+1])<35)n++;
            }
            if(n>=R(3*s)){
                if(start<0)start=y;
                peak=Math.Max(peak,n);
            }else if(start>=0){
                int h=y-start;
                if(h>=13*s&&h<24*s&&peak>=12*s){
                    int weight=R(120*s)-Math.Abs((start+y)/2-target)-3*Math.Abs(h-R(18*s));
                    if(weight>best){best=weight;top=start;bottom=y;}
                }
                start=-1;peak=0;
            }
        }
        if(best==0)return null;
        return Crop(10*s,(top+bottom)*.5-12*s,169*s,24*s);
    }
    // Four white loops around a diagonal cross. Verify the hollow parts
    // too, so a white class icon alone does not label a unit as a summon.
    public bool TokenMark(Observation o){
        if(TokenAt(o,o.S))return true;
        double wider=Math.Min(H/580.0,W/1031.0);
        return TokenAt(o,wider)||TokenAt(o,o.S*1.12);
    }
    bool TokenAt(Observation o,double s){
        int tx=R(o.Origin+38*s),ty=R((o.Bar>0?o.Bar:.465*H)-142*s);
        int step=Math.Max(1,R(1.5*s));
        for(int y=ty-R(4*s);y<=ty+R(4*s);y+=step)for(int x=tx-R(4*s);x<=tx+R(4*s);x+=step){
            if(!Light(x,y))continue;
            int ring=0,center=0,holes=0;
            for(int a=-1;a<=1;a+=2)for(int b=-1;b<=1;b+=2){
                if(!Light(x+a*R(11*s),y+b*R(12*s)))holes++;
                if(Light(x+a*R(4*s),y+b*R(4*s)))center++;
                for(int k=8;k<=14;k+=2){
                    if(Light(x+a*R(16*s),y+b*R(k*s))||Light(x+a*R(17*s),y+b*R(k*s)))ring++;
                    if(Light(x+a*R(k*s),y+b*R(16*s))||Light(x+a*R(k*s),y+b*R(17*s)))ring++;
                }
            }
            if(holes>=3&&center>=3&&ring>=17&&
               !Light(x,y-R(13*s))&&!Light(x,y+R(13*s)))return true;
        }
        return false;
    }
    bool FieldGreen(int x,int y){
        if(x<0||x>=W||y<0||y>=H)return false;
        int i=At(x,y),b=Data[i],g=Data[i+1],r=Data[i+2];
        return g>82&&g-r>38&&g-b>30&&g<252;
    }
    bool Lime(int x,int y) {
        if(x<0||x>=W||y<0||y>=H)return false;
        int i=At(x,y),b=Data[i],g=Data[i+1],r=Data[i+2];
        return g>139&&g-b>87&&g-r>8&&g-r<65&&r>110;
    }
    int Gray(int x,int y) {
        if(x<0||x>=W||y<0||y>=H)return 0;
        int i=At(x,y);return (Data[i]+2*Data[i+1]+Data[i+2])/4;
    }
    static int R(double x){return (int)Math.Round(x);}
    // The numeric HP badge remains visible even when the unit is nearly out of HP.
    // Find its left edge, then verify its geometry and the adjacent blue line.
    public Observation Find(bool partial) {return Find(partial,PointF.Empty);}
    public Observation Find(bool partial,PointF cursor) {return Find(partial,cursor,false);}
    public Observation Find(bool partial,PointF cursor,bool fromDeck) {
        if(W<300||H<180)return null;
        double scale=partial?(H>W*.39?W/960.0:W/1280.0):Math.Min(H/580.0,W/1031.0);
        int dy=Math.Max(1,R(scale*2)),best=0,bx=0,by=0;
        int y0=partial?R(H*.47):R(H*.30),y1=partial?R(H*.65):R(H*.59);
        int x0=R(scale*233),x1=Math.Min(W-1,R(scale*395));
        for(int y=y0;y<y1;y+=dy){
            for(int x=x0;x<x1;x++){
                if(!Blue(x,y)||Blue(x-1,y)||!Blue(x+1,y))continue;
                int py=y;
                while(py>y0&&Blue(x+R(7*scale),py-1)&&py>y-26*scale)py--;
                if(y-py>dy+1)continue;
                int score=0;
                for(int k=2;k<=16;k+=2){
                    int j=py+R(k*scale);
                    if(Blue(x+1,j)&&!Blue(x-R(3*scale),j))score+=2;
                    if(Blue(x+R(72*scale),j))score++;
                }
                if(score<10)continue;
                for(int xx=5;xx<73;xx+=4)
                    for(int yy=1;yy<17;yy+=4)
                        if(Blue(x+R(xx*scale),py+R(yy*scale)))score++;
                if(score<40)continue;
                for(int xx=10;xx<300;xx+=10)
                    if(Blue(x-R(xx*scale),py-R(3*scale)))score++;
                if(score>best){best=score;bx=x;by=py;}
            }
        }
        if(best<49)return null;
        // Use measured HP width to correct emulator borders and PC UI scaling.
        int right=bx;
        for(int x=bx+R(50*scale);x<=bx+R(91*scale);x++){
            int n=0;for(int j=2;j<16;j+=2)if(Blue(x,by+R(j*scale)))n++;
            if(n>=3)right=x;
        }
        double s=(right+1-bx)/75.0;
        if(s<scale*.78||s>scale*1.19)s=scale;
        if(Math.Abs(bx/300.0-s)<.038*scale)s=bx/300.0;
        double left=bx-300*s;
        if(left< -8*scale || left>90*scale) {s=bx/300.0;left=0;}
        var o=new Observation{W=W,H=H,S=s,Origin=left,Bar=by};
        // Name line sits above the HP badge and includes no class icon or level.
        o.Name=Crop(left+10*s,by-123*s,169*s,24*s);
        if(o.Name==null)return null;
        int dark=0,blue=0;
        for(int k=3;k<299;k+=5){
            int x=R(left+k*s),y=by-R(3*s);
            if(Blue(x,y)){blue++;if(Data[At(x,y)]<190)dark++;}
        }
        int green=0,total=0,edges=0,dimGreen=0;
        int st=Math.Max(2,R(5*s));
        for(int y=R(H*.1);y<H*.85;y+=st)
            for(int x=Math.Max(0,R(left+380*s));x<W*.96;x+=st){
                int i=At(x,y),g=Data[i+1],b=Data[i],r=Data[i+2];total++;
                if(g>98&&g-r>41&&g-b>35&&g<252)green++;
                if(fromDeck&&g>48&&g-r>24&&g-b>14&&g<195)dimGreen++;
                if(r>229&&g>226&&b>214&&Gray(x+st,y+st)<178)edges++;
            }
        o.Green=green>total*.012||fromDeck&&dimGreen>total*.034;
        o.Token=fromDeck&&TokenMark(o);
        o.Facing=blue>20&&dark>.72*blue&&edges>total*.0012;
        if(o.Facing){
            AimGeometry(o);
            if(!o.Center.IsEmpty)return o;
        }
        if(!fromDeck)LocateControls(o,cursor);
        return o;
    }
    // Fit both white V-shaped sides of the placement diamond. Checking two
    // long arms per side rejects the smaller arrows painted on attack tiles.
    bool WhiteEdge(int x,int y){
        if(x<0||x>=W||y<0||y>=H)return false;
        int i=At(x,y);
        return Data[i]>209&&Data[i+1]>218&&Data[i+2]>219;
    }
    int Segment(int x,int y,int sign,int vertical,int step){
        int best=0,ex=x+sign*step*9;
        for(int dy=R(step*4.3);dy<=step*13;dy+=2){
            if(!WhiteEdge(ex,y+dy*vertical)&&!WhiteEdge(ex,y+(dy+1)*vertical))continue;
            int hits=0;
            for(int k=1;k<9;k++){
                int xx=x+sign*step*k,yy=y+vertical*((dy*k+4)/9);
                if(WhiteEdge(xx,yy)||WhiteEdge(xx,yy-1)||WhiteEdge(xx,yy+1))hits++;
                if(k-hits>=2)break;
            }
            if(hits>best)best=hits;
        }
        return best;
    }
    public void AimGeometry(Observation o){
        int step=Math.Max(4,R(o.S*7)),half=step*9;
        Point l=Point.Empty,r=Point.Empty;int ls=0,rs=0;
        int stride=Math.Max(1,R(o.S));
        for(int y=half;y<H-half;y+=stride){
            for(int x=Math.Max(1,R(25*o.S));x<W-2;x++){
                if(!WhiteEdge(x,y))continue;
                for(int d=-1;d<=1;d+=2){
                    if(x+d*half<0||x+d*half>=W||WhiteEdge(x-d,y)||WhiteEdge(x+d*step,y))continue;
                    if(!WhiteEdge(x+d*step,y-step)&&!WhiteEdge(x+d*step,y-step*2/3)&&
                       !WhiteEdge(x+d*step,y-step*4/3))continue;
                    int top=Segment(x,y,d,-1,step);if(top<7)continue;
                    int bottom=Segment(x,y,d,1,step);if(bottom<7)continue;
                    int score=top+bottom;
                    if(d==1&&score>ls){ls=score;l=new Point(x,y);}
                    if(d==-1&&score>rs){rs=score;r=new Point(x,y);}
                }
            }
        }
        // The bright directional chevron can cover the corner, so check the
        // remaining sloping sides inside the expected band as a second pass.
        if(!l.IsEmpty&&r.IsEmpty){
            int minx=l.X+R(286*o.S),maxx=Math.Min(W-1,l.X+R(525*o.S));
            for(int y=Math.Max(half,l.Y-R(84*o.S));y<Math.Min(H-half,l.Y+R(36*o.S));y+=stride)
                for(int x=minx;x<maxx;x++){
                    if(!WhiteEdge(x,y)||!WhiteEdge(x-step,y+step))continue;
                    if(!WhiteEdge(x-step*3,y-step*2)&&!WhiteEdge(x-step*3,y-step*3))continue;
                    int a=Segment(x,y,-1,-1,step);
                    if(a<7)continue;
                    int b=Segment(x,y,-1,1,step);
                    if(b>=7&&a+b>rs){rs=a+b;r=new Point(x,y);}
                }
        }
        double width=r.X-l.X;
        if(l.IsEmpty||r.IsEmpty||width<260*o.S||width>556*o.S||Math.Abs(l.Y-r.Y)>width*.25)return;
        o.Center=new PointF((float)(l.X+width*.484f),(l.Y+r.Y)/2f);
        // The cancel button is the red patch just above the left-hand edge.
        int count=0;long sumX=0,sumY=0;
        for(int j=Math.Max(0,R(o.Center.Y-width*.44));j<o.Center.Y-width*.11;j+=3)
            for(int i=Math.Max(0,R(o.Center.X-width*.47));i<o.Center.X-width*.16;i+=3){
                int z=At(i,j);int red=Data[z+2];
                if(red>100&&Data[z+1]<red*.27&&Data[z]<red*.34){count++;sumX+=i;sumY+=j;}
            }
        if(count>width*width*.0011)o.CancelAt=new PointF((float)sumX/count,(float)sumY/count);
    }
    // Sparse positive/negative samples of the red retreat glyph, in badge-scaled units.
    static readonly int[] RedPts={-6,-9,-3,-8,-7,-3,-9,0,-14,3,-3,-3,-2,-1,4,-7,6,-5,1,3,3,7,-2,9,-5,13,-8,18,7,10,13,9,15,-15,11,-12};
    static readonly int[] DarkPts={-15,-11,-12,-5,-1,-14,13,-4,10,2,16,0,-11,11,0,17,12,17,-19,-1,-18,12,0,-8};
    int Shape(int x,int y,double s) {
        int k=0;
        for(int j=0;j<RedPts.Length;j+=2)if(Red(x+R(RedPts[j]*s),y+R(RedPts[j+1]*s)))k++;
        if(k<8)return k;
        for(int j=0;j<DarkPts.Length;j+=2)if(Red(x+R(DarkPts[j]*s),y+R(DarkPts[j+1]*s)))k--;
        return k;
    }
    static readonly string[] glyph={"000000000000000","000000001000100","000000000111000","000000000111000","000011001100100","000010110110000","000011110010000","000010111000000","011100011000000","000000011000000","000000101001100","000001001000000","000011000000000","000110000000000","000000000000000"};
    bool CheckGlyph(int x,int y,double s){
        for(int oy=-2;oy<=2;oy++)for(int ox=-2;ox<=2;ox++){
            int count=0,hits=0;
            for(int j=0;j<15;j++)for(int i=0;i<15;i++){
                if(Red(x+R((3*i-21+ox)*s),y+R((3*j-21+oy)*s))){
                    count++;if(glyph[j][i]=='1')hits++;
                }
            }
            if(hits>=17&&2.0*hits/(count+38)>.60)return true;
        }
        return false;
    }
    void LocateControls(Observation o,PointF cursor){
        double s=o.S;int best=0,rx=0,ry=0,step=Math.Max(1,R(1.65*s));
        for(int y=R(18*s);y<H-45*s;y+=step)
            for(int x=R(o.Origin+307*s);x<W-33*s;x+=step) {
                if(!Red(x,y))continue;
                int cx=x+R(5*s),cy=y+R(3*s);
                int n=Shape(cx,cy,s);
                if(n>=8 && n>best && cx<W-33*s && cy<H-45*s){
                    int dark=0;
                    for(int ax=-30;ax<=30;ax+=5)for(int ay=-20;ay<=20;ay+=5)
                        if(Gray(cx+R(ax*s),cy+R(ay*s))<58)dark++;
                    if(dark>=79 && CheckGlyph(cx,cy,s)){best=n;rx=cx;ry=cy;}
                }
            }
        if(best>=8) {
            o.Retreat=new PointF(rx,ry);
            if(rx+205*s<W && ry+142*s<H)o.Button=new PointF(rx+R(229*s),ry+R(172*s));
        }
        if(o.Button.X>0&&HasStopMarker(o.Button.X,o.Button.Y,s)){
            o.Stop=o.StopMarker=true;o.Facing=false;return;
        }
        // READY may be slanted. Group high-chroma pixels by local density.
        int xmin=o.Selected?R(rx+117*s):R(o.Origin+412*s),xmax=o.Selected?Math.Min(W,R(rx+355*s)):W;
        int ymin=o.Selected?Math.Max(0,R(ry+123*s)):R(80*s),ymax=o.Selected?Math.Min(H,R(ry+350*s)):H;
        int incr=Math.Max(1,R(4*s)),max=0,lx=0,ly=0;
        for(int y=ymin;y<ymax;y+=incr)for(int x=xmin;x<xmax;x+=incr){
            if(!Lime(x,y))continue;
            int sum=0;for(int dx=-42;dx<=42;dx+=7)for(int dy=-9;dy<=9;dy+=6)if(Lime(x+R(dx*s),y+R(dy*s)))sum++;
            if(sum>max){max=sum;lx=x;ly=y;}
        }
        if(max>=26) {
            int n=0;long sx=0,sy=0;
            for(int y=ly-R(22*s);y<=ly+R(22*s);y+=step)
                for(int x=lx-R(67*s);x<=lx+R(67*s);x+=step)
                    if(Lime(x,y)){sx+=x;sy+=y;n++;}
            if(n>0&&n*step*step>710*s*s&&n*step*step<2800*s*s){
                lx=(int)(sx/n);ly=(int)(sy/n);
                int around=0;
                for(int a=-42;a<=42;a+=7)for(int b=-36;b<=36;b+=36)
                    if(b!=0&&Lime(lx+R(a*s),ly+R(b*s)))around++;
                if(around<8){o.Button=new PointF(lx-R(7*s),ly-R(64*s));o.Ready=true;}
            }
        }
        // Some nonstandard and charged skills have no lime READY strip. If the
        // retreat glyph is also obscured, look for a matching icon at the pointer.
        bool local=o.Button.X<=0 && !o.Green && !o.Facing && cursor.X>o.Origin+375*s && cursor.Y>72*s;
        if(o.Button.X>0||local) {
            double x=local?cursor.X:o.Button.X,y=local?cursor.Y:o.Button.Y;
            if(local&&HasStopMarker(x,y,s)){
                o.Button=cursor;o.StopMarker=o.Stop=true;o.Facing=false;return;
            }
            // Compare the small skill thumbnail to the large button, compensating for perspective.
            double match=-1;int mx=R(x),my=R(y);double ms=s;
            int radius=local?16:o.Ready?3:10;
            for(int iy=-radius;iy<=radius;iy++)for(int ix=-radius;ix<=radius;ix++)
                for(int iz=-1;iz<=1;iz++){
                    int cx=R(x+ix*s*3.5),cy=R(y+iy*s*3.5);
                    double z=s*(1+.12*iz),corr=Correlate(o,cx,cy,z);
                    if(corr>match){match=corr;mx=cx;my=cy;ms=z;}
                }
            int bx=mx,by=my;
            for(int iy=-4;iy<=4;iy+=2)for(int ix=-4;ix<=4;ix+=2){
                int cx=R(bx+ix*s),cy=R(by+iy*s);
                double corr=Correlate(o,cx,cy,ms);
                if(corr>match){match=corr;mx=cx;my=cy;}
            }
            if(local&&match<.59)return;
            o.IconMatch=match>.44;
            if(o.IconMatch&&!o.Ready){o.Button=new PointF(mx,my);x=mx;y=my;s=ms;}
            o.Banners.Add(Crop(x-22*s,y+50*s,82*s,29*s));
            o.Banners.Add(Crop(x-53*s,y+47*s,113*s,34*s));
            if(!o.Ready){
                o.Banners.Add(Crop(x-47*s,y-15*s,94*s,31*s));
                o.Banners.Add(Crop(x-44*s,y+34*s,92*s,30*s));
            }
            for(int k=0;k<3;k++)o.Description.Add(Crop(o.Origin+72*o.S,o.Bar+(107+18*k)*o.S,301*o.S,18*o.S));
        }
        if(o.Selected||o.Ready)o.Facing=false;
    }
    double Correlate(Observation o,int cx,int cy,double s) {
        double a=0,b=0,aa=0,ab=0,bb=0,n=0;
        for(int iy=-4;iy<=4;iy++)for(int ix=-4;ix<=4;ix++){
            int u=Gray(R(o.Origin+(36+5*ix)*o.S),R(o.Bar+(92+5*iy)*o.S));
            int v=Gray(R(cx+(10*ix+1.0*iy)*s),R(cy+(9.2*iy-.6*ix)*s));
            a+=u;b+=v;aa+=u*u;bb+=v*v;ab+=u*v;n++;
        }
        return (n*ab-a*b)/Math.Sqrt(Math.Max(1,(n*aa-a*a)*(n*bb-b*b)));
    }
}
}
