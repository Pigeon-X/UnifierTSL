using Terraria.Localization;
using UnifierTSL.Surface.Adapter.Cli.Terminal;
using UnifierTSL.Surface.Hosting;
using UnifierTSL.PluginHost;

namespace UnifierTSL
{
    internal class Program
    {
        private static void Main(string[] args) {
            LauncherSurfaceConsole.Initialize(new TerminalLauncherSurfaceHost());
            Initializer.InitializeResolver();
            Initializer.PrepareTerrariaSavePath();
            UnifierApi.HandleCommandLinePreRun(args);
            UnifierApi.PrepareRuntime(args);
            ManagedWorldConsole.Start();
            Run();
        }

        private static void Run() {
            VersionHelper version = UnifierApi.VersionHelper;

            try {
                Console.Title = "UnifierTSLauncher";
            }
            catch {
                // 远程/无交互式控制台环境下不能设置标题，不影响服务端运行。
            }

            Console.WriteLine(@" ╔════════════════════════════════════════════════════════════════════════════════════╗");
            Console.WriteLine(@"╔═══════════════════════════════════════════════════════════════════════════════════╗╗║");
            Console.WriteLine(@"║   ██╗   ██╗███╗   ██╗██╗███████╗██╗███████╗██████╗     ████████╗███████╗██╗       ║║║");
            Console.WriteLine(@"║   ██║   ██║████╗  ██║██║██╔════╝██║██╔════╝██╔══██╗    ╚══██╔══╝██╔════╝██║       ║║║");
            Console.WriteLine(@"║   ██║   ██║██╔██╗ ██║██║█████╗  ██║█████╗  ██████╔╝       ██║   ███████╗██║       ║ ║");
            Console.WriteLine(@"║   ██║   ██║██║╚██╗██║██║██╔══╝  ██║██╔══╝  ██╔══██╗       ██║   ╚════██║██║       ║ ║");
            Console.WriteLine(@"║   ╚██████╔╝██║ ╚████║██║██║     ██║███████╗██║  ██║       ██║   ███████║███████╗  ║║║");
            Console.WriteLine(@"║    ╚═════╝ ╚═╝  ╚═══╝╚═╝╚═╝     ╚═╝╚══════╝╚═╝  ╚═╝       ╚═╝   ╚══════╝╚══════╝  ║║╝");
            Console.WriteLine(@"╚═══════════════════════════════════════════════════════════════════════════════════╝");

            Console.WriteLine();

            UnifierApi.Logger.Info(GetString(
@$"Unifier Terraria-Server-Launcher Running
Version Info:
  Terraria v{version.TerrariaVersion} & Protocol {Terraria.Main.curRelease}
  Unified-Server-Process v{version.USPVersion} & OTAPI v{version.OTAPIVersion}
  UnifierApi v{version.UnifierApiVersion} & PluginApi v{PluginOrchestrator.ApiVersion}
Current Process ID: {Environment.ProcessId}"));

            WorkRunner.RunSurfaceActivity("Init", GetString("Global initialization started..."), () => {
                Initializer.Initialize();
                UnifierApi.InitializeCore();
            });

            UnifierApi.CompleteLauncherInitialization();

            UnifiedServerCoordinator.Launch(UnifierApi.ListenPort, UnifierApi.ServerPassword);

            UnifierApi.UpdateTitle();

            string currentServers = "";
            if (UnifiedServerCoordinator.Servers.Length > 0) {
                currentServers = GetString("Current Servers: ") + "\r\n";
                foreach (Servers.ServerContext server in UnifiedServerCoordinator.Servers) {
                    currentServers += GetParticularString("{0} is server name, {1} is world file name", $"  {server.Name} Running on world: {server.worldDataProvider.WorldFileName}") + "\r\n";
                }
            }

            UnifiedServerCoordinator.Logger.Info(
                category: "Startup",
                message: GetString($"UnifierTSL started successfully!") + "\r\n" +
                         currentServers +
                         Language.GetTextValue("CLI.ListeningOnPort", UnifiedServerCoordinator.ListenPort) + "\r\n" +
                         (string.IsNullOrEmpty(UnifiedServerCoordinator.ServerPassword)
                         ? GetString($"Server is running without a password. Anyone can join.")
                         : GetParticularString("{0} is server password", $"Server is running with password: '{UnifiedServerCoordinator.ServerPassword}'")));

            UnifierApi.EventHub.Coordinator.Started.Invoke(default);
            PluginConsole.CaptureRunningFiles();
            PluginConsole.Ready = true;
            UnifierApi.EventHub.Chat.KeepReadingInput();
        }
    }
}
