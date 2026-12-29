using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Media;
using StockPlatform.Analyzer.Watchlist;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;
using StockPlatform.Desktop.Shared.Theme;

namespace StockPlatform.Analyzer.ViewModels;

/// <summary>
/// "每日晨检"里一行大盘指数的红绿灯状态。所有字段构造时算好，界面只读展示。
/// </summary>
public class IndexLightRowViewModel
{
    /// <summary>该指数在 Bar 表里的代码——**带厂商前缀的8位符号**（"sh000300"），不是6位裸代码
    /// （见 <see cref="MarketIndexCatalog"/>：上证指数的 000001 会跟平安银行撞车）。
    /// 只为"双击这行看它自己的K线"而存（2026-09-01 新增），红绿灯本身的计算不用它。</summary>
    public string Code { get; }
    public string Name { get; }
    public string CloseText { get; } = "—";
    public string Ma20Text { get; } = "—";
    public string Ma60Text { get; } = "—";
    public string StateText { get; } = "数据不足";
    public Brush StateColor { get; } = ThemeBrushes.Gray;

    /// <summary>收盘是否站上MA60；数据不足60根时为 null（总开关判定时按"线下"保守处理）。</summary>
    public bool? AboveMa60 { get; }

    // ── 供表格排序用的数值形式（2026-08-19新增）──
    // 上面那些列显示的是拼好的字符串（"12.34（08-14）"、"+5.6%"），DataGrid 默认按字符串排序，
    // 会出现 13.44% 排在 2.00% 后面这种错（见用户 2026-08-19 报的股息率问题）。XAML 里对应的列
    // 用 SortMemberPath 指到这些数值属性上。
    public double? CloseValue { get; private set; }
    public double? Ma20Value { get; private set; }
    public double? Ma60Value { get; private set; }

    public IndexLightRowViewModel(string code, string name, List<Bar> bars)
    {
        Code = code;
        Name = name;
        if (bars.Count == 0) return;

        var last = bars[^1];
        CloseText = $"{last.Close:F0}（{last.PeriodStart:MM-dd}）";
        CloseValue = last.Close;
        if (bars.Count < 60) return;

        double ma20 = bars.Skip(bars.Count - 20).Average(b => b.Close);
        double ma60 = bars.Skip(bars.Count - 60).Average(b => b.Close);
        Ma20Text = $"{ma20:F0} {(last.Close > ma20 ? "线上" : "线下")}";
        Ma60Text = $"{ma60:F0}";
        Ma20Value = ma20;
        Ma60Value = ma60;
        AboveMa60 = last.Close > ma60;

        // 从最后一根往前找"收盘 vs 自身MA60"状态翻转的那天，得到当前趋势段的起点/长度。
        var closes = bars.Select(b => b.Close).ToArray();
        int segStart = bars.Count - 1;
        for (int i = bars.Count - 1; i >= 60; i--)
        {
            double sum = 0;
            for (int j = i - 59; j <= i; j++) sum += closes[j];
            bool above = closes[i] > sum / 60;
            if (above != AboveMa60) break;
            segStart = i;
        }
        int days = bars.Count - segStart;
        StateText = AboveMa60 == true
            ? $"线上✅（自{bars[segStart].PeriodStart:MM-dd}起，{days}个交易日）"
            : $"线下❌（自{bars[segStart].PeriodStart:MM-dd}起，{days}个交易日）";
        StateColor = AboveMa60 == true ? ThemeBrushes.Firebrick : ThemeBrushes.Green; // 涨红跌绿的看盘习惯
    }
}

/// <summary>
/// "每日晨检"里一行自选股的体检结果——按已回测验证的纪律逐条检查：
/// ① 距基准日后最高收盘回撤≥15% → 止损纪律；② 较基准价涨幅≥50% → 减仓1/3止盈纪律；
/// ③ 跌破自身MA60 → 趋势转弱不加仓；④ 最新股东户数环比暴增(>+20%) → 筹码分散警示。
/// 多条同时命中时全部列出，颜色取最severe的一条。
///
/// "持仓 vs 待买"（2026-07-29新增）：自选股Tab里手动填了买入价的算真实持仓——基准=买入价/买入日，
/// 止损/止盈纪律生效，有股数还给出盈亏金额；没填的只是待买——基准=自选价/自选日，止损/止盈
/// 不触发（没持有就没什么可减仓的），只做趋势/筹码提示。
/// </summary>
public class MorningStockRowViewModel
{
    public string Code { get; }
    public string Name { get; }
    /// <summary>方法列显示文本——同一只票被多个方法选中时是合并后的"金叉法、短线法"。</summary>
    public string Method { get; }
    /// <summary>拆开的来源方法清单（去重前每条自选记录的方法）——给方法列表头的过滤器做包含匹配用，
    /// 不能拿 <see cref="Method"/> 的合并字符串做相等比较（那样"金叉法、短线法"选"金叉法"会漏掉）。</summary>
    public IReadOnlyList<string> Methods { get; }
    public string StatusText { get; }
    public Brush StatusColor { get; }
    public string DataDate { get; }
    public string LatestCloseText { get; private set; } = "—";
    public string Ma60Text { get; private set; } = "—";
    public string SincePickText { get; private set; } = "—";
    public Brush SincePickColor { get; private set; } = ThemeBrushes.Gray;
    /// <summary>"较基准涨跌"的数值形式（持仓=较买入价，待买=较自选日收盘）——给汇总里"该方法整体
    /// 平均涨跌/胜率"用，方法过滤后这几个数字就是各选股方法的横向对比口径。</summary>
    public double? SinceBasisPct { get; private set; }

    // ── 供表格排序用的数值形式（2026-08-19新增）──
    // 上面那些列显示的是拼好的字符串（"12.34（08-14）"、"+5.6%"），DataGrid 默认按字符串排序，
    // 会出现 13.44% 排在 2.00% 后面这种错（见用户 2026-08-19 报的股息率问题）。XAML 里对应的列
    // 用 SortMemberPath 指到这些数值属性上。
    public double? LatestCloseValue { get; private set; }
    public double? Ma5Value { get; private set; }
    public double? VolatilityValue { get; private set; }
    public double? DrawdownValue { get; private set; }
    public double? HolderChangeValue { get; private set; }

    /// <summary>持仓盈亏的数值形式——已平仓用已实现金额，持仓中用浮动金额；只填了价格没填股数的
    /// 老记录退回百分比口径（<see cref="PnlText"/> 显示的也是百分比，两者一致）。</summary>
    public double? PnlValue { get; private set; }
    public string DrawdownText { get; private set; } = "—";
    public string PnlText { get; private set; } = "—";
    public Brush PnlColor { get; private set; } = ThemeBrushes.Gray;
    /// <summary>纪律参考价——持仓：止损线(买入后最高收盘×0.85)和止盈线(买入价×1.5)；待买：参考
    /// 买点(线下=站上MA60的价位、线上=回踩MA20位置)。机械推导自回测过的纪律，不是预测。</summary>
    public string AdviceText { get; private set; } = "—";
    public string HolderChangeText { get; private set; } = "—";

