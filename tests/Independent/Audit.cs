using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Reflection;
using System.Runtime.Serialization;
using System.Drawing;
using System.Collections.Generic;
using System.Globalization;
using TempPulse;

// Independent scenario runner. All device samples are manufactured in memory.
class VitalsReview {
 static int failures, checks;
 static void Test(string name, Func<bool> run) {
  ++checks;
  try {bool ok=run(); if(!ok)failures++;Console.WriteLine((ok?"PASS ":"REVIEW ")+name);}
  catch(Exception ex){failures++;Console.WriteLine("HARNESS-ERROR "+name+" "+ex.GetBaseException().Message);}
 }
 static void Detail(string s){Console.WriteLine("  "+s);}
 static readonly BindingFlags Flags=BindingFlags.NonPublic|BindingFlags.Instance;
 static void Set(object o,string name,object v){o.GetType().GetField(name,Flags).SetValue(o,v);}
 static NativeSensorEngine Mock(){
  var e=(NativeSensorEngine)FormatterServices.GetUninitializedObject(typeof(NativeSensorEngine));
  Set(e,"_hwInfoNameBuf",new byte[128]);Set(e,"_mahmNameBuf",new byte[260]);Set(e,"_gpuName","AMD Radeon RX 7600S");Set(e,"_videoAdapterCount",2);
  return e;
 }
 static object Invoke(object e,string name,object[] a){return e.GetType().GetMethod(name,Flags).Invoke(e,a);}
 static void Put(MemoryMappedViewAccessor v,int o,string s){var b=Encoding.ASCII.GetBytes(s+"\0");v.WriteArray(o,b,0,b.Length);}
 class Table:IDisposable{
  MemoryMappedFile file;
  public MemoryMappedViewAccessor v;
  public Table(string first,string second){
   file=MemoryMappedFile.CreateNew(Environment.GetEnvironmentVariable("VITALS_TEST_MAP"),4096);
   v=file.CreateViewAccessor();v.Write(0,0x53695748);v.Write(4,2);v.Write(8,1);v.Write(12,(long)(DateTime.UtcNow-new DateTime(1970,1,1)).TotalSeconds);
   v.Write(20,44);v.Write(24,264);v.Write(28,2);v.Write(32,572);v.Write(36,292);v.Write(40,2);
   Put(v,52,first);Put(v,316,second);
  }
  public void Row(int i,int group,int type,string label,double val,string unit){
   int o=572+292*i;v.Write(o,type);v.Write(o+4,group);v.Write(o+8,i+1);Put(v,o+12,label);Put(v,o+268,unit);v.Write(o+284,val);
  }
  public void Dispose(){v.Dispose();file.Dispose();}
 }
 static bool Cpu(string group,string label,double expected){
  using(var t=new Table(group,"CPU [#0]: AMD Ryzen 7 9700X")){
   t.Row(0,0,5,label,145,"W");t.Row(1,1,5,"CPU Package Power",34,"W");
   object[] a={0f};bool ok=(bool)Invoke(Mock(),"TryReadHwInfoCpuPower",a);
   Detail(label+" first, expected="+expected+" W, returned="+(ok?a[0].ToString():"N/A"));return ok&&(float)a[0]==expected;
  }
 }
 static bool Disk(string group,string firstLabel,string target,bool want){
  using(var t=new Table(group,"Other")){
   t.Row(0,0,1,firstLabel,firstLabel=="Drive Temperature"&&want?39:81,"C");t.Row(1,0,1,"Drive Temperature",39,"C");
   object[] a={target,0f};bool ok=(bool)Invoke(Mock(),"TryReadHwInfoDriveTemp",a);
   Detail(target+" -> "+group+" first="+firstLabel+" returned="+(ok?a[1].ToString():"N/A"));return ok==want&&(!ok||(float)a[1]==39);
  }
 }
 const string Model="AMD Radeon RX 7600S";
 static bool Hot(string other,string label,bool ambiguous){
  using(var t=new Table("GPU [#0]: "+other,"GPU [#1]: "+Model)){
   t.Row(0,0,1,label,105,"C");t.Row(1,1,1,"GPU Hot Spot Temperature",67,"C");
   object[] a={false,0f,"",false,0f,""};Invoke(Mock(),"TryReadFallbackGpuExtraTemps",a);
   Detail("HS="+((bool)a[0]?a[1].ToString():"N/A"));return ambiguous?!(bool)a[0]:((bool)a[0]&&(float)a[1]==67);
  }
 }
 static bool GpuLimit(bool power){
  using(var t=new Table("GPU [#0]: "+Model,"Other")){
   t.Row(0,0,power?5:1,power?"GPU Power Limit":"GPU Temperature Limit",power?180:88,power?"W":"C");
   t.Row(1,0,power?5:1,power?"GPU Power":"GPU Temperature",power?62:41,power?"W":"C");
   bool a,b,c,d;float tc,w;int m,n;
   NativeSensorEngine.ReadGpuGroup(t.v,new byte[128],Model,1,out a,out tc,out b,out m,out c,out n,out d,out w);
   Detail("GPU returned="+(power?w:tc));return power?d&&w==62:a&&tc==41;
  }
 }
 static GameSessionTracker Start(int seconds,string process){
  var g=new GameSessionTracker();var s=new SystemSnapshot{Fps=60};
  for(int i=0;i<=seconds;i++){g.ObserveSample(i,1,process,s);if(i<seconds)Frames(g,60);}
  return g;
 }
 static void Frames(GameSessionTracker g,int fps){for(int j=0;j<fps;j++)g.RecordRawFrame(1,1000f/fps);}
 static bool Switch(string other){
  var g=Start(20,"cs2");var s=new SystemSnapshot{Fps=60};g.ObserveSample(20.1,2,other,s);
  for(int k=21;k<=41;k++){g.ObserveSample(k,1,"cs2",s);if(k<41)Frames(g,60);}
  g.ObserveSample(80,0,null,s);var h=g.LastCompleted;Detail(other+" summary="+(h==null?"none":h.FormatDuration()));return h!=null&&h.GameName=="CS2"&&h.Duration.TotalSeconds>=39&&h.Duration.TotalSeconds<=41;
 }
 static bool Slow(){
  var g=Start(35,"cs2");var s=new SystemSnapshot{Fps=12};
  for(int i=36;i<=66;i++){Frames(g,12);g.ObserveSample(i,1,"cs2",s);}
  bool premature=g.LastCompleted!=null;g.ObserveSample(100,0,null,s);var h=g.LastCompleted;
  Detail("premature="+premature+" final="+(h==null?"none":h.FormatDuration()+" avg "+h.AvgFps));
  return !premature&&h!=null&&h.Duration.TotalSeconds>=65&&Math.Abs(h.AvgFps-37)<=1;
 }
 static bool Interval(){
  var g=Start(20,"cs2");var s=new SystemSnapshot{Fps=60};
  for(int i=1;i<=10;i++){g.ObserveSample(2*i+19,0,null,s);Frames(g,60);g.ObserveSample(2*i+20,1,"cs2",s);}
  g.ObserveSample(75,0,null,s);var h=g.LastCompleted;Detail("20s+10x1s foreground reported="+(h==null?"none":h.FormatDuration()));return h==null||h.Duration.TotalSeconds<=31;
 }
 static bool Config(){
  string[] keys={"HudHotkeyModifiers=0","HudHotkeyKey=117","HudOrder=0,1,2"};int bad=0;
  for(int i=0;i<3;i++)for(int j=0;j<3;j++)if(i!=j){
   File.WriteAllText("sample.ini","Version=6\n"+keys[i]+"\n"+keys[j]+"\n"+keys[3-i-j]);
   var s=AppSettings.LoadFrom("sample.ini",false,false);if(s.HudHotkeyText!="F6")bad++;
  }
  Detail("F6 invalid permutations="+bad+"/6");return bad==0;
 }
 static bool Profile(){
  int count=0;foreach(var lang in new[]{"tr-TR","en-US","de-DE","ja-JP"}){
   System.Threading.Thread.CurrentThread.CurrentCulture=new CultureInfo(lang);
   foreach(int alpha in new[]{0,1,25,75,99,100})foreach(int scale in new[]{70,95,160})foreach(int mask in new[]{0,1,2,3}){
    var s=new AppSettings{HudBgOpacityPercent=alpha,HudScalePercent=scale,ShowGpuHotSpot=(mask&1)>0,ShowGpuVramTemp=(mask&2)>0};
    var p=HudProfile.CaptureFrom("İğne 🎮 東京",s);string path=Path.GetFullPath("prof.ini");List<HudProfile> list;
    if(!HudProfileStore.SaveAllTo(path,new List<HudProfile>{p})||!HudProfileStore.TryLoadFrom(path,out list)||list.Count!=1)return false;
    var b=list[0];if(b.Name!=p.Name||b.HudBgOpacityPercent!=alpha||b.HudScalePercent!=scale||b.ShowGpuHotSpot!=s.ShowGpuHotSpot||b.ShowGpuVramTemp!=s.ShowGpuVramTemp)return false;count++;
   }
  }Detail("profile roundtrips="+count);return true;
 }
 static bool Vram(){
  var r=new Random(7272);var s=new SystemSnapshot();const ulong m=1048576;
  for(int i=0;i<10000;i++){
   ulong total=(ulong)r.Next(1,98305)*m,res=(ulong)r.Next((int)(total/m))*m,cap=total-res;
   ulong used=i%3==0?0:i%3==1?cap:(ulong)(r.NextDouble()*cap);
   if(!s.SetNvmlVramV2(total,used,cap-used,res)||Math.Abs(s.VramPercent-100.0*used/cap)>0.001||Math.Abs(s.VramTotalGb-cap/1073741824.0)>0.001)return false;
   if(s.SetNvmlVramV2(total,used,cap-used+1,res)||s.VramAvailable||s.VramPercent!=0)return false;
  }
  return !s.SetNvmlVramV2(0,0,0,0)&&!s.SetNvmlVramV2(ulong.MaxValue,0,0,0);
 }
 static bool Nvme(){
  var b=new byte[560];b[8]=3;b[12]=2;b[24]=40;b[29]=2;b[49]=57;b[50]=1;b[51]=100;b[52]=10;
  float temp;DiskHealth h;
  for(uint i=0;i<560;i++){NativeSensorEngine.DecodeNvmeHealth(b,i,out temp,out h);if(h.Available)return false;}
  for(int j=0;j<256;j++){b[53]=(byte)j;b[48]=(byte)(j%32);
   if(!NativeSensorEngine.DecodeNvmeHealth(b,560,out temp,out h)||temp!=40||!h.Available||h.Remaining!=Math.Max(0,100-j)||h.Warning!=j%32)return false;
  }
  return true;
 }
 static bool Pages(){
  int calls=0;
  for(int addr=0;addr<=255;addr++)for(int page=0;page<=255;page++){
   byte mask=0;bool stop=false;string note;int before=calls;
   PawnIoRamTemp.TryRecoverSpd5118Page0(true,true,(byte)addr,ref mask,ref stop,0,0,(byte)page,
    k=>(byte?)page,(k,v)=>{calls++;return false;},out note);
   bool expected=addr>=80&&addr<=87&&page>=1&&page<=7;
   if(calls-before!=(expected?1:0)||stop!=expected)return false;
   if(stop){PawnIoRamTemp.TryRecoverSpd5118Page0(true,true,81,ref mask,ref stop,0,0,1,
    k=>(byte?)page,(k,v)=>{calls++;return false;},out note);if(calls-before!=1)return false;}
  }
  Detail("simulated calls="+calls+" of 65536 pairs");return calls==56;
 }
 static bool Display(bool empty){
  var e=Mock();var sn=new SystemSnapshot{Cpu=new SensorMetric("cpu","CPU","i5"),Gpu=new SensorMetric("gpu","GPU","RTX 3060"),FrameTimeHistory=new float[512],GpuHotSpotAvailable=true,GpuHotSpotC=105,GpuVramTempAvailable=true,GpuVramTempC=95,Fps=200};
  Set(e,"<Snapshot>k__BackingField",sn);sn.Cpu.UpdateTemp(70,"");sn.Gpu.UpdateTemp(80,"");
  var set=new AppSettings();int count=0,bad=0;
  using(var f=new OverlayForm(e,set)){
   foreach(var layout in new[]{OverlayLayout.Box,OverlayLayout.Strip}){
    set.ApplyHudPreset(empty?0:3);set.HudLayout=layout;set.ShowGpuHotSpot=!empty;set.ShowGpuVramTemp=true;set.ShowFps=!empty;
    sn.GpuVramTempAvailable=!empty;
    if(empty){set.HudBgOpacityPercent=0;var b=f.RenderFrame(new Size(1366,768),false);int pixels=0;
     for(int y=0;y<b.Height;y++)for(int x=0;x<b.Width;x++)if(b.GetPixel(x,y).A>0)pixels++;
     Detail(layout+" visible pixels="+pixels);if(pixels==0 && OverlayForm.HasVisibleHudContent(set,sn,false))bad++;continue;}
    foreach(bool en in new[]{true,false})foreach(int p in new[]{0,75,100})foreach(int scale in new[]{70,100,160})foreach(var th in VitalsThemes.All){
     UiText.English=en;set.UiTheme=th.Id;set.HudScalePercent=scale;set.HudBgOpacityPercent=p;
     var bm=f.RenderFrame(new Size(1366,768),false);if(bm.Width>1366||bm.Height>768)bad++;count++;
    }
   }
  }
  if(!empty)Detail("frames="+count);return bad==0;
 }
 static bool Regions(){
  var r=new Random(125);for(int i=0;i<10000;i++){
   uint off=(uint)r.Next(0,2048),step=(uint)r.Next(0,10000),n=(uint)r.Next(0,5200);
   long length=(long)step*n+off+r.Next(-2,3);
   bool ok=off>=44&&n>0&&n<=4096&&off+(decimal)n*step<=length;
   if(NativeSensorEngine.FitsHwInfo(length,off,step,n)!=(ok&&step>=292))return false;
   if(NativeSensorEngine.FitsHwInfoSensors(length,off,step,n)!=(ok&&step>=264))return false;
  }return !NativeSensorEngine.FitsHwInfo(65536,44,uint.MaxValue,4096);
 }
 static bool Gate(bool idle){
  using(var t=new Table("GPU [#0]: NVIDIA GeForce RTX 3060 Laptop GPU","Other")){
   t.Row(0,0,1,"GPU Hot Spot Temperature",51,"C");t.Row(1,0,1,"GPU Memory Junction Temperature",60,"C");
   var e=Mock();var sn=new SystemSnapshot{Gpu=new SensorMetric("gpu","GPU","RTX 3060")};sn.Gpu.UpdateTemp(45,"");
   Set(e,"<Snapshot>k__BackingField",sn);Set(e,"_gpuName","GeForce RTX 3060 Laptop GPU");
   var gate=new NativeSensorEngine.GpuPollPolicy();Set(e,"_gpuPoll",gate);
   long f=Stopwatch.Frequency;gate.Observe(f,idle);gate.Observe(2*f,idle);
   bool allowed=gate.ShouldRead(4*f,1);if(allowed)Invoke(e,"PollNvidiaExtraTemps",new object[0]);
   Detail("D0 scheduled="+allowed+" quiet="+gate.Quiet+" HS="+sn.GpuHotSpotAvailable+" VT="+sn.GpuVramTempAvailable);
   return allowed&&sn.GpuHotSpotAvailable&&sn.GpuHotSpotC==51;
  }
 }
 static bool Cold(){
  var nv=(NvApiFanReader)FormatterServices.GetUninitializedObject(typeof(NvApiFanReader));
  var typ=nv.GetType().GetField("_getThermalSensors",Flags).FieldType;
  var dm=new System.Reflection.Emit.DynamicMethod("read",typeof(int),Array.ConvertAll(typ.GetMethod("Invoke").GetParameters(),p=>p.ParameterType),typeof(VitalsReview),true);
  var il=dm.GetILGenerator();il.Emit(System.Reflection.Emit.OpCodes.Call,typeof(VitalsReview).GetMethod("FailProbe"));il.Emit(System.Reflection.Emit.OpCodes.Ret);
  Set(nv,"_gpuHandle",(IntPtr)1);Set(nv,"_getThermalSensors",dm.CreateDelegate(typ));
  bool a,b;float c,d;int first=0;calls=0;
  for(int i=0;i<4;i++){Set(nv,"_lastThermalTicks",0L);nv.TryReadExtraTemps("GeForce RTX 3060",out a,out c,out b,out d);if(i==0)first=calls;}
  Detail("NVAPI calls first="+first+" later="+(calls-first)+" (forced ticks; check retry policy)");
  bool guarded=first>0&&calls==first;
for(int j=0;j<5;j++){Set(nv,"_lastThermalTicks",0L);Set(nv,"_lastThermalProbeTicks",Stopwatch.GetTimestamp()-6*Stopwatch.Frequency);nv.TryReadExtraTemps("GeForce RTX 3060",out a,out c,out b,out d);}
Detail("attempts after delay="+calls/first);guarded &= calls==first*3;
nv.ResetThermalProbe();Set(nv,"_lastThermalTicks",0L);nv.TryReadExtraTemps("GeForce RTX 3060",out a,out c,out b,out d);
Detail("extra attempts after wake="+(calls/first-3));return guarded&&calls==first*4;
 }
 static int calls;
 public static int FailProbe(){calls++;return -1;}
 static bool HotLimit(){
  using(var t=new Table("GPU [#0]: "+Model,"Other")){
   t.Row(0,0,1,"GPU Hot Spot Temperature Limit",110,"C");t.Row(1,0,1,"GPU Hot Spot Temperature",64,"C");
   object[] a={false,0f,"",false,0f,""};Invoke(Mock(),"TryReadFallbackGpuExtraTemps",a);
   Detail("HS limit=110 actual=64 returned="+a[1]);return (bool)a[0]&&(float)a[1]==64;
  }
 }
 static bool PowerOnly(){
  using(var t=new Table("GPU [#0]: AMD Radeon RX 7600S","Other")){
   t.Row(0,0,5,"GPU PPT",99,"W");t.Row(1,0,5,"GPU Power",104,"W");object[] a={0f};
   bool ok=(bool)Invoke(Mock(),"TryReadHwInfoCpuPower",a);Detail("no CPU provided: CPU watts="+(ok?a[0].ToString():"N/A"));return !ok;
  }
 }
 static bool SettingsSweep(){
  var rnd=new Random(127);
  for(int i=0;i<128;i++){
   var lines=new List<string>{"Version=6","HudBgOpacityPercent="+rnd.Next(-1000,1000),"HudScalePercent="+rnd.Next(-1000,1000),"HudOrder=4,4,-1,850,3,2,5,6,1,1","PollIntervalMs="+rnd.Next(-400,4000),"PanelWidth="+rnd.Next(-20,5000)};
   File.WriteAllLines("sample.ini",lines);var s=AppSettings.LoadFrom("sample.ini",false,false);
   if(s.HudBgOpacityPercent<0||s.HudBgOpacityPercent>100||s.HudScalePercent<70||s.HudScalePercent>160||s.PollIntervalMs<100||s.PollIntervalMs>2000||s.PanelWidth<720||s.PanelWidth>1280||new HashSet<HudSection>(s.HudOrder).Count!=9||s.HudOrder.Count!=9)return false;
  }return true;
 }
 static bool ReportPrivacy(){
  var m=typeof(HardwareReport).GetMethod("Model",BindingFlags.NonPublic|BindingFlags.Static);
  foreach(string s in new[]{Environment.MachineName,"C:\\Users\\example","person@example.org","S/N: 012345","10.0.0.1","a\nb","serial 123"})if((string)m.Invoke(null,new object[]{s})!="--")return false;
  return true;
 }
 static bool UpdateChecks(){
  if(!UpdateChecker.IsNewerVersion("0.8.1","git-abcdef","v0.8.2")||UpdateChecker.IsNewerVersion("0.8.2","git-abc","v0.8.2")||UpdateChecker.IsNewerVersion("0.8.2","git-abc","v0.8.1"))return false;
  byte[] data={1,2,3,4};string hash;
  using(var h=System.Security.Cryptography.SHA256.Create())hash=BitConverter.ToString(h.ComputeHash(data)).Replace("-","").ToLowerInvariant();
  if(!UpdateChecker.VerifySha256(data,hash)||UpdateChecker.ParseExpectedSha256(hash+"  Vitals.exe","Vitals.exe")!=hash)return false;
  data[3]++;return !UpdateChecker.VerifySha256(data,hash)&&UpdateChecker.ParseExpectedSha256(hash+"  Other.exe","Vitals.exe")==null;
 }
 static bool Sleep(){
  foreach(int power in new[]{2,3,4}){var p=new NativeSensorEngine.GpuPollPolicy();for(int i=1;i<601;i++)if(p.ShouldRead(Stopwatch.Frequency*i,power))return false;}
  return true;
 }
 static bool Game2(){
  var g=Start(35,"cs2");var s=new SystemSnapshot{Fps=60};
  for(int i=36;i<=76;i++){g.ObserveSample(i,2,"valorant",s);for(int j=0;j<60;j++)g.RecordRawFrame(2,16.667f);}
  g.ObserveSample(110,0,null,s);var last=g.LastCompleted;
  Detail("second game 40s, last="+(last==null?"none":last.GameName+" "+last.FormatDuration()));return last!=null&&last.GameName=="VALORANT";
 }
 static bool Alert(){
 var t=typeof(MiniPanelForm);var o=(MiniPanelForm)FormatterServices.GetUninitializedObject(t);GC.SuppressFinalize(o);
 var view=t.GetField("_view",Flags);var err=t.GetField("_hotkeyError",Flags);
 view.SetValue(o,Enum.Parse(view.FieldType,"Dashboard"));o.SetHotkeyStartupConflict();
 Detail("conflict before="+err.GetValue(o));
 try{Invoke(o,"SwitchView",new object[]{Enum.Parse(view.FieldType,"Settings")});}catch(TargetInvocationException ex){Detail("mock dispatch stop: "+ex.GetBaseException().GetType().Name);}
 Detail("view="+view.GetValue(o)+" conflict after="+err.GetValue(o));return !string.IsNullOrEmpty((string)err.GetValue(o));
 }
 static bool Three(){
 var g=Start(35,"cs2");var s=new SystemSnapshot{Fps=60};
 for(int i=36;i<=81;i++){uint pid=i<=40?2u:3u;g.ObserveSample(i,pid,pid==2?"LauncherDemo":"valorant",s);for(int j=0;j<60;j++)g.RecordRawFrame(pid,16.667f);}
 for(int i=82;i<=150;i++)g.ObserveSample(i,0,null,s);
 var h=g.LastCompleted; Detail("Third: "+(h==null?"none":h.GameName+" "+h.FormatDuration()));return h!=null&&h.GameName=="VALORANT"&&h.Duration.TotalSeconds==40&&h.AvgFps==60;
}
static bool Esc(){
var t=typeof(MiniPanelForm);var o=(MiniPanelForm)FormatterServices.GetUninitializedObject(t);GC.SuppressFinalize(o);
o.SetHotkeyStartupConflict();var err=t.GetField("_hotkeyError",Flags);
string original=(string)err.GetValue(o);
o.ToggleHotkeyCapture();
if(!(bool)t.GetField("_capturingHotkey",Flags).GetValue(o))return false;
Detail("capture="+t.GetField("_capturingHotkey",Flags).GetValue(o)+" before Esc="+err.GetValue(o));
try{Invoke(o,"ProcessCmdKey",new object[]{new System.Windows.Forms.Message(),System.Windows.Forms.Keys.Escape});}catch(Exception ex){Detail(ex.GetBaseException().Message);}
Detail("after Esc="+err.GetValue(o));return !string.IsNullOrEmpty(original)&&original==(string)err.GetValue(o)&&!(bool)t.GetField("_capturingHotkey",Flags).GetValue(o);
}
static int Main(){
  var name=Environment.GetEnvironmentVariable("VITALS_TEST_MAP");
  if(String.IsNullOrEmpty(name)||!name.StartsWith("VitalsAudit_")||!File.Exists("isolated.flag"))return 2;
  Test("GAME-6 third",Three);Test("KEY-4 Esc",Esc);Test("GAME-5 40s second game",Game2); Test("KEY-3 startup",Alert);Test("CPU-0 real CPU first",()=>Cpu("CPU [#0]","CPU Package Power",145));
  Test("CPU-1 GPU PPT must not become CPU",()=>Cpu("GPU [#0]: AMD Radeon RX 7600S","GPU PPT",34));
  Test("CPU-2 exclude CPU power limit",()=>Cpu("CPU [#0]","CPU Package Power Limit",34));
  Test("GPU-1 exclude temperature limit",()=>GpuLimit(false));
  Test("GPU-2 exclude power limit",()=>GpuLimit(true));
  Test("GPU-3 iGPU separation",()=>Hot("AMD Radeon Graphics","GPU Hot Spot Temperature",false));
  Test("GPU-4 identical names ambiguous",()=>Hot(Model,"GPU Hot Spot Temperature",true));
  Test("GPU-5 mobile vs desktop",()=>!NativeSensorEngine.HwInfoGpuSectionMatches("GeForce RTX 5070 Laptop GPU","GPU [#1]: NVIDIA GeForce RTX 5070"));
  Test("SSD-0 actual drive",()=>Disk("S.M.A.R.T.: Samsung SSD 980 PRO","Drive Temperature","Samsung SSD 980 PRO",true));
  Test("SSD-1 unrelated model same vendor",()=>Disk("S.M.A.R.T.: Samsung SSD 870 EVO","Drive Temperature","Samsung SSD 980 PRO",false));
  Test("SSD-2 prefer composite over drive temperature 2",()=>Disk("S.M.A.R.T.: Samsung SSD 980 PRO","Drive Temperature 2","Samsung SSD 980 PRO",true));
  Test("SSD-3 NVMe lengths and wear",Nvme);
  Test("VRAM-1 valid and invalid accounting",Vram);
  Test("RAM-1 virtual page guard",Pages);
  Test("MAP-1 shared table bounds",Regions);
  Test("D3-1 sleep guard",Sleep);Test("D0-0 active probe",()=>Gate(false));Test("D0-1 idle scheduled probe",()=>Gate(true));
  Test("NV-1 initial error retry heuristic",Cold);
  Test("GPU-6 reject Hot Spot Limit",HotLimit);Test("CPU-3 GPU-only table",PowerOnly);
  Test("CFG-2 corrupt values",SettingsSweep);Test("PRIV-1 report model filters",ReportPrivacy);Test("UPD-1 SHA and versions",UpdateChecks);
  Test("GAME-0 browser switch",()=>Switch("chrome"));Test("GAME-1 video switch",()=>Switch("vlc"));
  Test("GAME-2 sustained low FPS",Slow);Test("GAME-3 alternating focus",Interval);
  Test("GAME-4 exclude media player",()=>{var g=Start(35,"vlc");g.ObserveSample(70,0,null,new SystemSnapshot());return g.LastCompleted==null;});
  Test("KEY-1 order independent",Config);Test("KEY-2 reserve F12",()=>!AppSettings.IsValidHudHotkey(0,123));
  Test("HUD-1 render dimensions",()=>Display(false));Test("HUD-2 avoid invisible active HUD",()=>Display(true));
  Test("CFG-1 profiles",Profile);
  Console.WriteLine("groups="+checks+" review="+failures);return failures==0?0:1;
 }
}
