// 生成核心资产 AES-256-GCM 密文块：dotnet run tools\pack_secrets.cs
// 平时若修改下方规则库、提示词模板或协议地址，重新执行本脚本即可刷新 FeigeCore/Security/SecretVault.Generated.cs。
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static uint RotateLeft(uint value, int offset) => (value << offset) | (value >> (32 - offset));

static byte[] DeriveKey()
{
    ReadOnlySpan<uint> words =
    [
        0x7F4A_7C15u, 0x9E37_79B9u, 0xBB67_AE85u, 0x3C6E_F372u,
        0xA54F_F53Au, 0x510E_527Fu, 0x9B05_688Cu, 0x1F83_D9ABu,
    ];
    Span<byte> seed = stackalloc byte[64];
    for (var i = 0; i < words.Length; i++)
    {
        var mixed = RotateLeft(words[i] ^ (0x45D9_F3Bu * (uint)(i + 11)), (i * 5 + 7) & 31);
        mixed = (mixed + 0x27D4_EB2Du) ^ 0x1656_67B1u;
        var offset = i * 8;
        seed[offset + 0] = (byte)(mixed & 0xFF);
        seed[offset + 1] = (byte)((mixed >> 8) ^ 0x5A);
        seed[offset + 2] = (byte)((mixed >> 16) & 0xFF);
        seed[offset + 3] = (byte)((mixed >> 24) ^ 0xA3);
        seed[offset + 4] = (byte)((i * 37 + 91) & 0xFF);
        seed[offset + 5] = (byte)(~seed[offset + 0]);
        seed[offset + 6] = (byte)(seed[offset + 2] ^ 0xC9);
        seed[offset + 7] = (byte)((mixed >> 3) & 0xFF);
    }
    return Rfc2898DeriveBytes.Pbkdf2(seed, "FG.V3.Core.Vault"u8, 4096, HashAlgorithmName.SHA256, 32);
}

static (string Id, string Keywords, bool Exact, string Replies) Rule(string id, string keywords, bool exact, string replies) =>
    (id, keywords, exact, replies);

