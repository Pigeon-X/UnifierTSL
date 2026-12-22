using System.Reflection;
using UnifierTSL;
using System.Runtime.CompilerServices;
using TShockAPI;
using TShockAPI.Commanding;
using UnifierTSL.Commanding;
using UnifierTSL.Servers;

Terraria.Program.SavePath=AppContext.BaseDirectory;
var surface=new FixtureConsole();
typeof(UnifierApi).Assembly.GetType("UnifierTSL.Surface.Hosting.LauncherSurfaceConsole")!
    .GetMethod("Initialize",BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)!.Invoke(null,[surface]);
Initializer.Initialize();
// CI/重定向输出无控制台句柄；仅测试中固定终端高度，避免发行版SampleServer构造读取WindowHeight失败。
using var terminalHeight=new MonoMod.RuntimeDetour.Hook(typeof(Console).GetProperty(nameof(Console.WindowHeight))!.GetMethod!,
    (Func<Func<int>,int>)(_=>50));
using var terminalWidth=new MonoMod.RuntimeDetour.Hook(typeof(Console).GetProperty(nameof(Console.WindowWidth))!.GetMethod!,
    (Func<Func<int>,int>)(_=>100));
using var terminalLeft=new MonoMod.RuntimeDetour.Hook(typeof(Console).GetProperty(nameof(Console.WindowLeft))!.GetMethod!,
    (Func<Func<int>,int>)(_=>0));
using var terminalTop=new MonoMod.RuntimeDetour.Hook(typeof(Console).GetProperty(nameof(Console.WindowTop))!.GetMethod!,
    (Func<Func<int>,int>)(_=>0));
typeof(UnifierApi).GetField("<EventHub>k__BackingField",BindingFlags.Static|BindingFlags.NonPublic)!.SetValue(null,new EventHub());
TShockAPI.TShock.Config=new TShockAPI.Configuration.TShockConfig(new FixtureRegistrar(),"test-config");
var controller=typeof(TShock).Assembly.GetType("TShockAPI.Commanding.V2.WarpCommand",true)!;
var server=(ServerContext)RuntimeHelpers.GetUninitializedObject(typeof(ServerContext));var user=new TSPlayer(0);TShock.Players[0]=user;
var context=new CommandInvocationContext {
    Root=null,Action=null,RawUserArguments=[],RawUserArgumentTokens=[],UserArguments=[],UserArgumentTokens=[],RecognizedFlags=[],
    Request=new CommandExecutionRequest{
        RawInput="warp add 市场",InvokedRoot="warp",RawArgumentTokens=[],
        ExecutionContext=new TSExecutionContext(new CommandExecutor(server,0),false,new CommandInvocationTarget("player"))
    }
};
foreach(var method in new[]{"Add","Delete","Hide","Send","List","ExecuteDefault"}){
    var guards=controller.GetMethod(method)!.GetCustomAttributes<PreBindGuardAttribute>().ToArray();
    if(method is "List" or "ExecuteDefault"){
        if(guards.Any(g=>g is RequirePermissionPreBindAttribute or SkipWithoutPermissionPreBindAttribute))throw new Exception(method);
        Console.WriteLine("PASS "+method+" unrestricted within tshock.warp");
        continue;
    }
    foreach(var permission in new[]{"",Permissions.managewarp,Permissions.tpothers,"*"}){
        user.Group=new Group("test",null,"255,255,255",Permissions.warp+(permission==""?"":","+permission));
        bool allowed=permission=="*"||permission==(method=="Send"?Permissions.tpothers:Permissions.managewarp);
        CommandAttributeText.Register(guards.First(),controller);
        var result=guards.First().Evaluate(context);
        if(result.Decision!=(allowed?CommandGuardDecision.Continue:CommandGuardDecision.Fail))throw new Exception(method+" "+permission+" "+result.Decision);
        Console.WriteLine($"PASS {method} +{permission} {result.Decision}");
    }
}
