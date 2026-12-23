using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using UnifierTSL.FileSystem;
using UnifierTSL.Module;
using UnifierTSL.PluginHost.Configs;
using UnifierTSL.Plugins;
using UnifierTSL.Packaging;
using UnifierTSL.PluginService;
using UnifierTSL.Reflection.Metadata;

namespace UnifierTSL.PluginHost.Hosts.Dotnet;

public sealed record PluginMaintenanceResult(bool Ok, string Status, string Message,
    string Ticket = "", string Sha256 = "", string Previous = "");

public partial class DotnetPluginHost
{
    private sealed record Plan(string Source, DotnetPluginInfo Info, PluginContainer? Previous, string Ticket, long Expires, bool StageOnly = false, LiveFeature? Feature = null, long Generation = 0);
    private Plan? approved;
    private volatile bool blocked;
    private volatile bool stopping;
    private static bool Managed => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("UTSL_MANAGER_PIPE"));
    private static string DisabledPath => Path.Combine(LauncherConfigStore.RootConfigRelativeDir, ".plugin-maintenance-off");
    private static string Root => Path.GetFullPath("plugins");
    private static readonly HashSet<string> RestartRequired = new(StringComparer.OrdinalIgnoreCase) {
        "TShockAPI", "PGameAPI", "EdgeStitch",
        "ManagedLauncherShutdown", "CustomPlayer", "PigeonRPG", "LazyAPI", "StatusTextManager"
    };

    private static bool NeedsAdmissionLease(string? name) =>
        string.Equals(name, "Dimensions.UnifierTSL", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "WorldSwitchRouter", StringComparison.OrdinalIgnoreCase);

    private static PluginMaintenanceResult Failure(string message) => new(false,"error",message);

    private string Capability(PluginContainer item) {
        string name=item.PluginAssembly.GetName().Name ?? item.Name;
        if (item.Plugin is ILiveFeatureOwner owner)
            return blocked || File.Exists(DisabledPath) ? "暂存 · 在线更新关闭" :
                $"单 DLL · 功能可在线更新和重载 · {owner.Feature.Description} · 第 {owner.Feature.Generation} 代 · 核心仅暂存";
        if (RestartRequired.Contains(name)) return "维护 · 核心或共享依赖";
        if (item.Plugin is not IHotReloadPlugin) return "维护 · 运行版无交接接口";
        if (item.Module.Dependencies.Length>0 || !CanHotReloadTopology(item,out _) ||
            !string.Equals(item.Location.FilePath,Path.Combine(Root,name+".dll"),StringComparison.OrdinalIgnoreCase))
            return "维护 · 依赖或目录不能独立更换";
        if (blocked || File.Exists(DisabledPath)) return "暂存 · 在线更新关闭";
        if (NeedsAdmissionLease(name) && !UnifiedServerCoordinator.StableForPluginChange()) return "暂缓 · 登录或切服中";
        return "支持在线交接 · 需预检新版";
    }

    public PluginMaintenanceResult MaintenanceStatus(string? assembly = null) {
        var loaded = Plugins.Where(x=>x.LoadStatus==PluginLoadStatus.Loaded);
        if (!string.IsNullOrEmpty(assembly)) {
            var match=loaded.FirstOrDefault(p=>string.Equals(p.PluginAssembly.GetName().Name,assembly,StringComparison.OrdinalIgnoreCase));
            return new(true,"status",match==null ? "未加载" : $"{match.Version} · {Capability(match)}","",match?.Location.Hash ?? "");
        }
        var items = loaded.OrderBy(p=>p.Name,StringComparer.OrdinalIgnoreCase)
            .Select(p=>$"{p.PluginAssembly.GetName().Name} {p.Version} · {Capability(p)}").ToArray();
        string state=blocked ? "需要维护" : File.Exists(DisabledPath) ? "已关闭" : "已开启";
        return new(true,"status",$"在线更新{state} · 已加载 {items.Length} 个插件\n"+string.Join("\n",items));
    }

    public async Task<PluginMaintenanceResult> SetMaintenanceAsync(bool enable) {
        await MaintenanceGate.WaitAsync();
        try {
            if (stopping) return Failure("插件宿主正在关闭");
            approved = null;
            directoryPreview = null;
            Directory.CreateDirectory(Path.GetDirectoryName(DisabledPath)!);
            if (enable) File.Delete(DisabledPath);
            else File.WriteAllText(DisabledPath,"off");
            return new(true,"setting", enable ? "已允许手动更新兼容插件" : "已关闭在线更新，仅可暂存");
        }
        catch (Exception e) { return Failure(e.Message); }
        finally { MaintenanceGate.Release(); }
    }

    private static byte[] ReadImage(string path) {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//") ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network ||
            !Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请指定本机 DLL 的完整路径");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > 67108864) throw new InvalidDataException("插件文件大小须在 64 MiB 以内");
        byte[] data = new byte[file.Length];
        file.ReadExactly(data);
        return data;
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    // Metadata only. Do not run user constructors, load other DLLs or reorganize the plugin directory here.
    internal async Task<PluginMaintenanceResult> CheckReloadAsync(string source) {
        await MaintenanceGate.WaitAsync();
        try {
            directoryPreview=null;
            var check=CheckOne(source,true);
            if(!Managed || check.Status!="ready" || check.Previous!=check.Sha256) {
                approved=null;
                return Failure("当前版本不可重新初始化。"+check.Message);
            }
            return check;
        } finally { MaintenanceGate.Release(); }
    }

    public async Task<PluginMaintenanceResult> CheckPluginAsync(string source) {
        await MaintenanceGate.WaitAsync();
        try { directoryPreview = null; return CheckOne(source); }
        finally { MaintenanceGate.Release(); }
    }

    private PluginMaintenanceResult CheckOne(string source, bool reload = false) {
        try {
            if (stopping) return Failure("插件宿主正在关闭");
            approved = null;
            if (blocked) return Failure("上次插件交接未正常完成，需要手动维护");
            byte[] data = ReadImage(source);
            string hash = Hash(data);
            using var pe = new PEReader(new MemoryStream(data,false));
            var reader = pe.GetMetadataReader();
            string name = MetadataBlobHelpers.ReadAssemblyName(reader);
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
                !Managed && !string.Equals(name + ".dll",Path.GetFileName(source),StringComparison.OrdinalIgnoreCase))
                return Failure("文件名必须与程序集名称一致");
            string target = Path.Combine(Root, name + ".dll");
            var info = new ModulePreloadInfo(new FileSignature(target,hash,File.GetLastWriteTimeUtc(source)), name,
                MetadataBlobHelpers.HasCustomAttribute(reader, typeof(CoreModuleAttribute).FullName!),
                MetadataBlobHelpers.HasCustomAttribute(reader, typeof(ModuleDependenciesAttribute<>).FullName!),
                MetadataBlobHelpers.HasCustomAttribute(reader, typeof(RequiresCoreModuleAttribute).FullName!) ? "shared" : null);
            var entries = global::UnifierTSL.PluginHost.Hosts.Dotnet.PluginDiscoverer.ExtractPluginInfos(info,reader);
            if (entries.Count == 0) return Failure("未发现 UTSL 插件入口");
            var loaded = Plugins.Where(x=>string.Equals(x.PluginAssembly.GetName().Name,name,StringComparison.OrdinalIgnoreCase)).ToArray();
            PluginContainer? old = loaded.FirstOrDefault();
            if (FeaturePackage.Retired(name)) return Failure("旧独立功能已停用，请更新 "+name[..^5]+".dll");
            string before = old?.Location.Hash ?? "";
            if (old == null && (new ModuleAssemblyLoader("plugins").TryGetExistingModule(target,out _) ||
                !Managed && Directory.Exists(Root) && Directory.EnumerateDirectories(Root).Any(d=>File.Exists(Path.Combine(d,name+".dll")))))
                return Failure("同名模块已经存在，请手动核对");
            if (old != null && old.LoadStatus != PluginLoadStatus.Loaded) return Failure("原插件状态异常，请安排维护");
            if (hash == before && !reload) return new(true,"same",name+" 已运行相同文件","",hash,before);
            var candidate = entries[0];
            string entry = candidate.EntryPoint.EntryPointString;
            string summary = $"{name} {old?.Version.ToString() ?? "新增"} → {candidate.Metadata.Version}";
            PluginMaintenanceResult Hold(string reason) {
                string id=Managed ? "" : Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
                if (!Managed) approved=new(source,candidate,old,id,Environment.TickCount64+300000,true);
                return new(true,"pending",summary+" · "+reason,id,hash,before);
            }
            if (File.Exists(DisabledPath)) return Hold("本服已关闭在线更新");
            if (NeedsAdmissionLease(name) && !UnifiedServerCoordinator.StableForPluginChange())
                return Hold("正在登录或切服，请稍后重新检查");
            if (old?.Plugin is ILiveFeatureOwner owner) {
                if (entries.Count != 1 || loaded.Length != 1 || old.Name != candidate.Metadata.Name ||
                    old.Plugin.GetType().FullName != entry || (reload && before != hash))
                    return Hold("功能入口或版本不同，需手动维护");
                var baseline = Managed ? old.Module.Signature : old.Location;
                var bytes = ReadImage(baseline.FilePath);
                if (Hash(bytes) != baseline.Hash) return Failure("运行文件已变化，请先扫描目录。");
                if (!reload) {
                    var core = FeaturePackage.Read(bytes);
                    var incoming = FeaturePackage.Read(data);
                    if (core == null || incoming == null || core.Owner != name || core.CoreHash != incoming.CoreHash)
                        return Hold("核心内容已变化，仅暂存，需手动维护");
                }
                var feature = owner.Feature;
                string number = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
                approved = new(source, candidate, old, number, Environment.TickCount64+300000,
                    Feature:feature, Generation:feature.Generation);
                string action = reload ? "重新初始化" : "单 DLL 在线更新";
                return new(true,"ready",$"{name} · {action} · {feature.Description} · 保留核心和会话",number,hash,before);
            }
            if (RestartRequired.Contains(name) || info.IsCoreModule || info.SpecifiesDependencies || info.IsRequiredCoreModule)
                return Hold("核心或共享依赖插件需手动维护");
            if (Directory.Exists(Path.Combine(Root,name)) || old?.Module.Dependencies.Length > 0)
                return Hold("插件含独立目录或私有依赖，需手动维护");
            if (entries.Count != 1 || loaded.Length > 1) return Hold("多入口插件需手动维护");
            if (old != null && (old.Plugin is not IHotReloadPlugin || !CanHotReloadTopology(old,out _) ||
                !string.Equals(old.Location.FilePath,target,StringComparison.OrdinalIgnoreCase) ||
                old.Plugin.GetType().FullName != entry || old.Name != candidate.Metadata.Name))
                return Hold("运行版不支持交接，或其入口与依赖发生变化");
            if (Plugins.Any(x => x!=old && (string.Equals(x.Name,candidate.Metadata.Name,StringComparison.OrdinalIgnoreCase)
                || string.Equals(x.Location.FilePath,target,StringComparison.OrdinalIgnoreCase))))
                return Failure("插件名称或目标文件冲突");
            if (!Managed && (old == null ? File.Exists(target) : !old.Location.ContentEquals(target)))
                return Failure("运行文件已被改动，请先核对原版");
            if (!DeclaresHotReload(reader,entry)) return Hold("新版未声明在线维护支持");
            string ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
            approved = new(source,candidate,old,ticket,Environment.TickCount64+300000);
            return new(true,"ready",summary+" · 可在线应用",ticket,hash,before);
        }
        catch (Exception e) { return Failure("检查失败 · "+e.Message); }
    }

    private static bool DeclaresHotReload(MetadataReader reader,string entry) {
        foreach (var handle in reader.TypeDefinitions) {
            var type=reader.GetTypeDefinition(handle);
            var ns=reader.GetString(type.Namespace);
            if ((ns.Length==0 ? "" : ns+".")+reader.GetString(type.Name)!=entry) continue;
            foreach (var ih in type.GetInterfaceImplementations()) {
                var t=reader.GetInterfaceImplementation(ih).Interface;
                if (t.Kind!=HandleKind.TypeReference) continue;
                var reference=reader.GetTypeReference((TypeReferenceHandle)t);
                if (reference.ResolutionScope.Kind!=HandleKind.AssemblyReference) continue;
                var contract=reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
                if (reader.GetString(contract.Name)!=typeof(IHotReloadPlugin).Assembly.GetName().Name) continue;
                if (reader.GetString(reference.Namespace)==typeof(IHotReloadPlugin).Namespace &&
                    reader.GetString(reference.Name)==nameof(IHotReloadPlugin)) return true;
            }
        }
        return false;
    }

    public async Task<PluginMaintenanceResult> ApplyPluginAsync(string ticket) {
        await MaintenanceGate.WaitAsync();
        try {
            if (directoryPreview != null) return await ConfirmDirectoryAsync(ticket);
            return await ApplyOneAsync(ticket);
        }
        finally { MaintenanceGate.Release(); }
    }

    private async Task<PluginMaintenanceResult> ApplyOneAsync(string ticket) {
        try {
            if (stopping || blocked || approved is not { } plan || ticket != plan.Ticket || Environment.TickCount64 > plan.Expires)
                return Failure("确认号无效或已过期，请重新检查");
            approved = null;
            if (!plan.StageOnly && File.Exists(DisabledPath)) return Failure("已关闭在线更新");
            var image = ReadImage(plan.Source);
            var location = plan.Info.Location;
            if (Hash(image)!=location.Hash || (plan.Previous!=null && !Plugins.Contains(plan.Previous)))
                return Failure("检查后插件有变动，请重新检查");
            if (plan.Feature is { } feature) {
                if (plan.Previous?.Plugin is not ILiveFeatureOwner owner || !ReferenceEquals(owner.Feature,feature) ||
                    feature.Generation != plan.Generation ||
                    plan.Previous.LoadStatus != PluginLoadStatus.Loaded ||
                    (!Managed && !plan.Previous.Location.ContentEquals(plan.Previous.Location.FilePath)))
                    return Failure("功能版本已变化，请重新检查。");
                if (plan.Previous.Location.Hash == location.Hash) {
                    feature.SwitchPackage(FeaturePackage.Read(image)?.Code, plan.Generation, static () => { });
                    return new(true,"applied",$"{feature.Description} 已重新初始化 · 第 {feature.Generation} 代 · 核心未卸载",
                        "",location.Hash,location.Hash);
                }
                location = location with { FilePath = plan.Previous.Location.FilePath };
            }
            if (plan.StageOnly) {
                string folder = Path.Combine(LauncherConfigStore.RootConfigRelativeDir,"插件待维护",location.Hash);
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder,Path.GetFileName(location.FilePath));
                if (!File.Exists(path)) {
                    var tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
                    try { File.WriteAllBytes(tmp,image); File.Move(tmp,path); }
                    finally { if (File.Exists(tmp)) File.Delete(tmp); }
                }
                if (!location.ContentEquals(path)) return Failure("待维护文件不一致");
                return new(true,"pending","已暂存，未启用。请手动安排维护 · "+Path.GetFullPath(path));
            }
            bool pauseForAdd = plan.Previous == null && NeedsAdmissionLease(Path.GetFileNameWithoutExtension(location.FilePath));
            using var lease = pauseForAdd ? UnifiedServerCoordinator.TryPauseAdmissions() : null;
            if (pauseForAdd && lease == null) return Failure("连接正在变化，请重新检查");
            string target = location.FilePath;
            if (!Managed) CacheImage(location, image);
            string? backup = null;
            bool written = false, committed = false;
            void Publish() {
                // A managed sandbox is immutable. The manager pins the next startup selection separately.
                if (Managed) return;
                Directory.CreateDirectory(Root);
                string temp = target+"."+Guid.NewGuid().ToString("N")+".tmp";
                try {
                    using (var output = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                        output.Write(image);
                        output.Flush(true);
                    }
                    if (plan.Previous is { } previous) {
                        if (!previous.Location.ContentEquals(target)) throw new IOException("旧文件已变化，已停止");
                        backup = Path.Combine(Root,".history",Guid.NewGuid().ToString("N"),Path.GetFileName(target));
                        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                        File.Replace(temp,target,backup);
                    } else File.Move(temp,target);
                    written=true;
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            try {
                if (plan.Feature is { } slot && plan.Previous is { } running) {
                    var prior = running.Location;
                    var package = FeaturePackage.Read(image) ?? throw new InvalidDataException("缺少功能资源。");
                    slot.SwitchPackage(package.Code, plan.Generation, Publish);
                    running.SetActivePackage(location);
                    committed = true;
                    return new(true,"applied",$"{slot.Description} 已更新 · 第 {slot.Generation} 代 · 核心未卸载",
                        "",location.Hash,prior.Hash);
                }
                if (plan.Previous == null) {
                    var added = await AddOneAsync(plan.Info,image,Publish);
                    if (!added.Ok) return added;
                } else {
                    string entry = plan.Info.EntryPoint.EntryPointString;
                    var req = new PluginHotReloadRequest(target,entry);
                    var result = await TryHotReloadInternalAsync(req,req.ResolveMatchKey(),CancellationToken.None,plan.Info,image,Publish);
                    if (!result.Success) {
                        blocked = result.ReasonCode==HotReloadReasonCode.RollbackFailed;
                        return Failure($"{result.ReasonCode} · {result.Message}");
                    }
                }
                committed=true;
                return new(true,"applied",$"{plan.Info.Metadata.Name} {plan.Info.Metadata.Version} 已生效"+
                    (backup==null ? "" : " · 上版 "+backup),"",location.Hash,plan.Previous?.Location.Hash ?? "");
            }
            finally {
                if (written && !committed) {
                    try {
                        if (!location.ContentEquals(target)) throw new IOException("提交期间文件发生变化，请手动恢复");
                        if (backup != null) File.Replace(backup,target,null);
                        else File.Delete(target);
                    }
                    catch { blocked=true; throw; }
                }
            }
        }
        catch (Exception e) { return Failure("执行失败 · "+e.Message); }
    }

    private async Task<PluginMaintenanceResult> AddOneAsync(DotnetPluginInfo info,byte[] image,Action persist) {
        if (Plugins.Any(p=>string.Equals(p.Location.FilePath,info.Location.FilePath,StringComparison.OrdinalIgnoreCase)))
            return Failure("插件已经加载");
        var next=dotnetPluginLoader.LoadPluginCandidate(info,out _,image);
        if (next==null) return Failure("无法加载插件，请检查依赖与入口");
        bool initialized=false;
        try {
            if (next.Plugin is not IHotReloadPlugin) throw new InvalidOperationException("插件不支持在线初始化");
            var plugins=SortPlugins();
            var prior=plugins.Select(x=>new PluginInitInfo(x,Task.CompletedTask,CancellationToken.None)).ToImmutableArray();
            initialized=true;
            next.Plugin.BeforeGlobalInitialize(plugins.Add(next));
            var config=new ConfigRegistrar(next,Path.Combine(LauncherConfigStore.RootConfigRelativeDir,info.Module.ModuleName));
            await next.Plugin.InitializeAsync(config,prior,CancellationToken.None);
            persist();
            if (!ModuleAssemblyLoader.Promote(next.Module,null)) throw new IOException("模块名已被占用");
            next.LoadStatus=PluginLoadStatus.Loaded;
            ImmutableInterlocked.Update(ref Plugins,p=>p.Add(next));
            return new(true,"applied","初始化完成");
        }
        catch (Exception ex) {
            try { if (initialized) await next.Plugin.ShutdownAsync(CancellationToken.None); }
            catch { blocked=true; }
            try { dotnetPluginLoader.UnloadCandidate(next); }
            catch { blocked=true; }
            return Failure("初始化失败 · "+ex.Message+(blocked ? " · 清理失败，需要手动维护" : ""));
        }
    }
}
