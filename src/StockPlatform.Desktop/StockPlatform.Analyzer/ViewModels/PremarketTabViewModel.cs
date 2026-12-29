using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using StockPlatform.Analyzer.Watchlist;
using StockPlatform.Data.Sqlite;
using StockPlatform.Logic.Abstractions;
using StockPlatform.Logic.Models;
using StockPlatform.Logic.Services;

namespace StockPlatform.Analyzer.ViewModels;

/// <summary>卡片里的一条公告。</summary>
public sealed record PremarketNewsLine(string DateText, string Title, string? Url, bool IsKey);

/// <summary>卡片里的一行日程。从公告来的能点开原文，<paramref name="Url"/> 为空的不能点。</summary>
public sealed record PremarketUpcomingLine(string DateText, string Text, string? Url)
{
    public bool HasUrl => Url is not null;
}

/// <summary>"国际和政策"里的一条；卡片上的"相关消息"也用它。</summary>
public sealed record PremarketDigestLine(string TimeText, string NatureText, string Fact, string BoardsText, string? Url, string Tip);

/// <summary>顶部外盘那一行里的一格。</summary>
public sealed record OverseasCell(string Name, string PctText, string DateText, bool IsUp, bool IsDown, string Tip);

/// <summary>价位条里的一格：从低到高排，现价夹在中间。</summary>
public sealed record PremarketPriceCell(string PriceText, string Label, string GapText, bool IsNow);

/// <summary>资金那行的一段，流入红、流出绿。</summary>
public sealed record PremarketMoneyCell(string Label, string Text, bool IsUp, bool IsDown);

/// <summary>一只票的卡片（只展示，内容全由 <see cref="PremarketPlanComposer"/> 算好）。</summary>
public sealed class PremarketCardViewModel(PremarketCard c, IReadOnlyList<PremarketDigestLine> related)
{
    /// <summary>"国际和政策"里跟这只票同板块的几条。只是按板块对上，不算"有事"，不影响排序。</summary>
    public IReadOnlyList<PremarketDigestLine> Related => related;
    public bool HasRelated => related.Count > 0;
    public string Code => c.Code;
    public string Name => c.Name;
    public string RoleText => c.Role switch
    {
        PremarketRole.Holding => c.AlsoCore ? "持仓 + 底仓" : "持仓",
        PremarketRole.Candidate => "待买",
        _ => "底仓",
    };
    public string CloseText => c.Levels is { } l ? $"{l.Close:F2}" : "没有K线";
    public string ChangeText => c.Levels?.ChangePct is { } p ? $"{p:+0.00;-0.00;0.00}%" : "";
    public string CloseDateText => c.Levels is { } l ? $"{l.Date:MM-dd} 收盘" : "";
    public bool IsUp => c.Levels?.ChangePct > 0;
    public bool IsDown => c.Levels?.ChangePct < 0;
    public bool HasSomething => c.HasSomething;

    public string? NewsProblem => c.NewsProblem;
    public bool HasNewsProblem => c.NewsProblem is not null;
    public IReadOnlyList<PremarketNewsLine> News { get; } = c.News.Select(Line).ToList();
    /// <summary>只有确实抓到了才敢说"没有新公告"。</summary>
    public bool ShowNoNews => c.News.Count == 0 && c.NewsProblem is null;
    /// <summary>看过的重点公告和新出的例行公告，平时收着，点开才列。</summary>
    public IReadOnlyList<PremarketNewsLine> MoreNews { get; } = c.RecentKey.Concat(c.RoutineNews).Select(Line).ToList();
    public bool HasMoreNews => MoreNews.Count > 0;
    public string MoreNewsHeader => string.Join("　", new[]
    {
        c.RecentKey.Count > 0 ? $"近 {PremarketPlanComposer.RecentKeyDays} 天重点 {c.RecentKey.Count} 条" : "",
        c.RoutineNews.Count > 0 ? $"例行 {c.RoutineNews.Count} 条" : "",
    }.Where(t => t.Length > 0));

