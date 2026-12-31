using System;
using System.Collections.Generic;

namespace InkCanvasForPDF.Services.UInk;

// ════════════════════════════════════════════════════════════════
// UInk 1.1（Header.version = 11）数据模型
// 参照 UInk 1.1 规范与 community/Ink Canvas/UInk 的权威实现（PR）。
// ════════════════════════════════════════════════════════════════

public enum UInkBlockType : ushort
{
    Header = 0,
    HeaderExtension = 1,
    Canvas = 2,
    Ink = 3,
    Media = 4,
    Shape = 5,
    Clear = 6,
}

public enum UInkInkType : int
{
    Erase = 0,
    Pen = 1,
    Highlighter = 2,
    AdvancedHighlighter = 3,
}

public enum UInkShapeType : int
{
    Line = 0,
    Polyline = 1,
    Rectangle = 2,
    Square = 3,
    Ellipse = 4,
    Circle = 5,
    Polygon = 6,
}

public enum UInkWorkspaceType : int
{
    ScreenAnnotation = 0,
    Whiteboard = 1,
    Presentation = 2,
}

public enum UInkDeviceType : int
{
    Display = 0,
    Window = 1,
}

public enum UInkFillType : int
{
    Solid = 0,
}

/// <summary>内容块基类：contentId / undoId 与流内位置。</summary>
public abstract class UInkBlock
{
    public uint ContentId;
    public uint UndoId;
    internal int StreamOrdinal;
}

// ────────────────────────── Header ──────────────────────────

public sealed class UInkHeader
{
    public ushort Type = (ushort)UInkBlockType.Header;
    public ushort Version = 11;
    public string Guid = "";
    public uint DeviceNum;
    public uint WorkspaceNum;
    public uint PageNum;
    public ulong Time;
}

public sealed class UInkHeaderExtension
{
    public string? Name;
    public string? Explanation;
    public List<UInkDevice>? Devices;
    public List<UInkWorkspace>? Workspaces;
    public Dictionary<string, string>? Extra;
}

public sealed class UInkHardware
{
    public string? Name;
    public string? Id;
    public Dictionary<string, string>? Identifiers;
    public uint? PhysicalWidth;
    public uint? PhysicalHeight;
    public float? ScaleFactor;
}

public sealed class UInkDevice
{
    public string Guid = "";
    public int DeviceType = (int)UInkDeviceType.Display;
    public string? Name;
    public UInkHardware? Hardware;
    public Dictionary<string, string>? Extra;

    // Display（deviceType = 0）
    public int DisplayX;
    public int DisplayY;
    public uint DisplayWidth;
    public uint DisplayHeight;

    // Window（deviceType = 1）
    public string? ParentDeviceGuid;
    public float WindowX;
    public float WindowY;
    public float WindowWidth;
    public float WindowHeight;
    public uint ZIndex;
}

public sealed class UInkWorkspace
{
    public string Guid = "";
    public int WorkspaceType = (int)UInkWorkspaceType.ScreenAnnotation;
    public string? Name;
    public string? ParentWorkspaceGuid;
    public string? HostId;
    public uint? CurrentPageIndex;
    public Dictionary<string, string>? Extra;
}

public sealed class UInkViewport
{
    public float X;
    public float Y;
    public float Scale = 1f;
}

public sealed class UInkBackground
{
    public UInkColor Color = new();
    public int? Pattern;
}

public sealed class UInkCanvas
{
    public string WorkspaceGuid = "";
    public string DeviceGuid = "";
    public string PageGuid = "";
    public uint PageIndex;
    public uint PageNumber;
    public uint LayerIndex;
    public uint LayerNumber;
    public UInkViewport? Viewport;
    public UInkBackground? Background;
    public int? PageState;
    public int? PageKind;
    public int? Binding;
    public int? SlideId;
    public Dictionary<string, string>? Extra;

    internal int StreamOrdinal;
}

// ────────────────────────── Color ──────────────────────────

public sealed class UInkColor
{
    public uint Fallback;                   // 0xRRGGBB
    public string? Space;                   // srgb / scrgb
    public float[]? Components;             // 长度 3
}

