-- UTSL 1.4.6.2 / TShockAPI 6.2.1. 生存与苍穹共用模板，每个实例须独立复制。 仅在空库执行。
BEGIN IMMEDIATE;
CREATE TABLE [GroupList]
(
	[GroupName] VarChar(32)     NULL,
	[Parent]    VarChar(32)     NULL,
	[Commands]  Text            NULL,
	[ChatColor] Text            NULL,
	[Prefix]    Text            NULL,
	[Suffix]    Text            NULL,

	CONSTRAINT [PK_GroupList] PRIMARY KEY ([GroupName])
);
CREATE TABLE [ItemBansTable]
(
	[Name]          VarChar(50)     NULL,
	[AllowedGroups] Text            NULL,

	CONSTRAINT [PK_ItemBansTable] PRIMARY KEY ([Name])
);
CREATE TABLE [PlayerBans]
(
	[TicketNumber] INTEGER        NOT NULL PRIMARY KEY AUTOINCREMENT,
	[Identifier]   NVarChar(255)  NOT NULL,
	[Reason]       NVarChar(255)      NULL,
	[BanningUser]  NVarChar(255)      NULL,
	[Date]         BigInt         NOT NULL,
	[Expiration]   BigInt         NOT NULL
);
CREATE TABLE [ProjectileBans]
(
	[ProjectileID]  INTEGER NOT NULL,
	[AllowedGroups] Text        NULL
);
CREATE TABLE [Regions]
(
	[Id]         INTEGER        NOT NULL PRIMARY KEY AUTOINCREMENT,
	[X1]         INTEGER        NOT NULL,
	[Y1]         INTEGER        NOT NULL,
	[Width]      INTEGER        NOT NULL,
	[Height]     INTEGER        NOT NULL,
	[RegionName] VarChar(50)        NULL,
	[WorldID]    VarChar(50)        NULL,
	[UserIds]    NVarChar(255)      NULL,
	[Protected]  INTEGER        NOT NULL,
	[Groups]     NVarChar(255)      NULL,
	[Owner]      VarChar(50)        NULL,
	[Z]          INTEGER        NOT NULL
);
CREATE TABLE [RememberedPos]
(
	[Name]    VarChar(50)     NULL,
	[IP]      Text            NULL,
	[WorldID] Text            NULL,

	CONSTRAINT [PK_RememberedPos] PRIMARY KEY ([Name])
);
CREATE TABLE [Research]
(
	[TimeSacrificed] DateTime NOT NULL
);
CREATE TABLE [TileBansTable]
(
	[TileId]        INTEGER       NOT NULL,
	[AllowedGroups] NVarChar(255)     NULL,

	CONSTRAINT [PK_TileBansTable] PRIMARY KEY ([TileId])
);
CREATE TABLE [Users]
(
	[ID]           INTEGER       NOT NULL PRIMARY KEY AUTOINCREMENT,
	[Username]     VarChar(32)       NULL,
	[Password]     VarChar(128)      NULL,
	[UUID]         VarChar(128)      NULL,
	[Usergroup]    Text              NULL,
	[Registered]   Text              NULL,
	[LastAccessed] Text              NULL,
	[KnownIPs]     Text              NULL
);
CREATE TABLE [Warps]
(
	[Id]       INTEGER      NOT NULL PRIMARY KEY AUTOINCREMENT,
	[WarpName] VarChar(50)      NULL,
	[X]        INTEGER      NOT NULL,
	[Y]        INTEGER      NOT NULL,
	[WorldID]  VarChar(50)      NULL,
	[Private]  Text             NULL
);
CREATE TABLE [tsCharacter]
(
	[Account]              INTEGER       NOT NULL,
	[Health]               INTEGER       NOT NULL,
	[MaxHealth]            INTEGER       NOT NULL,
	[Mana]                 INTEGER       NOT NULL,
	[MaxMana]              INTEGER       NOT NULL,
	[Inventory]            NVarChar(255) NOT NULL,
	[extraSlot]            INTEGER           NULL,
	[spawnX]               INTEGER       NOT NULL,
	[spawnY]               INTEGER       NOT NULL,
	[skinVariant]          INTEGER           NULL,
	[hair]                 INTEGER           NULL,
	[hairDye]              INTEGER       NOT NULL,
	[hairColor]            INTEGER           NULL,
	[pantsColor]           INTEGER           NULL,
	[shirtColor]           INTEGER           NULL,
	[underShirtColor]      INTEGER           NULL,
	[shoeColor]            INTEGER           NULL,
	[hideVisuals]          INTEGER           NULL,
	[skinColor]            INTEGER           NULL,
	[eyeColor]             INTEGER           NULL,
	[questsCompleted]      INTEGER       NOT NULL,
	[usingBiomeTorches]    INTEGER       NOT NULL,
	[happyFunTorchTime]    INTEGER       NOT NULL,
	[unlockedBiomeTorches] INTEGER       NOT NULL,
	[currentLoadoutIndex]  INTEGER       NOT NULL,
	[ateArtisanBread]      INTEGER       NOT NULL,
	[usedAegisCrystal]     INTEGER       NOT NULL,
	[usedAegisFruit]       INTEGER       NOT NULL,
	[usedArcaneCrystal]    INTEGER       NOT NULL,
	[usedGalaxyPearl]      INTEGER       NOT NULL,
	[usedGummyWorm]        INTEGER       NOT NULL,
	[usedAmbrosia]         INTEGER       NOT NULL,
	[unlockedSuperCart]    INTEGER       NOT NULL,
	[enabledSuperCart]     INTEGER       NOT NULL,
	[deathsPVE]            INTEGER       NOT NULL,
	[deathsPVP]            INTEGER       NOT NULL,
	[voiceVariant]         INTEGER           NULL,
	[voicePitchOffset]     Real              NULL,
	[team]                 INTEGER       NOT NULL,

	CONSTRAINT [PK_tsCharacter] PRIMARY KEY ([Account])
);
CREATE TABLE [DimensionAccounts]
(
	[Origin] NVarChar(255)     NULL,
	[LiveId] INTEGER       NOT NULL,

	CONSTRAINT [PK_DimensionAccounts] PRIMARY KEY ([Origin])
);
CREATE TABLE PlayerRewardClaim (
  PlayerName VARCHAR(200) NOT NULL,
  PackType VARCHAR(32) NOT NULL,
  PackName VARCHAR(200) NOT NULL,
  ClaimedAt DATETIME NOT NULL,
  PRIMARY KEY(PlayerName,PackType,PackName)
);
INSERT INTO GroupList(GroupName,Parent,Commands,ChatColor,Prefix,Suffix) VALUES ('admin','newadmin','tshock.admin.ban,tshock.cfg.whitelist,tshock.npc.spawnboss,tshock.npc.spawnmob,tshock.admin.warp,tshock.world.time.set,tshock.tp.self,tshock.slap,tshock.kill,tshock.admin.viewlogs,tshock.admin.nokick,tshock.tp.others,tshock.accountinfo.details,tshock.admin.broadcast,tshock.tp.home,tshock.tp.allothers,tshock.tp.block,tshock.tp.npc,tshock.tp.pos,tshock.tp.silent,tshock.admin.userinfo,tshock.tp.spawn','255,255,255',NULL,NULL);
INSERT INTO GroupList(GroupName,Parent,Commands,ChatColor,Prefix,Suffix) VALUES ('default','guest','tshock.warp,tshock.whisper,tshock.tp.home,tshock.tp.spawn,tprequest.gettpr,tprequest.tpat,custom.use,tshock.world.modify,tshock.world.paint,tshock.npc.spawnpets,tshock.npc.summonboss,tshock.world.worldupgrades,tshock.tp.wormhole,tshock.tp.demonconch,tshock.tp.magicconch,tshock.tp.pylon,tshock.tp.tppotion,bag.use','255,255,255',NULL,NULL);
INSERT INTO GroupList(GroupName,Parent,Commands,ChatColor,Prefix,Suffix) VALUES ('guest','','tshock.partychat,tshock.thirdperson,tshock.canchat,tshock.synclocalarea,tshock.sendemoji','255,255,255',NULL,NULL);
INSERT INTO GroupList(GroupName,Parent,Commands,ChatColor,Prefix,Suffix) VALUES ('insecure-guest','','tshock.world.modify,tshock.account.register,tshock.account.login,tshock.partychat,tshock.thirdperson,tshock.canchat,tshock.synclocalarea,tshock.sendemoji,tshock.warp,tshock.npc.summonboss,tshock.npc.spawnpets,tshock.world.worldupgrades,tshock.npc.startinvasion,tshock.whisper,tshock.tp.wormhole,tshock.world.paint,tshock.tp.pylon,tshock.whisper,tshock.tp.wormhole,tshock.tp.tppotion,tshock.tp.magicconch,tshock.tp.demonconch,tshock.world.movenpc,tshock.world.worldupgrades,tshock.tp.rod,tshock.npc.hurttown,tshock.npc.startdd2,tshock.npc.spawnpets','255,255,255',NULL,NULL);
INSERT INTO GroupList(GroupName,Parent,Commands,ChatColor,Prefix,Suffix) VALUES ('newadmin','vip','tshock.admin.kick,tshock.world.editspawn,tshock.reservedslot,tshock.annoy,tshock.accountinfo.check,tshock.tp.getpos,tshock.admin.mute,tshock.tp.rod,tshock.admin.savessi,tshock.admin.seeplayerids,tshock.world.time.*','255,255,255',NULL,NULL);
INSERT INTO GroupList(GroupName,Parent,Commands,ChatColor,Prefix,Suffix) VALUES ('owner','trustedadmin','tshock.su,tshock.ignore.dropbanneditem,tshock.admin.antibuild,tshock.projectiles.usebanned,tshock.tiles.usebanned,tshock.admin.group,tshock.admin.itemban,tshock.admin.projectileban,tshock.admin.region,tshock.admin.tileban,tshock.npc.maxspawns,tshock.info,tshock.admin.tempgroup,tshock.npc.spawnrate,tshock.tp.override,tshock.cfg.createdumps','255,255,255',NULL,NULL);
INSERT INTO GroupList(GroupName,Parent,Commands,ChatColor,Prefix,Suffix) VALUES ('pigeonbotquery',NULL,'pgameapi.query,custom.rest.sync,pgameapi.moderate','255,255,255',NULL,NULL);
INSERT INTO GroupList(GroupName,Parent,Commands,ChatColor,Prefix,Suffix) VALUES ('trustedadmin','admin','tshock.cfg.maintenance,tshock.cfg.*,tshock.world.*,tshock.npc.butcher,tshock.item.spawn,tshock.item.give,tshock.heal,tshock.admin.noban,tshock.item.usebanned,tshock.ignore.sendtilesquare,tshock.buff.self,tshock.buff.others,tshock.clear,tshock.npc.clearanglerquests,tshock.godmode,tshock.godmode.other,tshock.ignore.damage,tshock.ignore.hp,tshock.ignore.removetile,tshock.ignore.liquid,tshock.ignore.mp,tshock.ignore.paint,tshock.ignore.placetile,tshock.ignore.projectile,tshock.ignore.itemstack,tshock.npc.invade,tshock.npc.startdd2,tshock.ssc.upload,tshock.ssc.upload.others,tshock.npc.spawnpets,tshock.journey.time.freeze,tshock.journey.time.set,tshock.journey.time.setspeed,tshock.journey.godmode,tshock.journey.wind.strength,tshock.journey.wind.freeze,tshock.journey.rain.strength,tshock.journey.rain.freeze,tshock.journey.placementrange,tshock.journey.setdifficulty,tshock.journey.biomespreadfreeze,tshock.journey.setspawnrate,tshock.journey.research','255,255,255',NULL,NULL);
INSERT INTO GroupList(GroupName,Parent,Commands,ChatColor,Prefix,Suffix) VALUES ('vip','default','tshock.reservedslot,tshock.npc.rename,tshock.npc.startinvasion,tshock.npc.summonboss,tshock.whisper,tshock.tp.wormhole','255,255,255',NULL,NULL);
COMMIT;