    /// <summary>MA5 与当前收盘的关系——短线卖出纪律(R1)看的就是这一条。摆成一列是为了让人在
    /// 触发的**前一天**就看见"快贴上了"，而不是等它变成红字才反应过来。非持仓也算，纯参考。</summary>
    public string Ma5Text { get; private set; } = "—";
    public Brush Ma5Color { get; private set; } = ThemeBrushes.Gray;

    /// <summary>近60日日均波幅（|当日涨跌|的均值）——决定这只票用几天的时间止损。回测显示
    /// &gt;4.5% 那一档所有卖出规则都会退化（最优规则的期望只有低波档的 60%），所以超限带 ⚠。</summary>
    public string VolatilityText { get; private set; } = "—";

    public string ActionText { get; private set; } = "数据不足";
    public Brush ActionColor { get; private set; } = ThemeBrushes.Gray;

    /// <summary>"今日动作"按条拆开（2026-12-29），给【盘前策略】的卡片做标签和预案用；文字跟
    /// <see cref="ActionText"/> 是同一份，不另立规则。</summary>
    public IReadOnlyList<DisciplineItem> DisciplineItems { get; private set; } =
        [new("数据不足", null, "没有K线，晨检没法判")];

    /// <summary>止损止盈参考价的短写法，给【盘前策略】的卡片用；没有为空。</summary>
    public string AdviceShort { get; private set; } = "";

    /// <summary>是否真实持仓中（买过、还没卖完；**分批卖出后只要还剩仓位就仍算持仓**）——止损/止盈
    /// 纪律只对它生效。</summary>
    public bool IsHolding { get; }

    /// <summary>是否已平仓（买过且剩余股数已归零）——交易已结束，回到待买语义，但状态列单独标出，
    /// 持仓盈亏列显示最终已实现结果，作为交易留痕。</summary>
    public bool IsClosed { get; }

    /// <summary>已平仓交易的已实现收益率文本（如"+0.75%"），供汇总里的交易留痕行使用；非已平仓为空。</summary>
    public string RealizedText { get; private set; } = "";

    /// <summary>排序权重：0=止损 1=止盈/短线卖点 2=筹码警示/时间止损 3=趋势弱 4=正常，最严重的排最前。</summary>
    public int Severity { get; private set; } = 4;

    /// <summary>手填的财报披露日（"主动仓"页那一列）——同一只票的多条记录里取最早填过的那个。</summary>
    public DateTime? EarningsDate { get; }

    /// <summary>距财报几天（自然日）：正数=还没到，0=今天，负数=已披露。没填为 null。</summary>
    public int? DaysToEarnings => EarningsDate is { } d ? (int)(d - DateTime.Today).TotalDays : null;

    /// <summary>提前多少天开始提醒财报（自然日）。10天≈两个交易周：够早到还来得及决定要不要减仓，
    /// 又不会挂太久变成天天无视的背景噪音。</summary>
    public const int EarningsWarnDays = 10;

    /// <summary>是否处于"财报窗口"（<see cref="EarningsWarnDays"/> 天内要披露）——跨事件持仓的风险
    /// 提示，汇总里单独列一行。</summary>
    public bool EarningsNear => DaysToEarnings is >= 0 && DaysToEarnings <= EarningsWarnDays;

    /// <summary>刚披露完（7天内）——提醒去跑一次季度抓取，否则各方法的财务条件还在用上一期数据。</summary>
    public bool EarningsJustPassed => DaysToEarnings is < 0 and >= -7;

    /// <param name="methods">该股的全部来源方法（同一只票可能被多个方法各加过一条自选记录）——显示时
    /// 合并成"耀哥法、阶梯低点法"，同时原样留一份给方法过滤器做包含匹配。体检基准（自选日期/价格）
    /// 用最早那条记录（entry）：最早的峰值最高，止损纪律触发得最保守。</param>
    /// <param name="earningsDate">手填的财报披露日，见 <see cref="EarningsDate"/>。</param>
    /// <param name="financialRepository">只有陈峰法持仓用（近四季净利/现金流转负→清仓）；null 时那条不判。</param>
    public MorningStockRowViewModel(WatchlistEntry entry, IReadOnlyList<string> methods, IBarRepository barRepository, IShareholderRepository shareholderRepository, DateTime? earningsDate = null, IFinancialRepository? financialRepository = null)
    {
        EarningsDate = earningsDate;
        Code = entry.Code;
        Name = entry.Name;
        Methods = methods;
        Method = string.Join("、", methods);
        IsClosed = entry.IsClosedTrade;
        IsHolding = entry.IsHoldingPosition;   // 分批卖出后只要还剩仓位就仍算持仓
        (StatusText, StatusColor) = IsHolding ? ("持仓", (Brush)ThemeBrushes.Firebrick)
                                  : IsClosed ? ("已平仓", ThemeBrushes.SteelBlue)
                                  : ("待买", ThemeBrushes.Gray);   // 在主动仓里但还没有买入记录=打算买、还没买
        var basisDate = IsHolding ? (entry.CurrentFirstBuyDate ?? entry.DataDate) : entry.DataDate;
        DataDate = basisDate.ToString("yyyy-MM-dd") + (IsHolding ? "买" : "");
        Compute(entry, basisDate, barRepository, shareholderRepository, financialRepository);
    }

    /// <summary>
    /// 一只票的全部自选记录 → 一行体检。挑哪条作基准的规矩只在这里写一份，
    /// 【每日晨检】和【盘前策略】（2026-12-28）都从这里走，两页说的纪律才不会不一样。
    /// </summary>
    public static MorningStockRowViewModel ForStock(
        IEnumerable<WatchlistEntry> entriesOfOneStock, IBarRepository barRepository,
        IShareholderRepository shareholderRepository, IFinancialRepository? financialRepository)
    {
        var g = entriesOfOneStock.ToList();
        var basis = g.OrderByDescending(e => e.IsHoldingPosition)   // 持仓中优先
                     .ThenByDescending(e => e.HasBought)            // 其次已平仓（留痕）
                     .ThenBy(e => e.CurrentFirstBuyDate ?? DateTime.MaxValue)
                     .ThenBy(e => e.DataDate).ThenBy(e => e.AddedAt).First();
        var methods = g.Select(e => e.Method).Distinct().ToList();
        // 财报披露日是"这只票"的属性，不是"这条自选记录"的——同一只票哪条记录上填了都算，
        // 取最早的那个（多条填得不一致时，按更早的提醒更保守）。
        var earnings = g.Select(e => e.EarningsDate).Where(d => d.HasValue).Min();
        return new MorningStockRowViewModel(basis, methods, barRepository, shareholderRepository, earnings, financialRepository);
    }