    /// <summary>一直挂着的（正开着的减持窗口）日期在文字里，前面不再放一个日期，免得看成"那天要出事"。</summary>
    public IReadOnlyList<PremarketUpcomingLine> Upcoming { get; } =
        c.Upcoming.Select(u => new PremarketUpcomingLine(u.Pinned ? "" : u.Date.ToString("MM-dd"), u.Text, u.Url)).ToList();
    public bool HasUpcoming => c.Upcoming.Count > 0;

    public IReadOnlyList<DisciplineItem> Tags => c.Tags;
    public string AdviceText => c.AdviceText;
    public bool HasTagRow => c.Tags.Count > 0 || c.AdviceText.Length > 0;

    public IReadOnlyList<PremarketPriceCell> Prices { get; } = PriceCells(c.Levels);
    public bool HasPrices => Prices.Count > 0;

    public IReadOnlyList<PremarketMoneyCell> Money { get; } =
        c.Money.Select(m => new PremarketMoneyCell(m.Label, Yuan(m.Net), m.Net > 0, m.Net < 0)).ToList();
    public string MoneyDayText => c.MoneyDay is { } d ? $"到 {d:MM-dd}" : "没有数据";
    public IReadOnlyList<string> Plan => c.Plan;
    public bool HasPlan => c.Plan.Count > 0;

    private static IReadOnlyList<PremarketPriceCell> PriceCells(KeyPriceLevels? lv)
    {
        if (lv is null) return [];
        PremarketPriceCell Cell(PriceLevel l) =>
            new($"{l.Price:F2}", ShortLabel(l.Label), $"{(l.Price / lv.Close - 1) * 100:+0.0;-0.0;0.0}%", false);
        // 上方空着多半是创了新高，不说一声会以为漏了
        var above = lv.Above.Count > 0 ? lv.Above.Select(Cell) : [new PremarketPriceCell("—", "上方没有近期价位", "", false)];
        return [.. lv.Below.Reverse().Select(Cell), new($"{lv.Close:F2}", "现价", "", true), .. above];
    }

    /// <summary>"昨低/5日线/10日线" → "昨低/5/10日线"：格子窄，几条均线并在一起时省掉重复的字。</summary>
    private static string ShortLabel(string label)
    {
        var parts = label.Split('/');
        var averages = parts.Where(p => p.EndsWith("日线")).ToList();
        if (averages.Count < 2) return label;
        return string.Join("/", parts.Except(averages).Append(string.Join("/", averages.Select(p => int.Parse(p[..^2])).Order()) + "日线"));
    }

    private static string Yuan(double v) =>
        Math.Abs(v) >= 1e8 ? $"{v / 1e8:+0.00;-0.00}亿" : $"{v / 1e4:+0;-0;0}万";

    private static PremarketNewsLine Line(PremarketNews n) =>
        new(n.Date.ToString("MM-dd"), n.Title, n.Url, n.Tier == AnnouncementTier.Key);
}

/// <summary>
/// 【盘前策略】页（2026-12-28，见 doc/premarket-plan-design.md）。回答三件事：昨晚到今早出了什么、
/// 接下来有什么日子要防、每只票涨到哪跌到哪怎么应对。
///
/// **只读本机的库，不联网**。所以每类数据截至什么时候都写在页面底部，没抓到的标红——
/// 不写的话，断网那天看起来跟"昨晚没消息"一模一样。
///
/// 读库放在后台（<see cref="Task.Run(Action)"/>）：晨检体检、K线、公告逐只读，几十只要一两秒。
/// </summary>
public sealed class PremarketTabViewModel : INotifyPropertyChanged
{
    private readonly string _db;
    private readonly JsonWatchlistStore _watchlist;
    private readonly JsonCorePositionStore _corePositions;
    private readonly IBarRepository _bars;
    private readonly IShareholderRepository _shareholders;
    private readonly IFinancialRepository _financials;
    private bool _loaded, _running, _again;

