using System.Globalization;
namespace UsbRecorder;
internal static class CaptureDefaults
{
    public static CaptureMode PreferredMode(IEnumerable<CaptureMode> modes)
    {
        var candidates = modes.Select(mode =>
        {
            string[] size = mode.Size.Split('x');
            int.TryParse(size.ElementAtOrDefault(0), out int width); int.TryParse(size.ElementAtOrDefault(1), out int height);
            double.TryParse(mode.Fps, NumberStyles.Float, CultureInfo.InvariantCulture, out double fps);
            return new { Mode = mode, Width = width, Height = height, Fps = fps };
        }).Where(x => x.Width > 0 && x.Height > 0 && x.Width <= 1920 && x.Height <= 1080 && x.Fps > 0).ToList();
        var smooth = candidates.Where(x => x.Fps >= 24).ToList(); if (smooth.Count > 0) candidates = smooth;
        return candidates.OrderByDescending(x => x.Width * x.Height).ThenByDescending(x => Math.Min(x.Fps, 30))
            .ThenBy(x => x.Mode.Format == "mjpeg" ? 0 : x.Mode.Compressed ? 1 : 2).ThenBy(x => Math.Abs(x.Fps - 30))
            .Select(x => x.Mode).FirstOrDefault() ?? CaptureMode.Auto;
    }
    public static CaptureDevice PreferredAudio(CaptureDevice camera, IEnumerable<CaptureDevice> devices)
    {
        var available = devices.Where(d => d.IsAudio && d.Id.Length > 0).ToList();
        return available.FirstOrDefault(d => d.Name.Contains(camera.Name, StringComparison.OrdinalIgnoreCase)) ?? available.FirstOrDefault() ?? CaptureDevice.Silent;
    }
}
