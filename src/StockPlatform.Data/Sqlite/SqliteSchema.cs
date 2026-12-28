using Microsoft.Data.Sqlite;
using StockPlatform.Logic.Models;

namespace StockPlatform.Data.Sqlite;

/// <summary>DDL for the shared SQLite schema (see doc/data-platform-design.md section 4). Idempotent.</summary>
public static class SqliteSchema
{
    public static void EnsureSchema(SqliteConnection conn)
    {
        // WAL（2026-08-21）：分析程序不再拿"拷过来/下载来的副本"，而是直接读 Fetcher 正在写的
        // 那个库（见 AnalyzerPaths 类注释）。默认的 delete 模式下写事务要加排他锁、读方直接吃
        // SQLITE_BUSY，早上"一边抓一边看盘"必然报 database is locked；WAL 下读写互不阻塞。
        //
        // journal_mode 是**写进数据库文件头的持久属性**，设一次就永久生效，所以这里每次调用实际
        // 只有第一次起作用。但切换需要独占访问：若此刻另一个程序正开着这个库，这条 PRAGMA 不报错、
        // 只是返回旧模式，下次无人占用时再切——所以升级后第一次请单独开 Fetcher 跑一遍。
        using (var wal = conn.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode=WAL;";
            wal.ExecuteScalar();
        }

        // 迁移：IndexWeight 2026-07-16 改为按 as_of_date 版本化（PK 加 as_of_date 保留历史各期权重）。
        // 旧表(PK不含 as_of_date)先删掉、由下面 CREATE 重建——权重数据可随时重拉，改造前基本为空。
        DropTableIfPkMismatch(conn, "IndexWeight", "as_of_date");

        // ══ 补列跑两次，两次都必要（2026-09-08 修）══════════════════════════════
        //
        // ① 这一次是给**老库**补：下面那段 DDL 里可能有 CREATE INDEX 建在后加的列上，
        //    而 CREATE TABLE IF NOT EXISTS 对已存在的表是空操作、不会补列——顺序反了的话
        //    老库一开程序就崩在 no such column（实际撞上的是
        //    ix_custsupp_pcode ON StockCustomerSupplier(partner_code)，窗口都开不出来）。
        // ② DDL 之后还要再跑一次，是给**新库**补：有些后加的列（StockMeta.type、
        //    BlockTrade.buyer_code…）当初只写进了这份补列名单、没有补进 CREATE TABLE，
        //    新建的表里并没有它们。
        //
        // 两次之间不会互相打架：每一条都先查列在不在、表在不在，幂等且很便宜（pragma 查询）。
        // 真正的理想状态是新列同时写进 CREATE TABLE，那样第二次就是纯空转——但那要人记得，
        // 而这个坑正是"人没记得"造成的，所以宁可多跑一遍。
        MigrateColumns(conn);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Bar (
                code TEXT NOT NULL,
                granularity TEXT NOT NULL,
                period_start TEXT NOT NULL,
                open REAL, close REAL, high REAL, low REAL,
                volume REAL, amount REAL, turnover REAL,
                fetched_at TEXT,
                PRIMARY KEY (code, granularity, period_start)
            );

            -- 数据源已确认"这只标的在这一天之前没有K线"的水位（2026-09-07）。
            --
            -- 为什么需要它：【拉取区间数据】往前补历史时，一只 2020 年上市的票被请求 1990~2016
            -- 必然返回空。以前"成功返回空"这个结论不落库，于是每次重跑都得重新试一遍——
            -- 2026-09-07 用户实测：5558 只个股 × 3 个粒度 ≈ 一万六千个请求、四个半小时零写入，
            -- 光第一个阶段就跑了 1 小时 15 分（数据库文件 mtime 全程不动，用户看着像空转）。
            -- 记下来之后，下一轮把缺口起点抬到这一天，抬过缺口就整只跳过、连请求都不发。
            --
            -- 跟 MissingBarConfirmed 的分工：那张表是**逐日**白名单（一天一行），解决体检时
            -- "停牌 vs 漏抓"分不清的问题，量小（十年才几天）；这张表记的是**一整段**的下界，
            -- 一行顶几千个交易日——上市前那段用逐日表存要写千万行，存不下。
            --
            -- granularity 要记：day/day_hfq/day_raw 三条线的水位线本来就各自独立算。
            -- probed_at 留着是为了有回头路：【全库数据体检】勾「彻底体检」会连这张表一起清空重探。
            CREATE TABLE IF NOT EXISTS BarProbeFloor (
                code TEXT NOT NULL,
                granularity TEXT NOT NULL,
                no_data_before TEXT NOT NULL,   -- 已确认：数据源在这一天之前没有该标的该粒度的K线
                probed_at TEXT,
                PRIMARY KEY (code, granularity)
            );

            CREATE TABLE IF NOT EXISTS FundamentalMetric (
                code TEXT NOT NULL,
                metric_key TEXT NOT NULL,
                as_of_date TEXT NOT NULL,
                value REAL,
                source TEXT,
                fetched_at TEXT,
                PRIMARY KEY (code, metric_key, as_of_date)
            );

            CREATE TABLE IF NOT EXISTS NetInflow (
                code TEXT NOT NULL,
                period_start TEXT NOT NULL,
                main_net_inflow REAL,
                fetched_at TEXT,
                PRIMARY KEY (code, period_start)
            );

            CREATE TABLE IF NOT EXISTS StockMeta (
                code TEXT PRIMARY KEY,
                name TEXT,
                exchange TEXT,
                list_date TEXT,
                last_updated TEXT
            );

            CREATE TABLE IF NOT EXISTS OrderWinAnnouncement (
                code TEXT NOT NULL,
                name TEXT,
                title TEXT NOT NULL,
                publish_date TEXT NOT NULL,
                keyword TEXT,
                art_code TEXT,
                pdf_url TEXT,
                content TEXT,
                total_amount_yuan REAL,
                source TEXT,
                fetched_at TEXT,
                PRIMARY KEY (code, title, publish_date)
            );

            CREATE TABLE IF NOT EXISTS Board (
                board_code TEXT PRIMARY KEY,
                board_type INTEGER NOT NULL,   -- 0=概念/题材, 1=行业, 2=地区
                name TEXT,
                member_count INTEGER,
                change_pct REAL,
                amount REAL,
                leader_code TEXT,
                leader_name TEXT,
                as_of TEXT,
                -- 行业板块的层级树（2026-09-07）。数据来自**东财终端的本地文件**
                -- IndustryBlockRelation.dat，不联网，见 EastMoneyTerminalHierarchyProvider。
                --
                -- parent_code  父板块；一级行业、概念板块、地区板块都是 NULL
                -- board_level  这一行**自己**的层级 1/2/3；概念和地区板块为 NULL（它们本来就是平的）
                --
                -- 实测只覆盖行业板块：488/496 个行业在树里，概念 504 个和地区 31 个一个都没有。
                -- 23 个一级就是申万那套（公用事业/电子/计算机/机械设备…）。
                --
                -- ⚠ 这两列由层级导入写，**板块列表的 upsert 绝不能碰它们**——列表每天抓一次、
                --   层级季度才变一次，抓列表时根本不知道父级是谁，一碰就抹成 NULL。
                --   跟 member_count 是同一个道理（那个由成分股抓取写）。
                parent_code TEXT,
                board_level INTEGER
            );

            CREATE TABLE IF NOT EXISTS BoardMember (
                board_code TEXT NOT NULL,
                stock_code TEXT NOT NULL,
                PRIMARY KEY (board_code, stock_code)
            );

            -- 板块成分股的抓取进度（2026-09-03）。
            --
            -- 为什么需要单独记：成分股必须逐个板块去 push2 取（见 EastMoneyBoardFetcher 的类注释——
            -- 实测 datacenter 的 F10 报表会系统性漏股，液冷服务器 170 只里漏了 4 只，包括美的集团、
            -- 拓普集团这种链上有实际业务的大票），1031 个板块 ≈ 2500 个请求，而 push2 限流极敏感，
            -- **一轮跑不完是常态**。没有进度表就只能每次从头再来，永远抓不完。
            --
            -- status: ok=成功  empty=接口返回空(可能是已下架板块)  failed=取不到
            -- 只有 ok 会在下一轮被跳过；failed/empty 下轮继续重试。
            -- 【板块指数合成】上一次合成时的状态（2026-09-21）——判断这一轮能不能只追加。
            -- 判据在 Logic 的 BoardIndexIncrementalRule；三种失效来源（名单变了 / day_adj 被重写 /
            -- 成分股补了更早历史）任一命中就整段重算。
            -- ⚠ 这张表**丢了也不会错**：读不到状态就当没合成过、整段重算，只是慢一轮。
            CREATE TABLE IF NOT EXISTS BoardIndexState (
                board_code TEXT PRIMARY KEY,
                member_hash TEXT,        -- 成分股名单指纹（排序后哈希）
                last_bar_date TEXT,      -- 合成出来的最后一根日K
                member_earliest TEXT,    -- 当时成分股 day_adj 的最早日期
                synthesized_at TEXT
            );

            CREATE TABLE IF NOT EXISTS BoardMemberFetchState (
                board_code TEXT PRIMARY KEY,
                fetched_at TEXT,
                member_count INTEGER,
                status TEXT,
                message TEXT
            );

            -- 板块列表的**页级断点**（2026-09-04）。
            --
            -- 为什么需要它：push2 限流下，一轮往往抓到第 5 页就被拒。原来的做法是"这一类整轮作废、
            -- 下轮从第 1 页重来"——于是每轮都白烧 5 页配额、再在同一个地方被拒，**永远到不了第 6 页**。
            -- 记下"下次从第几页接着抓"，配额就不会浪费在已经拿到的那几页上。
            --
            -- run_started_at 是这一轮的开始时刻，同一轮抓到的板块 as_of 都写它。
            -- 等某一类凑齐了（条数＝接口自报的 total），才按它把"这一轮没出现过的板块"当已下架清掉——
            -- 清理和写入分开，半截列表就不会误删另外几个板块及其成分股。
            -- 板块列表的**暂存区**（2026-09-04）。抓到的每一页先落这儿，等这一类凑齐了
            -- （条数＝接口自报的 total），才在一个事务里整体搬进 Board 表。
            --
            -- 为什么要中间这一道：页级断点要能续，半截列表就得先存下来；可半截列表又绝不能进正表——
            -- Board 是快照语义，"这一轮没出现的板块＝已下架"会连成分股一起删掉，
            -- 而成分股是逐板块抓的、跨好几轮才攒得齐。
            -- 先前想过"写正表但推迟清理"，问题是正表会短暂地半新半旧（旧的 224 个新浪板块
            -- 和新抓的 500 个东财板块并存），那期间分析页查出来的东西是不一致的。
            -- 走暂存区就没这回事：正表要么是旧的完整快照、要么是新的完整快照。
            CREATE TABLE IF NOT EXISTS BoardStaging (
                board_type INTEGER NOT NULL,
                board_code TEXT NOT NULL,
                name TEXT,
                change_pct REAL,
                amount REAL,
                leader_code TEXT,
                leader_name TEXT,
                as_of TEXT,
                PRIMARY KEY (board_type, board_code)
            );

            CREATE TABLE IF NOT EXISTS BoardListFetchState (
                board_type INTEGER PRIMARY KEY,   -- 0=概念 1=行业
                run_started_at TEXT NOT NULL,     -- 这一轮的开始时刻（＝本轮板块的 as_of）
                next_page INTEGER NOT NULL,       -- 下次从第几页接着抓
                total INTEGER NOT NULL,           -- 接口自报的总数，用来判断凑齐没有
                fetched_count INTEGER NOT NULL,   -- 本轮已经落库多少个
                updated_at TEXT
            );

            CREATE TABLE IF NOT EXISTS IndexCons (
                index_code TEXT NOT NULL,   -- 6位指数代码
                stock_code TEXT NOT NULL,   -- 6位成分股（去前缀）
                in_date TEXT,               -- 纳入日期（新浪成分表第3列，仅供单向时点过滤）
                fetched_at TEXT,
                PRIMARY KEY (index_code, stock_code)
            );

            CREATE TABLE IF NOT EXISTS IndexWeight (
                index_code TEXT NOT NULL,
                stock_code TEXT NOT NULL,
                weight REAL,
                as_of_date TEXT NOT NULL,   -- 权重基准日（版本化：不同基准日各留一版，供回测按时点取）
                fetched_at TEXT,
                PRIMARY KEY (index_code, stock_code, as_of_date)
            );

            CREATE TABLE IF NOT EXISTS Lhb (
                trade_date TEXT NOT NULL,
                stock_code TEXT NOT NULL,
                stock_name TEXT,
                close_price REAL,
                deviation REAL,             -- 对应值；东财源不给，本地派生（见 deviation_source）
                volume REAL,                -- 成交量；东财源不给，取本地日K
                amount REAL,                -- 成交额（元；2026-10-20 前存万元，已迁移）
                reason TEXT NOT NULL,       -- 上榜指标（同股同日可多条）；东财源下是交易所原文
                fetched_at TEXT,
                -- ↓ 东财源独有（2026-09-09），新浪历史行为 NULL
                change_rate REAL, turnover_rate REAL, free_market_cap REAL,
                billboard_buy_amt REAL, billboard_sell_amt REAL,
                billboard_net_amt REAL, billboard_deal_amt REAL,
                deal_amount_ratio REAL, deal_net_ratio REAL,
                explain_text TEXT,          -- 东财"解读"；⚠ 不能叫 explain，那是 SQLite 关键字
                trade_id TEXT,              -- 榜单流水号，与 LhbSeat.trade_id 同源
                change_type TEXT, trade_market TEXT,
                d1_chg REAL, d2_chg REAL, d5_chg REAL,      -- 上榜后 N 日涨跌幅（滞后字段）
                d10_chg REAL, d20_chg REAL, d30_chg REAL,
                source TEXT,                -- 'em' / 'sina'
                deviation_source TEXT,      -- '源' / '派生' / '派生-未核验' / 空
                PRIMARY KEY (trade_date, stock_code, reason)
            );

            CREATE TABLE IF NOT EXISTS EtfIndexMap (
                etf_code TEXT NOT NULL,     -- 带前缀8位（sh510300）
                index_code TEXT,           -- 匹配到的6位指数代码，可空
                match_type TEXT,           -- exact/contains/unmatched
                PRIMARY KEY (etf_code)
            );

            CREATE TABLE IF NOT EXISTS ShareholderCount (
                code TEXT NOT NULL,         -- 6位股票代码
                report_date TEXT NOT NULL,  -- 报告期
                holder_num INTEGER,         -- 股东户数
                avg_shares REAL,            -- 户均持股数
                fetched_at TEXT,
                PRIMARY KEY (code, report_date)
            );

            CREATE TABLE IF NOT EXISTS TopShareholder (
                code TEXT NOT NULL,         -- 6位股票代码
                report_date TEXT NOT NULL,
                kind TEXT NOT NULL,         -- total=十大股东, float=十大流通股东
                rank INTEGER NOT NULL,      -- 名次
                holder_name TEXT,
                shares REAL,                -- 持股数量
                ratio REAL,                 -- 占比(%)
                share_type TEXT,            -- 股本性质
                change_direction TEXT,      -- 相对上期的增减方向：增/减，无标记为NULL
                fetched_at TEXT,
                PRIMARY KEY (code, report_date, kind, rank)
            );

            CREATE TABLE IF NOT EXISTS DelistedStock (
                code TEXT PRIMARY KEY,      -- 6位A股代码
                name TEXT,                  -- 终止上市时的简称（如"乐视退"）
                exchange TEXT,              -- sse=上交所, szse=深交所
                list_date TEXT,
                delist_date TEXT,           -- 终止上市日（上交所转板/合并的行缺失为NULL）
                fetched_at TEXT,
                -- 已经尝试过补"最后几天"K线的时间（见 StockPlatform.Tasks/DelistedTailTask）。
                -- 必须有这个标记：停牌后才退市的股票（K线止于停牌日、早于终止日）永远满足"本地最后一根
                -- 早于终止日"，没有标记就会每天徒劳重抓一次。成功尝试过即置位，之后永久跳过。
                tail_fetched_at TEXT
            );

            CREATE TABLE IF NOT EXISTS FinancialReport (
                code TEXT NOT NULL,         -- 6位股票代码
                report_date TEXT NOT NULL,  -- 报告期（季度末），不是公告日（数据源没有公告日）
                metric_key TEXT NOT NULL,   -- 规范化科目键，见 FinancialKeys
                value REAL,                 -- 单位：元；利润表/现金流为年内累计口径
                fetched_at TEXT,
                PRIMARY KEY (code, report_date, metric_key)
            );

            -- 财务数据的抓取状态（2026-08-27新增）。单独一张表而不是塞进 FinancialReport：
            -- GetLatestSnapshotByCode 是全取 metric_key 的，混一个假科目进去会进财务快照。
            -- keys_version 见 FinancialKeys.Version——增量判断要靠它识别"数据是旧版代码抓的、
            -- 科目不全"，只看 report_date 是不够的。
            CREATE TABLE IF NOT EXISTS FinancialFetchState (
                code TEXT PRIMARY KEY,      -- 6位股票代码
                keys_version INTEGER,       -- 抓这份数据时的 FinancialKeys.Version
                report_date TEXT,           -- 抓到的最新报告期（跟 FinancialReport 里的 MAX 一致，冗余但省一次聚合）
                fetched_at TEXT
            );

            CREATE TABLE IF NOT EXISTS StockIndustry (
                code TEXT PRIMARY KEY,      -- 6位股票代码
                class_code TEXT,            -- 证监会门类代码 A~S（两所官网，覆盖沪深全部）
                class_name TEXT,            -- 门类名称，如"制造业"（太粗，仅作兜底）
                major_name TEXT,            -- 证监会大类名称，如"汽车制造业"
                source TEXT,                -- 这一版是谁给的：sina / eastmoney（见 IndustrySources）
                fetched_at TEXT
            );

            CREATE TABLE IF NOT EXISTS MarginDetail (
                trade_date TEXT NOT NULL,   -- 交易日
                code TEXT NOT NULL,         -- 6位标的代码
                name TEXT,
                margin_balance REAL,        -- 融资余额(元)
                margin_buy REAL,            -- 融资买入额(元)
                short_balance REAL,         -- 融券余额(元)。⚠ 沪市数据源**不提供**这一列
                                            --   (rqylje 恒为 null)，由本地按交易所官方公式
                                            --   「融券余量 × 当日收盘价」补算，见 MarginShortBalanceFiller。
                                            --   算不出来(没有当日收盘价)时留 NULL，**不写 0**。
                short_volume REAL,          -- 融券余量(股/份)
                -- ─── 2026-09-16 新增三列。都是数据源**原本就返回、我们之前没解析**的 ───
                -- 只有沪市给偿还额；深市那张表压根没这两列，所以深市行这里是 NULL 而不是 0
                -- ——必须区分"这个市场不提供"和"当天确实是 0"。沪市融券余额恒 0 那个 bug
                -- （1675 只票、历史上从没有过非 0 值）就是 GetNum 把 null 读成 0 造成的。
                margin_repay REAL,          -- 融资偿还额(元)。沪市 rzche；深市无 → NULL
                short_sell_volume REAL,     -- 融券卖出量(股)。沪市 rqmcl；深市 xlsx 第4列
                short_repay_volume REAL,    -- 融券偿还量(股)。沪市 rqchl；深市无 → NULL
                fetched_at TEXT,
                PRIMARY KEY (trade_date, code)
            );

            -- 分红送配（2026-07-31新增，新浪 vISSUE_ShareBonus 分红派息页，非东财）——每只股票历年每个
            -- 分红方案一行。数据库里原本没有任何分红明细：前复权已把分红效果揉进价格、反而看不出"哪天除权、
            -- 每股派多少"，且减法式前复权对高分红老股会算出负价（见 project_qfq_hfq），所以分红必须单独抓。
            -- 用途：股息率因子、除权除息日核对。金额均为"每10股"口径（数据源如此）。
            CREATE TABLE IF NOT EXISTS Dividend (
                code TEXT NOT NULL,             -- 6位股票代码
                announce_date TEXT NOT NULL,    -- 公告日期（方案标识，同股同日唯一）
                bonus_shares REAL,              -- 送股（每10股送X股）
                transfer_shares REAL,           -- 转增（每10股转增X股）
                dividend_yuan REAL,             -- 派息（税前，每10股派X元）→ 每股股息=X/10
                progress TEXT,                  -- 进度：实施/预案/董事会通过/不分配 等
                record_date TEXT,               -- 股权登记日（可空：方案未实施/进行中，源给 "--"）
                ex_date TEXT,                   -- 除权除息日（可空，同上）
                fetched_at TEXT,
                PRIMARY KEY (code, announce_date)
            );

            -- 分红送配的**逐只抓取状态**（2026-09-18）——【拉取分红送配】的水位线。
            --
            -- 为什么 Dividend 表本身当不了水位线：没分红的票一行都不写，「没抓过」和
            -- 「抓过、确实没分红」长得一模一样（全市场约三千只是后者）。按行数判会让它们每轮全抓，
            -- 而这一项一轮就是 5800 个请求、半小时起，中途被限流打断就等于整轮白跑
            -- ——2026-09-18 凌晨那次正是如此，停止之后连失败名单都没留下。
            --
            -- 粒度是**只**，细于骨架的截断粒度（一批 30 只），满足 CustomerSupplierTask 立的那条
            -- 一般原则：任务的水位线必须细于骨架的截断粒度，否则被 Deadline 截断的那一批下轮会被
            -- 当成「抓过了」跳过，而且毫无征兆。
            --
            -- last_ok_at 只记**成功**那次：失败不算抓过，下一轮还得来。
            -- dividend_rows=0 是「那次确实没有」的事实记录，不是「以后别再抓了」——
            -- 新股第一次分红就会变，所以这张表只管陈旧度，不做永久跳过。
            CREATE TABLE IF NOT EXISTS DividendFetchState (
                code          TEXT PRIMARY KEY,   -- 6位股票代码（含退市股）
                last_ok_at    TEXT,               -- 上次抓成功的时刻；失败不更新
                dividend_rows INTEGER,            -- 那次拿到几条分红（0 = 确实没有）
                rights_rows   INTEGER,            -- 那次拿到几条配股
                last_fail_at  TEXT,               -- 上次失败时刻（诊断用）
                fail_reason   TEXT                -- 上次失败原因（诊断用）
            );

            -- 定期报告预约披露日（2026-09-01）——交易所要求上市公司预约本期定期报告的披露日期。
            -- 用途：主动仓的"财报日"列、以及选股时避开"马上要出财报"的票（跨财报持仓是回测参数里
            -- 没有的事件风险）。数据源是巨潮（深沪京全覆盖），见 CninfoPrebookProvider。
            --
            -- 为什么四个日期都存、而不是只存一个"下次财报日"：
            --   ① 预约日**会改**，最多能改三次——实测沪市 2000 条样本里 12% 改过；
            --   ② 改的方向**不是只会延后**：提前 55%、延后 44%，最多提前 44 天、最多延后 62 天。
            --      提前那半边更危险（你按原日期盯，财报已经出了还不知道），所以不能只在临近时复查。
            --   ③ 变更轨迹本身有信息量：反复推迟披露往往不是好信号。
            --
            -- actual_date 为空 = 这期还没披露 = 需要每天复查；有值 = 这期结束了，
            -- 下一期的预约日要等交易所发布新一期预约表才会出现（见 RunFetchEarningsScheduleAsync）。
            CREATE TABLE IF NOT EXISTS EarningsSchedule (
                code TEXT NOT NULL,             -- 6位股票代码
                report_period TEXT NOT NULL,    -- 报告期，如 2026-06-30
                appoint_date TEXT,              -- 首次预约披露日
                change1 TEXT,                   -- 一次变更后的日期
                change2 TEXT,                   -- 二次变更
                change3 TEXT,                   -- 三次变更
                actual_date TEXT,               -- 实际披露日（空=还没披露）
                fetched_at TEXT,
                PRIMARY KEY (code, report_period)
            );

            -- 预约披露日·东财版（2026-10-27，见 doc/financial-fetch-disclosure-race-design.md）。
            --
            -- ══ 为什么两张表而不是一张表加 source 列 ══
            -- 照 StockIndustry / StockIndustryEm 的先例：两家给的**字段集不一样**，东财这张
            -- 多出 is_publish、trade_market、board_name、quarter 等十来列，塞进上面那张会让
            -- 巨潮的行有一半是 NULL；而且上面那张的主键是 (code, report_period)，要并进来就得
            -- 改主键重建表——16639 行的无谓风险。分开存，合并只发生在**消费端**。
            --
            -- ══ 为什么要它 ══
            -- 巨潮是交易所指定披露网站，"已披露"标记要走正式入库流程，实测**滞后半天以上**：
            -- 2026-10-27 00:39 抓时本期标了 1325 只，14:12 再抓变成 1690 只，当晚披露的
            -- 410 只里有 365 只是白天才补上的。格力(000651)就卡在这里——10-26 晚间已发三季报，
            -- 凌晨那轮还是"未披露"，于是【拉取财务报表】整整晚了一轮。
            --
            -- 判据改成「**任一家标了已披露就算已披露**」，下限就是现状：东财快就赚一天，
            -- 东财慢也不会比只用巨潮更差。
            --
            -- is_publish 是东财独有的直接标记（1=已披露），比"看 actual_date 空不空"更干脆；
            -- 两者都存，消费端以 actual_date 为准、is_publish 作交叉校验。
            CREATE TABLE IF NOT EXISTS EarningsScheduleEm (
                code TEXT NOT NULL,             -- SECURITY_CODE，6位
                report_period TEXT NOT NULL,    -- REPORT_DATE，报告期
                appoint_date TEXT,              -- APPOINT_PUBLISH_DATE，当前有效预约日
                first_appoint_date TEXT,        -- FIRST_APPOINT_DATE，首次预约日
                change1 TEXT,                   -- FIRST_CHANGE_DATE
                change2 TEXT,                   -- SECOND_CHANGE_DATE
                change3 TEXT,                   -- THIRD_CHANGE_DATE
                actual_date TEXT,               -- ACTUAL_PUBLISH_DATE，实际披露日（空=还没披露）
                is_publish INTEGER,             -- IS_PUBLISH，1=已披露（东财独有）
                report_type_name TEXT,          -- "2026年 三季报"
                quarter TEXT,                   -- "2026q3"
                trade_market TEXT,              -- 深交所主板 / 北京证券交易所 …
                security_type TEXT,             -- A股
                board_name TEXT,                -- 所属行业板块名
                new_board_code TEXT,            -- BKxxxx
                residual_days INTEGER,          -- 距预约日还剩几天（东财算好的）
                appoint_change TEXT,            -- 改期说明
                appoint_change_days INTEGER,    -- 改了几天
                info_code TEXT,                 -- 东财公告编号
                eitime TEXT,                    -- 东财建档时间。⚠ 不是回填时间，别拿它判"什么时候标的"
                fetched_at TEXT,
                PRIMARY KEY (code, report_period)
            );

            -- 预约披露日·**两家合并后的那一份**（2026-10-27）。
            --
            -- 上面两张是各家的原始落库（巨潮一张、东财一张，取到的全存）；这一张是它们合出来的
            -- 结论，**消费端只读这一张**——财务抓取、股东抓取、金融监管指标、界面的财报日列，
            -- 谁都不需要知道底下有两个数据源。
            --
            -- 为什么不让每个查询自己 UNION：那样同一套规则要抄好几遍，而且再加一个查询方法
            -- 就会漏掉合并。合并是判据，判据归 Logic（EarningsScheduleMerge），这里只存结果。
            --
            -- 合并规则见 EarningsScheduleMerge 的类注释，三条的方向各不相同：
            --   披露了没有＝并集（闸门要早）、实际披露日＝取较晚（告警起算点要晚）、
            --   预约日＝以巨潮为准（给人看的，要稳）。
            --
            -- 字段跟 EarningsSchedule 完全一致，就是为了让消费端的读取代码一行都不用改。
            -- 每轮【拉取财报预约日】抓完两家后整期重算覆盖；东财那边没有数据时，
            -- 这张表的内容跟巨潮原样一致（＝现状），这是方案"下限不变差"的落点。
            CREATE TABLE IF NOT EXISTS EarningsScheduleMerged (
                code TEXT NOT NULL,
                report_period TEXT NOT NULL,
                appoint_date TEXT,
                change1 TEXT,
                change2 TEXT,
                change3 TEXT,
                actual_date TEXT,
                fetched_at TEXT,
                PRIMARY KEY (code, report_period)
            );

            -- 银行监管指标（2026-08-29）——不良率/拨备覆盖率/核心一级资本充足率/客户集中度等。
            -- 这些**不在三张报表里**，只在财报正文"会计数据和财务指标摘要"那两三页，所以单独
            -- 一张表、单独的抓取路径（下载 PDF + 解析），见 BankRegulatoryFetcher。
            --
            -- 为什么不并进 FinancialReport：① 数据源不同（PDF vs 新浪三表接口），抓取状态和重试
            -- 逻辑要独立，混进 FinancialFetchState 会互相干扰；② 那张表存的是金额（元），这里全是
            -- 比率（%），混存极易出单位 bug，而且比率的"同比"是百分点差不是百分比变化；
            -- ③ 只有 42 家银行有，塞进 5000+ 只股票的表里是噪音。
            --
            -- basis：口径。核心一级资本充足率同时披露"高级法"和"权重法"两个数（招行 2026H1 分别
            -- 是 14.07% 和 11.84%），只有六大行+招行等少数获批高级法。**横向比较必须用权重法**，
            -- 否则行业分位会被算歪。其它指标 basis 为空串（不能用 NULL，它是主键的一部分）。
            CREATE TABLE IF NOT EXISTS BankRegulatoryMetric (
                code TEXT NOT NULL,
                report_date TEXT NOT NULL,
                metric_key TEXT NOT NULL,
                basis TEXT NOT NULL DEFAULT '',  -- '' | 'weighted'(权重法) | 'advanced'(高级法)
                value REAL,
                standard_value TEXT,             -- 监管标准值，报表自带（"≥25" / "≤10"）
                source_page INTEGER,             -- 取自 PDF 第几页，便于人工回查
                fetched_at TEXT,
                PRIMARY KEY (code, report_date, metric_key, basis)
            );

            -- 每份财报 PDF 的解析状态（2026-08-29）。**解析失败必须留痕**：某家银行改了版式、
            -- 或者是没有文本层的扫描件时，如果静默跳过，界面上"无数据"就分不清是【没抓】还是
            -- 【抓失败】——而这跟"这一项本来就取不到"是完全不同的三件事。
            CREATE TABLE IF NOT EXISTS BankReportFetchState (
                code TEXT NOT NULL,
                report_date TEXT NOT NULL,
                status TEXT,                     -- ok | no_pdf | no_text | no_match | error
                metric_count INTEGER,            -- 成功解析出几个指标
                message TEXT,                    -- 失败原因
                pdf_url TEXT,                    -- 来源 URL，PDF 缓存被清理后可重新下载
                pdf_path TEXT,                   -- 本地缓存路径（相对 data/reports）
                fetched_at TEXT,
                PRIMARY KEY (code, report_date)
            );

            -- 配股（2026-09-01新增）——A股第四类除权事件，前三类（现金分红/送股/转增）在 Dividend 表。
            -- 为什么不并进 Dividend：① 主键都是 (code, announce_date)，同一天既有分红方案又有配股方案
            -- 时会撞车；② 字段语义完全不同（配股要的是"配几股 + 每股掏多少钱"，分红是"送几股 + 收多少钱"）。
            -- 数据来源跟分红是**同一次请求**：新浪 vISSUE_ShareBonus 页里 sharebonus_1 是分红、
            -- sharebonus_2 是配股，一次 HTTP 拿两张表。
            -- 用途：day_adj 复权序列。漏掉配股会让除权日凭空多一根阴线——中信证券 2022-01 那次
            -- 10配1.5@14.43 理论跳空 −5.72%，10配3 的量级能到 −15%，且集中在银行/券商。
            CREATE TABLE IF NOT EXISTS RightsIssue (
                code TEXT NOT NULL,             -- 6位股票代码
                announce_date TEXT NOT NULL,    -- 公告日期（方案标识）
                shares_per_10 REAL,             -- 每10股配X股（10配3 = 3.0）
                price REAL,                     -- 配股价格（元/股）
                ex_date TEXT,                   -- 除权日（可空=未实施）。⚠ 缴款期常停牌，此日是复牌日，
                                                --   不等于"登记日+1"，见 RightsIssueRow.ExDate 注释
                record_date TEXT,               -- 股权登记日（可空）
                fetched_at TEXT,
                PRIMARY KEY (code, announce_date)
            );

            -- 全库体检确认过"数据源确实没有"的日线（2026-09-02）。
            --
            -- 为什么需要它：按股票体检时，停牌那几天在数据上跟"漏抓"长得一模一样——都是交易日历里有、
            -- 这只票没有。区分不了就只能每次体检都报一遍、每次都去抓一遍，永远收敛不了。
            -- 所以：体检报出来的缺口先去**抓一次**，连着两轮都拿不到才写进这张表，往后体检跳过它。
            -- 这是"抓过、确认拿不到"的结论，不是体检直接下的判断。
            --
            -- granularity 要记：前复权/后复权/不复权三条线各自独立，某只票可能只在其中一条缺。
            -- tries/confirmed_at 留着是为了有回头路——数据源当时抽风、后来补上了的话，
            -- 【全库数据体检】的「彻底体检」模式会忽略这张表重查一遍。
            CREATE TABLE IF NOT EXISTS MissingBarConfirmed (
                code TEXT NOT NULL,
                granularity TEXT NOT NULL,
                period_start TEXT NOT NULL,
                tries INTEGER NOT NULL DEFAULT 0,   -- 确认之前抓过几轮
                confirmed_at TEXT,                  -- 什么时候确认的
                PRIMARY KEY (code, granularity, period_start)
            );

            -- 交易日历（2026-09-08）——全库公共设施，凡"按交易日取数"的地方都读它。
            --
            -- ════ 为什么要落一张表 ════
            -- 在此之前判交易日有两种土办法，都不好：逐日回补只跳周末（于是每个节假日每轮都白发
            -- 一次请求，龙虎榜从 2002 年补一轮就是几百个），或者临时从 Bar 表 DISTINCT 归纳
            -- （23GB 库走索引也要扫全部索引条目，几十秒，每个任务起手扫一遍纯浪费）。
            --
            -- ════ 两个来源，按年份分工（source 列记的就是这个）════
            --   · 2005-01 起  = 'szse'：深交所官网 monthList 接口，官方权威，一个月一个请求。
            --                   实测覆盖到 2026-12（下一年的日历交易所年底才发布）。
            --   · 2004-12 及以前 = 'local'：深交所接口对 2004-12 及更早一律返回空（逐月二分确认过），
            --                   所以这段从**本地全市场K线**归纳：某天只要有任何一只票有K线就是交易日。
            --                   这段是死历史、永不再变，建一次就固定了。
            --
            -- ⚠ 归纳法的前提是本地K线自己不缺——2026-09-06 踩过：拿上证指数当日历，而它本地只有
            --   2016 年起，结果 2,360 只最该补历史的老股被判成"缺口里没有交易日"静默跳过。
            --   所以用**全市场并集**，且读的时候必须先问 TradingCalendar.CoversFrom：日历覆盖不到的
            --   区间，"查不到交易日"的真实含义是"日历不知道"，不是"确实没有交易日"。
            CREATE TABLE IF NOT EXISTS TradingDay (
                day    TEXT PRIMARY KEY,   -- yyyy-MM-dd，只存交易日（非交易日不入库）
                source TEXT                -- 'szse' 深交所官方 / 'local' 本地K线归纳
            );

            -- 「抓过、确认这个源这天就是没有」的名单（2026-09-08）。
            --
            -- 跟 MissingBarConfirmed 是同一个思路，只是那张按"票×粒度×日"记、这张按"数据集×日"记：
            -- 龙虎榜/融资余额是**整天一次性返回**的，没有"某只票缺"这回事，只有"这一整天空"。
            --
            -- 为什么需要它：日历挡掉的是节假日，可还剩一类——是交易日、但这个源上确实没有
            -- （新浪龙虎榜早年那几年）。不记下来的话每轮回补都要把它们重试一遍。
            --
            -- 什么情况才写（判据在 FetchOrchestrator 那边，这里记着免得日后误改）：
            --   · 必须是**正常返回**的空。抛异常（网络挂了/限流/空响应）一律不记——
            --     一次抽风换来永久漏一天，是这套机制唯一的致命失败模式。
            --   · 必须**骨架校验通过**：返回的页面得有那张表的结构，光是"0 行"可能是空壳反爬页。
            --   · 必须是 3 天以前的日子。近几天的空可能只是还没发布（两所融资余额 T+1、
            --     龙虎榜当晚才出），那种不记、下轮照抓。
            -- 满足这三条就**一次定案**，不像K线那样要两轮：同一个源抓第二次并不会带来新信息，
            -- 真正要防的空壳页已经由骨架校验挡住了。
            --
            -- 回头路：【全库数据体检】勾「彻底体检」按 dataset 清空、全部重查。
            CREATE TABLE IF NOT EXISTS DailyFetchNoData (
                dataset      TEXT NOT NULL,   -- 'Lhb' / 'MarginDetail'，将来别的日频表直接加
                day          TEXT NOT NULL,   -- 交易日 yyyy-MM-dd
                confirmed_at TEXT,
                PRIMARY KEY (dataset, day)
            );

            -- 沪深交易所官方每日 ETF 份额（2026-09-23，见 doc/etf-turnover-recalc-design.md；同日加了深市）。
            --
            -- 【ETF换手率校正】的裁判：腾讯的 ETF 换手率口径不统一（有时 ÷前一交易日份额、有时 ÷当天份额），
            -- 2022 年年中以前干脆全是 0。拿这张表统一按「成交量 ÷ 前一交易日份额」重算。
            -- 顺带也是 ETF 规模和每日申赎（份额差）的原始数据。
            --
            -- code 是 6 位裸码；Bar 里同一只 ETF 存成 market || code（sh510150 / sz159915）。
            -- 上交所 2012-01-04 起、深交所 2016-09-26 起才有数据；空的日子记在
            -- DailyFetchNoData(dataset='EtfShare' / 'EtfShareSz')。
            -- 主键不含 market：两市 ETF 代码段不重叠（沪 5 开头、深 1 开头）。
            CREATE TABLE IF NOT EXISTS EtfShare (
                market     TEXT NOT NULL DEFAULT 'sh',   -- 'sh' / 'sz'
                code       TEXT NOT NULL,
                trade_date TEXT NOT NULL,   -- yyyy-MM-dd，上交所的 STAT_DATE
                shares     REAL NOT NULL,   -- 总份额（份）。2026-10-20 前列名 shares_wan、存万份，已迁移改名
                fetched_at TEXT,
                PRIMARY KEY (code, trade_date)
            );

            -- 自选/主动仓/底仓那些票的全部公告（2026-12-28，巨潮，见 doc/premarket-plan-design.md）。
            -- ⚠ 只有**关注的票**，不是全市场。正文只存减持计划和股东会通知的，在 AnnouncementText。
            -- first_seen 只在第一次入库时写，重抓不更新——"是不是新公告"看它，不看 publish_time
            -- （巨潮常把晚上发的记成第二天零点）。
            CREATE TABLE IF NOT EXISTS Announcement (
                announcement_id TEXT NOT NULL,
                code            TEXT NOT NULL,
                name            TEXT,
                publish_time    TEXT NOT NULL,   -- yyyy-MM-dd HH:mm:ss，北京时间；一般只精确到天
                title           TEXT NOT NULL,
                url             TEXT,
                org_id          TEXT,
                adjunct_type    TEXT,
                adjunct_size_kb REAL,
                type_codes      TEXT,            -- 巨潮公告分类代码，|| 分隔，原样
                column_codes    TEXT,
                page_column     TEXT,
                first_seen      TEXT NOT NULL,
                is_backfill     INTEGER NOT NULL DEFAULT 0,  -- 1＝票第一次进名单时回补的，判新旧改看公告日期
                fetched_at      TEXT,
                PRIMARY KEY (announcement_id, code)
            );
            CREATE INDEX IF NOT EXISTS ix_announcement_code ON Announcement(code, publish_time);

            -- 每只票的公告抓到哪了。没有新公告的票在上面那张表里一行都不会多，
            -- 不单独记的话"没消息"和"没抓到"长得一样。
            CREATE TABLE IF NOT EXISTS AnnouncementFetchState (
                code         TEXT PRIMARY KEY,
                covered_from TEXT NOT NULL,      -- 从哪天起是抓全的
                last_ok_at   TEXT NOT NULL,      -- 最近一次抓成功的时刻
                reduction_from TEXT              -- 减持类公告从哪天起是抓全的；空＝还没补过那 150 天
            );

            -- 减持计划、股东会通知的原文文字（2026-12-28，同上 §11）。存着是为了规则改了能在本地重抠，不用重新下载。
            CREATE TABLE IF NOT EXISTS AnnouncementText (
                announcement_id TEXT NOT NULL,
                code            TEXT NOT NULL,
                kind            TEXT NOT NULL,   -- ReductionPlan / ShareholderMeeting
                content         TEXT NOT NULL,   -- 空串＝原文取不到文字（扫描件、链接失效），不再重试
                extract_ver     INTEGER NOT NULL,-- 用第几版规则抠的，见 AnnouncementDateExtractor.Version
                fetched_at      TEXT NOT NULL,
                PRIMARY KEY (announcement_id, code)
            );

            -- 从原文抠出来的日期。AnnouncementText 有、这里没有＝没读出来，页面要明说。
            CREATE TABLE IF NOT EXISTS AnnouncementEvent (
                announcement_id TEXT NOT NULL,
                code            TEXT NOT NULL,
                seq             INTEGER NOT NULL,
                start_date      TEXT NOT NULL,   -- 减持窗口第一天 / 开会日
                end_date        TEXT NOT NULL,   -- 减持窗口最后一天 / 开会日
                record_date     TEXT,            -- 股东会的股权登记日
                max_pct         REAL,            -- 减持：最大一笔占总股本 %；NULL＝没读出来，不是 0
                is_estimated    INTEGER NOT NULL,-- 1＝公告没写明起止日，按交易日历推的
                PRIMARY KEY (announcement_id, code, seq)
            );

            -- 外盘行情（2026-12-28，腾讯，见 doc/premarket-plan-design.md）。标的清单在 OverseasMarketCatalog。
            CREATE TABLE IF NOT EXISTS OverseasQuote (
                symbol     TEXT NOT NULL,        -- 腾讯代码：us.IXIC / usNVDA / hkHSI
                trade_date TEXT NOT NULL,        -- **当地**交易日
                name       TEXT,
                close      REAL, prev_close REAL,
                change_pct REAL,                 -- %
                open REAL, high REAL, low REAL,
                quote_time TEXT,                 -- 行情时刻，当地时间
                is_final   INTEGER,              -- 0＝抓的时候那边还没收盘
                fetched_at TEXT,
                PRIMARY KEY (symbol, trade_date)
            );

            -- 快讯和政策文件（2026-12-28，见 doc/premarket-plan-design.md §12）。取到的全存，筛选只在交给 AI 前做。
            CREATE TABLE IF NOT EXISTS NewsFlash (
                id            TEXT PRIMARY KEY,  -- em:快讯编号 / gov:网址
                source        TEXT NOT NULL,     -- em / gov
                publish_time  TEXT NOT NULL,     -- gov 只有日期，时间是 00:00:00
                title         TEXT NOT NULL,
                summary       TEXT NOT NULL,
                url           TEXT,
                stock_list    TEXT,              -- 东财关联代码，逗号分隔：0.300990 个股 / 90.BK0481 板块
                title_color   INTEGER,           -- 东财标色，0＝普通
                real_sort     TEXT,
                share_count   INTEGER, comment_count INTEGER,
                images        TEXT,
                first_seen    TEXT NOT NULL      -- 第一次入库的时刻
            );
            CREATE INDEX IF NOT EXISTS ix_NewsFlash_time ON NewsFlash(publish_time);

            -- 国际政策摘要：每调一次 AI 一行，失败的也记（同上 §12）。
            CREATE TABLE IF NOT EXISTS NewsDigest (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                run_at        TEXT NOT NULL,
                window_from   TEXT NOT NULL,     -- 从哪个交易日收盘算起
                seen_to       TEXT NOT NULL,     -- 读到哪一批快讯为止（对 NewsFlash.first_seen）
                error         TEXT,              -- 空＝成功
                consumed      INTEGER NOT NULL,  -- 1＝（可能）用掉了 AI 额度
                ai TEXT, model TEXT,
                input_count   INTEGER, input_tokens INTEGER, output_tokens INTEGER,
                cost_usd      REAL               -- 对方报的折算费用；订阅用户不按它付钱
            );
            CREATE TABLE IF NOT EXISTS NewsDigestItem (
                digest_id INTEGER NOT NULL, seq INTEGER NOT NULL,
                nature    TEXT NOT NULL,         -- Happened / Official / Opinion / Report
                fact      TEXT NOT NULL,
                boards    TEXT,                  -- 相关板块名称，逗号分隔
                is_title  INTEGER NOT NULL,      -- 1＝AI 写的数字对不上，改用了原标题
                PRIMARY KEY (digest_id, seq)
            );
            CREATE TABLE IF NOT EXISTS NewsDigestSource (
                digest_id INTEGER NOT NULL, seq INTEGER NOT NULL, ord INTEGER NOT NULL,
                flash_id  TEXT NOT NULL,
                PRIMARY KEY (digest_id, seq, ord)
            );

            -- 沪深交易所官网的停复牌记录（2026-09-30，见 doc/suspension-design.md）。
            -- **取到的全存**（用户定）：股票、ETF、债券、可转债、LOF、B 股每一行都留，接口的每一列都有对应字段
            -- （上交所股票 9 列、基金 13 列、深交所 6 列）。
            --
            -- 用途：解释"那天为什么没有日K"——当日完整性体检、全库体检遇到全天停牌的日子不再记成待办。
            -- **按接口原样的语义存**，不预先展开成按天：深交所长期停牌分「停牌」「取消停牌」两条记，
            -- 常隔好几个月，要拿到这只票的全部记录才配得上对（判据在 Logic 的 SuspensionRule）。
            --
            -- event_key 见 SuspensionRow.Key：**不含结束日**——上交所还在停牌的记录复牌后才补上结束日，
            -- 键要不变才能覆盖掉那条"没有结束日"的旧行，否则这只票会永远被判成还在停牌。
            -- code 是 6 位裸码；Bar 里 ETF 存成 market || code、个股是裸码。
            CREATE TABLE IF NOT EXISTS Suspension (
                source     TEXT NOT NULL,   -- sse_stock / sse_fund / szse
                market     TEXT NOT NULL,   -- sh / sz
                code       TEXT NOT NULL,
                event_key  TEXT NOT NULL,
                name       TEXT,
                start_day  TEXT,            -- yyyy-MM-dd；深交所「取消停牌」可能没有
                start_time TEXT,            -- 深交所：open / HH:mm:ss；上交所恒空
                end_day    TEXT,            -- 上交所：最后一个停牌日（含）；深交所：复牌日（那天有交易）
                end_time   TEXT,
                kind       TEXT,            -- 上交所 LXTP/LSTP；深交所「停牌期限」原文
                stop_time  TEXT,            -- 上交所 WH（全天）/ 915 / 13 …；深交所恒空
                reason     TEXT,
                end_reason   TEXT,          -- 复牌原因（上交所 endStopReason；深交所没有）
                control_type TEXT,          -- 上交所股票查询的品种：TR 股票 / GB 债券 / CB 可转债
                end_kind     TEXT,          -- 上交所基金 endStopType
                start_type   TEXT,          -- 上交所基金 startType
                end_type     TEXT,          -- 上交所基金 endType
                date_source  TEXT,          -- 上交所基金 dateSource
                full_name    TEXT,          -- 上交所基金 expandAbbr（扩位简称）
                fetched_at TEXT,
                PRIMARY KEY (source, market, code, event_key)
            );
            CREATE INDEX IF NOT EXISTS ix_suspension_code ON Suspension(code);

            -- 停复牌每一路接口问过哪些月份（回补中断后接着问；最近两个月每轮重问，见 SuspensionFetchPlan）。
            CREATE TABLE IF NOT EXISTS SuspensionFetchMonth (
                source     TEXT NOT NULL,
                month      TEXT NOT NULL,   -- yyyy-MM-01
                rows       INTEGER,
                fetched_at TEXT,
                PRIMARY KEY (source, month)
            );

            -- 业绩预告（2026-09-03，东财 RPT_PUBLIC_OP_NEWPREDICT）。本地此前完全没有这份数据。
            --
            -- 值钱在三点：① 比正式财报早一个月以上（Q3预告10月中 vs 财报10月底；年报预告1月底 vs 年报4月）；
            -- ② 强制披露规则正好对准剧变——净利变动超50%、扭亏、首亏都必须预告，"业绩剧变的公司"全在这张表里；
            -- ③ change_reason 是公司自述的变动原因，能从中提"涨价/供不应求/产能满负荷"这类词，
            --    是法定披露文件里公司自己写的，比研报转述硬。
            --
            -- 主键带 notice_date：同一报告期公司会修正预告，每次修正都是一行，要都留着（能看出修正方向）。
            -- is_latest 标记该报告期的最新一次。
            CREATE TABLE IF NOT EXISTS EarningsForecast (
                code TEXT NOT NULL,
                name TEXT,
                report_date TEXT NOT NULL,          -- 报告期 yyyy-MM-dd
                notice_date TEXT NOT NULL,          -- 公告日，增量按它切片
                predict_finance_code TEXT NOT NULL, -- 004=归母净利润
                predict_finance TEXT,
                amount_lower REAL,                  -- 预测区间（元）
                amount_upper REAL,
                amplitude_lower REAL,               -- 同比增幅区间（%）
                amplitude_upper REAL,
                predict_type TEXT,                  -- 预增/预减/扭亏/首亏/续亏…
                content TEXT,
                change_reason TEXT,                 -- 公司自述的变动原因
                preyear_same_period REAL,
                is_latest INTEGER,
                fetched_at TEXT,
                PRIMARY KEY (code, report_date, notice_date, predict_finance_code)
            );

            -- 业绩快报（2026-09-03，东财 RPT_FCI_PERFORMANCEE）。介于预告和正式财报之间：
            -- 比预告详细（确切数字而非区间，带营收/ROE/每股净资产），比财报早。非强制披露，覆盖面不如预告。
            CREATE TABLE IF NOT EXISTS EarningsExpress (
                code TEXT NOT NULL,
                name TEXT,
                report_date TEXT NOT NULL,
                notice_date TEXT,
                update_date TEXT,                   -- 增量按它切片（快报会修正，notice_date 有时为空）
                eps REAL,
                revenue REAL,
                revenue_yoy REAL,                   -- %
                np_parent REAL,
                np_yoy REAL,                        -- %
                bvps REAL,
                roe REAL,                           -- 加权平均ROE %
                revenue_qoq REAL,
                np_qoq REAL,
                fetched_at TEXT,
                PRIMARY KEY (code, report_date)
            );

            -- 龙虎榜营业部席位明细（2026-09-03，东财 RPT_BILLBOARD_DAILYDETAILSBUY/SELL）。
            --
            -- 跟现有的 Lhb 表是**不同粒度**，不是替换：Lhb（新浪）只有"某天某股上榜了、原因、成交额"，
            -- 没有买卖前五营业部名单——而龙虎榜的全部价值恰恰在于看**是谁在买**（机构专用席位/知名游资/
            -- 深股通）。17 万行数据缺了这块等于只留了个壳。
            --
            -- seat_code 是营业部代码，有它才能跨时间追踪同一席位、自建游资库、算某个席位的历史胜率。
            --
            -- 主键为什么长成这样（trade_date, code, is_buy, explanation, seq）：
            --   · explanation —— 同一股同一天可能因多个原因分别上榜（"振幅30%"和"换手率20%"各一张榜）；
            --   · seq —— 机构席位是**匿名**的，seat_code 一律 "0"、名称一律"机构专用"，但同一张榜里
            --     可能有 2~3 个不同机构；"深股通投资者/机构投资者/自然人/中小投资者"这类类别统计也
            --     共用同一个营业部代码。不带 seq 的话这些行互相覆盖——实测一天 415 行会丢 31 行(7.5%)，
            --     全量 264 万行就是丢十几万。
            --
            -- ⚠ seq 是**位次**、不是稳定标识（2026-09-17）：它按净额降序在落库时自赋，取值取决于
            --    "这一组里有几行"。所以**幂等不能靠主键 UPSERT**——只要某次抓取多收了一行，整组编号
            --    就多一位，上次落库的高位 seq 行没人覆盖得掉，永久留在库里。全表曾因此堆出 3579 行
            --    副本（同时缺着一样多的真行，都是按月切片深分页 + 非唯一排序键的跨页错位造成的）。
            --    现在落库走 ILhbSeatRepository.ReplaceForDay（**整日替换**），原来的 Upsert 已删除。
            --    见 doc/lhb-seat-task-design.md。
            CREATE TABLE IF NOT EXISTS LhbSeat (
                trade_date TEXT NOT NULL,
                code TEXT NOT NULL,
                name TEXT,
                is_buy INTEGER NOT NULL,        -- 1=买方榜 0=卖方榜
                seat_code TEXT NOT NULL,        -- 营业部代码
                seat_name TEXT,
                buy REAL, sell REAL, net REAL,  -- 该席位当日买入/卖出/净额（元）
                explanation TEXT NOT NULL,      -- 上榜原因，进主键（同股同日可能多张榜）
                rise_prob_3day REAL,            -- 该营业部近期上榜后3日上涨概率（%），东财算好的
                times_3day INTEGER,
                trade_id TEXT,
                seq INTEGER NOT NULL,           -- 同一张榜里按净额降序的位次，进主键
                close_price REAL,
                change_rate REAL,
                fetched_at TEXT,
                buy_ratio REAL,                 -- 该席位买入额占当日总成交额比例(%)。2026-10-20 前存小数，已迁移
                sell_ratio REAL,
                change_type TEXT,               -- 上榜类型代码，比中文 explanation 稳定，分类统计用它
                PRIMARY KEY (trade_date, code, is_buy, explanation, seq)
            );

            -- 分档资金流（2026-09-03，东财 push2his）。
            --
            -- 跟 NetInflow 是**同一件事的不同精度**、不是新东西：那张表 1077 万行但每行只有一个
            -- main_net_inflow（主力净额合计）；这张把它拆成超大单/大单/中单/小单各自的净额+净占比。
            -- 判断资金性质要看结构不看合计——同样"主力净流入1亿"，超大单进、小单出（机构建仓）
            -- 跟大单进、超大单出（游资接力）含义完全相反，合计数把这个信息抹平了。
            --
            -- ⚠ 接口只给最近约 120 个交易日（lmt=0 也突破不了），历史深度只能靠定期抓取滚动累积。
            CREATE TABLE IF NOT EXISTS NetInflowDetail (
                code TEXT NOT NULL,
                trade_date TEXT NOT NULL,
                main_net REAL, super_net REAL, big_net REAL, mid_net REAL, small_net REAL,
                main_ratio REAL, super_ratio REAL, big_ratio REAL, mid_ratio REAL, small_ratio REAL,
                close_price REAL,
                change_rate REAL,
                fetched_at TEXT,
                PRIMARY KEY (code, trade_date)
            );

            -- 全市场快照「这天的第几页抓到了」（2026-09-21）。
            --
            -- 为什么需要单独记页：快照那条通道（push2delay 的 clist）是**按页**取的，一页 100 只，
            -- 全市场约 60 页；而上面那张表存的是**股票行**，从行反推不出"第 37 页抓过没有"——
            -- 停牌股整行不写库，页边界因此对不齐。
            --
            -- 为什么非要跨轮记住不可：东财的配额实测**一轮只放过约 16 页**，之后整条出口被切。
            -- 原来的做法是"一批＝一整天，任一页失败就整轮不落库"，在这个配额下的结果是
            -- 每轮抓 16 页、每轮全扔掉，**永远攒不满**（2026-09-21 晚上就是这么卡住的）。
            -- 记下已抓的页，下一轮只补缺的，四五轮就能补齐。
            --
            -- 这张表只是**抓取进度**，不是数据本身：删掉它顶多让下一轮重抓几页
            -- （NetInflowDetail 按主键 upsert，重抓不产生脏数据）。
            CREATE TABLE IF NOT EXISTS MoneyFlowSnapshotPage (
                trade_date TEXT NOT NULL,
                page_no INTEGER NOT NULL,
                rows_got INTEGER,               -- 这一页拿到几行（不含停牌），对账用
                fetched_at TEXT,
                PRIMARY KEY (trade_date, page_no)
            );

            -- ─── 市场事件四表（2026-09-03，东财 datacenter）。本地此前全都没有 ───
            --
            -- 主键都带了"同一天可能有多条"的区分列。这是从龙虎榜席位表那次事故来的教训：
            -- 主键少一列，重复行会静默互相覆盖，一天 415 行丢 31 行都不会报错。所以这几张表的
            -- 写入路径都带**批内主键去重自检**（见 SqliteMarketEventRepository.Upsert*），
            -- 一批数据里出现主键重复会直接告警，而不是等到分析结果不对了才去查。

            -- 大宗交易。值钱的是买卖双方营业部和折溢价率：大幅折价通常是股东减持套现，
            -- 溢价接盘可能是产业资本。跟龙虎榜席位是互补的两块筹码信息。
            CREATE TABLE IF NOT EXISTS BlockTrade (
                trade_date TEXT NOT NULL,
                code TEXT NOT NULL,
                daily_rank INTEGER NOT NULL,    -- 当日第几笔，同股同日可多笔
                name TEXT,
                deal_price REAL, deal_volume REAL, deal_amount REAL,
                premium_ratio REAL,             -- 折溢价率(%)，负=折价，基准=当日收盘。2026-10-20 前存的是小数，已迁移
                close_price REAL, change_rate REAL, turnover_rate REAL,
                buyer_name TEXT, seller_name TEXT,
                fetched_at TEXT,
                PRIMARY KEY (trade_date, code, daily_rank)
            );

            -- 机构调研。一条记录=一家机构参与一次调研，所以主键要带**参与机构名**。
            -- ⚠ org_name 存的是接口的 RECEIVE_OBJECT（参与调研的机构），**不是** ORG_NAME
            --   ——后者是被调研的上市公司全名、同一次调研每行都一样，拿它做主键实测 95% 撞车。
            -- 用途是看资金关注度迁移（突然被几十家机构集中调研常早于股价异动），属软信号。
            CREATE TABLE IF NOT EXISTS OrgSurvey (
                code TEXT NOT NULL,
                notice_date TEXT NOT NULL,
                org_name TEXT NOT NULL,
                receive_start_date TEXT NOT NULL,   -- 同一机构可能在不同日期各调研一次
                survey_no INTEGER NOT NULL,     -- 接口 NUM：同机构同日参与同一公司的多次调研靠它区分
                name TEXT,
                receive_end_date TEXT,
                object_code TEXT,               -- 参与机构代码，可能为空所以不进主键
                org_type TEXT,
                receive_way TEXT,
                receive_place TEXT,
                investigators TEXT,             -- 机构侧参与人员
                receptionist TEXT,              -- 公司接待人员
                org_total INTEGER,              -- 接口 SUM：本次调研的机构总家数
                fetched_at TEXT,
                PRIMARY KEY (code, notice_date, org_name, receive_start_date, survey_no)
            );

            -- 限售解禁。⚠ **含未来的解禁计划**（实测样例里有 2035 年的），所以它是"日程表"
            -- 而不是"历史事件表"——不能按"抓到今天为止"做增量，每次全量重取（3 万行、63 页）。
            CREATE TABLE IF NOT EXISTS ShareLift (
                code TEXT NOT NULL,
                free_date TEXT NOT NULL,        -- 解禁日，可能在未来
                share_type TEXT NOT NULL,       -- 首发原股东限售股份/定向增发机构配售股份…同日可多类
                name TEXT,
                lift_shares REAL,               -- 解禁股数(股；2026-10-20 前存万股，已迁移)
                lift_market_cap REAL,           -- 解禁市值(元；之前万元)
                free_ratio REAL,                -- 占流通股比例(%；之前存小数)
                total_ratio REAL,               -- 占总股本比例(%；之前存小数)
                holder_count INTEGER,
                fetched_at TEXT,
                PRIMARY KEY (code, free_date, share_type)
            );

            -- 股东增减持。跟 TopShareholder（季度快照）互补：那张说"季末谁持有多少"，
            -- 这张说"期间谁在买卖、多少、什么价"。重要股东增减持是明确的内部人信号。
            CREATE TABLE IF NOT EXISTS HolderChange (
                code TEXT NOT NULL,
                notice_date TEXT NOT NULL,
                holder_name TEXT NOT NULL,
                end_date TEXT NOT NULL,         -- 变动区间截止日，同一股东可多次公告
                name TEXT,
                direction TEXT,                 -- 增持/减持
                change_shares REAL,             -- 变动股数(股，带符号；2026-10-20 前存万股，已迁移)
                change_ratio REAL,
                after_shares REAL, after_ratio REAL,   -- 变动后持股数(股；之前万股)、持股比例(%)
                start_date TEXT,
                average_price REAL,
                fetched_at TEXT,
                PRIMARY KEY (code, notice_date, holder_name, end_date)
            );

            -- 个股的东财行业归属（2026-09-03）。**三级行业分类**，用来补证监会那套的不足。
            --
            -- 为什么需要：现有 StockIndustry 是证监会分类，33 门类 + 84 大类，但实测
            -- **1867 只（32.5%）大类为空只能退回门类**，而"制造业"一个门类就装了 3596 只（占 62%）。
            -- 拿它做行业中性化等于没中性化——FactorLab 的中性 IC 一直不准，根子就在这。
            -- 东财是三级分类（一级31/二级128/三级337），最大的三级行业也才 627 只。
            --
            -- 数据源是 datacenter 的 RPT_F10_CORETHEME_BOARDTYPE（**不走 push2**，那个要人工过验证）。
            -- 行业归属是"个股属性"场景，正是这张报表的用途；成分股场景才必须用 push2 的官方名单
            -- （见 EastMoneyBoardFetcher 类注释里那个漏股实测）。
            --
            -- 一只股票会有多行（三级各一行），board_level 区分。查最细行业取 MAX(board_level)。
            CREATE TABLE IF NOT EXISTS StockIndustryEm (
                code TEXT NOT NULL,
                board_code TEXT NOT NULL,       -- BKxxxx
                board_name TEXT,
                board_level INTEGER,            -- 1/2/3，越大越细
                fetched_at TEXT,
                PRIMARY KEY (code, board_code)
            );

            -- 个股的东财概念/题材归属（2026-09-03）。跟 BoardMember 是**不同用途**：
            -- 那张是"板块→成分股"的官方名单（判断板块景气度用），这张是"个股→题材"并且带
            -- **入选理由**——公司为什么被归到这个题材（取自互动易回复、公告原文等）。
            --
            -- reason 和 is_precise 合起来能分辨**实质业务 vs 蹭概念**：一个板块里如果一半成分股的
            -- 入选理由是"公司互动易回复称关注该领域"，那这个板块的成分质量就说明了问题。
            -- 这是判断真假风口时唯一能自动化的"含金量"判据。
            CREATE TABLE IF NOT EXISTS StockThemeEm (
                code TEXT NOT NULL,
                board_code TEXT NOT NULL,
                board_name TEXT,
                is_precise INTEGER,             -- 1=精确匹配 0=非精确（边缘关联）
                board_rank INTEGER,             -- 该股在此题材中的排位
                reason TEXT,                    -- 入选理由原文，可空
                fetched_at TEXT,
                PRIMARY KEY (code, board_code)
            );

            -- 反查热点列索引（2026-07-16）：这两条反查用的不是主键最左前缀，无索引会全表扫。
            CREATE INDEX IF NOT EXISTS ix_indexcons_stock ON IndexCons(stock_code);
            CREATE INDEX IF NOT EXISTS ix_etfindexmap_index ON EtfIndexMap(index_code);
            -- 按报告期/公告日横切（"这一期谁预告了""最近一周谁发了预告"）不是主键最左前缀，要单独建。
            CREATE INDEX IF NOT EXISTS ix_forecast_report ON EarningsForecast(report_date);
            CREATE INDEX IF NOT EXISTS ix_forecast_notice ON EarningsForecast(notice_date);
            CREATE INDEX IF NOT EXISTS ix_express_report ON EarningsExpress(report_date);
            -- 按营业部反查（"这个游资最近买了什么""这个席位的历史胜率"）是这张表的主要用法之一，
            -- 但 seat_code 不是主键最左前缀，没索引会扫 264 万行。
            CREATE INDEX IF NOT EXISTS ix_lhbseat_seat ON LhbSeat(seat_code, trade_date);
            CREATE INDEX IF NOT EXISTS ix_lhbseat_code ON LhbSeat(code, trade_date);
            -- 按日横切（"这一天全市场谁被超大单买了"）不是主键最左前缀。
            CREATE INDEX IF NOT EXISTS ix_flowdetail_date ON NetInflowDetail(trade_date);
            -- 按股东名称反查"他还持有哪些票"（其他数据窗口点股东名，2026-11-16）。不是主键最左前缀，
            -- 没索引要扫 545 万行（热缓存约 1 秒，冷启动更慢）。首次建约几秒。
            CREATE INDEX IF NOT EXISTS ix_topshareholder_holder ON TopShareholder(holder_name, kind);
            -- 市场事件四表：按股票反查是主要用法，但除 ShareLift/HolderChange 外 code 都不是主键最左前缀。
            CREATE INDEX IF NOT EXISTS ix_blocktrade_code ON BlockTrade(code, trade_date);
            CREATE INDEX IF NOT EXISTS ix_orgsurvey_notice ON OrgSurvey(notice_date);
            CREATE INDEX IF NOT EXISTS ix_sharelift_date ON ShareLift(free_date);
            CREATE INDEX IF NOT EXISTS ix_holderchange_notice ON HolderChange(notice_date);
            -- 按行业/题材反查成分（"这个三级行业里有哪些股"）不是主键最左前缀。
            CREATE INDEX IF NOT EXISTS ix_industryem_board ON StockIndustryEm(board_code);
            CREATE INDEX IF NOT EXISTS ix_themeem_board ON StockThemeEm(board_code);

            -- ══ 行业景气指标（2026-09-07）══
            -- 传统行业（周期股）分析那一路的输入，跟风口分析分开：风口看叙事能不能兑现成
            -- 别人的报表，周期股看价格和库存本身。日/周频，比季报早一个季度。
            -- 来源：东财 F10 的 RPTA_DATA_IF_* 三张报表，走 datacenter，不碰 push2。
            -- 实测 116 个指标 / 658 只股票 / 1190 条映射，历史只到 2024-04。

            CREATE TABLE IF NOT EXISTS IndustryIndicator (
                indicator_id TEXT PRIMARY KEY,   -- EMI00139010
                name         TEXT,               -- 全国猪粮比价
                orig_name    TEXT,               -- 全国大中城市:猪粮比价（带统计范围，排查靠它）
                unit         TEXT,               -- 元/公斤；比值类指标为空
                frequency    TEXT,               -- 日45 / 月55 / 周14 / 旬1 / 半年1
                granularity  TEXT,               -- 001个股 / 002行业（东财标注不全准，原样存）
                chart_type   TEXT,               -- 折线图72 / 柱状图44 —— 决定拉历史走哪个接口
                source       TEXT,               -- 商务部、上市公司公告…
                fetched_at   TEXT
            );

            -- 指标序列。**故意不带股票代码**：同一指标在不同股票下的值完全一样
            -- （实测玻璃期货 4 只股票同日同为 1431，7 个多股共享指标 569 个日期 0 冲突）。
            -- 带上就是把 116 份序列存成 1190 份重复。东财返回的 CLOSE_PRICE 也丢掉——
            -- 我们自己有日K，多留一份只会多一个跟本地对不上的口径。
            CREATE TABLE IF NOT EXISTS IndustryIndicatorValue (
                indicator_id TEXT NOT NULL,
                trade_date   TEXT NOT NULL,      -- 值所属日期，不是写入日
                value        REAL,
                yoy_pct      REAL,               -- 同比%，只有柱状图那 44 个给，其余 NULL
                PRIMARY KEY (indicator_id, trade_date)
            );

            -- 股票 ↔ 指标。反过来用才是重点：板块 → 成分股关联最多的指标。
            CREATE TABLE IF NOT EXISTS StockIndustryIndicator (
                code            TEXT NOT NULL,   -- 我们的 6 位码
                indicator_id    TEXT NOT NULL,
                indicator_order INTEGER,         -- 东财给的展示序＝相关性排序，可直接当权重
                fetched_at      TEXT,
                PRIMARY KEY (code, indicator_id)
            );
            CREATE INDEX IF NOT EXISTS ix_stockindicator_ind ON StockIndustryIndicator(indicator_id);

            -- ══ 我们自己认定的「这票该看这指标」（2026-09-11）══
            -- 见 doc/watch-item-design.md。**跟上面那张 StockIndustryIndicator 是两张表，
            -- 不是一张表加个标记** —— 分开的理由是「所有权」，不是数据质量：
            --   · 上面那张只有一个主人（东财目录），所以 ReplaceLinks 是 DELETE FROM 全表替换；
            --   · 这张有两个主人（规则 origin='rule'、人 origin='manual'），
            --     所以 ReplaceRuleLinks 只删 origin='rule' 那一半。
            -- 往东财那张表里补映射，下一轮【行业景气指标】跑完就被静默清空，而界面上只表现为
            -- 「这只票恰好没有指标」，排查时根本想不到是这儿 —— 这张表就是为了绕开那个坑。
            --
            -- 为什么需要它：东财的自动映射只给**上游资源股**挂原材料价格。实测锂电池板块
            -- (BK1303) 33 只成分股里只有 1 只有映射，碳酸锂指数 EMI00662659 只挂给 6 只上游锂矿，
            -- 宁德时代一个指标都没挂 —— 而锂价正是它的核心成本变量。
            -- 「中游对上游价格的敏感度」是判断，自动映射给不出来。
            CREATE TABLE IF NOT EXISTS StockWatchIndicator (
                code         TEXT NOT NULL,   -- 6 位码
                indicator_id TEXT NOT NULL,   -- → IndustryIndicator.indicator_id
                weight       INTEGER,         -- 展示序，越小越相关（跟东财 indicator_order 同语义）
                origin       TEXT NOT NULL,   -- 'rule'=规则派生，每轮重建；'manual'=人手挂，任何规则不许碰
                reason       TEXT,            -- 为什么挂它（给人读）
                created_at   TEXT,
                PRIMARY KEY (code, indicator_id)
            );
            CREATE INDEX IF NOT EXISTS ix_watchindicator_ind ON StockWatchIndicator(indicator_id);
            CREATE INDEX IF NOT EXISTS ix_watchindicator_origin ON StockWatchIndicator(origin);

            -- ══ 方案类公告进展：回购/定增/重组（2026-09-11）══
            -- 见 doc/watch-item-design.md。**这张表存在的理由不是"记录回购"**——想知道买没买
            -- 打开公告看一眼就行，不用建表。它存在是因为 L1 要**自动摘除**观察项：
            -- 方案的生命周期（方案→首次回购→进展→达标→完毕）不落成结构化状态，
            -- 程序就永远不知道回购已经结束、该把那条待办撤下来，而这个动作人一定会忘。
            --
            -- ⚠ **只增不删**：这是事实表。方案结束了要摘的是观察项，不是这里的行——
            -- 删了就没法回溯「当初方案说的上限是 573」、也没法对账「进展公告拖了几个月」。
            --
            -- 数据来源：巨潮全市场标题检索关键词「回购」（发现）+ 东财公告正文接口（取纯文本，
            -- 绕开 PDF 解析）。两条通道都是 OrderWinAnnouncement 那条管线在用的，已验证。
            CREATE TABLE IF NOT EXISTS PlanAnnouncement (
                code           TEXT NOT NULL,   -- 6 位码
                kind           TEXT NOT NULL,   -- 回购/定增/重组
                announce_date  TEXT NOT NULL,   -- 公告日
                -- 方案/首次回购/进展/达标/完毕/终止。**必须独立成列**：
                -- 「方案」的金额上限和「进展」的累计金额是两个量纲，混一列对不上账。
                stage          TEXT NOT NULL,
                name           TEXT,
                -- 数据截止的交易日，**不是公告日**：月度进展说的是「截至上月末」。
                -- 见 feedback_trading_date_not_write_date。
                as_of_date     TEXT,
                -- ⚠ 0 和 NULL 不是一回事：0＝公告明说「尚未实施」，NULL＝没抽到。
                -- 混了的话「抽取坏了」会显示成「公司没买」——而那正是这一项要盯的信号。
                cum_shares     REAL,
                cum_amount     REAL,            -- 元，不含交易费用
                price_low      REAL,
                price_high     REAL,
                pct_of_capital REAL,            -- 累计已回购占总股本 %
                plan_cap_price REAL,            -- 只有 stage=方案 才有：回购价格上限（元/股）
                plan_amount_low  REAL,          -- 只有 stage=方案 才有：资金下限（元）
                plan_amount_high REAL,          -- 只有 stage=方案 才有：资金上限（元）
                title          TEXT,
                art_code       TEXT,
                source_url     TEXT,
                fetched_at     TEXT,
                -- 东财正文原文（2026-10-23 起存）。有了它抽取规则再改就能本地重抽，不用再发请求；
                -- 之前没存，规则改一次就得按 art_code 把两千多篇重取一遍。约 2KB/篇。
                content        TEXT,
                -- 这一行是用第几版抽取规则抽的，见 PlanAnnouncementExtractor.Version。NULL＝老行，按 1。
                -- 低于当前版本的行由【回购公告进展】每轮尾巴上重抽。
                extract_ver    INTEGER,
                PRIMARY KEY (code, kind, announce_date, stage)
            );
            CREATE INDEX IF NOT EXISTS ix_planann_code ON PlanAnnouncement(code, kind);
            CREATE INDEX IF NOT EXISTS ix_planann_date ON PlanAnnouncement(announce_date);
            CREATE INDEX IF NOT EXISTS ix_planann_stage ON PlanAnnouncement(kind, stage);

            -- ══ 前五大客户/供应商（2026-09-07）══
            -- 找"产业链上/中/下游"标签一路找空之后能拿到的最硬的产业链数据：不是别人的分类判断，
            -- 是年报里的交易金额 —— 供应商＝上游，客户＝下游。
            -- 来源：东财 F10「客户及供应商」RPT_F10_BUSINESS_CUSTSUPP，走 datacenter。
            -- 实测 76.5 万行 / 2002 年至今 / 2025 年覆盖 5284 只（92%）；对手名 53% 是真名。
            CREATE TABLE IF NOT EXISTS StockCustomerSupplier (
                code         TEXT NOT NULL,      -- 6 位码
                report_date  TEXT NOT NULL,      -- 报告期，值所属日期不是写入日；含年报/中报/一季报
                is_supplier  INTEGER NOT NULL,   -- 0=客户(下游) 1=供应商(上游)
                rank         INTEGER NOT NULL,   -- 1-5 前五名；**6=「其余客户/其余供应商」**
                -- 交易对手名。53% 是真名，其余是"第一名""客户1"这类匿名披露（公司自己决定，
                -- 大公司往往匿名）。第二期做实体消歧时就靠这一列连供应链网络。
                partner_name TEXT,
                amount       REAL,
                -- 占该类合计的百分比 = amount / total_amount。
                -- ⚠ 东财那列叫 TOI_RATIO（Total Operating Income），**名字骗人**：供应商组的
                --   分母是采购总额而非营收（宁德时代 2025 供应商合计 5774 亿 > 它的营收）。
                --   所以这里不叫 toi_ratio，免得以后每个人都以为是"占营收比"。
                pct          REAL,
                -- 该类合计：客户组≈营收口径，供应商组＝采购口径。两者不同源，别混着比。
                total_amount REAL,
                report_name  TEXT,               -- "2025年报" / "2026中报"
                fetched_at   TEXT,
                -- 对手方还原出来的上市公司代码（2026-09-08）。**没匹配上就是 NULL，不猜**。
                -- 只做两档：精确（全称一字不差）和归一化（去空白/括号/公司后缀后相等）。
                -- 不做"含简称"那种模糊匹配——只多 5 个百分点，却会造出看着像、其实不是的错边，
                -- 而产业链数据有错边比没有更糟：你会照着它做判断。
                partner_code TEXT,
                match_type   TEXT,               -- 'exact' / 'normalized'；NULL = 没匹配上
                PRIMARY KEY (code, report_date, is_supplier, rank)
            );
            -- rank=6 那行（「其余」）是**校验和**：前五 + 其余必须 = 100%，
            -- 落库后一眼能看出有没有漏行。所以它也要存，不是冗余。
            CREATE INDEX IF NOT EXISTS ix_custsupp_partner ON StockCustomerSupplier(partner_name);
            -- 匹配上的对手方（2026-09-08）。没匹配上就是 NULL —— **不猜**。
            CREATE INDEX IF NOT EXISTS ix_custsupp_pcode ON StockCustomerSupplier(partner_code);

            -- ══ 客户/供应商按年抓取的完成度（2026-09-08）══
            -- 为什么要这张表：新式任务骨架会在 Deadline / MaxItems 到点时**从批中间截断**，
            -- 而且那算"正常完成"（走 OnCompletedAsync、返回 Completed、界面上打勾）。
            -- 判据要是只看"这一年有没有数据"，被截断的年份下轮就会被当成抓过了跳过——
            -- 2019 年抓了 6000/66000 行也算"有数据"，剩下 6 万行永远不来，而且**毫无征兆**。
            --
            -- 一般原则：任务的水位线粒度必须**细于**骨架的截断粒度。
            -- 这里截断粒度是批（2000 行），所以水位线不能是"年（有/无）"，得是"这一年落了多少行"。
            -- ── 年报里披露的子公司名单（2026-09-11）─────────────────────────────
            -- 来源是「合并财务报表范围 / 在子公司中的权益」那张表，解析本地已下载的年报 PDF。
            --
            -- 干什么用：给交易对手做**实体消歧**。年报里的客户写的是"中国建筑第六工程局有限公司"，
            -- 本地股票池里只有母公司"中国建筑 601668"，直接对不上。实测 10.9 万个未还原的对手名里
            -- 有相当一部分是上市公司的子公司。
            --
            -- ⚠ 归并是**假设**不是事实：子公司跟你做生意不等于母公司跟你做生意。所以落到
            --   StockCustomerSupplier.match_type 上单独标 "subsidiary"，用的时候能跟
            --   exact/normalized 区分开。
            CREATE TABLE IF NOT EXISTS CompanySubsidiary (
                code        TEXT NOT NULL,   -- 母公司 A 股代码
                report_date TEXT NOT NULL,   -- 这份年报的报告期
                name        TEXT NOT NULL,   -- 子公司全称（已去掉排版造成的换行和空格）
                -- 持股比例（%）。**经常是 NULL**——各家表格的列名列序都不一样，有的分直接/间接
                -- 两列、有的合成一列、有的不在这张表里。取不到就留空，**不拿它做过滤**：
                -- 能进合并报表范围本身就意味着控制，再加一道取不准的过滤只会误杀正确名单。
                hold_pct    REAL,
                source_page INTEGER,         -- 在 PDF 第几页找到的，出问题要能翻回原文核对
                PRIMARY KEY (code, report_date, name)
            );

            -- 解析水位线。**粒度是"一份 PDF"**，跟骨架的处理单元一致。
            --
            -- parser_version：解析规则改了就 +1（见 SubsidiaryParser.ParserVersion），任务据此
            -- 重新解析已经处理过的 PDF——跟财务报表"科目集版本 v4→v5"同一套路。没有它的话，
            -- 规则改好了也只对新下载的 PDF 生效，老的永远停在旧结果上。
            --
            -- found_count = 0 是**有意义的记录**，不是"没处理过"：那说明这份 PDF 的版式认不出来
            -- （实测 32 家里有 3 家）。记下来才能统计可用率，也才不会每轮白重试。
            CREATE TABLE IF NOT EXISTS SubsidiaryParseState (
                code           TEXT NOT NULL,
                report_date    TEXT NOT NULL,
                parser_version INTEGER NOT NULL,
                found_count    INTEGER NOT NULL,
                parsed_at      TEXT,
                PRIMARY KEY (code, report_date)
            );

            CREATE TABLE IF NOT EXISTS CustSuppYearState (
                year       INTEGER PRIMARY KEY,
                reported   INTEGER,   -- 接口自报的总行数（**含非 A 股主体**）
                saved      INTEGER,   -- 实际落库行数
                -- 主动丢掉的行数（2026-09-09 补）。东财这张报表里有形如 A21653 的非 A 股代码，
                -- 解析时按"必须 6 位全数字"过滤掉——实测约占 16.4%。
                --
                -- ⚠ 没有这一列的话，判据 saved < reported 会把**主动过滤**误判成"没抓齐"：
                --   2023 年 51,677/62,791、2025 年 52,214/62,774 都是这么来的，差额比例
                --   17.7%/16.8% 正好等于非 A 股占比。那几年会每轮重抓、而且**永远抓不齐**。
                -- 正确判据是 saved + skipped < reported。
                skipped    INTEGER DEFAULT 0,
                updated_at TEXT
            );

            -- ══ 实体消歧的水位线（2026-09-15）══
            -- 单行表（id 恒为 1），只记"上一次是用哪个版本的规则匹配的"。
            --
            -- ⚠ **没有它，判据改了也修不了已有的错值**。GetPartnerNamesToMatch 默认只捞
            --   partner_code IS NULL 的名字，而错配行的 partner_code 不是 NULL、是错值，
            --   永远轮不到重新评估。而走「首次整段回补」倒是能全量重匹，代价却是把 2002 年
            --   至今 24 年、约 3000 个请求重抓一遍——为几个字符串比对重抓 76 万行，不合算。
            --
            -- 所以版本比对只驱动**消歧**那一步（纯本地、零请求），不碰抓取计划：
            -- 平时那个增量任务照跑，抓取该抓几页还是几页，收尾时发现版本变了就全量重匹一次。
            CREATE TABLE IF NOT EXISTS CustSuppMatchState (
                id              INTEGER PRIMARY KEY CHECK (id = 1),
                matcher_version INTEGER NOT NULL,
                matched_at      TEXT
            );

            -- ══ 公司档案（2026-09-08）══
            -- 数据源：东财 RPT_HSF9_BASIC_ORGINFO（走 datacenter），5634 家 A 股、14 页。
            -- 每股一行的**快照**（接口无时间维度）。
            --
            -- 直接用途是给客户/供应商做**实体消歧**——年报里写的是"福建时代星云科技有限公司"
            -- 这种全称，本地只有简称，对不上；有了 full_name 才能把对手方还原成股票代码。
            -- 但它本身也是一份公司基本面档案（省份、员工数、实控人、主营业务…），
            -- 一次请求全带回来了，不是只为匹配存的。
            CREATE TABLE IF NOT EXISTS CompanyProfile (
                code             TEXT PRIMARY KEY,   -- 6 位码
                full_name        TEXT,               -- 宁德时代新能源科技股份有限公司 ← 匹配靠它
                abbr             TEXT,               -- 宁德时代
                name_en          TEXT,
                org_form         TEXT,               -- 企业性质
                found_date       TEXT,
                listing_date     TEXT,
                listing_state    TEXT,
                -- 注册资本（元，东财 REG_CAPITALY）。宁德时代 4626770410 元。
                -- 接口另给的 REG_CAPITAL 是同一个数的万元版，不存（2026-10-20 删了 reg_capital_wan 列：
                -- 6050 行全部等于 reg_capital ÷ 1e4，纯重复）。
                reg_capital      REAL,
                currency         TEXT,
                province         TEXT,
                city             TEXT,
                district         TEXT,
                reg_address      TEXT,
                address          TEXT,
                postcode         TEXT,
                industry_csrc    TEXT,               -- 证监会行业
                emp_num          INTEGER,            -- 员工数，空值率约 12%
                legal_person     TEXT,
                actual_holder    TEXT,               -- 实际控制人
                final_holder     TEXT,               -- 最终控制人，空值率约 41%
                holder_name      TEXT,               -- 控股股东
                holder_ratio     REAL,               -- 控股股东持股比
                chairman         TEXT,
                president        TEXT,
                secretary        TEXT,
                publish_person   TEXT,               -- 信披负责人
                secretary_tel    TEXT,
                org_tel          TEXT,
                org_fax          TEXT,
                org_email        TEXT,
                org_web          TEXT,
                reg_num          TEXT,               -- 统一社会信用代码
                law_firm         TEXT,
                accountfirm      TEXT,               -- 会计师事务所
                cpa              TEXT,               -- 签字会计师
                ah_change        TEXT,               -- 实控人变更历史
                main_business    TEXT,               -- 主营业务，一句话（平均 44 字）
                org_code_em      TEXT,               -- 东财机构号，排查时对得上它那边
                report_date      TEXT,               -- 档案数据截止日
                fetched_at       TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_companyprofile_name ON CompanyProfile(full_name);

            -- 长文本单独一张（2026-09-08）。不是洁癖：CompanyProfile 会被**匹配步骤全表读**
            -- （5634 行），而 business_review 平均 4186 字、最长 4.6 万字，一个字段占整条记录
            -- 体积的 69%。混在一行里，每次全表扫描要多读 3 倍数据；而这些长文本是"查某一家时
            -- 才看"的东西。拆开后：档案约 30MB、长文本约 68MB。
            CREATE TABLE IF NOT EXISTS CompanyNarrative (
                code            TEXT PRIMARY KEY,
                org_profile     TEXT,   -- 公司简介（平均 664 字）
                org_evolution   TEXT,   -- 公司沿革/大事年表（平均 386 字）
                business_scope  TEXT,   -- 经营范围，工商登记原文（平均 252 字）
                business_review TEXT,   -- 经营评述（平均 4186 字，最长 46410）
                fetched_at      TEXT
            );
            """;
        cmd.ExecuteNonQuery();

        // ② 见上面「补列跑两次」：这一次是给刚由 DDL 建出来的新表补那些没写进 CREATE TABLE 的列。
        MigrateColumns(conn);

        // 存量数据的一次性改值（入库单位统一等），有记账、只跑一次。要在表和列都齐了之后。
        SqliteDataMigrations.Apply(conn);
    }

    /// <summary>
    /// 老库补列。<see cref="EnsureSchema"/> 在建表 DDL 的**前后各调一次**，理由见那里的注释。
    /// 每一条都先判表在不在、列在不在，所以幂等、可重复调、表还没建时安全跳过。
    /// </summary>
    private static void MigrateColumns(SqliteConnection conn)
    {
        // 老数据库文件（2026-07-09之前建的）已经有Bar/NetInflow表，上面CREATE TABLE IF NOT
        // EXISTS对已存在的表是空操作，不会补上新列——用ALTER TABLE显式迁移。加列前先检查是否已经
        // 存在（EnsureSchema要保持幂等可重复调用，且ALTER TABLE ADD COLUMN对已有同名列会直接报错）。
        // 分红这一行是谁给的（2026-09-18）——【分红对账】会拿东财补新浪漏掉的记录
        // （实测新浪对北交所覆盖不全，1043 条缺口）。NULL＝老行＝新浪。
        // 有了它，补进来的行可追溯、可单独回滚，下次对账也知道哪些是自己补的。
        AddColumnIfMissing(conn, "AnnouncementFetchState", "reduction_from", "TEXT");
        AddColumnIfMissing(conn, "Dividend", "source", "TEXT");
        AddColumnIfMissing(conn, "Bar", "fetched_at", "TEXT");
        AddColumnIfMissing(conn, "NetInflow", "fetched_at", "TEXT");
        // 2026-07-15：StockMeta 从"只装个股"扩成"装所有标的"——加 type 列区分 stock/index/etf/board。
        // 老行没有这一列，读出来是 NULL，一律按 'stock' 处理（见 SqliteStockMetaUpsert）。个股列表/各选股
        // 扫描仍只认个股，指数/ETF/板块只是为了能在"查询"页搜到、看行情，不进选股。
        AddColumnIfMissing(conn, "StockMeta", "type", "TEXT");

        // 2026-07-14 起不再存储涨跌幅——它是收盘价的派生值，全部改成读取时现算（存一份反而多一层
        // "每条写入路径都得同步更新"的负担，之前 pct_chg 常年为0正是这个坑，见 doc §9.5 的原则）。
        // 老库里已有的 pct_chg 列在这里删掉，保持"代码里没有、库里也没有"一致；DROP COLUMN 会重写
        // 整张表，856MB 的库首次执行需要几十秒，之后列已不在、此调用变成空操作。
        DropColumnIfExists(conn, "Bar", "pct_chg");

        // 2026-07-16：指数成分加"纳入日期"列（老库已有 IndexCons 表的补列）。
        AddColumnIfMissing(conn, "IndexCons", "in_date", "TEXT");
        // 2026-07-29：退市股"最后几天K线"的一次性补齐标记（见 DelistedStock 表注释）。
        AddColumnIfMissing(conn, "DelistedStock", "tail_fetched_at", "TEXT");
        // 2026-08-13：十大股东加"增减方向"列。新浪页面在持股数后面挂了个涨跌箭头（↑增↓减），
        // 以前解析时被当成脏字符导致整格失败、持股数静默变0（14953行受影响，见
        // SinaShareholderProvider.ParseD）；修复时把这个方向本身也存下来——机构调仓方向是有用信息。
        // 老库的历史行这一列为 NULL，等用户重新"拉取股东数据"时按 code 覆盖写入。
        AddColumnIfMissing(conn, "TopShareholder", "change_direction", "TEXT");
        // 2026-09-23：EtfShare 当天先只有沪市、后加深市。先建过表的库补 market 列，老行都是沪市。
        AddColumnIfMissing(conn, "EtfShare", "market", "TEXT NOT NULL DEFAULT 'sh'");
        // 2026-09-30：停复牌改成"取到的全存"（接口每一列都有字段）。建表当天就改了，
        // 补这几句只是防着被上一版 exe 按旧结构建过表的库。
        foreach (var col in new[] { "end_reason", "control_type", "end_kind", "start_type", "end_type",
                                    "date_source", "full_name" })
            AddColumnIfMissing(conn, "Suspension", col, "TEXT");
        EnsureIpoIssue(conn);
        // 2026-08-29：监管指标区分来源——pdf / ocr / ocr_confirmed / manual，取值和含义见
        // Logic.Models.MetricSources。有它才能保证**重解析不会覆盖掉人拍板过的数据**
        // （见 SqliteBankRegulatoryRepository.Upsert 的 ON CONFLICT … WHERE），
        // 也才能把"这个数是 OCR 认的、还没核对"如实告诉看的人。老行为 NULL，按 'pdf' 处理。
        AddColumnIfMissing(conn, "BankRegulatoryMetric", "source", "TEXT");
        // 2026-10-23：回购公告存正文 + 抽取版本号，见 PlanAnnouncement 建表处的注释。
        AddColumnIfMissing(conn, "PlanAnnouncement", "content", "TEXT");
        AddColumnIfMissing(conn, "PlanAnnouncement", "extract_ver", "INTEGER");
        // 2026-09-16：两融明细补三列。这三个字段**数据源一直都在返回**，只是解析时没取
        //（跟东财 columns=ALL 那次一个毛病，见 project_em_columns_all_dropped）：
        //   · margin_repay       沪市 rzche —— 有了它才能按官方口径算「融资净买入 = 买入 − 偿还」
        //   · short_sell_volume  沪市 rqmcl / 深市 xlsx 第4列（原来被跳过了）
        //   · short_repay_volume 沪市 rqchl
        // 深市那张表没有偿还额，所以深市行的 margin_repay / short_repay_volume 是 NULL。
        // 老行全是 NULL，等重抓那一天才会有值——**不回填**：偿还额只能从源头拿，
        // 而两所都不提供历史查询（只能按交易日逐日抓，抓一遍 2010 年至今不值当）。
        AddColumnIfMissing(conn, "MarginDetail", "margin_repay", "REAL");
        AddColumnIfMissing(conn, "MarginDetail", "short_sell_volume", "REAL");
        AddColumnIfMissing(conn, "MarginDetail", "short_repay_volume", "REAL");
        // 2026-09-10：行业分类换源（新浪大类 → 东财两级），加一列记"整表现在是哪一版"。
        // 它不只是溯源标记：两个源的大类名分属证监会分类的不同修订版，新旧名并存会把同一个
        // 行业裂成两个中性化分组，所以这张表只能整表替换（SqliteIndustryRepository.ReplaceAll），
        // 这一列就是那次替换的凭据。老行为 NULL，按 'sina' 理解。
        AddColumnIfMissing(conn, "StockIndustry", "source", "TEXT");
        // 龙虎榜席位的三个字段（2026-09-06）——接口 columns=ALL 本来就一起返回，当初没解析。
        // 只对**以后抓的**生效，已有的 177 万行历史这三列是 NULL：为两个比例字段重抓 264 万行
        // 不划算（那是所有抓取项里最慢的一个），用户明确说了历史不补。
        AddColumnIfMissing(conn, "LhbSeat", "buy_ratio", "REAL");
        // 上一轮抓财报时冲着哪个报告期去的（2026-09-19）——见 FinancialFetchState.TargetDate。
        AddColumnIfMissing(conn, "FinancialFetchState", "target_date", "TEXT");
        AddColumnIfMissing(conn, "LhbSeat", "sell_ratio", "REAL");
        AddColumnIfMissing(conn, "LhbSeat", "change_type", "TEXT");

        // ── 市场事件三表的补充字段（2026-09-06）──────────────────────────────
        // 同一个来路：datacenter 客户端一直用 columns=ALL，这些字段本来就跟着回来了，
        // 只是当初没解析。所以补它们**不产生任何新请求**，改解析 + 加列即可。
        //
        // 其中"事件后 N 日涨跌幅"是**滞后字段**：东财事后才算，抓取当天窗口没走完一律返回
        // null（实测大宗交易 2026-09-04 的股票行全空，2016-01-05 / 2020-06-10 全有值）。
        // 光靠"水位线→今天"的增量永远填不上，所以增量起始日额外往前推 30 天重抓覆盖，
        // 见 FetchOrchestrator 的 LaggingFieldLookbackDays。
        AddColumnIfMissing(conn, "BlockTrade", "buyer_code", "TEXT");
        AddColumnIfMissing(conn, "BlockTrade", "seller_code", "TEXT");
        AddColumnIfMissing(conn, "BlockTrade", "discount_ratio", "REAL");
        AddColumnIfMissing(conn, "BlockTrade", "free_shares_ratio", "REAL");
        AddColumnIfMissing(conn, "BlockTrade", "total_shares_ratio", "REAL");
        AddColumnIfMissing(conn, "BlockTrade", "change_rate_1d", "REAL");
        AddColumnIfMissing(conn, "BlockTrade", "change_rate_5d", "REAL");
        AddColumnIfMissing(conn, "BlockTrade", "change_rate_10d", "REAL");
        AddColumnIfMissing(conn, "BlockTrade", "change_rate_20d", "REAL");
        // ShareLift 每次全量重取，加完下次跑自动补齐历史，不需要回填。
        AddColumnIfMissing(conn, "ShareLift", "pre_free_shares", "REAL");
        AddColumnIfMissing(conn, "ShareLift", "non_free_shares", "REAL");
        AddColumnIfMissing(conn, "ShareLift", "before20_change", "REAL");
        AddColumnIfMissing(conn, "ShareLift", "after20_change", "REAL");
        AddColumnIfMissing(conn, "HolderChange", "change_free_ratio", "REAL");
        AddColumnIfMissing(conn, "HolderChange", "close_price", "REAL");
        AddColumnIfMissing(conn, "HolderChange", "real_price", "REAL");
        AddColumnIfMissing(conn, "HolderChange", "change_rate_quotes", "REAL");

        // 板块层级树（2026-09-07）：老库的 Board 表是 8 月建的，得显式补这两列。
        // 数据来自东财终端本地文件，只有行业板块有值，概念/地区为 NULL。见 Board 表里的注释。
        AddColumnIfMissing(conn, "Board", "parent_code", "TEXT");
        AddColumnIfMissing(conn, "Board", "board_level", "INTEGER");

        // 客户/供应商的对手方消歧（2026-09-08）：CREATE TABLE IF NOT EXISTS 对已存在的表
        // 是空操作，不会补列，所以老库得显式加。
        AddColumnIfMissing(conn, "StockCustomerSupplier", "partner_code", "TEXT");
        AddColumnIfMissing(conn, "StockCustomerSupplier", "match_type", "TEXT");
        // 主动过滤掉的行数（2026-09-09）：不记的话"没抓齐"会误报，见建表处的注释。
        AddColumnIfMissing(conn, "CustSuppYearState", "skipped", "INTEGER DEFAULT 0");

        // ── 龙虎榜概要改走东财（2026-09-09）────────────────────────────────
        // Lhb 原来只有新浪那 4 个数值列。换到东财 RPT_DAILYBILLBOARD_DETAILSNEW 之后，
        // 同一个请求里本来就带回这一整组字段（columns=ALL），解析出来存下即可，不多发请求。
        //
        // 为什么值得换：东财的上榜原因是**交易所原文**，跟 LhbSeat.explanation 同源，两张表
        // 终于能按 (日期,代码,原因) join——"这张榜是谁在买"和"这张榜为什么上"以前对不起来。
        //
        // d1..d30_chg 是**滞后字段**，跟 BlockTrade 那组同一个毛病：抓取当天一律 null
        // （实测 2026-09-08 全空、2026-07-15 有值），只靠"水位线→今天"永远填不上，
        // 所以龙虎榜的增量起始日要往前推一个月重抓覆盖。
        AddColumnIfMissing(conn, "Lhb", "change_rate", "REAL");
        AddColumnIfMissing(conn, "Lhb", "turnover_rate", "REAL");
        AddColumnIfMissing(conn, "Lhb", "free_market_cap", "REAL");
        AddColumnIfMissing(conn, "Lhb", "billboard_buy_amt", "REAL");
        AddColumnIfMissing(conn, "Lhb", "billboard_sell_amt", "REAL");
        AddColumnIfMissing(conn, "Lhb", "billboard_net_amt", "REAL");
        AddColumnIfMissing(conn, "Lhb", "billboard_deal_amt", "REAL");
        AddColumnIfMissing(conn, "Lhb", "deal_amount_ratio", "REAL");
        AddColumnIfMissing(conn, "Lhb", "deal_net_ratio", "REAL");
        AddColumnIfMissing(conn, "Lhb", "explain_text", "TEXT");   // ⚠ 不能叫 explain，那是 SQLite 关键字
        AddColumnIfMissing(conn, "Lhb", "trade_id", "TEXT");
        AddColumnIfMissing(conn, "Lhb", "change_type", "TEXT");
        AddColumnIfMissing(conn, "Lhb", "trade_market", "TEXT");
        AddColumnIfMissing(conn, "Lhb", "d1_chg", "REAL");
        AddColumnIfMissing(conn, "Lhb", "d2_chg", "REAL");
        AddColumnIfMissing(conn, "Lhb", "d5_chg", "REAL");
        AddColumnIfMissing(conn, "Lhb", "d10_chg", "REAL");
        AddColumnIfMissing(conn, "Lhb", "d20_chg", "REAL");
        AddColumnIfMissing(conn, "Lhb", "d30_chg", "REAL");
        AddColumnIfMissing(conn, "Lhb", "source", "TEXT");
        // deviation 到底是源给的还是本地算的，必须能分清——新浪那份历史就是因为分不清
        // （reason 被归并成粗类、deviation 还跟着原规则走）才没法用。
        AddColumnIfMissing(conn, "Lhb", "deviation_source", "TEXT");
    }

    /// <summary>
    /// 大表的二级索引（2026-08-29 新增）——**故意不放进 <see cref="EnsureSchema"/>**，由
    /// Fetcher 的【优化数据库】按钮显式触发，见 <see cref="SqliteMaintenance"/>。
    ///
    /// 为什么需要：这几张表的主键分别是 (code, granularity, period_start) / (code, report_date,
    /// metric_key) / (trade_date, code)，**按 code 查走最左前缀很快，按日期/报告期查只能全表扫**。
    /// 7.5GB 库上实测：单只股票日线 54ms，而"按日期取全市场收盘"要 25.2 秒、"按报告期取 42 家
    /// 银行财务"要 6.2 秒（EXPLAIN 都是 SCAN）。所有跨股票的批量比较——因子、选股扫描、板块热度、
    /// 行业分位——吃的都是这个亏。
    ///
    /// 为什么不放进 EnsureSchema：那个方法被 10 处抓取入口调用，而首次在 7.5GB 库上建 Bar 索引
    /// 要数分钟且期间阻塞写入。混进日常抓取路径 = 某天早上"拉取当天"莫名卡住十分钟。做成独立
    /// 按钮，用户自己挑空闲时间跑一次；建成后是持久对象，之后的写入由 SQLite 自动维护。
    ///
    /// 代价：索引本身占空间（Bar 那条约 600MB~1GB）。换来的是上面两个查询降到毫秒级。
    /// </summary>
    public static readonly (string Name, string Table, string Sql)[] BigTableIndexes =
    [
        ("ix_bar_gran_date", "Bar",
            "CREATE INDEX IF NOT EXISTS ix_bar_gran_date ON Bar(granularity, period_start);"),
        ("ix_fr_date_key", "FinancialReport",
            "CREATE INDEX IF NOT EXISTS ix_fr_date_key ON FinancialReport(report_date, metric_key);"),
        ("ix_margin_date", "MarginDetail",
            "CREATE INDEX IF NOT EXISTS ix_margin_date ON MarginDetail(trade_date);"),
    ];

    /// <summary>返回 <see cref="BigTableIndexes"/> 里当前库还没建的那些。</summary>
    public static List<string> GetMissingIndexes(SqliteConnection conn)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT name FROM sqlite_master WHERE type='index';";
            using var r = q.ExecuteReader();
            while (r.Read()) existing.Add(r.GetString(0));
        }
        return BigTableIndexes.Where(i => !existing.Contains(i.Name)).Select(i => i.Name).ToList();
    }

    /// <summary>若 <paramref name="table"/> 已存在、但其建表 SQL 的主键里不含 <paramref name="pkColumn"/>，
    /// 就 DROP 掉（由随后的 CREATE 重建成新主键）。用于主键结构变更的迁移——仅对可无损重拉的表使用。</summary>
    private static void DropTableIfPkMismatch(SqliteConnection conn, string table, string pkColumn)
    {
        using var q = conn.CreateCommand();
        q.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name=$t;";
        q.Parameters.AddWithValue("$t", table);
        if (q.ExecuteScalar() is not string sql) return;   // 表不存在

        int pkIdx = sql.IndexOf("PRIMARY KEY", StringComparison.OrdinalIgnoreCase);
        bool pkHasColumn = pkIdx >= 0 && sql.IndexOf(pkColumn, pkIdx, StringComparison.OrdinalIgnoreCase) >= 0;
        if (pkHasColumn) return;   // 已是新结构

        using var drop = conn.CreateCommand();
        drop.CommandText = $"DROP TABLE {table};";
        drop.ExecuteNonQuery();
    }

    private static void DropColumnIfExists(SqliteConnection conn, string table, string column)
    {
        if (!TableExists(conn, table)) return;   // 同 AddColumnIfMissing：新库这会儿还没建表

        using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $column;";
        checkCmd.Parameters.AddWithValue("$column", column);
        if (Convert.ToInt64(checkCmd.ExecuteScalar()) == 0) return;

        using var alterCmd = conn.CreateCommand();
        alterCmd.CommandText = $"ALTER TABLE {table} DROP COLUMN {column};";
        alterCmd.ExecuteNonQuery();
    }

    /// <summary>表在不在。用 sqlite_master 判：pragma_table_info 对不存在的表也返回 0 行，
    /// 跟"存在但没有列"分不开——判据模糊的代码迟早被误读。</summary>
    internal static bool ColumnExists(SqliteConnection conn, string table, string column)
    {
        using var q = conn.CreateCommand();
        q.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $c;";
        q.Parameters.AddWithValue("$c", column);
        return Convert.ToInt64(q.ExecuteScalar()) > 0;
    }

    internal static bool TableExists(SqliteConnection conn, string table)
    {
        using var q = conn.CreateCommand();
        q.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$t;";
        q.Parameters.AddWithValue("$t", table);
        return Convert.ToInt64(q.ExecuteScalar()) > 0;
    }

    /// <summary>
    /// 给老库补一列。**表还不存在就什么都不做**——这一段跑在建表 DDL 之前（理由见 EnsureSchema
    /// 里那段说明），新库走到这儿时表都还没有，不判这一下 ALTER TABLE 会报 no such table。
    /// 已有同名列也直接返回：EnsureSchema 要能反复调。
    /// </summary>
    /// <summary>
    /// 新股发行表 IpoIssue（2026-10-16，见 doc/ipo-issue-design.md）——东财 RPTA_APP_IPOAPPLY 的**全部 151 列**，
    /// 一列一个字段（用户定"取到的全存"）。列太多，不手写进上面那段 SQL，而是按 Logic 里的列目录
    /// <see cref="IpoIssueColumns"/> 生成：列名＝东财原名转小写，SECURITY_CODE 存成主键 code；
    /// 数值 REAL、文本和日期 TEXT（日期存 yyyy-MM-dd，带时刻的原样）。
    /// 目录以后加了列，下面的 AddColumnIfMissing 会给老库补上。
    /// </summary>
    private static void EnsureIpoIssue(SqliteConnection conn)
    {
        string Type(IpoColumn c) => c.Kind == IpoColumnKind.Number ? "REAL" : "TEXT";
        var cols = IpoIssueColumns.All.Where(c => c.Api != IpoIssueColumns.CodeColumn).ToList();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS IpoIssue (\n    code TEXT PRIMARY KEY,\n"
                + string.Join("", cols.Select(c => $"    {c.Db} {Type(c)},\n"))
                + "    fetched_at TEXT\n);";
            cmd.ExecuteNonQuery();
        }
        foreach (var c in cols) AddColumnIfMissing(conn, "IpoIssue", c.Db, Type(c));
    }

    private static void AddColumnIfMissing(SqliteConnection conn, string table, string column, string columnType)
    {
        if (!TableExists(conn, table)) return;

        using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $column;";
        checkCmd.Parameters.AddWithValue("$column", column);
        var exists = Convert.ToInt64(checkCmd.ExecuteScalar()) > 0;
        if (exists) return;

        using var alterCmd = conn.CreateCommand();
        alterCmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {columnType};";
        alterCmd.ExecuteNonQuery();
    }
}
