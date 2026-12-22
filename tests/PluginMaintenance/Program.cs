using UnifierTSL.PluginHost;
using UnifierTSL.PluginHost.Hosts.Dotnet;
using UnifierTSL.Module;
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
var first = await host.CheckPluginAsync(Source(1));
Check(first.Ok && first.Status=="ready" && !File.Exists(path),"metadata only preview");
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
var stale=await host.CheckPluginAsync(Source(1));
await host.ShutdownAsync();
Check(!(await host.ApplyPluginAsync(stale.Ticket)).Ok,"shutdown invalidates ticket");
await host.UnloadPluginsAsync();
Check(host.Plugins.Length==0,"unload");
