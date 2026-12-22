using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using McpShare.Apps;
using McpShare.Cli;
using McpShare.Mcp;
using McpShare.Model;
using McpShare.Net;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare;

/// <summary>
/// 页面：上方一行工具栏（状态、本机 / 组网切换、搜索、按钮），下方占满剩余高度的列表（MCP 与命令行工具在同一个列表里）；
/// 每行显示 MCP 的工具（启动时读取，之后手动刷新）；添加 / 编辑、设备、设置是浮层。
/// 组网共享只在本机完全信任的网络中可用：主动发现对方服务，默认拒绝远程调用。
/// </summary>
internal sealed partial class McpShareApp
{
    private const string TabAll = "all";
    private const string TabLocal = "local";
    private const string TabNetwork = "network";

    private const string KeyRows = "rows";
    private const string KeySummary = "summary";
    private const string KeyVisibleApps = "st_apps";
    private const string KeyShowLocalClis = "st_show_local_clis";
    private const string KeyCliDisplay = "st_cli_display";

    /// <summary>本机、组网在切换框与列表里的颜色。</summary>
    private const string ToneLocal = UiTones.Success;
    private const string ToneNetwork = UiTones.Accent;

    /// <summary>本机与各组网设备的区分色（圆点、设备名与列头筛选芯片共用）。</summary>
    internal const string SelfDeviceColor = "#34D399";
    internal static readonly string[] RemoteDeviceColors =
    [
        "#60A5FA", // 蓝
        "#C084FC", // 紫
        "#FBBF24", // 琥珀
        "#F472B6", // 粉
        "#22D3EE", // 青
        "#FB923C", // 橙
        "#A3E635", // 黄绿
        "#818CF8"  // 靛蓝
    ];
    internal static string DeviceColorForIndex(int remoteIndex) => RemoteDeviceColors[remoteIndex % RemoteDeviceColors.Length];
    private string SelfDeviceLabel => string.IsNullOrWhiteSpace(SelfName) ? Tr("本机", "This device") : SelfName;

    /// <summary>列表筛选：全部（默认）/ 本机 / 组网；只影响列表，工具栏始终相同。</summary>
    private string _tab = TabAll;
    private string _search = string.Empty;
    /// <summary>当前打开的浮层：edit / devices / settings；没有时为 null。</summary>
    private string? _overlay;
    private EditState? _edit;
    private string _lastValues = string.Empty;

    private sealed class EditState
    {
        public bool IsNew { get; init; }
        /// <summary>http / stdio / cli。</summary>
        public string Kind { get; set; } = "http";
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string Headers { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string Args { get; set; } = string.Empty;
        public string Env { get; set; } = string.Empty;
        public string Cwd { get; set; } = string.Empty;
        public string CliPath { get; set; } = string.Empty;
        /// <summary>编辑已有 MCP 时它所在的应用（保存后写回这些应用）。</summary>
        public List<string> Apps { get; set; } = [];
    }

    private static JsonElement J<T>(T value) => UiValues.Json(value);

    private static UiSelectOption Opt(string label, string value, string? tone = null) =>
        new() { Label = label, Value = UiValues.Json(value), Tone = tone };

    // ---------------- Schema ----------------

    private async Task RebuildSchemaAsync()
    {
        var schema = new UiPageSchema
        {
            Sections = BuildSections()
        };
        await _host.SetSchemaAsync(MenuId, schema);
        _lastValues = string.Empty;
        await RefreshValuesAsync(force: true);
    }

    private List<UiSection> BuildSections()
    {
        var sections = new List<UiSection>
        {
            // 一行工具栏：状态在左；全部 / 本机 / 组网（两个字宽，本机、组网按颜色区分）、搜索与按钮在右，不随筛选变化
            new()
            {
                Id = "toolbar",
                Layout = UseTitleBar ? "title" : null,
                Compact = true,
                Items =
                [
                    .. UseTitleBar ? Array.Empty<UiItem>() : [new UiItem { Key = KeySummary, Type = "status", Value = J(SummaryText()) }],
                    new UiItem
                    {
                        Key = "tab", Type = "select", Value = J(_tab), Placeholder = Tr("全部 / 本机 / 组网", "All / Local / Network"), Width = IsEnglish ? 144 : 92,
                        Options = [Opt(Tr("全部", "All"), TabAll), Opt(Tr("本机", "Local"), TabLocal, ToneLocal), Opt(Tr("组网", "Network"), TabNetwork, ToneNetwork)]
                    },
                    new UiItem { Key = "search", Type = "input", Placeholder = Tr("搜索", "Search"), Value = J(_search), Width = IsEnglish ? 126 : 140 },
                    // 刷新紧跟在状态文字右边（主程序 3.0.4 起；旧主程序仍在右侧）
                    new UiItem { Key = "btn_refresh", Type = "icon_button", Label = Tr("刷新", "Refresh"), Icon = UiIconNames.Refresh, Column = "left" },
                    new UiItem { Key = "btn_settings", Type = "icon_button", Label = Tr("设置（端口段）", "Settings (port range)"), Icon = UiIconNames.Settings },
                    new UiItem { Key = "btn_add", Type = "icon_button", Label = Tr("添加", "Add"), Icon = UiIconNames.Plus, Style = UiItemStyles.Accent }
                ]
            },
            new()
            {
                Id = "list",
                Fill = true,
                // 工具在“⋯ → 查看工具”的浮层里看（1.8.1 起；之前是展开行）
                Items = [new UiItem { Key = KeyRows, Type = "item_list", Style = UiItemStyles.Inline, Placeholder = Placeholder(), RowActions = RowActions(), Columns = UseChecks ? AppColumns() : null }]
            }
        };
        if (OverlaySection() is { } overlay) sections.Add(overlay);
        return sections;
    }

    private bool UseTitleBar => _host.HasUiFeature(UiFeatures.TitleBar);

    private string Placeholder()
    {
        if (_tab == TabLocal) return Tr("各 AI 应用里还没有 MCP，也没有检测到命令行工具，可点“添加”", "No MCP servers in your AI apps and no command-line tools found yet. Click \"Add\" to add one.");
        if (!AnyTrustedNetwork()) return _tab == TabAll ? Tr("还没有 MCP 或命令行工具，可点“添加”。", "No MCP servers or command-line tools yet. Click \"Add\" to add one. ") + TrustHint : TrustHint;
        if (_tab == TabAll) return Tr("还没有 MCP 或命令行工具，可点“添加”", "No MCP servers or command-line tools yet. Click \"Add\" to add one.");
        return Tr("信任的网络里还没有其他设备共享 MCP 或命令行工具（双方都需要安装本插件并信任该网络）", "No other device on your trusted networks shares MCP servers or command-line tools yet (both devices need this plugin and must trust the network).");
    }

    /// <summary>没有完全信任的网络时的说明（列表与“设备”的空白提示）。</summary>
    private static string TrustHint => Tr("MCP 共享只在完全信任的网络中可用：在主程序设置的“普通设置”里勾选“完全信任该网络”",
        "MCP Share only works on fully trusted networks: in Settings > General, check \"Fully trust this network\".");

    /// <summary>
    /// 行操作：主程序支持勾选列（2.2.5 起）时每个应用一列复选框（右对齐），只剩“更多”图标；旧主程序为“应用”菜单与“更多”。
    /// </summary>
    private List<UiRowAction> RowActions() => UseChecks
        ?
        [
            // 需要登录时行内显示“登录”链接（主程序 2.2.9 起在复选框左侧；更早的主程序改用“⋯”菜单里的登录）
            .. UseLoginLink ? [new UiRowAction { Id = "login", Label = Tr("登录", "Sign in"), Style = UiItemStyles.Link, WhenKey = "login", WhenEquals = J(true) }] : Array.Empty<UiRowAction>(),
            new UiRowAction { Id = "more", Label = Tr("更多", "More"), Icon = UiIconNames.More, Style = UiItemStyles.Icon, Menu = J(Array.Empty<object>()) }
        ]
        :
        [
            new UiRowAction { Id = "apps", Label = Tr("应用", "Apps"), WhenKey = "ra", WhenEquals = J("apps"), Menu = J(Array.Empty<object>()) },
            new UiRowAction { Id = "more", Label = Tr("更多", "More"), Icon = UiIconNames.More, Style = UiItemStyles.Icon, Menu = J(Array.Empty<object>()) }
        ];

    private bool UseChecks => _host.HasUiFeature(UiFeatures.ItemListChecks);

    /// <summary>“⋯ → 查看工具”打开工具浮层（主程序支持浮层时）；旧主程序仍在悬停提示里列出工具。</summary>
    private bool UseToolsOverlay => _host.HasUiFeature(UiFeatures.Overlay);

    /// <summary>“⋯”菜单里的“查看工具”。</summary>
    private object[] ToolsMenu() => UseToolsOverlay ? [new { id = ToolsMenuId, label = Tr("查看工具", "View tools") }] : [];

    private const string ToolsMenuId = "tools";
    private const string KeyTools = "tools_list";
    private const string KeyToolsState = "tools_state";

    /// <summary>工具浮层显示的行（rowId 为列表行 id），不在浮层打开时自动重新读取，只在点“刷新”时读取。</summary>
    private string? _toolsRow;

