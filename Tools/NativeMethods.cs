namespace SharpAgent.Tools;

public static class KnownFolders
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out string pszPath);

    public static string Downloads { get; } = GetDownloads();

    static string GetDownloads()
    {
        try
        {
            if (SHGetKnownFolderPath(new("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out var path) == 0 &&
                !string.IsNullOrEmpty(path)) return path;
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }
}
