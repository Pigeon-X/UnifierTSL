using UnifierTSL.PluginHost;
using UnifierTSL.PluginHost.Hosts.Dotnet;
using UnifierTSL.Module;
using UnifierTSL.Plugins;
// Only detach the console formatter in this isolated test process. No launcher UI.
var core=UnifierTSL.UnifierApi.LogCore;
var field=typeof(UnifierTSL.Logging.Logger).GetField("localWriter",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance);
var sibling=typeof(UnifierTSL.Logging.Logger).GetMethod("CreateSibling",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance).Invoke(core,[null,false]);
field.SetValue(core,field.GetValue(sibling));
var fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures");
var temp = Directory.CreateTempSubdirectory("utsl-plugin-");
Directory.SetCurrentDirectory(temp.FullName);
Terraria.Program.SavePath=Directory.CreateDirectory("localdata").FullName;
Terraria.Main.SkipAssemblyLoad=true;
Terraria.Main.rand ??= new(4321);
var dir = Directory.CreateDirectory("plugins").FullName;
var path = Path.Combine(dir,"LiveProbe.dll");
var loader = new ModuleAssemblyLoader("plugins");
string Source(int v) => Path.Combine(fixtures,v.ToString(),"LiveProbe.dll");
void Check(bool ok,string test) {
    if(!ok) throw new Exception(test);
    Console.WriteLine("PASS "+test);
}
var feature=new LiveFeature<Func<int,int>>("probe","probe/1",()=>value=>value+1,
    fn=>{ if(fn(5)<6)throw new InvalidOperationException("bad feature"); });
var owner=new object();
void RejectFeature(Action apply,string title) {
    var current=feature.Current;
    var version=feature.Generation;
    try { apply(); throw new Exception(title); }
    catch(InvalidOperationException){ Check(feature.Generation==version && ReferenceEquals(current,feature.Current),title); }
}
RejectFeature(()=>feature.Install(owner,"probe/2",()=>new Func<int,int>(v=>v+2)),"incompatible feature version");
RejectFeature(()=>feature.Install(owner,"probe/1",()=>new Func<string,string>(v=>v)),"incompatible feature signature");
RejectFeature(()=>feature.Install(owner,"probe/1",()=>new Func<int,int>(v=>v)),"invalid feature rejected");
var original=feature.Current;
bool fail=false;
feature.Install(owner,"probe/1",()=>fail?throw new InvalidOperationException():new Func<int,int>(v=>v+2));
Check(original(5)==6 && feature.Current(5)==7 && feature.Generation==2,"readers keep prior feature");
RejectFeature(()=>feature.Install(new object(),"probe/1",()=>new Func<int,int>(v=>v+3)),"duplicate feature owner");
fail=true;
RejectFeature(feature.Reinitialize,"failed initialization keeps active generation");
fail=false;
feature.Reinitialize();
feature.Remove(new object());
Check(feature.Generation==3 && feature.Current(5)==7,"reinitialize and stale shutdown");
feature.Remove(owner);
Check(feature.Generation==4 && feature.Current(5)==6,"restore embedded implementation");
File.Copy(Path.Combine(fixtures,"ProbeProvider.dll"),Path.Combine(dir,"ProbeProvider.dll"));