    private void Compute(WatchlistEntry entry, DateTime basisDate, IBarRepository barRepository, IShareholderRepository shareholderRepository, IFinancialRepository? financialRepository)
    {
        var bars = barRepository.Query(entry.Code, Granularity.Day);
        if (bars.Count == 0) return;

        var last = bars[^1];
        LatestCloseText = $"{last.Close:F2}（{last.PeriodStart:MM-dd}）";
        LatestCloseValue = last.Close;

        bool? above60 = null;
        double ma60 = 0, ma20 = 0;
        if (bars.Count >= 60)
        {
            ma60 = bars.Skip(bars.Count - 60).Average(b => b.Close);
            ma20 = bars.Skip(bars.Count - 20).Average(b => b.Close);
            above60 = last.Close > ma60;
            Ma60Text = above60 == true ? "线上✅" : "线下❌";
        }

        // ── 短线卖出纪律 R1 需要的两个量（2026-08-20 新增，回测依据见 ActionText 那段注释）──
        double ma5 = bars.Count >= 5 ? bars.Skip(bars.Count - 5).Average(b => b.Close) : 0;
        bool belowMa5 = ma5 > 0 && last.Close < ma5;
        if (ma5 > 0)
        {
            double gap = (last.Close / ma5 - 1) * 100;
            Ma5Text = $"{ma5:F2}（{(belowMa5 ? "跌破" : "站上")}{gap:+0.0;-0.0}%）";
            Ma5Value = ma5;
            // 涨红跌绿，跟"较基准涨跌"列同一套色（2026-11-17 用户要求；原来按"跌破=卖出警示"标红，
            // 两列红色意思相反容易看反）。跌破要不要卖由"今日动作"列给出，不靠颜色。
            Ma5Color = belowMa5 ? ThemeBrushes.Green : ThemeBrushes.Red;
        }

        // 日均波幅：决定时间止损天数（>4.5% 用15天，其余20天），也提示这票适不适合做。
        double volatility = 0;
        if (bars.Count >= 61)
        {
            double acc = 0;
            for (int i = bars.Count - 60; i < bars.Count; i++)
                if (bars[i - 1].Close > 0) acc += Math.Abs(bars[i].Close / bars[i - 1].Close - 1);
            volatility = acc / 60;
            VolatilityText = $"{volatility * 100:F2}%{(volatility > 0.045 ? " ⚠" : "")}";
            VolatilityValue = volatility;
        }

        // 涨跌基准：持仓=**本轮**加权平均买入价（金字塔式建仓的真实成本；清仓后又买回的不算上一轮，
        // 见 TradeRounds），观察/已平仓=自选那天的收盘价。
        double basisPrice = IsHolding ? entry.CurrentAvgBuyPrice!.Value : entry.PriceAtPick;
        double? sinceBasisPct = null;
        if (basisPrice > 0)
        {
            sinceBasisPct = (last.Close - basisPrice) / basisPrice * 100;
            SinceBasisPct = sinceBasisPct;
            SincePickText = $"{(sinceBasisPct >= 0 ? "+" : "")}{sinceBasisPct:F1}%";
            SincePickColor = sinceBasisPct >= 0 ? ThemeBrushes.Red : ThemeBrushes.Green;
        }

        if (IsHolding)
        {
            PnlText = SincePickText;
            // 排序用的数值：有股数就用金额，没股数（老记录）只能退回百分比——两种量纲混在一列里
            // 没法比较，但显示的文本本来就是这样，排序跟着显示走是最不容易误解的选择。
            PnlValue = SinceBasisPct;
            if (entry.RemainingShares > 0 && basisPrice > 0)
            {
                var pnl = (last.Close - basisPrice) * entry.RemainingShares;
                PnlText = $"{(pnl >= 0 ? "+" : "")}{pnl:N0}元（{SincePickText}）";
                PnlValue = pnl;
            }
            // 分批卖出的：已经落袋的那部分金额是锁定的，跟剩余仓位的浮盈分开报，别混成一个数。
            if (entry.CurrentRealizedPnl is { } realized)
                PnlText += $"，已落袋{(realized >= 0 ? "+" : "")}{realized:N0}元";
            PnlColor = SincePickColor;
        }
        else if (IsClosed)
        {
            // 已平仓：显示按加权平均卖出价锁定的最终结果，作为交易留痕。
            var spct = entry.RealizedPct!.Value;
            RealizedText = $"{(spct >= 0 ? "+" : "")}{spct:F2}%";
            PnlText = entry.RealizedPnl is { } pnl
                ? $"已平仓 {pnl:+#,0;-#,0}元（{RealizedText}）"
                : $"已平仓 {RealizedText}";
            PnlValue = entry.RealizedPnl ?? spct;
            PnlColor = spct >= 0 ? ThemeBrushes.Red : ThemeBrushes.Green;
        }

        // 距基准日后最高收盘的回撤——15%止损纪律看的是这个（回测里对集中持仓有效的口径）。
        double? drawdownPct = null;
        double peakSinceBasis = 0;
        var sinceBasis = bars.Where(b => b.PeriodStart >= basisDate).ToList();
        if (sinceBasis.Count > 0)
        {
            peakSinceBasis = sinceBasis.Max(b => b.Close);
            if (peakSinceBasis > 0)
            {
                drawdownPct = (last.Close - peakSinceBasis) / peakSinceBasis * 100;
                DrawdownText = $"{drawdownPct:F1}%";
                DrawdownValue = drawdownPct;
            }
        }

        // 纪律参考价：持仓给"建议卖出价"（止损线/止盈线），观察给"建议买入价"（右侧确认位）。
        // 全部是纪律的机械换算，跟"今日动作"同一套规则，只是把触发条件翻译成价格。
        if (IsHolding && basisPrice > 0 && peakSinceBasis > 0)
        {
            var stopLine = peakSinceBasis * 0.85;
            var trimLine = basisPrice * 1.5;
            AdviceText = $"止损≤{stopLine:F2}{(last.Close <= stopLine ? "(已触发)" : "")}，止盈≥{trimLine:F2}";
            AdviceShort = $"止损 {stopLine:F2}　止盈 {trimLine:F2}";
        }
        else if (!IsHolding && bars.Count >= 60)
        {
            AdviceText = above60 == false
                ? $"站上60日线({ma60:F2})再考虑买入"
                : $"回踩MA20({ma20:F2})附近为参考买点";
        }

        // 最新一期股东户数环比（两期间隔不足55天视为同一期的补充披露，继续往前找）。
        double? holderChgPct = null;
        var counts = shareholderRepository.GetCountSeries(entry.Code);
        if (counts.Count >= 2)
        {
            var cur = counts[^1];
            for (int i = counts.Count - 2; i >= 0; i--)
            {
                if ((cur.ReportDate - counts[i].ReportDate).TotalDays < 55 || counts[i].HolderNum <= 0) continue;
                holderChgPct = (double)(cur.HolderNum - counts[i].HolderNum) / counts[i].HolderNum * 100;
                HolderChangeText = $"{(holderChgPct >= 0 ? "+" : "")}{holderChgPct:F1}%（{cur.ReportDate:MM-dd}期）";
                HolderChangeValue = holderChgPct;
                break;
            }
        }

        var actions = new List<DisciplineItem>();

        // ── 陈峰法持仓（2026-11-16）：走自己那套长持纪律，**跳过**下面的短线口径 ──────────────
        // 15%回撤止损 / +50%减1/3 / MA5 卖点 / 20天时间止损 / 60日线下不加仓 都是短线法的纪律，
        // 跟"跌15%加仓、放量才减、不设止损"的陈峰法正面冲突（时间止损会逼着20天就清仓）。
        // 判据和回测依据见 VolumeExitDiscipline.EvaluateHolding。
        bool chenFeng = IsHolding && Methods.Contains(ProfitableSmallCapTabViewModel.MethodName);
        if (chenFeng)
        {
            var buys = entry.CurrentBuyLots;   // 已按日期排好；只数本轮的，上一轮清仓的不占加仓份数
            double? ttmNp = null, ttmOcf = null;
            if (financialRepository != null)
            {
                var fins = financialRepository.GetAllByCode(entry.Code);
                ttmNp = ProfitableSmallCapAnalysisEngine.Ttm(fins, FinancialKeys.NetProfitParent).Value;
                ttmOcf = ProfitableSmallCapAnalysisEngine.Ttm(fins, FinancialKeys.Ocf).Value;
            }
            var state = new VolumeExitDiscipline.HoldingState(
                AvgBuyPrice: basisPrice,
                LastBuyPrice: buys.Count > 0 ? buys[^1].Price : basisPrice,
                BuyLotCount: buys.Count,
                HasSoldSinceFirstBuy: entry.CurrentSellLots.Count > 0,
                TtmNetProfit: ttmNp,
                TtmOcf: ttmOcf);
            AdviceText = VolumeExitDiscipline.AdviceText(state);
            AdviceShort = AdviceText;
            foreach (var a in VolumeExitDiscipline.EvaluateHolding(bars, state))
            {
                actions.Add(new(a.Text, a.Text.Split('：')[0], a.Text, a.Severity <= 1));
                Severity = Math.Min(Severity, a.Severity);
            }
            if (holderChgPct > 20) { actions.Add(new($"筹码警示：户数环比+{holderChgPct:F0}%，散户涌入", $"户数 +{holderChgPct:F0}%", null)); Severity = Math.Min(Severity, 2); }
            FinishActions(actions);
            return;
        }

        // 止损/止盈只对真实持仓生效——待买的票没有可卖的仓位，跌破也只是"这次选中失效"，不发操作指令。
        if (IsHolding && drawdownPct <= -15) { actions.Add(new($"止损纪律：距买入后高点回撤{-drawdownPct:F0}%，减仓/清仓并复核逻辑", "止损已触发", "止损：减仓或清仓，并复核逻辑", true)); Severity = Math.Min(Severity, 0); }
        if (IsHolding && sinceBasisPct >= 50) { actions.Add(new($"止盈纪律：较买入价+{sinceBasisPct:F0}%，减仓1/3锁定利润", $"较买入价 +{sinceBasisPct:F0}%", "止盈：减仓1/3锁定利润", true)); Severity = Math.Min(Severity, 1); }

        // ── 短线卖出纪律 R1（2026-08-20 新增）──────────────────────────────────────────
        // 规则一句话：**只要账面在赚钱，收盘跌破MA5就走**（+10%止盈 / -10%止损照旧兜底）。
        //
        // 为什么是这条而不是"到+5%就卖"：全市场17.3万个短线法信号样本，九种卖法对比下来，
        //   R1(浮盈>0破MA5)   低波 0.77%/胜率75.6%   中波 0.79%/69.0%   高波 0.96%/63.8%
        //   +5%就走           低波 0.68%/胜率66.5%   中波 0.44%/65.0%   高波 0.40%/64.6%
        //   死等+10%          低波 1.58%/胜率57.5%   中波 1.19%/55.9%   高波 0.68%/53.4%
        // R1 在三组的**期望全面高于"+5%就走"**，胜率在低/中波也更高——是严格占优，没有取舍。
        // 高波档 R1 更是唯一超过"死等+10%"的规则（0.96% vs 0.68%）。
        //
        // 它同时解决两头：上涨途中只要还站在MA5上就不打断（不会像+5%那样提前砍掉行情），
        // 一转弱立刻兑现（不会像死等+10%那样坐完过山车回到成本价）。
        //
        // ⚠ 口径：用**收盘价**判断，所以这是"尾盘/次日"的动作，不是盘中。回测按当天收盘价成交，
        // 实际次日开盘卖会有低开损耗，所以真实收益略低于上面的数字。
        // ⚠ 适用范围：对**所有持仓**生效，不按来源方法过滤。
        // 曾经想只对"短线法/回调法"来源的票生效，但实测 watchlist 里主动仓的20只有一多半
        // Method="查询"（茅台、中国移动、宁德这些手动加的），按方法过滤会把真正在交易的票
        // 全部漏掉。「主动仓」页按定义就是"我打算买卖、要每天盯"的票，默认全都算短线口径。
        // 如果将来要长期拿底仓吃分红，需要给条目加一个"底仓"标记再在这里排除——现在没有这个字段。
        if (IsHolding && belowMa5 && sinceBasisPct > 0)
        {
            actions.Add(new($"短线卖点：浮盈+{sinceBasisPct:F1}% 且收盘跌破MA5({ma5:F2})，按R1纪律次日卖出",
                $"浮盈 {sinceBasisPct:F1}%，跌破5日线", "短线卖点：按R1纪律次日卖出", true));
            Severity = Math.Min(Severity, 1);
        }

        // 时间止损：死单占坑是收益的最大漏点——加这一条能把年化从 16.5% 提到 27.0%（低波档）。
        // 天数按波幅分：>4.5% 用15天（那档拖过15天期望从 0.98% 掉到 0.68%），其余20天
        // （低波20天的期望 1.58% 与不设时限持平，但胜率更高、少占8天，是免费的）。
        if (IsHolding && entry.CurrentFirstBuyDate is { } firstBuy)
        {
            int heldBars = bars.Count(x => x.PeriodStart >= firstBuy);
            int maxHold = volatility > 0.045 ? 15 : 20;
            if (heldBars >= maxHold)
            {
                actions.Add(new($"时间止损：已持有{heldBars}个交易日（上限{maxHold}天），未达目标就清仓换股",
                    $"持有 {heldBars} 天，上限 {maxHold}", "时间止损：没到目标就清仓换股"));
                Severity = Math.Min(Severity, 2);
            }
        }
        // ──────────────────────────────────────────────────────────────────────────────

        if (holderChgPct > 20) { actions.Add(new($"筹码警示：户数环比+{holderChgPct:F0}%，散户涌入", $"户数 +{holderChgPct:F0}%", null)); Severity = Math.Min(Severity, 2); }
        if (above60 == false) { actions.Add(new(IsHolding ? "趋势弱：在60日线下，不加仓" : "趋势弱：在60日线下，暂不买入", IsHolding ? "60日线下，不加仓" : "60日线下，暂不买入", null)); Severity = Math.Min(Severity, 3); }

        // 其它持仓：今天放量收涨只附一句参考，不改分档和颜色——事件研究里放量收涨后20日同池平均跑输1.6%，
        // 但那是陈峰法候选池（5~50亿盈利小盘）上测的，没在别的方法上验证过，所以不当纪律。
        string spikeNote = "";
        if (IsHolding && VolumeExitDiscipline.IsSpikeUp(bars, bars.Count - 1, out var spikeRatio))
            spikeNote = $"｜参考：今天放量收涨（成交额为20日均×{spikeRatio:F1}），陈峰法纪律会在这种日子减仓";

        FinishActions(actions, spikeNote);
    }

