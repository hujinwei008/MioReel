using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Aviora.Presentation.Dialogs;
using Aviora.Presentation.Loadings;
using Aviora.Presentation.Toasts;
using MioReel.Core.Abstractions;
using MioReel.Core.Models;
using MioReel.Desktop.Services.Hotkeys;
using MioReel.Desktop.ViewModels;
using MioReel.Infrastructure.Services;
using ReactiveUI.Primitives;

internal static class DiscoveryRegressionTests
{
    public static async Task RunAsync()
    {
        await RunGatewayHttpContractTestsAsync();
        await RunViewModelDiscoveryAndRankingsTestsAsync();
    }

    private static async Task RunGatewayHttpContractTestsAsync()
    {
        await using var server = new DiscoveryGatewayServer();
        var settings = new InMemorySettingsService();
        settings.Update(settings.Current with { GatewayBaseUrl = server.BaseUrl, GatewayToken = "discovery-token" });
        using var http = new HttpClient();
        var service = new GatewayDramaCatalogService(http, settings);

        var boards = await service.GetRankingBoardsAsync();
        Assert(boards.Count == 2
            && boards[0].Id == RankingBoardItem.DefaultBoardId
            && boards[1].Id == "hongguo-app:ai_playlet:ai_playlet_hot_sc"
            && server.LastAuthHeader == "Bearer discovery-token",
            "rankings/boards 携带鉴权并正确解析官方榜单列表");

        var aiRankings = await service.GetRankingsPageAsync("hongguo-app:ai_playlet:ai_playlet_hot_sc", 1, 20);
        Assert(aiRankings.Items.Count == 1
            && aiRankings.Items[0].Category == DramaCategory.AiDrama
            && aiRankings.HasMore
            && server.Paths.Last().Contains("board=hongguo-app%3Aai_playlet%3Aai_playlet_hot_sc", StringComparison.Ordinal),
            "rankings 按 board 前缀推导分类并正确传递分页参数");

        var comicRecs = await service.GetRecommendationsPageAsync(DramaCategory.ComicDrama, 1, 30);
        Assert(comicRecs.Items.Count == 1
            && comicRecs.Items[0].Category == DramaCategory.ComicDrama
            && server.Paths.Last().Contains("genre=comic-drama", StringComparison.Ordinal),
            "recommendations 正确发送 genre 并映射分类");

        var feed1 = await service.GetFeedPageAsync(null, 1, 20);
        Assert(feed1.Items.Count == 1
            && feed1.Scope == "feed_scope_123"
            && feed1.HasMore
            && !server.Paths.Last().Contains("scope=", StringComparison.Ordinal),
            "feed 首屏不传 scope 并保存服务端签发游标");

        var feed2 = await service.GetFeedPageAsync(feed1.Scope, 2, 20);
        Assert(feed2.Items.Count == 1
            && !feed2.HasMore
            && server.Paths.Last().Contains("scope=feed_scope_123", StringComparison.Ordinal),
            "feed 翻页精确回传 scope 并遵循 has_more");

        await service.GetCatalogPageAsync(DramaCategory.RealDrama, CatalogSortMode.Recommend, 1, 20);
        Assert(server.Paths.Last().Contains("sort=recommend", StringComparison.Ordinal), "catalog 推荐模式携带 sort=recommend");
        await service.GetCatalogPageAsync(DramaCategory.RealDrama, CatalogSortMode.Hot, 1, 20);
        Assert(server.Paths.Last().Contains("sort=hot", StringComparison.Ordinal), "catalog 最热模式携带 sort=hot");
        await service.GetCatalogPageAsync(DramaCategory.RealDrama, CatalogSortMode.AllCatalog, 1, 20);
        Assert(!server.Paths.Last().Contains("sort=", StringComparison.Ordinal), "catalog 全量模式不附加 sort 参数");

        server.Legacy404Mode = true;
        var fallbackFeed = await service.GetFeedPageAsync(null, 1, 20);
        var fallbackRec = await service.GetRecommendationsPageAsync(DramaCategory.RealDrama, 1, 20);
        var fallbackBoards = await service.GetRankingBoardsAsync();
        var fallbackRankings = await service.GetRankingsPageAsync("hongguo-app:human:human_hot_sc", 1, 20);
        Assert(fallbackFeed.Items.Count == 1
            && fallbackRec.Items.Count == 1
            && fallbackBoards.Count == 4
            && fallbackRankings.Items.Count == 1
            && server.Paths[^1].Contains("/api/v1/catalog?category=real-drama&sort=hot", StringComparison.Ordinal),
            "旧版网关返回 HTTP 404 时平滑降级至 catalog 接口与默认榜单");

        server.ForceUnauthorized = true;
        GatewayException? authEx = null;
        try { await service.GetFeedPageAsync(null, 1, 20); }
        catch (GatewayException ex) { authEx = ex; }
        Assert(authEx is { FailureKind: GatewayFailureKind.Unauthorized }, "HTTP 401 鉴权失败不触发降级并保留错误类型");
    }

