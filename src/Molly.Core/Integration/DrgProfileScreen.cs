using Molly.Core.ModIo;
using Molly.Core.Profiles;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.FieldTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.Kismet.Bytecode.Expressions;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.PropertyTypes.Structs;
using UAssetAPI.UnrealTypes;

namespace Molly.Core.Integration;

internal static class DrgProfileScreen
{
    private const string TabPackage = "FSD/Content/UI/Menu_EscapeMenu/Modding/ITM_Tab_Modding";
    private const string RowPackage = "FSD/Content/UI/Menu_EscapeMenu/Modding/ITM_IngameTab_Mod";
    private const string RowClass = "ITM_IngameTab_Mod_C";
    private const string CorePackage = "/Script/CoreUObject";
    private const string EnginePackage = "/Script/Engine";
    private const string FallbackTexture = "UI/Art/Job_Terminal/Icons_Placeholder_Image";
    private const string ClassImport = "Class";
    private const string FunctionImport = "Function";
    private const string TextBlockClass = "TextBlock";
    private const string VerticalBoxSlotClass = "VerticalBoxSlot";
    private const string SizeBoxClass = "SizeBox";
    private const string ContentProperty = "Content";
    private const string CollapsedVisibility = "Collapsed";

    internal static IReadOnlyList<string> Paths { get; } =
        [TabPackage + CookedPackage.AssetExtension, TabPackage + CookedPackage.ExportsExtension, RowPackage + CookedPackage.AssetExtension, RowPackage + CookedPackage.ExportsExtension];

    public static IReadOnlyDictionary<string, byte[]> Build(ModArchive stock, string profile, IReadOnlyList<ProfileMod> mods)
    {
        var tab = ReadPackage(stock, TabPackage);
        var row = ReadPackage(stock, RowPackage);
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        PatchTab(tab, profile, mods, files);
        PatchRow(row, files.Count != 0, stock.Contains($"FSD/Content/{FallbackTexture}{CookedPackage.AssetExtension}"));
        WritePackage(files, TabPackage, tab);
        WritePackage(files, RowPackage, row);
        return files;
    }

    private static UAsset ReadPackage(ModArchive stock, string path) =>
        CookedPackage.Read(stock.Read(path + CookedPackage.AssetExtension), stock.Read(path + CookedPackage.ExportsExtension));

    private static void WritePackage(Dictionary<string, byte[]> files, string path, UAsset asset)
    {
        asset.Write(out var header, out var exports);
        using (header)
        using (exports)
        {
            if (exports is null) throw UnsupportedScreen();
            files.Add(path + CookedPackage.AssetExtension, header.ToArray());
            files.Add(path + CookedPackage.ExportsExtension, exports.ToArray());
        }
    }

