namespace StockPlatform.Logic.Services;

/// <summary>公告的轻重。**只分轻重，不分利好利空。**</summary>
public enum AnnouncementTier { Key, Normal, Routine }

/// <summary>
/// 按标题把公告分成重点 / 一般 / 例行（2026-12-28，见 doc/premarket-plan-design.md §5）。
///
/// 为什么不标利好利空：标题看不出方向（"关于股东减持计划的公告"可能是减持完了），标错比不标更糟。
///
/// ════ 判断顺序不能换 ════
/// ① 先看文件类型：律师、券商、审计出的配套文件，不管讲的是什么事都算例行——正主那份公告会单独出现；
/// ② 再看重点词；③ 再看例行的内部事务；④ 剩下的一律算**一般**，不认识的不能折叠起来。
/// </summary>
public static class AnnouncementTriage
{
    /// <summary>① 配套文件：标题里有这些字，就不是正主。</summary>
    private static readonly string[] SupportingDocs =
    [
        "法律意见书", "法律意见", "核查意见", "保荐意见", "独立意见", "鉴证报告", "专项审核报告",
        "独立财务顾问", "受托管理事务", "持续督导", "验资报告", "评级报告",
        "提名人声明", "候选人声明", "英文版", "（英文）",
        "保荐书", "专项说明", "合规性的报告", "管理制度", "提取和核销规定",
    ];

    /// <summary>长得像重点、其实不是的，先摘出来。</summary>
    private static readonly string[] NotKey = ["业绩说明会", "现金管理", "闲置募集资金", "闲置自有资金", "股票期权", "限制性股票",
        // 真实标题里混进来的（2026-12-28 拿 120 只票 90 天的公告核过）：募集资金内部腾挪、发行流程文件、集团财务公司的例行协议
        "募集资金投资项目", "募投项目", "募集说明书", "路演", "中签", "金融服务协议", "关连交易"];

    private static readonly string[] KeyWords =
    [
        // 股东和股本
        "减持", "增持", "协议转让", "控制权", "控股股东变更", "实际控制人变更", "权益变动", "冻结", "轮候",
        "解除限售", "限售股", "上市流通", "回购股份方案", "回购方案", "首次回购",
        // 业绩
        "业绩预告", "业绩快报", "业绩修正", "预告修正", "预增", "预减", "预亏", "计提", "减值准备", "会计差错",
        // 监管和法律
        "问询函", "关注函", "监管函", "警示函", "审核意见", "立案", "行政处罚", "处罚决定", "诉讼", "仲裁", "破产", "违规",
        // 经营大事
        "重大合同", "中标", "签订", "签署", "框架协议", "对外投资", "投资建设", "投资项目", "扩产", "停产", "收购",
        "出售资产", "重大资产", "重组", "吸收合并",
        // 融资
        "向特定对象发行", "非公开发行", "向不特定对象发行", "发行可转换", "发行股份", "配股",
        // 交易状态
        "停牌", "复牌", "异常波动", "风险提示", "风险警示", "退市", "终止",
    ];

    private static readonly string[] RoutineWords =
    [
        "现金管理", "闲置募集资金", "闲置自有资金", "委托理财", "章程", "议事规则", "工作细则", "实施细则",
        "管理制度", "管理办法", "工作制度", "续聘", "会计师事务所", "证券变动月报表", "述职报告",
        "募集资金存放", "募集资金专户", "三方监管协议", "内部控制", "独立性", "会议资料", "公告的更正说明",
    ];

    public static AnnouncementTier Classify(string title)
    {
        if (Has(title, SupportingDocs)) return AnnouncementTier.Routine;
        // "募集资金三方监管协议的签订"这类：先认例行词里最具体的那几个
        if (title.Contains("监管协议", StringComparison.Ordinal)) return AnnouncementTier.Routine;
        if (!Has(title, NotKey) && Has(title, KeyWords)) return AnnouncementTier.Key;
        return Has(title, RoutineWords) ? AnnouncementTier.Routine : AnnouncementTier.Normal;
    }

    private static bool Has(string title, string[] words) =>
        words.Any(w => title.Contains(w, StringComparison.Ordinal));
}
