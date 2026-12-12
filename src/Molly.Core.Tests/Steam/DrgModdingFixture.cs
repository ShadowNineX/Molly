using System.Buffers.Binary;
using System.Text;

namespace Molly.Core.Tests.Steam;

// Tiny, non-runnable PE fixture. Virtual and file addresses intentionally differ.
internal static class DrgModdingFixture
{
    internal const int Text = 0x200;
    internal const int DefaultSite = 112;
    internal const int Decision = 29;
    internal const int FirstSection = 0x188;
    private const int TextRva = 0x1000;

    internal static byte[] Build(int site = DefaultSite, byte layout = 0xD8, bool duplicate = false)
    {
        int length = (site + 40 + 0xFFF) & ~0xFFF;
        int data = Text + length;
        int dataRva = TextRva + length + 0x1000;
        var image = new byte[data + 0x200];
        void Word(int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(at), value);
        void Number(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(at), value);

        "MZ"u8.CopyTo(image);
        Number(0x3c, 0x80);
        "PE\0\0"u8.CopyTo(image.AsSpan(0x80));
        Word(0x84, 0x8664);
        Word(0x86, 2);
        Word(0x94, 0xF0);
        Word(0x96, 0x22);
        Word(0x98, 0x20B);
        Number(0xB8, 0x1000);
        Number(0xBC, 0x200);
        Number(0xD0, dataRva + 0x1000);
        Number(0xD4, Text);
        Number(0x104, 16);

        void Section(int at, string name, int size, int address, int raw, int flags)
        {
            Encoding.ASCII.GetBytes(name).CopyTo(image, at);
            Number(at + 8, size);
            Number(at + 12, address);
            Number(at + 16, size);
            Number(at + 20, raw);
            Number(at + 36, flags);
        }

        Section(FirstSection, ".text", length, TextRva, Text, 0x60000020);
        Section(FirstSection + 40, ".rdata", 0x200, dataRva, data, 0x40000040);
        Encoding.Unicode.GetBytes("disablemodding\0").CopyTo(image, data + 36);

        void Place(int index)
        {
            int p = Text + index;
            byte[] pattern =
            [
                0x4C, 0x8B, 0xB4, 0x24, layout, 1, 0, 0, 0x0F, 0x84, 0, 0, 0, 0,
                0xE8, 0, 0, 0, 0, 0x48, 0x8B, 0xC8, 0x48, 0x8D, 0x15, 0, 0, 0, 0,
                0xE8, 0, 0, 0, 0, 0x88, 0x47, 0x48, 0x84, 0xC0, 0x74
            ];
            pattern.CopyTo(image, p);
            Number(p + 15, 12 - (index + 19));
            Number(p + 25, dataRva + 36 - (TextRva + index + Decision));
            Number(p + 30, 44 - (index + 34));
        }

        Place(site);
        if (duplicate) Place(52);
        return image;
    }

    internal static byte[] Disabled(byte[] image, int site = DefaultSite)
    {
        var copy = (byte[])image.Clone();
        new byte[] { 0xB8, 1, 0, 0, 0 }.CopyTo(copy, Text + site + Decision);
        return copy;
    }
}