    /// <summary>工具浮层的内容：状态文字与工具行；<c>CanRefresh</c> 为 false 时工具是固定的（命令行工具与 shell）。</summary>
    private (string Title, string State, List<object> Rows, bool CanRefresh) ToolsView(string rowId)
    {
        static List<object> Rows(IEnumerable<(string Name, string? Description)> tools) => tools.Select(t => (object)new Dictionary<string, object?>
        {
            ["id"] = t.Name,
            ["title"] = t.Name,
            ["subtitle"] = t.Description is { Length: > 0 } d ? OneLine(d) : null,
            ["tip"] = t.Description is { Length: > 0 } full ? full : null
        }).ToList();
        (string, List<object>) Probe(string key, IReadOnlyList<(string Name, string? Description)>? fallback)
        {
            // 读取期间保留上次的结果（没有结果时才显示“正在读取”），读完再换成新结果
            if (_probes.TryGetValue(key, out var p))
                return p.Ok ? (ToolCount(p.Tools.Count), Rows(p.Tools.Select(t => (t.Name, t.Description))))
                    : (Tr("连接失败：", "Connection failed: ") + OneLine(p.Error ?? Tr("未知错误", "Unknown error")), []);
            if (fallback is not null) return (ToolCount(fallback.Count), Rows(fallback));
            return _probing.ContainsKey(key)
                ? (Tr("正在读取工具…", "Reading tools…"), [])
                : (Tr("还没有读取工具，点“刷新”读取", "Tools haven't been read yet. Click \"Refresh\"."), []);
        }
        if (rowId.StartsWith("l:", StringComparison.Ordinal))
        {
            var (state, rows) = Probe(rowId, null);
            return (rowId[2..], state, rows, true);
        }
        if (rowId.StartsWith("r:", StringComparison.Ordinal) && rowId[2..].Split('/', 2) is [var deviceId, var serviceId])
        {
            RemoteDevice? device;
            lock (_lock) _remotes.TryGetValue(deviceId, out device);
            var service = device?.Catalog?.Services.FirstOrDefault(s => s.Id == serviceId);
            if (device is null || service is null) return (string.Empty, Tr("对方已不再提供该服务", "The other device no longer provides this service."), [], false);
            var (state, rows) = Probe(rowId, service.Tools?.Select(t => (t.Name, t.Description)).ToList());
            string name = service.Kind == "shell" ? ShellAccess.DisplayName : service.Name;
            return ($"{name} · {device.Name}", state, rows, true);
        }
        if (rowId.StartsWith("s:", StringComparison.Ordinal))
        {
            var tools = ShellTools();
            return (ShellAccess.DisplayName, ToolCount(tools.Count), Rows(tools), false);
        }
        if (rowId.StartsWith("c:", StringComparison.Ordinal))
        {
            CliInfo? c;
            lock (_lock) c = _clis.FirstOrDefault(x => x.Name == rowId[2..]);
            if (c is null) return (string.Empty, Tr("没有找到该命令行工具", "Command-line tool not found."), [], false);
            var tools = CliTools(c);
            return (c.DisplayName, ToolCount(tools.Count), Rows(tools), false);
        }
        return (string.Empty, string.Empty, [], false);
    }

    private List<(string Name, string? Description)> ShellTools()
    {
        bool admin;
        lock (_lock) admin = _settings.ShellAdmin;
        var (_, _, shellName) = ShellAccess.Resolve();
        var target = new CliTarget(ShellAccess.ServiceId, ShellAccess.DisplayName, string.Empty, shellName, string.Empty, null, SelfName, IsShell: true, Admin: admin);
        return CliBackend.ToolDefinitions(target).Select(t => (JsonRpc.GetString(t, "name") ?? string.Empty, JsonRpc.GetString(t, "description"))).ToList();
    }

    private List<(string Name, string? Description)> CliTools(CliInfo c)
    {
        var target = new CliTarget(c.Name, c.DisplayName, c.Path, c.Version, c.Description, null, SelfName);
        return CliBackend.ToolDefinitions(target).Select(t => (JsonRpc.GetString(t, "name") ?? string.Empty, JsonRpc.GetString(t, "description"))).ToList();
    }

    /// <summary>工具浮层：页面中央，列出工具（说明一行，完整说明在悬停提示里）；本机 MCP 与组网服务可点“刷新”重新读取。</summary>
    private UiSection ToolsSection(string rowId)
    {
        var view = ToolsView(rowId);
        var items = new List<UiItem>
        {
            new() { Key = KeyToolsState, Type = "text" },
            new() { Key = KeyTools, Type = "item_list" }
        };
        if (view.CanRefresh) items.Add(new UiItem { Key = KeyToolsRefresh, Type = "button", Label = Tr("刷新", "Refresh"), Icon = UiIconNames.Refresh });
        items.Add(new UiItem { Key = "tools_close", Type = "button", Label = Tr("关闭", "Close"), Icon = UiIconNames.Close, Primary = true });
        // 标题只有名称；工具数、读取中与失败原因都在内容里经值更新，读取前后不重建浮层
        return new UiSection { Id = "tools", Title = view.Title.Length > 0 ? view.Title : Tr("工具", "Tools"), Icon = UiIconNames.Code, Overlay = string.Empty, Items = items };
    }

    private const string KeyToolsRefresh = "tools_refresh";

    /// <summary>登录用行内“登录”链接（已登录不显示），不再放在“⋯”菜单里，也不在说明里写登录状态。</summary>
    private bool UseLoginLink => UseChecks && _host.HasUiFeature(UiFeatures.ItemListCheckLinks);

    /// <summary>各应用勾选列的徽标（缩写与底色）。</summary>
    private static readonly Dictionary<string, (string Badge, string Color)> AppBadges = new(StringComparer.Ordinal)
    {
        ["claude"] = ("CC", "#D97757"),
        ["codex"] = ("Cx", "#10A37F"),
        ["antigravity"] = ("Ag", "#3186FF"),
        ["kimi"] = ("Ki", "#1783FF"),
        ["minimax"] = ("MM", "#E5374D"),
        ["grok"] = ("Gk", "#111111"),
        ["deepseek"] = ("DS", "#4D6BFE"),
        ["opencode"] = ("OC", "#8B5CF6")
    };

    /// <summary>列表里显示勾选列的应用：设置中选择的，或（没有选择过时）已安装、已有 MCP 的应用。</summary>
    private List<IAppAdapter> VisibleAdapters()
    {
        lock (_lock)
        {
            if (_settings.VisibleApps is { } chosen) return _adapters.Where(a => chosen.Contains(a.Id)).ToList();
            return _adapters.Where(a => _apps.TryGetValue(a.Id, out var st) && (st.Installed || st.Entries.Count > 0)).ToList();
        }
    }

    private List<UiTableColumn> AppColumns() => VisibleAdapters().Select(a => new UiTableColumn
    {
        Key = a.Id,
        Label = a.Name,
        Badge = AppBadges.TryGetValue(a.Id, out var b) ? b.Badge : null,
        Color = AppBadges.TryGetValue(a.Id, out var c) ? c.Color : null,
        Image = AppIcons.Ref(a.Id, _iconsUploaded)
    }).ToList();

    /// <summary>一行在各显示的应用里是否已写入（勾选列），以及配置读取失败、不能修改的应用。</summary>
    private (Dictionary<string, bool> Checks, List<string> Disabled) ChecksFor(IReadOnlySet<string> present)
    {
        var checks = new Dictionary<string, bool>(StringComparer.Ordinal);
        var disabled = new List<string>();
        foreach (var a in VisibleAdapters())
        {
            checks[a.Id] = present.Contains(a.Id);
            AppState? st;
            lock (_lock) _apps.TryGetValue(a.Id, out st);
            if (st?.Error is not null) disabled.Add(a.Id);
        }
        return (checks, disabled);
    }

    private UiSection? OverlaySection() => _overlay switch
    {
        ShellConfirmOverlay when _shellConfirm is not null => ShellConfirmSection(_shellConfirm),
        "gateway_hint" => GatewayHintSection(),
        "edit" when _edit is not null => EditSection(_edit),
        "settings" => SettingsSection(),
        "tools" when _toolsRow is not null => ToolsSection(_toolsRow),
        _ => null
    };

    private async Task ShowGatewayHintOnceAsync()
    {
        await _uiGate.WaitAsync();
        try
        {
            if (_overlay is not null) return;
            _overlay = "gateway_hint";
            await RebuildSchemaAsync();
        }
        finally
        {
            _uiGate.Release();
        }
    }

    private static UiSection GatewayHintSection() => new()
    {
        Id = "gateway_hint",
        Title = Tr("提示", "Notice"),
        Layout = "modal",
        Overlay = string.Empty,
        Items =
        [
            new UiItem
            {
                Key = "gh_body",
                Type = "status",
                Value = J(Tr(
                    "我们为您添加了“use-unlisted-tools-here”用于热加载。",
                    "We added \"use-unlisted-tools-here\" for MCP hot-reloading."))
            },
            new UiItem { Key = "gh_ok", Type = "button", Label = Tr("确认", "Confirm"), Primary = true }
        ]
    };