    /// <summary>把动作清单落成"今日动作"列的文字和颜色，再附 <paramref name="note"/>（只提示、不改分档）
    /// 和财报窗口提醒。陈峰法分支和通用分支共用。</summary>
    private void FinishActions(List<DisciplineItem> actions, string note = "")
    {
        var items = actions.ToList();
        if (items.Count == 0) items.Add(new("正常", null, IsHolding ? "晨检正常，继续持有" : "晨检正常，等买点"));
        if (note.Length > 0) items.Add(new(note.TrimStart('｜'), "今天放量收涨", null));
        if (EarningsNear)
            items.Add(new($"{EarningsDate:MM-dd} 披露财报：回测参数没区分财报窗口，跨事件持仓的风险自己定",
                          DaysToEarnings == 0 ? "今天披露财报" : $"{DaysToEarnings} 天后财报", null));
        else if (EarningsJustPassed)
            items.Add(new($"财报已于 {EarningsDate:MM-dd} 披露：记得跑一次\"季度/不定期\"抓取", "财报已披露", null));
        DisciplineItems = items;

        if (actions.Count == 0)
        {
            ActionText = IsHolding ? "✓ 正常，继续持有" : "✓ 正常，等买点";
            ActionColor = ThemeBrushes.SeaGreen;
        }
        else
        {
            ActionText = string.Join("；", actions.Select(a => a.Text));
            ActionColor = Severity switch
            {
                0 => ThemeBrushes.Firebrick,
                1 => ThemeBrushes.DarkOrange,
                2 => ThemeBrushes.DarkOrange,
                _ => ThemeBrushes.Gray,
            };
        }
        ActionText += note;

        // 财报窗口的提醒**附加**在动作后面，故意不进 actions、也不动 Severity：那几档是止损/止盈/筹码/
        // 趋势的固定含义（汇总按它分组），混进来会把分组意思搞乱；而且这是提醒不是指令——回测参数
        // 本来就没区分财报日，减不减仓由人定。
        if (EarningsNear)
        {
            ActionText += DaysToEarnings == 0
                ? $"｜⚠ 今天披露财报（{EarningsDate:MM-dd}）：兑现日双向波动，跨事件持仓风险自担"
                : $"｜⚠ {DaysToEarnings}天后财报（{EarningsDate:MM-dd}）：回测参数没区分财报窗口，{(IsHolding ? "要不要在披露前减仓自己定" : "临近别追高")}";
            if (Severity >= 4) ActionColor = ThemeBrushes.DarkOrange;   // 其它都正常时，别让这条提醒淹没在绿色里
        }
        else if (EarningsJustPassed)
        {
            ActionText += $"｜财报已于 {EarningsDate:MM-dd} 披露：记得跑一次\"季度/不定期\"抓取，" +
                          "否则各方法的财务条件还在用上一期数据";
        }
    }
}

