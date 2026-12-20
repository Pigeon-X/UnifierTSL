using Microsoft.Xna.Framework;

namespace TShockAPI;

// 固定长度的本机管道载荷。没有名字、账号、世界位置、队伍、权限、任务、经济或角色文件。
internal static class SscImage
{
    internal const int Size = 3584; // 84 字节头 + 350 * (int, int, byte, byte)
    private const int Version = 1;

    internal static void Clear(PlayerData data)
    {
        Array.Clear(data.inventory);
        if (data.hideVisuals != null) Array.Clear(data.hideVisuals);
    }

    internal static void Encode(byte[] buffer, PlayerData data, byte difficulty, byte hideMisc)
    {
        if (buffer.Length != Size || data.inventory.Length != 350 || data.hideVisuals?.Length != 10)
            throw new InvalidDataException();
        using var stream = new MemoryStream(buffer, true);
        using var w = new BinaryWriter(stream);
        w.Write(Version);
        w.Write(data.health);
        w.Write(data.maxHealth);
        w.Write(data.mana);
        w.Write(data.maxMana);
        w.Write(data.skinVariant ?? throw new InvalidDataException());
        w.Write(data.hair ?? throw new InvalidDataException());
        w.Write(data.voiceVariant ?? throw new InvalidDataException());
        w.Write(data.voicePitchOffset ?? throw new InvalidDataException());
        w.Write(data.hairDye);
        w.Write(difficulty);
        w.Write(hideMisc);
        w.Write(checked((byte)data.currentLoadoutIndex));
        void ColorValue(Color? c) => w.Write(c?.PackedValue ?? throw new InvalidDataException());
        ColorValue(data.hairColor);
        ColorValue(data.skinColor);
        ColorValue(data.eyeColor);
        ColorValue(data.shirtColor);
        ColorValue(data.underShirtColor);
        ColorValue(data.pantsColor);
        ColorValue(data.shoeColor);
        int flags = 0;
        void Flag(int bit, int value) {
            if (value is not (0 or 1)) throw new InvalidDataException();
            flags |= value << bit;
        }
        Flag(0, data.extraSlot ?? 0);
        Flag(1, data.usingBiomeTorches);
        Flag(2, data.happyFunTorchTime);
        Flag(3, data.unlockedBiomeTorches);
        Flag(4, data.ateArtisanBread);
        Flag(5, data.usedAegisCrystal);
        Flag(6, data.usedAegisFruit);
        Flag(7, data.usedArcaneCrystal);
        Flag(8, data.usedGalaxyPearl);
        Flag(9, data.usedGummyWorm);
        Flag(10, data.usedAmbrosia);
        Flag(11, data.unlockedSuperCart);
        Flag(12, data.enabledSuperCart);
        w.Write(flags);
        foreach (bool hidden in data.hideVisuals) w.Write(hidden);
        w.Write((ushort)350);
        foreach (var item in data.inventory) {
            w.Write(item.NetId);
            // Terraria 空槽在不同初始化路径下可能记录为 0 或 1。
            w.Write(item.NetId == 0 && item.Stack == 1 ? 0 : item.Stack);
            w.Write(item.PrefixId);
            w.Write(item.Favorited);
        }
        if (stream.Position != Size) throw new InvalidDataException();
    }

    internal static void Decode(byte[] buffer, PlayerData data, byte difficulty, out byte hideMisc)
    {
        if (buffer.Length != Size || data.inventory.Length != 350) throw new InvalidDataException();
        using var r = new BinaryReader(new MemoryStream(buffer, false));
        if (r.ReadInt32() != Version) throw new InvalidDataException();
        data.health = r.ReadInt32();
        data.maxHealth = r.ReadInt32();
        data.mana = r.ReadInt32();
        data.maxMana = r.ReadInt32();
        data.skinVariant = r.ReadInt32();
        data.hair = r.ReadInt32();
        data.voiceVariant = r.ReadInt32();
        data.voicePitchOffset = r.ReadSingle();
        data.hairDye = r.ReadByte();
        if (r.ReadByte() != difficulty || difficulty > 3) throw new InvalidDataException();
        hideMisc = r.ReadByte();
        data.currentLoadoutIndex = r.ReadByte();
        if (data.health is <= 0 or > short.MaxValue || data.maxHealth is <= 0 or > short.MaxValue ||
            data.mana is < 0 or > short.MaxValue || data.maxMana is <= 0 or > short.MaxValue ||
            data.skinVariant is < 0 or > 255 || data.hair is < 0 or > 255 || data.voiceVariant is < 0 or > 255 ||
            !float.IsFinite(data.voicePitchOffset.Value) || data.currentLoadoutIndex > 2)
            throw new InvalidDataException();
        Color ColorValue() => new() { PackedValue = r.ReadUInt32() };
        data.hairColor = ColorValue();
        data.skinColor = ColorValue();
        data.eyeColor = ColorValue();
        data.shirtColor = ColorValue();
        data.underShirtColor = ColorValue();
        data.pantsColor = ColorValue();
        data.shoeColor = ColorValue();
        int flags = r.ReadInt32();
        if ((uint)flags >= 8192) throw new InvalidDataException();
        int Flag(int bit) => (flags >> bit) & 1;
        data.extraSlot = Flag(0);
        data.usingBiomeTorches = Flag(1);
        data.happyFunTorchTime = Flag(2);
        data.unlockedBiomeTorches = Flag(3);
        data.ateArtisanBread = Flag(4);
        data.usedAegisCrystal = Flag(5);
        data.usedAegisFruit = Flag(6);
        data.usedArcaneCrystal = Flag(7);
        data.usedGalaxyPearl = Flag(8);
        data.usedGummyWorm = Flag(9);
        data.usedAmbrosia = Flag(10);
        data.unlockedSuperCart = Flag(11);
        data.enabledSuperCart = Flag(12);
        bool ReadBool() => r.ReadByte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException() };
        data.hideVisuals = new bool[10];
        for (int i = 0; i < 10; i++) data.hideVisuals[i] = ReadBool();
        if (r.ReadUInt16() != 350) throw new InvalidDataException();
        for (int i = 0; i < data.inventory.Length; i++) {
            int id = r.ReadInt32(), count = r.ReadInt32();
            byte prefix = r.ReadByte();
            bool favorite = ReadBool();
            if (id < 0 || id >= Terraria.ID.ItemID.Count || count is < 0 or > short.MaxValue ||
                prefix >= Terraria.ID.PrefixID.Count || id > 0 && count == 0 || id == 0 && (count != 0 || prefix != 0 || favorite))
                throw new InvalidDataException();
            data.inventory[i] = new NetItem(id, count, prefix, favorite);
        }
    }
}