    private UiSection EditSection(EditState e)
    {
        var items = new List<UiItem>();
        if (e.IsNew)
        {
            items.Add(new UiItem { Key = "ed_kind", Type = "segmented", Value = J(e.Kind), Options = [Opt("HTTP", "http"), Opt("stdio", "stdio"), Opt(Tr("命令行", "CLI"), "cli")] });
        }
        if (e.Kind == "cli")
        {
            items.Add(new UiItem { Key = "ed_clipath", Type = "input", Label = Tr("可执行文件", "Executable"), Placeholder = Tr("完整路径，或 PATH 中的命令名", "Full path, or a command name on PATH"), Value = J(e.CliPath), Stacked = true });
            if (_host.HasHostFeature(HostFeatures.PickFiles)) items.Add(new UiItem { Key = "ed_clipick", Type = "button", Label = Tr("选择文件", "Choose file") });
        }
        else
        {
            items.Add(new UiItem { Key = "ed_name", Type = "input", Label = Tr("名称", "Name"), Value = J(e.Name), Placeholder = Tr("如 unity", "e.g. unity"), Disabled = !e.IsNew });
            if (e.Kind == "http")
            {
                items.Add(new UiItem { Key = "ed_url", Type = "input", Label = Tr("地址", "URL"), Value = J(e.Url), Placeholder = "http://127.0.0.1:65001/mcp" });
                items.Add(new UiItem { Key = "ed_headers", Type = "textarea", Label = Tr("请求头（每行 名称: 值）", "Headers (one per line, Name: value)"), Value = J(e.Headers) });
            }
            else
            {
                items.Add(new UiItem { Key = "ed_cmd", Type = "input", Label = Tr("命令", "Command"), Value = J(e.Command), Placeholder = Tr("如 npx", "e.g. npx") });
                items.Add(new UiItem { Key = "ed_args", Type = "textarea", Label = Tr("参数（每行一个）", "Arguments (one per line)"), Value = J(e.Args) });
                items.Add(new UiItem { Key = "ed_env", Type = "textarea", Label = Tr("环境变量（每行 名称=值）", "Environment variables (one per line, NAME=value)"), Value = J(e.Env) });
                items.Add(new UiItem { Key = "ed_cwd", Type = "input", Label = Tr("工作目录", "Working directory"), Value = J(e.Cwd), Placeholder = Tr("可选", "Optional") });
            }
        }
        // 底部按钮（新主程序固定在浮层底部）：图标 + 文字
        items.Add(new UiItem { Key = "ed_cancel", Type = "button", Label = Tr("取消", "Cancel"), Icon = UiIconNames.Close });
        items.Add(new UiItem { Key = "ed_save", Type = "button", Label = e.IsNew ? Tr("添加", "Add") : Tr("保存", "Save"), Primary = true, Icon = e.IsNew ? UiIconNames.Plus : UiIconNames.Check });
        return new UiSection { Id = "edit", Title = e.IsNew ? Tr("添加", "Add") : Tr($"编辑 {e.Name}", $"Edit {e.Name}"), Icon = UiIconNames.Edit, Overlay = e.IsNew ? "btn_add" : string.Empty, Items = items };
    }

    /// <summary>设置里的应用多选（按宽度一排多个）：在列表中显示哪些应用的勾选列。</summary>
    private UiItem AppToggles()
    {
        var visible = VisibleAdapters().Select(a => a.Id).ToList();
        var options = _adapters.Select(a =>
        {
            AppState? st;
            lock (_lock) _apps.TryGetValue(a.Id, out st);
            return Opt(a.Name + (st is { Installed: false } ? Tr("（未安装）", " (not installed)") : string.Empty), a.Id);
        }).ToList();
        return new UiItem { Key = KeyVisibleApps, Type = "checklist", Label = Tr("列表中显示的应用", "Apps shown in the list"), Value = J(visible), Options = options, Stacked = true };
    }

    private UiSection SettingsSection()
    {
        int start, end;
        string cliDisplay;
        lock (_lock)
        {
            start = _settings.PortStart;
            end = _settings.PortEnd;
            cliDisplay = CliDisplayModes.Normalize(_settings.CliDisplay, _settings.ShowLocalClis);
        }
        return new UiSection
        {
            Id = "settings",
            Title = Tr("设置", "Settings"),
            Overlay = "btn_settings",
            Items =
            [
                // 一行：起始-结束（1.8.1 起；之前是两个数字框）
                new UiItem { Key = "st_ports", Type = "input", Label = Tr("组网端口段", "Network port range"), Value = J($"{start}-{end}"), Placeholder = "65001-65535", Width = 140 },
                new UiItem
                {
                    Key = KeyCliDisplay,
                    Type = "segmented",
                    Label = Tr("CLI 显示", "CLI display"),
                    Value = J(cliDisplay),
                    Stacked = true,
                    Options =
                    [
                        Opt(Tr("全部不显示", "Hide all"), CliDisplayModes.None),
                        Opt(Tr("不显示本机", "Hide local"), CliDisplayModes.RemoteOnly),
                        Opt(Tr("全部显示", "Show all"), CliDisplayModes.All)
                    ]
                },
                AppToggles()
            ]
        };
    }

    // ---------------- 值 ----------------

    private async Task RefreshValuesAsync(bool force)
    {
        var values = new Dictionary<string, object?>
        {
            [KeyRows] = _tab switch
            {
                TabLocal => LocalRowValues(),
                TabNetwork => NetworkRows(),
                _ => [.. LocalRowValues(), .. NetworkRows()]
            }
        };
        // 顶栏刷新：刷新期间转圈且不可点（旧主程序只是不可点），结束后弹出提示
        bool refreshing = Volatile.Read(ref _refreshing) == 1;
        values["btn_refresh"] = new Dictionary<string, object?>
        {
            ["busy"] = refreshing,
            ["disabled"] = refreshing,
            ["label"] = refreshing ? Tr("正在刷新…", "Refreshing…") : Tr("刷新", "Refresh")
        };
        if (!UseTitleBar) values[KeySummary] = SummaryText();
        if (_overlay == "settings")
        {
            lock (_lock) values[KeyCliDisplay] = CliDisplayModes.Normalize(_settings.CliDisplay, _settings.ShowLocalClis);
        }
        if (_overlay == "tools" && _toolsRow is not null)
        {
            var view = ToolsView(_toolsRow);
            values[KeyToolsState] = view.State;
            values[KeyTools] = view.Rows;
            if (view.CanRefresh)
            {
                bool reading = _probing.ContainsKey(_toolsRow);
                values[KeyToolsRefresh] = new Dictionary<string, object?>
                {
                    ["label"] = reading ? Tr("读取中…", "Reading…") : Tr("刷新", "Refresh"),
                    ["disabled"] = reading
                };
            }
        }
        var json = JsonSerializer.Serialize(values);
        if (!force && json == _lastValues) return;
        _lastValues = json;
        await _host.UpdateValuesAsync(MenuId, values);
    }

    private string SummaryText()
    {
        int local = LocalRows().Count;
        int remote;
        lock (_lock)
        {
            if (_settings.ShowLocalCliRows) local += _clis.Count;
            bool showRemoteClis = _settings.ShowRemoteCliRows;
            remote = _remotes.Values.Where(d => d.Online && d.Catalog is { State: CatalogShareState.Shared })
                .Sum(d => d.Catalog!.Services.Count(s => showRemoteClis || !string.Equals(s.Kind, "cli", StringComparison.OrdinalIgnoreCase)));
        }
        return Tr($"本机 {local} · 组网 {remote}",
            $"This device {local} · Network {remote}");
    }

    private bool Matches(params string?[] fields)
    {
        if (_search.Length == 0) return true;
        return fields.Any(f => f is not null && f.Contains(_search, StringComparison.OrdinalIgnoreCase));
    }

    private string AppNames(IEnumerable<string> ids) =>
        string.Join(Tr("、", ", "), _adapters.Where(a => ids.Contains(a.Id)).Select(a => a.Name));

    /// <summary>行右侧显示的组网地址（<c>虚拟 IP:端口</c>，其他设备直接访问这里）；没有在组网里提供时为空串。</summary>
    private string AddressOf(LocalService? s) =>
        s is { Port: > 0 } && ServeError(s) is null && SelfIp() is var ip && ip != "-" ? $"{ip}:{s.Port}" : string.Empty;

    /// <summary>本机在组网里的虚拟 IP（第一个运行中的网络）。</summary>
    private string SelfIp()
    {
        lock (_lock) return HostNetworks.RunningAddresses(_networks).FirstOrDefault()?.ToString() ?? "-";
    }

    /// <summary>行里的工具说明：(说明, 悬停提示, 圆点)。读取中、失败与工具列表都显示在行里，不弹窗。</summary>
    private (string Text, string Tip, string Dot) ToolsLine(string probeKey, string okDot, IReadOnlyList<(string Name, string? Description)>? fallback = null)
    {
        // 读取期间保留上次的结果，读完只有结果变了的行才更新（刷新进度只在顶栏显示）
        if (_probes.TryGetValue(probeKey, out var p))
        {
            return p.Ok
                ? ToolsText(p.Tools.Select(t => (t.Name, t.Description)).ToList(), okDot)
                : (Tr("连接失败：", "Connection failed: ") + OneLine(p.Error ?? Tr("未知错误", "Unknown error")), p.Error ?? string.Empty, "error");
        }
        if (fallback is not null) return ToolsText(fallback, okDot);
        return _probing.ContainsKey(probeKey) ? (Tr("正在读取工具…", "Reading tools…"), string.Empty, "muted") : (string.Empty, string.Empty, okDot);
    }

    private (string Text, string Tip, string Dot) ToolsText(IReadOnlyList<(string Name, string? Description)> tools, string dot)
    {
        if (tools.Count == 0) return (Tr("没有工具", "No tools"), string.Empty, dot);
        if (UseToolsOverlay) return (ToolCount(tools.Count), string.Empty, dot); // 工具在“⋯ → 查看工具”里看
        var tip = string.Join('\n', tools.Take(40).Select(t => t.Description is { Length: > 0 } d ? $"{t.Name} — {Shorten(OneLine(d), 80)}" : t.Name));
        if (tools.Count > 40) tip += Tr($"\n…共 {tools.Count} 个", $"\n…{tools.Count} in total");
        return (ToolCount(tools.Count), tip, dot);
    }

