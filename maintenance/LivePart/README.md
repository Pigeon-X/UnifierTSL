# 独立功能更新

使用系统 .NET 10。首次启用需要配套引擎和对应宿主。功能只接收值，不能持有玩家、世界、钩子或数据库。不要把有状态的登录、跨图、存档或停服逻辑放进这里。

- PGameAPI.Live 负责帮助页布局。
- CustomPlayer.Live 负责聊天头衔和正文的组合。
- PigeonRPG.Live 负责菜单、任务和奖励配色。
- StatusTextManager.Live 负责 /st 显隐选项。
- EdgeStitch.Live 负责世界链与落点配置自检。

编译时给出对应的 X.Live.cs 和目标引擎的 lib 目录。每种功能单独输出。修改实现时更新 Feature.Version，保留兼容的 Contract 和委托签名。

```text
dotnet build maintenance/LivePart -c Release -p:FeatureSource="D:\src\PGameAPI.Live.cs" -p:UtslReferenceDir="D:\UTSL\lib" -o "D:\out\PGameAPI.Live"
```

仅投放 X.Live.dll。管理器放到根目录 Plugins，扫描并确认。首次新增选目标服，更新默认逐个交接已启用的服。回退选对应服的上一版。独立 UTSL 放到 plugins，用「插件 扫描」「插件 更新 X.Live」「插件 确认 确认号」。新增用「插件 新增 X.Live」，重载用「插件 重载 X.Live」，回退用「插件 回退 X.Live」。

重载 X 本身仅重新创建当前功能。功能版本不匹配或自检失败时保留原版。没有独立模块时使用核心内置实现。修改核心 DLL 仍须手动维护受影响的实例。TShockAPI、LazyAPI 和 ManagedLauncherShutdown 仅支持维护更新。

DLL 具有服务器进程权限。仅使用可信发布物。自检用于兼容性验证，不能隔离任意代码。
