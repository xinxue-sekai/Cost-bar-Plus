using System;
using System.Collections.Generic;
using System.Drawing;
using RulerPlus;
class DeploymentTests {
 static int failures;
 static void Test(bool ok,string name){Console.WriteLine((ok?"PASS ":"FAIL ")+name);if(!ok)failures++;}
 static Gesture G(long ms,float x,float y,float tx,float ty){
  return new Gesture{Down=new PointF(x,y),Up=new PointF(tx,ty),Begin=ms-35,End=ms,Time=new Clock{Width=1280,Height=720,Elapsed=(int)ms}};
 }
 static Observation O(bool summon,bool aim){
  return new Observation{W=1280,H=720,S=1.1,Green=!aim,Facing=aim,Token=summon,Center=aim?new PointF(690,323):PointF.Empty,CancelAt=aim?new PointF(536,187):PointF.Empty};
 }
 static SlotSample Card(bool token,bool cooling){
  var c=new SlotSample{Token=token,Cooling=cooling,Normal=cooling};
  for(int i=0;i<c.Gray.Length;i++)c.Gray[i]=(byte)(cooling?40:(((i*37+i/15*13)%7)*35+15));
  return c;
 }
 static void Read(Deployment d,long ms,Observation o,SlotSample stamp,int phase,bool held,params Gesture[] g){
  d.Feed(ms,o,stamp,phase,held,new List<Gesture>(g),null);
 }
 static void Start(Deployment d,bool token,int t=0){
  Read(d,t,O(token,false),Card(token,false),2,true,new Gesture{Press=true,End=t,Begin=t,Down=new PointF(1050,676)});
  Read(d,t+49,O(token,false),Card(token,false),2,true);
  Read(d,t+110,O(token,false),Card(token,false),2,false,G(t+110,1050,676,690,323));
 }
 static void End(Deployment d,bool cool,int t=0){
  for(int i=0;i<26;i++)Read(d,t+245+i*45,null,Card(false,cool),8,false);
 }
 static void WideBench(){
  var p=new Pixels{W=1280,H=720,Stride=5120,Data=new byte[5120*720]};
  // At this UI scale the eighth card starts at 332 and ends at 450.
  // A press near its right edge used to sample the card on its right.
  var o=O(true,false);o.Bar=338;o.S=118.5/96;
  SlotSample.Read(p,434,o);
  foreach(int offset in new[]{118,0}){
   Array.Clear(p.Data,0,p.Data.Length);
   for(int y=605;y<720;y++)for(int x=332+offset;x<450+offset;x++){
    int k=p.Stride*y+x*4;
    p.Data[k+2]=72;
    if(Math.Abs(y-664)<6&&Math.Abs(x-offset-391)<15)p.Data[k]=p.Data[k+1]=p.Data[k+2]=245;
   }
   Test(SlotSample.Read(p,434,null).Cooling==(offset==0),offset==0?
    "first summon keeps its measured slot after panel closes":"adjacent cooldown is not the summon");
  }
 }
 static int Main(){
  WideBench();
  var events=new List<Entry>();var d=new Deployment(events.Add);
  for(int category=0;category<2;category++)for(int face=0;face<4;face++){
   events.Clear();d.Reset();Start(d,category==1);
   Read(d,145,O(category==1,true),null,2,false);
   Read(d,222,null,null,8,false,G(222,689,329,690+new[]{0,153,0,-146}[face],323+new[]{-133,0,138,0}[face]));
   End(d,true);
   Test(events.Count==1&&events[0].placement.direction==Placement.Directions[2+face]&&
     (events[0].kind=="summon")== (category==1),"directed "+(category==1?"summon ":"operator ")+Placement.Directions[2+face]);
  }
  events.Clear();d.Reset();Start(d,true);End(d,true);
  Test(events.Count==1&&events[0].kind=="summon"&&events[0].placement.direction=="none","darkened single-drop, verified cooldown");
  events.Clear();d.Reset();Start(d,true);End(d,false);Test(events.Count==0,"unchanged card cannot confirm a drop");
  foreach(bool cool in new[]{true,false}){
   events.Clear();d.Reset();Start(d,true);
   Read(d,192,null,null,8,false,G(192,1230,48,1231,48));
   End(d,cool);
   Test(cool?events.Count==1&&events[0].elapsed_frames==110&&events[0].placement.direction=="none":events.Count==0,
     cool?"pause tap 82ms after first summon keeps original time and no direction":"pause alone cannot confirm a summon");
  }
  int empty=0;
  for(int mode=0;mode<4;mode++)foreach(int delay in new[]{0,200,1000,4000}){
   events.Clear();d.Reset();Start(d,true);Read(d,143,O(true,true),null,2,false);
   Gesture g=mode==0?G(207+delay,536,187,538,189):mode==1?G(207+delay,795,345,690,320):mode==2?
     new Gesture{Cancel=true,End=207+delay,Begin=207+delay}:G(207+delay,702,320,701,322);
   Read(d,210+delay,O(true,true),null,2,false,g);End(d,true,delay);
   if(events.Count==0)empty++;
  }
  Test(empty==16,"16 cancel sequences, including red cross, centre return and keyboard veto");
  events.Clear();d.Reset();Start(d,false);Read(d,143,O(false,true),null,2,false);
  Read(d,208,null,null,8,false,G(208,536,187,780,187));End(d,true);
  Test(events.Count==0,"drag begun on cancel is not a facing swipe");
  events.Clear();d.Reset();Start(d,false);Read(d,143,O(false,true),null,2,false);
  Read(d,208,O(false,true),null,2,false,G(208,690,323,790,323));
  Read(d,350,null,null,2,false);
  Read(d,372,null,null,8,false,G(372,536,187,537,187));End(d,true,200);
  Test(events.Count==0,"still choosing direction after a swipe, then cancel");
  foreach(bool esc in new[]{true,false}){
   events.Clear();d.Reset();Start(d,false);Read(d,143,O(false,true),null,2,false);
   Gesture abort=esc?new Gesture{Cancel=true,End=175}:G(175,536,187,538,189);
   Read(d,204,O(true,false),Card(true,false),2,true,abort,new Gesture{Press=true,Begin=188,End=188,Down=new PointF(1050,676)});
   Read(d,267,O(true,false),Card(true,false),2,false,G(267,1050,676,730,323));End(d,true,160);
   Test(events.Count==1&&events[0].kind=="summon"&&events[0].elapsed_frames==267,
      "fresh press in same sample as "+(esc?"keyboard veto":"cancel click"));
  }
  events.Clear();d.Reset();Start(d,false);Read(d,143,O(false,true),null,2,false);
  Read(d,233,O(true,false),Card(true,false),2,true,G(202,690,323,810,323),
       new Gesture{Press=true,Begin=222,End=222,Down=new PointF(1050,676)});
  Read(d,313,O(true,false),Card(true,false),2,false,G(313,1050,676,730,323));End(d,true,210);
  Test(events.Count==2&&events[0].placement.direction=="right"&&events[1].kind=="summon",
       "valid direction followed immediately by a fresh card");
  events.Clear();d.Reset();Start(d,false);Read(d,158,null,null,0,false,new Gesture{Cancel=true,End=150});
  Start(d,true,185);End(d,true,185);
  Test(events.Count==1&&events[0].kind=="summon"&&events[0].elapsed_frames==295,"fast cancellation then distinct summon");
  events.Clear();d.Reset();Start(d,true);d.Reset();End(d,true);Test(events.Count==0,"recording stop rejects unconfirmed card");
  var grid=new FieldGrid{rows=6,cols=9,aspect=16.0/9,paused=true,u=new[]{.22,.82,.85,.14},v=new[]{.19,.19,.78,.78}};
  var image=grid.ForDrop();int right=0;
  for(int j=0;j<6;j++)for(int i=0;i<9;i++){var p=image.At(i,j);int a,b;if(grid.Lookup(new Placement{x=p.X,y=p.Y},out a,out b)&&a==j+1&&b==i+1)right++;}
  Test(right==54&&grid.paused&&grid.u[0]==.22,"pause view conversion and preservation of calibration anchors");
  Console.WriteLine("failures="+failures);return failures;
 }
}
