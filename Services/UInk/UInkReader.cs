using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MessagePack;

namespace InkCanvasForPDF.Services.UInk;

public enum UInkReadStatus { Ok, Rejected, Recovered }

public sealed class UInkReadResult
{
    public UInkReadStatus Status;
    public UInkDocument? Document;
    public ushort? Version;
    public bool LimitExceeded;
    public int SkippedBlocks;
    public int UnknownBlocks;
    public long? FailureOffset;
    public readonly List<string> Notes = new();
    public readonly HashSet<string> NoteKinds = new(StringComparer.Ordinal);
    internal int Offset;
    private const int MaxNotes = 256;

    public void Note(string rule, bool loss = true)
    {
        NoteKinds.Add(rule);
        if (Notes.Count < MaxNotes) Notes.Add(rule);
    }

    public void Skip(string rule)
    {
        SkippedBlocks++;
        Note(rule);
    }
}

/// <summary>损坏/畸形输入可能触发的字段级异常集合（统一按容错规则处理，避免未捕获异常中断读取）。</summary>
internal static class UInkErrors
{
    internal static bool IsFieldError(Exception ex) =>
        ex is UInkFieldException or MessagePackSerializationException or InvalidOperationException
           or ArgumentException or OverflowException or FormatException or EndOfStreamException;
}

internal enum UInkFrame { Complete, Truncated, Malformed, LimitExceeded }

/// <summary>有界 MessagePack 帧扫描（FILE-16/17：只从已知边界推进，不在损坏处搜索）。</summary>
internal static class UInkBlockScanner
{
    internal const int MaxFile = 128 << 20, MaxObject = 32 << 20, MaxString = 8 << 20;
    internal const int MaxContainer = 1_000_000, MaxDepth = 32, MaxPoints = 4_000_000;

    internal static UInkFrame Scan(ReadOnlySpan<byte> bytes, out int length)
    {
        Span<int> remaining = stackalloc int[MaxDepth + 1];
        int depth = 0;
        remaining[0] = 1;
        length = 0;
        while (depth >= 0)
        {
            if (remaining[depth]-- == 0) { depth--; continue; }
            if (length >= MaxObject) return UInkFrame.LimitExceeded;
            if (length == bytes.Length) return UInkFrame.Truncated;
            byte code = bytes[length++];
            if (code < 0x80 || code >= 0xe0) continue;

            int children = 0, prefix = 0;
            uint payload = 0;
            if (code < 0x90) children = 2 * (code & 15);
            else if (code < 0xa0) children = code & 15;
            else if (code < 0xc0) payload = (uint)(code & 31);
            else switch (code)
            {
                case 0xc0: case 0xc2: case 0xc3: continue;
                case 0xc1: return UInkFrame.Malformed;
                case 0xcc: case 0xd0: payload = 1; break;
                case 0xcd: case 0xd1: payload = 2; break;
                case 0xce: case 0xd2: case 0xca: payload = 4; break;
                case 0xcf: case 0xd3: case 0xcb: payload = 8; break;
                case 0xd4: case 0xd5: case 0xd6: case 0xd7: case 0xd8:
                    payload = 1u + (1u << (code - 0xd4)); break;
                case 0xc4: case 0xc7: case 0xd9: prefix = 1; break;
                case 0xc5: case 0xc8: case 0xda: case 0xdc: case 0xde: prefix = 2; break;
                default: prefix = 4; break;
            }
            if (prefix != 0)
            {
                if (length + prefix > MaxObject) return UInkFrame.LimitExceeded;
                if (bytes.Length - length < prefix) return UInkFrame.Truncated;
                var header = bytes.Slice(length, prefix);
                uint count = prefix == 1 ? header[0] : prefix == 2 ?
                    BinaryPrimitives.ReadUInt16BigEndian(header) : BinaryPrimitives.ReadUInt32BigEndian(header);
                length += prefix;
                if (code >= 0xdc)
                {
                    if (count > MaxContainer) return UInkFrame.LimitExceeded;
                    children = (int)count * (code >= 0xde ? 2 : 1);
                }
                else
                {
                    if (count > MaxObject || (code >= 0xd9 && count > MaxString)) return UInkFrame.LimitExceeded;
                    payload = count + (code >= 0xc7 && code <= 0xc9 ? 1u : 0u);
                }
            }
            if (length + (long)payload > MaxObject) return UInkFrame.LimitExceeded;
            if (payload > bytes.Length - length) return UInkFrame.Truncated;
            length += (int)payload;
            if (depth == MaxDepth && (code < 0xa0 || code >= 0xdc)) return UInkFrame.LimitExceeded;
            if (children > 0) remaining[++depth] = children;
        }
        return UInkFrame.Complete;
    }
}

/// <summary>UInk 主文件读取器：Header 校验、注册表、Canvas 分组（同键后者覆盖）、容错跳过/截断恢复。</summary>
public static class UInkReader
{
    private const int MaxTopLevelObjects = 250_000, MaxCanvasRecords = 16_384;