    private static void PatchTab(UAsset asset, string profile, IReadOnlyList<ProfileMod> mods, Dictionary<string, byte[]> files)
    {
        var title = Widget(asset, "NoModsInstalledLabel", TextBlockClass);
        var sort = Widget(asset, "SortByBox", "UI_Modding_SortBy_C");
        var titleSlot = Property<ObjectPropertyData>(title, "Slot");
        var sortSlot = Property<ObjectPropertyData>(sort, "Slot");
        var titleContent = Property<ObjectPropertyData>(ResolveWidget(asset, titleSlot.Value, VerticalBoxSlotClass), ContentProperty);
        var headingSlot = ResolveWidget(asset, sortSlot.Value, VerticalBoxSlotClass);
        var sortContent = Property<ObjectPropertyData>(headingSlot, ContentProperty);
        if (titleContent.Value.ToExport(asset) != title || sortContent.Value.ToExport(asset) != sort)
            throw UnsupportedScreen();

        // Place the profile heading above the stock scroll box where sorting controls normally sit.
        (titleContent.Value, sortContent.Value) = (sortContent.Value, titleContent.Value);
        (titleSlot.Value, sortSlot.Value) = (sortSlot.Value, titleSlot.Value);
        SetText(title, ProfileHeading(profile, mods.Count));
        Property<BytePropertyData>(title, "Justification").EnumValue = Name(asset, "ETextJustify::Left");
        SetByteEnum(asset, headingSlot, "HorizontalAlignment", "EHorizontalAlignment", "HAlign_Fill");
        SetFontSize(title, 32);
        SetVisibility(asset, sort, CollapsedVisibility);
        SetVisibility(asset, Widget(asset, "NoModsBox", "VerticalBox"), CollapsedVisibility);
        SetVisibility(asset, Widget(asset, "Settings_Box", "VerticalBox"), CollapsedVisibility);
        SetVisibility(asset, Widget(asset, "BTN_Leave", "ITM_Special_ButtonCutCorner_C"), CollapsedVisibility);
        var managementLabel = Widget(asset, "DisclaimerLabel_1", TextBlockClass);
        SetText(managementLabel, "Manage in Molly");
        SetMetadataFont(asset, managementLabel, 22);
        var viewport = Widget(asset, "SizeBox_1", SizeBoxClass);
        Property<BoolPropertyData>(viewport, "bOverride_WidthOverride").Value = false;
        var viewportSlot = ResolveWidget(asset, Property<ObjectPropertyData>(viewport, "Slot").Value, VerticalBoxSlotClass);
        var installed = Widget(asset, "InstalledBox", "VerticalBox");
        var scrollSlot = ResolveWidget(asset, Property<ObjectPropertyData>(installed, "Slot").Value, "ScrollBoxSlot");
        SetByteEnum(asset, viewportSlot, "HorizontalAlignment", "EHorizontalAlignment", "HAlign_Fill");
        SetByteEnum(asset, scrollSlot, "HorizontalAlignment", "EHorizontalAlignment", "HAlign_Fill");

        // The stock handlers populate the list from native mod.io and can clear the cooked rows.
        foreach (var name in new[]
        {
            "Construct", "Destruct", "Initialize", "Reload Tab", "RefreshModUI", "ConstructModUI",
            "OnModManagementChanged", "SetCompactMode", "UpdateModCounter", "ReorderInstalledMods", "UpdateButtonsAndCounter"
        })
            DisableHandler(Function(asset, name));

        var slots = Property<ArrayPropertyData>(installed, "Slots");
        var templateSlots = slots.Value.OfType<ObjectPropertyData>().ToArray();
        if (templateSlots.Length == 0 || templateSlots.Length != slots.Value.Length)
            throw UnsupportedScreen();

        var rows = new ObjectPropertyData[mods.Count];
        for (var index = 0; index < mods.Count; index++)
        {
            var template = templateSlots[Math.Min(index, templateSlots.Length - 1)];
            var slot = ResolveWidget(asset, template.Value, VerticalBoxSlotClass);
            var row = ResolveWidget(asset, Property<ObjectPropertyData>(slot, ContentProperty).Value, RowClass);
            if (index >= templateSlots.Length)
            {
                (slot, row) = AppendRow(asset, installed, slot, row, index);
                template = (ObjectPropertyData)template.Clone();
                template.Value = ExportIndex(asset, slot);
            }

            var mod = mods[index];
            SetString(asset, row, "ModName", SingleLine(mod.Name));
            var version = SingleLine(mod.Version ?? "");
            SetString(asset, row, "ModVersion", version.Length == 0 ? mod.SourceLabel : $"{mod.SourceLabel}  •  {version}");
            // This string is unused by the read-only row's stock author button.
            SetString(asset, row, "ModAuthorURL", AddThumbnail(mod, files));
            SetVisibility(asset, row, "HitTestInvisible");
            rows[index] = template;
        }

        slots.Value = rows;
    }

    private static string AddThumbnail(ProfileMod mod, Dictionary<string, byte[]> files)
    {
        if (mod.ModIoId is null || ModIoThumbnail.ReadCached(mod.ArchivePath) is not { } image)
            return "";

        var path = $"FSD/Content/Molly/Thumbnails/{mod.Id:N}{ModIoThumbnail.ImageExtension(image)}";
        files[path] = image;
        return "../../../" + path;
    }