/// <summary>方法列表头下拉过滤器的一个选项（2026-07-29新增）——<see cref="Method"/> 为 null 表示"全部方法"。
/// <see cref="Display"/> 带上该方法的股票只数（如"金叉法 (8)"），选之前就能看出各方法各选了多少只，
/// 便于横向对比各方法的表现。</summary>
public class MethodFilterOption
{
    public string? Method { get; init; }
    public string Display { get; init; } = "";
}

/// <summary>
/// "每日晨检" tab —— 把 2026-07 用本地数据回测验证过的几条量化纪律做成每天早上看一眼的
/// 仪表盘（回测结论见 doc/人口变局报告验证与回测分析.pdf 及项目记忆）：
/// ① 大盘总开关：沪深300与创业板指收盘 vs 各自MA60（回测：创业板指3年 +82% vs 买入持有 +50%，
///    回撤 -20% vs -32%），两者都线下=不建新仓；
/// ② 自选股逐只体检：15%回撤止损、+50%减仓1/3、跌破MA60不加仓、股东户数暴增警示；
/// ③ 汇总成"今日行动建议"，早上执行一次，按结果规划当天动作。
/// 只读本地数据不联网；打开程序/切到本Tab/点刷新时重算。
/// 方法列表头带下拉过滤器（2026-07-29新增）：选某个方法后表格与"今日行动建议"都只算该方法选出的股票，
/// 用来横向对比各选股方法的实际表现；体检结果本身在 <see cref="Reload"/> 里一次算好，切换过滤只是筛选，
/// 不重算、不重读数据库。
/// </summary>
public class MorningCheckTabViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private readonly IBarRepository _barRepository;
    private readonly IShareholderRepository _shareholderRepository;
    private readonly IFinancialRepository _financialRepository;
    private readonly JsonWatchlistStore _watchlistStore;
    private readonly IIndexConsRepository _indexConsRepository;

    public ObservableCollection<IndexLightRowViewModel> IndexRows { get; } = new();
    /// <summary>表格实际显示的行——= <see cref="_allRows"/> 按当前方法过滤后的结果。</summary>
    public ObservableCollection<MorningStockRowViewModel> StockRows { get; } = new();

    /// <summary>本轮体检的全部结果（未过滤），按"持仓优先→严重度→代码"排好序。过滤只从这里筛，
    /// 不重算体检，所以切换方法过滤是瞬时的。</summary>
    private readonly List<MorningStockRowViewModel> _allRows = new();
    /// <summary>本轮自选记录条数（去重前）——汇总里"N 条自选记录按股票去重"那句要用。</summary>
    private int _entryCount;
    /// <summary>本轮大盘总开关的"沪深300/创业板指 有几个在MA60上"——切换过滤要重建汇总，得留着。</summary>
    private int _gateAboveCount;

    /// <summary>方法列表头的过滤选项：第一项固定是"全部方法"，其后是本轮出现过的各方法（带只数）。</summary>
    public ObservableCollection<MethodFilterOption> MethodFilters { get; } = new();

    private MethodFilterOption? _selectedMethodFilter;
    /// <summary>当前选中的方法过滤项。切换时只做筛选+重建汇总，不重读数据库。</summary>
    public MethodFilterOption? SelectedMethodFilter
    {
        get => _selectedMethodFilter;
        set
        {
            if (ReferenceEquals(_selectedMethodFilter, value)) return;
            _selectedMethodFilter = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedMethodFilter)));
            ApplyMethodFilter();
        }
    }

    private string _dataDateText = "尚未体检——点右上角【刷新】按钮开始（不在启动时自动跑，避免拖慢开程序）";
    public string DataDateText { get => _dataDateText; set => Set(ref _dataDateText, value); }

    private string _gateText = "";
    public string GateText { get => _gateText; set => Set(ref _gateText, value); }

    private Brush _gateColor = ThemeBrushes.Gray;
    public Brush GateColor { get => _gateColor; set => Set(ref _gateColor, value); }

    private string _styleText = "";
    /// <summary>风格温度计（2026-08-20新增）——总开关底下那一行"这几天钱在往红利/低波躲还是往成长跑"。
    /// 由 <see cref="StyleGauge"/> 算，缘起和口径见那个类的注释。</summary>
    public string StyleText { get => _styleText; set => Set(ref _styleText, value); }

    private Brush _styleColor = ThemeBrushes.Gray;
    public Brush StyleColor { get => _styleColor; set => Set(ref _styleColor, value); }

    private string _summaryText = "";
    public string SummaryText { get => _summaryText; set => Set(ref _summaryText, value); }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ShowCriteriaInfoCommand { get; }

    public MorningCheckTabViewModel(IBarRepository barRepository, IShareholderRepository shareholderRepository, IFinancialRepository financialRepository, JsonWatchlistStore watchlistStore, IIndexConsRepository indexConsRepository)
    {
        _barRepository = barRepository;
        _shareholderRepository = shareholderRepository;
        _financialRepository = financialRepository;
        _watchlistStore = watchlistStore;
        _indexConsRepository = indexConsRepository;

        RefreshCommand = new RelayCommand(_ => Reload());
        ShowCriteriaInfoCommand = new RelayCommand(_ => System.Windows.MessageBox.Show(
            "每日晨检——把回测验证过的量化纪律做成早上看一眼的仪表盘\n" +
            "（依据：2026-07 用本地2023-2026全市场数据的因子检验与《人口变局》报告组合回测）\n\n" +
            "一、大盘总开关（最有效的一条规则）\n" +
            "   沪深300 与 创业板指 的收盘价是否站上各自60日均线：\n" +
            "   · 都线上 → 开启：可正常建仓\n" +
            "   · 只有一个线上 → 半开：谨慎、轻仓\n" +
            "   · 都线下 → 关闭：不建新仓、逐步降仓，等重新站上再回来\n" +
            "   回测：创业板指3年 +82% vs 买入持有 +50%，最大回撤 -20% vs -32%\n\n" +
            "二、主动仓逐只体检（按严重度排序；持仓排在待买前面）\n" +
            "   ★ 只体检\"主动仓\"页里的票——各选股方法丢进\"自选股\"的只是算法验证样本、不会进这里。\n" +
            "     要盯某只票：在\"自选股\"或\"查询\"页选中它，点\"加入主动仓\"。\n" +
            "   持仓 / 待买 / 已平仓：在\"主动仓\"页给某只票填了\"买入价\"就算真实持仓（基准=买入价/买入日，\n" +
            "   有股数还显示盈亏金额）；没填=待买（基准=自选价/自选日，止损止盈不触发）；\n" +
            "   买入价+卖出价都填了=已平仓（显示最终已实现盈亏，作为交易留痕沉淀，供复盘纪律执行情况）。\n" +
            "   参考价列：持仓给建议卖出价=止损线(买入后最高收盘×0.85)和止盈线(买入价×1.5)；\n" +
            "   待买给建议买入价=线下为\"站上60日线的价位\"、线上为\"回踩MA20位置\"。这些是纪律的机械\n" +
            "   换算（把触发条件翻译成价格），不是对股价的预测。\n" +
            "   1. 止损纪律[仅持仓]：距买入后最高收盘回撤≥15% → 减仓/清仓并复核逻辑\n" +
            "      （只适用于个股/集中持仓；对指数、分散组合用MA60退出，别用固定止损）\n" +
            "   2. 止盈纪律[仅持仓]：较买入价涨幅≥50% → 减仓1/3锁定利润\n" +
            "   3. 筹码警示：最新股东户数环比>+20% → 散户涌入，几乎每期回测垫底组\n" +
            "      （户数只用于排雷，不用于选股——检验显示\"户数下降\"没有选股超额）\n" +
            "   4. 趋势弱：收盘在自身60日线下 → 持仓不加仓 / 待买暂不买入（月均落后线上组0.6pp）\n" +
            "   ★ 来源是\"陈峰法\"的持仓不走上面的短线纪律，改用陈峰法自己的一套（详见陈峰法页的 ⓘ）：\n" +
            "     放量收涨(成交额>前20日均×2且收涨)先减半、减过再放量清仓；较买入均价+25%减半、\n" +
            "     +50%或250日位置>80%清仓；较上次买入价跌15%且不足3笔可加仓；近四季净利转亏/现金流转负清仓。\n" +
            "     其它持仓遇到放量收涨只在动作后附一句参考，不改排序和颜色。\n\n" +
            "三、使用节奏\n" +
            "   每天早上开盘前：先\"从服务端更新数据\"，再看本Tab → 按\"今日行动建议\"执行。\n" +
            "   规则参数（MA60/15%/50%/20%）为回测原值，请勿为了历史好看微调——那是过拟合。\n" +
            "   规则保质期约6个月，到期应重新回测复核。",
            "每日晨检——规则说明"));

        // 首次体检不在构造时同步跑（会阻塞窗口显示，双击后半天不出界面）——改由 MainWindow.Loaded
        // 后用后台优先级触发（见 MainWindow 构造函数），先把窗口显示出来、再填充体检结果。
    }

    /// <summary>Public so MainWindow can call it when the user switches to this tab（同自选股Tab的
    /// 做法）——本Session里新加的自选、或刚"从服务端更新数据"后，切过来直接是最新结果。</summary>
    public void Reload()
    {
        IndexRows.Clear();
        StockRows.Clear();

        var latest = _barRepository.GetOverallLatestPeriodStart(Granularity.Day);
        DataDateText = latest == null
            ? "本地还没有K线数据——先点上方\"从服务端更新数据\""
            : $"数据日期：{latest:yyyy-MM-dd}";

        // ── 大盘红绿灯（目录里的6个指数都展示；总开关只看沪深300+创业板指） ──
        bool? csi300Above = null, chinextAbove = null;
        foreach (var (symbol, name) in MarketIndexCatalog.All)
        {
            var row = new IndexLightRowViewModel(symbol, name, _barRepository.Query(symbol, Granularity.Day));
            IndexRows.Add(row);
            if (symbol == "sh000300") csi300Above = row.AboveMa60;
            if (symbol == "sz399006") chinextAbove = row.AboveMa60;
        }

        _gateAboveCount = (csi300Above == true ? 1 : 0) + (chinextAbove == true ? 1 : 0);
        (GateText, GateColor) = _gateAboveCount switch
        {
            2 => ("🟢 总开关：开启——沪深300、创业板指均在60日线上，可正常建仓", ThemeBrushes.SeaGreen),
            1 => ("🟡 总开关：半开——沪深300/创业板指只有一个在60日线上，谨慎、轻仓", ThemeBrushes.DarkOrange),
            _ => ("🔴 总开关：关闭——沪深300、创业板指均跌破60日线，不建新仓、逐步降仓", ThemeBrushes.Firebrick),
        };

        BuildStyleGauge();

        // ── 自选股体检（问题最严重的排最前） ──
        // 同一只票可能被多个方法各加过一条自选记录——按股票去重，一只票只体检/列出一次：
        // 填过买入价（真实持仓）的记录优先作基准（止损/止盈要按真实成本算），否则用最早那条
        // 记录（最早的峰值最高，止损触发最保守）；方法列合并展示所有来源。
        // 只体检"主动仓"池里的票（2026-07-31起）——各选股方法丢进自选的是"算法验证样本"，不代表
        // 我要买；每天早上要盯的只是打算买卖的那一小撮。名单的维护在"主动仓"页。
        var entries = _watchlistStore.Load().Where(e => e.IsInTradePool).ToList();
        _entryCount = entries.Count;
        _allRows.Clear();
        _allRows.AddRange(entries
            .GroupBy(e => e.Code)
            .Select(g => MorningStockRowViewModel.ForStock(g, _barRepository, _shareholderRepository, _financialRepository))
            .OrderByDescending(r => r.IsHolding)   // 持仓排在待买前面——真金白银的先看
            .ThenBy(r => r.Severity).ThenBy(r => r.Code));

        RebuildMethodFilters();
        ApplyMethodFilter();
    }

    /// <summary>算"风格温度计"那一行——这几天钱在往红利/低波躲，还是往成长跑。
    ///
    /// 为什么要有这一行：统计过"大盘跌时蓝筹会不会涨"（2016-2026本地数据），**绝对上涨几乎不发生**
    /// （沪深300跌超3%的37天里蓝筹篮子上涨占比0%），**但跑赢很稳定**（跑赢率92%）。所以真正有信息量
    /// 的不是"蓝筹涨没涨"，而是"钱此刻在往防御还是成长跑"——总开关告诉你能不能建仓，这一行告诉你
    /// 市场在偏向哪一边。
    ///
    /// 成分股只取最近60个自然日的K线（够算5日收益，不用把十年历史全捞出来），**一律用后复权**：
    /// 红利篮子全是高分红股，前复权序列的除权跳空会被算成日收益，实测能把结论算反（见 StyleGauge）。</summary>
    private void BuildStyleGauge()
    {
        var market = _barRepository.Query(MarketIndexCatalog.All.First(i => i.Symbol == "sh000300").Symbol, Granularity.Day);
        if (market.Count == 0) { StyleText = ""; return; }

        var start = market[^1].PeriodStart.AddDays(-60);
        // 口径优先 day_adj（本地算的乘法式复权，收益率精确），库里还没有就退回 day_hfq。
        // 这里最吃口径的是红利篮子——全是高分红股，而数据源的后复权恰恰把这类压得最狠
        // （实测收益率中位 ×0.967、5% 分位 ×0.754）。见 Granularity.DayAdj 的注释。
        List<Bar> Bars(string code)
        {
            var bars = _barRepository.Query(code, Granularity.DayAdj, start);
            return bars.Count > 0 ? bars : _barRepository.Query(code, Granularity.DayHfq, start);
        }
        List<List<Bar>> Members(string indexCode) => _indexConsRepository
            .GetConsByIndex(indexCode)
            .Select(Bars)
            .Where(bars => bars.Count > 0)
            .ToList();

        var result = StyleGauge.Build(
            market,
            Members(StyleGauge.DividendIndex),
            Members(StyleGauge.BlueChipIndex),
            _barRepository.Query("sz399006", Granularity.Day));

        if (result == null) { StyleText = ""; return; }
        StyleText = result.Text;
        StyleColor = result.Mood switch
        {
            StyleMood.Defensive => ThemeBrushes.SteelBlue,   // 防御占优：跟"总开关关闭"的红区分开，它本身不是坏消息
            StyleMood.RiskOn => ThemeBrushes.Firebrick,      // 成长占优（涨红跌绿的习惯，红=进攻）
            _ => ThemeBrushes.Gray,
        };
    }

    /// <summary>重建方法列表头的过滤下拉项（"全部方法" + 本轮出现过的各方法，都带只数）——刷新后
    /// 尽量保留用户当前选中的方法（选项对象会重建，靠方法名重新对上），那个方法本轮没有了就退回"全部"。</summary>
    private void RebuildMethodFilters()
    {
        var keep = _selectedMethodFilter?.Method;
        var counts = _allRows
            .SelectMany(r => r.Methods)
            .GroupBy(m => m)
            .ToDictionary(g => g.Key, g => g.Count());

        MethodFilters.Clear();
        MethodFilters.Add(new MethodFilterOption { Method = null, Display = $"全部方法 ({_allRows.Count})" });
        foreach (var kv in counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key))
            MethodFilters.Add(new MethodFilterOption { Method = kv.Key, Display = $"{kv.Key} ({kv.Value})" });

        // 直接改字段、不走属性 setter——这里不该触发 ApplyMethodFilter（调用方紧接着就会调一次）。
        _selectedMethodFilter = MethodFilters.FirstOrDefault(o => o.Method == keep) ?? MethodFilters[0];
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedMethodFilter)));
    }

    /// <summary>按当前选中的方法筛选表格并重建汇总——体检结果已在 <see cref="Reload"/> 里算好，这里
    /// 只做筛选，所以切换过滤是瞬时的、不重读数据库。</summary>
    private void ApplyMethodFilter()
    {
        var method = _selectedMethodFilter?.Method;
        var rows = method == null
            ? _allRows
            : _allRows.Where(r => r.Methods.Contains(method)).ToList();

        StockRows.Clear();
        foreach (var r in rows) StockRows.Add(r);
        BuildSummary(_gateAboveCount, rows, _entryCount, method);
    }

    /// <param name="methodFilter">当前生效的方法过滤（null=全部）——过滤生效时汇总只统计该方法选出的
    /// 股票，并在标题上标出来，这样"按方法对比表现"看到的数字和表格是一致的。</param>
    private void BuildSummary(int gateAboveCount, IReadOnlyList<MorningStockRowViewModel> rows, int entryCount, string? methodFilter)
    {
        var sb = new StringBuilder();
        sb.AppendLine(gateAboveCount switch
        {
            2 => "1) 大盘总开关开启 → 今天可以正常建仓；从自选里优先看\"✓正常\"且站上60日线的标的。",
            1 => "1) 大盘总开关半开 → 只轻仓试错，不重仓；等两个指数都站上60日线再正常建仓。",
            _ => "1) 大盘总开关关闭 → 今天不建新仓；已有仓位逢反弹降低，等指数重新站上60日线。",
        });

        if (rows.Count == 0)
        {
            sb.AppendLine(methodFilter == null
                ? "2) 主动仓为空——晨检只体检这一页里的票（打算买卖的那些）。在\"自选股\"或\"查询\"页选中想盯的票，" +
                  "点\"加入主动仓\"即可；各方法丢进自选的票只是算法验证样本，不会自动进来。"
                : $"2) 【仅方法：{methodFilter}】主动仓里没有该方法来源的票——把方法列表头的下拉切回\"全部方法\"看全部。");
        }
        else
        {
            var stop = rows.Where(r => r.Severity == 0).Select(r => r.Name).ToList();
            var trim = rows.Where(r => r.Severity == 1).Select(r => r.Name).ToList();
            var chip = rows.Where(r => r.Severity == 2).Select(r => r.Name).ToList();
            var weakHold = rows.Where(r => r.Severity == 3 && r.IsHolding).Select(r => r.Name).ToList();
            var weakWatch = rows.Where(r => r.Severity == 3 && !r.IsHolding && !r.IsClosed).Select(r => r.Name).ToList();
            var okHold = rows.Where(r => r.Severity == 4 && r.IsHolding).Select(r => r.Name).ToList();
            var okWatch = rows.Where(r => r.Severity == 4 && !r.IsHolding && !r.IsClosed).Select(r => r.Name).ToList();
            var closed = rows.Where(r => r.IsClosed).Select(r => $"{r.Name}({r.RealizedText})").ToList();
            int holding = rows.Count(r => r.IsHolding);
            // 去重说明只在"全部方法 + 真有重复记录"时展示：过滤后拿总记录数跟子集比是没有意义的。
            var dedupNote = methodFilter == null && entryCount != rows.Count ? $"，{entryCount} 条记录按股票去重" : "";
            var filterNote = methodFilter == null ? "" : $"【仅方法：{methodFilter}】";
            sb.AppendLine($"2) {filterNote}主动仓 {rows.Count} 只体检结果（持仓 {holding} 只 / 待买 {rows.Count - holding - closed.Count} 只 / 已平仓 {closed.Count} 只{dedupNote}）：");

            // 方法横向对比用的整体口径：平均"较基准涨跌"+上涨占比（持仓算较买入价、待买算较自选日收盘）。
            var pcts = rows.Where(r => r.SinceBasisPct.HasValue).Select(r => r.SinceBasisPct!.Value).ToList();
            if (pcts.Count > 0)
            {
                var avg = pcts.Average();
                int up = pcts.Count(p => p >= 0);
                sb.AppendLine($"   · {(methodFilter == null ? "全部" : methodFilter)}整体：平均较基准 {(avg >= 0 ? "+" : "")}{avg:F1}%，" +
                              $"上涨 {up} 只 / 下跌 {pcts.Count - up} 只（占比 {(double)up / pcts.Count * 100:F0}%）");
            }
            // 财报窗口单列一行——它跟止损/止盈那几档是正交的（一只票可以既"正常持有"又"3天后财报"），
            // 塞进 Severity 分组会互相盖掉，所以单独列，并排在纪律条目最前面：这是今天就要决定的事。
            var earningsNear = rows.Where(r => r.EarningsNear)
                                   .OrderBy(r => r.DaysToEarnings)
                                   .Select(r => $"{r.Name}({r.EarningsDate:MM-dd}，{(r.DaysToEarnings == 0 ? "今天" : $"{r.DaysToEarnings}天后")}{(r.IsHolding ? "，持仓中" : "")})")
                                   .ToList();
            if (earningsNear.Count > 0)
                sb.AppendLine($"   · ⚠ 临近财报（{MorningStockRowViewModel.EarningsWarnDays}天内）：{string.Join("、", earningsNear)}" +
                              "——回测参数没区分财报窗口，跨事件持仓的风险自己认；预期打得越满，兑现日越容易利好出尽。");
            var earningsPassed = rows.Where(r => r.EarningsJustPassed).Select(r => $"{r.Name}({r.EarningsDate:MM-dd})").ToList();
            if (earningsPassed.Count > 0)
                sb.AppendLine($"   · 财报刚披露：{string.Join("、", earningsPassed)}——记得跑一次\"季度/不定期\"抓取，" +
                              "否则各方法的财务条件还在用上一期数据。");

            if (stop.Count > 0) sb.AppendLine($"   · [持仓]触发15%回撤止损（最优先处理）：{string.Join("、", stop)}");
            if (trim.Count > 0) sb.AppendLine($"   · [持仓]触发+50%止盈减仓：{string.Join("、", trim)}");
            if (chip.Count > 0) sb.AppendLine($"   · 股东户数暴增警示：{string.Join("、", chip)}");
            if (weakHold.Count > 0) sb.AppendLine($"   · [持仓]60日线下不加仓：{string.Join("、", weakHold)}");
            if (weakWatch.Count > 0) sb.AppendLine($"   · [待买]60日线下暂不买入：{string.Join("、", weakWatch)}");
            if (okHold.Count > 0) sb.AppendLine($"   · [持仓]正常继续持有：{string.Join("、", okHold)}");
            if (okWatch.Count > 0) sb.AppendLine($"   · [待买]正常（开关重开后优先下手）：{string.Join("、", okWatch)}");
            if (closed.Count > 0) sb.AppendLine($"   · 已平仓交易留痕：{string.Join("、", closed)}");
            if (holding == 0) sb.AppendLine("   （提示：买入后到“主动仓”页把买入日期/买入价/股数填上，止损止盈就按你的真实成本盯）");
        }

        sb.Append("3) 纪律提醒：止损/止盈今天就执行，不等\"再看一天\"；参数不微调；每季度重新回测一次规则。");
        SummaryText = sb.ToString();
    }
}