    private static async Task RunViewModelDiscoveryAndRankingsTestsAsync()
    {
        var stub = new DiscoveryStub();
        var vm = CreateViewModel(stub);
        await WaitUntil(() => !vm.IsLoadingCatalog);

        Assert(vm.SelectedSortMode == CatalogSortMode.Recommend
            && stub.Calls.Any(x => x == "feed:1:")
            && stub.Calls.Any(x => x == "feed:2:scope-v1"),
            "片库默认以全部+推荐启动并透传 feed scope 游标完成首屏预取");

        await vm.RefreshCatalogCommand.Execute().ToTask();
        Assert(stub.Calls.Contains("feed:1:") && vm.ExploreCards.Count >= 2, "刷新推荐流清空旧 scope 从第 1 页重新签发");

        await vm.SelectCategoryCommand.Execute(DramaCategory.RealDrama).ToTask();
        Assert(stub.Calls.Any(x => x == "rec:RealDrama:1"), "推荐模式下切换子分类走分类型推荐接口");

        await vm.SelectSortModeCommand.Execute(CatalogSortMode.Hot).ToTask();
        Assert(stub.Calls.Any(x => x == "cat:RealDrama:Hot:1"), "切换最热模式请求 catalog sort=hot");

        await vm.SelectSortModeCommand.Execute(CatalogSortMode.AllCatalog).ToTask();
        Assert(stub.Calls.Any(x => x == "cat:RealDrama:AllCatalog:1"), "切换全量片库模式请求无 sort 参数的 catalog");

        vm.CurrentSection = NavSection.Rankings;
        await WaitUntil(() => !vm.IsLoadingRankings && !vm.IsLoadingMoreRankings && vm.RankingCards.Count == 48);
        Assert(vm.RankingBoards.Count == 2
            && vm.SelectedRankingBoard?.Id == RankingBoardItem.DefaultBoardId
            && vm.RankingCards[0].RankLabel == "TOP 1"
            && vm.RankingCards[1].RankLabel == "TOP 2"
            && vm.RankingCards[2].RankLabel == "TOP 3"
            && vm.RankingCards[3].RankLabel == "#4",
            "切换到热播榜自动加载官方榜单并生成连续排名角标");

        await vm.LoadMoreRankingsCommand.Execute().ToTask();
        Assert(vm.RankingCards.Count == 49 && vm.RankingCards[48].RankLabel == "#49"
            && vm.RankingRows.SelectMany(r => r.Items).SequenceEqual(vm.RankingCards),
            "榜单分页去重追加且行集合与卡片一致");

        stub.SimulateStaleBoardOnce = true;
        await vm.SelectRankingBoardCommand.Execute(vm.RankingBoards[1]).ToTask();
        await WaitUntil(() => !vm.IsLoadingRankings);
        Assert(stub.BoardFetchCount >= 2
            && vm.SelectedRankingBoard?.Id == "hongguo-app:human:human_hot_sc"
            && vm.RankingCards.Count == 1
            && vm.RankingCards[0].Title == "真人榜剧目1",
            "榜单返回 40001 配置过期时自动刷新榜单列表并恢复展示");
    }

    private static MainWindowViewModel CreateViewModel(IDramaCatalogService source)
    {
        var history = new InMemoryHistoryService();
        var settings = new InMemorySettingsService();
        var toast = DispatchProxy.Create<IToastService, NoopProxy>();
        var player = new PlayerViewModel(source, new StubProxy(), history, settings, toast);
        return new MainWindowViewModel(
            source,
            history,
            new InMemoryDownloadService(),
            settings,
            DispatchProxy.Create<IDialogService, NoopProxy>(),
            DispatchProxy.Create<ILoadingService, NoopProxy>(),
            toast,
            new NullGlobalHotkeyService("test"),
            player,
            new StubAuthService(),
            new StubHistorySyncService());
    }