    private static (NormalExport Slot, NormalExport Row) AppendRow(
        UAsset asset, NormalExport installed, NormalExport slotTemplate, NormalExport rowTemplate, int index)
    {
        var oldSlot = ExportIndex(asset, slotTemplate);
        var oldRow = ExportIndex(asset, rowTemplate);
        var slot = Clone(slotTemplate, $"MollyProfileSlot_{index}");
        var row = Clone(rowTemplate, $"MollyProfileRow_{index}");
        var newSlot = ExportIndex(asset, slot);
        var newRow = ExportIndex(asset, row);
        Property<ObjectPropertyData>(slot, ContentProperty).Value = newRow;
        Property<ObjectPropertyData>(row, "Slot").Value = newSlot;
        Retarget(slot.CreateBeforeSerializationDependencies, oldRow, newRow);
        Retarget(row.CreateBeforeSerializationDependencies, oldSlot, newSlot);
        installed.CreateBeforeSerializationDependencies.Add(newSlot);
        return (slot, row);

        NormalExport Clone(NormalExport template, string name)
        {
            var clone = (NormalExport)template.Clone();
            clone.ObjectName = Name(asset, name);
            clone.Data = template.Data.Select(property => (PropertyData)property.Clone()).ToList();
            if (asset.DependsMap is not null)
                asset.DependsMap.Add([.. asset.DependsMap[asset.Exports.IndexOf(template)]]);
            asset.Exports.Add(clone);
            return clone;
        }
    }

    private static void Retarget(List<FPackageIndex> dependencies, FPackageIndex from, FPackageIndex to)
    {
        var index = dependencies.FindIndex(index => index.Index == from.Index);
        if (index < 0) throw UnsupportedScreen();
        dependencies[index] = to;
    }

