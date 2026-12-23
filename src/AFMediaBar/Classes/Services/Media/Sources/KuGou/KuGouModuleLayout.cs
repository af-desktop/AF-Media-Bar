// 酷狗单模块（kugou.dll）x64 特征码静态解析器；纯 PE 字节分析，不读取磁盘或目标进程内存。
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.Reflection.PortableExecutable;

namespace AFMediaBar.Classes.Services.Media.Sources.KuGou;

/// <summary>从 kugou.dll 可执行段静态反解出的播放单例全局指针与双虚表 RVA。</summary>
internal readonly record struct KuGouModuleLayout(int RootRva, int PlayerVtableRva, int SongVtableRva)
{
    internal const int SongPointerOffset = 0x30;
    internal const int CaptionPointerOffset = 0xF8;
    internal const int DurationOffset = 0x118;
    internal const int PositionOffset = 0x120;
    internal const int MixSongIdOffset = 0x128;

    // 单例初始化中的 load / lock cmpxchg / store 三处 RIP 相对位移必须指向同一个可写全局指针。
    private static ReadOnlySpan<short> Singleton =>
    [
        0x48, 0x8B, 0x05, -1, -1, -1, -1, 0xBB, 0x01, 0x00, 0x00, 0x00, 0x48, 0x3B,
        0xC3, 0x77, -1, 0x33, 0xC0, 0xF0, 0x48, 0x0F, 0xB1, 0x1D, -1, -1, -1, -1,
        0x75, -1, 0x8D, 0x4B, 0x47, 0xE8, -1, -1, -1, -1, 0x48, 0x89, 0x44, 0x24,
        0x30, 0x48, 0x85, 0xC0, 0x74, 0x0D, 0x48, 0x8B, 0xC8, 0xE8, -1, -1, -1, -1,
        0x48, 0x8B, 0xD8, 0xEB, 0x02, 0x33, 0xDB, 0xE8, -1, -1, -1, -1, 0x48, 0x8B,
        0xD3, 0x48, 0x8B, 0xC8, 0xE8, -1, -1, -1, -1, 0x48, 0x89, 0x1D, -1, -1,
        -1, -1
    ];

    private static ReadOnlySpan<short> RootConstructor =>
    [
        0x48, 0x89, 0x5C, 0x24, 0x18, 0x48, 0x89, 0x4C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC,
        0x20, 0x48, 0x8B, 0xF9, 0x48, 0x8D, 0x15, -1, -1, -1, -1, 0xE8, -1, -1,
        -1, -1, 0x90, 0x48, 0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x07, 0x48,
        0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x47, 0x20, 0x33, 0xDB, 0x88, 0x5F,
        0x28, 0xB9, 0x60, 0x03, 0x00, 0x00, 0xE8, -1, -1, -1, -1, 0x48, 0x89, 0x44,
        0x24, 0x38, 0x48, 0x85, 0xC0, 0x74, 0x0A, 0x48, 0x8B, 0xC8, 0xE8, -1, -1, -1,
        -1, 0xEB, 0x03, 0x48, 0x8B, 0xC3, 0x48, 0x89, 0x47, 0x30
    ];

    private static ReadOnlySpan<short> SongVtableSetup =>
    [
        0x48, 0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x06,
        0x48, 0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x89, 0x46, 0x08
    ];

    /// <summary>静态解析 x64 PE 字节；非 x64、截断、无匹配或存在多候选歧义时返回 null。</summary>
    internal static KuGouModuleLayout? Resolve(byte[] image, CancellationToken cancellationToken = default)
    {
        if (image is null || image.Length == 0)
            return null;

        try
        {
            using var reader = new PEReader(new MemoryStream(image, writable: false));
            var headers = reader.PEHeaders;
            if (headers.CoffHeader.Machine != Machine.Amd64 || headers.PEHeader?.Magic != PEMagic.PE32Plus)
                return null;

            return Resolve(image, headers.SectionHeaders, cancellationToken);
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    private static KuGouModuleLayout? Resolve(
        ReadOnlySpan<byte> image,
        ImmutableArray<SectionHeader> sections,
        CancellationToken cancellationToken)
    {
        ReadOnlySpan<byte> start = [0x48, 0x8B, 0x05];
        KuGouModuleLayout? resolved = null;
        foreach (var section in sections)
        {
            if (!HasAnyFlag(section, SectionCharacteristics.MemExecute) ||
                section.PointerToRawData < 0 ||
                section.SizeOfRawData <= 0 ||
                section.PointerToRawData > image.Length - section.SizeOfRawData)
            {
                continue;
            }

            var code = image.Slice(section.PointerToRawData, section.SizeOfRawData);
            var scanned = 0;
            while (code.Length - scanned >= Singleton.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var match = code[scanned..].IndexOf(start);
                if (match < 0)
                    break;

                var offset = scanned + match;
                scanned = offset + 1;
                if (!Matches(code[offset..], Singleton))
                    continue;

                var layout = ResolveCandidate(image, sections, code[offset..], section.VirtualAddress + offset);
                if (layout is null)
                    continue;
                if (resolved is { } existing && existing != layout.Value)
                    return null;
                resolved = layout;
            }
        }

        return resolved;
    }

    private static KuGouModuleLayout? ResolveCandidate(
        ReadOnlySpan<byte> image,
        ImmutableArray<SectionHeader> sections,
        ReadOnlySpan<byte> singleton,
        int singletonRva)
    {
        var slot = ReadRipTarget(singleton, singletonRva, 3);
        if (slot is <= 0 or > int.MaxValue ||
            slot != ReadRipTarget(singleton, singletonRva, 24) ||
            slot != ReadRipTarget(singleton, singletonRva, 82) ||
            !sections.Any(section => HasAnyFlag(section, SectionCharacteristics.MemWrite) &&
                                     ContainsVirtualRange(section, slot, sizeof(long))))
        {
            return null;
        }

        var rootRva = ReadRipTarget(singleton, singletonRva, 52);
        var root = GetCode(image, sections, rootRva, RootConstructor.Length);
        if (!Matches(root, RootConstructor))
            return null;

        var songRva = ReadRipTarget(root, rootRva, 81);
        var playerVtable = ReadRipTarget(root, rootRva, 34);
        if (playerVtable is <= 0 or > int.MaxValue || !IsVtable(sections, playerVtable))
            return null;

        var songVtable = FindSongVtable(image, sections, songRva);
        return songVtable is { } song && playerVtable != song
            ? new((int)slot, (int)playerVtable, song)
            : null;
    }

    private static int? FindSongVtable(ReadOnlySpan<byte> image, ImmutableArray<SectionHeader> sections, long constructorRva)
    {
        // 不同构建的曲目构造序言寄存器保存长度可能变化，但双虚表写入固定位于入口前 80 字节内。
        const int ConstructorPrefixBytes = 80;
        var code = GetCode(image, sections, constructorRva, ConstructorPrefixBytes);
        int? resolved = null;
        for (var offset = 0; offset + SongVtableSetup.Length <= code.Length; offset++)
        {
            if (!Matches(code[offset..], SongVtableSetup))
                continue;
            var primary = ReadRipTarget(code, constructorRva, offset + 3);
            var secondary = ReadRipTarget(code, constructorRva, offset + 13);
            if (primary is <= 0 or > int.MaxValue ||
                primary == secondary ||
                !IsVtable(sections, primary) ||
                !IsVtable(sections, secondary))
            {
                continue;
            }
            if (resolved is { } previous && previous != primary)
                return null;
            resolved = (int)primary;
        }

        return resolved;
    }

    private static ReadOnlySpan<byte> GetCode(
        ReadOnlySpan<byte> image,
        ImmutableArray<SectionHeader> sections,
        long rva,
        int length)
    {
        foreach (var section in sections)
        {
            var relative = rva - section.VirtualAddress;
            if (!HasAnyFlag(section, SectionCharacteristics.MemExecute) ||
                relative < 0 ||
                relative + length > section.SizeOfRawData)
            {
                continue;
            }

            var offset = section.PointerToRawData + relative;
            if (offset >= 0 && offset + length <= image.Length)
                return image.Slice((int)offset, length);
        }

        return [];
    }

    private static bool IsVtable(ImmutableArray<SectionHeader> sections, long rva) =>
        sections.Any(section => HasAnyFlag(section, SectionCharacteristics.MemRead) &&
                                !HasAnyFlag(section, SectionCharacteristics.MemWrite | SectionCharacteristics.MemExecute) &&
                                ContainsVirtualRange(section, rva, sizeof(long)));

    private static bool HasAnyFlag(SectionHeader section, SectionCharacteristics flags) =>
        (section.SectionCharacteristics & flags) != 0;

    private static bool ContainsVirtualRange(SectionHeader section, long rva, int length) =>
        rva >= section.VirtualAddress && rva + length <= (long)section.VirtualAddress + section.VirtualSize;

    private static long ReadRipTarget(ReadOnlySpan<byte> code, long codeRva, int offset) =>
        codeRva + offset + sizeof(int) + BinaryPrimitives.ReadInt32LittleEndian(code[offset..]);

    private static bool Matches(ReadOnlySpan<byte> code, ReadOnlySpan<short> pattern)
    {
        if (code.Length < pattern.Length)
            return false;
        for (var index = 0; index < pattern.Length; index++)
        {
            if (pattern[index] >= 0 && code[index] != pattern[index])
                return false;
        }

        return true;
    }
}
