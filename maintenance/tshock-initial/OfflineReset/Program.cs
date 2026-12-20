using Microsoft.Data.Sqlite;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

// Builds new files only. The operator owns downtime, backups, promotion and rollback.
try {
    Run(args);
    return 0;
}
catch (Exception ex) {
    Console.Error.WriteLine(ex is InvalidDataException ? ex.Message : ex.GetType().Name);
    return 1;
}

static void Run(string[] args) {
    if (args is ["build", var directory]) {
        foreach (var role in new[] { "city", "live" }) {
            string file = Path.Combine(directory, "tshock-" + role);
            using (File.Open(file + ".sqlite", FileMode.CreateNew)) { }
            using var db = Open(file + ".sqlite", true);
            Exec(db, File.ReadAllText(file + ".sql"));
            CheckTemplate(db, role == "city");
            Console.WriteLine($"PASS {role} template");
        }
        return;
    }
    if (args.Length != 4 || args[0] is not ("stage" or "verify"))
        throw new ArgumentException("build <templates> | stage|verify <templates> <offline-backup> <candidate-root>");
    bool stage = args[0] == "stage";
    string[] folders = ["0.PigeonGame", "1.PigeonLive", "2.PigeonRPG"];
    string Config(string root, string folder) => Path.Combine(root, folder, "config", "TShockAPI");
    string cityFile = Path.Combine(Config(args[2], folders[0]), "tshock.sqlite");
    if (stage && Directory.Exists(args[3])) throw new IOException("Candidate directory must be new.");
    foreach (string folder in folders) {
        bool city = folder == folders[0];
        string src = Config(args[2], folder), dest = Config(args[3], folder);
        string template = Path.Combine(args[1], city ? "tshock-city.sqlite" : "tshock-live.sqlite");
        string oldFile = Path.Combine(src, "tshock.sqlite"), target = Path.Combine(dest, "tshock.sqlite");
        var settings = Read(Path.Combine(src, "sscconfig.json"));
        Require(settings["Enabled"]!.GetValue<bool>() == !city, "SSC role");
        int health = settings["StartingHealth"]!.GetValue<int>(), mana = settings["StartingMana"]!.GetValue<int>();
        var slots = settings["StartingInventory"]!.AsArray().Select(entry => {
            var item = entry!.AsObject();
            int id = item["netID"]!.GetValue<int>(), count = item["stack"]!.GetValue<int>();
            int prefix = item["prefix"]!.GetValue<byte>(), favorite = item["favorited"]!.GetValue<bool>() ? 1 : 0;
            return FormattableString.Invariant($"{id},{count},{prefix},{favorite}");
        }).ToArray();
        Require(health > 0 && mana >= 0 && slots.Length <= 350, "SSC defaults");
        string inventory = string.Join("~", slots.Concat(Enumerable.Repeat("0,0,0,0", 350 - slots.Length)));
        foreach (var file in new[] { oldFile, template, cityFile, target })
            foreach (var suffix in new[] { "-journal", "-wal", "-shm" })
                Require(!File.Exists(file + suffix), "Offline SQLite snapshot required");
        if (stage) {
            Directory.CreateDirectory(dest);
            File.Copy(template, target);
        }
        using var conn = Open(target, stage);
        if (stage) CheckTemplate(conn, city);
        Attach(conn, oldFile, "prior");
        Attach(conn, template, "seed");
        if (!city) Attach(conn, cityFile, "hub");
        Equal(conn, "main", "seed", "GroupList");
        Equal(conn, "main", "seed", "Warps");
        Equal(conn, "prior", "seed", "GroupList");
        Equal(conn, "prior", "seed", "Warps");
        string[] keep = ["Users", "Regions", "PlayerBans", "ProjectileBans", "TileBansTable", "ItemBansTable",
            .. (city ? new[] { "VerifiedLoginDevices", "pigeon_city_account_epoch" } : new[] { "DimensionAccounts" })];
        Require(Scalar(conn, "PRAGMA prior.integrity_check") == "ok", "Source integrity");
        Require(Scalar(conn, """
            SELECT count(*) FROM (
              SELECT type,name FROM prior.sqlite_master WHERE name NOT LIKE 'sqlite_%'
              EXCEPT SELECT type,name FROM seed.sqlite_master WHERE name NOT LIKE 'sqlite_%')
            """) == "0", "Unknown objects in source");
        if (stage) {
            Exec(conn, "BEGIN IMMEDIATE");
            foreach (var table in keep) {
                Require(Columns(conn, "prior", table) == Columns(conn, "main", table), "Layout " + table);
                Exec(conn, $"INSERT INTO main.[{table}] SELECT * FROM prior.[{table}]");
            }
            // Never reuse old account or region IDs, even when the highest row has been deleted.
            Exec(conn, """
                DELETE FROM main.sqlite_sequence;
                INSERT INTO main.sqlite_sequence SELECT name,seq FROM prior.sqlite_sequence;
                """);
            // Mirror CharacterManager.SeedInitialData. Leave appearance fields NULL for first login.
            using var seed = conn.CreateCommand();
            seed.CommandText = """
                INSERT INTO main.tsCharacter (Account, Health, MaxHealth, Mana, MaxMana, Inventory, spawnX, spawnY,
                  hairDye, questsCompleted, usingBiomeTorches, happyFunTorchTime, unlockedBiomeTorches,
                  currentLoadoutIndex, ateArtisanBread, usedAegisCrystal, usedAegisFruit, usedArcaneCrystal,
                  usedGalaxyPearl, usedGummyWorm, usedAmbrosia, unlockedSuperCart, enabledSuperCart, deathsPVE, deathsPVP, team)
                SELECT ID,$hp,$hp,$mp,$mp,$inv,-1,-1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0 FROM main.Users
                """;
            seed.Parameters.AddWithValue("$hp", health);
            seed.Parameters.AddWithValue("$mp", mana);
            seed.Parameters.AddWithValue("$inv", inventory);
            seed.ExecuteNonQuery();
            Exec(conn, "COMMIT");
        }
        foreach (var table in keep.Append("sqlite_sequence")) Equal(conn, "main", "prior", table);
        Require(Scalar(conn, "PRAGMA main.integrity_check") == "ok", "Integrity");
        Require(Scalar(conn, "SELECT count(*) FROM main.RememberedPos") == "0" &&
            Scalar(conn, "SELECT count(*) FROM main.Research") == "0", "Previous progress");
        Require(Scalar(conn, "SELECT count(*) FROM main.Users WHERE ID<=0 OR Usergroup IS NULL OR (Usergroup!='superadmin' AND Usergroup NOT IN (SELECT GroupName FROM main.GroupList))") == "0", "Account group");
        if (city) {
            Require(Scalar(conn, "SELECT count(*) FROM main.pigeon_city_account_epoch WHERE slot=1 AND length(epoch)=32") == "1", "City epoch");
            Require(Scalar(conn, "SELECT count(*) FROM main.VerifiedLoginDevices d LEFT JOIN main.Users u ON d.AccountId=u.ID WHERE u.ID IS NULL") == "0", "Login device owner");
        } else {
            Require(Scalar(conn, """
                SELECT count(*) FROM main.DimensionAccounts d
                  LEFT JOIN main.Users u ON u.ID=d.LiveId
                  LEFT JOIN hub.Users h ON h.Username=u.Username AND d.Origin=(SELECT epoch FROM hub.pigeon_city_account_epoch WHERE slot=1)||'/'||h.ID
                WHERE h.ID IS NULL OR u.ID IS NULL
                """) == "0", "Unresolved city mapping");
            Require(Scalar(conn, "SELECT count(*) FROM main.Users") == Scalar(conn, "SELECT count(*) FROM main.DimensionAccounts") &&
                Scalar(conn, "SELECT count(*) FROM main.Users") == Scalar(conn, "SELECT count(distinct LiveId) FROM main.DimensionAccounts"), "Unique mapping");
            Require(Scalar(conn, "SELECT count(*) FROM main.PlayerRewardClaim") == "0", "Sponsor claims");
            ResetClaims(src, dest, stage, folder == "2.PigeonRPG");
        }
        VerifyStarter(conn, inventory, health, mana);
        Console.WriteLine($"PASS {folder} users={Scalar(conn, "SELECT count(*) FROM main.Users")} regions={Scalar(conn, "SELECT count(*) FROM main.Regions")} inventory=350");
    }
}

