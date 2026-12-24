using System.Xml.Linq;

namespace BeastSpace.Core;

/// <summary>Файл настроек драйвера Virtual Display Driver (C:\VirtualDisplayDriver\vdd_settings.xml).</summary>
public static class VddSettings
{
    /// <summary>Драйвер публикует не больше 100 режимов на все мониторы.</summary>
    public const int MaxModes = 100;
    public const int MaxMonitors = 10;

    private static readonly (int W, int H)[] Common =
        [(1920, 1080), (1920, 1200), (2560, 1440), (2560, 1600), (3440, 1440), (3840, 2160), (1080, 1920), (1440, 2560), (3840, 1080), (5120, 1440), (1600, 900), (1280, 720)];

    /// <summary>
    /// Все нужные режимы уже есть в файле. Тогда работающие мониторы не перезапускаются:
    /// список драйвер читает только при запуске устройства.
    /// </summary>
    public static bool Covers(string xml, IReadOnlyList<ScreenConfig> screens, string gpuName)
    {
        try
        {
            var root = XDocument.Parse(xml).Root!;
            string gpu = root.Element("gpu")?.Element("friendlyname")?.Value ?? "";
            if (gpu != (string.IsNullOrWhiteSpace(gpuName) ? "default" : gpuName) || root.Element("monitors")?.Element("count")?.Value != "1") return false;
            var modes = root.Descendants("resolution").Select(r => ((int?)r.Element("width"), (int?)r.Element("height"), (int?)r.Element("refresh_rate"))).ToHashSet();
            return screens.All(s => modes.Contains((s.Width, s.Height, s.Hz)));
        }
        catch (Exception e) when (e is System.Xml.XmlException or FormatException or OverflowException) { return false; }
    }

    /// <summary>Режимы общие для всех устройств, а монитор у каждого устройства один.</summary>
    public static string Build(IReadOnlyList<ScreenConfig> screens, string gpuName)
    {
        if (screens.Count is < 1 or > MaxMonitors) throw new ArgumentOutOfRangeException(nameof(screens));
        var modes = screens.Select(s => (s.Width, s.Height, s.Hz)).ToList();
        foreach (var (w, h) in Common)
            foreach (int hz in new[] { 60, 120 }) modes.Add((w, h, hz));

        var xml = new XDocument(new XElement("vdd_settings",
            new XElement("monitors", new XElement("count", 1)),
            new XElement("gpu", new XElement("friendlyname", string.IsNullOrWhiteSpace(gpuName) ? "default" : gpuName)),
            new XElement("resolutions", modes.Distinct().Take(MaxModes).Select(m => new XElement("resolution",
                new XElement("width", m.Width), new XElement("height", m.Height), new XElement("refresh_rate", m.Hz)))),
            new XElement("logging",
                new XElement("SendLogsThroughPipe", "false"), new XElement("logging", "false"), new XElement("debuglogging", "false")),
            new XElement("colour",
                new XElement("SDR10bit", "false"), new XElement("HDRPlus", "false"), new XElement("ColourFormat", "RGB")),
            new XElement("cursor",
                new XElement("HardwareCursor", "true"), new XElement("CursorMaxX", 128), new XElement("CursorMaxY", 128),
                new XElement("AlphaCursorSupport", "true"), new XElement("XorCursorSupportLevel", 2))));
        return "<?xml version='1.0' encoding='utf-8'?>\n" + xml;
    }
}
