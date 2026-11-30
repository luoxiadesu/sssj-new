using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SssjServer.Core;

/// <summary>
/// HTTP 引导服务（替代 tools/bootstrap_server.py，无 ASP.NET Core，用原生 TcpListener 手写 HTTP/1.1）。
/// 端点：
///   GET  /serverlist?platform=&version=&device=  → 服务器列表（state=1）
///   GET  /getstate?id=N                           → {"state":1}
///   POST /checkupdate（GET 同样返回）              → msg="0"、buildversion=0（让客户端跳过资源更新）
///   POST /uploadclientip                          → {"ret":0}
///   其它路径 → 404 {}
/// 每个请求都打日志（方法/路径/query/POST body），是开发期的核心反馈循环。
/// </summary>
public sealed class BootstrapHttpServer
{
    private readonly ServerOptions _options;
    private readonly AssetManifest _manifest;

    public BootstrapHttpServer(ServerOptions options)
    {
        _options = options;
        _manifest = new AssetManifest(options.AssetDirectory);
    }

    /// <summary>
    /// 本次要下发的资源清单版本。
    ///
    /// <para><c>--asset-build-version auto</c> 时**每次现读** <c>version.data</c>
    /// ⇒ 与清单在结构上不可能不一致，发布热更补丁**无需重启服务端**
    /// （见 <see cref="AssetManifest"/> 的类注释：手写死版本号是热更新的第一号陷阱）。</para>
    /// </summary>
    private int EffectiveBuildVersion =>
        _options.AssetBuildVersionAuto ? _manifest.ReadBuildVersion() : _options.AssetBuildVersion;

