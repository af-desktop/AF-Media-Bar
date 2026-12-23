// 验证酷狗单模块（kugou.dll）x64 特征码 PE 解析、歧义与段属性拒绝、标题解码及时间范围校验；不访问真实进程或磁盘。
using System.Buffers.Binary;
using System.Text;
using AFMediaBar.Classes.Services.Media.Sources.KuGou;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AFMediaBar.Layout.Tests;

[TestClass]
public sealed class KuGouModuleTimelineTests
{
    private const int PeOffset = 0x80;
    private const int OptionalHeaderSize = 0xF0;
    private const int TextRaw = 0x200;
    private const int TextRva = 0x1000;
    private const int RootConstructorOffset = 0x120;
    private const int SongConstructorOffset = 0x260;
    private const int SingletonOffset = 0x420;
    private const int PlayerVtableRva = 0x2030;
    private const int SongVtableRva = 0x2060;

    private static readonly byte[] Singleton = Convert.FromHexString(
        "488B0500000000BB01000000483BC3770033C0F0480FB11D0000000075008D4B47E80000000048894424304885C0740D" +
        "488BC8E800000000488BD8EB0233DBE800000000488BD3488BC8E80000000048891D00000000");

    private static readonly byte[] PlayerConstructor = Convert.FromHexString(
        "48895C241848894C2408574883EC20488BF9488D1500000000E80000000090488D0500000000488907488D0500000000" +
        "4889472033DB885F28B960030000E80000000048894424384885C0740A488BC8E800000000EB03488BC348894730");

    private static readonly byte[] SongVtableSetup = Convert.FromHexString(
        "488D0500000000488906488D050000000048894608");

    [DataTestMethod]
    [DataRow(0x3020, 31)]
    [DataRow(0x3180, 45)]
    public void ResolvesRootAndBothVtablesWithDifferentSongConstructorPrologues(int rootRva, int songVtablesOffset)
    {
        var image = CreateImage(songVtablesOffset);
        WriteSingleton(image, SingletonOffset, rootRva);

        Assert.AreEqual(
            new KuGouModuleLayout(rootRva, PlayerVtableRva, SongVtableRva),
            KuGouModuleLayout.Resolve(image));
    }

    [TestMethod]
    public void RejectsMismatchedSingletonLoadCmpxchgAndStoreTargets()
    {
        var storeMismatch = CreateImage();
        WriteSingleton(storeMismatch, SingletonOffset, 0x3020);
        WriteRelativeAddress(storeMismatch, SingletonOffset + 82, 0x3030);
        Assert.IsNull(KuGouModuleLayout.Resolve(storeMismatch));

        var cmpxchgMismatch = CreateImage();
        WriteSingleton(cmpxchgMismatch, SingletonOffset, 0x3020);
        WriteRelativeAddress(cmpxchgMismatch, SingletonOffset + 24, 0x3030);
        Assert.IsNull(KuGouModuleLayout.Resolve(cmpxchgMismatch));
    }

    [TestMethod]
    public void RejectsAmbiguousMultipleRootsOrSongVtableCandidates()
    {
        var twoRoots = CreateImage();
        WriteSingleton(twoRoots, SingletonOffset, 0x3020);
        WriteSingleton(twoRoots, SingletonOffset + 0x100, 0x3040);
        Assert.IsNull(KuGouModuleLayout.Resolve(twoRoots), "命中两个不同全局指针时必须失败关闭。");

        var twoSongVtables = CreateImage(songVtablesOffset: 10);
        WriteSingleton(twoSongVtables, SingletonOffset, 0x3020);
        var secondSetup = SongConstructorOffset + 40;
        SongVtableSetup.CopyTo(twoSongVtables, TextRaw + secondSetup);
        WriteRelativeAddress(twoSongVtables, secondSetup + 3, SongVtableRva + 0x10);
        WriteRelativeAddress(twoSongVtables, secondSetup + 13, SongVtableRva + 0x40);
        Assert.IsNull(KuGouModuleLayout.Resolve(twoSongVtables), "曲目构造内存在多个不同主虚表候选时必须失败关闭。");
    }

    [TestMethod]
    public void IgnoresSingletonsThatDoNotConstructExpectedSongObject()
    {
        var image = CreateImage();
        WriteSingleton(image, SingletonOffset, 0x3020);
        WriteRelativeAddress(image, RootConstructorOffset + 81, TextRva + 0x640);

        Assert.IsNull(KuGouModuleLayout.Resolve(image));
    }

    [TestMethod]
    public void RejectsVtableLocatedInWritableSection()
    {
        var writableSongVtable = CreateImage();
        WriteSingleton(writableSongVtable, SingletonOffset, 0x3020);
        WriteRelativeAddress(writableSongVtable, SongConstructorOffset + 34, 0x3040);
        Assert.IsNull(KuGouModuleLayout.Resolve(writableSongVtable));

        var writablePlayerVtable = CreateImage();
        WriteSingleton(writablePlayerVtable, SingletonOffset, 0x3020);
        WriteRelativeAddress(writablePlayerVtable, RootConstructorOffset + 34, 0x3040);
        Assert.IsNull(KuGouModuleLayout.Resolve(writablePlayerVtable));
    }