static void Require(bool ok, string reason) { if (!ok) throw new InvalidDataException(reason); }
static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();
static SqliteConnection Open(string name, bool writable) {
    var conn = new SqliteConnection(new SqliteConnectionStringBuilder {
        // URI mode also applies to ATTACH, including the read-only source databases.
        DataSource = new Uri(Path.GetFullPath(name)).AbsoluteUri, Pooling = false,
        Mode = writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly
    }.ToString());
    conn.Open();
    return conn;
}
static void Attach(SqliteConnection db, string file, string alias) {
    using var c = db.CreateCommand();
    c.CommandText = $"ATTACH DATABASE $path AS {alias}";
    c.Parameters.AddWithValue("$path", new Uri(Path.GetFullPath(file)).AbsoluteUri + "?mode=ro");
    c.ExecuteNonQuery();
}
static void Exec(SqliteConnection db, string sql) {
    using var c = db.CreateCommand();
    c.CommandText = sql;
    c.ExecuteNonQuery();
}
static string Scalar(SqliteConnection db, string sql) {
    using var c = db.CreateCommand();
    c.CommandText = sql;
    return c.ExecuteScalar()?.ToString() ?? throw new InvalidDataException("Missing result");
}
static string Columns(SqliteConnection db, string alias, string table) =>
    Scalar(db, $"SELECT group_concat(name,'|') FROM pragma_table_info('{table}','{alias}')");
