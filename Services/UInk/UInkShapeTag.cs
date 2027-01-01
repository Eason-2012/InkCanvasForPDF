using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Ink;

namespace InkCanvasForPDF.Services.UInk;

/// <summary>图形标记内容（Stroke 自定义属性解析结果）。</summary>
public readonly struct UInkShapeTagInfo
{
    public readonly int Mode;
    public readonly string? Group;
    public readonly int PartIndex;
    public readonly int PartCount;

    public UInkShapeTagInfo(int mode, string? group, int partIndex, int partCount)
    {
        Mode = mode;
        Group = group;
        PartIndex = partIndex;
        PartCount = partCount;
    }
}

/// <summary>UInk 导出用的图形标记：存在 Stroke 的自定义数据里（WPF 的 Stroke.AddPropertyData 随 ISF 一并保存，
/// 故 InkStoreService.Serialize/Deserialize 自动往返，无需改库）。
/// 值格式：<c>v1;mode;group;partIndex;partCount</c>。
/// mode = 图形工具 drawingShapeMode（1..25）或墨迹纠正类别（Recognize* 101+）；
/// group = 同一次形状提交的组标识（同组的虚线拆段/多部件合并导出）；partIndex 为组内序号。</summary>
public static class UInkShapeTag
{
    /// <summary>自定义属性键（固定 GUID，避免与其他软件冲突）。</summary>
    public static readonly Guid PropertyId = new("62f3f0d4-7c5a-4d0b-9e2f-1a4c8b6d7e01");

    // 墨迹纠正类别（避开 1..25 图形工具 mode）
    public const int RecognizeCircle = 101;
    public const int RecognizeEllipse = 102;
    public const int RecognizeTriangle = 103;
    public const int RecognizeRectangle = 104;
    public const int RecognizeSquare = 105;
    public const int RecognizeDiamond = 106;
    public const int RecognizeParallelogram = 107;
    public const int RecognizeQuadrilateral = 108;
    public const int RecognizeTrapezoid = 109;
    public const int RecognizeLine = 110;

    public static string NewGroup() => Guid.NewGuid().ToString("N");

    public static void Mark(Stroke stroke, int mode, string? group = null, int partIndex = 0, int partCount = 1)
    {
        if (stroke == null || mode <= 0) return;
        if (string.IsNullOrEmpty(group)) group = "-";
        string value = string.Create(CultureInfo.InvariantCulture, $"v1;{mode};{group};{partIndex};{partCount}");
        if (stroke.ContainsPropertyData(PropertyId))
            stroke.RemovePropertyData(PropertyId);
        stroke.AddPropertyData(PropertyId, value);
    }

    /// <summary>给一次形状提交生成的全部笔画打同一组标记（同 group、按顺序 partIndex）。</summary>
    public static void MarkAll(IEnumerable<Stroke> strokes, int mode, string? group = null)
    {
        if (strokes == null || mode <= 0) return;
        var list = new List<Stroke>();
        foreach (Stroke s in strokes) list.Add(s);
        if (list.Count == 0) return;
        string g = string.IsNullOrEmpty(group) ? NewGroup() : group!;
        for (int i = 0; i < list.Count; i++)
            Mark(list[i], mode, g, i, list.Count);
    }

    public static bool TryParse(Stroke? stroke, out UInkShapeTagInfo tag)
    {
        tag = default;
        if (stroke == null || !stroke.ContainsPropertyData(PropertyId)) return false;
        return TryParse(stroke.GetPropertyData(PropertyId) as string, out tag);
    }

    public static bool TryParse(string? text, out UInkShapeTagInfo tag)
    {
        tag = default;
        if (string.IsNullOrEmpty(text)) return false;
        string[] parts = text.Split(';');
        if (parts.Length != 5 || parts[0] != "v1") return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mode) || mode <= 0) return false;
        string? group = parts[2] == "-" ? null : parts[2];
        if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) || index < 0) return false;
        if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count <= 0 || index >= count) return false;
        tag = new UInkShapeTagInfo(mode, group, index, count);
        return true;
    }

    public static bool IsRecognizeMode(int mode) => mode >= RecognizeCircle && mode <= RecognizeLine;
}
