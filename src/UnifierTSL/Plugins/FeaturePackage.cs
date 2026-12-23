using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace UnifierTSL.Packaging;

// Linked into the release tool and the manager. No plugin or constructor is
// executed here. The SHA of the complete DLL remains the selection identity.
internal sealed record FeaturePackage(string Owner, string CoreHash, int Offset, byte[]? Code)
{
    internal const string Resource = "UTSL.Feature.v1";
    private const int Capacity = 32768, Header = 40;

    internal static bool Retired(string name) =>
        name.EndsWith(".Live", StringComparison.OrdinalIgnoreCase) &&
        name[..^5].ToUpperInvariant() is "PGAMEAPI" or "CUSTOMPLAYER" or "PIGEONRPG" or "STATUSTEXTMANAGER" or "EDGESTITCH";

    internal static FeaturePackage? Read(byte[] image) {
        using var pe = new PEReader(new MemoryStream(image, false));
        var metadata = pe.GetMetadataReader();
        var owner = metadata.GetString(metadata.GetAssemblyDefinition().Name);
        var header = pe.PEHeaders.CorHeader!;
        var directory = header.ResourcesDirectory;
        int offset = -1;
        foreach (var handle in metadata.ManifestResources) {
            var item = metadata.GetManifestResource(handle);
            if (!metadata.StringComparer.Equals(item.Name, Resource)) continue;
            if (offset >= 0 || !item.Implementation.IsNil || header.StrongNameSignatureDirectory.Size != 0 ||
                pe.PEHeaders.PEHeader!.CertificateTableDirectory.Size != 0 ||
                !pe.PEHeaders.TryGetDirectoryOffset(directory, out var start) ||
                item.Offset > directory.Size - 4L || start < 0 || directory.Size > image.Length - start)
                throw new InvalidDataException("无效或不支持的插件功能资源。");
            var prefix = checked(start + (int)item.Offset);
            int length = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(prefix));
            offset = prefix + 4;
            if (length is not (Capacity + 1 or Capacity + 2) || length > directory.Size - item.Offset - 4 ||
                !image.AsSpan(offset + Capacity, length - Capacity).SequenceEqual(length == Capacity + 1 ? "\n"u8 : "\r\n"u8))
                throw new InvalidDataException("功能资源长度不符。");
        }
        if (offset < 0) return null;
        var code = Decode(image.AsSpan(offset, Capacity), owner);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(image.AsSpan(0, offset));
        hash.AppendData(Blank);
        hash.AppendData(image.AsSpan(offset + Capacity));
        return new(owner, Convert.ToHexString(hash.GetHashAndReset()), offset, code);
    }

    private static readonly byte[] Blank = Enumerable.Repeat((byte)'0', Capacity).ToArray();

    internal static byte[]? Embedded(Assembly owner) {
        using var stream = owner.GetManifestResourceStream(Resource);
        if (stream == null) return null;
        byte[] region = new byte[Capacity];
        stream.ReadExactly(region);
        return Decode(region, owner.GetName().Name!);
    }

    private static byte[]? Decode(ReadOnlySpan<byte> region, string owner) {
        if (region.SequenceEqual(Blank)) return null;
        int size = BinaryPrimitives.ReadInt32LittleEndian(region[4..]);
        if (!region[..4].SequenceEqual("UF01"u8) || size <= 0 || size > Capacity - Header ||
            region[(Header + size)..].ContainsAnyExcept((byte)0))
            throw new InvalidDataException("插件功能内容损坏。");
        byte[] code = region.Slice(Header, size).ToArray();
        if (!region[8..Header].SequenceEqual(SHA256.HashData(code)))
            throw new InvalidDataException("插件功能摘要不匹配。");
        using var pe = new PEReader(new MemoryStream(code, false));
        var metadata = pe.GetMetadataReader();
        if (metadata.GetString(metadata.GetAssemblyDefinition().Name) != owner + ".Feature" ||
            pe.PEHeaders.CorHeader!.EntryPointTokenOrRelativeVirtualAddress != 0 ||
            !pe.PEHeaders.CorHeader.Flags.HasFlag(CorFlags.ILOnly) ||
            !metadata.TypeDefinitions.Any(h => {
                var type = metadata.GetTypeDefinition(h);
                return metadata.StringComparer.Equals(type.Name, "Feature") &&
                       metadata.StringComparer.Equals(type.Namespace, "UtslFeatures");
            }))
            throw new InvalidDataException("功能与插件不匹配。");
        foreach (var h in metadata.AssemblyReferences) {
            string reference = metadata.GetString(metadata.GetAssemblyReference(h).Name);
            if (reference is not ("System.Runtime" or "System.Collections" or "System.Linq"))
                throw new InvalidDataException("功能不得引用其他插件或私有依赖：" + reference);
        }
        return code;
    }

    internal byte[] Pack(byte[] original, byte[] code) {
        if (code.Length is <= 0 or > Capacity - Header) throw new InvalidDataException("功能大小超出限制。");
        byte[] image = original.ToArray();
        var region = image.AsSpan(Offset, Capacity);
        region.Clear();
        "UF01"u8.CopyTo(region);
        BinaryPrimitives.WriteInt32LittleEndian(region[4..], code.Length);
        SHA256.HashData(code, region[8..Header]);
        code.CopyTo(region[Header..]);
        if (Read(image)?.CoreHash != CoreHash) throw new InvalidDataException("打包时核心发生变化。");
        return image;
    }
}