static void Equal(SqliteConnection db, string a, string b, string table) {
    string left = $"SELECT * FROM {a}.[{table}]", right = $"SELECT * FROM {b}.[{table}]";
    Require(Scalar(db, $"SELECT count(*) FROM ({left})") == Scalar(db, $"SELECT count(*) FROM ({right})") &&
        Scalar(db, $"SELECT count(*) FROM ({left} EXCEPT {right})") == "0" &&
        Scalar(db, $"SELECT count(*) FROM ({right} EXCEPT {left})") == "0", "Table mismatch " + table);
}
static void CheckTemplate(SqliteConnection db, bool city) {
    Require(Scalar(db, "PRAGMA integrity_check") == "ok", "Template integrity");
    foreach (string table in new[] { "Users","tsCharacter","Regions","PlayerBans","Research","RememberedPos",
        "ProjectileBans","ItemBansTable","TileBansTable", city ? "VerifiedLoginDevices" : "DimensionAccounts",
        city ? "pigeon_city_account_epoch" : "PlayerRewardClaim" })
        Require(Scalar(db, $"SELECT count(*) FROM [{table}]") == "0", "Nonempty template " + table);
    Require(Scalar(db, "SELECT count(*) FROM Warps") == (city ? "1" : "0"), "Warp count");
    Require(Scalar(db, "SELECT count(*) FROM GroupList") == "9" &&
        Scalar(db, "SELECT count(*) FROM GroupList WHERE coalesce(Parent,'')<>'' AND Parent NOT IN (SELECT GroupName FROM GroupList)") == "0", "Group structure");
    string service = city ? "pigeon-bot-rest" : "pigeonbotquery";
    string commands = city ? "data.rest.qq.findaccount,data.rest.qq.verifybind,data.rest.qq.changepassword,pgameapi.query,custom.rest.staff,pgameapi.moderate"
        : "pgameapi.query,custom.rest.sync,pgameapi.moderate";
    Require(Scalar(db, $"SELECT Commands FROM GroupList WHERE GroupName='{service}' AND coalesce(Parent,'')=''") == commands, "Bot role");
    var player = Scalar(db, "SELECT Commands FROM GroupList WHERE GroupName='default' AND Parent='guest'").Split(',');
    Require(player.Contains("bag.use") == !city && player.Contains("tshock.world.modify") == !city &&
        player.Contains("tshock.warp") && !player.Contains("bag.admin") && !player.Contains("*"), "Player role");
}
static void VerifyStarter(SqliteConnection db, string inventory, int hp, int mp) {
    int users = int.Parse(Scalar(db, "SELECT count(*) FROM main.Users"));
    Require(Scalar(db, "SELECT count(*) FROM main.tsCharacter") == users.ToString(), "SSC count");
    using var c = db.CreateCommand();
    c.CommandText = "SELECT t.* FROM main.tsCharacter t INNER JOIN main.Users u ON u.ID=t.Account";
    using var reader = c.ExecuteReader();
    int seen = 0;
    while (reader.Read()) {
        seen++;
        Require(reader.FieldCount == 39, "SSC schema");
        for (int i = 0; i < reader.FieldCount; i++) {
            string field = reader.GetName(i);
            bool valid = field switch {
                "Account" => reader.GetInt32(i) > 0,
                "Inventory" => reader.GetString(i) == inventory,
                "Health" or "MaxHealth" => reader.GetInt32(i) == hp,
                "Mana" or "MaxMana" => reader.GetInt32(i) == mp,
                "spawnX" or "spawnY" => reader.GetInt32(i) == -1,
                "extraSlot" or "skinVariant" or "hair" or "hairColor" or "pantsColor" or "shirtColor"
                  or "underShirtColor" or "shoeColor" or "hideVisuals" or "skinColor" or "eyeColor"
                  or "voiceVariant" or "voicePitchOffset" => reader.IsDBNull(i),
                _ => reader.GetInt32(i) == 0
            };
            Require(valid, "Starter mismatch " + field);
        }
    }
    Require(seen == users, "SSC ownership");
}
static void ResetClaims(string src, string dest, bool stage, bool rpg) {
    const string file = "ProgressBag.zh-CN.json";
    var expected = Read(Path.Combine(src, file));
    var bags = expected["礼包"]!.AsArray();
    Require(bags.Count == 80, "Unexpected pack count");
    if (rpg) {
        const int ultrabrightHelmet = 4008, miningHelmet = 88;
        var starter = bags.Single(b => b!["礼包名称"]!.GetValue<string>() == "新手礼包")!;
        var helmet = starter["礼包奖励"]!.AsArray().Single(a =>
            a!["netID"]!.GetValue<int>() is ultrabrightHelmet or miningHelmet)!;
        Require(helmet["stack"]!.GetValue<int>() == 1, "Starter helmet stack");
        helmet["netID"] = miningHelmet;
    }
    int removed = 0;
    foreach (var bag in bags) {
        removed += bag!["已领取玩家"]!.AsArray().Count;
        bag["已领取玩家"] = new JsonArray();
    }
    string path = Path.Combine(dest, file);
    if (stage) File.WriteAllText(path, expected.ToJsonString(new JsonSerializerOptions {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }));
    Require(JsonNode.DeepEquals(expected, Read(path)), "Reward definition changed");
    Console.WriteLine($"PASS progress packs={bags.Count} previous claims={removed} now=0");
}