    private static string ToolCount(int n) => Tr($"{n} 个工具", n == 1 ? "1 tool" : $"{n} tools");

    private static string OneLine(string s) => string.Join(' ', s.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));

    /// <summary>服务在组网里监听失败时的说明（正常时为 null）。</summary>
    private string? ServeError(LocalService? s)
    {
        if (s is null) return null;
        var st = _gateway.StatusOf(s.Id);
        return st is { Running: false, Direct: false, Error: { } err } ? Tr("组网监听失败：", "Failed to listen on the network: ") + err : null;
    }

    private List<object> LocalRowValues()
    {
        var list = new List<object>();
        // Full Shell Access 在本机分组里置顶
        if (ShellRow() is { } shell) list.Add(shell);
        foreach (var row in LocalRows())
        {
            var def = row.Definition;
            if (!Matches(row.Name, def.Summary(), AppNames(row.Apps))) continue;
            string key = "l:" + row.Name;
            var (text, tip, dot) = ToolsLine(key, SelfDeviceColor);
            if (IsServable(def) && ServeError(row.Service) is { } serveError)
            {
                text = serveError;
                dot = "error";
            }
            bool needsLogin = false;
            if (IsLoggingIn(key))
            {
                (text, dot) = (Tr("正在登录…（在浏览器中完成授权）", "Signing in… (finish authorization in your browser)"), "muted");
            }
            else if (CanLogin(def) && _probes.TryGetValue(key, out var probe) && !probe.Ok && probe.Error?.Contains("401", StringComparison.Ordinal) == true)
            {
                needsLogin = true;
                (text, dot) = UseLoginLink
                    ? (string.Empty, "warning")
                    : (HasToken(def.Url) ? Tr("登录已失效，在“⋯”中重新登录", "Sign-in expired. Sign in again from \"⋯\".") : Tr("需要登录，在“⋯”中登录", "Sign-in required. Sign in from \"⋯\"."), "warning");
            }
            else if (CanLogin(def) && HasToken(def.Url))
            {
                tip = Tr("已登录", "Signed in") + (def.Url is { } u && u.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? Tr("（组网设备经本机使用此登录）", " (devices on the network use this sign-in through this device)") : string.Empty) + (tip.Length > 0 ? "\n\n" + tip : string.Empty);
            }
            if (row.Conflict) tip = (tip.Length > 0 ? tip + "\n\n" : string.Empty) + Tr("各应用里的同名定义不同，以第一个应用的为准", "Apps define this name differently; the first app's definition is used.");
            list.Add(new Dictionary<string, object?>
            {
                ["id"] = key,
                ["title"] = row.Name,
                ["subtitle"] = text,
                ["tip"] = tip.Length > 0 ? tip : null,
                ["dot"] = dot,
                ["group_id"] = "self",
                ["group_label"] = SelfDeviceLabel,
                ["group_color"] = SelfDeviceColor,
                ["addr"] = AddressOf(IsServable(def) ? row.Service : null),
                ["checks"] = ChecksFor(row.Apps).Checks,
                ["checks_disabled"] = ChecksFor(row.Apps).Disabled,
                ["ra"] = "apps",
                ["login"] = needsLogin,
                ["menus"] = new Dictionary<string, object>
                {
                    ["apps"] = AppsMenu(row.Apps),
                    ["more"] = LocalMoreMenu(row)
                }
            });
        }
        bool showLocalClis;
        lock (_lock) showLocalClis = _settings.ShowLocalCliRows;
        if (showLocalClis) list.AddRange(CliRows());
        return list;
    }

    private object[] AppsMenu(IReadOnlySet<string> present)
    {
        var items = new List<object> { new { label = Tr("写入到应用", "Write to app"), disabled = true }, new { separator = true } };
        foreach (var a in _adapters)
        {
            AppState? st;
            lock (_lock) _apps.TryGetValue(a.Id, out st);
            string label = a.Name + (st?.Error is not null ? Tr("（配置读取失败）", " (failed to read config)") : st is { Installed: false } ? Tr("（未安装）", " (not installed)") : string.Empty);
            items.Add(new { id = "app:" + a.Id, label, @checked = present.Contains(a.Id), disabled = st?.Error is not null });
        }
        return [.. items];
    }

    private object[] LocalMoreMenu(LocalRow row)
    {
        // 工具随右上角“刷新”一起重新读取，行内不再单独刷新
        var items = new List<object>(ToolsMenu());
        if (CanLogin(row.Definition) && !UseLoginLink)
        {
            bool busy = IsLoggingIn("l:" + row.Name);
            if (HasToken(row.Definition.Url))
            {
                items.Add(new { id = "login", label = Tr("重新登录", "Sign in again"), disabled = busy });
                items.Add(new { id = "logout", label = Tr("退出登录", "Sign out"), disabled = busy });
            }
            else
            {
                items.Add(new { id = "login", label = Tr("登录", "Sign in"), disabled = busy });
            }
        }
        items.Add(new { id = "edit", label = Tr("编辑", "Edit") });
        items.Add(new { separator = true });
        items.Add(new { id = "delete", label = row.Apps.Count > 0 ? Tr("从所有应用删除", "Delete from all apps") : Tr("删除", "Delete") });
        return [.. items];
    }

    /// <summary>
    /// 特殊项 Full Shell Access For CLI：始终共享（1.7.0 起不能关闭），不显示工具数，可选管理员权限（在“⋯”中切换）。
    /// 也可以勾选写进本机的 AI 应用（经 127.0.0.1，带本机密钥），用于应用自己拿不到（管理员）shell 的情况；写入前在浮层里警告。
    /// </summary>
    private Dictionary<string, object?>? ShellRow()
    {
        if (!Matches(ShellAccess.DisplayName, "shell", "命令行", "终端", "command line", "terminal")) return null;
        bool admin;
        LocalService? s;
        lock (_lock)
        {
            admin = _settings.ShellAdmin;
            s = _settings.Services.FirstOrDefault(x => x.Kind == ServiceKind.Shell);
        }
        var (_, _, shellName) = ShellAccess.Resolve();
        bool helperMissing = admin && OperatingSystem.IsWindows() && !ShellAccess.IsPrivileged && ElevatedShell is not { Running: true };
        string text = helperMissing ? Tr("管理员 shell 没有运行，在“⋯”中启动", "Admin shell isn't running. Start it from \"⋯\".") : $"{shellName} · {(admin ? "Admin" : "User")}";
        string dot = helperMissing || admin ? "warning" : SelfDeviceColor;
        if (ServeError(s) is { } serveError)
        {
            text = serveError;
            dot = "error";
        }
        else if (s is { Port: > 0 } && _gateway.StatusOf(s.Id) is { Loopback: false } st)
        {
            // 127.0.0.1 上没有监听（端口被本机其他程序占用）：本机的 AI 应用用不了，组网照常
            text = Tr($"本机 127.0.0.1:{s.Port} 监听失败", $"Failed to listen on 127.0.0.1:{s.Port} on this device") + (st.Error is { } le ? Tr("：", ": ") + le : string.Empty);
            dot = "warning";
        }
        var more = new List<object>(ToolsMenu()) { new { id = "shell_admin", label = Tr("管理员权限", "Admin rights"), @checked = admin } };
        if (helperMissing) more.Add(new { id = "shell_start", label = Tr("启动管理员 shell", "Start admin shell") });
        var inApps = LocalShellApps().Keys.ToHashSet(StringComparer.Ordinal);
        var target = new CliTarget(ShellAccess.ServiceId, ShellAccess.DisplayName, string.Empty, shellName, string.Empty, null, SelfName, IsShell: true, Admin: admin);
        var tools = CliBackend.ToolDefinitions(target).Select(t => (JsonRpc.GetString(t, "name") ?? string.Empty, JsonRpc.GetString(t, "description"))).ToList();
        return new Dictionary<string, object?>
        {
            ["id"] = "s:" + ShellAccess.ServiceId,
            ["title"] = ShellAccess.DisplayName,
            ["subtitle"] = text,
            ["tip"] = admin
                ? Tr("完全信任网络中的设备可以在本机执行任意命令（支持管道与多条命令）；管理员权限时还可以修改系统。勾选应用列可把本机的 shell 写进本机的 AI 应用",
                    "Devices on fully trusted networks can run any command on this device (pipes and multiple commands are supported), and with admin rights they can also change the system. Check an app column to add this device's shell to that AI app.")
                : Tr("完全信任网络中的设备可以在本机执行任意命令（支持管道与多条命令）。勾选应用列可把本机的 shell 写进本机的 AI 应用",
                    "Devices on fully trusted networks can run any command on this device (pipes and multiple commands are supported). Check an app column to add this device's shell to that AI app."),
            ["dot"] = dot,
            ["group_id"] = "self",
            ["group_label"] = SelfDeviceLabel,
            ["group_color"] = SelfDeviceColor,
            ["addr"] = AddressOf(s),
            ["checks"] = ChecksFor(inApps).Checks,
            ["checks_disabled"] = ChecksFor(inApps).Disabled,
            ["ra"] = "apps",
            ["menus"] = new Dictionary<string, object>
            {
                ["apps"] = AppsMenu(inApps),
                ["more"] = more.ToArray()
            }
        };
    }

