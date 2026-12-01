using System.Text.Json;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Tools.ReadyToRun;

// 标准输出只有一份紧凑JSON，供发布脚本核对；详细逐方法结果仅写显式指定的新文件。
try
{
    if ((args.Length != 3 && args.Length != 5) || args[0] != "verify"
        || args.Length == 5 && args[3] != "--report")
        throw new ArgumentException("用法：verify <原IL.dll> <R2R.dll> [--report <详细报告.json>]");
    var result = ReadyToRunAudit.Verify(args[1], args[2]);
    if (args.Length == 5)
    {
        using var report = new FileStream(args[4], FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(report);
        writer.Write(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
    result.Remove("Methods");
    Console.WriteLine(result.ToJsonString());
    return result["Passed"]!.GetValue<bool>() ? 0 : 1;
}
catch (Exception exception)
{
    Console.WriteLine(new JsonObject { ["Passed"] = false, ["Error"] = exception.GetType().Name + ": " + exception.Message }.ToJsonString());
    return 1;
}
