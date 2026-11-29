using System.IO;

namespace WEP.Host.Services;

public static class PromptImageStore
{
    public static async Task<string> SaveAsync(string base64, string workspacePath,
        Func<string, bool> isPathAllowed, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(base64) || base64.Length > 8 * 1024 * 1024)
            throw new ArgumentException("Ảnh vượt quá giới hạn 6 MB.");
        var bytes = Convert.FromBase64String(base64);
        var jpeg = bytes.Length > 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff;
        var png = bytes.Length > 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        if (!jpeg && !png) throw new ArgumentException("Chỉ nhận ảnh JPEG hoặc PNG.");
        var workspace = Path.GetFullPath(workspacePath);
        if (!isPathAllowed(workspace) || !Directory.Exists(workspace))
            throw new ArgumentException("Workspace không hợp lệ hoặc không được phép truy cập.");
        var folder = Path.Combine(workspace, ".wep-attachments");
        Directory.CreateDirectory(folder);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("Thư mục ảnh không được là liên kết.");
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + (jpeg ? ".jpg" : ".png"));
        await File.WriteAllBytesAsync(path, bytes, ct);
        return path;
    }
}