    private async Task HandleShellRowAsync(string action, string? menuItem)
    {
        if (action == "apps" && menuItem is not null && menuItem.StartsWith("app:", StringComparison.Ordinal))
        {
            var appId = menuItem[4..];
            if (LocalShellApps().TryGetValue(appId, out var entry))
            {
                var appName = _adapters.FirstOrDefault(a => a.Id == appId)?.Name ?? appId;
                if (RemoveFromApp(appId, entry)) await NotifyAsync(Tr($"已从 {appName} 移除 {entry}", $"Removed {entry} from {appName}"));
                SaveSettings();
            }
            else
            {
                bool admin;
                lock (_lock) admin = _settings.ShellAdmin;
                await AskShellConfirmAsync(new ShellConfirm("s:" + ShellAccess.ServiceId, appId, Tr($"本机（{SelfName}）", $"this device ({SelfName})"), admin));
            }
            return;
        }
        if (action != "more") return;
        bool isAdmin;
        lock (_lock) isAdmin = _settings.ShellAdmin;
        switch (menuItem)
        {
            case "shell_admin":
                await SetShellAsync(null, !isAdmin);
                return;
            case "shell_start":
                await StartElevatedShellAsync();
                return;
        }
    }

    // ---------------- 写入 shell 前的警告 ----------------

    /// <summary>等待确认的 shell 写入：行（本机 s: 或组网 r:）、应用、设备说明、是否管理员权限。</summary>
    private sealed record ShellConfirm(string RowId, string AppId, string Device, bool Admin);

    private ShellConfirm? _shellConfirm;

    /// <summary>写入 shell 前先在浮层里警告；写入 Codex 时不警告，直接写入（1.8.0 起）。</summary>
    private async Task AskShellConfirmAsync(ShellConfirm confirm)
    {
        if (confirm.AppId == "codex")
        {
            await WriteShellAsync(confirm);
            return;
        }
        _shellConfirm = confirm;
        _edit = null;
        _overlay = ShellConfirmOverlay;
        await RebuildSchemaAsync();
    }

    private const string ShellConfirmOverlay = "shellwarn";

    private UiSection ShellConfirmSection(ShellConfirm c)
    {
        var appName = _adapters.FirstOrDefault(a => a.Id == c.AppId)?.Name ?? c.AppId;
        string power = c.Admin ? "以管理员权限" : string.Empty;
        string powerEn = c.Admin ? " with admin rights" : string.Empty;
        return new UiSection
        {
            Id = ShellConfirmOverlay,
            Title = Tr("写入 Full Shell Access", "Add Full Shell Access"),
            Icon = UiIconNames.Warning,
            Overlay = string.Empty,
            Items =
            [
                new UiItem
                {
                    Key = "sw_text",
                    Type = "alert",
                    Severity = UiNotifySeverities.Warning,
                    Label = Tr($"把 {c.Device} 的 shell 写入 {appName}", $"Add the shell of {c.Device} to {appName}"),
                    Value = J(Tr($"写入后，{appName} 里的 AI 可以在 {c.Device} 上{power}执行任意命令：读写、删除文件，安装软件，修改系统设置。"
                              + "应用自动执行工具时不会再询问你。只在信任该应用时写入，不用时取消勾选即可移除。",
                              $"Once added, the AI in {appName} can run any command on {c.Device}{powerEn}: read, write and delete files, install software, and change system settings. "
                              + "When the app runs tools automatically, it won't ask you first. Only add it if you trust the app; uncheck it to remove it when you no longer need it."))
                },
                new UiItem { Key = "sw_cancel", Type = "button", Label = Tr("取消", "Cancel"), Icon = UiIconNames.Close },
                new UiItem { Key = "sw_ok", Type = "button", Label = Tr("仍然写入", "Add anyway"), Primary = true, Danger = true, Style = UiItemStyles.Danger, Icon = UiIconNames.Warning }
            ]
        };
    }

    /// <summary>确认后写入：本机 shell 写回环地址与本机密钥，组网的 shell 写对方的直连地址。</summary>
    private async Task ConfirmShellWriteAsync()
    {
        if (_shellConfirm is not { } c) return;
        _shellConfirm = null;
        _overlay = null;
        await RebuildSchemaAsync();
        await WriteShellAsync(c);
    }

    private async Task WriteShellAsync(ShellConfirm c)
    {
        var appName = _adapters.FirstOrDefault(a => a.Id == c.AppId)?.Name ?? c.AppId;
        if (c.RowId.StartsWith("s:", StringComparison.Ordinal))
        {
            McpDefinition? def;
            LocalService? shell;
            lock (_lock)
            {
                def = LocalShellDefinitionLocked();
                shell = _settings.Services.FirstOrDefault(x => x.Kind == ServiceKind.Shell);
            }
            if (def is null || shell is null)
            {
                await NotifyAsync(Tr("Full Shell Access 还没有分配端口，稍后再试", "Full Shell Access has no port yet. Try again later."), UiNotifySeverities.Warning);
            }
            else if (_gateway.StatusOf(shell.Id) is not { Loopback: true })
            {
                await NotifyAsync(Tr($"本机 127.0.0.1:{shell.Port} 监听失败（可能被其他程序占用），没有写入；可在设置里换一个组网端口段",
                    $"Failed to listen on 127.0.0.1:{shell.Port} on this device (the port may be in use by another program), so nothing was written. You can choose a different network port range in Settings."), UiNotifySeverities.Error);
            }
            else if (WriteToApp(c.AppId, LocalShellEntryName, def, LocalShellSource))
            {
                await NotifyAsync(Tr($"已写入 {appName}：{LocalShellEntryName}", $"Written to {appName}: {LocalShellEntryName}"), UiNotifySeverities.Success);
            }
        }
        else if (c.RowId[2..].Split('/', 2) is [var deviceId, var serviceId])
        {
            RemoteDevice? device;
            lock (_lock) _remotes.TryGetValue(deviceId, out device);
            if (device?.Catalog?.Services.FirstOrDefault(s => s.Id == serviceId) is { } service)
            {
                string entry = RemoteEntryName(device, service);
                if (WriteToApp(c.AppId, entry, RemoteDefinition(device, service), $"remote:{device.Id}/{service.Id}"))
                    await NotifyAsync(Tr($"已写入 {appName}：{entry}", $"Written to {appName}: {entry}"), UiNotifySeverities.Success);
            }
            else
            {
                await NotifyAsync(Tr("对方已不再提供该 shell", "The other device no longer provides this shell."), UiNotifySeverities.Warning);
            }
        }
        SaveSettings();
        MarkDirty();
        await RefreshValuesAsync(force: true);
    }

    private List<object> CliRows()
    {
        var list = new List<object>();
        List<CliInfo> clis;
        List<LocalService> services;
        bool scanning;
        lock (_lock)
        {
            clis = [.. _clis];
            services = _settings.Services.Where(s => s.Kind == ServiceKind.Cli).ToList();
            scanning = _cliScanning;
        }
        foreach (var c in clis.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            if (!Matches(c.DisplayName, c.Name, c.Path, "命令行", "cli")) continue;
            var s = services.FirstOrDefault(x => PathEquals(x.CliPath, c.Path));
            var target = new CliTarget(c.Name, c.DisplayName, c.Path, c.Version, c.Description, null, SelfName);
            var tools = CliBackend.ToolDefinitions(target).Select(t => (JsonRpc.GetString(t, "name") ?? string.Empty, JsonRpc.GetString(t, "description"))).ToList();
            var (text, tip, dot) = ToolsText(tools, "success");
            if (ServeError(s) is { } serveError)
            {
                text = serveError;
                dot = "error";
            }
            object[] more = [.. ToolsMenu(), c.Custom ? new { id = "remove", label = Tr("移除", "Remove") } : new { id = "hide", label = Tr("不再显示", "Don't show again") }];
            list.Add(new Dictionary<string, object?>
            {
                ["id"] = "c:" + c.Name,
                ["title"] = c.DisplayName + (c.Version.Length > 0 ? " " + c.Version : string.Empty),
                ["subtitle"] = text,
                ["tip"] = c.Path + (tip.Length > 0 ? "\n\n" + tip : string.Empty),
                ["dot"] = dot == "success" ? SelfDeviceColor : dot,
                ["group_id"] = "self",
                ["group_label"] = SelfDeviceLabel,
                ["group_color"] = SelfDeviceColor,
                ["addr"] = AddressOf(s),
                ["ra"] = "none",
                ["menus"] = new Dictionary<string, object>
                {
                    ["more"] = more
                }
            });
        }
        if (scanning && clis.Count == 0)
        {
            list.Add(new Dictionary<string, object?> { ["id"] = "scan", ["title"] = Tr("正在检测命令行工具…", "Detecting command-line tools…"), ["dot"] = "muted", ["addr"] = string.Empty, ["ra"] = "none" });
        }
        return list;
    }

