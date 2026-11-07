using System.Buffers.Binary;
using System.Text.Json;

namespace MystiaStewardCompanion.Worker;

/// <summary>
/// 标准输入/输出上的长度前缀协议：总长度、头长度、JSON头、段数、各段长度及正文均为小端。
/// 长度先验证再分配，读写支持取消；stdout 只允许本协议，诊断不能插入其中破坏帧边界。
/// 本限制是单条消息边界，候选缓存仍独立执行原32项/32MiB预算。
/// </summary>
public static class WorkerWireProtocol
{
    public const int Version = 1;
    public const int MaximumFrameBytes = 128 * 1024 * 1024;
    public const int MaximumHeaderBytes = 64 * 1024;
    public const int MaximumSections = 8;
    public const int MaximumSectionBytes = 96 * 1024 * 1024;
    public static readonly string[] ComponentNames = { "catalog", "preferences", "favorites", "custom" };

    public static async Task WriteAsync(Stream output, WorkerWireFrame frame, CancellationToken cancellationToken)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(frame.Header);
        if (header.Length > MaximumHeaderBytes || frame.Sections.Length > MaximumSections
            || frame.Header.Sections.Length != frame.Sections.Length)
            throw new WorkerProtocolException("worker-frame-header-invalid");
        long length = 8L + header.Length;
        foreach (var section in frame.Sections)
        {
            if (section.Length > MaximumSectionBytes) throw new WorkerProtocolException("worker-section-too-large");
            length += 4L + section.Length;
        }
        if (length > MaximumFrameBytes) throw new WorkerProtocolException("worker-frame-too-large");
        var word = new byte[4];
        async Task WriteNumber(int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(word, value);
            await output.WriteAsync(word.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        await WriteNumber((int)length).ConfigureAwait(false);
        await WriteNumber(header.Length).ConfigureAwait(false);
        await output.WriteAsync(header.AsMemory(), cancellationToken).ConfigureAwait(false);
        await WriteNumber(frame.Sections.Length).ConfigureAwait(false);
        foreach (var section in frame.Sections)
        {
            await WriteNumber(section.Length).ConfigureAwait(false);
            await output.WriteAsync(section.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>仅帧开始处的正常EOF返回null；任何半帧、负长度、超限或尾随正文均拒绝。</summary>
    public static async Task<WorkerWireFrame?> ReadAsync(Stream input, CancellationToken cancellationToken)
    {
        var word = new byte[4];
        if (!await ReadExactly(input, word, true, cancellationToken).ConfigureAwait(false)) return null;
        var remaining = BinaryPrimitives.ReadInt32LittleEndian(word);
        if (remaining < 8 || remaining > MaximumFrameBytes) throw new WorkerProtocolException("worker-frame-length-invalid");
        async Task<int> ReadNumber()
        {
            if (remaining < 4) throw new WorkerProtocolException("worker-frame-truncated");
            await ReadExactly(input, word, false, cancellationToken).ConfigureAwait(false);
            remaining -= 4;
            return BinaryPrimitives.ReadInt32LittleEndian(word);
        }
        var headerLength = await ReadNumber().ConfigureAwait(false);
        if (headerLength <= 0 || headerLength > MaximumHeaderBytes || headerLength > remaining - 4)
            throw new WorkerProtocolException("worker-header-length-invalid");
        var headerBytes = new byte[headerLength];
        await ReadExactly(input, headerBytes, false, cancellationToken).ConfigureAwait(false);
        remaining -= headerLength;
        WorkerWireHeader header;
        try { header = JsonSerializer.Deserialize<WorkerWireHeader>(headerBytes) ?? throw new JsonException(); }
        catch (JsonException) { throw new WorkerProtocolException("worker-header-json-invalid"); }
        var count = await ReadNumber().ConfigureAwait(false);
        if (header.Protocol != Version || count < 0 || count > MaximumSections || header.Sections == null
            || header.Sections.Length != count || header.Sections.Any(string.IsNullOrWhiteSpace)
            || header.Sections.Distinct(StringComparer.Ordinal).Count() != count)
            throw new WorkerProtocolException("worker-header-contract-invalid");
        var sections = new byte[count][];
        for (var index = 0; index < count; index++)
        {
            var length = await ReadNumber().ConfigureAwait(false);
            if (length < 0 || length > MaximumSectionBytes || length > remaining - (count - index - 1) * 4)
                throw new WorkerProtocolException("worker-section-length-invalid");
            sections[index] = new byte[length];
            await ReadExactly(input, sections[index], false, cancellationToken).ConfigureAwait(false);
            remaining -= length;
        }
        if (remaining != 0) throw new WorkerProtocolException("worker-frame-trailing-data");
        return new(header, sections);
    }

    private static async Task<bool> ReadExactly(Stream input, Memory<byte> buffer, bool allowEmpty, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await input.ReadAsync(buffer[offset..], token).ConfigureAwait(false);
            if (read == 0)
            {
                if (allowEmpty && offset == 0) return false;
                throw new EndOfStreamException("worker-pipe-incomplete");
            }
            offset += read;
        }
        return true;
    }
}
