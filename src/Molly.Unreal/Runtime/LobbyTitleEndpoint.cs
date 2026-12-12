namespace Molly.Unreal.Runtime;

/// <summary>One local title channel per applied profile. The Blueprint appends a canonical mod ID.</summary>
public readonly record struct LobbyTitleEndpoint(Guid Session)
{
    public string PipeName => $"Molly.DRG.{Session:N}";
    public string Prefix => $"{Session:N}:";
}