    private static void PatchRow(UAsset asset, bool hasThumbnails, bool hasFallback)
    {
        var rowClass = asset.Exports.OfType<ClassExport>().SingleOrDefault(export => export.ObjectName.ToString() == RowClass)
            ?? throw UnsupportedScreen();
        Property<ArrayPropertyData>(rowClass, "Bindings").Value = [];
        DisableHandler(Function(asset, "PreConstruct"));
        foreach (var name in new[] { "DeprecatedLabel", "ModDescriptionTextbox", "ModDownloadVersionText", "ModSlotNumber", "ModStatusText", "ModVersionText" })
            SetVisibility(asset, Widget(asset, name, TextBlockClass), CollapsedVisibility);

        var title = Widget(asset, "ModNameTextBox", TextBlockClass);
        SetFontSize(title, 30);
        var metadata = Widget(asset, "ModMadeByTextBox", TextBlockClass);
        SetMetadataFont(asset, metadata, 22);
        Property<BoolPropertyData>(Widget(asset, "SizeBox_0", SizeBoxClass), "bOverride_HeightOverride").Value = false;
        SetVisibility(asset, Widget(asset, "SizeBox_1", SizeBoxClass), CollapsedVisibility);
        SetVisibility(asset, Widget(asset, "Image_Separator", "Image"), CollapsedVisibility);

        var entry = Widget(asset, "EntrySizeBox", SizeBoxClass);
        Property<BoolPropertyData>(entry, "bOverride_WidthOverride").Value = false;
        var entrySlot = ResolveWidget(asset, Property<ObjectPropertyData>(entry, "Slot").Value, "CanvasPanelSlot");
        var layout = Property<StructPropertyData>(entrySlot, "LayoutData");
        var anchors = StructMember<StructPropertyData>(layout, "Anchors");
        StructMember<Vector2DPropertyData>(StructMember<StructPropertyData>(anchors, "Minimum"), "Minimum").Value = new FVector2D(0, 0);
        StructMember<Vector2DPropertyData>(StructMember<StructPropertyData>(anchors, "Maximum"), "Maximum").Value = new FVector2D(1, 0);
        StructMember<Vector2DPropertyData>(StructMember<StructPropertyData>(layout, "Alignment"), "Alignment").Value = new FVector2D(0, 0);
        StructMember<FloatPropertyData>(StructMember<StructPropertyData>(layout, "Offsets"), "Right").Value = 0;
        foreach (var name in new[] { "ButtonImage", "ButtonAuthorURL" })
        {
            var button = Widget(asset, name, "Button");
            button.Data.Add(new BoolPropertyData(Name(asset, "IsFocusable")) { Value = false });
        }
        if (hasFallback)
        {
            var thumbnail = Widget(asset, "ModThumbnail", "Image");
            var fallbackPackage = Import(asset, "Package", FPackageIndex.FromRawIndex(0), $"/Game/{FallbackTexture}");
            var fallback = asset.AddImport(new Import(Name(asset, EnginePackage), Name(asset, "Texture2D"), fallbackPackage,
                Name(asset, "Icons_Placeholder_Image"), false));
            var brush = Property<StructPropertyData>(thumbnail, "Brush");
            brush.Value.OfType<ObjectPropertyData>().Single(property => property.Name.ToString() == "ResourceObject").Value = fallback;
            thumbnail.CreateBeforeSerializationDependencies.Add(fallback);
        }

        var construct = Function(asset, "Construct");
        var rowOwner = ExportIndex(asset, rowClass);
        var functionOwner = ExportIndex(asset, construct);
        var none = FPackageIndex.FromRawIndex(0);
        var engine = Import(asset, "Package", none, EnginePackage);
        var umg = Import(asset, "Package", none, "/Script/UMG");
        var converter = Import(asset, FunctionImport, Import(asset, ClassImport, engine, "KismetTextLibrary"), "Conv_StringToText");
        var setter = Import(asset, FunctionImport, Import(asset, ClassImport, umg, TextBlockClass), "SetText");
        foreach (var dependency in new[] { converter, setter })
            if (!construct.CreateBeforeSerializationDependencies.Any(existing => existing.Index == dependency.Index))
                construct.CreateBeforeSerializationDependencies.Add(dependency);

        var local = new FGenericProperty
        {
            Name = Name(asset, "MollyRowText"),
            SerializedType = Name(asset, "TextProperty"),
            Flags = EObjectFlags.RF_Public,
            ArrayDim = (EArrayDim)1,
            ElementSize = 24,
            RepNotifyFunc = Name(asset, "None"),
            BlueprintReplicationCondition = ELifetimeCondition.COND_None
        };
        construct.LoadedProperties = [.. construct.LoadedProperties, local];
        var storage = new KismetPropertyPointer(new FFieldPath([local.Name], functionOwner));
        var script = new List<KismetExpression>();
        BindText("ModName", "ModNameTextBox");
        BindText("ModVersion", "ModMadeByTextBox");
        if (hasThumbnails) AppendThumbnail();
        script.AddRange(ReturnOnly());
        construct.ScriptBytecode = [.. script];

        void BindText(string source, string target)
        {
            if (!rowClass.LoadedProperties.Any(property => property.Name.ToString() == source) ||
                !rowClass.LoadedProperties.Any(property => property.Name.ToString() == target))
                throw UnsupportedScreen();

            var call = new EX_FinalFunction
            {
                StackNode = setter,
                Parameters = [new EX_LocalVariable { Variable = storage }]
            };
            script.Add(new EX_Let
            {
                Value = storage,
                Variable = new EX_LocalVariable { Variable = storage },
                Expression = new EX_CallMath { StackNode = converter, Parameters = [Instance(source)] }
            });
            script.Add(Context(target, call));
        }

        void AppendThumbnail()
        {
            const string thumbnailProperty = "ModAuthorURL";
            var imageClass = Import(asset, ClassImport, umg, "Image");
            var textureClass = Import(asset, ClassImport, engine, "Texture2D");
            var renderLibrary = Import(asset, ClassImport, engine, "KismetRenderingLibrary");
            var stringLibrary = Import(asset, ClassImport, engine, "KismetStringLibrary");
            var systemLibrary = Import(asset, ClassImport, engine, "KismetSystemLibrary");
            var load = Import(asset, FunctionImport, renderLibrary, "ImportFileAsTexture2D");
            var setBrush = Import(asset, FunctionImport, imageClass, "SetBrushFromTexture");
            var notEqual = Import(asset, FunctionImport, stringLibrary, "NotEqual_StrStr");
            var isValid = Import(asset, FunctionImport, systemLibrary, "IsValid");
            foreach (var dependency in new[] { load, setBrush, notEqual, isValid, textureClass })
                if (!construct.CreateBeforeSerializationDependencies.Any(existing => existing.Index == dependency.Index))
                    construct.CreateBeforeSerializationDependencies.Add(dependency);

            var texture = new FObjectProperty
            {
                Name = Name(asset, "MollyThumbnail"),
                SerializedType = Name(asset, "ObjectProperty"),
                Flags = EObjectFlags.RF_Public,
                ArrayDim = (EArrayDim)1,
                ElementSize = 8,
                RepNotifyFunc = Name(asset, "None"),
                BlueprintReplicationCondition = ELifetimeCondition.COND_None,
                PropertyClass = textureClass
            };
            construct.LoadedProperties = [.. construct.LoadedProperties, texture];
            var pointer = new KismetPropertyPointer(new FFieldPath([texture.Name], functionOwner));
            var empty = new EX_StringConst();
            empty.SetObject("");
            var noPath = new EX_JumpIfNot { BooleanExpression = StaticCall(notEqual, Instance(thumbnailProperty), empty) };
            var invalid = new EX_JumpIfNot { BooleanExpression = StaticCall(isValid, new EX_LocalVariable { Variable = pointer }) };
            script.Add(noPath);
            script.Add(new EX_LetObj
            {
                VariableExpression = new EX_LocalVariable { Variable = pointer },
                AssignmentExpression = StaticCall(load, new EX_Self(), Instance(thumbnailProperty))
            });
            script.Add(invalid);
            script.Add(Context("ModThumbnail", new EX_FinalFunction
            {
                StackNode = setBrush,
                Parameters = [new EX_LocalVariable { Variable = pointer }, new EX_False()]
            }));

            noPath.CodeOffset = invalid.CodeOffset = script.Aggregate(0u, (offset, expression) => checked(offset + expression.GetSize(asset)));
        }

        EX_Context Context(string target, EX_FinalFunction call) => new()
        {
            ObjectExpression = Instance(target),
            ContextExpression = call,
            Offset = call.GetSize(asset),
            RValuePointer = new KismetPropertyPointer(new FFieldPath([], none))
        };

        EX_InstanceVariable Instance(string name) =>
            new() { Variable = new KismetPropertyPointer(new FFieldPath([Name(asset, name)], rowOwner)) };
    }

