using System.Buffers.Binary;
using System.Text;
using CUE4Parse.Utils;
using UAssetAPI;
using UAssetAPI.UnrealTypes;

namespace Molly.Core.Integration;

/// <summary>Appends cooked asset records to the FixedTags registry used by Steam DRG.</summary>
public sealed class DrgAssetRegistry
{
    private const int FixedTagsVersion = 8;
    private const int NameBatchOffset = 36;
    private const int NewRecordSize = 40;
    private const uint NumberFlag = 1U << 31;
    private static readonly Guid RegistryGuid = new("717f9ee7-493a-e9b0-3291-b3880781381b");

    private readonly byte[] _stock;
    private readonly Layout _layout;
    private readonly Dictionary<string, int> _names;
    private readonly HashSet<string> _objectPaths;
    private readonly List<AddedName> _addedNames = [];
    private readonly List<AddedRecord> _addedRecords = [];

    private DrgAssetRegistry(byte[] stock, Layout layout, string[] names, HashSet<string> objectPaths)
    {
        _stock = stock;
        _layout = layout;
        _objectPaths = objectPaths;
        _names = new Dictionary<string, int>(names.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names.Length; i++)
            _names.TryAdd(names[i], i);
    }

    public static DrgAssetRegistry Open(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var reader = new RegistryReader(data);
        if (new Guid(reader.Take(16)) != RegistryGuid || reader.ReadInt32() != FixedTagsVersion)
            throw new InvalidDataException("The stock Asset Registry is not the supported DRG FixedTags format (version 8).");

        int nameCount = reader.ReadCount();
        int nameBytes = reader.ReadCount();
        reader.Skip(sizeof(ulong)); // Name hash format version.
        reader.SkipElements(nameCount, sizeof(ulong));
        int hashesEnd = reader.Position;
        var lengths = reader.Take(checked(nameCount * sizeof(short)));
        int lengthsEnd = reader.Position;
        var nameReader = new RegistryReader(reader.Take(nameBytes));
        int namesEnd = reader.Position;

        string[] names = new string[nameCount];
        for (int i = 0; i < names.Length; i++)
        {
            ushort length = BinaryPrimitives.ReadUInt16BigEndian(lengths[(i * sizeof(short))..]);
            bool wide = (length & 0x8000) != 0;
            int units = length & 0x7fff;
            names[i] = wide
                ? Encoding.Unicode.GetString(nameReader.Take(units * sizeof(char))).TrimEnd('\0')
                : Encoding.UTF8.GetString(nameReader.Take(units)).TrimEnd('\0');
        }

        if (nameReader.Remaining != 0)
            throw new InvalidDataException("The Asset Registry name table length is invalid.");

        SkipTagStore(ref reader, nameCount);
        int assetCountOffset = reader.Position;
        int assetCount = reader.ReadCount();
        if (assetCount > reader.Remaining / NewRecordSize)
            throw new InvalidDataException("The Asset Registry has an invalid asset record count.");

        var objectPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < assetCount; i++)
        {
            NameReference objectPath = reader.ReadName(nameCount);
            string path = names[objectPath.Index];
            objectPaths.Add(objectPath.Number == 0 ? path : $"{path}_{objectPath.Number - 1}");
            SkipAssetRecord(ref reader, nameCount);
        }

        int assetsEnd = reader.Position;
        long dependencyBytes = reader.ReadInt64();
        if (dependencyBytes < sizeof(int) || dependencyBytes > reader.Remaining - sizeof(int))
            throw new InvalidDataException("The Asset Registry dependency section is invalid.");

