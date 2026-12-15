using System.Windows.Media;
using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

internal static class RelationGraphPalette
{
    private static readonly IReadOnlyList<SolidColorBrush> Light = Create(dark: false);
    private static readonly IReadOnlyList<SolidColorBrush> Dark = Create(dark: true);
    private static readonly SolidColorBrush LightCenter = Frozen(0x636C76);
    private static readonly SolidColorBrush DarkCenter = Frozen(0x9BA5B1);

    public static SolidColorBrush Center(bool dark) => dark ? DarkCenter : LightCenter;

    public static IReadOnlyList<SolidColorBrush> GetNodeBrushes(bool dark) => dark ? Dark : Light;

    private static SolidColorBrush[] Create(bool dark) => Enum.GetValues<ObjectKind>().Select(kind =>
    {
        var (light, night) = kind switch
        {
            ObjectKind.File => (0x355BA5, 0x92B7FF),
            ObjectKind.Sample => (0x126C56, 0x6AD5AB),
            ObjectKind.Prep => (0x9A4A1A, 0xF4A96C),
            ObjectKind.Experiment => (0x7044A4, 0xC8A4F6),
            ObjectKind.Project => (0x983D66, 0xF396BA),
            ObjectKind.Instrument => (0x475D72, 0xA7C2D4),
            ObjectKind.Characterization => (0x616D18, 0xB8CE72),
            _ => (0x475D72, 0xA7C2D4)
        };
        return Frozen(dark ? night : light);
    }).ToArray();

    private static SolidColorBrush Frozen(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }
}
