using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UnifierTSL.Plugins;

// File boundary only. Do not translate REST, IPC, player records or dictionary identifiers.
public static class ChineseJson
{
    private sealed class Names
    {
        private readonly Dictionary<string, (string Native, string Chinese)> aliases = new(StringComparer.OrdinalIgnoreCase);
        public Names(string fields, params (string Alias, string Canonical)[] legacy)
        {
            foreach (var token in fields.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = token.Split('=');
                aliases.Add(pair[0], (pair[0], pair[1]));
                aliases.Add(pair[1], (pair[0], pair[1]));
            }
            foreach (var (alias, canonical) in legacy)
                aliases.Add(alias, aliases[canonical]);
        }

        public string Resolve(string key, bool write) =>
            aliases.TryGetValue(key, out var pair) ? (write ? pair.Chinese : pair.Native) : key;
    }

    private static readonly Dictionary<string,Names> Maps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["launcher"] = new("launcher=启动设置 logging=日志设置 mode=记录方式 joinServer=加入世界方式 autoStartServers=自动启动世界 listenPort=监听端口 serverPassword=服务器密码 colorfulConsoleStatus=彩色控制台状态 name=世界名称 worldName=地图文件名 seed=地图种子 difficulty=难度 size=地图大小 evil=邪恶地形 consoleStatus=控制台状态 "
            + "targetUps=目标更新频率 healthyUpsDeviation=正常频率偏差 warningUpsDeviation=警告频率偏差 utilHealthyMax=正常占用率上限 utilWarningMax=警告占用率上限 onlineWarnRemainingSlots=剩余名额预警 onlineBadRemainingSlots=剩余名额告警 bandwidthUnit=带宽单位 bandwidthRolloverThreshold=带宽单位切换阈值 "
            + "upWarnKBps=世界上行预警千字节每秒 upBadKBps=世界上行告警千字节每秒 downWarnKBps=世界下行预警千字节每秒 downBadKBps=世界下行告警千字节每秒 launcherUpWarnKBps=全服上行预警千字节每秒 launcherUpBadKBps=全服上行告警千字节每秒 launcherDownWarnKBps=全服下行预警千字节每秒 launcherDownBadKBps=全服下行告警千字节每秒"),
        ["ssc"] = new("Enabled=启用服务器角色 EnablePersonalSscCandidate=允许已核验超管使用个人角色 ServerSideCharacterSave=角色保存间隔分钟 LogonDiscardThreshold=登录后禁止丢弃毫秒 StartingHealth=初始生命 StartingMana=初始魔力 StartingInventory=初始背包 WarnPlayersAboutBypassPermission=提示绕过服务器角色权限 KeepPlayerAppearance=保留玩家外观 netID=物品编号 stack=数量 prefix=前缀编号 favorited=收藏"),
        ["policy"] = new("World=主世界 Worlds=适用世界 RestrictInteractions=限制交互"),
        ["status"] = new("Settings=设置 LogLevel=日志等级 StatusTextSettings=状态栏项目 TypeName=类型 Text=内容 PluginName=插件名称 Enabled=启用 OverrideInterval=覆盖刷新间隔 UpdateInterval=刷新间隔"),
        ["reward"] = new("Hint1=说明一 Hint2=说明二 Hint3=说明三 Hint4=说明四 Replaces=替换的礼包 PlayerPacks=玩家礼包 SponsorPacks=赞助礼包 ExecuteCommands=执行指令 Groups=适用权限组 HardModeReplacesNormal=困难模式替换普通礼包 IsHardMode=仅困难模式 Items=物品列表 Name=礼包名称"),
        ["progressbag"] = new("netID=物品编号 stack=数量 prefix=前缀编号 favorited=收藏"),
        ["commands"] = new("ID=编号 X=横坐标 Y=纵坐标"),
        ["shop"] = new("ID=商品编号 开荒补给ID=开荒补给编号 物品ID=物品编号"),
        ["roles"] = new("杀死不给货币NPC=击杀无货币的生物 杀死雕像生成NPC不给货币=击杀雕像生成的生物不给货币"),
        ["quest"] = new("解锁NPC=解锁生物 任务ID=任务编号 要求ID=要求编号"),
        ["economy"] = new("不结算NPC=不结算的生物 忽略友好与城镇NPC=忽略友好与城镇生物"),
        ["guard"] = new("职业BUFF白名单=职业增益白名单 自动读取职业BUFF白名单=自动读取职业增益白名单 最低RPG等级=最低角色等级"),
        ["loot"] = new("物品ID=物品编号 组ID=分组编号"),
        ["monsters"] = new("弹幕ID=弹幕编号 排除城镇NPC=排除城镇生物 排除友好NPC=排除友好生物 排除Boss=排除首领 排除NPC=排除生物 启用自定义AI=启用自定义行为 生成偏移Y=生成纵向偏移 自动枚举Boss=自动枚举首领 AI=行为模式 NPCID=生物编号 Boss列表=首领列表 Boss难度=首领难度 Boss主题=首领主题"),
        ["skills"] = new("技能ID=技能编号 装备ID=装备编号 套装ID=套装编号 弹幕ID=弹幕编号 生成偏移X=生成横向偏移 生成偏移Y=生成纵向偏移 AI0=行为参数零 AI1=行为参数一 AI2=行为参数二 BuffID=增益编号"),
        ["aliases"] = new("version=版本 bypassPermission=绕过权限 entries=别名列表 newCommand=新指令 sourceCommand=原指令 enabled=启用 supplement=补充参数 notSource=禁用原指令 condition=条件 cooldownSeconds=冷却秒 shareCooldown=共享冷却"),
        ["boss"] = new("Boss限制模式=首领限制模式 BOSS限制=启用首领限制 新BOSS召唤最低人数=新首领召唤最低人数 BossSummonOverrides=首领召唤例外 QuitLimitEnabled=启用退出限制 LateCompEnabled=启用后期补偿 GhostRespawnSeconds=幽灵复活秒数 TimeLockEnabled=启用时间锁 WorldId=世界编号 ServerStartTime=开服时间 TimeSchedule=解锁时间表 BlockLockedBossSpawn=阻止未解锁首领生成 Day=天数 Name=名称 Time=时间")
    };
    private static readonly Dictionary<string,Names> Values = new(StringComparer.OrdinalIgnoreCase)
    {
        ["launcher.joinServer"] = new("none=不指定 first=首个世界 random=随机世界"),
        ["launcher.difficulty"] = new("normal=普通 expert=专家 master=大师 creative=旅途", ("journey", "creative")),
        ["launcher.evil"] = new("random=随机 corruption=腐化 crimson=猩红"),
        ["launcher.size"] = new("small=小型 medium=中型 large=大型"),
        ["launcher.mode"] = new("txt=文本 sqlite=数据库 none=关闭"),
        ["launcher.bandwidthUnit"] = new("bytes=字节 bits=比特"),
        ["status.LogLevel"] = new("INFO=信息 WARN=警告 ERROR=错误 DEBUG=调试"),
        ["boss.Boss限制模式"] = new("disabled=关闭")
    };
    private static readonly JsonSerializerOptions Options = new()
        { WriteIndented=true, Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Read(string schema, string json) => ConvertNames(schema, json, false);
    public static string Write(string schema, string json) => ConvertNames(schema, json, true);

    // 逐项读写的 Newtonsoft 转换器复用同一份键名，不对整份礼包或玩家记录再做转换。
    public static string FieldName(string schema, string key, bool write) => Maps[schema].Resolve(key, write);

    // 固定结构只进入有配置字段的子节点。首领例外、扩展字典、玩家记录中的键是数据。
    private static bool HasChildFields(string schema, string key) => schema switch {
        "launcher" => key is "launcher" or "logging" or "autoStartServers" or "consoleStatus",
        "ssc" => key == "StartingInventory",
        "policy" => false,
        "status" => key is "Settings" or "StatusTextSettings",
        "reward" => key is "PlayerPacks" or "SponsorPacks",
        "progressbag" => key is "礼包" or "礼包奖励" or "Bags" or "Award",
        "commands" => key is "标牌" or "开关" or "区域",
        "aliases" => key == "entries",
        "boss" => key == "TimeSchedule",
        // RPG 的配置分布在多层模块和列表中。
        _ => true
    };

    private static string ConvertNames(string schema, string json, bool write)
    {
        schema = schema.ToLowerInvariant();
        var names = Maps[schema];
        // 赞助礼包一直允许手写注释和尾逗号，启动配置等仍按严格 JSON 读取。
        bool reward = schema == "reward";
        var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions {
            AllowDuplicateProperties = false,
            AllowTrailingCommas = reward,
            CommentHandling = reward ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow
        });
        if (root is not JsonObject && root is not JsonArray) throw new JsonException("配置必须是对象或数组。");
        Visit(root);
        return root.ToJsonString(Options);

        void Visit(JsonNode? node)
        {
            if (node is JsonArray array) { foreach (var item in array) Visit(item); return; }
            if (node is not JsonObject obj) return;
            for (int i=0; i<obj.Count; i++)
            {
                var (key, value) = obj.GetAt(i);
                string native = names.Resolve(key, false);
                string target = write ? names.Resolve(key, true) : native;
                if (target != key && obj.ContainsKey(target))
                    throw new JsonException($"配置字段重复：{obj.GetPath()} 下的{names.Resolve(key, true)}（{native}，英文名忽略大小写）。");
                if (target != key) { obj.RemoveAt(i); obj.Insert(i, target, value); }
                if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
                    Values.TryGetValue(schema+"."+native, out var values))
                    obj[target] = values.Resolve(text, write);
                if (value is JsonObject or JsonArray && HasChildFields(schema, native)) Visit(value);
            }
        }
    }

    internal static string FromConfig<T>(string content) => typeof(T).FullName switch {
        "TShockAPI.Configuration.SscSettings" => Read("ssc", content),
        "PigeonCityPolicy.CityPolicy+Settings" => Read("policy", content), _ => content };
    internal static string ToConfig<T>(string content) => typeof(T).FullName switch {
        "TShockAPI.Configuration.SscSettings" => Write("ssc", content),
        "PigeonCityPolicy.CityPolicy+Settings" => Write("policy", content), _ => content };
}
