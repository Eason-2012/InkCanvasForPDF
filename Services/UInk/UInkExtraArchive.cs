using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace InkCanvasForPDF.Services.UInk;

/// <summary>UInk 资源包（filename.uink.extra ZIP）读写与安全限制（EXTRA-1..17）。</summary>
public static class UInkExtraArchive
{
    public const int MaxEntries = 512;
    public const long MaxEntryUncompressed = 64L << 20;
    public const long MaxTotalUncompressed = 128L << 20;
    public const long MaxCompressionRatio = 100;

    /// <summary>资源路径规范化与校验：NFC、'/' 分隔、相对路径、无 . / .. / 空段（EXTRA-3/4）。</summary>
    public static string? NormalizeEntryPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 512) return null;
        foreach (char c in path)
        {
            if (c == '\\' || c < 0x20 || c == 0x7f || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                return null;
        }
        if (path[0] == '/' || path[path.Length - 1] == '/') return null;
        string norm;
        try { norm = path.Normalize(NormalizationForm.FormC); }
        catch { return null; }
        foreach (var seg in norm.Split('/'))
        {
            if (seg.Length == 0 || seg == "." || seg == "..") return null;
        }
        return norm;
    }

    /// <summary>写 ZIP 资源包（路径规范化；非法路径跳过）。</summary>
    public static void WriteArchive(Stream output, IReadOnlyDictionary<string, byte[]> entries)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var kv in entries)
        {
            string? name = NormalizeEntryPath(kv.Key);
            if (name == null || kv.Value == null) continue;
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var es = entry.Open();
            es.Write(kv.Value, 0, kv.Value.Length);
        }
    }

    /// <summary>安全读取资源包（不解压到磁盘、流式累计预算；异常/超限返回 null 并按需记诊断）。</summary>
    public static Dictionary<string, byte[]>? TryReadArchive(string extraPath, Action<string>? note = null)
    {
        try
        {
            if (!File.Exists(extraPath)) return null;
            using var fs = new FileStream(extraPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            if (zip.Entries.Count > MaxEntries)
            {
                note?.Invoke("EXTRA-7");
                return null;
            }
            var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var bad = new HashSet<string>(StringComparer.Ordinal);
            long total = 0;
            var buf = new byte[81920];
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;   // 目录条目
                string? name = NormalizeEntryPath(entry.FullName);
                if (name == null) { note?.Invoke("EXTRA-4"); continue; }
                if (bad.Contains(name)) continue;
                if (result.ContainsKey(name))
                {
                    // EXTRA-5：规范化后重名 → 相关资源一律不可用
                    result.Remove(name);
                    bad.Add(name);
                    note?.Invoke("EXTRA-5");
                    continue;
                }
                if (entry.Length < 0 || entry.Length > MaxEntryUncompressed || total + entry.Length > MaxTotalUncompressed)
                {
                    note?.Invoke("EXTRA-8");
                    continue;
                }
                if (entry.Length > 0 && entry.CompressedLength > 0 &&
                    entry.Length > entry.CompressedLength * MaxCompressionRatio)
                {
                    note?.Invoke("EXTRA-8");
                    continue;
                }
                try
                {
                    using var es = entry.Open();
                    using var ms = new MemoryStream((int)Math.Min(Math.Max(entry.Length, 0), 16L << 20));
                    long read = 0;
                    bool exceeded = false;
                    int n;
                    while ((n = es.Read(buf, 0, buf.Length)) > 0)
                    {
                        read += n;
                        if (read > MaxEntryUncompressed || total + read > MaxTotalUncompressed)
                        {
                            exceeded = true;
                            break;
                        }
                        ms.Write(buf, 0, n);
                    }
                    if (exceeded) { note?.Invoke("EXTRA-8"); continue; }
                    total += read;
                    result[name] = ms.ToArray();
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or InvalidOperationException or ArgumentException)
                {
                    note?.Invoke("EXTRA-10");
                }
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            note?.Invoke("EXTRA-10");
            return null;
        }
    }
}
