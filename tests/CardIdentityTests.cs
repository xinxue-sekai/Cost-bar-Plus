using System;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using RulerPlus;

// All interaction times and card choices here are simulated. When no
// external fixture is present, use generated text on a dark panel.
class CardIdentityTests {
    static Rec reader;
    static int fails;
    static void Test(bool passed,string name){
        if(!passed)fails++;
        Console.WriteLine((passed?"PASS ":"FAIL ")+name);
    }
    static Observation Panel(string name,bool token){
        var pixels=new Pixels();
        using(var image=new Bitmap(215,35))
        using(var g=Graphics.FromImage(image))
        using(var font=new Font("Microsoft YaHei",25,FontStyle.Bold,GraphicsUnit.Pixel)){
            g.Clear(Color.FromArgb(23,28,36));
            g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
            g.DrawString(name,font,Brushes.White,0,0);
            pixels.Copy(image);
        }
        return new Observation{W=1280,H=720,S=1.12,Green=true,Token=token,Name=pixels.Crop(0,0,215,35)};
    }
    static Gesture Press(int ms,int x){
        return new Gesture{Press=true,Begin=ms,End=ms,Down=new PointF(x,665)};
    }
    static string Name(CardIdentity i){return i.Best==null?"":i.Best.Text;}
    static CardIdentity Switch(Observation previous,bool observed=true){
        var identity=new CardIdentity();
        identity.Begin(Press(0,670));
        if(observed)identity.Observe(previous,previous.Token,40,reader,false,5,5);
        identity.Reset();identity.Reset();
        identity.Begin(Press(108,779));
        return identity;
    }
    static void Cases(Observation left,Observation right,Observation token,Observation item){
        float score;
        string a=reader.Name(left,out score),b=reader.Name(right,out score);
        string c=reader.Name(token,out score),d=reader.Name(item,out score);
        Test(a!=""&&b!=""&&a!=b&&c!=""&&d!=""&&c!=d,"distinct OCR test panels");
        var i=Switch(left);
        for(int t=120;t<230;t+=33)i.Observe(left,false,t,reader,false,4);
        Test(i.Best==null,"previous neighbour cannot supply the new identity");
        i.Observe(right,false,246,reader,true,4,4);
        Test(Name(i)==b&&!i.Best.Review,"single new reading after four stale ones");
        i=Switch(left,false);
        i.Observe(left,false,119,reader,false,4);
        i.Observe(left,false,154,reader,false,4);
        i.Observe(right,false,197,reader,false,4,4);
        i.Observe(right,false,246,reader,true,4,4);
        Test(Name(i)==b&&!i.Best.Review,"corrected press after tap without previous OCR");
        i=Switch(left,false);
        i.Observe(left,false,152,reader,false,4,5);
        Test(i.Best==null,"old raised slot is not the dragged card");
        i.Observe(right,false,161,reader,true,4,4);
        Test(Name(i)==b,"quick aligned release");
        i=Switch(left);
        for(int t=116;t<275;t+=27)i.Observe(left,false,t,reader,false,4);
        right.Center=new PointF(610,301);
        i.Observe(right,false,329,reader,true,4);
        Test(Name(i)==b,"OCR budget preserved for direction panel");
        right.Center=PointF.Empty;
        i=Switch(token);
        i.Observe(token,true,133,reader,false,4);
        i.Observe(token,true,170,reader,false,4);
        i.Observe(right,false,215,reader,false,4,4);
        i.Observe(right,false,292,reader,true,4);
        Test(Name(i)==b&&!i.IsToken,"operator ignores stale token class");
        i=Switch(left);
        i.Observe(left,false,134,reader,false,4);
        i.Observe(token,true,166,reader,false,4,4);
        i.Observe(token,true,207,reader,true,4,4);
        Test(Name(i)==c&&i.IsToken,"summon ignores stale operator class");
        i=Switch(token);
        i.Observe(token,true,138,reader,false,4);
        i.Observe(item,true,175,reader,false,4,4);
        i.Observe(item,true,222,reader,true,4,4);
        Test(Name(i)==d&&i.IsToken,"back-to-back different summons");
        foreach(int interval in new[]{15,25,50}){
            i=Switch(token);
            for(int t=110;t<260;t+=interval)i.Observe(token,true,t,reader,false,4,4);
            i.Observe(item,true,260,reader,false,4,4);
            Test(Name(i)==d&&i.IsToken&&!i.Best.Review,
                "new raised card has old label for 150 ms, one fresh sample at "+interval+" ms cadence");
        }
        i=Switch(left);
        for(int t=142;t<411;t+=52)i.Observe(right,false,t,reader,false,4,4);
        i.Observe(item,true,428,reader,true,4);
        Test(Name(i)==b&&!i.IsToken,"single late conflicting read cannot replace a stable name");
        i.Forget();i.Begin(Press(442,670));
        i.Observe(right,false,472,reader,false,5);
        Test(Name(i)==b,"no stale suppression across contexts");
        i.Reset();i.Begin(Press(1570,560));
        i.Observe(right,false,1613,reader,true,6);
        Test(Name(i)==b,"expired prior touch is ignored");
        i=Switch(left,false);
        i.Observe(left,false,119,reader,false,4,5);
        Test(i.Best==null,"mistap between captures still rejects the old raised slot");
        i.Observe(right,false,158,reader,false,4,4);
        Test(Name(i)==b&&!i.Best.Review,"accept the newly raised card after a missed first tap");
        i=Switch(token);
        i.Reset();i.Begin(Press(165,779));
        i.Observe(token,true,194,reader,true,4,4);
        Test(Name(i)==c,"same slot summon can be repeated");
    }
    static int Main(string[] args){
        reader=new Rec(args.Length>0?args[0]:Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"maa_resource"));
        Cases(Panel("多萝西",false),Panel("望",false),Panel("棋子",true),Panel("共振装置",true));
        Console.WriteLine("failures="+fails);
        return fails;
    }
}