    public async Task RunAsync(CancellationToken ct)
    {
        var bind = _options.BindAddress == "0.0.0.0" || string.IsNullOrEmpty(_options.BindAddress)
            ? IPAddress.Any
            : IPAddress.Parse(_options.BindAddress);

        var listener = new TcpListener(bind, _options.HttpPort);
        listener.Start();
        Log.Info($"[http] 引导服务监听 {_options.BindAddress}:{_options.HttpPort}");

        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient tcp;
                try
                {
                    tcp = await listener.AcceptTcpClientAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    continue;
                }

                _ = Task.Run(() => HandleConnectionAsync(tcp), CancellationToken.None);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleConnectionAsync(TcpClient tcp)
    {
        using (tcp)
        using (var stream = tcp.GetStream())
        {
            try
            {
                var buffer = new List<byte>();
                var req = await ReadRequestAsync(stream, buffer, readBody: true);
                if (req == null)
                    return;

                LogRequest(req);

                // ★ 资源文件走**流式**发送（不把整个文件读进内存），见 TryResolveAssetPath / WriteFileResponseAsync。
                //   起因（第七轮实测）：148 MB 的 APK 用 File.ReadAllBytes 会把整份读进堆，
                //   撞上 systemd 的 MemoryHigh=768M ⇒ 内核持续回收并**节流进程**
                //   （cgroup memory.events 的 high 计数飙到 3968）⇒ 下载速度从
                //   11 MB/s 掉到 ~480 KB/s。流式发送后内存占用与文件大小无关。
                if (TryResolveAssetPath(req.Path, out var full, out var deny))
                {
                    if (deny is not null)
                    {
                        await WriteResponseAsync(stream, deny.Value.Status, deny.Value.StatusText,
                                                 deny.Value.Body, deny.Value.ContentType);
                        return;
                    }
                    await WriteFileResponseAsync(stream, full!);
                    return;
                }

                var (status, statusText, body, contentType) = Route(req);
                await WriteResponseAsync(stream, status, statusText, body, contentType);
            }
            catch (Exception e)
            {
                Log.Warn($"[http] 连接处理异常: {e.Message}");
            }
        }
    }

    /// <summary>默认响应类型：引导接口全是 JSON，只有 /notice.html 是 text/html。</summary>
    private const string JsonContentType = "application/json; charset=utf-8";

    private static readonly JsonSerializerOptions RelaxedJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private (int Status, string StatusText, byte[] Body, string ContentType) Route(HttpRequest req)
    {
        // 用 UnsafeRelaxedJsonEscaping 输出 UTF-8 原文而不是 \uXXXX：
        // 客户端这几个接口都是 C# 侧解析（Newtonsoft / SimpleJson），两种写法都能解，
        // 但原文让 `curl http://127.0.0.1:8080/notice.txt` 直接可读，排障省事。
        // 注意这与 LuaCallRouter.ClientJson 的理由不同 —— 那里是**必须**，
        // 因为 Lua 的 Json.Decode（Json.lua:252）根本不认 \u 转义。
        byte[] Json(JsonObject o) => Encoding.UTF8.GetBytes(o.ToJsonString(RelaxedJson));

        switch (req.Path)
        {
            case "/serverlist":
            {
                var list = new JsonObject
                {
                    ["id"] = _options.ServerId,
                    ["ip"] = _options.GateHost,
                    ["port"] = new JsonArray(_options.GatePort),
                    ["aid"] = _options.Aid,
                    ["sid"] = _options.Sid,
                    ["name"] = _options.ServerName,
                    ["state"] = 1,
                    ["flag"] = "",
                };
                var root = new JsonObject
                {
                    ["level"] = 1,
                    ["serverlist"] = new JsonArray(list),
                };
                return (200, "OK", Json(root), JsonContentType);
            }

            case "/getstate":
            {
                int id = req.Query.TryGetValue("id", out var idStr)
                    && int.TryParse(idStr, out var parsed) ? parsed : 1;
                var root = new JsonObject { ["state"] = 1, ["id"] = id };
                return (200, "OK", Json(root), JsonContentType);
            }

            case "/checkupdate":
                return (200, "OK", Json(CheckUpdate()), JsonContentType);

            case "/uploadclientip":
                return (200, "OK", Json(new JsonObject { ["ret"] = 0 }), JsonContentType);

            // ---- 公告：两条**纯 HTTP**链路，与 TCP / pf 完全无关 ----
            //
            // ① GET {updateUrl}notice.txt —— banner / 活动 / 新闻 / 登录公告的数据源。
            //    取证：extracted/lua/NoticeCommon.lua:16 默认
            //    http://gcg2notice.ks3-cn-beijing.ksyun.com/notice.txt，:18..21 改用
            //    Game.Dir.GetBaseUpdateUrl() .. "notice.txt"，:32..36 追加 ?rnd=<random>。
            //    而 tools/patch_apk.py:36 把 envir.json 的 updateUrl 设成 http://<host>:<port>/，
            //    所以它落在本服务上。反序列化目标是 NoticeHelper.Notice（Newtonsoft，RVA 0x18133C4）。
            // ② GET {notice} —— 主界面公告由 UniWebView 直接 Load 的网页。
            //    取证：UI_Notice.lua:193 `self.uniwebview:Load(string.format("%s?%d",
            //    Game.ServerList.GetNoticeUrl(), os.time()))`；patch_apk.py:38 写的是 base + "/notice.html"。
            //
            // 不实现这两条不会崩，只是公告面板空白 —— 之前实测面板里显示一个字面的 "{}"，
            // 就是 404 分支回的空 JSON 被 UniWebView 当网页正文渲染了。
            case "/notice.txt":
                return (200, "OK", Json(Notice()), JsonContentType);

            case "/notice.html":
                return (200, "OK", Encoding.UTF8.GetBytes(NoticeHtml()), "text/html; charset=utf-8");

            default:
            {
                // ★ 资源下发（客户端拉 {updateUrl}Bundles/<bundle 名>，
                //   Game.Dir.update RVA 0x1E8EFE8 = baseUpdateUrl + "Bundles" + "/"；
                //   清单本身走 {updateUrl}Bundles/version.data?time=<rand>，0x1531578）
                //   **已在 HandleConnectionAsync 里被流式分支提前处理**，不会走到这里。
                //   ⇒ 落到这里的就是真正未实现的路径。
                Log.Warn($"[http] 未处理 {req.Method} {req.Path}");
                return (404, "Not Found", Json(new JsonObject()), JsonContentType);
            }
        }
    }

    private const string NoticeTitle = "更新公告";
    private const string NoticeCredit = "制作人：SteveS，勿擅自转发";
    private static readonly (string Date, string[] Changes)[] UpdateHistory =
    [
        ("2026-11-30",
        [
            "「出击 → 往期活动」新增第 1～15 期回放。可重温剧情、挑战关卡并完成活动任务。",
            "游戏内悬浮按钮新增「护肝」。支持往期活动免体力、部分普通 ACT 重刷活动币倍率和一键领取往期任务奖励。",
            "「悬赏锻炼」的 12 类材料关、共 72 个难度新增「扫荡」。已解锁的难度可直接扫荡，首次扫荡算通关。",
        ]),
        ("2026-11-29",
        [
            "「出击 → 往期活动」新增「同胡客栈」「竞斗圆舞」「第三条仪规」「马戏团童话」，可重温剧情并继续挑战。",
        ]),
        ("2026-11-28",
        [
            "修复「佣兵赌注」终关后的界面和整轮结算。本周已全通但尚未结算的存档可重新进入活动补结算。",
        ]),
        ("2026-11-15",
        [
            "修复正常模式创建新档后可能无法再次进入的问题。旧版存档（_）可以从启动页的「存档管理」直接进入，原角色、昵称和进度会保留。",
            "修复新档首次抽卡引导偶尔消失的问题，补齐初始艾琳。通关主线 1-5 后可收到艾琳的终端消息，继续好感剧情。",
            "修复武器未达到当前等级上限时无法突破的问题。材料和晶币足够即可按原规则突破，提升等级上限及适用的固定技能。",
            "手机版 GM 面板恢复原图标入口，按七个分类提供 101 项简体中文单机操作。",
            "新增指定编队技能提升、武器等级与技能调整、零件词条查询与自定义，以及双词条覆写开关。",
            "补齐道具、活动、咖啡馆和宠物操作，可批量领取指定活动成就奖励、刷新咖啡馆随机事件，并向当前存档发送带普通道具附件的测试邮件。",
            "合入 ARM64 版 Unity 内存分配器兼容补丁。16 KB 内存页设备在启动页出现前退出的问题仍待解决。",
        ]),
        ("2026-11-14",
        [
            "重做「GM 修改」面板。资源、角色与装备、主线、咖啡馆分为四栏。点选功能可查看用途，修改前会请你确认，保存后会显示结果。",
            "修复「电子世界大冒险」ACT 关卡漏发固定代币的问题。首次和重复通关都会按关卡配置发放技能代币、商店代币。",
            "修复卡萝和唯的绮想誓约卡在第一章的问题。看完当前章节会保存进度，回看其他章节不会改变进度。",
            "打开绮想誓约时会定位到当前阶段，卡面碎片按实际任务进度显示解锁状态。",
            "手机版断网后也可以进入游戏。",
            "修复制作咖啡后出现黑屏的问题，制作完成会自动返回咖啡馆。",
            "在晶币商店的「军需换购」可免费领取紫色和金色武器零件自选箱，商店刷新后会补货。",
            "「暗影尖兵」第一期常驻开放。通关主线困难 8-12 后解锁，可挑战三档难度。",
            "修复电池无法使用的问题。可在仓库或电量补充界面使用，三种电池分别恢复 10、30、60 点电量。",
        ]),
        ("2026-11-12",
        [
            "手机版恢复晶币和体力购买。",
            "模块校准可以抽到相同词条，确认采用后会保留每个槽位的结果。",
            "修复更换头像框后，一刷新就切回旧头像框的问题。",
            "修复「电子世界大冒险」领奖、战败结算、技能升级和退出返电时的存档问题。",
            "修复部分设备在选择游玩方式后，显示「准备完成」时退出的问题。",
        ]),
        ("2026-11-11",
        [
            "个人资料可免费领取 77 项装扮。十面妆造可免费领取 27 套服装。",
            "咖啡馆家具商店可免费补齐 21 套主题家具，已有家具也算在内。",
            "百科可免费解锁 467 段旧活动剧情。已获得的武器、插画、Live2D 和音乐会补进图鉴。",
            "修复「电子世界大冒险」进不了关的问题。通关困难 10-12 后可开启第 16 章挑战。",
            "修复角色同调进度、库存「开启十个」和十面妆造购买问题。",
            "修复活跃点数无法获得的问题。每日可在北京时间 11:00–14:00、18:00–20:00 各领 30 电量。",
            "手机启动页新增免责声明，可打开作者原帖。",
        ]),
        ("2026-11-10",
        [
            "手机启动页可重新加载资源包，保留现有存档。修复部分下载目录中的资源包选中后无法导入的问题。",
            "新资源包替换了部分卡面和 Live2D 图片，画面更清晰。",
            "修复手机新手教程卡在制作咖啡的问题。部分背景、主城主题和表情可在常驻商店购买。",
        ]),
        ("2026-11-09",
        [
            "修复部分角色卡卡在 60 级和模块校准提示材料不足的问题。",
            "进过一次咖啡馆后，离店期间也会继续售卖已备好的咖啡，回店时结算。",
            "修复咖啡馆升级扣费、宠物任务和图鉴领奖，补齐员工技能的收益加成。",
        ]),
        ("2026-11-08", ["电脑版修复晶币和体力无法购买的问题。"]),
        ("2026-10-29", ["摸头次数调整为每 5 秒恢复 1 次，达到次数上限后停止恢复。"]),
    ];

    /// <summary><c>notice.txt</c> 使用原 NoticeHelper 字段，登录公告列表留空。</summary>
    private static JsonObject Notice()
    {
        JsonObject Item(int id, string title, string content) => new()
        {
            ["ID"] = id,
            ["forceShow"] = 0,
            ["priority"] = id,
            ["date"] = UpdateHistory[0].Date,
            ["title"] = title,
            ["content"] = content,
            ["startTime"] = "2000-01-01T00:00:00",
            ["endTime"] = "2099-01-01T00:00:00",
        };

        return new JsonObject
        {
            ["bannerLoopTime"] = 5,
            ["banners"] = new JsonArray(),
            ["notices"] = new JsonArray(Item(1, NoticeTitle, NoticeCredit + "\n\n" +
                string.Join("\n\n", UpdateHistory.Select(update => update.Date + "\n" +
                    string.Join("\n", update.Changes.Select(change => "• " + change)))))),
            ["activity"] = new JsonArray(),
            ["news"] = new JsonArray(),
            ["LoginNotice"] = new JsonArray(),
        };
    }

    /// <summary>主界面公告网页。</summary>
    private static string NoticeHtml()
    {
        var sections = new StringBuilder();
        foreach (var (date, changes) in UpdateHistory)
        {
            sections.Append("<section><h2>").Append(WebUtility.HtmlEncode(date)).Append("</h2><ul>");
            foreach (string change in changes)
                sections.Append("<li>").Append(WebUtility.HtmlEncode(change)).Append("</li>");
            sections.Append("</ul></section>");
        }

        return $$"""
        <!DOCTYPE html>
        <html lang="zh-CN"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{{NoticeTitle}}</title>
        <style>
          body{margin:0;background:#f4f6f9;color:#2b3038;
               font:16px/1.65 -apple-system,"PingFang SC","Microsoft YaHei",sans-serif}
          main{max-width:48rem;margin:0 auto;padding:16px}
          h1{font-size:22px;margin:0 0 12px;color:#17649e}
          section{padding:12px 16px;margin-bottom:10px;background:#fff;border-radius:8px}
          h2{font-size:17px;margin:0 0 6px}
          ul{margin:0;padding-left:1.25em}
          li+li{margin-top:4px}
          footer{font-size:13px;color:#606a79;margin-top:12px}
        </style></head><body>
        <main><h1>{{NoticeTitle}}</h1>
        {{sections}}
        <footer>{{NoticeCredit}}</footer></main>
        </body></html>
        """;
    }

    /// <summary>
    /// <c>POST /checkupdate</c> 的应答。
    ///
    /// <para><b>★★ 两个字段的语义（最容易搞反的一处）</b></para>
    /// <list type="bullet">
    ///   <item><c>msg</c> 必须是字符串 <c>"0"</c> —— 它表示「**本次请求成功**」，
    ///     <b>不是</b>「无更新」。取证：<c>0x1F546EC String.op_Equality(msg, "0")</c>
    ///     → <c>0x1F546F0 tbz</c>，不等就跳失败路径、0.2s 后换下一个 URL 无限重试。</item>
    ///   <item><c>urllist.buildversion</c> 才是「要不要更新」的开关：
    ///     <c>0x1F548C0 ldr w8,[x20,#0x30]</c> + <c>0x1F548C4 cbnz</c> ——
    ///     <b>0 ⇒ 打日志 <c>"buildversion is 0. dont update"</c> 并跳过整个资源更新</b>；
    ///     非 0 ⇒ 进下载流程。</item>
    /// </list>
    ///
    /// ★ <c>urllist.updateurl</c> 会被客户端 <c>ClearUrl</c>+<c>AddUrl</c>
    /// （<c>0x1F54734</c> / <c>0x1F547BC</c>）**覆盖** <c>envir.json</c> 里的 <c>updateUrl</c>，
    /// 成为后续所有资源下载的 base ⇒ 这里必须给出可达地址且**末尾带 /**
    /// （客户端拼接是纯 <c>Concat</c>，不补斜杠）。
    ///
    /// 只有 4 个字段被真正读取（<c>msg</c> / <c>urllist</c> / <c>updateurl</c> /
    /// <c>buildversion</c>），其余 6 个保留为空即可。
    /// </summary>
    private JsonObject CheckUpdate()
    {
        int buildVersion = EffectiveBuildVersion;
        bool serveAssets = !string.IsNullOrEmpty(_options.AssetDirectory) && buildVersion != 0;
        if (!serveAssets)
            return NoUpdate();

        string baseUrl = $"http://{_options.GateHost}:{_options.HttpPort}/";
        var rsp = NoUpdate();
        var url = (JsonObject)rsp["urllist"]!;
        url["buildversion"] = buildVersion;
        url["updatever"] = buildVersion.ToString();
        url["updateurl"] = new JsonArray { baseUrl };
        Log.Info($"[http] checkupdate → 有更新：buildversion={buildVersion}" +
                 (_options.AssetBuildVersionAuto ? "（auto，现读清单）" : "") +
                 $"、updateurl={baseUrl}（资源目录 {_options.AssetDirectory}）");
        return rsp;
    }

    /// <summary>
    /// 尝试把 <c>/Bundles/&lt;相对路径&gt;</c> 映射到 <c>{AssetDirectory}/&lt;相对路径&gt;</c>。
    /// 不是资源请求（或未配置资源目录）返回 null，由调用方走 404。
    ///
    /// <para>★ 三个必须处理的细节</para>
    /// <list type="number">
    ///   <item>客户端会在清单 URL 后加 <c>?time=&lt;rand&gt;</c>（<c>0x1531578</c>）
    ///     —— query 已由 <c>HttpRequest</c> 拆掉，这里拿到的 <c>path</c> 是干净的。</item>
    ///   <item>**必须防目录穿越**：路径里含 <c>..</c> 一律拒绝（回 403）。
    ///     ★ 实测：裸 <c>..</c> 被这里挡住（<c>curl --path-as-is</c> 验证，普通 curl 会
    ///     自己规范化路径所以看不到）；URL 编码形式 <c>%2e%2e%2f</c> 因为**本服务不做
    ///     URL 解码**而拿不到文件（落到 404）。
    ///     ⇒ 不解码是安全的，且**不会漏掉正常资源**：全部
    ///     5150 个 <c>abinfo</c> 名 + 5138 个 <c>bundles</c> 名经程序化校验
    ///     **零个**含非 <c>[A-Za-z0-9_./()-]</c> 字符（无空格、无中文、无需转义）。</item>
    ///   <item>客户端**串行下载、无 Range 续传**，所以这里不实现 206；
    ///     但 <c>Accept-Ranges: none</c> 也不必声明（客户端不看）。</item>
    /// </list>
    ///
    /// <para>★★ 第七轮改成「只解析路径、不读内容」：内容由
    /// <see cref="WriteFileResponseAsync"/> **流式**写出。理由见
    /// <c>HandleConnectionAsync</c> 里的注释（`File.ReadAllBytes` 撞 cgroup
    /// `MemoryHigh` 会让大文件下载被内核节流到 ~480 KB/s）。</para>
    /// </summary>
    /// <param name="full">解析出的磁盘绝对路径（仅当返回 true 且 deny 为 null 时有效）。</param>
    /// <param name="deny">403/404 等需要直接回给客户端的响应；为 null 表示可以发文件。</param>
    /// <returns>是否是资源请求（false = 交给 <see cref="Route"/> 处理）。</returns>
    private bool TryResolveAssetPath(
        string path,
        out string? full,
        out (int Status, string StatusText, byte[] Body, string ContentType)? deny)
    {
        full = null;
        deny = null;

        if (string.IsNullOrEmpty(_options.AssetDirectory))
            return false;
        const string prefix = "/Bundles/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        string rel = path.Substring(prefix.Length);
        if (rel.Length == 0 || rel.Contains("..", StringComparison.Ordinal))
        {
            Log.Warn($"[http] 拒绝可疑资源路径 {path}");
            deny = (403, "Forbidden", Array.Empty<byte>(), "application/octet-stream");
            return true;
        }

        string candidate = Path.Combine(_options.AssetDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(candidate))
        {
            // ★ 这条日志是验收时的关键判据：客户端拉了我们没有的文件
            Log.Warn($"[http] 资源不存在 {rel}（找 {candidate}）");
            deny = (404, "Not Found", Array.Empty<byte>(), "application/octet-stream");
            return true;
        }

        full = candidate;
        return true;
    }

    /// <summary>
    /// 流式发送一个资源文件：先写头（含准确的 <c>Content-Length</c>），再用固定大小的
    /// 缓冲区把文件内容拷到 socket。**内存占用与文件大小无关**（常数 80 KB）。
    ///
    /// <para>★ 为什么不用 <c>File.ReadAllBytes</c>（第七轮实测的坑）：
    /// 148 MB 的 APK 会一次性进堆，撞上 <c>systemd</c> 的 <c>MemoryHigh=768M</c>
    /// ⇒ 内核持续回收 + 节流（<c>memory.events</c> 的 <c>high</c> 计数到 3968）
    /// ⇒ 下载从 11 MB/s 掉到 ~480 KB/s。改流式后不再触发。</para>
    ///
    /// <para>客户端断开（关游戏 / 超时）会抛 <c>IOException: Broken pipe</c>，
    /// 这是**正常情况**，只记一条 debug 级日志，不当错误。</para>
    /// </summary>
    private static async Task WriteFileResponseAsync(NetworkStream stream, string full)
    {
        var fi = new FileInfo(full);
        string rel = fi.Name;
        try
        {
            await using var fs = new FileStream(
                full, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 81920, useAsync: true);

            long len = fs.Length;
            var head = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/octet-stream\r\n" +
                $"Content-Length: {len}\r\n" +
                "Connection: close\r\n" +
                "\r\n");
            await stream.WriteAsync(head);
            await fs.CopyToAsync(stream, 81920);
            Log.Info($"[http] 发资源 {rel}（{len} 字节，流式）");
        }
        catch (IOException e)
        {
            // 客户端提前断开：常见且无害（原厂客户端下载超时就会重试）
            Log.Info($"[http] 资源传输中断 {rel}：{e.Message}");
        }
        catch (Exception e)
        {
            Log.Warn($"[http] 读资源失败 {rel}：{e.Message}");
        }
    }