    public static UInkReadResult ReadFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length > UInkBlockScanner.MaxFile) return Reject("file-limit");
            var bytes = new byte[(int)fs.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int n = fs.Read(bytes, offset, bytes.Length - offset);
                if (n == 0) return Reject("IO");
                offset += n;
            }
            return Read(bytes);
        }
        catch (IOException) { return Reject("IO"); }
        catch (UnauthorizedAccessException) { return Reject("IO"); }
    }

    private static UInkReadResult Reject(string rule, bool limit = false)
    {
        var r = new UInkReadResult { Status = UInkReadStatus.Rejected, LimitExceeded = limit, FailureOffset = 0 };
        r.Note(rule);
        return r;
    }

    public static UInkReadResult Read(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            return ReadCore(bytes);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 兜底：任何未预期的损坏输入都不向外抛异常（按不可恢复损坏拒绝，不崩溃）
            var r = new UInkReadResult { Status = UInkReadStatus.Rejected };
            r.Note("FILE-17");
            return r;
        }
    }

    private static UInkReadResult ReadCore(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > UInkBlockScanner.MaxFile) return Reject("file-limit", true);
        var result = new UInkReadResult();
        var decoder = new UInkDecoder(result);
        var reader = new MessagePackReader(bytes);
        var winners = new Dictionary<(string, string, string, uint), UInkCanvasRecord>();
        UInkCanvasRecord? current = null;
        int ordinal = 0, canvasCount = 0;
        while (!reader.End)
        {
            int offset = (int)reader.Consumed;
            result.Offset = offset;
            if (ordinal == MaxTopLevelObjects)
            {
                result.Note("object-count-limit");
                result.Status = UInkReadStatus.Recovered;
                break;
            }
            var frame = UInkBlockScanner.Scan(bytes.Span.Slice(offset), out int length);
            if (frame != UInkFrame.Complete)
            {
                result.FailureOffset = offset;
                result.LimitExceeded = frame == UInkFrame.LimitExceeded;
                result.Status = UInkReadStatus.Recovered;
                result.Note(frame == UInkFrame.Truncated ? "FILE-16" : result.LimitExceeded ? "frame-limit" : "FILE-17");
                break;
            }
            var raw = new UInkValue(reader.ReadRaw(length).First);
            try
            {
                if (ordinal == 0)
                {
                    var header = decoder.Header(raw);
                    result.Document = new UInkDocument { Header = header };
                    result.Version = header.Version;
                    if (header.Version != 11) result.Note(header.Version == 10 ? "VER-5" : "VER-4", false);
                }
                else
                {
                    int type;
                    try { type = decoder.Type(raw); }
                    catch (Exception ex) when (UInkErrors.IsFieldError(ex)) { type = -1; }
                    switch (type)
                    {
                        case 0:
                            result.Skip("FILE-1");
                            break;
                        case 1:
                            if (ordinal == 1 && result.Document != null)
                            {
                                try { result.Document.HeaderExtension = decoder.Extension(raw); }
                                catch (Exception ex) when (UInkErrors.IsFieldError(ex)) { result.Skip(ex is UInkDuplicateKey ? "TYPE-7" : "FILE-19"); }
                            }
                            else result.Skip("HEXT-1");
                            break;
                        case 2:
                            current = null;
                            if (canvasCount == MaxCanvasRecords)
                            {
                                result.Note("canvas-count-limit");
                                result.Status = UInkReadStatus.Recovered;
                                break;
                            }
                            canvasCount++;
                            {
                                var canvas = decoder.Canvas(raw);
                                var ext = result.Document!.HeaderExtension;
                                string wsKey = RegistryKey(canvas.WorkspaceGuid, ext?.Workspaces != null && ext.Workspaces.Count > 0, ordinal, result);
                                string devKey = RegistryKey(canvas.DeviceGuid, ext?.Devices != null && ext.Devices.Count > 0, ordinal, result);
                                canvas.StreamOrdinal = ordinal;
                                var rec = new UInkCanvasRecord { Canvas = canvas, StreamOrdinal = ordinal };
                                var key = (wsKey, devKey, canvas.PageGuid, canvas.LayerIndex);
                                if (winners.ContainsKey(key)) result.Note("FILE-8", false);
                                winners[key] = rec;
                                current = rec;
                            }
                            break;
                        case 3:
                        case 4:
                        case 5:
                        case 6:
                            if (current == null) { result.Skip("FILE-4"); break; }
                            try
                            {
                                var block = decoder.Content(type, raw);
                                if (block != null)
                                {
                                    block.StreamOrdinal = ordinal;
                                    current.Blocks.Add(block);
                                }
                            }
                            catch (UInkBudgetException)
                            {
                                result.Note("point-limit");
                                result.Status = UInkReadStatus.Recovered;
                            }
                            catch (Exception ex) when (UInkErrors.IsFieldError(ex))
                            {
                                result.Skip(ex is UInkDuplicateKey ? "TYPE-7" : "FILE-19");
                            }
                            break;
                        case -1:
                            result.Skip("FILE-19");
                            break;
                        default:
                            result.UnknownBlocks++;
                            result.Skip("TYPE-9");
                            break;
                    }
                }
            }
            catch (UInkBudgetException)
            {
                result.Note("registry-limit");
                result.Status = UInkReadStatus.Recovered;
                break;
            }
            catch (Exception ex) when (UInkErrors.IsFieldError(ex))
            {
                if (ordinal == 0)
                {
                    result.Status = UInkReadStatus.Rejected;
                    result.Note(ex is UInkDuplicateKey ? "TYPE-7" : "HDR-2");
                    break;
                }
                result.Skip(ex is UInkDuplicateKey ? "TYPE-7" : "FILE-19");
            }
            if (result.Status == UInkReadStatus.Recovered && result.Document == null) break;
            ordinal++;
        }
        if (result.Document == null)
        {
            result.Status = UInkReadStatus.Rejected;
            result.Note("HDR-2", false);
            return result;
        }
        result.Document.Canvases = winners.Values.OrderBy(c => c.StreamOrdinal).ToList();
        if (result.Status != UInkReadStatus.Recovered) result.Status = UInkReadStatus.Ok;
        return result;
    }

    private static string RegistryKey(string id, bool explicitRegistry, int ordinal, UInkReadResult result)
    {
        if (!explicitRegistry)
        {
            if (id.Length > 0) result.Note("HEXT-4", false);
            return "";
        }
        if (id.Length > 0) return id;
        result.Note("CANVAS-24");
        return "#" + ordinal;
    }
}
