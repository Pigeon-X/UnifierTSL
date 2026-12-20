using UnifierTSL.Commanding;

namespace TShockAPI.Commanding.V2
{
    [CommandController("savessc", Summary = nameof(ControllerSummary))]
    internal static class SaveSscCommand
    {
        private static string ControllerSummary => GetString("Saves all server-side characters.");
        private static string ExecuteSummary => GetString("Saves all currently tracked server-side characters.");

        [CommandAction(Summary = nameof(ExecuteSummary))]
        [IgnoreTrailingArguments]
        [TShockCommand(nameof(Permissions.savessc))]
        public static CommandOutcome Execute([FromAmbientContext] TSExecutionContext context) {
            var scopedServer = context.Executor.SourceServer;

            var (saved, skipped, failed) = TSPlayer.SaveCharacters(scopedServer);
            string summary = $"SSC 已保存 {saved} 个角色，跳过 {skipped} 个，失败 {failed} 个。";
            return failed == 0 ? CommandOutcome.Success(summary) : CommandOutcome.Error(summary);
        }
    }

    [CommandController("overridessc", Summary = nameof(ControllerSummary))]
    [Aliases("ossc")]
    internal static class OverrideSscCommand
    {
        private static string MatchedPlayerInvalidPlayerMessage(params object?[] args) => GetString("No players matched \"{0}\".", args);

        private static string ControllerSummary => GetString("Overrides server-side character data from a player's current local state.");
        private static string ExecuteSummary => GetString("Overrides one player's server-side character data.");

        [CommandAction(Summary = nameof(ExecuteSummary))]
        [TShockCommand(nameof(Permissions.savessc))]
        public static CommandOutcome Execute(
            [TSPlayerRef(nameof(MatchedPlayerInvalidPlayerMessage), ConsumptionMode = TSPlayerConsumptionMode.GreedyPhrase)] TSPlayer matchedPlayer) {
            var server = matchedPlayer.GetCurrentServer();
            if (server is null || !server.Main.ServerSideCharacter) {
                return CommandOutcome.Error(GetString("Server-side characters is disabled."));
            }

            // 此旧命令面向登录失败的玩家。未核验账号时无权覆盖，已登录也不属于此命令的适用范围。
            return CommandOutcome.Error("无法确认可覆盖的单人角色，未写入任何角色数据。");
        }

        [MismatchHandler]
        public static CommandOutcome HandleMismatch() {
            return CommandOutcome.Error(GetString("Correct usage: {0}overridessc|{0}ossc <player name>", Commands.Specifier));
        }
    }

    [CommandController("uploadssc", Summary = nameof(ControllerSummary))]
    internal static class UploadSscCommand
    {
        private static string ExecuteOtherDenialMessage => GetString("You do not have permission to upload another player's character join-state server-side-character data.");
        private static string TargetPlayerInvalidPlayerMessage(params object?[] args) => GetString("No player was found matching '{0}'.", args);

        private static string ControllerSummary => GetString("Uploads player join-state local data into server-side character storage.");
        private static string ExecuteSelfSummary => GetString("Uploads your own join-state SSC data.");
        private static string ExecuteOtherSummary => GetString("Uploads another player's join-state SSC data.");

        [CommandAction(Summary = nameof(ExecuteSelfSummary))]
        [RequireUserArgumentCount(0)]
        [TShockCommand(nameof(Permissions.uploaddata))]
        public static CommandOutcome ExecuteSelf([FromAmbientContext] TSExecutionContext context) {
            return UploadJoinStateData(context.Player);
        }

        [CommandAction(Summary = nameof(ExecuteOtherSummary))]
        [RequireUserArgumentCount(1)]
        [RequirePermissionPreBind(nameof(Permissions.uploadothersdata),
            nameof(ExecuteOtherDenialMessage))]
        [TShockCommand(nameof(Permissions.uploaddata))]
        public static CommandOutcome ExecuteOther(
            [TSPlayerRef(nameof(TargetPlayerInvalidPlayerMessage))] TSPlayer targetPlayer) {
            return UploadJoinStateData(targetPlayer);
        }

        private static CommandOutcome UploadJoinStateData(TSPlayer? targetPlayer) {
            if (targetPlayer is null or TSServerPlayer or TSRestPlayer) {
                return CommandOutcome.ErrorBuilder(GetString("The targeted user cannot have their data uploaded, because they are not a player."))
                    .AddError(GetString("Usage: /uploadssc [playername]."))
                    .Build();
            }

            if (!targetPlayer.IsLoggedIn) {
                return CommandOutcome.Error(GetString("The target player has not logged in yet."));
            }

            if (!targetPlayer.TryUploadJoin(out var error)) return CommandOutcome.Error(error);
            var builder = CommandOutcome.SuccessBuilder(GetString("The player's character data was successfully uploaded from their initial connection."));
            builder.AddPlayerSuccess(
                targetPlayer,
                GetString("Your local character data, from your initial connection, has been uploaded to the server."),
                phase: CommandOutcomeAttachmentPhase.BeforePrimaryReceipts);
            return builder.Build();
        }

        [MismatchHandler]
        public static CommandOutcome HandleMismatch() {
            return CommandOutcome.Error(GetString("Usage: /uploadssc [playername]."));
        }
    }

    [CommandController("sync", Summary = nameof(ControllerSummary))]
    internal static class SyncLocalAreaCommand
    {
        private static string ControllerSummary => GetString("Resyncs the local world area around the current player.");
        private static string ExecuteSummary => GetString("Resends nearby tiles to the executing player.");

        [CommandAction(Summary = nameof(ExecuteSummary))]
        [IgnoreTrailingArguments]
        [TShockCommand(nameof(Permissions.synclocalarea), PlayerScope = true)]
        public static CommandOutcome Execute(
            [FromAmbientContext] TSExecutionContext context) {
            var player = context.Player!;
            player.SendTileSquareCentered(player.TileX, player.TileY, 32);
            return CommandOutcome.Warning(GetString("Sync'd!"));
        }
    }
}
