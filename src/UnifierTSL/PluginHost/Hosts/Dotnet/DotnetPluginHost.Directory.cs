using System.Security.Cryptography;
using UnifierTSL.FileSystem;
using UnifierTSL.PluginService;

namespace UnifierTSL.PluginHost.Hosts.Dotnet;

public partial class DotnetPluginHost
{
    // The loader searches plugins and ONE subdirectory. All protected files are two levels below it.
    private sealed record DirectoryPreview(string Ticket,long Until,Plan[] Items);
    private DirectoryPreview? directoryPreview;

    private static void CheckLocal(string path) {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("拒绝插件目录中的链接：" + path);
    }

    private static string Store(string area,string folder) {
        CheckLocal(Root);
        string parent=Directory.CreateDirectory(Path.Combine(Root,area)).FullName;
        CheckLocal(parent);
        string dir=Directory.CreateDirectory(Path.Combine(parent,folder)).FullName;
        CheckLocal(dir);
        return dir;
    }

    private static string Leaf(string name) {
        if (string.IsNullOrWhiteSpace(name) || name.Length>180 || name[0]=='.' || name.TrimEnd(' ','.')!=name ||
            name.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || name!=Path.GetFileName(name))
            throw new InvalidDataException("请指定插件名，不含路径。");
        return name+".dll";
    }

    private static string Snapshot(FileSignature file) =>
        Path.Combine(Store(".baseline",file.Hash), Path.GetFileName(file.FilePath));

    private static void WriteOnce(string path,byte[] bytes,string sha) {
        if (!File.Exists(path)) {
            string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try {
                using (var stream=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                    stream.Write(bytes);
                    stream.Flush(true);
                }
                File.Move(tmp,path);
            } finally { if(File.Exists(tmp)) File.Delete(tmp); }
        }
        CheckLocal(path);
        if(Hash(ReadImage(path))!=sha) throw new IOException("归档校验失败：" + path);
    }

    private static void CacheImage(FileSignature file,byte[] image) => WriteOnce(Snapshot(file),image,file.Hash);

    public IEnumerable<string> CaptureRunningFiles() {
        if(Managed) yield break;
        foreach(var entry in Plugins.Where(p=>p.LoadStatus==PluginLoadStatus.Loaded).Select(p=>p.Location).Distinct()) {
            string? issue=null;
            try {
                CheckLocal(entry.FilePath);
                var bytes=ReadImage(entry.FilePath);
                if(Hash(bytes)!=entry.Hash) throw new IOException("启动文件已变化");
                CacheImage(entry,bytes);
            } catch(Exception error) { issue=entry.RelativePath+" · "+error.Message; }
            if(issue!=null) yield return issue;
        }
    }

    private static string? DirectoryNameOf(PluginContainer p) => p.PluginAssembly.GetName().Name;
    private static bool EqualName(string? a,string? b) => string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
    private PluginContainer? Current(string name) => Plugins.FirstOrDefault(p=>EqualName(DirectoryNameOf(p),name));

    private static IEnumerable<string> Stored(string area,string? name) {
        string path=Path.Combine(Root,area);
        if(!Directory.Exists(path)) yield break;
        CheckLocal(path);
        foreach(var dir in Directory.EnumerateDirectories(path)) {
            CheckLocal(dir);
            foreach(var file in Directory.EnumerateFiles(dir,"*.dll")) {
                if(name!=null && !EqualName(Path.GetFileName(file),Leaf(name))) continue;
                CheckLocal(file);
                yield return file;
            }
        }
    }

    // Capture the exact bytes before restoring the previous launch file. Never point a running
    // instance at the candidate. A complete copy survives interruption even before confirmation.
    private void Collect(string path) {
        CheckLocal(path);
        var name=Path.GetFileNameWithoutExtension(path);
        string leaf=Leaf(name);
        var active=Current(name);
        var previous=active?.Location;
        string sha=FileSignature.ComputeHash(path);
        bool replacing=previous!=null && EqualName(previous.FilePath,path);
        if(replacing && previous!.Hash==sha) return;
        if(!replacing && !EqualName(Path.GetDirectoryName(path),Root)) return;
        string incoming=Store(".incoming",name);
        string pending=Path.Combine(incoming,leaf);
        if (previous!=null) {
            string baseline=Snapshot(previous);
            CheckLocal(baseline);
            if(!previous.ContentEquals(baseline)) throw new IOException("缺少可验证的原版，未替换 "+leaf);
        }
        if(FileSignature.ComputeHash(path)!=sha) throw new IOException("复制仍在进行，请重新扫描。");
        string moved=Path.Combine(incoming,Guid.NewGuid().ToString("N")+".captured");
        if(replacing) {
            string restore=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try {
                File.Copy(Snapshot(previous!),restore);
                if(!previous!.ContentEquals(restore)) throw new IOException("原版核对失败");
                File.Replace(restore,path,moved);
            } finally { if(File.Exists(restore)) File.Delete(restore); }
        } else File.Move(path,moved);
        if(FileSignature.ComputeHash(moved)!=sha) throw new IOException("扫描期间文件改变，已保留："+moved);
        if(File.Exists(pending)) {
            CheckLocal(pending);
            if(FileSignature.ComputeHash(pending)!=sha)
                File.Move(pending,Path.Combine(incoming,Guid.NewGuid().ToString("N")+".superseded"));
        }
        File.Move(moved,pending,true);
    }

