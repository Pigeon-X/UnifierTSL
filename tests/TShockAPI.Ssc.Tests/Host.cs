global using static TShockAPI.Text;
using TShockAPI.DB;
using Microsoft.Xna.Framework;
using System.Net.Sockets;
using UnifierTSL.Servers;

// 只模拟宿主、选角和恢复动作。会话、权限分流、物品序列化与 SQLite 读写链接生产源码。
namespace UnifierTSL.Servers
{
    public sealed class ServerContext
    {
        public ServerContext Main => this;
        public ServerContext NetMessage => this;
        public ServerContext Log => this;
        public bool ServerSideCharacter = true, IsRunning = true;
        public int Sent;
        public Terraria.Item[] item = new Terraria.Item[401];
        public void SendData(int type, int index) => Sent++;
        public int Errors;
        public void Error(string error) => Errors++;
    }
}

namespace Terraria
{
    public class Item
    {
        public int type, stack, playerIndexTheItemIsReservedFor;
        public byte prefix;
        public bool favorited, active;
        public Action? Clear;
        public void TurnToAir(ServerContext server) => Clear?.Invoke();
        public Item Clone() => new();
    }
}

namespace Terraria.ID
{
    public static class ItemID { public static readonly int Count = 6000; }
    public static class PrefixID { public static readonly int Count = 100; }
}

namespace Microsoft.Xna.Framework
{
    public struct Color
    {
        public uint PackedValue;
        public static implicit operator Color(int value) => new() { PackedValue = (uint)value };
    }
}

namespace TShockAPI.DB
{
    public record UserAccount(int ID, string Name, string Group = "default");
}

namespace TShockAPI.Configuration
{
    public sealed class SscSettings
    {
        public int StartingHealth = 100, StartingMana = 20;
        public List<NetItem> StartingInventory = [new(7)];
        public bool WarnPlayersAboutBypassPermission;
    }
}

namespace TShockAPI
{
    internal static class Text { public static string GetString(string s) => s; }
    internal static class Utils
    {
        public static Color? DecodeColor(int? v) => v.HasValue ? (Color)v.Value : null;
        public static int? EncodeColor(Color? v) => (int?)v?.PackedValue;
        public static bool[]? DecodeBoolArray(int? v) => v == null ? null : [v != 0];
        public static int? EncodeBoolArray(bool[]? v) => v == null ? null : v[0] ? 1 : 0;
    }

    internal static class TShock
    {
        public static readonly TSPlayer?[] Players = new TSPlayer[200];
        public static CharacterManager CharacterDB = null!;
        public static class Groups
        {
            public static readonly SuperAdminGroup Admin = new();
            public static Group GetGroupByName(string name) => name == "superadmin" ? Admin : Group.DefaultGroup;
        }
        public static class UserAccounts
        {
            public static bool Revoked;
            public static bool IsCurrentSuperAdmin(int id, string name) => id > 0 && name == "合成甲" && !Revoked;
        }
        public static readonly ServerContext Log = new();
        public static class ServerSideCharacterConfig { public static readonly Configuration.SscSettings Settings = new(); }
    }
    internal static class DimensionTransfer
    {
        public static bool PersonalCandidate, Live, Enabled;
        public static object? SessionEpoch = new();
        public static TransferConfig? Active;
        public static TSPlayer? LocalPlayer(Socket socket) =>
            TShock.Players.FirstOrDefault(p => p != null && ReferenceEquals(p.Socket, socket));
        public static SscVisit? Arrival(TSPlayer player) => player.Visit;
        public static bool CurrentPersonalPolicy(TSPlayer player) => player.Policy;
        public static string CityGroup(int cityId, string name) => "superadmin";
        public static void RenewAfterCancellation(SscVisit v) {
            if (!v.Relinquished && v.Player?.Identity is { } id && id.Session == v.Route.Identity.Session)
                v.Player.Identity = id with { Session = Guid.NewGuid() };
        }
        public static bool SourceMatches(TSPlayer p, SscVisit v) => p.Policy && p.Identity != null && Active!.Outgoing(p.Identity) == v.Route.Identity;
        public static bool TargetMatches(TSPlayer p, SscVisit v) => p.Policy && ReferenceEquals(v, p.Visit) &&
            p.TravelRevision == v.Revision && v.Route.Name == p.Name && !TShock.UserAccounts.Revoked;
        public static void Complete(TSPlayer player) => player.Completed++;
        public static IDisposable Install(TransferConfig config) => throw new NotSupportedException();
        public static bool CanObserveCityJoin(TSPlayer p) =>
            PersonalCandidate && Enabled && !Live && p.LocalCity && p.ConnectionAlive;
    }
    public sealed class SuperAdminGroup() : Group(true);
    internal static class Permissions { public const string ignorestackhackdetection = "stack", usebanneditem = "ban"; public const string bypassssc = "tshock.ignore.ssc"; }
    internal enum PacketTypes { PlayerSlot = 5, WorldInfo = 7, ChestOpen = 33 }
    internal enum ConnectionState { RequestingWorldData = 3, Complete = 10 }
    public class Group(bool bypass)
    {
        public static readonly Group DefaultGroup = new(false);
        public bool Bypass = bypass;
    }

