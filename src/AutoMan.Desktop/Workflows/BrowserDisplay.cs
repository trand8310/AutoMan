using System.Globalization;
using System.Text.Json;
using System.Windows;
using AutoMan.Desktop.Browser;

namespace AutoMan.Desktop.Workflows;

internal readonly record struct BrowserDisplay(int Width, int Height, float Scale)
{
    public static BrowserDisplay Resolve(JsonElement? device, BrowserOptions settings)
    {
        var fallback = new BrowserDisplay(settings.Width, settings.Height, settings.DeviceScaleFactor);
        if (!settings.UseDevice || device is not { } profile) return fallback;

        // Some interfaces return a single sample as {data: [{...}]} or {device: {...}}.
        for (var depth = 0; depth < 4; depth++)
        {
            if (profile.ValueKind == JsonValueKind.Array && profile.GetArrayLength() > 0)
                profile = profile[0];
            else if (Field(profile, "data", "device", "dev") is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } nested)
                profile = nested;
            else break;
        }

        var viewport = Field(profile, "viewport");
        var dpr = Number(Field(profile, "deviceScaleFactor", "dpr", "ratio"));
        var hasScale = dpr is > 0 and <= 10 && (float)dpr > 0;
        var scale = hasScale ? (float)dpr : fallback.Scale;
        var width = Number(Field(profile, "cssWidth"));
        var height = Number(Field(profile, "cssHeight"));
        if (width == 0 && height == 0)
        {
            var dimensions = viewport.ValueKind == JsonValueKind.Object ? viewport : profile;
            width = Number(Field(dimensions, "width"));
            height = Number(Field(dimensions, "height"));
        }
        // Legacy sw/sh are physical pixels. Do not treat them as CSS pixels without a supplied ratio.
        if (width == 0 && height == 0 && hasScale)
        {
            width = Math.Round(Number(Field(profile, "sw")) / dpr, MidpointRounding.AwayFromZero);
            height = Math.Round(Number(Field(profile, "sh")) / dpr, MidpointRounding.AwayFromZero);
        }
        return width is >= 1 and <= 16384 && height is >= 1 and <= 16384 &&
               double.IsInteger(width) && double.IsInteger(height)
            ? new((int)width, (int)height, scale)
            : fallback with { Scale = scale };
    }

    // Window placement is in desktop units. The context keeps its requested CSS viewport
    // even if the work area cannot accommodate the full browser window.
    public IEnumerable<string> WindowArguments(bool tile, int consumerId)
    {
        var area = SystemParameters.WorkArea;
        var width = Math.Max(1, Math.Min((int)area.Width, Math.Max(420, Width + 16)));
        var height = Math.Max(1, Math.Min((int)area.Height, Height + 88));
        yield return $"--window-size={width},{height}";
        if (!tile) yield break;
        var columns = Math.Max(1, (int)area.Width / width);
        var rows = Math.Max(1, (int)area.Height / height);
        var slot = Math.Max(0, consumerId - 1);
        var x = (int)area.Left + slot % columns * width;
        var y = (int)area.Top + slot / columns % rows * height;
        yield return $"--window-position={x},{y}";
    }

    private static JsonElement Field(JsonElement obj, params string[] keys)
    {
        if (obj.ValueKind != JsonValueKind.Object) return default;
        foreach (var key in keys)
            foreach (var field in obj.EnumerateObject())
                if (field.Name.Equals(key, StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind != JsonValueKind.Null)
                    return field.Value;
        return default;
    }

    private static double Number(JsonElement field) => field.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
        double.TryParse(field.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
        double.IsFinite(value) ? value : 0;
}
