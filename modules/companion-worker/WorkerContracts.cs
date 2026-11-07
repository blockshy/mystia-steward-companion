using System.Security.Cryptography;
using System.Text.Json;

namespace MystiaStewardCompanion.Worker;

/// <summary>
/// 只在本机父子进程之间使用的组件原文。CatalogJson 是 runtime-data 原始响应，由子进程
/// 规范化一次；其余原文由 Mod 的权威存储提供，不接受客户端上传的候选或执行目标。
/// </summary>
public sealed record WorkerComponents(string CatalogJson, string PreferencesJson, string FavoritesJson, string CustomRecipesJson);

/// <summary>受控子进程启动选项。开发测试可指定 dotnet；正式安装直接启动同包中的 apphost。</summary>
public sealed record WorkerProcessOptions(string WorkerPath, string ExpectedBusinessSha256, string ExpectedWorkerSha256)
{
    public string? DotnetPath { get; init; }
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// 一次纯计算回复。完整展示只作为 UTF-8 字节借用，宿主不得为了转发再次解析整棵树。
/// DisplayJson 为空仅表示同一 Epoch/ResultRevision 的正文已成功传过；换进程必须丢弃旧正文。
/// SummaryJson 为独立小投影，仍不授予执行权，当前身份、预算、权限和现场门禁由 Mod 验证。
/// </summary>
public sealed record WorkerResult(string Epoch, long RequestId, long InputVersion, long ResultRevision,
    bool Reused, double CalculationMs, ReadOnlyMemory<byte> DisplayJson, ReadOnlyMemory<byte> SummaryJson,
    ReadOnlyMemory<byte> DiagnosticsJson)
{
    public bool DisplayUnchanged => DisplayJson.IsEmpty;
    /// <summary>本次实际发送的静态组件数及正文总字节，不含帧头，用于验证没有重复传全目录。</summary>
    public int ComponentUpdates { get; init; }
    public long SentBodyBytes { get; init; }
}

/// <summary>私有协议发生错误时关闭本次进程；不能回退为游戏进程中的长耗时推荐。</summary>
public sealed class WorkerProtocolException : IOException
{
    public WorkerProtocolException(string message) : base(message) { }
}

/// <summary>协议元数据固定且很小；所有大 JSON 正文均放在独立有界段中。</summary>
public sealed class WorkerWireHeader
{
    public int Protocol { get; set; } = WorkerWireProtocol.Version;
    public string Kind { get; set; } = "";
    public string Session { get; set; } = "";
    public string Epoch { get; set; } = "";
    public long RequestId { get; set; }
    public long InputVersion { get; set; }
    public long ResultRevision { get; set; }
    public int ParentPid { get; set; }
    public long ParentStartTimeUtcTicks { get; set; }
    public string BusinessSha256 { get; set; } = "";
    public string WorkerSha256 { get; set; } = "";
    public string[] Sections { get; set; } = Array.Empty<string>();
    public long[] ComponentVersions { get; set; } = Array.Empty<long>();
    public bool Reused { get; set; }
    public bool DiagnosticsEnabled { get; set; }
    public double CalculationMs { get; set; }
    public string? Error { get; set; }
}

/// <summary>传输帧拥有各段缓冲；只在收发边界交接，不在全局保存可变输入树。</summary>
public sealed record WorkerWireFrame(WorkerWireHeader Header, byte[][] Sections);

public static class WorkerBuildIdentity
{
    /// <summary>启动时核验实际程序集，不能把文件名或版本文字视为相同规则实现。</summary>
    public static string FileSha256(string path)
    {
        using var input = File.OpenRead(path);
        using var hash = SHA256.Create();
        return Convert.ToHexString(hash.ComputeHash(input));
    }

    public static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    public static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