    public partial class TSPlayer
    {
        internal Socket? Socket;
        internal SscVisit? Visit;
        internal TransferIdentity? Identity;
        public bool Dead, Active = true, Policy = true, LoginFailsBySsi, IsDisabledForStackDetection, IsDisabledForBannedWearable;
        public bool IsBeingDisabled() => IsDisabledForSSC || IsDisabledForStackDetection || IsDisabledForBannedWearable || IsDisabledPendingTrashRemoval;
        internal readonly List<(int Packet, int Who, int Slot, int Flag)> Replies = [];
        internal Action? AfterReply;
        internal void SendData(PacketTypes type, string text, int number, float slot = 0, float flag = 0)
        {
            Replies.Add(((int)type, number, (int)slot, (int)flag));
            AfterReply?.Invoke();
        }
        public int TravelRevision, ActiveChest = -1, Completed, Synced;
        public Terraria.Item ItemInHand = new();
        public Action? Post;
        public int Index, State = 10, Restores, Disconnects, Logouts, Warnings;
        public bool IsDisabledPendingTrashRemoval, IsDisabledForSSC, IsLoggedIn, FailRestore, FinishedHandshake;
        public bool? PermissionOverride;
        public bool ConnectionAlive = true, RealPlayer = true, LocalCity;
        public string Name = "合成甲";
        public UserAccount Account = null!;
        public PlayerData PlayerData = new(false), DataWhenJoined = new(false);
        public ServerContext World = new();
        public Avatar TPlayer = new();
        private Group group = Group.DefaultGroup;
        private Group? temporary;
        public Group Group { get => temporary ?? group; set => group = value; }
        public void SetTemporaryGroup(Group? g) => temporary = g;
        public void CancelTimedCommands() { }
        public bool HasPermission(string permission) =>
            permission == "tshock.ignore.ssc" && (PermissionOverride ?? Group.Bypass);
        public ServerContext GetCurrentServer() => World;
        public void Disconnect(string reason) => Disconnects++;
        public void SendWarningMessage(string text) => Warnings++;
    }

