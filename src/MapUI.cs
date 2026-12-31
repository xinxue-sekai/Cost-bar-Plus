using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RulerPlus {
internal sealed class MapView:Control {
    Placement mark;FieldGrid grid;Bitmap image;string encoded,empty;
    public int Corners;
    public bool Lines;
    public Action<double,double> Pick;
    public Action<int,double,double> MoveVertex;
    bool dragging;int dragIndex=-1;
    internal MapView():this(null,0,0,1,1){}
    public MapView(Control owner,int x,int y,int w,int h){
        Bounds=new Rectangle(x,y,w,h);DoubleBuffered=true;ResizeRedraw=true;
        BackColor=Color.FromArgb(24,42,56);if(owner!=null)owner.Controls.Add(this);TabStop=false;
    }
    // Render the exact MapView painting into an opaque 160x90 RGBA buffer.
    internal static byte[] RenderRgba(Placement mark,FieldGrid grid,string hint,int width,int height){
        using(var view=new MapView(null,0,0,width,height)){
            view.Bind(mark,grid,hint);
            using(var bmp=new Bitmap(width,height,PixelFormat.Format32bppArgb)){
                using(var g=Graphics.FromImage(bmp))view.PaintMap(g,width,height);
                var bits=bmp.LockBits(new Rectangle(0,0,width,height),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
                try{
                    byte[] row=new byte[width*4],rgba=new byte[width*height*4];
                    for(int y=0;y<height;y++){
                        Marshal.Copy(new IntPtr(bits.Scan0.ToInt64()+y*bits.Stride),row,0,width*4);
                        int o=y*width*4;
                        for(int x=0;x<width;x++){
                            int i=x*4;
                            rgba[o+i]=row[i+2];rgba[o+i+1]=row[i+1];rgba[o+i+2]=row[i];rgba[o+i+3]=255;
                        }
                    }
                    return rgba;
                }finally{bmp.UnlockBits(bits);}
            }
        }
    }
    public void Bind(Placement point,FieldGrid board,string hint){
        if(ReferenceEquals(mark,point)&&ReferenceEquals(grid,board)&&empty==hint)return;
        mark=point;grid=board;empty=hint;
        string value=point==null?null:point.photo;
        if(value!=encoded){
            if(image!=null)image.Dispose();
            image=MapFrame.Decode(value);encoded=value;
        }
        Invalidate();
    }
    protected override void Dispose(bool disposing){if(disposing&&image!=null){image.Dispose();image=null;}base.Dispose(disposing);}
    internal Rectangle Fit(){return Fit(Width,Height);}
    Rectangle Fit(int width,int height){
        double ratio=mark==null?16.0/9:mark.aspect;
        if(width<2||height<2||!(ratio>0.01))return new Rectangle(0,0,Math.Max(0,width),Math.Max(0,height));
        int w=Math.Min(width,Math.Max(1,(int)Math.Round(height*ratio))),h=Math.Min(height,Math.Max(1,(int)Math.Round(width/ratio)));
        return new Rectangle((width-w)/2,(height-h)/2,w,h);
    }
    int VertexAt(Rectangle r,Point mouse){
        if(Corners<4||grid==null)return -1;
        float unit=Math.Max(1,Math.Min(r.Width,r.Height));
        float radius=Math.Max(10,Math.Min(24,unit*.028f));
        float tolerance=Math.Max(18f,radius+4f);
        int best=-1;float bestDist=tolerance*tolerance;
        for(int i=0;i<4;i++){
            var p=Project(r,grid.u[i],grid.v[i]);
            float dx=mouse.X-p.X,dy=mouse.Y-p.Y,d=dx*dx+dy*dy;
            if(d<=bestDist){bestDist=d;best=i;}
        }
        return best;
    }
    double Clamp01(double value){return Math.Max(0,Math.Min(1,value));}
    protected override void OnMouseDown(MouseEventArgs e){
        base.OnMouseDown(e);var r=Fit();
        if(e.Button==MouseButtons.Left&&r.Width>0&&r.Height>0){
            if(!dragging&&MoveVertex!=null){
                int hit=VertexAt(r,e.Location);
                if(hit>=0){dragging=true;dragIndex=hit;Capture=true;Cursor=Cursors.SizeAll;return;}
            }
            if(Pick!=null&&r.Contains(e.Location)){
                Pick(Clamp01((e.X-r.X)/(double)r.Width),Clamp01((e.Y-r.Y)/(double)r.Height));Invalidate();
            }
        }
    }
    protected override void OnMouseMove(MouseEventArgs e){
        base.OnMouseMove(e);
        if(!dragging||dragIndex<0||MoveVertex==null)return;
        var r=Fit();
        if(r.Width<=0||r.Height<=0)return;
        MoveVertex(dragIndex,Clamp01((e.X-r.X)/(double)r.Width),Clamp01((e.Y-r.Y)/(double)r.Height));
        Invalidate();
    }
    protected override void OnMouseUp(MouseEventArgs e){
        base.OnMouseUp(e);
        if(!dragging||e.Button!=MouseButtons.Left)return;
        if(dragIndex>=0&&MoveVertex!=null){
            var r=Fit();
            if(r.Width>0&&r.Height>0){
                MoveVertex(dragIndex,Clamp01((e.X-r.X)/(double)r.Width),Clamp01((e.Y-r.Y)/(double)r.Height));
                Invalidate();
            }
        }
        dragging=false;dragIndex=-1;Capture=false;Cursor=Cursors.Cross;
    }
    protected override void OnMouseCaptureChanged(EventArgs e){
        base.OnMouseCaptureChanged(e);
        if(!Capture&&dragging){dragging=false;dragIndex=-1;Cursor=Cursors.Cross;}
    }
    static PointF Project(Rectangle r,double u,double v){return new PointF((float)(r.X+r.Width*u),(float)(r.Y+r.Height*v));}
    static PointF Project(Rectangle r,PointF p){return Project(r,p.X,p.Y);}
    static void Pin(Graphics g,PointF p,int size,string dir){
        float x=p.X,y=p.Y,r=size;
        int k=Array.IndexOf(Placement.Directions,dir);
        Color mint=Color.FromArgb(93,255,225);
        using(var outline=new Pen(Color.FromArgb(232,9,24,36),r*.62f))
        using(var light=new Pen(mint,r*.29f))
        using(var shadow=new SolidBrush(Color.FromArgb(135,8,25,32))){
            if(k>=2){
                float dx=k==3?1:k==5?-1:0,dy=k==2?-1:k==4?1:0;
                var end=new PointF(x+dx*r*3.1f,y+dy*r*3.1f);
                var head=new[]{new PointF(end.X-r*(dx+.78f*dy),end.Y-r*(dy-.78f*dx)),end,
                              new PointF(end.X-r*(dx-.78f*dy),end.Y-r*(dy+.78f*dx))};
                foreach(var pen in new[]{outline,light}){
                    pen.StartCap=pen.EndCap=LineCap.Round;pen.LineJoin=LineJoin.Round;
                    g.DrawLine(pen,p,end);g.DrawLines(pen,head);
                }
            }
            g.FillEllipse(shadow,x-r,y-r,2*r,2*r);
            g.DrawEllipse(outline,x-r,y-r,2*r,2*r);g.DrawEllipse(light,x-r,y-r,2*r,2*r);
            g.FillEllipse(Brushes.White,x-.35f*r,y-.35f*r,.7f*r,.7f*r);
        }
    }
    protected override void OnPaint(PaintEventArgs e){PaintMap(e.Graphics,ClientSize.Width,ClientSize.Height);}
    void PaintMap(Graphics g,int width,int height){
        var box=Fit(width,height);
        float unit=Math.Max(1,Math.Min(box.Width,box.Height));
        g.Clear(Color.FromArgb(15,29,42));g.SmoothingMode=SmoothingMode.AntiAlias;
        if(image!=null){
            g.InterpolationMode=InterpolationMode.HighQualityBilinear;
            g.DrawImage(image,box);
            using(var tint=new SolidBrush(Color.FromArgb(Lines?12:38,4,15,26)))g.FillRectangle(tint,box);
        }else{
            using(var bg=new SolidBrush(Color.FromArgb(32,55,70)))g.FillRectangle(bg,box);
            using(var pen=new Pen(Color.FromArgb(35,126,180,190),1)){
                for(int i=1;i<4;i++){
                    float u=box.Left+box.Width*i*.25f,v=box.Top+box.Height*i*.25f;
                    g.DrawLine(pen,u,box.Top,u,box.Bottom);g.DrawLine(pen,box.Left,v,box.Right,v);
                }
            }
        }
        if(Lines&&grid!=null){
            if(Corners==4&&grid.Valid()){
                float weight=Math.Max(1.2f,Math.Min(2.6f,unit/300f));
                using(var pen=new Pen(Color.FromArgb(196,116,255,227),weight)){
                    if(grid.vertices){
                        // Vertex mode: u/v are outer boundary vertices; draw every cell boundary.
                        for(int i=0;i<=grid.cols;i++){
                            double c=i-.5;
                            g.DrawLine(pen,Project(box,grid.At(c,-.5)),Project(box,grid.At(c,grid.rows-.5)));
                        }
                        for(int j=0;j<=grid.rows;j++){
                            double r=j-.5;
                            g.DrawLine(pen,Project(box,grid.At(-.5,r)),Project(box,grid.At(grid.cols-.5,r)));
                        }
                    }else{
                        // Legacy mode: u/v are corner cell centres; keep centre-based grid.
                        for(int i=0;i<grid.rows;i++)g.DrawLine(pen,Project(box,grid.At(0,i)),Project(box,grid.At(grid.cols-1,i)));
                        for(int i=0;i<grid.cols;i++)g.DrawLine(pen,Project(box,grid.At(i,0)),Project(box,grid.At(i,grid.rows-1)));
                    }
                }
            }
            float radius=Math.Max(10,Math.Min(24,unit*.028f));
            int labelSize=Math.Max(14,(int)Math.Round(radius*1.15f));
            var labelFont=Style.F(labelSize,true);
            for(int i=0;i<Corners;i++){
                var p=Project(box,grid.u[i],grid.v[i]);
                g.FillEllipse(Brushes.Orange,p.X-radius,p.Y-radius,2*radius,2*radius);
                int side=(int)Math.Round(radius*2.4f);
                TextRenderer.DrawText(g,(i+1).ToString(),labelFont,
                     new Rectangle((int)Math.Round(p.X)-side/2,(int)Math.Round(p.Y)-side/2,side,side),
                     Style.Ink,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
            }
        }
        int pinSize=(int)Math.Max(8,Math.Min(22,unit/26f));
        if(mark!=null&&mark.Located)Pin(g,Project(box,mark.x,mark.y),pinSize,mark.direction);
        else if(!string.IsNullOrEmpty(empty))
            TextRenderer.DrawText(g,empty,Style.F(Math.Max(14,Math.Min(22,(int)Math.Round(unit/24f))),true),new Rectangle(0,0,width,height),
                Color.FromArgb(179,208,217),TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
    }
}
internal sealed class GridBox:Form {
    public FieldGrid Result;
    MapView map;Label title,rowLabel,colLabel,hint,step,note;Button done,undo,reset,cancel,back;NumericUpDown nrow,ncol;Placement point;
    bool pausedBox;
    public GridBox(Placement p,FieldGrid saved,bool paused=false){
        point=p;pausedBox=paused;
        Text=paused?"暂停取图 · 校准本局地图":"部署视角 · 校准本局地图";BackColor=Color.White;
        AutoScaleMode=AutoScaleMode.Dpi;FormBorderStyle=FormBorderStyle.Sizable;MinimizeBox=MaximizeBox=true;
        StartPosition=FormStartPosition.CenterParent;ClientSize=new Size(960,720);MinimumSize=new Size(820,680);Font=Style.F(14);
        Result=saved==null?new FieldGrid{rows=6,cols=9,aspect=p.aspect,vertices=true}:saved.Copy();
        title=Style.Text(this,"地图格数",24,14,120,38,20,Style.Ink,true);
        rowLabel=Style.Text(this,"行",0,16,30,34,16,Style.Sub);
        nrow=Count(Result.rows);nrow.Font=Style.F(16);
        colLabel=Style.Text(this,"列",0,16,30,34,16,Style.Sub);
        ncol=Count(Result.cols);ncol.Font=Style.F(16);
        hint=Style.Text(this,"从左上角第 1 行、第 1 列开始计数",0,16,200,34,14,Style.Sub);
        step=Style.Text(this,"",24,58,755,38,17,Style.Accent,true);
        map=new MapView(this,24,104,754,415){Lines=true,Cursor=Cursors.Cross,Corners=saved==null?0:4};
        map.Bind(p,Result,"");
        map.Pick=delegate(double x,double y){
            if(map.Corners>=4)return;
            if(map.Corners==0)Result.aspect=p.aspect;
            Result.vertices=true;
            int i=map.Corners++;Result.u[i]=x;Result.v[i]=y;RefreshGrid();
        };
        map.MoveVertex=delegate(int i,double x,double y){
            if(i<0||i>=4)return;
            Result.u[i]=x;Result.v[i]=y;RefreshGrid();
        };
        Result.paused=paused;
        note=Style.Text(this,"",24,507,758,54,15,Style.Sub);note.AutoEllipsis=false;
        undo=Style.Btn(this,"撤回一点",24,548,112,44,delegate{if(map.Corners>0)map.Corners--;RefreshGrid();});
        reset=Style.Btn(this,"重新选点",146,548,112,44,delegate{map.Corners=0;Result.vertices=true;RefreshGrid();});
        cancel=Style.Btn(this,"取消校准",268,548,112,44,delegate{Result=null;DialogResult=DialogResult.OK;});cancel.Enabled=saved!=null;
        back=Style.Btn(this,"返回",0,548,98,44,()=>Close());
        done=Style.Btn(this,"应用到本局",0,548,136,44,delegate{DialogResult=DialogResult.OK;},true);
        foreach(var b in new[]{undo,reset,cancel,back,done})b.Font=Style.F(15,true);
        CancelButton=back;
        nrow.ValueChanged+=delegate{RefreshGrid();};ncol.ValueChanged+=delegate{RefreshGrid();};
        Resize+=delegate{LayoutBox();};
        LayoutBox();RefreshGrid();
    }
    NumericUpDown Count(int n){
        var a=new NumericUpDown{Minimum=2,Maximum=40,Value=n,Bounds=new Rectangle(0,19,76,34)};Controls.Add(a);return a;
    }
    void LayoutBox(){
        if(map==null)return;
        int w=ClientSize.Width,h=ClientSize.Height,margin=24;
        title.SetBounds(margin,14,120,38);
        int x=margin+128;
        rowLabel.SetBounds(x,16,32,34);x+=36;
        nrow.SetBounds(x,19,76,34);x+=88;
        colLabel.SetBounds(x,16,32,34);x+=36;
        ncol.SetBounds(x,19,76,34);x+=88;
        hint.SetBounds(x,16,Math.Max(80,w-margin-x),34);
        step.SetBounds(margin,58,Math.Max(120,w-2*margin),38);
        int buttonH=44,bottomPad=14,noteH=54,gap=12;
        int btnY=h-bottomPad-buttonH,noteY=btnY-gap-noteH,mapTop=104;
        note.SetBounds(margin,noteY,Math.Max(120,w-2*margin),noteH);
        int mapH=Math.Max(120,noteY-8-mapTop);
        map.SetBounds(margin,mapTop,Math.Max(120,w-2*margin),mapH);
        undo.SetBounds(margin,btnY,112,buttonH);
        reset.SetBounds(margin+122,btnY,112,buttonH);
        cancel.SetBounds(margin+244,btnY,112,buttonH);
        int doneW=136,backW=98;
        int doneX=w-margin-doneW;
        done.SetBounds(doneX,btnY,doneW,buttonH);
        back.SetBounds(doneX-10-backW,btnY,backW,buttonH);
    }
    void RefreshGrid(){
        Result.rows=(int)nrow.Value;Result.cols=(int)ncol.Value;
        note.Text=pausedBox
            ?"点地图四个外边界顶点（左上、右上、右下、左下）。网格线按格子边界绘制。暂停与拖卡视角不同，程序会估算落点；若格号有偏差，可用部署图重新校准。"
            :"点地图四个外边界顶点（左上、右上、右下、左下）。网格线按格子边界绘制。仅用于这局同一视角，切换地图后需重新校准。";
        var names=new[]{"左上","右上","右下","左下"};int count=map.Corners;
        undo.Enabled=count>0;done.Enabled=count==4&&Result.Valid()&&Math.Abs(Result.aspect/point.aspect-1)<.012;
        step.Text=count<4?string.Format("第 {0} / 4 步    请点地图外边界{1}顶点    ·    左上 → 右上 → 右下 → 左下",count+1,names[count]):
            done.Enabled?(Result.paused?"检查网格是否贴合外边界，再点应用到本局":"检查网格    ·    选中记录   "+point.Place(Result)):"四个顶点位置或画幅不匹配，请重新选点";
        step.ForeColor=count==4&&!done.Enabled?Style.Warn:Style.Accent;map.Invalidate();
    }
}
}
