using System.Text.Json.Nodes;
using MystiaStewardCompanion.Worker;

internal static class Fixture
{
    // 小目录同时含普客与稀客，保留原生目录的地点/ID序列；测试不依赖私有真实存档。
    internal static JsonObject Catalog() => JsonNode.Parse(@"        {""isComplete"":true,""status"":""worker-smoke"",""recipes"":[
        {""id"":11,""recipeId"":101,""name"":""素菜"",""ingredients"":[""豆腐""],""ingredientIds"":[1],""positiveTags"":[""素""],""negativeTags"":[],""cooker"":""煮锅"",""price"":20,""level"":1},
        {""id"":12,""recipeId"":102,""name"":""鲜菜"",""ingredients"":[""豆腐""],""ingredientIds"":[1],""positiveTags"":[""鲜""],""negativeTags"":[],""cooker"":""煮锅"",""price"":35,""level"":3}],
        ""ingredients"":[{""id"":1,""name"":""豆腐"",""tags"":[""素""],""price"":1},{""id"":2,""name"":""蘑菇"",""tags"":[""鲜""],""price"":2},{""id"":3,""name"":""糖"",""tags"":[""甜""],""price"":3}],
        ""beverages"":[{""id"":21,""name"":""果酒"",""tags"":[""水果""],""price"":30,""level"":3},{""id"":22,""name"":""果饮"",""tags"":[""水果"",""低酒精""],""price"":20,""level"":1}],
        ""normalCustomers"":[{""id"":31,""name"":""测试普客"",""positiveTags"":[""素""],""beverageTags"":[""水果""],""places"":[""妖怪兽道""]}],
        ""rareCustomers"":[{""id"":201,""name"":""测试稀客"",""positiveTags"":[""素"",""鲜"",""甜""],""negativeTags"":[],""beverageTags"":[""水果"",""低酒精""],""places"":[""妖怪兽道""]}],
        ""tagPriorityRules"":[],""foodTagIdMap"":{},""beverageTagIdMap"":{}}")!.AsObject();

    internal static JsonObject Snapshot() => JsonNode.Parse(@"        {""nightBusinessGeneration"":1,""nightBusiness"":{""orders"":[{""traceId"":""R-0001"",""orderKey"":""ptr:1001"",""orderLifecycleSequence"":1,""deskCode"":1,""guestId"":201,""guestName"":""测试稀客"",""foodTag"":""素"",""beverageTag"":""水果"",""fund"":300,""remainingOrderCount"":3}],""activeRareGuests"":[]},
        ""normalBusiness"":{""orders"":[{""traceId"":""N-0001"",""orderKey"":""ptr:2001"",""orderLifecycleSequence"":2,""deskCode"":2,""guestId"":31,""guestName"":""测试普客"",""foodId"":11,""beverageId"":21,""foodName"":""素菜"",""beverageName"":""果酒"",""foodPreferenceTags"":[""素"",""鲜""],""beveragePreferenceTags"":[""水果""]}]},
        ""specialBusiness"":{""active"":false,""challengeTypeAvailable"":true},
        ""recommendationState"":{""availableRecipeIds"":[11,12],""availableIngredientIds"":[1,2,3],""availableBeverageIds"":[21,22],
        ""ownedIngredientQty"":{""1"":99,""2"":99,""3"":99},""ownedBeverageQty"":{""21"":99,""22"":99},
        ""placedCookerStatus"":""complete"",""placedCookerTypeIds"":[1],""placedCookers"":[{""controllerIndex"":0,""controllerIdentity"":""0x1000"",""gridPosition"":{""x"":0,""y"":0,""z"":0},""name"":""煮锅"",""typeIds"":[1],""typeNames"":[""煮锅""],""cookerId"":0,""source"":""fixture"",""challengeLocked"":false,""couldOpen"":true,""automationAvailable"":true,""automationAvailability"":""StrictIdle"",""automationAvailabilityDiagnostic"":""idle""}],
        ""placedCookerSnapshotComplete"":true,""placedCookerControllerCount"":1,""placedCookerEmptyControllerCount"":0,""placedCookerLockedControllerCount"":0,""placedCookerReadFailureCount"":0,
        ""popularityTagsAvailable"":true,""popularFoodTags"":[],""popularHateFoodTags"":[],""popularBeverageTags"":[],""popularHateBeverageTags"":[],""famousShopEnabled"":false}}")!.AsObject();

    internal static WorkerComponents Components() => new(Catalog().ToJsonString(),
        "{\"filterMissingCookers\":true,\"recipeVariantLimitPerBase\":3,\"recommendationExclusions\":{\"excludedIngredientIds\":[],\"excludedBeverageIds\":[]}}",
        "{\"version\":1,\"enabled\":false,\"recipes\":[]}");
}
