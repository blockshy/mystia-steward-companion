namespace MystiaStewardCompanion.Save;

/// <summary>生产线程已完成数值和字符串的冻结。队列按持有的内存计费；消费者只做格式化，无权再读取游戏现场。</summary>
internal interface IFrozenPerformanceReport
{
    long RetainedBytes { get; }
    string Format();
}
