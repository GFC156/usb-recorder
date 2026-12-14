using Microsoft.VisualBasic.FileIO;
namespace UsbRecorder;
internal static class RecordingFiles
{
    public static void ValidateDelete(string directory, string outputRoot, bool inUse)
    {
        string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("录像目录已经不存在。");
        var state = Store.Read<SessionState>(Path.Combine(dir, "session.json"));
        if (Store.WorkerAlive(state) || Store.CaptureAlive(state)) throw new InvalidOperationException("正在录制或暂停的录像不能删除，请先停止并保存。");
        if (inUse) throw new InvalidOperationException("这次录像正在播放或导出，请先关闭播放窗口或等待导出完成。");
        foreach (string protectedPath in new[] { Path.GetPathRoot(dir)!, outputRoot, Store.DataRoot, AppContext.BaseDirectory })
        {
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(protectedPath));
            if (dir.Equals(path, StringComparison.OrdinalIgnoreCase) || path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不能删除保存根目录、程序目录或它们的上级目录。请选择某一次录像。");
        }
        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("不能直接删除链接目录，请打开原始录像目录处理。");
    }
    public static void Recycle(string dir, string outputRoot, bool inUse)
    {
        ValidateDelete(dir, outputRoot, inUse);
        FileSystem.DeleteDirectory(Path.GetFullPath(dir), UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
    }
}
