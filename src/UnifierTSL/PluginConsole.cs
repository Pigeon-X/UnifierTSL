using UnifierTSL.PluginHost.Hosts.Dotnet;
using UnifierTSL.Plugins;
using UnifierTSL.PluginService;

namespace UnifierTSL;

// Only the real launcher input loop and its private manager channel enter this class.
// Game chat, world chat, REST and player command dispatch never accept file paths.
internal static class PluginConsole
{
    internal static volatile bool Ready;

    internal static async Task<PluginMaintenanceResult> ExecuteAsync(string action,string? value) {
        if (!Ready || UnifierApi.PluginHosts.GetPluginHost("dotnet") is not DotnetPluginHost host)
            return new(false,"error","插件宿主尚未就绪");
        return action switch {
            "plugin-check" => await host.CheckPluginAsync(value ?? ""),
            "plugin-apply" => await host.ApplyPluginAsync(value ?? ""),
            "plugin-enable" => await host.SetMaintenanceAsync(true),
            "plugin-disable" => await host.SetMaintenanceAsync(false),
            "plugin-status" => host.MaintenanceStatus(value),
            _ => new(false,"error","未知操作")
        };
    }

    internal static bool TryHandle(string input,Action<string> write) {
        var fields=input.Split(' ',3,StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length==0 || fields[0] is not ("插件" or "/插件")) return false;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("UTSL_MANAGER_PIPE"))) {
            write("请在管理器的插件库操作，以同步下次启动的选版。");
            return true;
        }
        var action = fields.ElementAtOrDefault(1) switch {
            "检查" or "回退" when fields.Length==3 => "plugin-check",
            "确认" when fields.Length==3 => "plugin-apply",
            "开" when fields.Length==2 => "plugin-enable",
            "关" when fields.Length==2 => "plugin-disable",
            "状态" when fields.Length is 2 or 3 => "plugin-status",
            _ => ""
        };
        if (action=="") {
            write("插件 检查 \"本机DLL完整路径\"  |  插件 确认 编号  |  插件 回退 \"上版DLL完整路径\"  |  插件 状态 [程序集名]  |  插件 开/关");
            return true;
        }
        try {
            var result=ExecuteAsync(action,fields.ElementAtOrDefault(2)?.Trim('"')).GetAwaiter().GetResult();
            write(result.Message);
            if (result.Ticket.Length>0)
                write((result.Status=="pending" ? "仅暂存，需手动维护" : "在线应用，请核对版本")+
                    $" · SHA256 {result.Sha256}\n5 分钟内输入 插件 确认 {result.Ticket}");
        }
        catch (Exception e) { write("插件操作失败 · "+e.Message); }
        return true;
    }
}
