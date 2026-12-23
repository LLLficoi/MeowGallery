namespace PicViewer.Core.Models;

public sealed record TagValueDefinition(
    int ValueId,
    int TypeId,
    string Key,
    string Name,
    bool IsNone,
    int DisplayOrder,
    string NameEn = "")
{
    public string NameEnOrKey => string.IsNullOrWhiteSpace(NameEn) ? Key : NameEn;
}

public sealed record TagTypeDefinition(
    int TypeId,
    string Key,
    string Name,
    int DisplayOrder,
    IReadOnlyList<TagValueDefinition> Values,
    string Description = "",
    string NameEn = "",
    bool MultiSelect = false,
    bool IsOpen = false)
{
    public string NameEnOrKey => string.IsNullOrWhiteSpace(NameEn) ? Key : NameEn;

    public TagValueDefinition? FindValue(string key)
    {
        return Values.FirstOrDefault(v => string.Equals(v.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    public TagValueDefinition? FindValue(int valueId)
    {
        return Values.FirstOrDefault(v => v.ValueId == valueId);
    }

    public TagValueDefinition NoneValue =>
        Values.FirstOrDefault(v => v.IsNone)
        ?? throw new InvalidOperationException($"标签类型“{Name}”缺少“无”属性。");
}

public sealed record TagLibrary(
    string Version,
    IReadOnlyList<TagTypeDefinition> Types)
{
    public static TagLibrary Empty { get; } = new(string.Empty, Array.Empty<TagTypeDefinition>());

    public TagTypeDefinition? FindType(string key)
    {
        return Types.FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    public TagTypeDefinition? FindType(int typeId)
    {
        return Types.FirstOrDefault(t => t.TypeId == typeId);
    }
}

public sealed record ImageTagAssignment(
    Guid ImageId,
    int TypeId,
    int ValueId,
    string AssignedBy, // "manual" or "ai"
    long AssignedUtcTicks,
    double? Confidence,
    string DefinitionHash = "")
{
    public bool IsManual => string.Equals(AssignedBy, "manual", StringComparison.OrdinalIgnoreCase);
    public bool IsAi => string.Equals(AssignedBy, "ai", StringComparison.OrdinalIgnoreCase);
}

public sealed record TagSuggestion(Guid ImageId, string TypeKey, string ValueKey, double? Confidence = null);

public sealed record TagApplyResult(
    int AppliedCount,
    int SkippedManualCount,
    int UnknownCount,
    IReadOnlyList<string> Errors);

public static class BuiltInTagLibrary
{
    public const string Version = "builtin-v9";
    public const string LegacyV8Version = "builtin-v8";
    public const string LegacyV7Version = "builtin-v7";
    public const string LegacyV6Version = "builtin-v6";
    public const string LegacyV5Version = "builtin-v5";
    public const string LegacyV4Version = "builtin-v4";
    public const string LegacyV3Version = "builtin-v3";
    public const string LegacyV2Version = "builtin-v2";
    public const string LegacyV1Version = "builtin-v1";

    public sealed record SeedType(string Key, string Name, SeedValue[] Values, string Description = "", string NameEn = "", bool MultiSelect = false, bool IsOpen = false);
    public sealed record SeedValue(string Key, string Name, bool IsNone = false, string NameEn = "");

    /// <summary>
    /// Built-in initial tag library. Editing this seed (or replacing it with a future config file)
    /// is the single place that decides types/values; the UI and APIs read the SQLite tag tables.
    /// Every type must contain exactly one "无" (IsNone) value.
    /// </summary>
    public static IReadOnlyList<SeedType> LegacyV2Definitions { get; } = new[]
    {
        new SeedType("content", "内容", new[]
        {
            new SeedValue("photo", "照片", NameEn: "Photo"),
            new SeedValue("illustration", "插画", NameEn: "Illustration"),
            new SeedValue("anime_frame", "动画截图", NameEn: "Anime frame"),
            new SeedValue("game_cg", "游戏CG", NameEn: "Game CG"),
            new SeedValue("comic", "漫画", NameEn: "Comic"),
            new SeedValue("sketch", "线稿/草稿", NameEn: "Sketch"),
            new SeedValue("render_3d", "3D渲染", NameEn: "3D render"),
            new SeedValue("ui_screenshot", "界面截图", NameEn: "UI screenshot"),
            new SeedValue("meme", "表情包/梗图", NameEn: "Meme"),
            new SeedValue("text", "文字/文章", NameEn: "Text"),
            new SeedValue("none", "无法判断", IsNone: true, NameEn: "Unknown")
        }, "按画面形态单选：photo=实拍照片；illustration=二次元插画、动漫风格/同人插画；anime_frame=动画或番剧视频截图；game_cg=游戏立绘/CG；comic=漫画或分格漫画；sketch=线稿/草稿；render_3d=3D渲染/CG建模；ui_screenshot=网页、软件或聊天界面截图；meme=表情包、梗图；text=纯文字或文章页；none=无法判断或不适用。", "Content"),
        new SeedType("closeup", "人物特写", new[]
        {
            new SeedValue("no_closeup", "无明显特写", NameEn: "No close-up"),
            new SeedValue("foot", "足部", NameEn: "Foot"),
            new SeedValue("hand", "手部", NameEn: "Hand"),
            new SeedValue("chest", "胸部", NameEn: "Chest"),
            new SeedValue("legs", "腿部", NameEn: "Legs"),
            new SeedValue("thighs", "大腿", NameEn: "Thighs"),
            new SeedValue("hips", "臀部", NameEn: "Hips"),
            new SeedValue("armpits", "腋下", NameEn: "Armpits"),
            new SeedValue("navel", "肚脐", NameEn: "Navel"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "按画面中的人物特写单选（选最明显的一个）：no_closeup=有人物或人物画像但无明显身体部位特写；foot=足部特写明显；hand=手部特写明显；chest=胸部特写明显；legs=腿部特写明显；thighs=大腿特写明显；hips=臀部特写明显；armpits=腋下特写明显；navel=肚脐特写明显；none=画面中没有人物、不适用或无法判断。不要混淆 no_closeup 与 none。", "Close-up"),
        new SeedType("rating", "内容分级", new[]
        {
            new SeedValue("general", "全年龄", NameEn: "General"),
            new SeedValue("suggestive", "色图", NameEn: "Suggestive"),
            new SeedValue("explicit", "黄图", NameEn: "Explicit"),
            new SeedValue("none", "无法判断", IsNone: true, NameEn: "Unknown")
        }, "按画面成人程度单选（只评画面表现，不推断角色年龄）：general=全年龄，健康向，无衣着暴露或性暗示；suggestive=色图/擦边，泳装、内衣、低胸暴露、性感姿势或其他明显性暗示，但没有露骨性器官或性行为；explicit=黄图/R-18，露骨色情、性器官暴露或明确性行为；none=无法判断或不适用。不要因可爱或幼态画风就直接评为色图或黄图。", "Rating")
    };

    /// <summary>
    /// builtin-v3 additions approved by the user: six P0 multi-select visual types and two P1
    /// types. The original content/closeup/rating singles are inherited unchanged from v2.
    /// </summary>
    public static IReadOnlyList<SeedType> MultiSelectDefinitions { get; } = new[]
    {
        new SeedType("outfit", "服装", new[]
        {
            new SeedValue("school_uniform", "校服", NameEn: "School uniform"),
            new SeedValue("sailor_uniform", "水手服", NameEn: "Sailor uniform"),
            new SeedValue("gym_uniform", "体操服", NameEn: "Gym uniform"),
            new SeedValue("school_swimsuit", "死库水", NameEn: "School swimsuit"),
            new SeedValue("maid", "女仆装", NameEn: "Maid outfit"),
            new SeedValue("nurse", "护士装", NameEn: "Nurse outfit"),
            new SeedValue("miko", "巫女装", NameEn: "Miko outfit"),
            new SeedValue("nun", "修女服", NameEn: "Nun habit"),
            new SeedValue("cheongsam", "旗袍", NameEn: "Cheongsam"),
            new SeedValue("kimono", "和服", NameEn: "Kimono"),
            new SeedValue("yukata", "浴衣", NameEn: "Yukata"),
            new SeedValue("dress", "连衣裙/洋装", NameEn: "Dress"),
            new SeedValue("wedding_dress", "婚纱", NameEn: "Wedding dress"),
            new SeedValue("lolita", "洛丽塔洋装", NameEn: "Lolita dress"),
            new SeedValue("gothic_lolita", "哥特萝莉", NameEn: "Gothic lolita"),
            new SeedValue("one_piece_swimsuit", "连体泳衣", NameEn: "One-piece swimsuit"),
            new SeedValue("bikini", "比基尼", NameEn: "Bikini"),
            new SeedValue("leotard", "紧身连体衣", NameEn: "Leotard"),
            new SeedValue("bunny_girl", "兔女郎", NameEn: "Bunny girl"),
            new SeedValue("lingerie", "内衣/情趣内衣", NameEn: "Lingerie"),
            new SeedValue("sleepwear", "睡衣", NameEn: "Sleepwear"),
            new SeedValue("casual", "日常便服", NameEn: "Casual wear"),
            new SeedValue("suit", "正装/西装", NameEn: "Suit"),
            new SeedValue("sportswear", "运动服", NameEn: "Sportswear"),
            new SeedValue("armor", "盔甲", NameEn: "Armor"),
            new SeedValue("fantasy_costume", "奇幻服装", NameEn: "Fantasy costume"),
            new SeedValue("magical_girl", "魔法少女装", NameEn: "Magical girl outfit"),
            new SeedValue("military_uniform", "军装", NameEn: "Military uniform"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "多选：按画面中人物实际穿着的服装主题选出所有明显项；配饰、武器、道具不计入本类型。school_uniform=校服（不属于更具体校服类的通用项）；sailor_uniform=水手服；gym_uniform=体操服；school_swimsuit=死库水/学校泳装；maid=女仆装；nurse=护士装；miko=巫女装；nun=修女服；cheongsam=旗袍；kimono=和服；yukata=浴衣；dress=普通连衣裙/洋装；wedding_dress=婚纱；lolita=洛丽塔洋装；gothic_lolita=哥特萝莉；one_piece_swimsuit=非学校款连体泳衣；bikini=比基尼；leotard=紧身连体衣；bunny_girl=兔女郎；lingerie=内衣/情趣内衣；sleepwear=睡衣；casual=日常便服；suit=正装/西装；sportswear=运动服；armor=盔甲；fantasy_costume=奇幻服装；magical_girl=魔法少女装；military_uniform=军装。优先具体子类，无法归入更具体项时才选 school_uniform/dress/casual；可以同时选多个；没有人物、看不清或都不符合时只选 none。", "Outfit", true),
        new SeedType("accessories", "配饰", new[]
        {
            new SeedValue("glasses", "眼镜", NameEn: "Glasses"),
            new SeedValue("sunglasses", "太阳镜", NameEn: "Sunglasses"),
            new SeedValue("mask", "口罩/面罩", NameEn: "Mask"),
            new SeedValue("eyepatch", "眼罩", NameEn: "Eyepatch"),
            new SeedValue("blindfold", "遮眼布", NameEn: "Blindfold"),
            new SeedValue("hat", "帽子", NameEn: "Hat"),
            new SeedValue("hair_ornament", "发饰/发带", NameEn: "Hair ornament"),
            new SeedValue("ribbon", "蝴蝶结/丝带", NameEn: "Ribbon"),
            new SeedValue("crown", "王冠/头冠", NameEn: "Crown"),
            new SeedValue("veil", "面纱", NameEn: "Veil"),
            new SeedValue("choker", "颈链/颈圈", NameEn: "Choker"),
            new SeedValue("necklace", "项链", NameEn: "Necklace"),
            new SeedValue("earrings", "耳饰", NameEn: "Earrings"),
            new SeedValue("gloves", "手套", NameEn: "Gloves"),
            new SeedValue("stockings", "长筒袜", NameEn: "Stockings"),
            new SeedValue("thighhighs", "过膝袜", NameEn: "Thigh-highs"),
            new SeedValue("pantyhose", "连裤袜", NameEn: "Pantyhose"),
            new SeedValue("garter_belt", "吊袜带", NameEn: "Garter belt"),
            new SeedValue("boots", "靴子", NameEn: "Boots"),
            new SeedValue("high_heels", "高跟鞋", NameEn: "High heels"),
            new SeedValue("bag", "包/书包", NameEn: "Bag"),
            new SeedValue("headphones", "耳机", NameEn: "Headphones"),
            new SeedValue("scarf", "围巾", NameEn: "Scarf"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "多选：只选人物身上可见的配饰；服装归 outfit，武器、伞和普通道具归 props。glasses=眼镜；sunglasses=太阳镜；mask=口罩/遮住口鼻的面罩；eyepatch=单眼眼罩；blindfold=遮眼布；hat=帽子；hair_ornament=发饰/发带；ribbon=蝴蝶结/丝带；crown=王冠/头冠（含 tiara）；veil=面纱；choker=颈链/颈圈；necklace=项链；earrings=耳饰；gloves=手套；stockings=长筒袜；thighhighs=过膝袜；pantyhose=连裤袜；garter_belt=吊袜带；boots=靴子；high_heels=高跟鞋；bag=包/书包；headphones=耳机；scarf=围巾。可同时选多项，例如 glasses + ribbon + thighhighs；没有相关配饰时只选 none。", "Accessories", true),
        new SeedType("character_features", "角色特征", new[]
        {
            new SeedValue("animal_ears", "兽耳", NameEn: "Animal ears"),
            new SeedValue("tail", "尾巴", NameEn: "Tail"),
            new SeedValue("horns", "角", NameEn: "Horns"),
            new SeedValue("halo", "光环", NameEn: "Halo"),
            new SeedValue("wings", "翅膀", NameEn: "Wings"),
            new SeedValue("fangs", "尖牙", NameEn: "Fangs"),
            new SeedValue("pointed_ears", "尖耳/精灵耳", NameEn: "Pointed ears"),
            new SeedValue("mechanical_parts", "机械部件", NameEn: "Mechanical parts"),
            new SeedValue("nonhuman_skin", "异色/非人皮肤", NameEn: "Nonhuman skin"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "多选：只选角色的外观/种族/机械特征。animal_ears=兽耳；tail=尾巴；horns=角；halo=光环；wings=翅膀；fangs=尖牙；pointed_ears=尖耳/精灵耳；mechanical_parts=机械身体部件；nonhuman_skin=明显异色或非人皮肤。普通衣饰（帽子、头饰）不算本类型；不评表情、发色、瞳色。可同时选多个，如 animal_ears + tail + fangs；没有这些特征时只选 none。", "Character features", true),
        new SeedType("pose_action", "姿势与动作", new[]
        {
            new SeedValue("standing", "站姿", NameEn: "Standing"),
            new SeedValue("sitting", "坐姿", NameEn: "Sitting"),
            new SeedValue("lying", "躺姿", NameEn: "Lying"),
            new SeedValue("leaning", "倚靠", NameEn: "Leaning"),
            new SeedValue("squatting", "蹲姿", NameEn: "Squatting"),
            new SeedValue("kneeling", "跪姿", NameEn: "Kneeling"),
            new SeedValue("walking", "行走", NameEn: "Walking"),
            new SeedValue("running", "奔跑", NameEn: "Running"),
            new SeedValue("jumping", "跳跃", NameEn: "Jumping"),
            new SeedValue("back_view", "背影", NameEn: "Back view"),
            new SeedValue("looking_back", "回眸", NameEn: "Looking back"),
            new SeedValue("looking_at_viewer", "看向镜头", NameEn: "Looking at viewer"),
            new SeedValue("arm_up", "抬手/举臂", NameEn: "Arm up"),
            new SeedValue("peace_sign", "比耶", NameEn: "Peace sign"),
            new SeedValue("waving", "挥手", NameEn: "Waving"),
            new SeedValue("hand_on_hip", "叉腰", NameEn: "Hand on hip"),
            new SeedValue("arms_crossed", "抱臂", NameEn: "Arms crossed"),
            new SeedValue("reaching_out", "伸手", NameEn: "Reaching out"),
            new SeedValue("hugging", "拥抱", NameEn: "Hugging"),
            new SeedValue("holding_object", "拿着物品", NameEn: "Holding object"),
            new SeedValue("eating_drinking", "吃喝", NameEn: "Eating/drinking"),
            new SeedValue("fighting", "战斗", NameEn: "Fighting"),
            new SeedValue("dancing", "跳舞", NameEn: "Dancing"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "多选：选画面中明显可见的姿势、动作、眼神方向和手势，可以同时选多个。standing=站姿；sitting=坐姿；lying=躺姿；leaning=倚靠；squatting=蹲姿；kneeling=跪姿；walking=行走；running=奔跑；jumping=跳跃；back_view=主要展示背面/背影；looking_back=回头/回眸；looking_at_viewer=角色明显看向观众/镜头；arm_up=抬手或举臂；peace_sign=比耶/V手势；waving=挥手；hand_on_hip=叉腰；arms_crossed=抱臂；reaching_out=向画面外/观众伸手；hugging=拥抱他人或玩偶；holding_object=拿着可见物件；eating_drinking=正在吃喝；fighting=战斗动作；dancing=跳舞。例如“坐+看镜头+比耶”可同时选三项；看不清或没有明显姿势动作时只选 none。", "Pose & action", true),
        new SeedType("props", "道具", new[]
        {
            new SeedValue("sword", "刀剑", NameEn: "Sword"),
            new SeedValue("gun", "枪械", NameEn: "Gun"),
            new SeedValue("other_weapon", "其他武器", NameEn: "Other weapon"),
            new SeedValue("umbrella", "伞", NameEn: "Umbrella"),
            new SeedValue("flower", "花", NameEn: "Flower"),
            new SeedValue("book", "书", NameEn: "Book"),
            new SeedValue("phone", "手机", NameEn: "Phone"),
            new SeedValue("food_drink", "食物/饮料", NameEn: "Food/drink"),
            new SeedValue("plush_toy", "毛绒玩偶", NameEn: "Plush toy"),
            new SeedValue("instrument", "乐器", NameEn: "Musical instrument"),
            new SeedValue("vehicle", "车辆/交通工具", NameEn: "Vehicle"),
            new SeedValue("lantern", "灯笼", NameEn: "Lantern"),
            new SeedValue("candle", "蜡烛", NameEn: "Candle"),
            new SeedValue("skull", "骷髅", NameEn: "Skull"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "多选：只选画面中明显出现的道具/物件。sword=刀/剑/匕首等刀剑；gun=枪械；other_weapon=其他武器（弓、法杖、长枪等）；umbrella=伞；flower=花；book=书；phone=手机；food_drink=食物或饮料；plush_toy=毛绒玩偶；instrument=乐器；vehicle=车辆/交通工具；lantern=灯笼；candle=蜡烛；skull=骷髅。建筑、天空等场景元素不算道具；配饰和服装归对应类型。可同时选多项；没有明显道具时只选 none。", "Props", true),
        new SeedType("scene", "场景元素", new[]
        {
            new SeedValue("outdoors", "户外", NameEn: "Outdoors"),
            new SeedValue("indoors", "室内", NameEn: "Indoors"),
            new SeedValue("sky", "天空", NameEn: "Sky"),
            new SeedValue("clouds", "云", NameEn: "Clouds"),
            new SeedValue("night", "夜晚", NameEn: "Night"),
            new SeedValue("sunset", "日落/黄昏", NameEn: "Sunset"),
            new SeedValue("rain", "雨", NameEn: "Rain"),
            new SeedValue("snow", "雪", NameEn: "Snow"),
            new SeedValue("nature", "自然", NameEn: "Nature"),
            new SeedValue("forest", "森林", NameEn: "Forest"),
            new SeedValue("water", "水面/海", NameEn: "Water"),
            new SeedValue("beach", "沙滩", NameEn: "Beach"),
            new SeedValue("sakura", "樱花", NameEn: "Sakura"),
            new SeedValue("city", "城市/街景", NameEn: "City"),
            new SeedValue("classroom", "教室", NameEn: "Classroom"),
            new SeedValue("bedroom", "卧室", NameEn: "Bedroom"),
            new SeedValue("onsen", "温泉/浴场", NameEn: "Onsen"),
            new SeedValue("stage", "舞台", NameEn: "Stage"),
            new SeedValue("ruins", "废墟", NameEn: "Ruins"),
            new SeedValue("space", "星空/宇宙", NameEn: "Space"),
            new SeedValue("abstract_background", "抽象/纯色背景", NameEn: "Abstract background"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "多选：按画面中可见的环境和元素选所有明显项。outdoors=户外；indoors=室内（通常只选更符合的一个）；sky=天空；clouds=云；night=夜晚；sunset=日落/黄昏；rain=雨；snow=雪；nature=自然；forest=森林；water=水面/海；beach=沙滩；sakura=樱花；city=城市/街景；classroom=教室；bedroom=卧室；onsen=温泉/浴场；stage=舞台；ruins=废墟；space=星空/宇宙；abstract_background=抽象/纯色背景。可同时选多个（例如 outdoors + sunset + sky + city）。没有可辨环境时，纯色/抽象背景选 abstract_background，其余看不出选 none。", "Scene elements", true),
        new SeedType("theme", "主题与世界观", new[]
        {
            new SeedValue("modern", "现代", NameEn: "Modern"),
            new SeedValue("school", "校园", NameEn: "School"),
            new SeedValue("fantasy", "奇幻", NameEn: "Fantasy"),
            new SeedValue("sci_fi", "科幻", NameEn: "Sci-fi"),
            new SeedValue("cyberpunk", "赛博朋克", NameEn: "Cyberpunk"),
            new SeedValue("medieval", "中世纪", NameEn: "Medieval"),
            new SeedValue("japanese", "和风", NameEn: "Japanese"),
            new SeedValue("chinese", "中国风", NameEn: "Chinese"),
            new SeedValue("western", "西式", NameEn: "Western"),
            new SeedValue("idol", "偶像/演出", NameEn: "Idol"),
            new SeedValue("festival", "祭典/节日", NameEn: "Festival"),
            new SeedValue("christmas", "圣诞", NameEn: "Christmas"),
            new SeedValue("halloween", "万圣节", NameEn: "Halloween"),
            new SeedValue("battlefield", "战场", NameEn: "Battlefield"),
            new SeedValue("horror", "恐怖", NameEn: "Horror"),
            new SeedValue("daily_life", "日常", NameEn: "Daily life"),
            new SeedValue("historical", "历史", NameEn: "Historical"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "多选：只选画面明显表达的主题/世界观，不要仅凭单件衣服猜测故事。modern=现代；school=校园；fantasy=奇幻；sci_fi=科幻；cyberpunk=赛博朋克；medieval=中世纪；japanese=和风；chinese=中国风；western=西式；idol=偶像/演出；festival=祭典/节日；christmas=圣诞；halloween=万圣节；battlefield=战场/战斗氛围；horror=恐怖；daily_life=日常；historical=历史。可同时选多项（例如 fantasy + japanese）；看不清或没有明显主题只选 none。", "Theme & setting", true),
        new SeedType("adult_elements", "成人元素", new[]
        {
            new SeedValue("cleavage", "低胸/乳沟", NameEn: "Cleavage"),
            new SeedValue("panty_shot", "走光/裙底视角", NameEn: "Panty shot"),
            new SeedValue("partial_nudity", "半裸/部分裸露", NameEn: "Partial nudity"),
            new SeedValue("nudity", "全裸", NameEn: "Nudity"),
            new SeedValue("wet_clothes", "湿衣", NameEn: "Wet clothes"),
            new SeedValue("see_through", "透色/透视", NameEn: "See-through"),
            new SeedValue("undressing", "脱衣/解扣", NameEn: "Undressing"),
            new SeedValue("open_clothes", "敞开衣襟", NameEn: "Open clothes"),
            new SeedValue("bondage", "束缚/捆绑", NameEn: "Bondage"),
            new SeedValue("petplay", "宠物扮演", NameEn: "Petplay"),
            new SeedValue("sex_toy", "性玩具", NameEn: "Sex toy"),
            new SeedValue("masturbation", "自慰", NameEn: "Masturbation"),
            new SeedValue("oral_sex", "口交", NameEn: "Oral sex"),
            new SeedValue("paizuri", "乳交", NameEn: "Paizuri"),
            new SeedValue("handjob", "手交", NameEn: "Handjob"),
            new SeedValue("footjob", "足交", NameEn: "Footjob"),
            new SeedValue("vaginal_sex", "插入式性交", NameEn: "Vaginal sex"),
            new SeedValue("anal_sex", "肛交", NameEn: "Anal sex"),
            new SeedValue("group_sex", "多人性行为", NameEn: "Group sex"),
            new SeedValue("ahegao", "阿黑颜", NameEn: "Ahegao"),
            new SeedValue("orgasm", "高潮", NameEn: "Orgasm"),
            new SeedValue("tentacles", "触手", NameEn: "Tentacles"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "多选成人向元素：只在明显可见时选择；rating 仍单独评定整体内容分级，不因本类型非空而改变。cleavage=低胸/明显乳沟；panty_shot=走光/裙底视角；partial_nudity=半裸/部分裸露；nudity=全裸；wet_clothes=湿衣贴身；see_through=透色/透视；undressing=脱衣/解扣/脱到一半；open_clothes=敞开衣襟；bondage=绳索/镣铐等束缚；petplay=宠物扮演（项圈牵引等）；sex_toy=性玩具；masturbation=自慰；oral_sex=口交；paizuri=乳交；handjob=手交；footjob=足交；vaginal_sex=插入式性交；anal_sex=肛交；group_sex=多人性行为；ahegao=夸张高潮表情；orgasm=明显高潮；tentacles=触手。可同时选多项；没有成人元素或无法判断只选 none。", "Adult elements", true)
    };

    public static IReadOnlyList<SeedType> LegacyV3Definitions { get; } =
        LegacyV2Definitions.Concat(MultiSelectDefinitions).ToArray();

    /// <summary>
    /// builtin-v4: closeup becomes multi-select, a dedicated foot_decor type is added, and the
    /// foot/hosiery/shoe values move out of accessories into foot_decor.
    /// </summary>
    public static IReadOnlyList<SeedType> LegacyV4Definitions { get; } = new[]
    {
        LegacyV2Definitions[0],
        LegacyV2Definitions[1] with
        {
            MultiSelect = true,
            Description = "多选：按画面中明显可见的身体部位特写选出所有项，可以同时选多个（如 foot + legs）。foot=足部特写明显；hand=手部特写明显；chest=胸部特写明显；legs=腿部特写明显；thighs=大腿特写明显；hips=臀部特写明显；armpits=腋下特写明显；navel=肚脐特写明显。no_closeup=有人物或人物画像但无明显身体部位特写，它与任何身体部位特写值互斥，不可同时选。none=画面中没有人物、不适用或无法判断（系统无值，不可与其他值同选）。不要混淆 no_closeup 与 none。"
        },
        new SeedType("foot_decor", "足部装饰", new[]
        {
            new SeedValue("cotton_socks", "棉袜", NameEn: "Cotton socks"),
            new SeedValue("black_stockings", "黑丝", NameEn: "Black stockings"),
            new SeedValue("white_stockings", "白丝", NameEn: "White stockings"),
            new SeedValue("other_color_stockings", "其他颜色丝袜", NameEn: "Other color stockings"),
            new SeedValue("thighhighs", "过膝袜", NameEn: "Thigh-highs"),
            new SeedValue("garter_belt", "吊袜带", NameEn: "Garter belt"),
            new SeedValue("tabi_socks", "足袋", NameEn: "Tabi socks"),
            new SeedValue("barefoot", "裸足", NameEn: "Barefoot"),
            new SeedValue("high_heels", "高跟鞋", NameEn: "High heels"),
            new SeedValue("mary_janes", "玛丽珍鞋", NameEn: "Mary Jane shoes"),
            new SeedValue("loafers", "乐福鞋", NameEn: "Loafers"),
            new SeedValue("sneakers", "运动鞋", NameEn: "Sneakers"),
            new SeedValue("boots", "靴子", NameEn: "Boots"),
            new SeedValue("sandals", "凉鞋", NameEn: "Sandals"),
            new SeedValue("slippers", "拖鞋", NameEn: "Slippers"),
            new SeedValue("japanese_sandals", "木屐/草履", NameEn: "Geta & zori"),
            new SeedValue("other_shoes", "其他鞋", NameEn: "Other shoes"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "多选足部装饰：按画面中实际可见的袜类、丝袜、鞋履与赤足选择。cotton_socks=棉袜（棉质短袜/学生袜/及膝棉袜；白色棉袜也选它，不选白丝）；black_stockings=黑丝（黑色透肉丝袜/黑丝连裤袜/黑丝长筒袜）；white_stockings=白丝（白色丝袜/透肉白色连裤袜/长筒袜）；other_color_stockings=其他颜色丝袜（肉色/灰色/蓝色等非黑非白丝袜）；thighhighs=明显过膝的长袜款式（可与颜色/材质同时选）；garter_belt=吊袜带；tabi_socks=日式足袋；barefoot=裸足（明确没有穿袜或鞋，不与任何袜/鞋同选）。鞋履：high_heels=高跟鞋；mary_janes=玛丽珍鞋（脚背搭带圆头鞋）；loafers=乐福鞋；sneakers=运动鞋；boots=靴子；sandals=凉鞋；slippers=拖鞋；japanese_sandals=木屐/草履；other_shoes=其他明显鞋类。可同时选袜/丝袜+鞋（例如 black_stockings + high_heels），但同一双袜/鞋只选最符合的一个颜色/材质项；画面没有脚/无法判断只选 none。", "Footwear & hosiery", true),
        LegacyV2Definitions[2],
        MultiSelectDefinitions[0],
        MultiSelectDefinitions[1] with
        {
            Values = MultiSelectDefinitions[1].Values.Where(v => v.Key is not ("stockings" or "thighhighs" or "pantyhose" or "garter_belt" or "boots" or "high_heels")).ToArray(),
            Description = "多选：只选人物身上可见的头部/颈部/手部配饰；服装归 outfit，袜子/丝袜/吊袜带/鞋履/裸足归 foot_decor，武器、伞和普通道具归 props。glasses=眼镜；sunglasses=太阳镜；mask=口罩/遮住口鼻的面罩；eyepatch=单眼眼罩；blindfold=遮眼布；hat=帽子；hair_ornament=发饰/发带；ribbon=蝴蝶结/丝带；crown=王冠/头冠（含 tiara）；veil=面纱；choker=颈链/颈圈；necklace=项链；earrings=耳饰；gloves=手套；bag=包/书包；headphones=耳机；scarf=围巾。可同时选多项，例如 glasses + ribbon + gloves；没有相关配饰时只选 none。"
        },
        MultiSelectDefinitions[2],
        MultiSelectDefinitions[3],
        MultiSelectDefinitions[4],
        MultiSelectDefinitions[5],
        MultiSelectDefinitions[6],
        MultiSelectDefinitions[7]
    };

    /// <summary>
    /// builtin-v5: open-ended, model-generated values for identities and provenance. Each open
    /// type keeps only the none sentinel in tag_values; positives live in image_open_tags.
    /// </summary>
    public static IReadOnlyList<SeedType> OpenDefinitions { get; } = new[]
    {
        new SeedType("ip", "作品 IP", new[]
        {
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        },
        "开放式多选：根据人物、画风、服装、道具、标志等可靠线索识别所属 IP/作品；必要时使用联网搜索核对。每个值写一个名称。知道官方名称时写官方名称，知道常用民间简称/缩写时再单独写一条（例如 Neon Genesis Evangelion 与 EVA）。多个作品/联动分别输出；不能确定、只是风格相似或没有明显 IP 线索时只输出 none。不要把角色名误当 IP，不要猜测。",
        "IP & franchise", true, true),
        new SeedType("character", "角色", new[]
        {
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        },
        "开放式多选：根据图中人物的发型、服装、标志性道具等可见特征识别角色；必要时联网搜索核对。每个值写一个角色，优先常用中文名并附原文/英文名，例如 绫波丽 / Rei Ayanami。多个角色分别输出；cosplay 仍要识别所扮演的原作角色。无法可靠确认时只输出 none；不要把普通人物或原创角色硬归为知名作品。",
        "Characters", true, true),
        new SeedType("coser", "Coser", new[]
        {
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        },
        "开放式多选：仅当图中是真人 cosplay 且有公开水印、账号、服饰对照或可靠来源能确认 Coser 本人身份时，写其公开名字或平台账号（如 微博@xxx、X@xxx）。不要填写摄影师、画师或无法确认的普通人物；角色身份必须填在 character，不要与 coser 混淆。无法可靠确认时只输出 none；多个 coser 分别输出。",
        "Cosplayer", true, true),
        new SeedType("source_platform", "来源平台", new[]
        {
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        },
        "开放式多选：根据原帖链接、可见水印或可靠检索结果标注图片来源平台；优先使用 微博、X、Pixiv 这三个名称，其他平台写简短通用名。可以多平台；不要仅凭画风猜平台。无法确认时只输出 none。",
        "Source platform", true, true),
        new SeedType("source_url", "原帖链接", new[]
        {
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        },
        "开放式多选：填写能直接定位到该图片原帖的完整 URL（必须是 http:// 或 https://），优先作者本人发布的原帖；不要填个人主页、搜索页、图片 CDN 或转载聚合页。必要时联网搜索交叉验证，多个可验证原帖可各写一条，每个值只写一个 URL；无法验证时只输出 none，严禁编造链接。",
        "Original post link", true, true)
    };

    public static IReadOnlyList<SeedType> LegacyV5Definitions { get; } =
        LegacyV4Definitions.Concat(OpenDefinitions).ToArray();

    // Keep the content description stable so adding a sibling does not expire v5 assignments.
    public static IReadOnlyList<SeedType> LegacyV6Definitions { get; } = LegacyV5Definitions
        .Select(type => type.Key == "content" ? type with
        {
            Values = [.. type.Values[..^1], new SeedValue("game_screenshot", "游戏截图", NameEn: "Game screenshot"), type.Values[^1]]
        } : type)
        .Append(new SeedType("official_cg_url", "官方 CG 套图链接",
            [new SeedValue("none", "无", IsNone: true, NameEn: "None")],
            "仅限游戏 CG。联网核实游戏官方发布者、当前图片与同组 CG 的对应关系，填写能直接定位这套图的官方发布页完整 HTTP(S) 链接。官网首页、账号主页、转载、玩家截图或无法证明同套时填 none。", "Official CG set URL", true, true))
        .ToArray();

    // builtin-v7: add Bilibili and 小红书 to preferred source platforms.
    public static IReadOnlyList<SeedType> LegacyV7Definitions { get; } = LegacyV6Definitions
        .Select(type => type.Key == "source_platform" ? type with
        {
            Description = "开放式多选：根据原帖链接、可见水印或可靠检索结果标注图片来源平台；优先使用 Bilibili、小红书、微博、X、Pixiv 这些名称，检索时优先查找 Bilibili 和小红书，其他平台写简短通用名。可以多平台；不要仅凭画风猜平台。无法确认时只输出 none。"
        } : type)
        .ToArray();

    // builtin-v8: treat 微博、X、Pixiv、Bilibili and 小红书 as equal preferred platforms while allowing others.
    public static IReadOnlyList<SeedType> LegacyV8Definitions { get; } = LegacyV7Definitions
        .Select(type => type.Key == "source_platform" ? type with
        {
            Description = "开放式多选：根据原帖链接、可见水印或可靠检索结果标注图片来源平台；优先使用 微博、X、Pixiv、Bilibili、小红书 这些名称，检索时优先查找这五个平台，但图片也可能来自其他平台，应按实际来源写简短通用名；可以多平台；不要仅凭画风猜平台。无法确认时只输出 none。"
        } : type)
        .ToArray();

    public static IReadOnlyList<SeedType> Definitions { get; } = LegacyV8Definitions
        .Select(type => type.Key == "content" ? type with
        {
            Values = type.Values.Where(v => v.Key != "game_screenshot")
                .Select(v => v.Key == "game_cg" ? new SeedValue("game", "游戏", NameEn: "Game") : v).ToArray(),
            Description = type.Description.Replace("game_cg=游戏立绘/CG",
                "game=游戏截图、游戏内界面、立绘、过场、游戏 CG 和游戏壁纸，不限官方或非官方")
        } : type)
        .ToArray();

    /// <summary>
    /// Shipped builtin-v1 definitions, retained only to recognize a pristine old built-in library
    /// that can be upgraded automatically to builtin-v2. User-customized libraries are not touched.
    /// </summary>
    public static IReadOnlyList<SeedType> LegacyV1Definitions { get; } = new[]
    {
        new SeedType("content", "内容", new[]
        {
            new SeedValue("photo", "照片", NameEn: "Photo"),
            new SeedValue("animation", "动画", NameEn: "Animation"),
            new SeedValue("screenshot", "截图", NameEn: "Screenshot"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "按画面内容单选：photo=实拍照片；animation=动画、动漫或扁平插画/矢量插画风格的画面；screenshot=屏幕截图或软件界面捕获；none=无法判断或不适用。", "Content"),
        new SeedType("closeup", "人物特写", new[]
        {
            new SeedValue("no_closeup", "无明显特写", NameEn: "No close-up"),
            new SeedValue("foot", "足部", NameEn: "Foot"),
            new SeedValue("hand", "手部", NameEn: "Hand"),
            new SeedValue("chest", "胸部", NameEn: "Chest"),
            new SeedValue("none", "无", IsNone: true, NameEn: "None")
        }, "按画面中的人物特写单选：no_closeup=有人物或人物画像但无明显身体部位特写；foot=足部特写明显；hand=手部特写明显；chest=胸部特写明显；none=画面中没有人物、不适用或无法判断。不要混淆 no_closeup 与 none。", "Close-up")
    };

    public static TagLibrary CreateLibrary() => CreateLibrary(Definitions, Version);

    public static TagLibrary CreateLegacyV8Library() => CreateLibrary(LegacyV8Definitions, LegacyV8Version);

    public static bool IsPristineLegacyV8(TagLibrary library)
        => string.Equals(library.Version, LegacyV8Version, StringComparison.OrdinalIgnoreCase) &&
           TagLibraryRules.DefinitionsEqual(library, CreateLegacyV8Library().Types);

    public static TagLibrary CreateLegacyV7Library() => CreateLibrary(LegacyV7Definitions, LegacyV7Version);

    public static bool IsPristineLegacyV7(TagLibrary library)
        => string.Equals(library.Version, LegacyV7Version, StringComparison.OrdinalIgnoreCase) &&
           TagLibraryRules.DefinitionsEqual(library, CreateLegacyV7Library().Types);

    public static TagLibrary CreateLegacyV6Library() => CreateLibrary(LegacyV6Definitions, LegacyV6Version);

    public static bool IsPristineLegacyV6(TagLibrary library)
        => string.Equals(library.Version, LegacyV6Version, StringComparison.OrdinalIgnoreCase) &&
           TagLibraryRules.DefinitionsEqual(library, CreateLegacyV6Library().Types);

    public static TagLibrary CreateLegacyV5Library() => CreateLibrary(LegacyV5Definitions, LegacyV5Version);

    public static bool IsPristineLegacyV5(TagLibrary library)
        => string.Equals(library.Version, LegacyV5Version, StringComparison.OrdinalIgnoreCase) &&
           TagLibraryRules.DefinitionsEqual(library, CreateLegacyV5Library().Types);

    public static TagLibrary CreateLegacyV4Library() => CreateLibrary(LegacyV4Definitions, LegacyV4Version);

    public static TagLibrary CreateLegacyV3Library() => CreateLibrary(LegacyV3Definitions, LegacyV3Version);

    public static TagLibrary CreateLegacyV2Library() => CreateLibrary(LegacyV2Definitions, LegacyV2Version);

    public static TagLibrary CreateLegacyV1Library() => CreateLibrary(LegacyV1Definitions, LegacyV1Version);

    public static bool IsPristineLegacyV3(TagLibrary library)
        => string.Equals(library.Version, LegacyV3Version, StringComparison.OrdinalIgnoreCase) &&
           TagLibraryRules.DefinitionsEqual(library, CreateLegacyV3Library().Types);

    public static bool IsPristineLegacyV2(TagLibrary library)
        => string.Equals(library.Version, LegacyV2Version, StringComparison.OrdinalIgnoreCase) &&
           TagLibraryRules.DefinitionsEqual(library, CreateLegacyV2Library().Types);

    public static bool IsPristineLegacyV1(TagLibrary library)
        => string.Equals(library.Version, LegacyV1Version, StringComparison.OrdinalIgnoreCase) &&
           TagLibraryRules.DefinitionsEqual(library, CreateLegacyV1Library().Types);

    public static bool IsPristineLegacyV4(TagLibrary library)
        => string.Equals(library.Version, LegacyV4Version, StringComparison.OrdinalIgnoreCase) &&
           TagLibraryRules.DefinitionsEqual(library, CreateLegacyV4Library().Types);

    private static TagLibrary CreateLibrary(IReadOnlyList<SeedType> definitions, string version)
    {
        var valueId = 1;
        var types = new List<TagTypeDefinition>();
        for (var typeIndex = 0; typeIndex < definitions.Count; typeIndex++)
        {
            var seed = definitions[typeIndex];
            var values = seed.Values.Select((value, valueIndex) =>
                new TagValueDefinition(valueId++, typeIndex + 1, value.Key, value.Name, value.IsNone, valueIndex, value.NameEn)).ToList();
            types.Add(new TagTypeDefinition(typeIndex + 1, seed.Key, seed.Name, typeIndex, values, seed.Description, seed.NameEn, seed.MultiSelect, seed.IsOpen));
        }

        return new TagLibrary(version, types);
    }
}
