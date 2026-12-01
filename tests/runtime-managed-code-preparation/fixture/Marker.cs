using System;
using System.IO;
using System.Runtime.CompilerServices;
namespace InitializerFixture;
public static class Marker
{
    [ModuleInitializer]
    public static void Initialize() => File.WriteAllText(Environment.GetEnvironmentVariable("PREPARATION_REJECTION_SENTINEL")!, "不允许执行模块初始化");
    public static int Read() => 7;
}
