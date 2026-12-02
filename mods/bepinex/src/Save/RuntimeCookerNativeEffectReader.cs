using MystiaStewardCompanion.Core;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 在主线程从这台锅绑定的原生行为资产读取制作与续单的静态参数。
/// 读的是已查证的 interop 裸字段属性，不调用会抽随机数、返料或改写评价的游戏虚方法。
/// 对有独立业务方法的类按同一套原生运算解释，型号、语言名称与 ID 均不参与规则识别。
/// </summary>
internal static class RuntimeCookerNativeEffectReader
{
    internal static NativeCookerEffect Read(object cooker)
    {
        try
        {
            var asset = RuntimeReflectionUtility.GetMemberValue(cooker, "cookerAsset");
            if (asset == null) return NativeCookerEffect.Unknown;
            var behavior = RuntimeCookerReflection.GetCookerAssetClass(asset);
            var time = Number(asset, "cookTimeMultiplier", true);
            var reorder = Number(asset, "additiveNextOrderProb");
            // 普通、可疑及额外行为已经过逐类原生核验。保留特殊类身份，后续工作线程分别处理
            // 夜雀评价、核能失败、魔人复诵和星尘时长未知，不能笼统认定都能保证同一结果。
            if (behavior is "DefaultSeries" or "SuspiciousSeries" or "SparrowSeries"
                or "MoonLightSeries" or "NitoriIndustryPot" or "PureHellFryer" or "HecatiaTrinityPotSteamerFryer")
                return new(behavior, time, reorder);
            if (behavior is not ("NuclearSeries" or "SamadhiFireGrill" or "PeerlessWindGodSteamer" or "ByakurenCuttingBoard"))
                return NativeCookerEffect.Unknown;
            var concrete = RuntimeReflectionUtility.TryCastRuntimeObject(asset, "GameData.Profile." + behavior);
            if (concrete == null) return NativeCookerEffect.Unknown;
            return behavior switch
            {
                // 自动制作将满分传给 OnFinishCook。仅复制对应资产字段，不为预测调用会改变随机状态的完工回调。
                "NuclearSeries" when Number(concrete, "qteSucceededfailProbability") is var chance && chance is >= 0 and <= 1 =>
                    new(behavior, time, reorder, FullQteFailureProbability: chance),
                // 紫薇使用资产中的标签和原生常量 0.001；另两类从具体资产字段取得不同条件的倍率。
                "SamadhiFireGrill" when RuntimeReflectionUtility.GetMemberValue(concrete, "meatTag") is int tag =>
                    new(behavior, time, reorder, MeatTimeMultiplier: .001f, MeatTagId: tag),
                "PeerlessWindGodSteamer" => new(behavior, time, reorder, Number(concrete, "extraCookSpeed", true),
                    ExtraReorderBonus: Number(concrete, "extraOrderRate")),
                "ByakurenCuttingBoard" => new(behavior, time, reorder, Number(concrete, "extraCookSpeed", true),
                    Number(concrete, "extraCookSpeedWithMeat", true)),
                _ => NativeCookerEffect.Unknown,
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 只让这一台待核实。读取失败时禁止回退到“原编号看起来像普通锅”的旧假设。
            return NativeCookerEffect.Unknown;
        }
    }

    private static float Number(object asset, string name, bool multiplier = false) =>
        RuntimeReflectionUtility.GetMemberValue(asset, name) is float value && float.IsFinite(value)
            && (!multiplier || value >= 0) ? value : throw new InvalidDataException("厨具资产数值不可读：" + name);
}
