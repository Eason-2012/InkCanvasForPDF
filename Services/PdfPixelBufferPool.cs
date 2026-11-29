namespace InkCanvasForPDF.Services;

/// <summary>页面渲染输出像素缓冲复用池（借鉴 KillerPDF PdfEncodingBufferPool）：
/// 每次渲染都新建 byte[]（1080p 一页 ≈20MB）会持续产生大对象堆垃圾，改为在并发渲染间共享备用缓冲。
/// 按渲染并发数保留多块（渲染并发 2..4），总保留字节受上限约束，避免池本身变成新占用。</summary>
internal static class PdfPixelBufferPool
{
    private const long MaximumRetainedBytes = 64L * 1024 * 1024;

    // 与 PdfRenderService 的渲染并发同公式：并发渲染时各自能拿到一块，不必每次重新分配 ≈20MB
    private static readonly int MaxRetainedBlocks = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

    private static readonly object Sync = new();
    private static readonly List<byte[]> Spares = new();

    /// <summary>取一块至少 minimumLength 字节的缓冲：best-fit 命中备用块则取走，否则新建。
    /// 用 <see cref="System.GC.AllocateUninitializedArray{T}(int)"/> 跳过清零——调用方（PDFium）
    /// 会先 FillRect 铺白底再绘制，旧内容不会被读到。</summary>
    internal static byte[] Rent(int minimumLength)
    {
        if (minimumLength <= 0)
            return Array.Empty<byte>();
        lock (Sync)
        {
            int best = -1;
            for (int i = 0; i < Spares.Count; i++)
            {
                if (Spares[i].Length < minimumLength)
                    continue;
                if (best < 0 || Spares[i].Length < Spares[best].Length)
                    best = i;
            }
            if (best >= 0)
            {
                var hit = Spares[best];
                Spares.RemoveAt(best);
                return hit;
            }
        }
        return System.GC.AllocateUninitializedArray<byte>(minimumLength);
    }

    /// <summary>归还缓冲：单块超上限直接丢弃；总保留字节超上限或块数已满时不再回收。</summary>
    internal static void Return(byte[] buffer)
    {
        if (buffer.Length == 0 || buffer.Length > MaximumRetainedBytes)
            return;
        lock (Sync)
        {
            if (Spares.Count >= MaxRetainedBlocks)
                return;
            long total = 0;
            foreach (var b in Spares)
                total += b.Length;
            if (total + buffer.Length > MaximumRetainedBytes)
                return;
            Spares.Add(buffer);
        }
    }
}
