namespace SlicerNet.Core.Session;

/// <summary>会话在运行时读取的应用资源：根目录由宿主给出，引擎不随附这些数据。</summary>
public static class SessionResources
{
    private static volatile string? flushDataDir;

    /// <summary>冲刷实测表目录 <c>&lt;resources&gt;/flush</c>（<see cref="SlicerNet.Core.Config.FlushVolumes"/> 从中读表）；没有资源根时为 null。</summary>
    public static string? FlushDataDir => flushDataDir;

    /// <summary>设应用随附资源的根目录（Worker <c>--resources</c>）；null 表示没有。</summary>
    public static void SetRoot(string? root) => flushDataDir = root is null ? null : System.IO.Path.Combine(root, "flush");
}