    private static EX_CallMath StaticCall(FPackageIndex function, params KismetExpression[] arguments) =>
        new() { StackNode = function, Parameters = arguments };

    private static FPackageIndex Import(UAsset asset, string type, FPackageIndex outer, string name)
    {
        var index = asset.Imports.FindIndex(import => import.OuterIndex.Index == outer.Index &&
            import.ClassPackage.ToString() == CorePackage && import.ClassName.ToString() == type && import.ObjectName.ToString() == name);
        return index >= 0
            ? FPackageIndex.FromImport(index)
            : asset.AddImport(new Import(Name(asset, CorePackage), Name(asset, type), outer, Name(asset, name), false));
    }

    internal static string ProfileHeading(string profile, int count) =>
        $"{SingleLine(profile)}   •   {count} {(count == 1 ? "mod" : "mods")}";

    private static string SingleLine(string value) =>
        new string(value.Select(character => char.IsControl(character) ? ' ' : character).ToArray()).Trim();

    private static void SetText(NormalExport widget, string value)
    {
        var text = Property<TextPropertyData>(widget, "Text");
        text.HistoryType = TextHistoryType.None;
        text.Flags = 0;
        text.CultureInvariantString = new FString(value);
    }

    private static void SetFontSize(NormalExport widget, int size) =>
        StructMember<IntPropertyData>(Property<StructPropertyData>(widget, "Font"), "Size").Value = size;