    private sealed class StubAuthService : IAuthService
    {
        public UserProfile? CurrentUser => null;
        public string? AccessToken => null;
        public bool IsSignedIn => false;
        public event Action? AuthStateChanged { add { } remove { } }
        public Task<AuthResult> LoginAsync(string username, string password, CancellationToken ct = default) =>
            Task.FromResult(new AuthResult("token", new UserProfile(username, username, null, DateTimeOffset.UtcNow)));
        public Task<AuthResult> RegisterAsync(string username, string password, CancellationToken ct = default) =>
            Task.FromResult(new AuthResult("token", new UserProfile(username, username, null, DateTimeOffset.UtcNow)));
        public Task RestoreAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void SignOut() { }
    }

    private sealed class StubHistorySyncService : IHistorySyncService
    {
        public bool IsEnabled => false;
        public Task<HistorySyncResult> UploadAllAsync(IReadOnlyList<HistoryRecord> local, CancellationToken ct = default) =>
            Task.FromResult(new HistorySyncResult(local, DateTimeOffset.UtcNow));
        public Task<HistorySyncResult> DownloadAllAsync(CancellationToken ct = default) =>
            Task.FromResult(new HistorySyncResult([], DateTimeOffset.UtcNow));
        public Task PushOneAsync(HistoryRecord record, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveOneAsync(string seriesId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAllAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static void Assert(bool condition, string description)
    {
        if (!condition) throw new Exception("FAIL: " + description);
        Console.WriteLine("PASS: " + description);
    }

    private sealed class StubProxy : IMediaStreamProxyService
    {
        public Task<Uri> PreparePlayableUriAsync(ResolvedStreamInfo stream, CancellationToken ct = default) => throw new NotSupportedException();
        public void ReleaseSession(Uri? uri) { }
        public void Dispose() { }
    }

    private sealed class DiscoveryStub : IDramaCatalogService
    {
        public List<string> Calls { get; } = [];
        public int BoardFetchCount { get; private set; }
        public bool SimulateStaleBoardOnce { get; set; }
        public bool IsLastRequestLive => true;

        public Task<CatalogPageResult> GetCatalogPageAsync(DramaCategory category, int page = 1, int limit = 40, CancellationToken ct = default) =>
            GetCatalogPageAsync(category, CatalogSortMode.AllCatalog, page, limit, ct);

        public Task<CatalogPageResult> GetCatalogPageAsync(DramaCategory category, CatalogSortMode sort, int page = 1, int limit = 40, CancellationToken ct = default)
        {
            Calls.Add($"cat:{category}:{sort}:{page}");
            return Task.FromResult(new CatalogPageResult([MakeDrama($"cat-{category}-{sort}-{page}", $"{category}-{sort}-{page}", category)], false, true));
        }

        public Task<CatalogPageResult> GetFeedPageAsync(string? scope = null, int page = 1, int limit = 40, CancellationToken ct = default)
        {
            Calls.Add($"feed:{page}:{scope}");
            var items = page == 1
                ? Enumerable.Range(1, 30).Select(i => MakeDrama($"feed-p1-{i}", $"推荐剧{i}", DramaCategory.All)).ToList()
                : Enumerable.Range(31, 20).Select(i => MakeDrama($"feed-p2-{i}", $"推荐剧{i}", DramaCategory.All)).ToList();
            return Task.FromResult(new CatalogPageResult(items, page == 1, true, "scope-v1"));
        }

        public Task<CatalogPageResult> GetRecommendationsPageAsync(DramaCategory genre, int page = 1, int limit = 40, CancellationToken ct = default)
        {
            Calls.Add($"rec:{genre}:{page}");
            return Task.FromResult(new CatalogPageResult([MakeDrama($"rec-{genre}-{page}", $"分类推荐-{genre}", genre)], false, true));
        }

        public Task<IReadOnlyList<RankingBoardItem>> GetRankingBoardsAsync(CancellationToken ct = default)
        {
            BoardFetchCount++;
            return Task.FromResult<IReadOnlyList<RankingBoardItem>>([
                new(RankingBoardItem.DefaultBoardId, "热播榜", "每日更新"),
                new("hongguo-app:human:human_hot_sc", "真人剧·热播榜", "每日更新")
            ]);
        }

        public Task<CatalogPageResult> GetRankingsPageAsync(string? board = null, int page = 1, int limit = 40, CancellationToken ct = default)
        {
            Calls.Add($"rank:{board}:{page}");
            if (SimulateStaleBoardOnce)
            {
                SimulateStaleBoardOnce = false;
                throw new GatewayException("官方榜单配置已更新，请刷新榜单列表", errorCode: 40001);
            }

            if (board == "hongguo-app:human:human_hot_sc")
            {
                return Task.FromResult(new CatalogPageResult([MakeDrama("human-1", "真人榜剧目1", DramaCategory.RealDrama)], false, true));
            }

            if (page == 1)
            {
                var p1 = Enumerable.Range(1, 48)
                    .Select(i => MakeDrama($"rank-{i}", $"榜{i}剧", DramaCategory.All))
                    .ToList();
                return Task.FromResult(new CatalogPageResult(p1, true, true));
            }

            return Task.FromResult(new CatalogPageResult([
                MakeDrama("rank-48", "榜48剧", DramaCategory.All),
                MakeDrama("rank-49", "榜49剧", DramaCategory.All)
            ], false, true));
        }

        public Task<IReadOnlyList<DramaItem>> GetCatalogAsync(DramaCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DramaItem>> SearchAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<EpisodeItem>> GetEpisodesAsync(string seriesId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResolvedStreamInfo> ResolveEpisodeAsync(string seriesId, int episodeNo, int quality = 1080, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GatewayHealthResult> TestConnectionAsync(string gatewayBaseUrl, CancellationToken ct = default) => throw new NotSupportedException();

        private static DramaItem MakeDrama(string id, string title, DramaCategory category) =>
            new(id, title, "", 10, "全10集", "简介", ["都市"], "2026", category, "#000000", "#FFFFFF");
    }

    private sealed class DiscoveryGatewayServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public string BaseUrl { get; }
        public string? LastAuthHeader { get; private set; }
        public List<string> Paths { get; } = [];
        public bool Legacy404Mode { get; set; }
        public bool ForceUnauthorized { get; set; }

        public DiscoveryGatewayServer()
        {
            using var sock = new TcpListener(IPAddress.Loopback, 0);
            sock.Start();
            var port = ((IPEndPoint)sock.LocalEndpoint).Port;
            sock.Stop();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }

                LastAuthHeader = ctx.Request.Headers["Authorization"];
                var rawUrl = ctx.Request.RawUrl ?? "";
                Paths.Add(rawUrl);

                if (ForceUnauthorized)
                {
                    ctx.Response.StatusCode = 401;
                    ctx.Response.Close();
                    continue;
                }

                var path = ctx.Request.Url?.AbsolutePath ?? "";
                if (Legacy404Mode && path is "/api/v1/feed" or "/api/v1/recommendations" or "/api/v1/rankings/boards" or "/api/v1/rankings")
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    continue;
                }

                var body = path switch
                {
                    "/api/v1/rankings/boards" => """{"code":0,"message":"ok","request_id":"req-b","data":{"items":[{"id":"hongguo-app:all:ranklist_hot_sc","name":"热播榜","description":"每日更新","source":"hongguo"},{"id":"hongguo-app:ai_playlet:ai_playlet_hot_sc","name":"AI剧·AI热播榜","description":"每日更新","source":"hongguo"}]}}""",
                    "/api/v1/rankings" => """{"code":0,"message":"ok","request_id":"req-r","data":{"page":1,"page_count":99,"total":1,"list":[{"series_id":"7701","title":"AI热剧","cover":"","episode_count":40,"remark":"全40集","intro":"简介","tags":["AI"],"year":""}]}}""",
                    "/api/v1/recommendations" => """{"code":0,"message":"ok","request_id":"req-rec","data":{"page":1,"page_count":1,"total":1,"list":[{"series_id":"7702","title":"漫剧推荐","cover":"","episode_count":30,"remark":"全30集","intro":"简介","tags":["漫剧"],"year":""}]}}""",
                    "/api/v1/feed" => (ctx.Request.QueryString["page"] ?? "1") == "1"
                        ? """{"code":0,"message":"ok","request_id":"req-f1","data":{"page":1,"page_count":99,"has_more":true,"scope":"feed_scope_123","total":1,"list":[{"series_id":"7703","title":"推荐流1","cover":"","episode_count":50,"remark":"全50集","intro":"简介","tags":[],"year":""}]}}"""
                        : """{"code":0,"message":"ok","request_id":"req-f2","data":{"page":2,"page_count":2,"has_more":false,"scope":"feed_scope_123","total":1,"list":[{"series_id":"7704","title":"推荐流2","cover":"","episode_count":50,"remark":"全50集","intro":"简介","tags":[],"year":""}]}}""",
                    "/api/v1/catalog" => """{"code":0,"message":"ok","request_id":"req-c","data":{"page":1,"page_count":1,"total":1,"list":[{"series_id":"7705","title":"片库兜底","cover":"","episode_count":20,"remark":"全20集","intro":"简介","tags":[],"year":""}]}}""",
                    _ => """{"code":40401,"message":"not found","request_id":"req-404","data":null}"""
                };

                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }
}