    public ObservableCollection<PremarketCardViewModel> Cards { get; } = [];
    public ObservableCollection<OverseasCell> Overseas { get; } = [];
    public ObservableCollection<DataAsOf> AsOf { get; } = [];
    public RelayCommand RefreshCommand { get; }

    private string _status = "";
    public string Status { get => _status; private set => Set(ref _status, value); }

    private string _gateText = "";
    public string GateText { get => _gateText; private set => Set(ref _gateText, value); }

    private string _chinextText = "";
    public string ChinextText { get => _chinextText; private set => Set(ref _chinextText, value); }

    private string _overseasProblem = "";
    public string OverseasProblem { get => _overseasProblem; private set => Set(ref _overseasProblem, value); }

    public ObservableCollection<PremarketDigestLine> Digest { get; } = [];

    private string _digestProblem = "";
    /// <summary>摘要没有、不是最新的、或上次失败时的说明；空＝正常。</summary>
    public string DigestProblem { get => _digestProblem; private set => Set(ref _digestProblem, value); }

    private string _digestHeader = "国际和政策";
    public string DigestHeader { get => _digestHeader; private set => Set(ref _digestHeader, value); }

    private bool _trackedScope;
    /// <summary>false＝持仓＋底仓（默认）；true＝主动仓全部＋底仓。改了立刻重读。</summary>
    public bool TrackedScope
    {
        get => _trackedScope;
        set { if (_trackedScope == value) return; Set(ref _trackedScope, value); _ = RunAsync(); }
    }

    public PremarketTabViewModel(string dbPath, JsonWatchlistStore watchlist, JsonCorePositionStore corePositions,
        IBarRepository bars, IShareholderRepository shareholders, IFinancialRepository financials)
    {
        (_db, _watchlist, _corePositions, _bars, _shareholders, _financials)
            = (dbPath, watchlist, corePositions, bars, shareholders, financials);
        RefreshCommand = new RelayCommand(_ => _ = RunAsync());
    }

