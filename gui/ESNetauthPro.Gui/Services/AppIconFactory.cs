using Avalonia.Controls;
using Avalonia.Platform;

namespace ESNetauthPro.Gui.Services;

public static class AppIconFactory
{
    private static readonly Uri Logo = new("avares://ESNetauth_Pro/Assets/AppLogo.png");

    public static WindowIcon CreateIcon()
    {
        using var stream = AssetLoader.Open(Logo);
        return new WindowIcon(stream);
    }
}