    public class Avatar
    {
        public NetItem[] Items = Enumerable.Range(1, NetItem.MaxInventory).Select(i => new NetItem(i, 3, 2, true)).ToArray();
        public byte difficulty, hideMisc;
        public int statLife = 100, chest = -1;
        public bool active = true, dead, ghost;
        public Terraria.Item[] inventory, armor = [], dye = [], miscEquips = [], miscDyes = [];
        public Terraria.Item trashItem = new();
        public sealed class Bank { public Terraria.Item[] item = []; }
        public Bank bank = new(), bank2 = new(), bank3 = new(), bank4 = new();
        public (Terraria.Item[] Armor, Terraria.Item[] Dye)[] Loadouts = [];
        public Avatar() => inventory = Enumerable.Range(0, NetItem.MaxInventory)
            .Select(i => new Terraria.Item { Clear = () => Items[i] = default }).ToArray();
        public int skinVariant = 1, hair = 3, hairDye, hairColor, pantsColor, shirtColor, shoeColor, underShirtColor;
        public int skinColor, eyeColor, voiceVariant, team, SpawnX, SpawnY, anglerQuestsFinished, CurrentLoadoutIndex = 2;
        public float voicePitchOffset;
        public bool[] hideVisibleAccessory = [true, false, true, false, false, false, false, false, false, false];
        public bool UsingBiomeTorches, happyFunTorchTime, unlockedBiomeTorches, ateArtisanBread, usedAegisCrystal;
        public bool usedAegisFruit, usedArcaneCrystal, usedGalaxyPearl, usedGummyWorm, usedAmbrosia, unlockedSuperCart, enabledSuperCart;
    }

    public class PlayerData
    {
        public bool exists;
        public NetItem[] inventory = new NetItem[NetItem.MaxInventory];
        public int health = 100, maxHealth = 100, mana = 20, maxMana = 20, spawnX, spawnY;
        public int? extraSlot, skinVariant, hair, voiceVariant;
        public Color? hairColor, pantsColor, shirtColor, underShirtColor, shoeColor, skinColor, eyeColor;
        public byte hairDye;
        public int questsCompleted, usingBiomeTorches, happyFunTorchTime, unlockedBiomeTorches, currentLoadoutIndex;
        public int ateArtisanBread, usedAegisCrystal, usedAegisFruit, usedArcaneCrystal, usedGalaxyPearl, usedGummyWorm;
        public int usedAmbrosia, unlockedSuperCart, enabledSuperCart, deathsPVE, deathsPVP, team;
        public bool[]? hideVisuals;
        public float? voicePitchOffset;
        public PlayerData(bool starter) { if (starter) inventory[0] = new(7); }
        public int Copies;
        public void CopyCharacter(TSPlayer p)
        {
            Copies++;
            inventory = [..p.TPlayer.Items];
            currentLoadoutIndex = p.TPlayer.CurrentLoadoutIndex;
            var a = p.TPlayer;
            hairColor = a.hairColor;
            pantsColor = a.pantsColor;
            shirtColor = a.shirtColor;
            underShirtColor = a.underShirtColor;
            shoeColor = a.shoeColor;
            skinColor = a.skinColor;
            eyeColor = a.eyeColor;
            hideVisuals = [..a.hideVisibleAccessory];
            hair = a.hair;
            hairDye = (byte)a.hairDye;
            skinVariant = a.skinVariant;
            voiceVariant = a.voiceVariant;
            voicePitchOffset = a.voicePitchOffset;
            usedAmbrosia = a.usedAmbrosia ? 1 : 0;
            maxHealth = 400;
            maxMana = 200;
        }
        public bool ApplyPersonal(TSPlayer p)
        {
            if (p.FailRestore || !p.AwaitingPersonal || !p.UsesPersonalCharacter) return false;
            p.TPlayer.Items = [..inventory];
            p.TPlayer.hair = hair!.Value;
            p.TPlayer.CurrentLoadoutIndex = currentLoadoutIndex;
            p.TPlayer.usedAmbrosia = usedAmbrosia == 1;
            return true;
        }
        public void SyncPersonal(TSPlayer p) => p.Synced++;
        public bool TryRestoreCharacter(TSPlayer p, bool transfer)
        {
            p.Restores++;
            if (!p.CanRestoreSsc || p.FailRestore) return false;
            p.TPlayer.Items = [..inventory];
            return true;
        }
    }
}

namespace TShockAPI.Hooks
{
    internal static class PlayerHooks { public static void OnPlayerPostLogin(TSPlayer p) => p.Post?.Invoke(); public static void OnPlayerLogout(TSPlayer p) => p.Logouts++; }
}