    private static JsonObject NoUpdate() => new()
    {
        ["msg"] = "0",
        ["urllist"] = new JsonObject
        {
            ["updatever"] = "",
            ["updateurl"] = new JsonArray(),
            ["platform"] = "",
            ["envir"] = "",
            ["buildversion"] = 0,
            ["norestartversion"] = 0,
            ["apklist"] = new JsonObject(),
            // ★★★ `crc` 必须**保持空对象** —— 这是热更新能成立的前提之一。
            //
            // 客户端 Game.Assets.LoadBundleOne（RVA 0x176007C）对 BundleEncrypt 名单内的包
            // （只有 lua.u 与 setting.u，见 NoticeNode..cctor 0x21D42AC 的两个字面量）
            // 是这样走的：
            //     if (BundleEncrypt.names.Contains(name))        0x17602A8
            //         data = File.ReadAllBytes(path)             0x17602C8
            //         if (EntryMgr.CheckBundleCRC(name, data))   0x1760300
            //             BundleEncrypt.Decrypt(data)            0x176032C   ← 解密只在这里
            //         AssetBundle.LoadFromMemory(data)
            //
            // 而 EntryMgr.CheckBundleCRC（RVA 0x21D012C）的判据链是：
            //     if (!BundleEncrypt.names.Contains(name)) return true;      0x21D0200
            //     crc = Utils.CalcCRC32(data).ToString();                    0x21D0244
            //     dict = isNewCheckUpdate ? serverminimal.crc : minimal.CRC; 0x21D02F8 分支
            //     if (dict == null)             return true;                 0x21D0384 cbz
            //     if (!dict.ContainsKey(name))  return true;                 0x21D03F0 tbz
            //     return dict[name] == crc;                                  0x21D0594
            //
            // 本 APK 的 package.txt 里 isNewCheckUpdate=true ⇒ 取的正是**这里下发的 crc**。
            // ⇒ 空对象 ⇒ ContainsKey 为假 ⇒ 恒 return true ⇒ 解密照做。
            // ⇒ 反过来：**一旦在这里登记 lua.u/setting.u 的 CRC**，热更换包后 CRC 不匹配
            //    ⇒ CheckBundleCRC 返回 false ⇒ **跳过解密** ⇒ 把加密包当明文
            //    ⇒ LoadFromMemory 失败、游戏起不来。所以这张表**永远留空**。
            // 回归闸：HotfixDownlinkTests.CheckUpdate_CrcDictionary_MustStayEmpty。
            ["crc"] = new JsonObject(),
        },
    };