loader.Load();
var host = new DotnetPluginHost();
await host.InitializePluginsAsync();
var candidates=Directory.CreateDirectory("check dll").FullName;
var candidate=Path.Combine(candidates,"LiveProbe.dll");
File.Copy(Source(1),candidate);
var swap=await host.CheckPluginAsync(candidate);
File.Copy(Source(2),candidate,true);
Check(!(await host.ApplyPluginAsync(swap.Ticket)).Ok && !File.Exists(path),"changed candidate rejected");
Check(!(await host.CheckPluginAsync("LiveProbe.dll")).Ok,"relative source rejected");
var off=await host.SetMaintenanceAsync(false);
var pending=await host.CheckPluginAsync(Source(1));
Check(off.Ok && pending.Status=="pending" && (await host.ApplyPluginAsync(pending.Ticket)).Ok && !File.Exists(path),"disabled stages only");
Check((await host.SetMaintenanceAsync(true)).Ok,"enable");
Check(!host.CaptureRunningFiles().Any(), "running files captured");
var provider=host.Plugins.Single(x=>x.Name=="ProbeProvider").Plugin;
var slot=((ILiveFeatureOwner)provider).Feature;
var init=await host.CheckDirectoryAsync("重载","ProbeProvider");
Check(init.Ok && init.Status=="preview" && slot.Generation==1,"standalone feature preview has no side effects");
slot.Reinitialize();
Check(!(await host.ApplyPluginAsync(init.Ticket)).Ok && slot.Generation==2,"reject stale standalone feature ticket");
init=await host.CheckDirectoryAsync("重载","ProbeProvider.dll");
Check(init.Ok && (await host.ApplyPluginAsync(init.Ticket)).Ok && slot.Generation==3 &&
      ReferenceEquals(provider,host.Plugins.Single(x=>x.Name=="ProbeProvider").Plugin),
      "standalone reload keeps provider object");
Check(!(await host.ApplyPluginAsync(init.Ticket)).Ok && slot.Generation==3,"feature ticket is single use");
var providerPath=Path.Combine(dir,"ProbeProvider.dll");
var builtin=File.ReadAllBytes(providerPath);
var package=UnifierTSL.Packaging.FeaturePackage.Read(builtin)!;
var newer=package.Pack(builtin,File.ReadAllBytes(Path.Combine(fixtures,"ProbeProvider.Feature.dll")));
var concrete=(LiveFeature<Func<int,int>>)slot;
var savedReader=concrete.Current;
Check(package.CoreHash==Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(builtin)), "blank resource identifies exact base DLL");
File.WriteAllBytes(providerPath,newer);
var update=await host.CheckDirectoryAsync("更新","ProbeProvider");
Check(update.Ok && update.Message.Contains("单 DLL") && File.ReadAllBytes(providerPath).SequenceEqual(builtin) &&
      concrete.Current(5)==6, "single DLL overwrite restores original during preview");
var applied=await host.ApplyPluginAsync(update.Ticket);
Check(applied.Ok && concrete.Current(5)==15 && savedReader(5)==6 && slot.Generation==4 &&
    provider==host.Plugins.Single(p=>p.Name=="ProbeProvider").Plugin, "single DLL uses new delegate and keeps running host "+applied.Message);
Check(host.MaintenanceStatus("ProbeProvider").Sha256==UnifierTSL.FileSystem.FileSignature.ComputeHash(providerPath) &&
      File.ReadAllBytes(providerPath).SequenceEqual(newer), "updated package is launch and status identity");
var reloadFeature=await host.CheckDirectoryAsync("重载","ProbeProvider");
Check(reloadFeature.Ok && (await host.ApplyPluginAsync(reloadFeature.Ticket)).Ok && concrete.Current(5)==15 &&
      slot.Generation==5, "reinitialize new implementation");
var changed=newer.ToArray();
changed[40]^=1;
File.WriteAllBytes(providerPath,changed);
var coreChange=await host.CheckDirectoryAsync("更新","ProbeProvider");
Check(coreChange.Ok && coreChange.Message.Contains("仅暂存") && (await host.ApplyPluginAsync(coreChange.Ticket)).Ok &&
      File.ReadAllBytes(providerPath).SequenceEqual(newer) && slot.Generation==5,"core byte difference held");