        var layout = new Layout(nameCount, hashesEnd, lengthsEnd, namesEnd, assetCountOffset, assetCount, assetsEnd);
        return new DrgAssetRegistry((byte[])data.Clone(), layout, names, objectPaths);
    }

    public void AddPackage(string path, UAsset package)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(package);

        string? packageName = GetGamePackageName(path);
        if (packageName is null)
            return;

        string packagePath = packageName[..packageName.LastIndexOf('/')];
        var root = package.Exports.FirstOrDefault(export => export.bIsAsset && IsPublicRoot(export))
            ?? package.Exports.FirstOrDefault(IsPublicRoot);
        if (root is null || root.ObjectName is null || root.ClassIndex is not { } classIndex)
            return;

        string? assetClass = classIndex.IsImport()
            ? classIndex.ToImport(package)?.ObjectName?.ToString()
            : classIndex.IsExport() && classIndex.Index <= package.Exports.Count
                ? classIndex.ToExport(package)?.ObjectName?.ToString()
                : null;

        string assetName = root.ObjectName.ToString();
        if (string.IsNullOrEmpty(assetName) || string.IsNullOrEmpty(assetClass))
            return;

        AddRecord(packageName, packagePath, assetName, assetClass);
        if (assetName.EndsWith("_C", StringComparison.Ordinal) &&
            assetClass.EndsWith("GeneratedClass", StringComparison.Ordinal))
        {
            AddRecord(packageName, packagePath, assetName[..^2], assetClass[..^"GeneratedClass".Length]);
        }
    }

    public byte[] Build()
    {
        if (_addedRecords.Count == 0)
            return (byte[])_stock.Clone();

        int addedNameBytes = _addedNames.Sum(name => name.Bytes.Length);
        int capacity = checked(_stock.Length + _addedNames.Count * 10 + addedNameBytes + _addedRecords.Count * NewRecordSize);
        using var buffer = new MemoryStream(capacity);
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);

        writer.Write(_stock.AsSpan(0, 20)); // Registry GUID and version.
        writer.Write(_layout.NameCount + _addedNames.Count);
        writer.Write(_layout.NamesEnd - _layout.LengthsEnd + addedNameBytes);
        writer.Write(_stock.AsSpan(28, _layout.HashesEnd - 28));
        foreach (var name in _addedNames)
            writer.Write(name.Hash);

        writer.Write(_stock.AsSpan(_layout.HashesEnd, _layout.LengthsEnd - _layout.HashesEnd));
        foreach (var name in _addedNames)
            writer.Write(BinaryPrimitives.ReverseEndianness(name.Length));

        writer.Write(_stock.AsSpan(_layout.LengthsEnd, _layout.NamesEnd - _layout.LengthsEnd));
        foreach (var name in _addedNames)
            writer.Write(name.Bytes);

        writer.Write(_stock.AsSpan(_layout.NamesEnd, _layout.AssetCountOffset - _layout.NamesEnd));
        writer.Write(_layout.AssetCount + _addedRecords.Count);
        int firstRecord = _layout.AssetCountOffset + sizeof(int);
        writer.Write(_stock.AsSpan(firstRecord, _layout.AssetsEnd - firstRecord));
        foreach (var record in _addedRecords)
        {
            writer.Write(record.ObjectPath);
            writer.Write(record.PackagePath);
            writer.Write(record.AssetClass);
            writer.Write(record.PackageName);
            writer.Write(record.AssetName);
            writer.Write(1UL << 63); // Empty numberless tag map.
            writer.Write(0); // Bundles.
            writer.Write(0); // Chunk IDs.
            writer.Write(0U); // Package flags.
        }

        writer.Write(_stock.AsSpan(_layout.AssetsEnd));
        return buffer.ToArray();
    }

    private static bool IsPublicRoot(UAssetAPI.ExportTypes.Export export) =>
        (export.OuterIndex?.Index ?? 0) == 0 && (export.ObjectFlags & EObjectFlags.RF_Public) != 0;

    private void AddRecord(string packageName, string packagePath, string assetName, string assetClass)
    {
        string objectPath = $"{packageName}.{assetName}";
        if (!_objectPaths.Add(objectPath))
            return;

        _addedRecords.Add(new AddedRecord(
            AddName(objectPath), AddName(packagePath), AddName(assetClass), AddName(packageName), AddName(assetName)));
    }

    private int AddName(string name)
    {
        if (_names.TryGetValue(name, out int index))
            return index;

        bool wide = !Ascii.IsValid(name);
        if (name.Length > 0x7fff)
            throw new InvalidDataException("An asset name is too long for the Asset Registry.");

        string lower = string.Create(name.Length, name, static (target, source) =>
        {
            for (int i = 0; i < target.Length; i++)
                target[i] = source[i] is >= 'A' and <= 'Z' ? (char)(source[i] + ('a' - 'A')) : source[i];
        });
        Encoding encoding = wide ? Encoding.Unicode : Encoding.UTF8;
        index = _layout.NameCount + _addedNames.Count;
        _addedNames.Add(new AddedName((ushort)(name.Length | (wide ? 0x8000 : 0)), encoding.GetBytes(name),
            CityHash.CityHash64(encoding.GetBytes(lower))));
        _names.Add(name, index);
        return index;
    }

    private static string? GetGamePackageName(string path)
    {
        string normalized = path.Replace('\\', '/');
        if (normalized.StartsWith("../../../", StringComparison.Ordinal))
            normalized = normalized[9..];

        int extension = normalized.LastIndexOf('.');
        if (extension < 0 || !normalized.AsSpan(extension).Equals(".uasset", StringComparison.OrdinalIgnoreCase) &&
            !normalized.AsSpan(extension).Equals(".umap", StringComparison.OrdinalIgnoreCase))
            return null;

        string[] segments = normalized[..extension].Split('/');
        if (segments.Length < 3 || segments.Any(segment => segment is "" or "." or ".."))
            return null;

        bool engine = segments[0].Equals("Engine", StringComparison.OrdinalIgnoreCase);
        if (!engine && !segments[0].Equals("FSD", StringComparison.OrdinalIgnoreCase))
            return null;

        if (segments[1].Equals("Content", StringComparison.OrdinalIgnoreCase))
            return $"/{(engine ? "Engine" : "Game")}/{string.Join('/', segments, 2, segments.Length - 2)}";

        if (!segments[1].Equals("Plugins", StringComparison.OrdinalIgnoreCase))
            return null;

        int content = Array.FindIndex(segments, 3, segment => segment.Equals("Content", StringComparison.OrdinalIgnoreCase));
        return content >= 3 && content < segments.Length - 1
            ? $"/{segments[content - 1]}/{string.Join('/', segments, content + 1, segments.Length - content - 1)}"
            : null;
    }

    private static void SkipTagStore(ref RegistryReader reader, int nameCount)
    {
        if (reader.ReadUInt32() != 0x12345679)
            throw new InvalidDataException("The Asset Registry tag store is not in the supported DRG layout.");

        int numberlessNames = reader.ReadCount();
        int names = reader.ReadCount();
        int numberlessPaths = reader.ReadCount();
        int paths = reader.ReadCount();
        int texts = reader.ReadCount();
        int ansiStrings = reader.ReadCount();
        int wideStrings = reader.ReadCount();
        int ansiBytes = reader.ReadCount();
        int wideUnits = reader.ReadCount();
        int numberlessPairs = reader.ReadCount();
        int pairs = reader.ReadCount();

        reader.Skip(sizeof(uint)); // Byte count for the serialized text section.
        for (int i = 0; i < texts; i++)
            reader.SkipString();

        reader.SkipElements(numberlessNames, sizeof(uint));
        for (int i = 0; i < names; i++)
            reader.ReadName(nameCount);
        reader.SkipElements(numberlessPaths, 3 * sizeof(uint));
        for (int i = 0; i < paths; i++)
        {
            reader.ReadName(nameCount);
            reader.ReadName(nameCount);
            reader.ReadName(nameCount);
        }

        reader.SkipElements(ansiStrings, sizeof(uint));
        reader.SkipElements(wideStrings, sizeof(uint));
        reader.Skip(ansiBytes);
        reader.SkipElements(wideUnits, sizeof(char));
        reader.SkipElements(numberlessPairs, 2 * sizeof(uint));
        for (int i = 0; i < pairs; i++)
        {
            reader.ReadName(nameCount);
            reader.Skip(sizeof(uint));
        }

        if (reader.ReadUInt32() != 0x87654321)
            throw new InvalidDataException("The Asset Registry tag store ended at an unexpected offset.");
    }

    private static void SkipAssetRecord(ref RegistryReader reader, int nameCount)
    {
        // The caller already consumed the object path in the v8 record.
        for (int i = 0; i < 4; i++)
            reader.ReadName(nameCount);
        reader.Skip(sizeof(ulong)); // Tag map handle into the preserved store.

        int bundles = reader.ReadCount();
        for (int i = 0; i < bundles; i++)
        {
            reader.ReadName(nameCount);
            int assets = reader.ReadCount();
            for (int j = 0; j < assets; j++)
            {
                reader.ReadName(nameCount);
                reader.SkipString();
            }
        }

        reader.SkipElements(reader.ReadCount(), sizeof(uint)); // Chunk IDs.
        reader.Skip(sizeof(uint)); // Package flags.
    }

    private readonly record struct Layout(int NameCount, int HashesEnd, int LengthsEnd, int NamesEnd,
        int AssetCountOffset, int AssetCount, int AssetsEnd);
    private readonly record struct AddedName(ushort Length, byte[] Bytes, ulong Hash);
    private readonly record struct AddedRecord(int ObjectPath, int PackagePath, int AssetClass, int PackageName, int AssetName);
    private readonly record struct NameReference(int Index, uint Number);

    private ref struct RegistryReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        public int Position { get; private set; }
        public readonly int Remaining => _data.Length - Position;

        public ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > Remaining)
                throw new InvalidDataException("The Asset Registry ends inside a serialized section.");
            var value = _data.Slice(Position, length);
            Position += length;
            return value;
        }

        public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(sizeof(int)));
        public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(sizeof(uint)));
        public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Take(sizeof(long)));

        public int ReadCount()
        {
            int count = ReadInt32();
            return count >= 0 ? count : throw new InvalidDataException("The Asset Registry contains a negative array length.");
        }

        public void Skip(int length) => Take(length);

        public void SkipElements(int count, int size)
        {
            if (count > Remaining / size)
                throw new InvalidDataException("The Asset Registry contains an array that exceeds a serialized section.");
            Skip(count * size);
        }

        public void SkipString()
        {
            int length = ReadInt32();
            if (length == int.MinValue)
                throw new InvalidDataException("The Asset Registry contains an invalid string length.");
            SkipElements(Math.Abs(length), length < 0 ? sizeof(char) : sizeof(byte));
        }

        public NameReference ReadName(int nameCount)
        {
            uint value = ReadUInt32();
            int index = (int)(value & ~NumberFlag);
            if (index >= nameCount)
                throw new InvalidDataException("The Asset Registry refers to a name outside its name table.");
            return new NameReference(index, (value & NumberFlag) != 0 ? ReadUInt32() : 0);
        }
    }
}
