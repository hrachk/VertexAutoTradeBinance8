using Binance.Net;
using Binance.Net.Clients;
using CryptoExchange.Net.Authentication;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;
using VertexAutoTradeBinance8.Configuration;
using VertexAutoTradeBinance8.MarketData;
using VertexAutoTradeBinance8.Models;
using VertexAutoTradeBinance8.Models.DTO;
using VertexAutoTradeBinance8.Services;
using VertexAutoTradeBinance8.Services.Bootstrap;
using VertexAutoTradeBinance8.Services.DecisionTrace;
using VertexAutoTradeBinance8.Services.Engine;
using VertexAutoTradeBinance8.Services.Interface;
using VertexAutoTradeBinance8.Services.MarketData;
using VertexAutoTradeBinance8.Services.MarketState;
using VertexAutoTradeBinance8.Services.Recovery;
using VertexAutoTradeBinance8.Services.State;
using VertexAutoTradeBinance8.Services.Ws;
using VertexAutoTradeBinance8.Strategy;
using VertexAutoTradeBinance8.Strategy.MeanReversion;
using static VertexAutoTradeBinance8.Services.OrderExecutor;
// остальные using как у тебя
//V-10
namespace VertexAutoTradeBinance8;

public class Program
{
    public static async Task Main(string[] args)
    {
        var baseDir = AppContext.BaseDirectory;
        var logDir = Path.Combine(baseDir, "logs");
        Directory.CreateDirectory(logDir);

        // =====================================================
        // 1️⃣ Serilog — PRO CONFIG (INFO + ERROR split)
        // =====================================================
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()

            // 🟢 INFO / DEBUG / WS / FLOW
            .WriteTo.File(
                path: Path.Combine(logDir, "engine-info-.log"),
                restrictedToMinimumLevel: LogEventLevel.Information,
                rollingInterval: RollingInterval.Hour,     // каждый час
                fileSizeLimitBytes: 10 * 1024 * 1024,      // 10 MB
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 48,                // 2 дня
                shared: false)

            // 🔴 ERROR / FATAL
            .WriteTo.File(
                path: Path.Combine(logDir, "engine-error-.log"),
                restrictedToMinimumLevel: LogEventLevel.Error,
                rollingInterval: RollingInterval.Day,      // по дням
                retainedFileCountLimit: 14,                // 14 дней
                shared: false)

            .CreateLogger();


        try
        {
            Log.Information("Engine starting");

            //Environment.SetEnvironmentVariable(
            //    "ASPNETCORE_ENVIRONMENT",
            //    "Development"
            //);

            //  Console.OutputEncoding = System.Text.Encoding.UTF8;
            //   Console.InputEncoding = System.Text.Encoding.UTF8;
            var isService = !Environment.UserInteractive;
            Log.Information("Startup mode: {Mode}", isService ? "SERVICE" : "INTERACTIVE");


            // =====================================================
            // 2️⃣ ОДИН Host
            // =====================================================

            //var builder = Host.CreateDefaultBuilder(args);

            //if (!Environment.UserInteractive)
            //{
            //    builder.UseWindowsService();
            //}


            using IHost host = Host.CreateDefaultBuilder(args)
                 .UseWindowsService() // 👈 ВОТ ЭТО КЛЮЧ
                .UseSerilog() // 👈 ПОДКЛЮЧАЕМ Serilog
                .ConfigureAppConfiguration((ctx, config) =>
                {
                    config.AddUserSecrets<Program>(optional: true);

                    // =====================================================
                    // v9: LIVE SETTINGS OVERLAY
                    // =====================================================
                    // Adds appsettings.runtime.json (under SharedData:Root)
                    // as an EXTRA config source layered on top of the base
                    // appsettings.json. Whatever value exists in this file
                    // overrides the matching key from appsettings.json —
                    // same section/key structure, just a sparse subset of
                    // whatever the Web Settings page has been used to edit.
                    //
                    // reloadOnChange: true is .NET's BUILT-IN file-watcher —
                    // no custom BackgroundService/polling needed for this
                    // particular mechanism. Any IOptionsMonitor<T> consumer
                    // (not IOptions<T>, which snapshots once at startup)
                    // automatically picks up changes within ~1-2 seconds of
                    // the file being saved, no engine restart required.
                    //
                    // We need SharedData:Root from the config to know WHERE
                    // this file lives, but that section is itself defined
                    // in appsettings.json — so we do a small first-pass
                    // build of just the sources added so far to resolve it.
                    var partial = config.Build();
                    var sharedRoot = partial["SharedData:Root"];
                    if (!string.IsNullOrWhiteSpace(sharedRoot))
                    {
                        var runtimePath = Path.Combine(sharedRoot, "appsettings.runtime.json");
                        config.AddJsonFile(runtimePath, optional: true, reloadOnChange: true);
                    }
                })
                 .ConfigureLogging(logging =>
                 {
                     logging.ClearProviders();
                     //  logging.AddConsole();
                 })
                 .ConfigureHostOptions(o =>
                 {
                     o.ShutdownTimeout = TimeSpan.FromSeconds(30);
                 })
                .ConfigureServices((ctx, services) =>
                {
                    // ===== ТВОЙ СУЩЕСТВУЮЩИЙ DI — БЕЗ ИЗМЕНЕНИЙ =====
                    services.Configure<BinanceOptions>(ctx.Configuration.GetSection("Binance"));
                    services.Configure<BybitOptions>(ctx.Configuration.GetSection("Bybit"));
                    services.Configure<ExchangeRuntimeOptions>(ctx.Configuration.GetSection("Exchanges"));

                    services.Configure<VertexAutoTradeBinance8.Configuration.SignalQualityOptions>(
                        ctx.Configuration.GetSection("SignalQuality"));
                    services.AddSingleton<VertexAutoTrade.Execution.OiFundingTracker>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.SignalQuality.AuctionTelemetry>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.SignalQuality.OrderbookImbalanceGuard>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.SignalQuality.SignalQualityEvaluator>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.SignalQuality.SignalAuction>();
                    services.Configure<VertexAutoTradeBinance8.Configuration.DualModeOptions>(
                        ctx.Configuration.GetSection("DualMode"));
                    services.AddSingleton<VertexAutoTradeBinance8.Services.DualMode.DualModeTradingPolicy>();
                    services.Configure<TradingOptions>(
                      ctx.Configuration.GetSection("Trading")); // TRUE default

                    // R-multiple exit ladder (2R/3R/5R/7R) — shared with Web Demo via the
                    // runtime override file; re-applied whenever configuration reloads.
                    {
                        var cfgRoot = ctx.Configuration;
                        void ApplyLadder() => VertexAutoTrade.Core.Risk.RLadderPolicy.Configure(
                            VertexAutoTrade.Core.Risk.RLadderOptions.FromKeys(k => cfgRoot["RLadder:" + k]));
                        ApplyLadder();
                        Microsoft.Extensions.Primitives.ChangeToken.OnChange(cfgRoot.GetReloadToken, ApplyLadder);
                        void ApplyStops() => VertexAutoTrade.Core.Risk.StopTriggerPolicy.Configure(cfgRoot["Trading:StopWorkingType"]);
                        ApplyStops();
                        Microsoft.Extensions.Primitives.ChangeToken.OnChange(cfgRoot.GetReloadToken, ApplyStops);
                    }

                    // NOTE: SignalOnlyMode section previously also bound to TradingOptions
                    // here, silently overriding any Trading-section value of EnableExecution.
                    // Removed: EnableExecution defaults to true in TradingOptions and is
                    // set explicitly in the Trading section if needed — a second silent
                    // binding only made config harder to reason about.

                    // BTC/ETH profiles inherit every base Trading value first and
                    // then apply their own overrides. Bound from Trading:BTC alone,
                    // a profile fell back to class defaults for anything it did not
                    // repeat (MinNotionalGuard, MinNotionalGuardPercent, …), so a
                    // value saved in Settings for "Default" never reached BTC/ETH.
                    services.Configure<TradingOptions>("BTC",
                        ctx.Configuration.GetSection("Trading"));
                    services.Configure<TradingOptions>("BTC",
                        ctx.Configuration.GetSection("Trading:BTC"));

                    services.Configure<TradingOptions>("ETH",
                        ctx.Configuration.GetSection("Trading"));
                    services.Configure<TradingOptions>("ETH",
                        ctx.Configuration.GetSection("Trading:ETH"));

                    services.AddSingleton<TradingOptionsResolver>();

                    services.Configure<TestModeOptions>(
     ctx.Configuration.GetSection("TestMode"));

                    services.Configure<HedgeKillSettings>(
                        ctx.Configuration.GetSection("HedgeKill"));

                    services.Configure<SignalConfidenceSettings>(
                        ctx.Configuration.GetSection("SignalConfidence"));

                    services.Configure<TradingSettings>(
                        ctx.Configuration.GetSection("TradingSettings"));

                    services.AddSingleton<ConfidenceResolver>();

                    services.AddSingleton(sp =>
                       sp.GetRequiredService<IOptions<TradingOptions>>().Value);

                    services.AddSingleton(sp =>
                        sp.GetRequiredService<IOptions<TestModeOptions>>().Value);

                    services.AddSingleton(sp =>
                        sp.GetRequiredService<IOptions<HedgeKillSettings>>().Value);

                    services.AddSingleton(sp =>
                        sp.GetRequiredService<IOptions<SignalConfidenceSettings>>().Value);

                    services.AddSingleton<TradingCredentialStore>();
                    services.AddSingleton<BinanceRestClient>(sp =>
                    {
                        var cfg = sp.GetRequiredService<IOptions<BinanceOptions>>().Value;
                        var store = sp.GetRequiredService<TradingCredentialStore>();
                        string apiKey = cfg.ApiKey, apiSecret = cfg.SecretKey;
                        if (store.TryGet(out _, out var uk, out var us))
                        {
                            apiKey = uk; apiSecret = us;
                        }

                        return new BinanceRestClient(opt =>
                        {
                            opt.Environment = cfg.UseTestnet
                                ? BinanceEnvironment.Testnet
                                : BinanceEnvironment.Live;

                            if (!string.IsNullOrWhiteSpace(apiKey) && !string.IsNullOrWhiteSpace(apiSecret))
                                opt.ApiCredentials = new BinanceCredentials(apiKey, apiSecret);
                            opt.AutoTimestamp = true;
                            opt.RequestTimeout = TimeSpan.FromSeconds(15);
                        });
                    });


                    services.AddSingleton<BinanceSocketClient>(sp =>
                    {
                        var cfg = sp.GetRequiredService<IOptions<BinanceOptions>>().Value;

                        return new BinanceSocketClient(opt =>
                        {
                            opt.Environment = cfg.UseTestnet
                                ? BinanceEnvironment.Testnet
                                : BinanceEnvironment.Live;

                            // ✅ Binance.Net v12: BinanceCredentials
                            if (!string.IsNullOrWhiteSpace(cfg.ApiKey) && !string.IsNullOrWhiteSpace(cfg.SecretKey))
                                opt.ApiCredentials = new BinanceCredentials(
                                cfg.ApiKey,
                                cfg.SecretKey);
                        });
                    });

                    services.AddHttpClient();






                    // ===== BASE / MARKET =====
                    services.AddSingleton<BinanceClientFactory>();
                    services.AddSingleton<BybitClientFactory>();
                    services.AddSingleton<ExchangeExecutionRouter>();
                    services.AddSingleton<MarketDataKlineBuffer>();
                    services.AddSingleton<KlineBufferPersistence>();
                    services.AddSingleton<RealtimePriceService>();

                    services.AddSingleton<MarketContextService>();
                    services.AddSingleton<FearGreedService>();
                    services.AddHostedService(sp => sp.GetRequiredService<FearGreedService>());
                    services.AddSingleton<WsKlineSubscriber>();
                    services.AddSingleton<MarketDataFacade>();
                    services.AddSingleton<MarketStateService>();
                    services.AddSingleton<MarketDataService>();
                    services.AddSingleton<PositionLifecycleTracker>();

                    services.AddSingleton<BinanceHistoryImporter>();
                    //services.AddSingleton<AtrAdaptiveProfitLockManager>();




                    // ⚠️ РЕГИСТРИРУЕМ ОДИН РАЗ

                    services.AddSingleton<SymbolLiquidityScanner>();
                    services.AddSingleton<SymbolUniverseBuilder>();
                    services.AddSingleton<SymbolInfoService>(); // ← 🔴 КРИТИЧНО: ДО RiskManager

                    // =====================================================
                    // Independent file-based historical data store +
                    // background loader. Deliberately separate from the
                    // trading universe / SymbolRegistryService — its job
                    // is building up a permanent, portable chart-history
                    // archive (datadb/SYMBOL/TF.json) regardless of what
                    // the strategy is currently trading. Disabled by
                    // default (HistoricalData:Enabled=false) — turn on and
                    // configure Symbols/Timeframes in appsettings.json
                    // when ready to start backfilling.
                    // =====================================================
                    services.AddSingleton<VertexAutoTradeBinance8.Services.HistoricalData.HistoricalDataStore>();
                    services.AddHostedService<HistoricalDataLoaderService>();
                    // On-demand kline fetcher for Web UI symbol requests
                    services.AddSingleton<KlineOnDemandService>();
                    services.AddHostedService(sp => sp.GetRequiredService<KlineOnDemandService>());

                    // ===== SYMBOL REGISTRY =====
                    services.AddSingleton<SymbolRegistryService>();
                    services.AddSingleton<UniverseDryRunFileLogger>();

                    // ===== AI / CORE =====
                    services.AddSingleton<AiSelfLearningService>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.News.NewsMicrostructureGate>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.News.INewsCatalystService, VertexAutoTradeBinance8.Services.News.NewsCatalystService>();
                    services.AddHostedService<VertexAutoTradeBinance8.Services.News.NewsFeedIngestService>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.News.MacroCalendarService>();
                    // Institutional RiskEngine phases 1–5 (HardRisk, Regime, NewsMacro, ML, OI)
                    VertexAutoTrade.RiskEngine.ServiceCollectionExtensions.AddVertexRiskEngine(services);
                    services.Configure<VertexAutoTrade.RiskEngine.Options.HardRiskOptions>(
                        ctx.Configuration.GetSection("RiskEngine:Hard"));
                    services.Configure<VertexAutoTrade.RiskEngine.Options.AntiTiltOptions>(
                        ctx.Configuration.GetSection("RiskEngine:AntiTilt"));
                    services.Configure<VertexAutoTrade.RiskEngine.Options.InstitutionalGateOptions>(
                        ctx.Configuration.GetSection(VertexAutoTrade.RiskEngine.Options.InstitutionalGateOptions.SectionName));
                    // Back-compat: MlGate:EnableMlSkipGate also drives hard reject if Institutional missing
                    services.PostConfigure<VertexAutoTrade.RiskEngine.Options.InstitutionalGateOptions>(o =>
                    {
                        if (!o.EnableMlHardReject && ctx.Configuration.GetValue("MlGate:EnableMlSkipGate", false))
                            o.EnableMlHardReject = true;
                        // The legacy key only fills in when the Settings key is absent;
                        // it used to overwrite Institutional:MlSkipThreshold every time.
                        if (ctx.Configuration["Institutional:MlSkipThreshold"] is null
                            && ctx.Configuration.GetValue<decimal?>("MlGate:SkipThreshold") is decimal thr)
                            o.MlSkipThreshold = thr;
                    });

                    services.AddHostedService(sp => sp.GetRequiredService<VertexAutoTradeBinance8.Services.News.MacroCalendarService>());
                    
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Infra.ISignalBus, VertexAutoTradeBinance8.Services.Infra.InProcessSignalBus>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Infra.SqliteJournalStore>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Entry.ApprovedEntryFileBus>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Entry.IApprovedEntryPublisher>(sp => sp.GetRequiredService<VertexAutoTradeBinance8.Services.Entry.ApprovedEntryFileBus>());
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Entry.IApprovedEntryReader>(sp => sp.GetRequiredService<VertexAutoTradeBinance8.Services.Entry.ApprovedEntryFileBus>());
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Ml.ShadowMlKpiStore>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Ml.ShadowMlGatekeeper>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Learning.MarketDeltaTracker>();
                    services.AddHostedService(sp => sp.GetRequiredService<VertexAutoTradeBinance8.Services.Learning.MarketDeltaTracker>());
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Learning.ICloseContextProvider, VertexAutoTradeBinance8.Services.Learning.CloseContextProvider>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Infra.EmergencyControlService>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Infra.FlattenAllService>();
                    services.AddHostedService<VertexAutoTradeBinance8.Services.Infra.KillFlagWatcherService>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Infra.BinanceTimeSyncService>();
                    services.AddHostedService(sp => sp.GetRequiredService<VertexAutoTradeBinance8.Services.Infra.BinanceTimeSyncService>());
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Learning.ShadowKpiEvaluator>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Risk.BtcVolatilityFilterService>();
                    services.AddHostedService(sp => sp.GetRequiredService<VertexAutoTradeBinance8.Services.Risk.BtcVolatilityFilterService>());
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Risk.DailyDrawdownGuard>();
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Notify.TelegramNotificationService>();
                    services.AddHostedService(sp => sp.GetRequiredService<VertexAutoTradeBinance8.Services.Notify.TelegramNotificationService>());
                    services.AddSingleton<VertexAutoTradeBinance8.Services.Learning.TradeJournalService>();

                    services.AddSingleton<AiMarketRegimeService>();
                    services.AddSingleton<Lazy<MarketDataService>>(sp => new Lazy<MarketDataService>(() => sp.GetRequiredService<MarketDataService>()));
                    services.AddSingleton<EntryTracker>();
                    services.AddSingleton<CooldownGuard>();

                    services.AddSingleton<AiPatternEngineService>();
                    services.AddSingleton<AiCorrelationService>();
                    services.AddSingleton<AiLiquidityClusterService>();
                    services.AddSingleton<AiLeverageService>();
                    services.AddSingleton<AiStopLossOptimizer>();
                    services.AddSingleton<AiRiskScalerV2>();


                    // ===== RISK / EXECUTION =====
                    services.AddSingleton<RiskManager>();          // ← теперь SymbolInfoService уже есть
                    services.AddSingleton<BinanceAlgoOrderService>();
                    services.AddSingleton<OrderExecutor>();
                    services.AddSingleton<BybitOrderExecutor>();
                    services.AddSingleton<OrderCleanerService>();
                    services.AddSingleton<PnLMonitorService>();

                    // ===== STRATEGY =====
                    services.AddSingleton<AdaptiveStrategyService>();
                    services.AddSingleton<StrategyEngine>();
                    services.AddSingleton<SmartRegimeService>();
                    services.AddSingleton<ReverseProbeEngine>();
                    services.AddSingleton<IAccountStateService, AccountStateService>();

                    // ===== STRATEGY v9: MEAN-REVERSION + ROUTER =====
                    // StrategyEngine above is the existing trend-following
                    // engine — untouched. These new pieces add a parallel
                    // mean-reversion strategy plus a thin router that
                    // decides which engine's signals reach the order
                    // pipeline (regime-based auto, or a manual override —
                    // see Strategy:Mode in appsettings.json / the Web UI
                    // toggle for live switching without a restart).
                    services.Configure<MeanReversionOptions>(
                        ctx.Configuration.GetSection("MeanReversion"));
                    services.AddSingleton<MeanReversionEngine>();
                    services.AddSingleton<VertexAutoTradeBinance8.Strategy.StrategyCore.StrategyCoreEngine>();
                    services.Configure<SymbolSelectionOptions>(
                        ctx.Configuration.GetSection("SymbolSelection"));
                    services.Configure<PullbackEntryOptions>(
                        ctx.Configuration.GetSection("Strategy:PullbackEntry"));
                    services.Configure<DcaOptions>(
                        ctx.Configuration.GetSection("Dca"));
                    services.AddSingleton(sp =>
                    {
                        // NOTE: uses "StrategyRouting:Mode", NOT "Strategy:Mode" —
                        // that path is already used by the existing pullback
                        // config (Strategy:Mode="Pullback"), unrelated to this
                        // Auto/StrategyCoreOnly/MeanReversionOnly routing setting.
                        var startupMode = ctx.Configuration["StrategyRouting:Mode"];
                        var parsed = Enum.TryParse<StrategyMode>(startupMode, ignoreCase: true, out var m)
                            ? m
                            : StrategyMode.Auto;
                        return new StrategyModeState(parsed);
                    });
                    services.AddSingleton<StrategyRouter>();


                    // ===== SUPERVISOR / STATE =====
                    services.AddSingleton<PositionSupervisorService>();
                    services.AddSingleton<PositionGuardService>();
                    services.AddSingleton<PositionProtectorService>();
                    services.AddSingleton<TradeStateManager>();
                    services.AddSingleton<EngineStateBuilder>();
                    services.AddSingleton<EngineStateSnapshotService>();

                    services.AddSingleton<DecisionMarkerSink>();
                    services.AddSingleton<DecisionMarkersFileService>();

                    // ===== HOSTED =====
                    services.AddHostedService<SupervisorBootstrapHostedService>();
                    services.AddHostedService<BackgroundMarketScannerService>();
                    services.AddHostedService<DcaService>();
                    services.AddHostedService<TradingWorker>();
                    services.AddHostedService<BinanceUserDataHostedService>();
                    services.AddHostedService<KlineSnapshotLiveSaver>();
                    // Warms 1h/4h/1d for every universe symbol (not just pinned).
                    // Waits on BootGate internally, so it never delays startup.
                    services.AddHostedService<HtfUniverseWarmupService>();
                    // Register as singleton first so OrderExecutor / PSS can inject it
                    services.AddSingleton<MarketDataPushClient>();
                    services.AddHostedService(sp => sp.GetRequiredService<MarketDataPushClient>());
                    services.AddHostedService<DecisionMarkersPersistenceHostedService>();
                    services.AddHostedService<StrategyModeFileWatcher>();



                    // ===== MISC =====
                    services.AddSingleton<ExecutedSignalService>();
                    services.AddSingleton<IDecisionTraceService, DecisionTraceFileService>();
                    services.AddSingleton<IOpenPositionProvider, EngineStateOpenPositionProvider>();


                    services.AddSingleton<OpenPositionSymbolTracker>();
                    services.AddSingleton<IOpenPositionSymbolSource>(
                        sp => sp.GetRequiredService<OpenPositionSymbolTracker>());
                    // DataDbSymbolFeed aggregates: appsettings list + Pinned +
                    // live universe (SymbolRegistryService) + open positions +
                    // seen signals. Registered AFTER all sources it depends on.
                    services.AddSingleton<VertexAutoTradeBinance8.Services.HistoricalData.DataDbSymbolFeed>();


                    services.AddSingleton<IBootGate, BootGate>();

                    services.AddSingleton<IPositionRecoveryService, PositionRecoveryService>();
                    services.AddSingleton<IStrategyPreFilter, StrategyPreFilterService>();




                    services.AddSingleton<SimulatedTradeService>();
                    services.AddSingleton<LiveSignalService>();
                    services.AddSingleton<AiModelSnapshotService>();
                    services.AddSingleton<TradeResultMonitorService>();
              
                    services.AddSingleton<TradeSignalMemoryService>();
                    services.AddSingleton<OrderTracerService>();
                    services.AddSingleton<RecoverLostOrdersService>();
                    services.AddSingleton<ManualPositionHandler>();


                    services.AddSingleton<LiquidityGuardService>();

                    // =====================================================
                    // SmartFlowGuard — Live microstructure layer (additive)
                    // Book / tape-proxy / funding. Fail-open. CORE unchanged.
                    // =====================================================
                    services.Configure<VertexAutoTradeBinance8.Configuration.SmartFlowOptions>(
                        ctx.Configuration.GetSection("SmartFlow"));
                    services.AddSingleton<SmartFlowGuardService>();

                    services.Configure<EngineStateSettings>(ctx.Configuration.GetSection("EngineState"));

                    services.AddSingleton<PredictiveEngineV4ConfirmationService>();


                    services.AddSingleton<AiTimeframeSelectorService>();

                    services.AddSingleton<IOrderDispatcher, OrderDispatcher>();
                    services.AddSingleton<BinanceUserDataSubscriber>();
                    // =====================================================
                    // Funding Rate Service — динамическое отслеживание
                    // funding rate в реальном времени (каждые 60 сек)
                    // =====================================================
                    services.AddSingleton<FundingRateService>();
                    services.AddHostedService(sp => sp.GetRequiredService<FundingRateService>());
                    // =====================================================
                    // Liquidation Risk Engine — pre-trade расчёт цены
                    // ликвидации + real-time мониторинг открытых позиций
                    // =====================================================
                    services.AddSingleton<LiquidationRiskEngine>();
                    services.AddHostedService(sp => sp.GetRequiredService<LiquidationRiskEngine>());
                    // =====================================================
                    // Realtime Momentum Detector — event-driven обнаружение
                    // начала тренда на 1M свечах (без polling задержки)
                    // =====================================================
                    services.AddSingleton<RealtimeMomentumDetector>();


                })
                .Build();

            // =====================================================
            // 3️⃣ RUN
            // =====================================================
            
// Live trade journal: same trade-journal.json as Demo (per SharedData client)
try
{
    var journal = host.Services.GetRequiredService<VertexAutoTradeBinance8.Services.Learning.TradeJournalService>();
    var liveClientId = host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Client:Id"] ?? "client_001";
    VertexAutoTradeBinance8.Services.AiSelfLearningService.LiveTradeJournalHook =
        (symbol, side, entry, exit, qty, realizedPnlUsd, reason, initialRiskPrice) =>
        {
            if (string.IsNullOrWhiteSpace(symbol) || entry <= 0 || exit <= 0)
                return;
            if (qty <= 0 && Math.Abs(realizedPnlUsd) < 0.01m)
                return;

            decimal riskUsd = 0m;
            if (initialRiskPrice > 0 && qty > 0)
                riskUsd = initialRiskPrice * qty;
            decimal r = riskUsd > 0.0000001m ? realizedPnlUsd / riskUsd : 0m;
            if (r > 5m) r = 5m;
            if (r < -5m) r = -5m;

            decimal? sl = null;
            if (initialRiskPrice > 0)
            {
                bool isLong = (side ?? "").Contains("LONG", StringComparison.OrdinalIgnoreCase)
                              || (side ?? "").Equals("Buy", StringComparison.OrdinalIgnoreCase);
                sl = isLong ? entry - initialRiskPrice : entry + initialRiskPrice;
            }

            journal.Append(new VertexAutoTradeBinance8.Services.Learning.TradeJournalEntry
            {
                ClientId = liveClientId,
                Source = "Live",
                Symbol = symbol,
                Side = side,
                EntryPrice = entry,
                ExitPrice = exit,
                Qty = qty,
                Leverage = 0,
                StopLoss = sl,
                RealizedPnl = realizedPnlUsd,
                RealizedR = Math.Round(r, 4),
                InitialRiskPrice = initialRiskPrice,
                CloseReason = reason ?? "",
                OpenedAtUtc = DateTime.UtcNow,
                ClosedAtUtc = DateTime.UtcNow
            });
        };
    try { journal.RebuildMemory(liveClientId); }
    catch (Exception rex) { Console.WriteLine("[SQLITE-TRACE] startup RebuildMemory: " + rex.Message); }
}
catch (Exception ex)
{
    Console.WriteLine("[JOURNAL-LIVE] wire failed: " + ex.Message);
}

await host.RunAsync();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Engine crashed");
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }
}