var broken=newer.ToArray();
broken[package.Offset+45]^=1;
File.WriteAllBytes(providerPath,broken);
var brokenCheck=await host.CheckDirectoryAsync("更新","ProbeProvider");
Check(!brokenCheck.Ok && slot.Generation==5 && File.ReadAllBytes(providerPath).SequenceEqual(newer),"bad feature checksum refused");
File.WriteAllBytes(providerPath,builtin);
var staged=await host.CheckDirectoryAsync("更新","ProbeProvider");
File.WriteAllBytes(Path.Combine(dir,".incoming","ProbeProvider","ProbeProvider.dll"),broken);
Check(staged.Ok && !(await host.ApplyPluginAsync(staged.Ticket)).Ok && concrete.Current(5)==15,"candidate changed after preview");
var revertFeature=await host.CheckDirectoryAsync("回退","ProbeProvider");
Check(revertFeature.Ok && (await host.ApplyPluginAsync(revertFeature.Ticket)).Ok &&
      concrete.Current(5)==6 && File.ReadAllBytes(providerPath).SequenceEqual(builtin),"single DLL rollback to built-in");
var redoFeature=await host.CheckDirectoryAsync("回退","ProbeProvider");
Check(redoFeature.Ok && (await host.ApplyPluginAsync(redoFeature.Ticket)).Ok &&
      concrete.Current(5)==15 && File.ReadAllBytes(providerPath).SequenceEqual(newer),"rollback to previous packaged implementation");
File.Delete(Path.Combine(dir,".incoming","ProbeProvider","ProbeProvider.dll"));
File.Copy(Source(1),path);
var first = await host.CheckDirectoryAsync("新增");
Check(first.Ok && first.Status=="preview" && !File.Exists(path),"metadata only preview");
Check(!(await host.ApplyPluginAsync("invalid")).Ok, "reject wrong confirmation");
Check((await host.ApplyPluginAsync(first.Ticket)).Ok && File.Exists(path),"install one plugin");
Check(!(await host.ApplyPluginAsync(first.Ticket)).Ok,"one-use confirmation");
var request = new PluginHotReloadRequest(path,"Review.LiveProbe");
Check(host.Plugins.Length==2 && host.Plugins.All(x=>x.LoadError==null),"initial dependency");
File.Copy(Source(2),path,true);
await host.SetMaintenanceAsync(false);
Check(!(await host.TryHotReloadAsync(request)).Success,"disabled legacy API");
await host.SetMaintenanceAsync(true);
Environment.SetEnvironmentVariable("UTSL_MANAGER_PIPE","test");
Check(!(await host.TryHotReloadAsync(request)).Success,"managed legacy API");
Environment.SetEnvironmentVariable("UTSL_MANAGER_PIPE",null);
var updated = await host.TryHotReloadAsync(request);
Check(updated.Success,"update with shared provider: "+updated.Message);
Check(loader.TryGetExistingModule(path,out var mod) && mod==host.Plugins.Single(x=>x.Name=="LiveProbe").Module,"published module cache");
var next = await host.CheckPluginAsync(Source(3));
var failed = await host.ApplyPluginAsync(next.Ticket);
Check(File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(Source(2))),"failed update retains disk");

Check(!failed.Ok && host.Plugins.Single(x=>x.Name=="LiveProbe").Version.Major==2 && File.ReadAllText("events.log").Contains("2 resume"),"activation failure resumes v2");
var same=await host.CheckPluginAsync(Source(2));
Check(same.Status=="same" && same.Ticket=="","identical candidate is inert");
var interrupted=await host.CheckPluginAsync(Source(1));
await host.SetMaintenanceAsync(false);
await host.SetMaintenanceAsync(true);
Check(!(await host.ApplyPluginAsync(interrupted.Ticket)).Ok,"settings invalidate ticket");
var downgrade=await host.CheckPluginAsync(Source(1));
var priorModule=host.Plugins.Single(x=>x.Name=="LiveProbe").Module;
var back=await host.ApplyPluginAsync(downgrade.Ticket);
bool retired=false;
try { LoadedModule.Reference(priorModule,host.Plugins.Single(x=>x.Name=="LiveProbe").Module); }
catch(FileLoadException) { retired=true; }
Check(retired,"late dependency cannot attach to retired module");
var saved=Directory.GetFiles(Path.Combine(dir,".history"),"LiveProbe.dll",SearchOption.AllDirectories).Single();
Check(back.Ok && File.ReadAllBytes(saved).SequenceEqual(File.ReadAllBytes(Source(2))) &&
    File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(Source(1))),"atomic replace and backup");
