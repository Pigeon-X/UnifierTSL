namespace UnifierTSL.Events.Handlers;

/// <summary>Terraria 329 lengths include the ID, not the two-byte transport length.</summary>
internal static class ProjectileFrame
{
    public static bool IsSync(ReadOnlySpan<byte> frame) {
        const int fixedBytes = 24;
        if (frame.Length < fixedBytes) return false;
        byte flags = frame[23];
        int size = fixedBytes;
        if ((flags & 4) != 0) {
            if (frame.Length == fixedBytes) return false;
            size++; // extra flags
            if ((frame[24] & 1) != 0) size += 4; // ai[2]
        }
        if ((flags & 1) != 0) size += 4; // ai[0]
        if ((flags & 2) != 0) size += 4; // ai[1]
        if ((flags & 8) != 0) size += 2; // banner
        if ((flags & 16) != 0) size += 2; // damage
        if ((flags & 32) != 0) size += 4; // knockback
        if ((flags & 64) != 0) size += 2; // original damage
        return frame.Length == size;
    }
}