    private void CollectChanges() {
        CheckLocal(Root);
        // Also handle private module folders. Never enumerate resource or runtime dependency trees.
        var paths=Directory.EnumerateFiles(Root,"*.dll").ToList();
        foreach(var location in Plugins.Select(p=>p.Location).Distinct()) {
            string folder=Path.GetDirectoryName(location.FilePath)!;
            if(EqualName(folder,Root)) continue;
            if(!EqualName(Path.GetDirectoryName(folder),Root) ||
                !EqualName(Path.GetFileName(folder),Path.GetFileNameWithoutExtension(location.FilePath))) continue;
            CheckLocal(folder);
            if(File.Exists(location.FilePath)) paths.Add(location.FilePath);
        }
        foreach(var path in paths.Distinct(StringComparer.OrdinalIgnoreCase)) Collect(path);
    }

    public async Task<PluginMaintenanceResult> CheckDirectoryAsync(string action,string? name=null) {
        await MaintenanceGate.WaitAsync();
        try {
            if(Managed) return Failure("托管服请使用管理器扫描总库。");
            if(stopping || blocked) return Failure("插件宿主正在关闭或需要维护。");
            if(name!=null) {
                if(name.EndsWith(".dll",StringComparison.OrdinalIgnoreCase)) name=name[..^4];
                _=Leaf(name);
            }
            if(action=="历史") {
                if(name==null) return Failure("请指定插件名。");
                var lines=Stored(".history",name).OrderByDescending(File.GetLastWriteTimeUtc)
                    .Select(p=>$"{Hash(ReadImage(p))[..12]}  {p}").ToArray();
                return new(true,"history",lines.Length==0 ? "暂无历史版本" : string.Join("\n",lines));
            }
            approved=null;
            directoryPreview=null;
            IEnumerable<string> candidates;
            if(action is "回退" or "重载") {
                if(name==null || Current(name) is not { } current) return Failure("请选择已加载的插件。");
                if(action=="重载") candidates=[Snapshot(current.Location)];
                else {
                    var last=Stored(".history",name).OrderByDescending(p=>Directory.GetCreationTimeUtc(Path.GetDirectoryName(p)!))
                        .FirstOrDefault(p=>Hash(ReadImage(p))!=current.Location.Hash);
                    if(last==null) return Failure("没有可回退的历史版本。");
                    candidates=[last];
                }
            } else {
                if(action is not ("更新" or "新增" or "检查" or "扫描")) return Failure("未知操作");
                CollectChanges();
                candidates=Stored(".incoming",name).OrderBy(p=>p,StringComparer.OrdinalIgnoreCase);
            }
            var items=new List<Plan>();
            var messages=new List<string>();
            foreach(string source in candidates) {
                string module=Path.GetFileNameWithoutExtension(source);
                var running=Current(module);
                if(action=="新增" && running!=null || action=="更新" && running==null) continue;
                var check=CheckOne(source,action=="重载");
                if(!check.Ok) {
                    messages.Add(module+" · 未采用 · "+check.Message);
                    continue;
                }
                if(check.Status=="same") { messages.Add(module+" · 已是当前版本"); continue; }
                if(approved is not { } plan || check.Ticket!=plan.Ticket) return Failure("预检结果不完整");
                approved=null;
                messages.Add((plan.StageOnly ? "仅暂存 · " : "在线 · ")+check.Message+" · "+check.Sha256[..12]);
                items.Add(plan);
            }
            if(messages.Count==0) return new(true,"none","没有符合条件的变动。新增用「插件 新增」，更新用「插件 更新」。");
            if(items.Count==0) return new(!messages.Any(m=>m.Contains("未采用")),"none",string.Join("\n",messages));
            string ticket=Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
            directoryPreview=new(ticket,Environment.TickCount64+300000,items.ToArray());
            return new(true,"preview",string.Join("\n",messages),ticket);
        } catch(Exception e) { return Failure("目录预检失败 · "+e.Message); }
        finally { MaintenanceGate.Release(); }
    }

    private async Task<PluginMaintenanceResult> ConfirmDirectoryAsync(string ticket) {
        var preview=directoryPreview!;
        if(preview.Ticket!=ticket || Environment.TickCount64>preview.Until || stopping || blocked)
            return Failure("确认号无效或已过期，请重新检查");
        directoryPreview=null;
        var messages=new List<string>();
        try {
            foreach(var item in preview.Items) {
                var target=item.Info.Location.FilePath;
                if(Hash(ReadImage(item.Source))!=item.Info.Location.Hash ||
                    (item.Previous!=null && (!Plugins.Contains(item.Previous) ||
                     !item.Previous.Location.ContentEquals(item.Previous.Location.FilePath))) ||
                    (item.Feature==null && (item.Previous==null || !EqualName(target,item.Previous.Location.FilePath)) && File.Exists(target)) ||
                    (item.Feature!=null && item.Feature.Generation!=item.Generation))
                    return Failure("预检后发生变化，未执行。请重新扫描。");
            }
            foreach(var item in preview.Items) {
                var check=CheckOne(item.Source,item.Previous?.Location.Hash==item.Info.Location.Hash);
                if(!check.Ok || approved is not { } next || next.StageOnly!=item.StageOnly || next.Feature!=item.Feature || next.Generation!=item.Generation ||
                    next.Info.Location.Hash!=item.Info.Location.Hash || next.Previous!=item.Previous)
                    throw new IOException("预检状态已变化，请重新检查。"+check.Message);
                var result=await ApplyOneAsync(next.Ticket);
                messages.Add(result.Message);
                if(!result.Ok) return Failure(string.Join("\n",messages));
                if(EqualName(Path.GetDirectoryName(Path.GetDirectoryName(item.Source)),Path.Combine(Root,".incoming")) &&
                    item.Info.Location.ContentEquals(item.Source)) File.Delete(item.Source);
            }
            return new(true,"complete",string.Join("\n",messages));
        } catch(Exception e) { messages.Add(e.Message); return Failure(string.Join("\n",messages)); }
        finally { approved=null; }
    }
}