var restore=await host.CheckPluginAsync(saved);
Check((await host.ApplyPluginAsync(restore.Ticket)).Ok && File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(Source(2))),"restore previous bytes");
bool Same(int v) => File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(Source(v)));
File.Copy(Source(3),path,true);
var bad=await host.CheckDirectoryAsync("更新","LiveProbe");
Check(bad.Ok && Same(2),"overwrite restores launch image before confirmation");
Check(!(await host.ApplyPluginAsync(bad.Ticket)).Ok && Same(2),"broken candidate keeps current image");
File.Copy(Source(1),path,true);
var change=await host.CheckDirectoryAsync("检查");
Check(change.Ok && Same(2),"scan collected replacement");
File.Copy(Source(3),path,true);
Check(!(await host.ApplyPluginAsync(change.Ticket)).Ok,"refuse second overwrite after preview");
File.Copy(Source(1),path,true);
change=await host.CheckDirectoryAsync("更新");
Check((await host.ApplyPluginAsync(change.Ticket)).Ok && Same(1),"pathless update");
var rollback=await host.CheckDirectoryAsync("回退","LiveProbe");
Check(rollback.Ok && (await host.ApplyPluginAsync(rollback.Ticket)).Ok && Same(2),"pathless rollback");
Check((await host.CheckDirectoryAsync("历史","LiveProbe")).Message.Contains(".history"),"history lists previous image");
var reload=await host.CheckDirectoryAsync("重载","LiveProbe");
Check(reload.Ok && (await host.ApplyPluginAsync(reload.Ticket)).Ok && Same(2),"explicit reload");
Check(!(await host.CheckDirectoryAsync("重载","../LiveProbe")).Ok,"reject path in name");
await host.SetMaintenanceAsync(false);
File.Copy(Source(1),path,true);
var hold=await host.CheckDirectoryAsync("更新");
Check(hold.Message.Contains("仅暂存") && (await host.ApplyPluginAsync(hold.Ticket)).Ok && Same(2),"disabled direct overwrite only stages");
await host.SetMaintenanceAsync(true);
File.WriteAllBytes(path,[]);
var shortFile=await host.CheckDirectoryAsync("更新","LiveProbe");
Check(!shortFile.Ok && Same(2),"empty overwrite restores launch image");
if(args.Length==1) {
    var root=Path.GetFullPath(args[0]);
    string[] protectedNames=["PGameAPI","PigeonRPG","CustomPlayer","StatusTextManager","ManagedLauncherShutdown","LazyAPI","EdgeStitch","TShockAPI"];
    foreach(string name in protectedNames) {
        var dll=Directory.GetFiles(root,name+".dll",SearchOption.AllDirectories).Single();
        string target=Path.Combine(dir,name+".dll");
        File.Copy(dll,target);
        var stageOnly=await host.CheckDirectoryAsync("新增",name);
        Check(stageOnly.Ok && stageOnly.Message.Contains("仅暂存") &&
              (await host.ApplyPluginAsync(stageOnly.Ticket)).Ok && !File.Exists(target) &&
              host.Plugins.Length==2, "protected candidate staged "+name+" "+stageOnly.Message);
    }
}
var stale=await host.CheckPluginAsync(Source(1));
await host.ShutdownAsync();
Check(!(await host.ApplyPluginAsync(stale.Ticket)).Ok,"shutdown invalidates ticket");
await host.UnloadPluginsAsync();
Check(host.Plugins.Length==0,"unload");
