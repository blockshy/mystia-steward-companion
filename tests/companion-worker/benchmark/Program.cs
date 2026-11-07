using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BepInEx.Logging;
using MystiaStewardCompanion.LocalApi;
using MystiaStewardCompanion.Save;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

// 每个情景/轮次/版本由外层启动独立进程；三次输入按cold/hot/库存变化连续执行。
// 注册、原始JSONL解析及测试结果编码在计量外；不启动HTTP端口/后台循环/游戏或真实自动化。
Console.InputEncoding = new UTF8Encoding(false); Console.OutputEncoding = new UTF8Encoding(false);
if (args.Length != 1) throw new ArgumentException("必须提供独占测试配置目录。");
var directory = Path.GetFullPath(args[0]); Directory.CreateDirectory(directory);
var log = Logger.CreateLogSource("pipeline-real-process-benchmark");
var host = new LocalApiServer(directory, log, _ => throw new InvalidOperationException("性能测试禁止游戏副作用。"));
var initialized = false;
try
{
    string? line;
    while ((line = Console.ReadLine()) != null)
    {
        try
        {
            var input = J.Obj(JsonNode.Parse(line));
            if (!initialized)
            {
                host.Authority.Register("11111111-1111-1111-1111-111111111111", "offline", new CompanionDeviceRegisterRequest
                {
                    ProtocolVersion = 1, ProfileSchemaVersion = CompanionDeviceAuthorityStore.ProfileSchemaVersion,
                    Platform = "windows", AppVersion = "test", Profile = JsonSerializer.SerializeToElement(input["profile"]),
                }, DateTime.UtcNow);
                File.WriteAllText(Path.Combine(directory, "favorites.json"), input["favorites"]!.ToJsonString());
                File.WriteAllText(Path.Combine(directory, "custom.json"), input["customRecipes"]!.ToJsonString());
                initialized = true;
            }
            if (!J.Bool(input["keepInput"]))
            {
                var snapshot = J.Obj(input["snapshot"]);
                RuntimeNightBusinessLifecycle.SynchronizeForBridge((long)J.Num(snapshot["nightBusinessGeneration"]), "Active");
                host.Publish(snapshot, J.Obj(input["catalog"]));
            }
            var result = host.ProbePipeline();
            Console.WriteLine(J.Object(("ok", true), ("metrics", result.Metrics),
                ("body", Encoding.UTF8.GetString(result.Body))).ToJsonString());
        }
        catch (Exception error) { Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = error.ToString() })); }
    }
}
finally { await host.Stop(); Logger.Sources.Remove(log); }