    private List<object> NetworkRows()
    {
        var list = new List<object>();
        List<RemoteDevice> devices;
        lock (_lock)
        {
            devices = _remotes.Values.Where(d => d.Online && d.Version == CatalogProtocol.Version)
                .Where(d => d.Catalog is { State: CatalogShareState.Shared } || d.Error is not null)
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.Id, StringComparer.Ordinal)
                .ToList();
        }
        int remoteIndex = 0;
        foreach (var d in devices)
        {
            string deviceColor = DeviceColorForIndex(remoteIndex++);
            var doc = d.Catalog;
            if (doc is null)
            {
                if (!Matches(d.Name, d.Ip)) continue;
                list.Add(new Dictionary<string, object?>
                {
                    ["id"] = "d:" + d.Id,
                    ["title"] = d.Name,
                    ["subtitle"] = d.NetworkName,
                    ["dot"] = "error",
                    ["group_id"] = d.Id,
                    ["group_label"] = d.Name,
                    ["group_color"] = deviceColor,
                    ["addr"] = string.Empty,
                    ["status"] = new { text = Tr("读取失败：", "Read failed: ") + Shorten(d.Error ?? string.Empty, 30), tone = UiTones.Error },
                    ["ra"] = "none",
                    ["menus"] = new Dictionary<string, object> { ["more"] = new object[] { new { id = "retry", label = Tr("重试", "Retry") } } }
                });
                continue;
            }
            // 每台设备内排序：Full Shell Access 置顶，其次 HTTP → STDIO → CLI，同类按名称排序
            bool showRemoteClis;
            lock (_lock) showRemoteClis = _settings.ShowRemoteCliRows;
            foreach (var s in OrderDeviceServices(doc.Services, x => x.Kind, x => x.Name))
            {
                if (!showRemoteClis && string.Equals(s.Kind, "cli", StringComparison.OrdinalIgnoreCase)) continue;
                if (!Matches(s.Name, d.Name, d.Ip, s.ServerName, s.Kind == "cli" ? "命令行" : s.Kind, s.Kind)) continue;
                string entry = RemoteEntryName(d, s);
                var inApps = AppsContaining(entry);
                string rowKey = $"r:{d.Id}/{s.Id}";
                var fallback = s.Tools?.Select(t => (t.Name, t.Description)).ToList();
                var (text, tip, dot) = s.Running
                    ? ToolsLine(rowKey, deviceColor, fallback)
                    : (Tr("未运行", "Not running") + (s.Error is null ? string.Empty : Tr("：", ": ") + OneLine(s.Error)), s.Error ?? string.Empty, "error");
                if (text.Length == 0) text = Tr("工具未读取", "Tools not read yet");
                // shell 是特殊项：不显示工具数
                if (s.Kind == "shell" && s.Running) text = s.Admin switch { true => "shell · Admin", false => "shell · User", _ => "shell" };
                list.Add(new Dictionary<string, object?>
                {
                    ["id"] = rowKey,
                    ["title"] = s.Kind == "shell" ? ShellAccess.DisplayName : s.Name,
                    ["subtitle"] = text,
                    ["tip"] = tip.Length > 0 ? tip : null,
                    ["dot"] = dot,
                    ["group_id"] = d.Id,
                    ["group_label"] = d.Name,
                    ["group_color"] = deviceColor,
                    ["addr"] = d.Ip.Length > 0 ? $"{d.Ip}:{s.Port}" : string.Empty,
                    ["checks"] = ChecksFor(inApps).Checks,
                    ["checks_disabled"] = ChecksFor(inApps).Disabled,
                    ["ra"] = "apps",
                    ["menus"] = new Dictionary<string, object>
                    {
                        ["apps"] = AppsMenu(inApps),
                        ["more"] = (object[])[.. ToolsMenu(), .. RemoteMoreMenu()]
                    }
                });
            }
        }
        return list;
    }

    /// <summary>把 shell 项排到最前，其余保持原顺序（稳定排序）。</summary>
    internal static IEnumerable<T> ShellFirst<T>(IEnumerable<T> items, Func<T, bool> isShell) => items.OrderBy(x => isShell(x) ? 0 : 1);

    /// <summary>同一设备内的服务排序权重：shell 置顶，其次 HTTP → STDIO → CLI。</summary>
    internal static int ServiceKindOrder(string? kind) => kind?.ToLowerInvariant() switch
    {
        "shell" => 0,
        "http" => 1,
        "stdio" => 2,
        "cli" => 3,
        _ => 4
    };

    /// <summary>同一设备内的服务排序：Full Shell Access 置顶，其次 HTTP → STDIO → CLI，同类按名称升序。</summary>
    internal static IEnumerable<T> OrderDeviceServices<T>(IEnumerable<T> items, Func<T, string?> kindOf, Func<T, string?> nameOf) =>
        items.OrderBy(x => ServiceKindOrder(kindOf(x))).ThenBy(x => nameOf(x) ?? string.Empty, StringComparer.OrdinalIgnoreCase);

    /// <summary>状态圆点内显示的协议/类型字母：HTTP → H、STDIO → S、CLI → C。</summary>
    internal static string? DotTextForKind(string? kind) => kind?.ToLowerInvariant() switch
    {
        "http" => "H",
        "stdio" => "S",
        "cli" => "C",
        _ => null
    };

    private HashSet<string> AppsContaining(string entryName)
    {
        lock (_lock)
        {
            return _apps.Where(kv => kv.Value.Entries.Any(e => e.Name == entryName)).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        }
    }

    private static object[] RemoteMoreMenu() =>
    [
        new { id = "copyurl", label = Tr("复制地址到搜索框", "Copy URL to search box") }
    ];

    // ---------------- 操作 ----------------

    private async Task HandleUiActionAsync(EventUiActionParams ev)
    {
        await _uiGate.WaitAsync();
        try
        {
            await HandleUiActionCoreAsync(ev);
        }
        catch (Exception ex)
        {
            await NotifyAsync(Shorten(ex.Message, 60), UiNotifySeverities.Error);
        }
        finally
        {
            _uiGate.Release();
        }
    }

    private static string? Str(JsonElement? v) => v is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    private async Task CloseOverlayAsync()
    {
        bool shellConfirm = _shellConfirm is not null;
        _overlay = null;
        _edit = null;
        _toolsRow = null;
        _shellConfirm = null;
        await RebuildSchemaAsync();
        // 取消写入 shell：勾选列恢复为未勾选
        if (shellConfirm) await RefreshValuesAsync(force: true);
    }

    private async Task ToggleOverlayAsync(string name)
    {
        _overlay = _overlay == name ? null : name;
        await RebuildSchemaAsync();
    }

    private async Task HandleUiActionCoreAsync(EventUiActionParams ev)
    {
        if (ev.Action == UiOverlay.DismissAction && ev.Key == _overlay)
        {
            await CloseOverlayAsync();
            return;
        }
        switch (ev.Key)
        {
            case "tab" when Str(ev.Value) is { } tab && tab != _tab && tab is TabAll or TabLocal or TabNetwork:
                _tab = tab;
                await RebuildSchemaAsync();
                if (tab != TabLocal) Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
                return;
            case "search":
                _search = (Str(ev.Value) ?? string.Empty).Trim();
                await RefreshValuesAsync(force: true);
                return;
            case "btn_refresh":
                Quietly.Fire(RefreshAllAsync);
                return;
            case "btn_settings":
                await ToggleOverlayAsync("settings");
                return;
            case "sw_cancel":
            case "gh_ok":
                await CloseOverlayAsync();
                return;
            case "sw_ok":
                await ConfirmShellWriteAsync();
                return;
            case "st_ports":
                await SetPortRangeAsync(Str(ev.Value) ?? string.Empty);
                return;
            case "tools_close":
                await CloseOverlayAsync();
                return;
            case KeyToolsRefresh when _toolsRow is not null:
                RefreshRowTools(_toolsRow);
                await RefreshValuesAsync(force: true);
                return;
            case "btn_add":
                _edit = _overlay == "edit" ? null : new EditState { IsNew = true, Kind = "http" };
                await ToggleOverlayAsync("edit");
                return;
            case KeyRows when ev.Action == "check" && ev.RowId is { } checkRow
                              && ev.Value is { ValueKind: JsonValueKind.Object } cv && cv.TryGetProperty("column", out var colEl) && colEl.GetString() is { } col:
                await SetAppCheckedAsync(checkRow, col, cv.TryGetProperty("checked", out var ch) && ch.ValueKind == JsonValueKind.True);
                return;
            case KeyRows when ev.Action == "more" && ev.RowId is { } toolsRow && Str(ev.Value) == ToolsMenuId:
                // 查看工具：只显示已读取的，点浮层里的“刷新”才重新读取
                _toolsRow = toolsRow;
                _overlay = "tools";
                await RebuildSchemaAsync();
                return;
            case KeyRows when ev.RowId is { } rowId:
                await HandleRowAsync(ev.Action, rowId, Str(ev.Value));
                return;
            case KeyCliDisplay when Str(ev.Value) is { } mode:
            {
                var normalized = CliDisplayModes.Normalize(mode);
                lock (_lock)
                {
                    _settings.CliDisplay = normalized;
                    _settings.ShowLocalClis = normalized == CliDisplayModes.All;
                }
                SaveSettings();
                await RefreshValuesAsync(force: true);
                return;
            }
            case KeyShowLocalClis:
            {
                bool show = ev.Value is { ValueKind: JsonValueKind.True };
                lock (_lock)
                {
                    _settings.ShowLocalClis = show;
                    _settings.CliDisplay = show ? CliDisplayModes.All : CliDisplayModes.RemoteOnly;
                }
                SaveSettings();
                await RefreshValuesAsync(force: true);
                return;
            }
            case KeyVisibleApps when ev.Value is { ValueKind: JsonValueKind.Array } chosen:
            {
                var visible = chosen.EnumerateArray().Select(e => e.ToString()).ToHashSet(StringComparer.Ordinal);
                lock (_lock) _settings.VisibleApps = _adapters.Select(a => a.Id).Where(visible.Contains).ToList();
                SaveSettings();
                await RebuildSchemaAsync();
                return;
            }
        }
        if (ev.Key.StartsWith("ed_", StringComparison.Ordinal) && _edit is not null)
        {
            await HandleEditAsync(ev);
        }
    }

    /// <summary>勾选列：把一行写入 / 移出某个应用（已经是想要的状态时不做任何事）。</summary>
    private async Task SetAppCheckedAsync(string rowId, string appId, bool wanted)
    {
        bool present;
        if (rowId.StartsWith("l:", StringComparison.Ordinal))
        {
            var row = LocalRows().FirstOrDefault(r => r.Name == rowId[2..]);
            if (row is null) return;
            present = row.Apps.Contains(appId);
        }
        else if (rowId.StartsWith("s:", StringComparison.Ordinal))
        {
            present = LocalShellApps().ContainsKey(appId);
        }
        else if (rowId.StartsWith("r:", StringComparison.Ordinal) && rowId[2..].Split('/', 2) is [var deviceId, var serviceId])
        {
            CatalogService? service;
            RemoteDevice? device;
            lock (_lock) _remotes.TryGetValue(deviceId, out device);
            service = device?.Catalog?.Services.FirstOrDefault(s => s.Id == serviceId);
            if (device is null || service is null) return;
            present = AppsContaining(RemoteEntryName(device, service)).Contains(appId);
        }
        else return;
        if (present != wanted) await HandleRowAsync("apps", rowId, "app:" + appId);
        await RefreshValuesAsync(force: true);
    }

    private async Task HandleRowAsync(string action, string rowId, string? menuItem)
    {
        if (rowId.StartsWith("l:", StringComparison.Ordinal))
        {
            var row = LocalRows().FirstOrDefault(r => r.Name == rowId[2..]);
            if (row is not null) await HandleLocalRowAsync(action, row, menuItem);
        }
        else if (rowId.StartsWith("r:", StringComparison.Ordinal))
        {
            await HandleRemoteRowAsync(action, rowId, menuItem);
        }
        else if (rowId.StartsWith("s:", StringComparison.Ordinal))
        {
            await HandleShellRowAsync(action, menuItem);
        }
        else if (rowId.StartsWith("d:", StringComparison.Ordinal))
        {
            if (menuItem == "retry")
            {
                await SyncHostNetworksAndPeersAsync();
                await RefreshRemotesAsync(onlyChanged: false);
            }
        }
        else if (rowId.StartsWith("c:", StringComparison.Ordinal))
        {
            CliInfo? cli;
            lock (_lock) cli = _clis.FirstOrDefault(c => c.Name == rowId[2..]);
            if (cli is not null) await HandleCliRowAsync(action, cli, menuItem);
        }
        MarkDirty();
    }

    /// <summary>工具浮层里点“刷新”时重新读取该行的工具：本机 MCP 重新连接读取，组网服务经组网直接读取；命令行工具与 shell 的工具是固定的。</summary>
    private void RefreshRowTools(string rowId)
    {
        if (rowId.StartsWith("l:", StringComparison.Ordinal))
        {
            if (LocalRows().FirstOrDefault(r => r.Name == rowId[2..]) is { } row) ProbeRow(row);
        }
        else if (rowId.StartsWith("r:", StringComparison.Ordinal) && rowId[2..].Split('/', 2) is [var deviceId, var serviceId])
        {
            ProbeRemoteServices(deviceId, serviceId);
        }
        MarkDirty();
    }

    private async Task HandleLocalRowAsync(string action, LocalRow row, string? menuItem)
    {
        switch (action)
        {
            case "login" when CanLogin(row.Definition):
                Quietly.Fire(() => LoginMcpAsync(row));
                return;
            case "apps" when menuItem is not null && menuItem.StartsWith("app:", StringComparison.Ordinal):
                var appId = menuItem[4..];
                var appName = _adapters.FirstOrDefault(a => a.Id == appId)?.Name ?? appId;
                if (row.Apps.Contains(appId))
                {
                    if (RemoveFromApp(appId, row.Name)) await NotifyAsync(Tr($"已从 {appName} 移除 {row.Name}", $"Removed {row.Name} from {appName}"));
                }
                else if (WriteToApp(appId, row.Name, row.Definition, "copy"))
                {
                    await NotifyAsync(Tr($"已写入 {appName}：{row.Name}", $"Written to {appName}: {row.Name}"), UiNotifySeverities.Success);
                }
                SaveSettings();
                return;
            case "more":
                switch (menuItem)
                {
                    case "login" when CanLogin(row.Definition):
                        Quietly.Fire(() => LoginMcpAsync(row));
                        return;
                    case "logout":
                        await LogoutMcpAsync(row);
                        return;
                    case "edit":
                        _edit = EditFrom(row);
                        _overlay = "edit";
                        await RebuildSchemaAsync();
                        return;
                    case "delete":
                        foreach (var app in row.Apps.ToList()) RemoveFromApp(app, row.Name);
                        lock (_lock)
                        {
                            if (row.Service is not null) _settings.Services.RemoveAll(s => s.Id == row.Service.Id);
                        }
                        SaveSettings();
                        await SyncGatewayAsync();
                        await NotifyAsync(row.Apps.Count > 0
                            ? Tr($"已删除 {row.Name}（原配置已备份为 .etbak）", $"Deleted {row.Name} (the original config was backed up as .etbak)")
                            : Tr($"已删除 {row.Name}", $"Deleted {row.Name}"));
                        return;
                }
                return;
        }
    }

    private static EditState EditFrom(LocalRow row)
    {
        var d = row.Definition;
        return new EditState
        {
            IsNew = false,
            Kind = d.IsRemote ? "http" : "stdio",
            Name = row.Name,
            Url = d.Url ?? string.Empty,
            Headers = string.Join('\n', d.Headers.Select(kv => $"{kv.Key}: {kv.Value}")),
            Command = d.Command ?? string.Empty,
            Args = string.Join('\n', d.Args),
            Env = string.Join('\n', d.Env.Select(kv => $"{kv.Key}={kv.Value}")),
            Cwd = d.Cwd ?? string.Empty,
            Apps = [.. row.Apps]
        };
    }

    private async Task HandleEditAsync(EventUiActionParams ev)
    {
        var e = _edit!;
        switch (ev.Key)
        {
            case "ed_kind" when Str(ev.Value) is { } kind && kind != e.Kind:
                e.Kind = kind;
                await RebuildSchemaAsync();
                return;
            case "ed_name": e.Name = (Str(ev.Value) ?? string.Empty).Trim(); return;
            case "ed_url": e.Url = (Str(ev.Value) ?? string.Empty).Trim(); return;
            case "ed_headers": e.Headers = Str(ev.Value) ?? string.Empty; return;
            case "ed_cmd": e.Command = (Str(ev.Value) ?? string.Empty).Trim(); return;
            case "ed_args": e.Args = Str(ev.Value) ?? string.Empty; return;
            case "ed_env": e.Env = Str(ev.Value) ?? string.Empty; return;
            case "ed_cwd": e.Cwd = (Str(ev.Value) ?? string.Empty).Trim(); return;
            case "ed_clipath": e.CliPath = (Str(ev.Value) ?? string.Empty).Trim().Trim('"'); return;
            case "ed_clipick":
                var picked = await _host.PickFilesAsync(MenuId, Tr("选择命令行工具", "Choose a command-line tool"), allowMultiple: false);
                if (picked.Length == 0) return;
                e.CliPath = picked[0];
                await RebuildSchemaAsync();
                return;
            case "ed_cancel":
                await CloseOverlayAsync();
                return;
            case "ed_save":
                if (e.Kind == "cli") await AddCliAsync(e);
                else await SaveEditAsync(e);
                return;
        }
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Replace("\r", string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    /// <summary>
    /// 保存添加 / 编辑：新加的 MCP 只记录在本插件里（不写入任何应用，需要时用“应用”菜单写入）；
    /// 编辑已有的 MCP 时写回它所在的应用。
    /// </summary>
    private async Task SaveEditAsync(EditState e)
    {
        if (e.Name.Length == 0)
        {
            await NotifyAsync(Tr("请填写名称", "Enter a name."), UiNotifySeverities.Warning);
            return;
        }
        var rows = LocalRows();
        if (e.IsNew && rows.Any(r => r.Name == e.Name))
        {
            await NotifyAsync(Tr("已有同名 MCP", "An MCP server with this name already exists."), UiNotifySeverities.Warning);
            return;
        }
        McpDefinition def;
        if (e.Kind == "http")
        {
            if (!Uri.TryCreate(e.Url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            {
                await NotifyAsync(Tr("地址应以 http:// 或 https:// 开头", "The URL must start with http:// or https://."), UiNotifySeverities.Warning);
                return;
            }
            def = McpDefinition.ForUrl(e.Url);
            foreach (var line in Lines(e.Headers))
            {
                int colon = line.IndexOf(':');
                if (colon > 0) def.Headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }
        else
        {
            if (e.Command.Length == 0)
            {
                await NotifyAsync(Tr("请填写命令", "Enter a command."), UiNotifySeverities.Warning);
                return;
            }
            def = McpDefinition.ForCommand(e.Command, Lines(e.Args));
            foreach (var line in Lines(e.Env))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) def.Env[line[..eq].Trim()] = line[(eq + 1)..];
            }
            def.Cwd = e.Cwd.Length > 0 ? e.Cwd : null;
        }

        foreach (var app in e.Apps) WriteToApp(app, e.Name, def, "copy");
        lock (_lock)
        {
            var s = _settings.Services.FirstOrDefault(x => x.Kind != ServiceKind.Cli && x.Name == e.Name);
            if (s is null)
            {
                // 在本插件里添加的 MCP：不写入任何应用也保留，与共享的设备照样可以使用
                s = new LocalService
                {
                    Id = ServiceIds.Unique(ServiceIds.FromName(e.Name), id => _settings.Services.Any(x => x.Id == id)),
                    Name = e.Name
                };
                _settings.Services.Add(s);
            }
            s.Definition = def.Clone();
            s.Kind = def.IsRemote ? ServiceKind.Http : ServiceKind.Stdio;
            AssignPortsLocked();
        }
        SaveSettings();
        await SyncGatewayAsync();
        _overlay = null;
        _edit = null;
        await RebuildSchemaAsync();
        await NotifyAsync(Tr($"已保存 {e.Name}", $"Saved {e.Name}"), UiNotifySeverities.Success);
        var saved = LocalRows().FirstOrDefault(r => r.Name == e.Name);
        if (saved is not null) ProbeRow(saved);
    }

    private async Task AddCliAsync(EditState e)
    {
        if (e.CliPath.Length == 0)
        {
            await NotifyAsync(Tr("请填写可执行文件", "Enter an executable."), UiNotifySeverities.Warning);
            return;
        }
        var resolved = ProcessLauncher.Resolve(e.CliPath);
        if (resolved is null)
        {
            await NotifyAsync(Tr("找不到该程序", "Program not found."), UiNotifySeverities.Warning);
            return;
        }
        lock (_lock)
        {
            if (!_settings.CustomClis.Any(c => PathEquals(c, resolved))) _settings.CustomClis.Add(resolved);
        }
        SaveSettings();
        await CloseOverlayAsync();
        await ScanClisAsync();
        await SyncGatewayAsync();
        await NotifyAsync(Tr($"已添加 {Path.GetFileName(resolved)}", $"Added {Path.GetFileName(resolved)}"), UiNotifySeverities.Success);
    }

    private async Task HandleCliRowAsync(string action, CliInfo cli, string? menuItem)
    {
        LocalService? s;
        lock (_lock) s = _settings.Services.FirstOrDefault(x => x.Kind == ServiceKind.Cli && PathEquals(x.CliPath, cli.Path));
        switch (action)
        {
            case "more":
                switch (menuItem)
                {
                    case "remove":
                        lock (_lock)
                        {
                            _settings.CustomClis.RemoveAll(c => PathEquals(c, cli.Path));
                            if (s is not null) _settings.Services.Remove(s);
                            _clis.RemoveAll(c => c.Name == cli.Name);
                        }
                        SaveSettings();
                        await SyncGatewayAsync();
                        return;
                    case "hide":
                        lock (_lock)
                        {
                            if (!_settings.HiddenClis.Contains(cli.Name)) _settings.HiddenClis.Add(cli.Name);
                            if (s is not null) _settings.Services.Remove(s);
                            _clis.RemoveAll(c => c.Name == cli.Name);
                        }
                        SaveSettings();
                        await SyncGatewayAsync();
                        await NotifyAsync(Tr($"已隐藏 {cli.DisplayName}，重新检测后不再列出", $"Hid {cli.DisplayName}. It won't be listed after the next scan."));
                        return;
                }
                return;
        }
    }

    private async Task HandleRemoteRowAsync(string action, string rowId, string? menuItem)
    {
        var rest = rowId[2..];
        int slash = rest.IndexOf('/');
        if (slash <= 0) return;
        string deviceId = rest[..slash], itemId = rest[(slash + 1)..];
        RemoteDevice? device;
        lock (_lock) _remotes.TryGetValue(deviceId, out device);
        if (device?.Catalog is not { } doc) return;

        var service = doc.Services.FirstOrDefault(s => s.Id == itemId);
        if (service is null) return;
        string entry = RemoteEntryName(device, service);
        switch (action)
        {
            case "apps" when menuItem is not null && menuItem.StartsWith("app:", StringComparison.Ordinal):
                var appId = menuItem[4..];
                var appName = _adapters.FirstOrDefault(a => a.Id == appId)?.Name ?? appId;
                if (AppsContaining(entry).Contains(appId))
                {
                    if (RemoveFromApp(appId, entry)) await NotifyAsync(Tr($"已从 {appName} 移除 {entry}", $"Removed {entry} from {appName}"));
                }
                else if (service.Kind == "shell")
                {
                    // 对方的 shell：写入前警告
                    await AskShellConfirmAsync(new ShellConfirm(rowId, appId, device.Name, service.Admin == true));
                    return;
                }
                else
                {
                    if (WriteToApp(appId, entry, RemoteDefinition(device, service), $"remote:{device.Id}/{service.Id}"))
                    {
                        await NotifyAsync(Tr($"已写入 {appName}：{entry}", $"Written to {appName}: {entry}"), UiNotifySeverities.Success);
                    }
                }
                SaveSettings();
                return;
            case "more":
                switch (menuItem)
                {
                    case "copyurl":
                        _search = $"http://{device.Ip}:{service.Port}{service.Path}";
                        await RebuildSchemaAsync();
                        return;
                }
                return;
        }
    }

    /// <summary>
    /// 经组网直接连接其他设备的服务并读取工具，结果显示在组网列表的行里；
    /// <paramref name="deviceId"/> 为 null 时刷新全部共享设备。
    /// </summary>
    private List<(string Key, Task Task)> ProbeRemoteServices(string? deviceId, string? serviceId = null)
    {
        List<(RemoteDevice Device, CatalogService Service)> targets;
        lock (_lock)
        {
            bool showRemoteClis = _settings.ShowRemoteCliRows;
            targets = _remotes.Values
                .Where(d => d.Online && (deviceId is null || d.Id == deviceId) && d.Catalog is { State: CatalogShareState.Shared })
                .SelectMany(d => d.Catalog!.Services
                    .Where(s => s.Running && (serviceId is not null
                        ? s.Id == serviceId
                        : (showRemoteClis || !string.Equals(s.Kind, "cli", StringComparison.OrdinalIgnoreCase))))
                    .Select(s => (d, s)))
                .ToList();
        }
        // 用本机在该网络里的虚拟 IP 连接（与读取目录相同），对方据此识别本机；不绑定时同机测试的来源是 127.0.0.1，会被当作本机而拒绝 shell
        return targets.Select(t =>
        {
            string key = $"r:{t.Device.Id}/{t.Service.Id}";
            return (key, ProbeDefinition(key, McpDefinition.ForUrl($"http://{t.Device.Ip}:{t.Service.Port}{t.Service.Path}"), null, LocalBindFor(t.Device)));
        }).ToList();
    }

    /// <summary>刷新进行中（顶栏刷新按钮转圈）。</summary>
    private int _refreshing;

    /// <summary>
    /// 顶栏“刷新”：重新读取各应用配置、命令行工具与其他设备的目录，并重新读取当前页每个 MCP 的工具。
    /// 读取期间行里保留上次的结果，进度只在顶栏显示，全部读完后提示“已刷新”（含失败数）。
    /// </summary>
    private async Task RefreshAllAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        MarkDirty();
        try
        {
            foreach (var a in _adapters) ReloadApp(a.Id);
            var probes = new List<(string Key, Task Task)>();
            var work = new List<Task> { Quietly.RunAsync(EnsureInstalledGatewaysRegisteredAsync) };
            if (_tab != TabNetwork)
            {
                probes.AddRange(LocalRows().Select(r => ("l:" + r.Name, ProbeRow(r))));
                work.Add(Quietly.RunAsync(ScanClisAsync));
            }
            // 先向宿主拉取最新网络与发现节点，再重新读取其他设备的目录，最后按最新目录读取各服务的工具
            await SyncHostNetworksAndPeersAsync();
            await Quietly.RunAsync(() => RefreshRemotesAsync(onlyChanged: false));
            if (_tab != TabLocal) probes.AddRange(ProbeRemoteServices(null));
            await Task.WhenAll(work.Concat(probes.Select(p => p.Task)));
            int failed = probes.Select(p => p.Key).Distinct().Count(k => _probes.TryGetValue(k, out var r) && !r.Ok);
            await NotifyAsync(failed == 0 ? Tr("已刷新", "Refreshed") : Tr($"已刷新，{failed} 个失败", $"Refreshed, {failed} failed"),
                failed == 0 ? UiNotifySeverities.Success : UiNotifySeverities.Warning);
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
            MarkDirty();
        }
    }

    /// <summary>修改组网端口段：段外的服务重新分配端口并重新监听。</summary>
    /// <summary>解析“起始-结束”（也接受 – 、~ 与空格）。</summary>
    internal static (int Start, int End)? ParsePortRange(string text)
    {
        var parts = text.Split(['-', '–', '~', ' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 2 && int.TryParse(parts[0], out var a) && int.TryParse(parts[1], out var b) ? (a, b) : null;
    }

    private async Task SetPortRangeAsync(string text)
    {
        var range = ParsePortRange(text);
        int start = range?.Start ?? 0, end = range?.End ?? 0;
        if (range is null || start is < 1024 or > 65535 || end is < 1024 or > 65535 || start > end)
        {
            await NotifyAsync(Tr("端口段应在 1024–65535 之间，且起始不大于结束", "The port range must be within 1024–65535, and the start must not be greater than the end."), UiNotifySeverities.Warning);
            await RebuildSchemaAsync();
            return;
        }
        lock (_lock)
        {
            if (_settings.PortStart == start && _settings.PortEnd == end) return;
            _settings.PortStart = start;
            _settings.PortEnd = end;
        }
        SaveSettings();
        EnsurePortsInRange();
        await SyncGatewayAsync();
        await RebindHotReloadGatewayIfNeededAsync();
        int hotPort = _hotReloadHost.Port > 0 ? _hotReloadHost.Port : (start != CatalogProtocol.Port ? start : start + 1);
        await NotifyAsync(Tr($"组网端口段：{start}–{end}（{CatalogProtocol.Port} 保留给插件，{hotPort} 保留给热加载）", $"Network port range: {start}–{end} ({CatalogProtocol.Port} reserved for plugin, {hotPort} reserved for hot-reload)"));
    }
}