    /// <summary>第一次切到这页时读一次，之后靠【刷新】。</summary>
    public void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        _ = RunAsync();
    }

    private sealed record Result(
        IReadOnlyList<PremarketCard> Cards, IReadOnlyList<OverseasQuote> Overseas, bool OverseasFresh,
        MarketGate Gate, string ChinextText, IReadOnlyList<DataAsOf> AsOf, DateTime? LastClose,
        string DigestHeader, string DigestProblem, IReadOnlyList<PremarketDigestLine> Digest,
        IReadOnlyDictionary<string, IReadOnlyList<PremarketDigestLine>> Related);

    private async Task RunAsync()
    {
        // 正在读的时候又点了（或切了范围）：记一笔，读完再来一次，别让两次结果互相盖
        if (_running) { _again = true; return; }
        _running = true;
        try
        {
            do
            {
                _again = false;
                Status = "读取中…";
                try { Show(await Task.Run(() => Build(_trackedScope, DateTime.Now))); }
                catch (Exception ex) { Status = $"读取失败：{ex.Message}"; }
            } while (_again);
        }
        finally { _running = false; }
    }

    private Result Build(bool tracked, DateTime now)
    {
        if (!File.Exists(_db)) throw new FileNotFoundException("本地还没有数据文件，先运行抓取程序");
        var today = DateOnly.FromDateTime(now);
        var source = new SqlitePremarketSource(_db);
        var announcements = new SqliteStockAnnouncementRepository(_db);
        var texts = new SqliteAnnouncementTextRepository(_db);
        var states = announcements.GetStates();

        var tradingDays = source.ReadTradingDays(today.AddDays(-30), today);
        var lastClose = PremarketPlanComposer.LastClose(tradingDays, now)
            ?? throw new InvalidOperationException("交易日历是空的或过期了，先在抓取程序里跑【交易日历】");
        var lastDay = DateOnly.FromDateTime(lastClose);

        // ── 大盘 ──（红绿灯用晨检那个行模型算，两页结论一定一样）
        var csi300 = new IndexLightRowViewModel("sh000300", "沪深300", _bars.Query("sh000300", Granularity.Day));
        var chinext = new IndexLightRowViewModel("sz399006", "创业板指", _bars.Query("sz399006", Granularity.Day));
        var gate = PremarketPlanComposer.GateOf(csi300.AboveMa60, chinext.AboveMa60);

        // ── 名单 ──
        var pool = _watchlist.Load().Where(e => e.IsInTradePool && !string.IsNullOrWhiteSpace(e.Code))
            .GroupBy(e => e.Code)
            .Where(g => tracked || g.Any(e => e.IsHoldingPosition)).ToList();
        var core = _corePositions.Load().Where(e => !string.IsNullOrWhiteSpace(e.Code))
            .GroupBy(e => e.Code).ToDictionary(g => g.Key, g => g.First().Name ?? "");

        var inputs = new List<PremarketStockInput>();
        foreach (var g in pool)
        {
            bool holding = g.Any(e => e.IsHoldingPosition);
            DisciplineNote? note = null;
            if (holding)
            {
                var row = MorningStockRowViewModel.ForStock(g, _bars, _shareholders, _financials);
                note = new DisciplineNote(row.DisciplineItems, row.AdviceShort, row.Severity <= 2);
            }
            inputs.Add(Input(g.Key, g.First().Name ?? "", holding ? PremarketRole.Holding : PremarketRole.Candidate,
                             core.ContainsKey(g.Key), note));
        }
        var inPool = pool.Select(g => g.Key).ToHashSet();
        foreach (var (code, name) in core.Where(c => !inPool.Contains(c.Key)))
            inputs.Add(Input(code, name, PremarketRole.Core, true, null));

        PremarketStockInput Input(string code, string name, PremarketRole role, bool alsoCore, DisciplineNote? note)
        {
            var bars = _bars.Query(code, Granularity.DayRaw, now.Date.AddDays(-200));
            if (bars.Count > 0)
                bars = KeyPriceLevels.AlignToLatest(code, bars,
                    source.ReadExDividends(code, DateOnly.FromDateTime(bars[0].PeriodStart), today)).ToList();
            return new PremarketStockInput(code, name, role, alsoCore, KeyPriceLevels.Compute(bars),
                announcements.Read(code, today.AddDays(-PremarketPlanComposer.RecentKeyDays)),
                states.GetValueOrDefault(code)?.LastOkAt,
                [
                    .. source.ReadUpcoming(code, today, today.AddDays(PremarketPlanComposer.UpcomingDays)),
                    .. AnnouncementSchedule.Build(
                        texts.ReadDated(code, today.AddDays(-AnnouncementSchedule.ReductionLookbackDays)), today),
                ],
                source.ReadMainNet(code, today), note);
        }

        var cards = PremarketPlanComposer.Order(inputs.Select(i => PremarketPlanComposer.Compose(i, gate, lastClose, now)));

        // ── 外盘 ──
        var quotes = new SqliteOverseasQuoteRepository(_db).ReadLatest().ToDictionary(q => q.Symbol);
        var ordered = OverseasMarketCatalog.All.Where(e => quotes.ContainsKey(e.Symbol)).Select(e => quotes[e.Symbol]).ToList();
        DateTime? overseasAt = ordered.Count == OverseasMarketCatalog.All.Count ? ordered.Min(q => q.FetchedAt) : null;
        bool overseasFresh = PremarketPlanComposer.IsFresh(overseasAt, now);

        // ── 数据截至 ──
        var asOf = new List<DataAsOf>
        {
            Announcements(inputs, now),
            new("外盘", ordered.Count == 0 ? "没抓到"
                : ordered.Count < OverseasMarketCatalog.All.Count ? $"只有 {ordered.Count}/{OverseasMarketCatalog.All.Count} 个标的"
                : $"{overseasAt:MM-dd HH:mm} 抓的", !overseasFresh),
            ByDay("日K", inputs.Select(i => i.Levels is { } l ? DateOnly.FromDateTime(l.Date) : (DateOnly?)null).ToList()),
            ByDay("主力资金", inputs.Select(i => i.MainNet.Count > 0 ? i.MainNet[0].Day : (DateOnly?)null).ToList()),
        };
        var scheduleAt = source.ReadScheduleFetchedAt();
        // 日程每个工作日更新一次，长假前后会隔好几天，放宽到 5 天
        asOf.Add(new("财报、解禁、分红日程", scheduleAt is { } s ? $"{s:MM-dd HH:mm} 抓的" : "没抓到",
                     scheduleAt is not { } s2 || now - s2 > TimeSpan.FromDays(5)));

        // ── 国际和政策 ──
        var news = new SqliteNewsRepository(_db);
        var digest = news.ReadLatestOk();
        var latest = news.ReadLatest();
        bool current = digest?.WindowFrom == lastClose;
        var flashes = news.ReadFlashes(digest?.Items.SelectMany(i => i.FlashIds).ToHashSet() ?? []).ToDictionary(f => f.Id);
        var lines = (digest?.Items ?? []).Select(i => (Item: i, Line: DigestLine(i, flashes))).ToList();
        var problem = latest?.Error is { } err ? $"{latest.RunAt:MM-dd HH:mm} 那次没成：{err}"
            : digest is null ? "还没生成过（抓取程序里先跑【财经快讯】，再跑【国际政策摘要】）" : "";
        if (digest is not null && !current)
            problem = $"下面是 {digest.WindowFrom:MM-dd} 收盘后的旧摘要，{lastClose:MM-dd} 收盘以来的还没生成。" + problem;
        asOf.Add(new("国际和政策", digest is null ? "没有" : $"{digest.RunAt:MM-dd HH:mm} 整理的", !current));

        // 旧摘要不往卡片上挂：那些事多半已经反映过了
        var boards = current ? news.ReadBoards(inputs.Select(i => i.Code).ToList()) : new Dictionary<string, IReadOnlyList<string>>();
        var related = boards.ToDictionary(p => p.Key, p => (IReadOnlyList<PremarketDigestLine>)lines
            .Select(l => (l.Line, Hit: l.Item.Boards.Intersect(p.Value).ToList())).Where(l => l.Hit.Count > 0)
            .Take(3).Select(l => l.Line with { BoardsText = string.Join("、", l.Hit) }).ToList());

        return new Result(cards, ordered, overseasFresh, gate,
            $"创业板指 {chinext.CloseText}，60日线 {chinext.Ma60Text}，{chinext.StateText}", asOf, lastClose,
            digest is null ? "国际和政策" : $"国际和政策 {lines.Count} 条（{digest.WindowFrom:MM-dd HH:mm} 以来，AI 整理，要紧的看原文）",
            problem, lines.Select(l => l.Line).ToList(), related);

        DataAsOf ByDay(string label, IReadOnlyList<DateOnly?> days)
        {
            if (days.Count == 0) return new(label, "没有票", false);
            int behind = days.Count(d => d is null || d < lastDay);
            var newest = days.Max();
            return newest is null ? new(label, "没抓到", true)
                : behind == 0 ? new(label, $"到 {newest:MM-dd}", false)
                : new(label, $"到 {newest:MM-dd}，有 {behind} 只没到 {lastDay:MM-dd}（停牌或还没抓）", true);
        }
    }

    private static PremarketDigestLine DigestLine(NewsDigestItem item, IReadOnlyDictionary<string, NewsFlash> flashes)
    {
        var sources = item.FlashIds.Where(flashes.ContainsKey).Select(id => flashes[id]).ToList();
        static string Time(NewsFlash f) => f.PublishTime.ToString(f.PublishTime.TimeOfDay == TimeSpan.Zero ? "MM-dd" : "MM-dd HH:mm");
        return new PremarketDigestLine(
            sources.Count > 0 ? Time(sources[0]) : "",
            item.Nature switch
            {
                NewsNature.Happened => "已发生", NewsNature.Official => "官方表态", NewsNature.Opinion => "机构观点", _ => "媒体报道",
            },
            item.Fact, string.Join("、", item.Boards), sources.FirstOrDefault()?.Url,
            "点开看原文。依据：\n" + string.Join("\n", sources.Select(f => $"{Time(f)}  {f.Title}"))
            + (item.IsTitle ? "\n（AI 写的数字跟原文对不上，这里放的是原标题）" : ""));
    }

    private static DataAsOf Announcements(IReadOnlyList<PremarketStockInput> inputs, DateTime now)
    {
        if (inputs.Count == 0) return new("公告", "没有票", false);
        var bad = inputs.Where(i => !PremarketPlanComposer.IsFresh(i.AnnouncementsOkAt, now)).ToList();
        var latest = inputs.Max(i => i.AnnouncementsOkAt);
        if (latest is null) return new("公告", "没抓到（抓取程序里【自选公告】还没跑成过）", true);
        if (bad.Count == 0) return new("公告", $"{latest:MM-dd HH:mm} 抓的", false);
        return new("公告", $"{latest:MM-dd HH:mm} 抓的，{bad.Count} 只没抓到最近的："
                         + string.Join("、", bad.Take(5).Select(i => i.Name)) + (bad.Count > 5 ? "…" : ""), true);
    }

    private void Show(Result r)
    {
        Cards.Clear();
        foreach (var c in r.Cards) Cards.Add(new PremarketCardViewModel(c, r.Related.GetValueOrDefault(c.Code) ?? []));

        Digest.Clear();
        foreach (var d in r.Digest) Digest.Add(d);
        DigestHeader = r.DigestHeader;
        DigestProblem = r.DigestProblem;

        Overseas.Clear();
        foreach (var q in r.Overseas)
            Overseas.Add(new OverseasCell(q.Name, $"{q.ChangePct:+0.00;-0.00;0.00}%",
                $"{q.TradeDate:MM-dd}{(q.IsFinal ? "" : " 盘中")}", q.ChangePct > 0, q.ChangePct < 0,
                $"{q.Name}  {q.Close:0.##}（前收 {q.PrevClose:0.##}）\n当地 {q.QuoteTime:yyyy-MM-dd HH:mm}，本机 {q.FetchedAt:MM-dd HH:mm} 抓的"));
        OverseasProblem = r.Overseas.Count == 0 ? "外盘没抓到" : r.OverseasFresh ? "" : "外盘不是最新的";

        GateText = r.Gate switch
        {
            MarketGate.Open => "🟢 总开关：开启",
            MarketGate.Half => "🟡 总开关：半开，轻仓",
            _ => "🔴 总开关：关闭，不建新仓",
        };
        ChinextText = r.ChinextText;

        AsOf.Clear();
        foreach (var a in r.AsOf) AsOf.Add(a);

        int something = r.Cards.Count(c => c.HasSomething);
        Status = r.Cards.Count == 0
            ? _trackedScope ? "主动仓和底仓里都没有票。" : "当前没有持仓和底仓——勾上【主动仓全部】可以看打算买的那些。"
            : $"{(_trackedScope ? "主动仓全部 + 底仓" : "持仓 + 底仓")} {r.Cards.Count} 只，{something} 只有事。"
              + $"新消息＝{r.LastClose:MM-dd} 收盘以后第一次看到的。";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