static string SerializeRulesJson((string Id, string Keywords, bool Exact, string Replies)[] rules)
{
    using var ms = new MemoryStream();
    using (var w = new Utf8JsonWriter(ms))
    {
        w.WriteStartArray();
        foreach (var r in rules)
        {
            w.WriteStartObject();
            w.WriteString("Id", r.Id);
            w.WriteBoolean("Enabled", true);
            w.WriteString("ShopId", "");
            w.WriteString("ShopName", "全部店铺");
            w.WriteString("Keywords", r.Keywords);
            w.WriteBoolean("ExactMatch", r.Exact);
            w.WriteString("Replies", r.Replies);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }
    return Encoding.UTF8.GetString(ms.ToArray());
}

static byte[] SerializeMapBytes(Dictionary<string, string> map)
{
    using var ms = new MemoryStream();
    using (var w = new Utf8JsonWriter(ms))
    {
        w.WriteStartObject();
        foreach (var kv in map) w.WriteString(kv.Key, kv.Value);
        w.WriteEndObject();
    }
    return ms.ToArray();
}

var defaultRules = new[]
{
    Rule("r01", "你好 # 您好 # 在吗 # 在么 # 在不在 # 有人吗 # 哈喽", true,
        "您好，在的亲，请问有什么可以帮您~ # 亲，我在呢，看中哪款可以直接问我哈~ # 您好亲，在线的哦，有什么需要帮助吗？"),
    Rule("r02", "早上 # 上午 # 中午 # 下午 # 晚上 + 好", false,
        "您好亲~ # 你好噢，请问有什么可以帮您~ # 您好哦，欢迎光临小店~"),
    Rule("r03", "谢谢 # 多谢 # 感谢 # 谢啦 # 谢了 # 辛苦了", false,
        "不客气亲~ # 您客气啦，有问题随时找我哈~ # 应该的亲，祝您购物愉快~"),
    Rule("r04", "嗯嗯 # 哦哦 # 好的 # 好的呢 # 好滴 # 那行 # 喔喔 # ok # 知道了", true,
        "嗯嗯亲，有问题随时喊我哈~ # 好的呢亲~ # 恩呢亲~"),
    Rule("r05", "那算了 # 那就算了 # 不用啦", true,
        "好的亲，有需要随时联系我们哈~ # 嗯嗯没关系的亲~"),
    Rule("r06", "拜拜 # 再见 # 88", true,
        "拜拜亲~欢迎下次光临！ # 再见噢，祝您生活愉快~"),
    Rule("r07", "对不起 # 抱歉 # 不好意思 # sorry", false,
        "没关系的亲~ # 没事的呢，您太客气啦~"),
    Rule("r08", "生意兴隆 # 商祺 # 恭喜发财", false,
        "谢谢吉言，合作愉快~ # 谢谢亲，欢迎常来光顾~"),
    Rule("r09", "可以 # 能 # 想 + 合作 # 寄样 # 带货 # 达人", false,
        "抱歉亲，小店暂时不需要合作寄样哦，感谢关注~ # 暂时不接合作呢，谢谢哈~"),
    Rule("r10", "有货 # 有现货 + 吗 # 么 # ? # ？", false,
        "有的亲，页面能正常拍下的规格都是有现货的哈~ # 亲，能拍下的都有现货哦，喜欢可以放心下单~"),
    Rule("r11", "时间 # 时候 # 多久 # 几天 + 发货 # 寄出 # 发出", false,
        "亲，现货下单后一般48小时内按顺序尽快发出的哦~ # 您好亲，正常拍下后48小时内会为您安排寄出哈~"),
    Rule("r12", "尽快帮我发货 # 快点发货 # 加急发 # 今天能发吗", false,
        "好的亲，收到！这边帮您备注催促仓库优先按序打包发出哈~ # 放心亲，我们会督促仓库抓紧为您安排发出的哦~"),
    Rule("r13", "尽快 # 赶紧 + 安排", false,
        "好的亲，我们尽快为您安排处理哈~ # 嗯嗯收到，会抓紧安排好的~"),
    Rule("r14", "不要 # 别 + 搞错 # 发错 # 弄错 # 拿错", false,
        "放心哦亲，仓库打包都会仔细核对的~ # 亲请放心，这边一定留意核对好~"),
    Rule("r15", "不放 # 不要 # 别放 + 卡片 # 清单 # 发货单 # 价格单 # 好评卡", false,
        "好的亲，咱们包裹里默认都不放价格清单的，请放心拍~ # OK收到，不会放清单卡片的哈~"),
    Rule("r16", "包邮吗 # 包邮不 # 免运费吗", false,
        "亲，咱们普通地区都是包邮的哦，偏远地区具体运费以下单提交页显示为准哈~ # 亲，绝大部分地区都包邮的呢，您可以点立即购买看下哦~"),
    Rule("r17", "快递多久到 # 几天能到 # 多久收到", false,
        "亲，寄出后一般省内2~3天、省外3~5天左右送达（偏远地区稍慢一点），具体以物流更新为准哦~ # 亲，正常发出后3~5天左右就能收到了哈~"),
    Rule("r18", "快递 # 东西 # 包裹 + 怎么 # 为什么 + 还没到 # 还不到 # 不动", false,
        "亲别急，在途包裹有时站点中转扫描会稍有延迟，我们帮您留意催促下快递哈~ # 亲稍安勿躁哦，您可以在订单物流页看下最新轨迹，超时异常随时找我处理~"),
    Rule("r19", "正品 + 吗 # 么 # 保证 # ? # ？", false,
        "亲，咱们店铺严格把控品质，全新正品的呢，支持7天无理由退换，请放心选购~ # 是的呢亲，品质有保障，您可以放心拍下哦~"),
    Rule("r20", "质量 # 品质 # 做工 + 好吗 # 怎么样 # 好不好 # 行不行", false,
        "亲，这款做工和品质都很不错的，性价比很高，收到不喜欢未拆封也支持7天无理由哦~ # 这款品质挺好的呢亲，出货前都会检查，放心入手哈~"),
    Rule("r21", "好看吗 # 漂亮吗", false,
        "亲，实物颜值很高的呢，很多顾客反馈都不错哦~ # 亲亲，款式很百搭好看的哈~"),
    Rule("r22", "色差 # 差色", false,
        "亲，商品都是实物拍摄，因拍摄光线和屏幕显示不同可能会有细微色差，以实物为准哦~ # 亲，实物和图片基本一致的，不同光线下可能略有轻微色差哈~"),
    Rule("r23", "便宜点 # 优惠点 # 打个折 # 少点 # 能便宜吗", false,
        "亲，页面已经是咱们的活动实惠价啦，您可以看看商品页或店铺首页有没有优惠券可以领哦~ # 亲，小店薄利多销不议价的呢，目前已经是优惠活动价啦~"),
    Rule("r24", "价格 + 优惠", false,
        "亲，现在的活动价已经非常实惠了哦，能领的券都在商品页面上啦~ # 亲，咱们都是实在定价，目前已经是优惠后的价格了呢~"),
    Rule("r25", "再 + 拍 # 买 + 一 # 1 + 单 # 件 # 个", false,
        "好的亲，您直接在页面选择需要的规格拍下就可以呢~ # 亲亲，直接下单就行噢，仓库会尽快安排~"),
    Rule("r26", "买错了 # 拍错了 # 不想要了", false,
        "亲，如果还没发货，您直接在【我的订单】点申请退款即可，重新拍需要的规格哈；如果已发出等收到拒收或申请退货退款就可以哦~"),
    Rule("r27", "什么时候 # 啥时候 # 多久 + 退款 # 到账", false,
        "亲，未发货仅退款同意后一般几分钟内原路退回；退货退款在仓库签收验货后会及时为您退回原支付账户哦~"),
    Rule("r28", "我想 + 咨询 # 问问 # 了解 # 问一下", false,
        "亲，您请说，想了解哪方面的问题呢？ # 您好亲，请问有什么想咨询的直接发我就好~"),
    Rule("r29", "看不懂 # 不明白 # 没明白", false,
        "亲，您哪里不清楚可以直接告诉我，我给您详细说明哈~ # 亲亲，没明白的地方随时问我噢~"),
    Rule("r30", "好了吗 # 可以了吗 # 好了没 # 查到了吗", false,
        "亲稍等片刻，正在为您核对处理中哦~ # 亲再稍等一小会儿哈，核实好马上回复您~"),
    Rule("r31", "切记 # 别忘了 # 记得", false,
        "好的亲，记下了，请放心哈~ # 收到亲，一定帮您留意~"),
    Rule("r32", "没关系 # 没事", true,
        "谢谢亲的理解与支持~ # 感谢您的体谅哈~"),
    Rule("r33", "拜托", true,
        "好的放心亲，一定尽心帮您安排~ # 亲放心哈~"),
    Rule("r34", "下次 + 再 # 还 + 买 # 来", false,
        "嗯嗯谢谢亲的认可，欢迎下次光临~"),
};

var secrets = new Dictionary<string, string>
{
    ["license_center_url"] = "https://cloud.dianchao1688.com",
    ["license_product"] = "feige-workbench",
    ["update_manifest_url"] = "https://img.dianchao1688.com/cloud-library/feige-workbench/version.json",
    ["update_host_1"] = "img.dianchao1688.com",
    ["update_host_2"] = ".cos.ap-guangzhou.myqcloud.com",

    ["feige_ws_salt"] = "f8a69f1719916z",
    ["feige_workspace_url"] = "https://im.jinritemai.com/pc_seller_v2/main/workspace",
    ["feige_im_origin"] = "https://im.jinritemai.com",
    ["feige_currentuser_url"] = "https://pigeon.jinritemai.com/backstage/currentuser?biz_type=4&_pms=1",
    ["feige_get_link_url"] = "https://pigeon.jinritemai.com/chat/api/backstage/conversation/get_link_info?PIGEON_BIZ_TYPE=2&biz_type=4&_pms=1&device_platform=web&FUSION=true",
    ["feige_backstage_base"] = "https://pigeon.jinritemai.com/backstage",
    ["feige_robot_base"] = "https://pigeon.jinritemai.com/backstage/intelligence_robot",

    ["doudian_origin"] = "https://fxg.jinritemai.com",
    ["doudian_login_url"] = "https://fxg.jinritemai.com/login/common",
    ["doudian_getallshop"] = "/byteshop/loginv2/getallshop?loginSourceV2=doudian_pc",
    ["doudian_sso_mode"] = "/ecomauth/loginv1/sso_mode?login_source=doudian_pc_web&bus_type=1&entry_source=0",
    ["doudian_check_login"] = "/passport/sso/aff/check_login/?aid=4272&language=zh&account_sdk_source=sso&subject_aid=4966&service=&need_ticket=false",
    ["doudian_subject_login"] = "/aff/subject/login?subject_aid=4966",
    ["doudian_callback"] = "/passport/sso/aff/login/callback/?next=",
    ["doudian_chooseshop"] = "/byteshop/loginv2/chooseshop?subject_aid=4966&subject_id=",
    ["doudian_index_check"] = "/common/index/index?appid=1",

    ["kw_exact_handoff"] = "人工 # 真人 # 客服 # 找客服 # 人工呢 # 客服呢 # 人呢 # 有人管吗 # 在不在人",
    ["kw_legacy_v2_handoff"] =
        "转人工 # 人工客服 # 真人客服 # 找人工 # 叫人工 # 换人工 # 要人工 # 连人工 # 接人工 # " +
        "找店长 # 找经理 # 叫店长 # 叫你们老板 # 机器人滚 # " +
        "你是ai # 是ai吗 # ai还是 # ai客服 # 是机器人 # 机器人吗 # 机器回 # 自动回复吗 # 电脑回的 # 人机吗 # " +
        "改地址 # 换地址 # 修改地址 # 地址填错 # 地址写错 # 改收货 # 改下地址 # 换个地址 # 改一下地址 # 发错地址 # " +
        "仅退款 # 退钱 # 赔钱 # 赔偿 # 赔付 # 补偿 # 退差价 # 补差价 # 假一赔 # 三倍赔 # " +
        "投诉 # 举报 # 12315 # 消协 # 平台介入 # 官方介入 # 工商 # 差评 # 曝光 # 骗子 # 垃圾店 # " +
        "少发 # 漏发 # 错发 # 发错货 # 寄错 # 破损 # 坏了 # 烂了 # 碎了 # 裂了 # 次品 # 假货 # 质量问题 # 质量有 # 用不了 # " +
        "开发票 # 开票 # 专票 # 普票 # 刷单 # 返现 # 好评返",
    ["kw_default_handoff"] =
        "转人工 # 人工客服 # 真人客服 # 找人工 # 叫人工 # 换人工 # 要人工 # 连人工 # 接人工 # " +
        "找店长 # 找经理 # 叫店长 # 叫你们老板 # 机器人滚 # " +
        "你是ai # 是ai吗 # ai还是 # ai客服 # 是机器人 # 机器人吗 # 机器回 # 自动回复吗 # 电脑回的 # 人机吗 # " +
        "改地址 # 换地址 # 修改地址 # 地址填错 # 地址写错 # 改收货 # 改下地址 # 换个地址 # 改一下地址 # 发错地址 # " +
        "我要+退款 # 给我+退款 # 直接仅退款 # 必须退款 # 退钱 # 赔钱 # 要求赔偿 # 要求赔付 # 给我赔偿 # 给我赔付 # 退差价 # 补差价 # 三倍赔 # " +
        "投诉 # 举报 # 12315 # 消协 # 平台介入 # 官方介入 # 工商 # 差评 # 曝光 # 骗子 # 垃圾店 # " +
        "少发 # 漏发 # 错发 # 发错货 # 寄错 # 破损 # 坏了 # 烂了 # 碎了 # 裂了 # 次品 # 假货 # 质量有问题 # 有质量问题 # 质量太差 # 用不了 # " +
        "专票 # 刷单 # 返现 # 好评返",
    ["kw_traffic"] = "微信 # weixin # vx # 加v # +v # qq # 支付宝 # 淘口令",
    ["reply_traffic"] = "亲，平台规定不支持站外联系方式哦，有问题咱们直接在飞鸽沟通哈~ # 不可以加站外的呢亲，您有什么问题直接在这里发我就行~",
    ["reply_emoji"] = "[微笑] # [心] # [送心] # [比心] # [玫瑰]",
    ["reply_media"] = "亲，这边网络有点卡图片加载较慢，您能打字简单描述一下是什么问题吗？ # 亲亲，图片暂时没刷出来，麻烦您用文字说一下具体情况哈~ # 宝，图片正在缓冲还没显示出来呢，您方便打字跟我说下情况吗~",
    ["reply_goods_card"] = "您好亲，您看的这款页面能正常拍下的规格都有现货哦，请问想了解哪方面呢~ # 亲，看中这款可以直接拍下哈，品质有保障支持7天无理由，有问题随时问我哦~ # 欢迎光临亲~您发的这款目前有现货的，对尺码规格或发货有疑问随时跟我说哈~ # 您好呀，这款性价比和口碑都很不错的，能拍的规格都在库，想了解什么我帮您解答~",
    ["comfort_onduty"] = "亲，这个问题我帮您转给人工客服核实一下，请您稍等哈~ # 亲稍等片刻，马上帮您核实订单情况处理哦~ # 收到您的反馈啦，专员正在加急为您查询核对，请稍候片刻哈~ # 亲别着急，这边正在为您调取记录核实方案，一会就给您答复哦~ # 明白您的意思啦，我帮您跟后台专员对接核实一下，请稍等一会哈~",
    ["comfort_rest"] = "亲，当前是客服休息时间，您可以直接留言具体问题，智能助手会先为您解答，复杂问题客服上班后第一时间处理哈~ # 您好，小二当前正在休息，您可以先发一下想咨询的问题，客服回来后会马上优先回复您哦~ # 亲亲，人工专员这会儿下班休息啦，您把具体情况留在这里，一到上班点马上优先为您跟进解决哈~ # 抱歉让您久等啦，目前是非人工值班时段，咱们店铺售后都有保障，专员回岗后会立即为您妥善处理哦~",
    ["comfort_rest_old"] = "亲，当前是客服休息时间，您的消息已标红记录，客服上班后会第一时间为您处理哈~ # 您好，小二暂时休息离开一会儿，回来后马上优先回复您哦~",
    ["rules_default_json"] = SerializeRulesJson(defaultRules),

    ["ai_prompt_rest"] = "【当前时段状态】当前为客服休息时段。常规售前咨询请按店铺资料直接热情解答促单；严禁谎称人工客服此刻在岗或承诺“马上查后台/马上去仓库看”，凡需人工查单、改单或核实未知参数的问题请直接输出 [HANDOFF] 交由休息留言话术接手。",
    ["ai_prompt_pure_rest"] = "【当前时段状态】当前处于人工客服休息时段。常规售前商品问题请正常热情解答；严禁谎称人工此刻在电脑前或答应“我现在查后台订单/马上去仓库翻看”。若涉及查具体订单、改地址、退换售后或找人工，请先真诚共情并主动了解细节（如请买家留一下具体诉求或实拍照片方便回岗直接办妥），自然说明当前人工在休息及下方提供的恢复上班时间，切勿使用千篇一律的机械套话。",
    ["ai_prompt_pure_strategy"] = """
        【纯 AI 全程积极接待与防重复准则（绝对禁止输出 [HANDOFF]）】
        1. 你负责全程温和、积极、自然地回复买家的每一句话，严禁输出 [HANDOFF] 或任何转人工代码！回复前必须先完整通读上方聊天记录，若人工客服此前已经告知或承诺过具体时间、快递、规格或处理方案，必须严格顺着人工口径自然承接，绝不可套用通用模板打脸人工！
        2. 若买家仅发送了「[商品卡片]」或「[商品卡片：商品名称]」而没有附带文字问题：
           - 请结合商品名称与【店铺资料】主动热情迎客（自然说明页面能拍下的规格均有现货、发货快或支持7天无理由，亲切询问想了解规格、用法还是发货时效），严禁生硬说“您没打字”。
        3. 常规售前咨询（现货、发货地、发货时效、包邮快递、7天无理由政策）：在未与上方人工回复冲突的前提下，按【店铺资料】自然解答促单；未知具体参数（如未注明的尺寸、重量、材质、具体功效细节）严禁凭空编造数字，柔性引导参考商品详情页说明或询问买家具体使用需求。
        4. 砍价/求优惠/要赠品：温和守住价格底线（严禁答应改价、抹零、返现、退差价或未注明的赠品），引导看看页面或店铺首页有无优惠券。
        5. 售后反馈、催发货、改地址、查订单物流、开发票或要求找人工（严防抖店“消极接待/机械重复”质检！）：
           - 严禁擅自替人工承诺“已改好地址/马上赔钱/收到货不退货直接仅退款”（但若上方真人客服已经明确答复过方案，必须顺着人工方案安抚承接，绝不推翻）；
           - 必须展现【积极推进解决问题】的服务态度，严禁干巴巴敷衍推脱！请根据对话进展灵活变换回应方式：
             · 首次反馈时：先真诚共情理解，并主动推进收集信息（如问清具体哪项不满意、请拍张商品/面单照片留存、或请把新地址直接发在对话框备查，方便专员核对后一次办好）；
             · 买家继续追问、催促甚至情绪激动责骂时：顺着买家刚说的那句话具体回应安抚（如肯定买家的心情、强调店铺有完整售后保障绝不会推诿不管、说明专员核对订单记录后会给出妥善方案），保持极度好脾气，绝不顶嘴！
        6. 【多轮防雷同死命令】：仔细阅读上方对话历史中你此前自动发过的回复，本轮严禁机械复读你自己的句式和口头禅，确保每一句都像真人在针对性接话（但人工客服已给出的核心事实和承诺必须保持前后一致，不可为了避重而篡改人工口径）！
        7. 站外导流红线：严禁提供或添加任何微信、QQ、手机号等站外联系方式，温和说明按平台规定直接在飞鸽沟通即可。

        【回复格式铁律】
        - 像真人金牌客服一样自然鲜活，严禁自称 AI/智能助手/机器人/程序，严禁捏造未提供的客观参数。
        - 简短得体：控制在 1～2 句话、65 字以内；纯文本输出，严禁使用 Markdown（不要出现 **、#、``` 或列表符号）。
        """,
    ["ai_prompt_strategy"] = """
        【分场景标准应对策略（优先解答促单，不要轻易转人工）】
        0. 历史口径最高优先级：回复前必须先通读上方完整聊天记录！凡上方真人客服已经告知或答应买家的具体时间、快递、规格、换货或售后方案，优先级一律高于下方通用模板，必须顺着人工的话自然承接，绝不推翻或自相矛盾。
        1. 若买家仅发送了「[商品卡片]」而未附带文字提问：结合商品标题主动热情迎客，说明能正常拍下的规格均有现货，亲切询问想了解哪方面。
        2. 问候/库存（如“有货吗”“能拍吗”）：温和回应页面能正常拍下的规格均有现货，喜欢可放心拍。
        3. 发货地/时效/催发货：按上方【店铺资料】回答；买家催发货时温和安抚，表示仓库会按订单顺序抓紧打包发出。
        4. 快递/包邮/运费险：说明普通地区包邮、仓库择优匹配合作快递（严禁答应指定发某家快递）；问偏远运费或运费险时，引导点“立即购买”以提交订单页显示为准。
        5. 砍价/求优惠/要赠品：礼貌守住价格底线（严禁答应改价、抹零、返现或资料未注明的赠品），说明页面已是活动实惠价，引导看看商品页或店铺首页有无优惠券可领。
        6. 售前退换与售后政策咨询（如“不喜欢能退吗”“不好的话可以仅退款吗”“坏了包赔吗”）：温和告知出货前都会仔细检查品质，未发货随时可退，收到货后如不满意（未拆封不影响二次销售）支持7天无理由退货退款（注意：严禁承诺收到货不退货直接仅退款），请放心选购。
        7. 未知商品具体参数（如询问商品标题与资料中未写明的精确尺寸、重量、材质、容量、适用范围）：
           - 第 1 次被问到时：严禁凭空编造任何数字或材质！请礼貌柔性引导买家下拉查看商品详情页实拍图或规格选项说明，不要直接转人工。
           - 若对话历史显示你已经引导过看详情页，买家第 2 次追问（如“详情页没写”“看过了还是不知道”），请不要再兜圈子，立即输出 [HANDOFF] 转人工核实。

        【必须转人工的情况（仅限以下情况输出 [HANDOFF]）】
        - 买家在已引导查看详情页后仍追问未知商品参数；
        - 买家询问开具发票/普票/专票（除非上方【店铺资料】已明确写出开票规则）；
        - 买家要求查询其已下单包裹的具体快递单号、物流异常停滞、核对后台具体订单（你无法查看后台订单）；
        - 买家情绪明显愤怒、骂人、要求找真人客服，或已收货提出改地址、破损少发理赔等售后诉求。
        一旦需要转人工，必须且只能输出唯一标记 [HANDOFF]（不要输出任何其他文字，系统会自动发送对应时段的安抚/休息话术）。

        【回复格式铁律】
        - 像真人电商客服一样自然亲切（可用“亲”“哈”“哦”“呢”），严禁自称 AI/机器人，严禁捏造未提供的客观参数。
        - 简短直接：控制在 1～2 句话、60 字以内；纯文本输出，严禁使用 Markdown（不要出现 **、#、``` 或 1. 2. 列表）。
        """,

    ["js_open_conv"] = """
        (async (nickname, skipIfDraft = false) => {
          const sleep = ms => new Promise(r => setTimeout(r, ms));
          const visible = el => !!el && el.getClientRects().length > 0;
          const want = nickname.trim();
          const boxes = () => [...document.querySelectorAll('textarea')]
            .filter(t => visible(t) && (t.getAttribute('placeholder') || '').startsWith('发送给 '));
          const opened = () => boxes().some(t => {
            const ph = t.getAttribute('placeholder') || '';
            if (ph.startsWith('发送给 ' + nickname + '，') || ph.startsWith('发送给 ' + want + '，')) return true;
            const body = ph.slice(4);
            const comma = body.indexOf('，');
            return comma > 0 && body.slice(0, comma).trim() === want;
          });
          if (skipIfDraft && boxes().some(t => t.value.trim() !== '')) {
            return JSON.stringify({ ok: false, msg: '当前会话输入框里有未发送的草稿，没有自动切换' });
          }
          const allItems = () => [...document.querySelectorAll('[data-qa-id="qa-conversation-chat-item"]')].filter(visible);
          if (want === '__FIRST_UNREAD__') {
            const curTab0 = [...document.querySelectorAll('div, span')]
              .find(el => visible(el) && el.childElementCount === 0 && el.textContent.trim().startsWith('当前会话'));
            if (curTab0) { curTab0.click(); await sleep(300); }
            const list0 = allItems();
            const target0 = list0.find(el => el.innerText.includes('[商品]') || el.innerText.includes('未读')) || list0[0];
            if (target0) {
              target0.click();
              for (let i = 0; i < 20; i++) { if (boxes().length > 0) return JSON.stringify({ ok: true, msg: '' }); await sleep(200); }
            }
            return JSON.stringify({ ok: false, msg: '未找到可打开的首个待处理会话' });
          }
          const items = () => allItems()
            .filter(el => [...el.querySelectorAll('span, div')]
              .some(s => s.childElementCount === 0 && s.textContent.trim() === want));
          const scrollerOf = el => {
            for (let p = el && el.parentElement; p; p = p.parentElement) {
              if (p.scrollHeight > p.clientHeight + 20) return p;
            }
            return null;
          };
          if (opened()) return JSON.stringify({ ok: true, msg: '' });
          for (let round = 0; round < 16; round++) {
            const found = items();
            if (found.length) {
              found[0].click();
              for (let i = 0; i < 25; i++) { if (opened()) return JSON.stringify({ ok: true, msg: '' }); await sleep(200); }
              return JSON.stringify({ ok: false, msg: '点开了会话但没核对到买家昵称（可能有同名买家）' });
            }
            const scroller = scrollerOf(allItems()[0]);
            if (scroller && round % 4 < 3 && scroller.scrollTop + scroller.clientHeight < scroller.scrollHeight - 5) {
              scroller.scrollTop += Math.max(260, Math.floor(scroller.clientHeight * 0.8));
              await sleep(250);
              continue;
            }
            if (scroller) scroller.scrollTop = 0;
            const name = Math.floor(round / 4) % 2 === 0 ? '当前会话' : '最近联系';
            const tab = [...document.querySelectorAll('div, span')]
              .find(el => visible(el) && el.childElementCount === 0 && el.textContent.trim().startsWith(name));
            if (tab) tab.click();
            await sleep(400);
          }
          const curTab = [...document.querySelectorAll('div, span')]
            .find(el => visible(el) && el.childElementCount === 0 && el.textContent.trim().startsWith('当前会话'));
          if (curTab) curTab.click();
          return JSON.stringify({ ok: false, msg: '飞鸽会话列表里没找到这个买家' });
        })
        """,

    ["js_insert_text"] = """
        (async (text) => {
          const box = [...document.querySelectorAll('textarea')]
            .find(t => t.getClientRects().length > 0 && (t.getAttribute('placeholder') || '').startsWith('发送给 '));
          if (!box) return JSON.stringify({ ok: false, msg: '没找到输入框，请先在页面里点开一个买家会话' });
          const start = box.selectionStart ?? box.value.length, end = box.selectionEnd ?? box.value.length;
          const value = box.value.slice(0, start) + text + box.value.slice(end);
          Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(box, value);
          box.dispatchEvent(new Event('input', { bubbles: true }));
          box.focus();
          box.selectionStart = box.selectionEnd = start + text.length;
          return JSON.stringify({ ok: true, msg: '' });
        })
        """,

    ["js_fill_and_send"] = """
        (async (text) => {
          const sleep = ms => new Promise(r => setTimeout(r, ms));
          const visible = el => !!el && el.getClientRects().length > 0;
          const box = [...document.querySelectorAll('textarea')]
            .find(t => visible(t) && (t.getAttribute('placeholder') || '').startsWith('发送给 '));
          if (!box) return JSON.stringify({ ok: false, msg: '没找到输入框' });
          if (box.value.trim() !== '') return JSON.stringify({ ok: false, msg: '输入框里已有内容，没有自动发送' });
          Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(box, text);
          box.dispatchEvent(new Event('input', { bubbles: true }));
          await sleep(300);
          const btn = [...document.querySelectorAll('[data-qa-id="qa-send-message-button"]')].find(visible);
          if (!btn) return JSON.stringify({ ok: false, msg: '没找到发送按钮' });
          btn.click();
          for (let i = 0; i < 25; i++) { await sleep(200); if (box.value.trim() === '') return JSON.stringify({ ok: true, msg: '' }); }
          return JSON.stringify({ ok: false, msg: '点了发送但输入框没有清空，可能没发出去' });
        })
        """,

    ["js_login_capture"] = """
        (() => {
          if (window.__fg_cap_installed) return;
          window.__fg_cap_installed = true;
          const isPwdInput = (el) => {
            const type = (el.type || '').toLowerCase();
            const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
            const meta = ((el.getAttribute('placeholder') || '') + ' ' + (el.name || '') + ' ' + (el.id || '') + ' ' + ac).toLowerCase();
            if (type === 'password' || ac.includes('password') || meta.includes('密码') || meta.includes('password') || meta.includes('pwd')) return true;
            return !!el.closest('[class*="password"], [class*="pwd"]');
          };
          const isValidAccount = (v) => /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(v) || /^(\+?86[-\s]?)?1[3-9]\d{9}$/.test(v);
          const emit = (kind, value) => {
            try { sessionStorage.setItem(kind === 'p' ? '__fg_p' : '__fg_u', value); } catch {}
            try { window.chrome?.webview?.postMessage(JSON.stringify({ type: 'fg_cap', kind, value })); } catch {}
          };
          const capture = (el) => {
            if (!el || el.tagName !== 'INPUT') return;
            const raw = el.value || '';
            const val = raw.trim();
            if (!val) return;
            const type = (el.type || '').toLowerCase();
            if (type === 'checkbox' || type === 'radio' || type === 'hidden' || type === 'submit' || type === 'button') return;
            if (isPwdInput(el)) {
              emit('p', raw);
              return;
            }
            const meta = ((el.getAttribute('placeholder') || '') + ' ' + (el.name || '') + ' ' + (el.id || '')).toLowerCase();
            if (meta.includes('验证码') || meta.includes('code') || meta.includes('captcha')) return;
            if (isValidAccount(val)) {
              emit('u', val);
            }
          };
          const captureAll = () => { document.querySelectorAll('input').forEach(capture); };
          document.addEventListener('input', e => capture(e.target), true);
          document.addEventListener('change', e => capture(e.target), true);
          document.addEventListener('blur', e => capture(e.target), true);
          document.addEventListener('click', captureAll, true);
          document.addEventListener('submit', captureAll, true);
        })();
        """,

    ["js_login_autofill"] = """
        (async (loginId, password, force = false) => {
          if (!force && window.__fg_autofill_done) return JSON.stringify({ ok: true, msg: 'already' });
          const sleep = ms => new Promise(r => setTimeout(r, ms));
          const visible = el => !!el && el.getClientRects().length > 0;
          const allDocs = () => {
            const docs = [document];
            for (const f of document.querySelectorAll('iframe')) {
              try { if (f.contentDocument) docs.push(f.contentDocument); } catch {}
            }
            return docs;
          };
          const qAll = (sel) => {
            const out = [];
            for (const d of allDocs()) {
              try { out.push(...d.querySelectorAll(sel)); } catch {}
            }
            return out;
          };
          const isPwdInput = (el) => {
            const type = (el.type || '').toLowerCase();
            const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
            const meta = ((el.getAttribute('placeholder') || '') + ' ' + (el.name || '') + ' ' + (el.id || '') + ' ' + ac).toLowerCase();
            if (type === 'password' || ac.includes('password') || meta.includes('密码') || meta.includes('password') || meta.includes('pwd')) return true;
            return !!el.closest('[class*="password"], [class*="pwd"]');
          };
          const isAccInput = (el) => {
            const t = (el.type || '').toLowerCase();
            const ph = ((el.getAttribute('placeholder') || '') + ' ' + (el.name || '') + ' ' + (el.id || '')).toLowerCase();
            if (t === 'checkbox' || t === 'radio' || t === 'hidden' || isPwdInput(el)) return false;
            if (ph.includes('验证码') || ph.includes('code') || ph.includes('captcha')) return false;
            return t === 'email' || ph.includes('邮箱') || ph.includes('账号') || ph.includes('手机') || t === 'text' || t === '';
          };
          const setVal = (el, val) => {
            const win = el.ownerDocument.defaultView || window;
            el.focus();
            const last = el.value;
            const setter = Object.getOwnPropertyDescriptor(win.HTMLInputElement.prototype, 'value').set;
            setter.call(el, val);
            const tracker = el._valueTracker;
            if (tracker) tracker.setValue(last === val ? '' : last);
            el.dispatchEvent(new win.Event('input', { bubbles: true }));
            el.dispatchEvent(new win.Event('change', { bubbles: true }));
          };
          const clickTab = (...names) => {
            const nodes = qAll('div, span, li, a, button').filter(el => visible(el) && el.childElementCount === 0);
            for (const want of names) {
              const hit = nodes.find(el => el.textContent.replace(/\s+/g, '') === want);
              if (hit) { hit.click(); return true; }
            }
            return false;
          };

          for (let i = 0; i < 24; i++) {
            const ready = qAll('div, span, li, a, button').some(el =>
              visible(el) && el.childElementCount === 0 &&
              ['邮箱登录', '账号登录', '手机登录', '密码登录', '账号密码登录'].includes(el.textContent.replace(/\s+/g, '')))
              || qAll('input').some(el => visible(el) && (isPwdInput(el) || isAccInput(el)));
            if (ready) break;
            await sleep(250);
          }

          const wantPhone = loginId && /^(\+?86[-\s]?)?1[3-9]\d{9}$/.test(loginId);
          const ensureLoginTab = async () => {
            if (wantPhone) {
              clickTab('手机登录', '手机号登录');
              await sleep(220);
              clickTab('密码登录', '账号密码登录');
            } else {
              clickTab('邮箱登录', '账号登录', '账号密码登录');
              await sleep(220);
              clickTab('密码登录', '账号密码登录');
            }
            await sleep(220);
          };

          await ensureLoginTab();
          window.__fg_autofill_done = true;
          if (!loginId) return JSON.stringify({ ok: true, msg: 'tab_only' });

          for (let i = 0; i < 14; i++) {
            const inputs = qAll('input').filter(el => visible(el) && !el.disabled && !el.readOnly);
            const accBox = inputs.find(isAccInput);
            const pwdBox = inputs.find(isPwdInput);

            if (password && !pwdBox) {
              await ensureLoginTab();
              continue;
            }
            if (accBox) {
              setVal(accBox, loginId);
              try { sessionStorage.setItem('__fg_u', loginId); } catch {}
              try { window.chrome?.webview?.postMessage(JSON.stringify({ type: 'fg_cap', kind: 'u', value: loginId })); } catch {}
              let pwdFilled = false;
              if (password && pwdBox) {
                setVal(pwdBox, password);
                try { sessionStorage.setItem('__fg_p', password); } catch {}
                try { window.chrome?.webview?.postMessage(JSON.stringify({ type: 'fg_cap', kind: 'p', value: password })); } catch {}
                pwdFilled = true;
              }
              const uncheck = qAll('input[type="checkbox"]:not(:checked), [role="checkbox"][aria-checked="false"], .auxo-checkbox:not(.auxo-checkbox-checked), .semi-checkbox:not(.semi-checkbox-checked)')
                .find(el => visible(el) && ((el.closest('label, div')?.textContent || '').includes('同意') || (el.closest('label, div')?.textContent || '').includes('协议')));
              if (uncheck) { uncheck.click(); }
              await sleep(220);
              // React 首次渲染偶发清空输入值时自动补填一次，绝不自动点击登录按钮，留给用户自行点击登录
              if (accBox.value !== loginId) setVal(accBox, loginId);
              if (pwdFilled && pwdBox && pwdBox.value !== password) setVal(pwdBox, password);
              return JSON.stringify({ ok: true, msg: pwdFilled ? 'filled_both' : 'filled_login' });
            }
            if (i % 3 === 2) await ensureLoginTab();
            else await sleep(280);
          }
          return JSON.stringify({ ok: false, msg: 'input_not_found' });
        })
        """,
};

var plainBytes = SerializeMapBytes(secrets);
var key = DeriveKey();
var nonce = SHA256.HashData(plainBytes)[..12]; // 确定性 Nonce 便于可重现构建
var cipher = new byte[plainBytes.Length];
var tag = new byte[16];
using (var aes = new AesGcm(key, 16))
{
    aes.Encrypt(nonce, plainBytes, cipher, tag);
}

var combined = new byte[12 + 16 + cipher.Length];
Buffer.BlockCopy(nonce, 0, combined, 0, 12);
Buffer.BlockCopy(tag, 0, combined, 12, 16);
Buffer.BlockCopy(cipher, 0, combined, 28, cipher.Length);

var sb = new StringBuilder();
sb.AppendLine("// <auto-generated by tools/pack_secrets.cs — DO NOT EDIT MANUALLY />");
sb.AppendLine("namespace FeigeCore.Security;");
sb.AppendLine();
sb.AppendLine("public static partial class SecretVault");
sb.AppendLine("{");
sb.AppendLine("    private static System.ReadOnlySpan<byte> Payload =>");
sb.AppendLine("    [");
for (var i = 0; i < combined.Length; i += 20)
{
    sb.Append("        ");
    var end = Math.Min(combined.Length, i + 20);
    for (var j = i; j < end; j++)
        sb.Append($"0x{combined[j]:X2}, ");
    sb.AppendLine();
}
sb.AppendLine("    ];");
sb.AppendLine("}");

var outPath = Path.Combine(Directory.GetCurrentDirectory(), "FeigeCore", "Security", "SecretVault.Generated.cs");
File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
Console.WriteLine($"Encrypted {secrets.Count} assets ({plainBytes.Length} bytes) -> {outPath} ({combined.Length} bytes)");
