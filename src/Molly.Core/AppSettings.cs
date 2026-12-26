using System.Text.Json.Serialization;

namespace Molly.Core;

[JsonConverter(typeof(JsonStringEnumConverter<WhatsNewFrequency>))]
public enum WhatsNewFrequency { AfterUpdate, EveryLaunch, Never }

public sealed record AppSettings
{
    public string? GamePakPath { get; init; }
    public bool DisableBuiltInModdingOnApply { get; init; } = true;
    public bool ShowLobbyModList { get; init; }
    public bool LookupLobbyMods { get; init; }
    public WhatsNewFrequency ShowWhatsNew { get; init; } = WhatsNewFrequency.AfterUpdate;
    public Version? LastOpenedVersion { get; init; }

    [JsonIgnore]
    public bool UsesRuntime => DisableBuiltInModdingOnApply || ShowLobbyModList || LookupLobbyMods;

    public (AppSettings Settings, bool ShowNotes) OnLaunch(Version current, Version? previousInstallation, bool upgrading)
    {
        var release = new Version(current.Major, current.Minor, current.Build);
        // The registration supplies the previous version when upgrading from a pre-settings build.
        var previous = LastOpenedVersion ?? (previousInstallation is { Build: >= 0 } ? previousInstallation : null);
        bool upgraded = previous is null ? upgrading : previous < release;
        bool show = ShowWhatsNew == WhatsNewFrequency.EveryLaunch ||
            (ShowWhatsNew == WhatsNewFrequency.AfterUpdate && upgraded);

        // Don't replay skipped versions after a rollback or a change of preference.
        var latest = previous > release ? previous : release;
        return (this with { LastOpenedVersion = latest }, show);
    }
}
