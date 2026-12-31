using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;

namespace RulerPlus {
// x,y belong to the deployment view, including the skill panel. Never interpret
// the release point of the *second* swipe as the location of the unit.
internal sealed class Placement {
    public double x=-1,y=-1,aspect=16.0/9;
    public double rawX=-1,rawY=-1;
    public bool manualGrid;
    public string direction="unknown",photo;
    public int row,column;
    public static readonly string[] Directions={"unknown","none","up","right","down","left"};
    public static readonly string[] Names={"待确认","无朝向","↑ 上","→ 右","↓ 下","← 左"};
    [ScriptIgnore] public bool Located{get{return x>=0&&x<=1&&y>=0&&y<=1;}}
    [ScriptIgnore] public string Facing{get{return Names[Math.Max(0,Array.IndexOf(Directions,direction))];}}
    [ScriptIgnore] public string Percent{get{return Located?string.Format("{0:0}% · {1:0}%",100*x,100*y):"未定位";}}
    public Placement Copy(){return (Placement)MemberwiseClone();}
    public void Check(){
        if(!Located)x=y=-1;
        if(!(aspect>=.7&&aspect<=4.1))aspect=16.0/9;
        if(Array.IndexOf(Directions,direction)<0)direction="unknown";
        if(row<1||column<1||row>99||column>99)row=column=0;
        if(row==0||!(rawX>=-1&&rawX<=1&&rawY>=-1&&rawY<=1))manualGrid=false;
        if(photo!=null&&(photo.Length>MapFrame.ThumbnailChars||!photo.StartsWith("/9j/")))photo=null;
    }
    public void Mark(double u,double v){
        x=Math.Round(u,5);y=Math.Round(v,5);row=column=0;manualGrid=false;rawX=rawY=-1;
    }
    public void SetCell(int r,int c,FieldGrid grid){
        row=r;column=c;
        if(r==0&&c==0){
            if(manualGrid)Mark(rawX,rawY);
            return;
        }
        if(r<=0||c<=0||grid==null||r>grid.rows||c>grid.cols||Math.Abs(grid.aspect/aspect-1)>=.012)return;
        if(!manualGrid){rawX=x;rawY=y;manualGrid=true;}
        var q=grid.ForDrop().At(c-1,r-1);x=q.X;y=q.Y;
    }
    public static string Swipe(Gesture g){
        if(g==null)return "none";
        double dx=g.Up.X-g.Down.X,dy=g.Up.Y-g.Down.Y;
        if(Math.Max(Math.Abs(dx),Math.Abs(dy))<1.09*Math.Min(Math.Abs(dx),Math.Abs(dy))||g.Length<1)return "unknown";
        return Math.Abs(dx)>Math.Abs(dy)?(dx>0?"right":"left"):(dy>0?"down":"up");
    }
    public string Place(FieldGrid grid){
        int r=row,c=column;
        if(r==0&&grid!=null)grid.Lookup(this,out r,out c);
        if(r>0)return (row==0&&grid!=null&&grid.paused?"约 ":"")+r+" 行 "+c+" 列";
        if(!Located)return "未定位";
        return (y<.33?"上":y>.67?"下":"中")+(x<.36?"左":x>.67?"右":"部")+"  "+Percent;
    }
    public string Summary(FieldGrid grid){return Place(grid)+"    "+Facing;}
    public bool Near(Placement v){
        if(v==null||!Located||!v.Located)return false;
        return Math.Abs(x-v.x)*aspect<.029&&Math.Abs(y-v.y)<.029;
    }
    public static Placement Capture(Observation o,Gesture card,Gesture facing,MapFrame frame){
        PointF p=card!=null?card.Up:facing.Down;
        var m=new Placement{aspect=(double)o.W/o.H,direction=Swipe(facing)};
        m.Mark(p.X/o.W,p.Y/o.H);m.Check();
        if(frame!=null&&Math.Abs(frame.Aspect-m.aspect)<.015){
            try{m.photo=frame.Encode();}catch(ExternalException){}catch(ArgumentException){}
        }
        return m;
    }
}
// Four corner cell centres in deployment view. Perspective is projective,
// not a uniform division of the emulator window. Reject extrapolation.
internal sealed class FieldGrid {
    public int rows,cols;
    public double aspect;
    public bool paused;
    // false: u/v are the four corner cell centres (legacy JSON default).
    // true: u/v are the outer boundary vertices TL,TR,BR,BL divided into rows x cols cells.
    public bool vertices;
    // A drag shifts the camera. Paused calibrations keep the original
    // anchors for editing. Convert the four centres once for map lookup.
    // Approximate fit to corresponding terrain landmarks in the supplied
    // H7-4 recording (height units, centred viewport). Per-map perspective,
    // letterboxing and raised tiles may require a drag-view recalibration.
    public FieldGrid ForDrop(){
        if(!paused)return this;
        var g=Copy();g.paused=false;
        for(int i=0;i<4;i++){
            double x=(u[i]-.5)*aspect,y=v[i]-.5;
            double z=1-.090982*x-.005603*y;
            g.u[i]=.5+(.913736*x+.032371*y+.097167)/z/aspect;
            g.v[i]=.5+(-.077838*x+.920538*y-.000317)/z;
        }
        return g;
    }
    public double[] u=new double[4],v=new double[4];
    public FieldGrid Copy(){return new FieldGrid{rows=rows,cols=cols,aspect=aspect,paused=paused,vertices=vertices,u=(double[])u.Clone(),v=(double[])v.Clone()};}
    public bool Valid(){
        if(rows<2||cols<2||rows>40||cols>40||!(aspect>=.7&&aspect<=4.1)||
            u==null||v==null||u.Length!=4||v.Length!=4)return false;
        for(int i=0;i<4;i++){
            int j=(i+1)%4,k=(i+2)%4;
            if(!(u[i]>=0&&u[i]<=1&&v[i]>=0&&v[i]<=1))return false;
            if((u[j]-u[i])*(v[k]-v[j])-(v[j]-v[i])*(u[k]-u[j])<.002)return false;
        }
        return u[0]<u[1]&&u[3]<u[2]&&v[0]<v[3]&&v[1]<v[2];
    }
    // Compute the homography of the unit square onto the selected quadrilateral.
    void Transform(out double a,out double b,out double d,out double e,out double g,out double h){
        double x1=u[1]-u[2],x2=u[3]-u[2],x3=u[0]-u[1]+u[2]-u[3];
        double y1=v[1]-v[2],y2=v[3]-v[2],y3=v[0]-v[1]+v[2]-v[3];
        double det=x1*y2-x2*y1;
        g=(x3*y2-x2*y3)/det;h=(x1*y3-x3*y1)/det;
        a=u[1]*(1+g)-u[0];b=u[3]*(1+h)-u[0];d=v[1]*(1+g)-v[0];e=v[3]*(1+h)-v[0];
    }
    public PointF At(double col,double row){
        double a,b,d,e,g,h;Transform(out a,out b,out d,out e,out g,out h);
        double s=vertices?(col+.5)/cols:col/(cols-1),t=vertices?(row+.5)/rows:row/(rows-1),q=1+g*s+h*t;
        return new PointF((float)((a*s+b*t+u[0])/q),(float)((d*s+e*t+v[0])/q));
    }
    // Outer boundary quad TL,TR,BR,BL. Legacy grids extend half a cell beyond
    // their outer corner centres; vertex grids use the stored vertices directly.
    public PointF[] Boundary(){
        double a,b,d,e,g,h;Transform(out a,out b,out d,out e,out g,out h);
        double cs=vertices||cols<2?0:.5/(cols-1),rs=vertices||rows<2?0:.5/(rows-1);
        double[] s={-cs,1+cs,1+cs,-cs},t={-rs,-rs,1+rs,1+rs};
        var p=new PointF[4];
        for(int i=0;i<4;i++){
            double q=1+g*s[i]+h*t[i];
            p[i]=new PointF((float)((a*s[i]+b*t[i]+u[0])/q),(float)((d*s[i]+e*t[i]+v[0])/q));
        }
        return p;
    }
    public bool Lookup(Placement p,out int row,out int col){
        row=col=0;
        if(p==null||!p.Located||!Valid()||Math.Abs(aspect/p.aspect-1)>.012)return false;
        if(paused)return ForDrop().Lookup(p,out row,out col);
        double a,b,d,e,g,h;Transform(out a,out b,out d,out e,out g,out h);
        a-=p.x*g;b-=p.x*h;d-=p.y*g;e-=p.y*h;
        double det=a*e-b*d;
        if(Math.Abs(det)<1e-7)return false;
        double x=p.x-u[0],y=p.y-v[0];
        double s=(x*e-b*y)/det,t=(a*y-x*d)/det;
        if(vertices){
            if(!(s>=-1e-6&&s<=1+1e-6&&t>=-1e-6&&t<=1+1e-6))return false;
            s=Math.Max(0,Math.Min(1,s));t=Math.Max(0,Math.Min(1,t));
            row=Math.Min(rows,(int)Math.Floor(t*rows)+1);col=Math.Min(cols,(int)Math.Floor(s*cols)+1);return true;
        }
        double c=s*(cols-1),r=t*(rows-1);
        if(!(c>-.5&&c<cols-.5&&r>-.5&&r<rows-.5))return false;
        row=(int)Math.Floor(r+.5)+1;col=(int)Math.Floor(c+.5)+1;return true;
    }
}
// Only the current candidate is retained. Scale before queuing. Encode one
// small image only when a deployment is actually accepted by Tracker.
internal sealed class MapFrame {
    // Persistence limits differ by use: JPEG byte caps for Encode (thumbnail
    // 480 px wide vs calibration up to 896 px wide) and base64 character caps
    // for JSON strings (base64 expands bytes by 4/3). Do not interchange them.
    public const int ThumbnailBytes=125000;
    public const int CalibrationBytes=310000;
    public const int ThumbnailChars=170000;
    public const int CalibrationChars=415000;
    readonly int w,h;readonly byte[] data;
    public double Aspect;
    public MapFrame(Pixels p,bool calibration=false){
        Aspect=(double)p.W/p.H;
        w=Math.Min(calibration?896:480,p.W);h=Math.Max(1,(int)Math.Round(w/Aspect));
        data=new byte[w*h*4];
        int[] cols=new int[w];
        for(int x=0;x<w;x++)cols[x]=((2*x+1)*p.W/(2*w))*4;
        for(int y=0;y<h;y++){
            int row=((2*y+1)*p.H/(2*h))*p.Stride;
            for(int x=0,i=y*w*4;x<w;x++,i+=4){
                int j=row+cols[x];data[i]=p.Data[j];data[i+1]=p.Data[j+1];data[i+2]=p.Data[j+2];data[i+3]=255;
            }
        }
    }
    public string Encode(){
        using(var b=new Bitmap(w,h,PixelFormat.Format32bppRgb)){
            var bits=b.LockBits(new Rectangle(0,0,w,h),ImageLockMode.WriteOnly,b.PixelFormat);
            try{Marshal.Copy(data,0,bits.Scan0,data.Length);}finally{b.UnlockBits(bits);}
            using(var s=new MemoryStream()){
                b.Save(s,ImageFormat.Jpeg);
                return s.Length>(w>480?CalibrationBytes:ThumbnailBytes)?null:Convert.ToBase64String(s.GetBuffer(),0,(int)s.Length);
            }
        }
    }
    public static Bitmap Decode(string text){
        if(string.IsNullOrEmpty(text)||text.Length>CalibrationChars)return null;
        try{
            var bytes=Convert.FromBase64String(text);
            if(bytes.Length<32||bytes[0]!=255||bytes[1]!=216)return null;
            // Accept the bounded baseline JPEG format written above.
            int i=2;
            for(;i+10<bytes.Length&&bytes[i]==255;){
                int tag=bytes[i+1],n=bytes[i+2]*256+bytes[i+3];
                if(n<2||i+n+2>bytes.Length)return null;
                if(tag==192)break;
                if(tag!=219&&tag!=196&&tag!=254&&(tag<224||tag>239))return null;
                i+=n+2;
            }
            if(i+10>=bytes.Length||bytes[i+1]!=192)return null;
            int w=bytes[i+7]*256+bytes[i+8],h=bytes[i+5]*256+bytes[i+6];
            if(w<1||h<1||w>896||h>1280)return null;
            using(var s=new MemoryStream(bytes))
            using(var b=Image.FromStream(s,false,true)){
                return b.Width==w&&b.Height==h?new Bitmap(b):null;
            }
        }catch(Exception){return null;}
    }
}
}
