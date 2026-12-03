using System.IO;
using System.Text;
using System.Text.Json;

namespace IslandX.Core;

/// <summary>
/// 原子文件写入与损坏配置备份辅助类。
/// 写盘一律先写同目录唯一临时文件再原子覆盖，避免中途崩溃或断电留下半截 JSON。
/// </summary>
internal static class AtomicFile
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static void WriteText(string path, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, content, Utf8NoBom);
            File.Move(tmp, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch
            {
            }
            throw;
        }
    }

    public static void WriteJson<T>(string path, T value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var json = JsonSerializer.Serialize(value, options);
        WriteText(path, json);
    }

    public static string? BackupCorrupt(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath)) return null;

            var backupPath = fullPath + ".corrupt";
            if (File.Exists(backupPath))
            {
                var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
                var candidate = $"{fullPath}.{stamp}.corrupt";
                backupPath = File.Exists(candidate)
                    ? $"{fullPath}.{stamp}.{Guid.NewGuid():N}.corrupt"
                    : candidate;
            }

            File.Copy(fullPath, backupPath, overwrite: true);
            return backupPath;
        }
        catch
        {
            return null;
        }
    }
}
