namespace MystiaStewardCompanion.Save;

/// <summary>从原生 SpecialGuest.Prespective 派生的额外偏好 ID；结果不保留原生结构体引用。</summary>
internal sealed record RuntimeGuestPopularityTags(int[] FoodLikes, int[] FoodHates, int[] BeverageHates);

/// <summary>
/// 原生 GetLikeTagWeighted(includesPop=true)、HateFoodTag 和 HateBevTag 的纯投影。
/// 酒水喜好调用 includesPop=false，因此本模型不会为酒水凭空添加流行喜好。
/// </summary>
internal static class RuntimeGuestPreferenceProjection
{
    private const string ResponseTypeName = "GameData.Core.Collections.NightSceneUtility.SpecialGuest+Prespective+Respond";

    public static RuntimeGuestPopularityTags FromResponses(object toPop, object toInfam)
    {
        var pop = Response(toPop); var infam = Response(toInfam);
        return new(
            (infam == 0 ? new[] { -21 } : Array.Empty<int>()).Concat(pop == 2 ? new[] { -20 } : Array.Empty<int>()).ToArray(),
            (pop == 0 ? new[] { -20 } : Array.Empty<int>()).Concat(infam == 2 ? new[] { -21 } : Array.Empty<int>()).ToArray(),
            pop == 0 ? new[] { -20 } : infam == 2 ? new[] { -21 } : Array.Empty<int>());
    }

    /// <summary>只接受当前 metadata 声明的精确 Int32 枚举，不把数字、字符串或其他同值枚举当作反应。</summary>
    private static int Response(object value)
    {
        if (value is not Enum response || response.GetType().FullName != ResponseTypeName
            || Enum.GetUnderlyingType(response.GetType()) != typeof(int))
            throw new InvalidOperationException("Special guest reaction is not the known Prespective.Respond enum.");
        var number = Convert.ToInt32(response, System.Globalization.CultureInfo.InvariantCulture);
        if (number is < 0 or > 2) throw new InvalidOperationException("Special guest reaction is outside the known range.");
        return number;
    }
}