    private static void SetMetadataFont(UAsset asset, NormalExport widget, int size)
    {
        var font = Property<StructPropertyData>(widget, "Font");
        StructMember<IntPropertyData>(font, "Size").Value = size;
        StructMember<NamePropertyData>(font, "TypefaceFontName").Value = Name(asset, "Condensed Normal");
    }

    private static T StructMember<T>(StructPropertyData structure, string name) where T : PropertyData =>
        structure.Value.OfType<T>().SingleOrDefault(property => property.Name.ToString() == name) ?? throw UnsupportedScreen();

    private static void SetByteEnum(UAsset asset, NormalExport widget, string propertyName, string enumType, string value)
    {
        var property = widget.Data.OfType<BytePropertyData>().SingleOrDefault(property => property.Name.ToString() == propertyName);
        if (property is null)
        {
            property = new BytePropertyData(Name(asset, propertyName)) { EnumType = Name(asset, enumType) };
            widget.Data.Add(property);
        }

        property.EnumValue = Name(asset, value);
    }

    private static void SetString(UAsset asset, NormalExport widget, string name, string value)
    {
        var property = widget.Data.OfType<StrPropertyData>().SingleOrDefault(property => property.Name.ToString() == name);
        if (property is null)
        {
            property = new StrPropertyData(Name(asset, name));
            widget.Data.Add(property);
        }

        property.Value = new FString(value);
    }

    private static void SetVisibility(UAsset asset, NormalExport widget, string mode)
    {
        var visibility = widget.Data.OfType<EnumPropertyData>().SingleOrDefault(property => property.Name.ToString() == "Visibility");
        if (visibility is null)
        {
            visibility = new EnumPropertyData(Name(asset, "Visibility")) { EnumType = Name(asset, "ESlateVisibility") };
            widget.Data.Add(visibility);
        }

        visibility.Value = Name(asset, $"ESlateVisibility::{mode}");
    }

    private static void DisableHandler(FunctionExport function)
    {
        if (function.ScriptBytecode is not [.., EX_Return returnInstruction, EX_EndOfScript] ||
            returnInstruction.ReturnExpression is not EX_Nothing)
            throw UnsupportedScreen();
        function.ScriptBytecode = ReturnOnly();
    }

    private static KismetExpression[] ReturnOnly() => [new EX_Return { ReturnExpression = new EX_Nothing() }, new EX_EndOfScript()];

    private static FunctionExport Function(UAsset asset, string name) =>
        asset.Exports.OfType<FunctionExport>().SingleOrDefault(export => export.ObjectName.ToString() == name) ?? throw UnsupportedScreen();

    private static NormalExport Widget(UAsset asset, string name, string type) =>
        asset.Exports.OfType<NormalExport>().SingleOrDefault(export => export.ObjectName.ToString() == name && HasClass(asset, export, type))
        ?? throw UnsupportedScreen();

    private static NormalExport ResolveWidget(UAsset asset, FPackageIndex reference, string type) =>
        reference.IsExport() && reference.ToExport(asset) is NormalExport widget && HasClass(asset, widget, type)
            ? widget
            : throw UnsupportedScreen();

    private static bool HasClass(UAsset asset, NormalExport widget, string type) =>
        widget.ClassIndex.IsImport() && widget.ClassIndex.ToImport(asset)?.ObjectName.ToString() == type;

    private static T Property<T>(NormalExport widget, string name) where T : PropertyData =>
        widget.Data.OfType<T>().SingleOrDefault(property => property.Name.ToString() == name) ?? throw UnsupportedScreen();

    private static FPackageIndex ExportIndex(UAsset asset, Export export) => FPackageIndex.FromExport(asset.Exports.IndexOf(export));

    private static FName Name(UAsset asset, string value) => new(asset, asset.AddNameReference(new FString(value)));

    private static InvalidDataException UnsupportedScreen() => new("The Modding tab layout is not supported by Molly’s profile view.");
}
