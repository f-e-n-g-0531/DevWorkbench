using System.IO;
using System.Text.Json.Nodes;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class WindowLayoutChecks
{
    internal static void Verify(string root)
    {
        var preferences = new DesktopPreferences(new HostProfile(root));
        var path = Path.Combine(root, "desktop-window-layout.json");
        var layout = new WindowLayout(0, 0, 1200, 810, false, new WindowMonitor("Display", null, 0, 0));
        preferences.RememberWindowLayout(layout);
        if (preferences.ReadWindowLayout() != layout)
            throw new InvalidOperationException("Window layout did not round-trip.");

        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var monitor = json["Monitor"]!.AsObject();
        json.Remove("Monitor");
        File.WriteAllText(path, json.ToJsonString());
        if (preferences.ReadWindowLayout() != (layout with { Monitor = null }))
            throw new InvalidOperationException("Legacy layout without a monitor was rejected.");

        monitor.Remove("DevicePath");
        json["Monitor"] = monitor;
        File.WriteAllText(path, json.ToJsonString());
        if (preferences.ReadWindowLayout() is not null)
            throw new InvalidOperationException("Incomplete monitor data was accepted.");

        json.Remove("Monitor");
        json.Remove("Maximized");
        File.WriteAllText(path, json.ToJsonString());
        if (preferences.ReadWindowLayout() is not null)
            throw new InvalidOperationException("Incomplete window layout was accepted.");
    }
}
