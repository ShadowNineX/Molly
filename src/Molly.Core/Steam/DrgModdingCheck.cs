using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;
using AdaskoTheBeAsT.YaraX.Contracts;
using AdaskoTheBeAsT.YaraX.Interop;

namespace Molly.Core.Steam;

internal readonly record struct DrgModdingCheck(long Offset, bool Patched)
{
    internal static ReadOnlySpan<byte> Disabled => [0xB8, 1, 0, 0, 0];
    private static readonly byte[] Option = Encoding.Unicode.GetBytes("disablemodding\0");
    private const int Decision = 29;
    private const int PatternSize = 40;

    // Both DRG stack layouts from MintFixed, followed by the option lookup and result.
    // The final alternative also recognizes a game already patched by Molly.
    private const string Rule = """
        rule DRG_BuiltInModManager
        {
            strings:
                $check = {
                    4C 8B B4 24 ( 48 | D8 ) 01 00 00 0F 84 [4]
                    E8 [4] 48 8B C8 48 8D 15 [4]
                    ( E8 ?? ?? ?? ?? | B8 01 00 00 00 )
                    88 47 ?? 84 C0 74
                }
            condition:
                #check == 1
        }
        """;

    private static readonly Lazy<YaraXRules> Rules = new(() => YaraXRules.Compile(Rule));
    private static readonly YaraXScanOptions Options = new()
    {
        FastScan = false,
        MaxMatchesPerPattern = 2,
        IncludePatterns = true,
        IncludeMetadata = false,
        IncludeTags = false
    };

    internal static DrgModdingCheck? Find(FileStream file)
    {
        file.Position = 0;
        try
        {
            using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
            var headers = pe.PEHeaders;
            if (headers.CoffHeader.Machine != Machine.Amd64 || headers.IsDll || headers.CorHeader is not null ||
                headers.PEHeader is not { Magic: PEMagic.PE32Plus, CertificateTableDirectory.Size: 0 } image)
                return null;

            var code = headers.SectionHeaders.Where(s => s.Name == ".text").ToArray();
            var data = headers.SectionHeaders.Where(s => s.Name == ".rdata").ToArray();
            if (code is not [var text] || data is not [var literals] ||
                !ValidSection(text, image, file.Length, executable: true) ||
                !ValidSection(literals, image, file.Length, executable: false) ||
                text.VirtualAddress + (long)text.VirtualSize > literals.VirtualAddress ||
                text.PointerToRawData + (long)text.SizeOfRawData > literals.PointerToRawData)
                return null;

            using var scanner = Rules.Value.CreateScanner();
            var result = scanner.ScanFile(file.Name, Options);
            if (result.Matches is not [{ Patterns: [{ Matches: [{ Offset: var start, Length: PatternSize }] }] }])
                return null;

            return ValidateReferences(file, start, text, literals);
        }
        catch (BadImageFormatException)
        {
            return null;
        }
        catch (Exception exception) when (exception is YaraXException or DllNotFoundException or
            EntryPointNotFoundException or TypeInitializationException)
        {
            throw new InvalidOperationException("Molly could not run its built-in YARA-X scanner. Check the app installation.", exception);
        }
    }

    private static bool ValidSection(SectionHeader section, PEHeader image, long fileLength, bool executable)
    {
        var flags = section.SectionCharacteristics;
        return flags.HasFlag(SectionCharacteristics.MemExecute) == executable &&
            !flags.HasFlag(SectionCharacteristics.MemWrite) && flags.HasFlag(SectionCharacteristics.MemRead) &&
            section.PointerToRawData >= image.SizeOfHeaders && section.SizeOfRawData > 0 &&
            (long)section.PointerToRawData + section.SizeOfRawData <= fileLength &&
            section.VirtualAddress >= image.SizeOfHeaders && section.VirtualSize > 0 &&
            (long)section.VirtualAddress + section.VirtualSize <= image.SizeOfImage;
    }

    private static DrgModdingCheck? ValidateReferences(FileStream file, long start, SectionHeader text, SectionHeader literals)
    {
        long offset = start - text.PointerToRawData;
        int codeSize = Math.Min(text.SizeOfRawData, text.VirtualSize);
        if (offset < 0 || offset + PatternSize > codeSize) return null;

        Span<byte> instructions = stackalloc byte[PatternSize];
        file.Position = start;
        file.ReadExactly(instructions);
        bool patched = instructions[Decision..].StartsWith(Disabled);
        long rva = text.VirtualAddress + offset;
        bool InsideCode(long target) => target >= text.VirtualAddress && target - text.VirtualAddress < codeSize;
        if (!InsideCode(Reference(instructions, rva, 19)) ||
            !patched && !InsideCode(Reference(instructions, rva, Decision + Disabled.Length))) return null;

        // A byte match alone cannot identify which command-line option the game is testing.
        long target = Reference(instructions, rva, Decision) - literals.VirtualAddress;
        if (target < 0 || target + Option.Length > Math.Min(literals.SizeOfRawData, literals.VirtualSize)) return null;
        Span<byte> name = stackalloc byte[Option.Length];
        file.Position = literals.PointerToRawData + target;
        file.ReadExactly(name);
        return name.SequenceEqual(Option) ? new DrgModdingCheck(start + Decision, patched) : null;
    }

    private static long Reference(ReadOnlySpan<byte> code, long rva, int nextInstruction) =>
        rva + nextInstruction + BinaryPrimitives.ReadInt32LittleEndian(code[(nextInstruction - sizeof(int))..]);
}
