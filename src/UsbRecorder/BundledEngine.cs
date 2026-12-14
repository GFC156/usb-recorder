using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace UsbRecorder;

internal static class BundledEngine
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("USBR_ENGINE_V1__");
    private static string? engine;
    public static string? Find()
    {
        if (engine is not null && File.Exists(engine)) return engine;
        string? exe = Environment.ProcessPath;
        if (exe is null) return null;
        using var input = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        const int footerSize = 56;
        if (input.Length < footerSize) return null;
        input.Position = input.Length - footerSize;
        var footer = new byte[footerSize]; input.ReadExactly(footer);
        if (!footer.AsSpan(0, 16).SequenceEqual(Magic)) return null;
        long packed = BitConverter.ToInt64(footer, 16);
        if (packed <= 0 || packed > input.Length - footerSize) throw new IOException("内置录像引擎损坏，请重新复制完整的 USB录像助手.exe。");
        string hash = Convert.ToHexString(footer.AsSpan(24, 32));
        string folder = Path.Combine(Store.DataRoot, "engine", hash[..16]);
        string target = Path.Combine(folder, "ffmpeg.exe");
        using var mutex = new Mutex(false, @"Local\USBRecorder.Engine." + hash[..16]);
        bool locked;
        try { locked = mutex.WaitOne(TimeSpan.FromSeconds(60)); } catch (AbandonedMutexException) { locked = true; }
        if (!locked) throw new IOException("录像引擎正在准备，请稍后重新打开。");
        try
        {
            if (Valid(target, hash)) return engine = target;
            Directory.CreateDirectory(folder);
            using var slice = new SliceStream(input, input.Length - footerSize - packed, packed);
            using var zip = new ZipArchive(slice, ZipArchiveMode.Read, true);
            var entry = zip.GetEntry("ffmpeg.exe") ?? throw new IOException("内置录像引擎不完整。");
            string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var source = entry.Open())
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { source.CopyTo(output); output.Flush(true); }
                if (!Valid(temp, hash)) throw new IOException("内置录像引擎校验失败。");
                foreach (string name in new[] { "FFmpeg-LICENSE.txt", "THIRD-PARTY.md", "dotnet-LICENSE.txt", "dotnet-ThirdPartyNotices.txt" })
                    if (zip.GetEntry(name) is { } notice)
                        using (var source = notice.Open())
                        using (var output = File.Create(Path.Combine(folder, name))) source.CopyTo(output);
                File.Move(temp, target, true);
            }
            finally { try { File.Delete(temp); } catch { } }
            return engine = target;
        }
        finally { mutex.ReleaseMutex(); }
    }
    private static bool Valid(string file, string hash)
    {
        try { using var stream = File.OpenRead(file); return Convert.ToHexString(SHA256.HashData(stream)) == hash; } catch { return false; }
    }
    public static string Notices()
    {
        string? path = Find();
        if (path is null) return "开发版本使用外部录像引擎。";
        string folder = Path.GetDirectoryName(path)!;
        return string.Join("\r\n\r\n", Directory.EnumerateFiles(folder).Where(f => !f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).Select(f => Path.GetFileName(f) + "\r\n" + File.ReadAllText(f)));
    }
    private sealed class SliceStream(Stream source, long start, long length) : Stream
    {
        private long position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            source.Position = start + position;
            int read = source.Read(buffer, offset, (int)Math.Min(count, length - position)); position += read; return read;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            long next = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, _ => length + offset };
            if (next < 0 || next > length) throw new IOException("无效的引擎数据位置。");
            return position = next;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
