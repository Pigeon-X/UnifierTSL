using System.Text.Json;
using System.Text.Json.Nodes;
using UnifierTSL.Plugins;

int passed = 0, failed = 0;
void Check(string name, Action test)
{
    try { test(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception error) { failed++; Console.WriteLine($"FAIL {name} {error.Message}"); }
}

static void Require(bool ok, string reason)
{
    if (!ok) throw new InvalidDataException(reason);
}

static void Reject(Action action)
{
    try { action(); }
    catch (JsonException) { return; }
    throw new InvalidDataException("重复字段被接受");
}

foreach (var pair in new[] {
    "\"ListenPort\":2081,\"监听端口\":2082",
    "\"监听端口\":2082,\"ListenPort\":2081",
    "\"listenPort\":2081,\"LISTENPORT\":2082",
    "\"listenPort\":2081,\"listenPort\":2081"
})
{
    var input = "{\"launcher\":{" + pair + "}}";
    Check("拒绝读取 " + pair, () => Reject(() => ChineseJson.Read("launcher", input)));
    Check("拒绝回写 " + pair, () => Reject(() => ChineseJson.Write("launcher", input)));
}

const string native = """
    {"launcher":{"listenPort":2081,"joinServer":"first","serverPassword":"Normal",
    "autoStartServers":[{"name":"First","worldName":"首个世界","seed":"Random","size":"large","difficulty":"expert","evil":"random"}]}}
    """;
const string localized = """
    {"启动设置":{"监听端口":2081,"加入世界方式":"首个世界","服务器密码":"Normal",
    "自动启动世界":[{"世界名称":"First","地图文件名":"首个世界","地图种子":"Random","地图大小":"大型","难度":"专家","邪恶地形":"随机"}]}}
    """;
const string legacy = """
    {"LAUNCHER":{"ListenPort":2081,"JoinServer":"First","ServerPassword":"Normal",
    "AutoStartServers":[{"Name":"First","WorldNAME":"首个世界","Seed":"Random","Size":"LARGE","Difficulty":"Expert","EVIL":"RANDOM"}]}}
    """;
foreach (var (name, input) in new[] { ("英文", native), ("大小写变体", legacy), ("中文", localized) })
{
    Check(name + "端口、世界列表、种子、密码读写一致", () =>
    {
        var decoded = ChineseJson.Read("launcher", input);
        var saved = ChineseJson.Write("launcher", input);
        Require(JsonNode.DeepEquals(JsonNode.Parse(decoded), JsonNode.Parse(native)), decoded);
        Require(JsonNode.DeepEquals(JsonNode.Parse(saved), JsonNode.Parse(localized)), saved);
        Require(ChineseJson.Read("launcher", saved) == decoded, "保存重读不一致");
    });
}

foreach (var (schema, json) in new[] {
    ("launcher", """{"launcher":{"扩展":{"listenPort":1,"监听端口":2,"mode":"txt"}}}"""),
    ("boss", """{"BossSummonOverrides":{"name":true,"Name":false,"名称":true}}"""),
    ("reward", """{"SponsorPacks":[{"Name":"Items","扩展":{"name":"first","Name":"second","礼包名称":1}}]}"""),
    ("aliases", """{"entries":[{"newCommand":"enabled","扩展":{"Enabled":7,"启用":8}}]}"""),
    ("ssc", """{"StartingInventory":[{"netID":8,"stack":50,"prefix":1}],"扩展":{"Stack":{},"stack":{}}}"""),
    ("commands", """{"标牌":[{"ID":"编号","X":1,"Y":2,"动作":[{"指令":"/say X"}]}],"扩展":{"ID":1,"id":2}}"""),
    ("status", """{"Settings":{"StatusTextSettings":[{"Text":"INFO","PluginName":"WARN","扩展":{"Text":1,"内容":2}}]}}""")
})
{
    Check(schema + " 保留字典键、动态值和扩展", () =>
    {
        var saved = ChineseJson.Write(schema.ToUpperInvariant(), json);
        Require(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(ChineseJson.Read(schema, saved))), saved);
    });
}

foreach (var (schema, input, expected) in new[] {
    ("boss", """{"BOSSSUMMONOVERRIDES":{"name":true,"Name":false},"timeschedule":[{"NAME":"Day","DAY":3}]}""",
        """{"首领召唤例外":{"name":true,"Name":false},"解锁时间表":[{"名称":"Day","天数":3}]}"""),
    ("ssc", """{"enabled":true,"startingInventory":[{"NetID":8,"Stack":50,"Prefix":1,"Favorited":false}]}""",
        """{"启用服务器角色":true,"初始背包":[{"物品编号":8,"数量":50,"前缀编号":1,"收藏":false}]}"""),
    ("policy", """{"world":"First","WORLDS":["Enabled","World"],"restrictInteractions":false}""",
        """{"主世界":"First","适用世界":["Enabled","World"],"限制交互":false}"""),
    ("status", """{"settings":{"loglevel":"info","statusTextSettings":[{"text":"ERROR","enabled":true}]}}""",
        """{"设置":{"日志等级":"信息","状态栏项目":[{"内容":"ERROR","启用":true}]}}"""),
    ("commands", """{"标牌":[{"id":"Y","x":12,"y":34}]}""", """{"标牌":[{"编号":"Y","横坐标":12,"纵坐标":34}]}""")
})
{
    Check(schema + " 规范中文回写", () =>
    {
        var saved = ChineseJson.Write(schema, input);
        Require(JsonNode.DeepEquals(JsonNode.Parse(saved), JsonNode.Parse(expected)), saved);
        Require(ChineseJson.Write(schema, ChineseJson.Read(schema, saved)) == saved, "重复回写不稳定");
    });
}
Check("启动配置仍拒绝注释和尾逗号", () =>
{
    Reject(() => ChineseJson.Read("launcher", "{/*注释*/}"));
    Reject(() => ChineseJson.Read("launcher", "{\"launcher\":{},}"));
});
Check("嵌套数组中的大小写与中文冲突", () =>
{
    Reject(() => ChineseJson.Read("launcher", """{"Launcher":{"AutoStartServers":[{"NAME":"a","世界名称":"b"}]}}"""));
    Reject(() => ChineseJson.Write("ssc", """{"startinginventory":[{"NetId":8,"物品编号":1}]}"""));
});
Check("重名提示同时给出中文和原英文字段", () =>
{
    try { ChineseJson.Read("launcher", """{"launcher":{"监听端口":2081,"ListenPort":2082}}"""); }
    catch (JsonException error)
    {
        Require(error.Message.Contains("监听端口") && error.Message.Contains("listenPort") &&
            error.Message.Contains("$.launcher"), error.Message);
        return;
    }
    throw new InvalidDataException("重名未拒绝");
});

foreach (var key in new[] { "Creative", "JOURNEY", "旅途" })
{
    Check(key + " 对应引擎 Creative，保留同名种子", () =>
    {
        var json = JsonSerializer.Serialize(new { launcher = new { autoStartServers = new[] { new { Difficulty = key, Seed = key } } } });
        var saved = ChineseJson.Write("launcher", json);
        var world = JsonNode.Parse(ChineseJson.Read("launcher", saved))!["launcher"]!["autoStartServers"]![0]!;
        Require(JsonNode.Parse(saved)!["启动设置"]!["自动启动世界"]![0]!["难度"]!.GetValue<string>() == "旅途" &&
            world["difficulty"]!.GetValue<string>() == "creative" &&
            world["seed"]!.GetValue<string>() == key, saved);
    });
}

Console.WriteLine($"PASS {passed}, FAIL {failed}");
return failed == 0 ? 0 : 1;
