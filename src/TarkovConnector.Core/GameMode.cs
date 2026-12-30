namespace TarkovConnector.Core;

public enum GameMode { Pvp, Pve, Seasonal }

public static class GameModes
{
    public static string Slug(this GameMode mode) => mode switch
    {
        GameMode.Pvp => "regular",
        GameMode.Pve => "pve",
        GameMode.Seasonal => "pvp-season",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };
}
