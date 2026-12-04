using System;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace OpenUtau.App;

public static class AppBuildAssets {
    private static readonly Lazy<WindowIcon> icon = new(() => {
        using var stream = Open(AppReleaseVersion.IsAuroraBuild ? "aurora.ico" : "open-utau.ico");
        return new WindowIcon(stream);
    });
    private static readonly Lazy<Bitmap> artwork = new(() => {
        using var stream = Open(AppReleaseVersion.IsAuroraBuild ? "aurora.png" : "appicon.png");
        return new Bitmap(stream);
    });

    public static WindowIcon WindowIcon => icon.Value;
    public static Bitmap Artwork => artwork.Value;

    private static System.IO.Stream Open(string name) => AssetLoader.Open(new Uri($"avares://NEXTUTAU/Assets/{name}"));
}