    [TestMethod]
    public void RejectsX86TruncatedAndEmptyImages()
    {
        var x86 = CreateImage();
        WriteSingleton(x86, SingletonOffset, 0x3020);
        BinaryPrimitives.WriteUInt16LittleEndian(x86.AsSpan(PeOffset + 4), 0x014C);

        Assert.IsNull(KuGouModuleLayout.Resolve(x86));
        Assert.IsNull(KuGouModuleLayout.Resolve(x86[..0x90]));
        Assert.IsNull(KuGouModuleLayout.Resolve([]));
    }

    [TestMethod]
    public void DecodesUtf16CaptionAndMatchesTrackAgainstSmtc()
    {
        var caption = Encoding.Unicode.GetBytes("赵雷 - 成都\0unused");
        Assert.AreEqual("赵雷 - 成都", KuGouModuleTimelineReader.DecodeCaption(caption));
        Assert.IsNull(KuGouModuleTimelineReader.DecodeCaption(caption.AsSpan(0, 8)));

        Assert.IsTrue(KuGouModuleTimelineReader.MatchesTrack("赵雷 - 成都", "成都", "赵雷"));
        Assert.IsTrue(KuGouModuleTimelineReader.MatchesTrack("TSAR、SaMZIng、PonyCat - QUAKE.flac", "QUAKE", "TSAR, SaMZIng, PonyCat"));
        Assert.IsTrue(KuGouModuleTimelineReader.MatchesTrack("TSAR、SaMZIng - QUAKE - 酷狗音乐", "QUAKE", "TSAR"));
        Assert.IsFalse(KuGouModuleTimelineReader.MatchesTrack("赵雷 - 成都", "理想", "赵雷"));
        Assert.IsFalse(KuGouModuleTimelineReader.MatchesTrack("其他歌手 - 成都", "成都", "赵雷"));
    }

    [TestMethod]
    public void ConvertsMillisecondsAndTicksAndClampsEndOfTrack()
    {
        var sample = KuGouModuleTimelineReader.CreateSample(328_000, 738_980_000L, 40_118_502u);
        Assert.IsNotNull(sample);
        Assert.AreEqual(TimeSpan.FromMilliseconds(73_898), sample.Value.Position);
        Assert.AreEqual(TimeSpan.FromSeconds(328), sample.Value.Duration);
        Assert.AreEqual(40_118_502u, sample.Value.MixSongId);

        var endOfTrack = KuGouModuleTimelineReader.CreateSample(1_000, 10_100_000L, 0u);
        Assert.IsNotNull(endOfTrack);
        Assert.AreEqual(endOfTrack.Value.Duration, endOfTrack.Value.Position);
        Assert.IsNull(endOfTrack.Value.MixSongId);
    }

    [DataTestMethod]
    [DataRow(0, 0L)]
    [DataRow(-1000, 0L)]
    [DataRow(86_400_001, 0L)]
    [DataRow(1_000, -1L)]
    [DataRow(1_000, 30_000_001L)]
    public void RejectsOutOfRangeDurationOrPosition(int durationMilliseconds, long positionTicks)
    {
        Assert.IsNull(KuGouModuleTimelineReader.CreateSample(durationMilliseconds, positionTicks, 0u));
    }

    private static byte[] CreateImage(int songVtablesOffset = 31)
    {
        var image = new byte[0xE00];
        "MZ"u8.CopyTo(image);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x3C), PeOffset);
        "PE\0\0"u8.CopyTo(image.AsSpan(PeOffset));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(PeOffset + 4), 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(PeOffset + 6), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(PeOffset + 20), OptionalHeaderSize);
        var optional = PeOffset + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(optional), 0x020B);
        var table = optional + OptionalHeaderSize;
        WriteSection(image, table, ".text", TextRva, TextRaw, 0x800, 0x60000020);
        WriteSection(image, table + 40, ".rdata", 0x2000, 0xA00, 0x200, 0x40000040);
        WriteSection(image, table + 80, ".data", 0x3000, 0xC00, 0x200, 0xC0000040);

        PlayerConstructor.CopyTo(image, TextRaw + RootConstructorOffset);
        var songVtables = SongConstructorOffset + songVtablesOffset;
        SongVtableSetup.CopyTo(image, TextRaw + songVtables);
        WriteRelativeAddress(image, RootConstructorOffset + 34, PlayerVtableRva);
        WriteRelativeAddress(image, RootConstructorOffset + 81, TextRva + SongConstructorOffset);
        WriteRelativeAddress(image, songVtables + 3, SongVtableRva);
        WriteRelativeAddress(image, songVtables + 13, SongVtableRva + 0x30);
        return image;
    }

    private static void WriteSingleton(byte[] image, int offset, int rootRva)
    {
        Singleton.CopyTo(image, TextRaw + offset);
        WriteRelativeAddress(image, offset + 3, rootRva);
        WriteRelativeAddress(image, offset + 24, rootRva);
        WriteRelativeAddress(image, offset + 52, TextRva + RootConstructorOffset);
        WriteRelativeAddress(image, offset + 82, rootRva);
    }

    private static void WriteSection(byte[] image, int offset, string name, int rva, int raw, int size, uint characteristics)
    {
        Encoding.ASCII.GetBytes(name).CopyTo(image, offset);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(offset + 8), size);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(offset + 12), rva);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(offset + 16), size);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(offset + 20), raw);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset + 36), characteristics);
    }

    private static void WriteRelativeAddress(byte[] image, int codeOffset, int targetRva) =>
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(TextRaw + codeOffset),
            targetRva - (TextRva + codeOffset + sizeof(int)));
}