// ────────────────────────── Ink ──────────────────────────

public readonly struct UInkPoint
{
    public readonly float X, Y, Width;
    public UInkPoint(float x, float y, float width) => (X, Y, Width) = (x, y, width);
}

public sealed class UInkNib
{
    public int Shape;
    public int Orientation;
    public float? Aspect;
}

public sealed class UInkInk : UInkBlock
{
    public int InkType = (int)UInkInkType.Pen;
    public UInkColor Color = new();
    public float Opacity = 1f;
    public int Texture;
    public UInkPoint[] Points = Array.Empty<UInkPoint>();
    public UInkNib? Nib;
    public int? Cap;
    public bool RenderOnlyWhenLatest;
    public Dictionary<string, string>? Extra;
}

// ────────────────────────── Shape ──────────────────────────

public readonly struct UInkShapePoint
{
    public readonly float X, Y;
    public UInkShapePoint(float x, float y) => (X, Y) = (x, y);
}

public abstract class UInkShapeGeometry { }

public sealed class UInkLineGeometry : UInkShapeGeometry
{
    public List<UInkShapePoint> Points = new();
}

public sealed class UInkRectGeometry : UInkShapeGeometry
{
    public float CenterX, CenterY, Width, Height;
    public float? Rotation;                 // 弧度，顺时针为正
    public float? CornerRadiusX, CornerRadiusY;   // 仅 Rectangle
}

public sealed class UInkSquareGeometry : UInkShapeGeometry
{
    public float CenterX, CenterY, Size;
    public float? Rotation;
}

public sealed class UInkCircleGeometry : UInkShapeGeometry
{
    public float CenterX, CenterY, Radius;
}

public sealed class UInkStroke
{
    public UInkColor Color = new();
    public float Opacity = 1f;
    public float Width;
    public List<float>? DashArray;
    public float? DashOffset;
    public int? LineCap;
    public int? LineJoin;
    public int? StartMarker;
    public int? EndMarker;
}

public sealed class UInkFill
{
    public int FillType = (int)UInkFillType.Solid;
    public UInkColor Color = new();
    public float Opacity = 1f;
}

public sealed class UInkShapeObject
{
    public string? Id;
    public string? Ref;
    public string? Preset;
    public ulong Revision;
    public uint PartCount;
    public uint PartIndex;
    public float[]? Transform;
}

public sealed class UInkShape : UInkBlock
{
    public int ShapeType;
    public UInkShapeGeometry? Geometry;
    public UInkStroke? Stroke;
    public UInkFill? Fill;
    public UInkShapeObject? Object;
    public bool RenderOnlyWhenLatest;
    public Dictionary<string, string>? Extra;
}

// ────────────────────────── Media / Clear ──────────────────────────

public sealed class UInkCrop
{
    public float X, Y, Width, Height;
}

public sealed class UInkMedia : UInkBlock
{
    public string Path = "";
    public string MimeType = "";
    public float? Width;
    public float? Height;
    public float[]? Transform;              // [a,b,c,d,e,f]，缺省单位矩阵
    public float? Opacity;
    public int? Fit;
    public UInkCrop? Crop;
    public uint? PageCount;
    public uint? PageIndex;
    public bool Autoplay;
    public bool Loop;
    public float? Volume;
    public double? StartTime;
    public float? PlaybackRate;
    public Dictionary<string, string>? Extra;

    public static bool IsVisualMime(string? mime) => mime != null &&
        (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
         mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
         mime.Equals("application/pdf", StringComparison.OrdinalIgnoreCase));

    public static float[] IdentityMatrix() => new float[] { 1, 0, 0, 1, 0, 0 };
}

public sealed class UInkClear : UInkBlock
{
    public Dictionary<string, string>? Extra;
}

// ────────────────────────── Document ──────────────────────────

public sealed class UInkCanvasRecord
{
    public UInkCanvas Canvas = new();
    public List<UInkBlock> Blocks = new();
    internal int StreamOrdinal;
}

public sealed class UInkDocument
{
    public UInkHeader Header = new();
    public UInkHeaderExtension? HeaderExtension;
    public List<UInkCanvasRecord> Canvases = new();
}