    private void LogRequest(HttpRequest req)
    {
        if (req.Body.Length > 0)
            Log.Info($"[http] {req.Method} {req.Path} query={req.RawQuery} body={Encoding.UTF8.GetString(req.Body)}");
        else
            Log.Info($"[http] {req.Method} {req.Path} query={req.RawQuery}");
    }

    // ---------- 极简 HTTP/1.1 解析 ----------

    private static readonly byte[] HeaderTerminator = Encoding.ASCII.GetBytes("\r\n\r\n");

    private sealed class HttpRequest
    {
        public string Method = "";
        public string Path = "";
        public string RawQuery = "";
        public Dictionary<string, string> Query = new();
        public byte[] Body = [];
    }

    private static async Task<HttpRequest?> ReadRequestAsync(
        NetworkStream stream, List<byte> buffer, bool readBody)
    {
        // 1) 读到头部结束 \r\n\r\n
        while (!Contains(buffer, HeaderTerminator))
        {
            var tmp = new byte[8192];
            int n = await stream.ReadAsync(tmp);
            if (n <= 0)
                return null;
            buffer.AddRange(tmp.AsSpan(0, n).ToArray());
        }

        int headerEnd = IndexOf(buffer, HeaderTerminator) + HeaderTerminator.Length;
        var headText = Encoding.ASCII.GetString(buffer.GetRange(0, headerEnd).ToArray());
        var lines = headText.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // 2) 请求行: METHOD SP path SP HTTP/x.y
        var req = new HttpRequest();
        var first = lines[0].Split(' ');
        req.Method = first.Length > 0 ? first[0] : "?";
        string target = first.Length > 1 ? first[1] : "/";
        int q = target.IndexOf('?');
        req.Path = q >= 0 ? target[..q] : target;
        req.RawQuery = q >= 0 ? target[(q + 1)..] : "";
        req.Query = ParseQuery(req.RawQuery);

        // 3) Content-Length
        int contentLength = 0;
        foreach (var line in lines)
        {
            int c = line.IndexOf(':');
            if (c <= 0)
                continue;
            var name = line[..c].Trim();
            var value = line[(c + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                int.TryParse(value, out contentLength);
        }

        if (!readBody || contentLength <= 0)
        {
            req.Body = [];
            return req;
        }

        // 4) 收齐 body
        while (buffer.Count < headerEnd + contentLength)
        {
            var tmp = new byte[8192];
            int n = await stream.ReadAsync(tmp);
            if (n <= 0)
                return null;
            buffer.AddRange(tmp.AsSpan(0, n).ToArray());
        }

        req.Body = buffer.GetRange(headerEnd, contentLength).ToArray();
        return req;
    }

    private static Dictionary<string, string> ParseQuery(string raw)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(raw))
            return dict;
        foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (pair.Length == 0)
                continue;
            int eq = pair.IndexOf('=');
            if (eq < 0)
            {
                dict[Uri.UnescapeDataString(pair)] = "";
            }
            else
            {
                var k = Uri.UnescapeDataString(pair[..eq]);
                var v = Uri.UnescapeDataString(pair[(eq + 1)..]);
                dict[k] = v;
            }
        }
        return dict;
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream, int status, string statusText, byte[] body, string contentType)
    {
        var head = $"HTTP/1.1 {status} {statusText}\r\n" +
                   $"Content-Type: {contentType}\r\n" +
                   $"Content-Length: {body.Length}\r\n" +
                   "Connection: close\r\n" +
                   "\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes);
        if (body.Length > 0)
            await stream.WriteAsync(body);
    }

    private static bool Contains(List<byte> buffer, byte[] pattern)
    {
        return IndexOf(buffer, pattern) >= 0;
    }

    private static int IndexOf(List<byte> buffer, byte[] pattern)
    {
        if (pattern.Length == 0)
            return 0;
        for (int i = 0; i + pattern.Length <= buffer.Count; i++)
        {
            bool match = true;
            for (int j = 0; j < pattern.Length; j++)
            {
                if (buffer[i + j] != pattern[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return i;
        }
        return -1;
    }
}
