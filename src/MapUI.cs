using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace RulerPlus {
internal sealed class MapView:Control {
    Placement mark;FieldGrid grid;Bitmap image;string encoded,empty;
    public int Corners;
    public bool Lines;
    public Action<double,double> Pick;
    public MapView(Control owner,int x,int y,int w,int h){
        Bounds=new Rectangle(x,y,w,h);DoubleBuffered=true;ResizeRedraw=true;
        BackColor=Color.FromArgb(24,42,56);owner.Controls.Add(this);TabStop=false;
    }
    public void Bind(Placement point,FieldGrid board,string hint){
        if(ReferenceEquals(mark,point)&&ReferenceEquals(board,grid)&&empty==hint)return;
        mark=point;grid=board;empty=hint;
        string value=point==null?null:point.photo;
        if(value!=encoded){
            if(image!=null)image.Dispose();
            image=MapFrame.Decode(value);encoded=value;
        }
        Invalidate();
    }
    protected override void Dispose(bool disposing){if(disposing&&image!=null){image.Dispose();image=null;}base.Dispose(disposing);}
    internal Rectangle Fit(){
        double ratio=mark==null?16.0/9:mark.aspect;
        int w=Math.Min(Width,(int)Math.Round(Height*ratio)),h=Math.Min(Height,(int)Math.Round(Width/ratio));
        return new Rectangle((Width-w)/2,(Height-h)/2,w,h);
    }
    protected override void OnMouseDown(MouseEventArgs e){
        base.OnMouseDown(e);var r=Fit();
        if(Pick!=null&&e.Button==MouseButtons.Left&&r.Contains(e.Location)){
            Pick((e.X-r.X)/(double)r.Width,(e.Y-r.Y)/(double)r.Height);Invalidate();
        }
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
    protected override void OnPaint(PaintEventArgs e){
        var g=e.Graphics;var box=Fit();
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
                using(var pen=new Pen(Color.FromArgb(196,116,255,227),1.2f)){
                    for(int i=0;i<grid.rows;i++)g.DrawLine(pen,Project(box,grid.At(0,i)),Project(box,grid.At(grid.cols-1,i)));
                    for(int i=0;i<grid.cols;i++)g.DrawLine(pen,Project(box,grid.At(i,0)),Project(box,grid.At(i,grid.rows-1)));
                }
            }
            for(int i=0;i<Corners;i++){
                var p=Project(box,grid.u[i],grid.v[i]);
                g.FillEllipse(Brushes.Orange,p.X-10,p.Y-10,20,20);
                TextRenderer.DrawText(g,(i+1).ToString(),Style.F(14,true),new Rectangle((int)p.X-12,(int)p.Y-11,24,22),
                     Style.Ink,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
            }
        }
        if(mark!=null&&mark.Located)Pin(g,Project(box,mark.x,mark.y),Math.Max(6,Math.Min(14,Width/32)),mark.direction);
        else if(!string.IsNullOrEmpty(empty))
            TextRenderer.DrawText(g,empty,Style.F(14,true),ClientRectangle,Color.FromArgb(179,208,217),
                TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
    }
}
internal sealed class GridBox:Form {
    public FieldGrid Result;
    MapView map;Label step;Button done,undo;NumericUpDown nrow,ncol;Placement point;
    public GridBox(Placement p,FieldGrid saved,bool paused=false){
        point=p;Text=paused?"暂停取图 · 校准本局地图":"部署视角 · 校准本局地图";BackColor=Color.White;AutoScaleMode=AutoScaleMode.None;
        FormBorderStyle=FormBorderStyle.FixedDialog;MinimizeBox=MaximizeBox=false;StartPosition=FormStartPosition.CenterParent;
        ClientSize=new Size(798,604);Font=Style.F(14);
        Result=saved==null?new FieldGrid{rows=6,cols=9,aspect=p.aspect}:saved.Copy();
        Style.Text(this,"地图格数",22,15,90,30,17,Style.Ink,true);
        nrow=Count(120,Result.rows);Style.Text(this,"行",188,16,30,28,14,Style.Sub);
        ncol=Count(221,Result.cols);Style.Text(this,"列",289,16,30,28,14,Style.Sub);
        Style.Text(this,"从左上角第 1 行、第 1 列开始计数",363,12,385,34,14,Style.Sub);
        step=Style.Text(this,"",22,50,755,30,15,Style.Accent,true);
        map=new MapView(this,22,87,754,415){Lines=true,Cursor=Cursors.Cross,Corners=saved==null?0:4};
        map.Bind(p,Result,"");
        map.Pick=delegate(double x,double y){
            if(map.Corners>=4)return;
            if(map.Corners==0)Result.aspect=p.aspect;
            int i=map.Corners++;Result.u[i]=x;Result.v[i]=y;RefreshGrid();
        };
        Result.paused=paused;
        Style.Text(this,paused?"暂停与拖卡视角不同，程序会估算落点。若格号有偏差，可用部署图重新校准。":"点四角格子的中心。交点应对准格心。仅用于这局同一视角，切换地图后需重新校准。",22,507,758,28,13,Style.Sub);
        undo=Style.Btn(this,"撤回一点",22,548,92,37,delegate{if(map.Corners>0)map.Corners--;RefreshGrid();});
        Style.Btn(this,"重新选点",124,548,92,37,delegate{map.Corners=0;RefreshGrid();});
        Style.Btn(this,"取消校准",225,548,92,37,delegate{Result=null;DialogResult=DialogResult.OK;}).Enabled=saved!=null;
        CancelButton=Style.Btn(this,"返回",570,548,86,37,()=>Close());
        done=Style.Btn(this,"应用到本局",665,548,111,37,delegate{DialogResult=DialogResult.OK;},true);
        nrow.ValueChanged+=delegate{RefreshGrid();};ncol.ValueChanged+=delegate{RefreshGrid();};RefreshGrid();
    }
    NumericUpDown Count(int x,int n){
        var a=new NumericUpDown{Minimum=2,Maximum=40,Value=n,Bounds=new Rectangle(x,19,62,30)};Controls.Add(a);return a;
    }
    void RefreshGrid(){
        Result.rows=(int)nrow.Value;Result.cols=(int)ncol.Value;
        var names=new[]{"左上","右上","右下","左下"};int count=map.Corners;
        undo.Enabled=count>0;done.Enabled=count==4&&Result.Valid()&&Math.Abs(Result.aspect/point.aspect-1)<.012;
        step.Text=count<4?string.Format("第 {0} / 4 步    请点{1}角格子的中心    ·    左上 → 右上 → 右下 → 左下",count+1,names[count]):
            done.Enabled?(Result.paused?"检查交点是否对准格心，再点应用到本局":"检查网格    ·    选中记录   "+point.Place(Result)):"四角位置或画幅不匹配，请重新选点";
        step.ForeColor=count==4&&!done.Enabled?Style.Warn:Style.Accent;map.Invalidate();
    }
}
}
