using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyTierExt.Contracts.Models;

public sealed class UiPageSchema
{
    /// <summary>配对设备按钮使用此控件的 key 回传 click，value.tooltip 可随配对状态更新。</summary>
    [JsonPropertyName("network_action")]
    public UiItem? NetworkAction { get; set; }

    [JsonPropertyName("sections")]
    public List<UiSection> Sections { get; set; } = [];

    /// <summary>
    /// 整页文件拖放（<see cref="UiFeatures.PageFileDrop"/>）：拖动文件进入插件页面区域时，
    /// 整个插件区域自动覆盖为拖放提示层，松开鼠标后回传 <c>{ key, action: "drop", value: [路径...] }</c>；
    /// 无需先点击按钮展开拖放区。旧主程序忽略。
    /// </summary>
    [JsonPropertyName("file_drop")]
    public UiFileDrop? FileDrop { get; set; }
}

/// <summary>整页文件拖放配置（<see cref="UiPageSchema.FileDrop"/>）。</summary>
public sealed class UiFileDrop
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = "drop";

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("icon")]
    public string? Icon { get; set; }
}

public sealed class UiSection
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("compact")]
    public bool Compact { get; set; }

    /// <summary>
    /// 可选 <c>"split"</c> 左右分栏；<c>"header"</c> 为页面标题行（<see cref="UiFeatures.SectionHeader"/>）：不画卡片，
    /// 大号标题 + 图标，<c>status</c> / <c>badge</c> 显示在标题行内（<c>column: "right"</c> 的靠右），其余控件排在标题行下方。
    /// <c>"flat"</c> 隐藏填充分组（<see cref="Fill"/>）的外边框，旧主程序照常显示边框。
    /// </summary>
    [JsonPropertyName("layout")]
    public string? Layout { get; set; }

    /// <summary>标题左侧的图标（<see cref="UiIconNames"/>，<see cref="UiFeatures.SectionHeader"/>）。旧主程序忽略。</summary>
    [JsonPropertyName("icon")]
    public string? Icon { get; set; }

    /// <summary>
    /// 标题行里的控件（<see cref="UiFeatures.SectionHeader"/>）：<c>badge</c> / <c>status</c> 紧跟标题，
    /// <c>button</c> / <c>icon_button</c> / <c>link</c> 靠右；宽度不足时靠右的部分换到标题下方。旧主程序忽略，插件应按能力选择布局。
    /// </summary>
    [JsonPropertyName("header_items")]
    public List<UiItem>? HeaderItems { get; set; }

    [JsonPropertyName("items")]
    public List<UiItem> Items { get; set; } = [];

    /// <summary>
    /// 初始是否隐藏（<see cref="UiFeatures.Visibility"/>）。设置了该字段（true 或 false）的分组可以用
    /// <c>ui.updateValues</c> 的 <c>"visible:&lt;id&gt;": bool</c>（<see cref="UiVisibility.Key"/>）显示 / 隐藏，宿主带 180ms 高度与透明度过渡。
    /// 旧主程序忽略：插件应在旧主程序上只提交可见的分组（重新 <c>ui.setSchema</c>）。
    /// </summary>
    [JsonPropertyName("hidden")]
    public bool? Hidden { get; set; }

    /// <summary>
    /// 占满页面剩余高度（<see cref="UiFeatures.SectionFill"/>，每页最多一个）：其他分组按内容高度排列，本分组取剩余高度（至少 280），
    /// 最后一个控件（通常是 <c>table</c>）撑满分组；其中的 <c>table</c> 改为虚拟化滚动列表。旧主程序忽略。
    /// </summary>
    [JsonPropertyName("fill")]
    public bool Fill { get; set; }

    /// <summary>
    /// 浮层显示（<see cref="UiFeatures.Overlay"/>，主程序 2.0.6 起）：分组不占页面位置，弹出为一层覆盖在页面上方的卡片，
    /// 不推动其他内容。值为锚点控件的 key（如打开它的按钮，浮层显示在其下方、右对齐）；为空字符串或找不到该控件时显示在页面中央。
    /// 点击浮层外或按 Esc 关闭，宿主回传 <c>{ key: 分组 id, action: "dismiss" }</c>，插件应随后不再提交该分组。
    /// 旧主程序忽略，照常显示在页面中。
    /// </summary>
    [JsonPropertyName("overlay")]
    public string? Overlay { get; set; }

    /// <summary>
    /// 全局浮层（<see cref="UiFeatures.GlobalOverlay"/>，主程序 2.0.6 起，与 <see cref="Overlay"/> 一起使用）：
    /// 用户不在本插件页面时（概览、其他插件等），主程序也把该分组弹出在当前页面中央，用于对端请求连接等需要立刻处理的提示；
    /// 不跳转页面、不推动页面内容，点浮层外不关闭（只能通过分组内按钮处理）。在本插件页面时与普通浮层相同。旧主程序忽略。
    /// </summary>
    [JsonPropertyName("global")]
    public bool Global { get; set; }

    /// <summary>
    /// 分组内页签（<see cref="UiFeatures.SectionTabs"/>）：标题下显示一行页签，控件按 <see cref="UiItem.Tab"/> 归属页签，只显示当前页签的控件
    /// （不带 <c>tab</c> 的控件始终显示）。点击页签由宿主立即切换并回传 <c>{ key: 分组 id, action: "tab", value: 页签 id }</c>；
    /// 插件可用 <c>ui.updateValues</c> 的 <c>"tab:&lt;分组 id&gt;": 页签 id</c>（<see cref="UiTabsKey"/>）切换。旧主程序忽略，显示全部控件。
    /// </summary>
    [JsonPropertyName("tabs")]
    public List<UiTab>? Tabs { get; set; }

    /// <summary>初始页签 id（<see cref="Tabs"/>）；缺省为第一个。</summary>
    [JsonPropertyName("active_tab")]
    public string? ActiveTab { get; set; }
}

/// <summary>分组页签（<see cref="UiSection.Tabs"/>）。</summary>
public sealed class UiTab
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    /// <summary>页签文字前的图标（<see cref="UiIconNames"/>），可缺省。</summary>
    [JsonPropertyName("icon")]
    public string? Icon { get; set; }

    /// <summary>页签文字后的计数小标签（如未读数），可缺省；可用 <c>"tab_badge:&lt;分组 id&gt;:&lt;页签 id&gt;"</c> 更新。</summary>
    [JsonPropertyName("badge")]
    public string? Badge { get; set; }
}

/// <summary><see cref="UiSection.Tabs"/> 的值键。</summary>
public static class UiTabsKey
{
    public const string Prefix = "tab:";

    /// <summary>切换分组页签的值键，例如 <c>tab:share_panel</c>。</summary>
    public static string Key(string sectionId) => Prefix + sectionId;

    /// <summary>页签计数小标签的值键，例如 <c>tab_badge:history:images</c>（值为字符串，空串隐藏）。</summary>
    public static string BadgeKey(string sectionId, string tabId) => $"tab_badge:{sectionId}:{tabId}";
}

/// <summary>
/// 图片资源引用（<see cref="HostFeatures.Assets"/>）：插件用 <c>ui.putAssets</c> 上传一次图片，之后在任何图片字段
/// （<c>image</c> 的 value、<c>tile_grid</c> / <c>card_list</c> 的 <c>image</c>、<c>source_picker</c> 的 <c>thumbnail_base64</c>、<c>canvas</c> 的图片形状）写 <c>"asset:&lt;id&gt;"</c> 引用，
/// 同一张图不必随每次刷新重发；重新上传同 id 的资源时，所有引用处自动刷新。
/// </summary>
public static class UiAssetRef
{
    public const string Prefix = "asset:";

    public static string Of(string assetId) => Prefix + assetId;

    /// <summary>值是否为资源引用；是时给出资源 id。</summary>
    public static bool TryParse(string? value, out string assetId)
    {
        if (value is not null && value.StartsWith(Prefix, StringComparison.Ordinal) && value.Length > Prefix.Length)
        {
            assetId = value[Prefix.Length..];
            return true;
        }
        assetId = string.Empty;
        return false;
    }
}

public sealed class UiItem
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// Supported: switch, select, segmented, source_picker, input, number, status, button, table, chart, viewport,
    /// text, alert, badge, divider, progress, slider, checkbox, radio, checklist, textarea, password, link, image,
    /// key_value, stats, button_group, card_list, screen_layout,
    /// icon_button / file_list / drop_zone / path / chips / tile_grid（<see cref="UiFeatures"/> 声明后可用）
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "status";

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("column")]
    public string? Column { get; set; }

    [JsonPropertyName("stacked")]
    public bool Stacked { get; set; }

    [JsonPropertyName("primary")]
    public bool Primary { get; set; }

    [JsonPropertyName("active_tab")]
    public string? ActiveTab { get; set; }

    [JsonPropertyName("tabs")]
    public List<UiSelectOption>? Tabs { get; set; }

    [JsonPropertyName("cards")]
    public List<UiSourceCard>? Cards { get; set; }

    [JsonPropertyName("value")]
    public JsonElement? Value { get; set; }

    [JsonPropertyName("placeholder")]
    public string? Placeholder { get; set; }

    /// <summary>
    /// 固定宽度（像素，主程序 2.2.3 起）：<c>select</c> / <c>input</c> 使用；紧凑工具栏里不带标签的 <c>input</c> 也因此与按钮排在同一行。
    /// 省略时按默认宽度；旧主程序忽略。
    /// </summary>
    [JsonPropertyName("width")]
    public double? Width { get; set; }

    [JsonPropertyName("min")]
    public double? Min { get; set; }

    [JsonPropertyName("max")]
    public double? Max { get; set; }

    [JsonPropertyName("unit")]
    public string? Unit { get; set; }

    /// <summary>slider 的步进值。</summary>
    [JsonPropertyName("step")]
    public double? Step { get; set; }

    /// <summary>alert / badge 的样式：info、success、warning、error。</summary>
    [JsonPropertyName("severity")]
    public string? Severity { get; set; }

    /// <summary>link 点击时用系统浏览器打开的地址（仅限 http/https）。</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("danger")]
    public bool Danger { get; set; }

    /// <summary>
    /// button 的配色（<see cref="UiItemStyles"/>，宿主 <c>ui_features</c> 含 <c>item_style</c> 时生效）：<c>success</c> 绿色、<c>accent</c> 蓝色、<c>danger</c> 红色。
    /// 可缺省；旧主程序忽略该字段，按 <see cref="Danger"/> / <see cref="Primary"/> 显示，所以需要红色时仍应同时设置 <c>danger: true</c>。
    /// </summary>
    [JsonPropertyName("style")]
    public string? Style { get; set; }

    /// <summary>
    /// 图标（<see cref="UiIconNames"/>）：<c>button</c> 显示在文字前，<c>icon_button</c> 只显示图标，<c>drop_zone</c> / <c>path</c> 与页面标题行的 <c>status</c> 也可用。
    /// 主程序 <c>ui_features</c> 含 <c>section_header</c> 时生效，旧主程序忽略；未知名称不显示图标。
    /// </summary>
    [JsonPropertyName("icon")]
    public string? Icon { get; set; }

    /// <summary>
    /// <c>drop_zone</c> 的“⋯”菜单（<see cref="UiFeatures.DropZone"/>）：菜单项 <c>{ id, label, checked?, disabled?, items? }</c> 或 <c>{ separator: true }</c>，
    /// 格式与 <c>screen_layout</c> 的 <c>menu</c> 相同；选中后回传 <c>action: "menu"</c>，value 为菜单项 id。
    /// </summary>
    [JsonPropertyName("menu")]
    public JsonElement? Menu { get; set; }

    [JsonPropertyName("disabled")]
    public bool Disabled { get; set; }

    [JsonPropertyName("options")]
    public List<UiSelectOption>? Options { get; set; }

    [JsonPropertyName("columns")]
    public List<UiTableColumn>? Columns { get; set; }

    [JsonPropertyName("row_actions")]
    public List<UiRowAction>? RowActions { get; set; }

    [JsonPropertyName("rows")]
    public List<Dictionary<string, JsonElement>>? Rows { get; set; }

    /// <summary>初始是否隐藏（<see cref="UiFeatures.Visibility"/>），用 <c>"visible:&lt;key&gt;"</c> 切换，含义同 <see cref="UiSection.Hidden"/>。</summary>
    [JsonPropertyName("hidden")]
    public bool? Hidden { get; set; }

    /// <summary><c>table</c> 每页行数（<see cref="UiFeatures.TablePaging"/>）：超过时底部显示翻页；在 <c>fill</c> 分组里改为虚拟化滚动、不分页。旧主程序忽略（显示全部行）。</summary>
    [JsonPropertyName("page_size")]
    public int? PageSize { get; set; }

    /// <summary>
    /// <c>table</c> 行可展开（<see cref="UiFeatures.TableRowDetail"/>）：点击行回传 <c>action: "toggle"</c> + <c>row_id</c>；
    /// 行数据带 <c>detail: { items: [{ label, value }], note?, chart? }</c> 时在该行下方展开详情。旧主程序忽略。
    /// </summary>
    [JsonPropertyName("expandable")]
    public bool Expandable { get; set; }

    /// <summary>所属页签 id（分组带 <see cref="UiSection.Tabs"/> 时，<see cref="UiFeatures.SectionTabs"/>）；缺省为始终显示。</summary>
    [JsonPropertyName("tab")]
    public string? Tab { get; set; }

    /// <summary>
    /// <c>tile_grid</c> 可选中（<see cref="UiFeatures.TileSelect"/>）：点击格子由宿主立即高亮并回传 <c>action: "select"</c> + <c>row_id</c>；
    /// 格子带 <c>selected: true</c> 时为选中项。用于选源、选主题等“从一组缩略图里选一个”。
    /// </summary>
    [JsonPropertyName("selectable")]
    public bool Selectable { get; set; }

    /// <summary>
    /// <c>card_list</c> 整卡点击操作（<see cref="UiFeatures.CardClick"/>）：非空时，点击卡片任意位置（除右侧操作按钮外）
    /// 回传 <c>action: card_action</c> + <c>row_id</c>，并显示手型光标与悬停高亮。旧主程序忽略。
    /// </summary>
    [JsonPropertyName("card_action")]
    public string? CardAction { get; set; }
}

/// <summary><see cref="UiFeatures.Overlay"/> 浮层分组的约定。</summary>
public static class UiOverlay
{
    /// <summary>浮层被点外面或 Esc 关闭时回传的 action（key 为分组 id）。</summary>
    public const string DismissAction = "dismiss";
}

/// <summary><see cref="UiFeatures.Visibility"/> 的值键。</summary>
public static class UiVisibility
{
    public const string Prefix = "visible:";

    /// <summary>分组 id 或控件 key 对应的显示状态键，例如 <c>visible:console</c>。</summary>
    public static string Key(string idOrKey) => Prefix + idOrKey;
}

/// <summary><see cref="UiItem.Style"/> 的取值。</summary>
public static class UiItemStyles
{
    /// <summary>绿色（如“同意”）。</summary>
    public const string Success = "success";

    /// <summary>蓝色强调色。</summary>
    public const string Accent = "accent";

    /// <summary>红色（与 <c>danger: true</c> 相同）。</summary>
    public const string Danger = "danger";

    /// <summary>描边按钮（透明底 + 边框，<c>file_list</c> 行按钮，<see cref="UiFeatures.FileList"/>）。</summary>
    public const string Outline = "outline";

    /// <summary><c>item_list</c> 单行显示：说明（subtitle）接在标题后面同一行，放不下时截断（主程序 2.2.3 起；旧主程序仍分两行）。</summary>
    public const string Inline = "inline";

    /// <summary><c>item_list</c> 单行、宽度够时两列（<see cref="UiFeatures.ItemListGrid"/>，主程序 3.0.4 起）。</summary>
    public const string InlineGrid = "inline_grid";

    /// <summary>
    /// 叠在画面上（<see cref="UiFeatures.ViewportOverlay"/>，主程序 2.2.5 起）：<c>viewport</c> 所在分组里带这个样式的 <c>chips</c>
    /// 显示在画面左上角（约 2/3 不透明，不挡键鼠输入）。
    /// </summary>
    public const string Overlay = "overlay";

    /// <summary>下划线文字链接（<c>path</c> 的操作，<see cref="UiFeatures.PathBar"/>）。</summary>
    public const string Link = "link";

    /// <summary>隐藏 <c>file_list</c> 底部的边线。旧主程序忽略。</summary>
    public const string NoBottomBorder = "no_bottom_border";

    /// <summary>在 <c>path</c> 上方显示分割线。旧主程序忽略。</summary>
    public const string TopDivider = "top_divider";

    /// <summary>
    /// 只显示图标（主程序 2.2.5 起）：<c>item_list</c> 的行操作显示为 32×32 图标按钮，<c>label</c> 作悬停提示（须带 <c>icon</c>）；
    /// <c>icon_button</c> 带 <see cref="Accent"/> 时为蓝底白色图标。旧主程序按带图标的文字按钮显示。
    /// </summary>
    public const string Icon = "icon";
}

/// <summary>
/// 声明式界面的内置图标名（<see cref="UiItem.Icon"/>、<see cref="UiSection.Icon"/>、<c>file_list</c> 行的 <c>icon</c>）。
/// 未知名称不显示图标（<c>file_list</c> 行显示为 <see cref="File"/>）。
/// </summary>
public static class UiIconNames
{
    public const string Folder = "folder";
    public const string File = "file";
    public const string Document = "document";
    public const string Archive = "archive";
    public const string Image = "image";
    public const string Video = "video";
    public const string Audio = "audio";
    public const string Code = "code";
    public const string Download = "download";
    public const string Upload = "upload";
    public const string Refresh = "refresh";
    public const string Plus = "plus";
    public const string External = "external";
    public const string More = "more";
    public const string CheckCircle = "check_circle";
    public const string Warning = "warning";
    public const string FilePlus = "file_plus";
    public const string Settings = "settings";
    public const string Trash = "trash";
    /// <summary>复制（主程序 2.2.8 起）。</summary>
    public const string Copy = "copy";
    public const string Edit = "edit";
    public const string Monitor = "monitor";
    /// <summary>无线信号（如“共享已开启”，配合 <c>severity: success</c> 显示为绿色）。</summary>
    public const string Wifi = "wifi";
    /// <summary>带 X 的无线信号（如“共享已暂停”，配合 <c>severity: error</c> 显示为红色）。</summary>
    public const string WifiOff = "wifi_off";
    /// <summary>地球（主程序 3.0.2 起；插件中心“公用网络”标签）。</summary>
    public const string Globe = "globe";
    /// <summary>锁（主程序 3.0.2 起；插件中心“专用网络”标签）。</summary>
    public const string Lock = "lock";
    /// <summary>云（主程序 3.0.2 起；插件中心“无需网络”标签）。</summary>
    public const string Cloud = "cloud";
    /// <summary>向右箭头（主程序 2.1.0 起；<c>tree</c> 的收起状态）。</summary>
    public const string ChevronRight = "chevron_right";
    /// <summary>向下箭头（主程序 2.1.0 起；<c>tree</c> 的展开状态）。</summary>
    public const string ChevronDown = "chevron_down";
    /// <summary>链接 / 连接（主程序 2.1.0 起）。</summary>
    public const string Link = "link";
    /// <summary>用户 / 设备（主程序 2.1.0 起）。</summary>
    public const string User = "user";
    /// <summary>播放（主程序 2.1.0 起）。</summary>
    public const string Play = "play";
    /// <summary>停止（主程序 2.1.0 起）。</summary>
    public const string Stop = "stop";
    /// <summary>鼠标（主程序 2.1.0 起；如“允许远控”）。</summary>
    public const string Mouse = "mouse";
    /// <summary>扬声器（主程序 2.1.0 起；如“共享声音”）。</summary>
    public const string Volume = "volume";
    /// <summary>重启（带三角的回转箭头，主程序 2.2.14 起）。</summary>
    public const string Restart = "restart";
    /// <summary>电源（如“开机自启”，主程序 2.2.14 起）。</summary>
    public const string Power = "power";
    /// <summary>断开连接（锁链 + X，主程序 2.2.14 起）。</summary>
    public const string Unlink = "unlink";
    /// <summary>关闭 / 取消（X，主程序 3.0.2 起）。</summary>
    public const string Close = "close";
    /// <summary>确认 / 保存（对勾，主程序 3.0.2 起）。</summary>
    public const string Check = "check";
}

/// <summary>按文件名选择 <c>file_list</c> 行图标（<see cref="UiIconNames"/>），插件与宿主共用。</summary>
public static class UiFileKinds
{
    private static readonly Dictionary<string, string> ByExtension = Build();

    private static Dictionary<string, string> Build()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string icon, params string[] exts)
        {
            foreach (var e in exts) map["." + e] = icon;
        }
        Add(UiIconNames.Archive, "zip", "7z", "rar", "tar", "gz", "tgz", "bz2", "xz", "zst", "cab", "iso");
        Add(UiIconNames.Image, "png", "jpg", "jpeg", "gif", "bmp", "webp", "heic", "heif", "tif", "tiff", "svg", "ico", "psd", "raw");
        Add(UiIconNames.Video, "mp4", "mkv", "mov", "avi", "wmv", "flv", "webm", "m4v");
        Add(UiIconNames.Audio, "mp3", "wav", "flac", "aac", "ogg", "m4a", "wma", "opus");
        Add(UiIconNames.Code, "c", "h", "cpp", "hpp", "cs", "java", "kt", "go", "rs", "py", "js", "ts", "tsx", "jsx", "json", "xml", "yaml", "yml", "toml", "html", "css", "sh", "ps1", "sql");
        Add(UiIconNames.Document, "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "md", "rtf", "odt", "ods", "odp", "csv", "epub", "pages", "numbers", "key");
        return map;
    }

    /// <summary>按扩展名返回图标名：压缩包、图片、视频、音频、代码、文档，其余为 <see cref="UiIconNames.File"/>。</summary>
    public static string ForFileName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return UiIconNames.File;
        string ext = System.IO.Path.GetExtension(fileName);
        return ByExtension.TryGetValue(ext, out var icon) ? icon : UiIconNames.File;
    }
}

/// <summary><c>file_list</c> 行状态文字的颜色（<c>status.tone</c>）。</summary>
public static class UiTones
{
    public const string Muted = "muted";
    public const string Accent = "accent";
    public const string Success = "success";
    public const string Warning = "warning";
    public const string Error = "error";
}

/// <summary>
/// <c>plugin.hello</c> 应答中 <c>ui_features</c> 的取值：宿主渲染器支持的扩展界面能力（2.0.0 正式版之后加入）。
/// 旧主程序不返回 <c>ui_features</c>，视为都不支持；插件按它决定是否走降级界面，不要按版本号猜测。
/// </summary>
public static class UiFeatures
{
    /// <summary>配对设备按钮支持页面操作、设备状态提示和浮层锚点，标题栏支持搜索输入框。</summary>
    public const string TitleBar = "title_bar";

    /// <summary>button 支持 <c>style</c> 配色。</summary>
    public const string ItemStyle = "item_style";

    /// <summary><c>screen_layout</c> 右键显示器时回传 <c>action: "context"</c>（value 为显示器 id）。</summary>
    public const string ScreenLayoutContext = "screen_layout_context";

    /// <summary><c>screen_layout</c> 的 value 支持 <c>pointer</c>：在显示器内的精确位置绘制鼠标指针。</summary>
    public const string ScreenLayoutPointer = "screen_layout_pointer";

    /// <summary>
    /// <c>screen_layout</c> 的显示器可带 <c>menu</c>（右键菜单项 <c>{ id, label, checked?, disabled?, items? }</c> 或 <c>{ separator: true }</c>）：
    /// 右键显示器时在鼠标处弹出菜单，选中后回传 <c>action: "menu"</c>，value 为 <c>{ screen, item }</c>。
    /// </summary>
    public const string ScreenLayoutMenu = "screen_layout_menu";

    /// <summary>
    /// 卡片标题行扩展：<see cref="UiSection.Icon"/>、<see cref="UiSection.HeaderItems"/>（徽标、按钮、图标按钮）、<c>layout: "header"</c> 页面标题行，
    /// 以及 <see cref="UiItem.Icon"/>（按钮图标）与 <c>icon_button</c> 控件。
    /// </summary>
    public const string SectionHeader = "section_header";

    /// <summary>
    /// <c>file_list</c> 文件列表：每行 <c>{ id, icon, title, subtitle?, status?, progress?, actions?, menu? }</c>，
    /// 点击行按钮或菜单项回传 <c>action: &lt;id&gt;</c> + <c>row_id</c>。
    /// </summary>
    public const string FileList = "file_list";

    /// <summary><c>drop_zone</c> 拖放区：点击回传 <c>pick</c>，从系统拖入文件回传 <c>drop</c>（value 为本地路径数组），“⋯”菜单回传 <c>menu</c>。</summary>
    public const string DropZone = "drop_zone";

    /// <summary><c>path</c> 路径行：图标 + 标签 + 路径（过长时中间省略），<c>row_actions</c> 为“更改”链接与靠右的操作，点击回传 action id，value 为路径。</summary>
    public const string PathBar = "path_bar";

    /// <summary>
    /// 分组 / 控件的 <c>hidden</c> 与 <c>"visible:&lt;id&gt;"</c> 显示切换，展开与收起带 180ms 高度与透明度过渡（<see cref="UiVisibility"/>）。
    /// </summary>
    public const string Visibility = "visibility";

    /// <summary>
    /// 行操作带 <c>menu</c>（<see cref="UiRowAction.Menu"/>，<c>table</c> / <c>item_list</c>）：点击按钮在旁边弹出菜单，
    /// 选中后回传 <c>action: &lt;操作 id&gt;</c> + <c>row_id</c> + <c>value: &lt;菜单项 id&gt;</c>。
    /// </summary>
    public const string RowActionMenu = "row_action_menu";

    /// <summary><c>item_list</c> 紧凑列表：每行 <c>{ id, title, subtitle?, tip?, dot?, status? }</c>（<c>tip</c> 为说明的悬停提示，主程序 2.2.4 起） + 右侧行操作（<c>row_actions</c>，支持 <c>style</c> 与 <c>menu</c>）。</summary>
    public const string ItemList = "item_list";

    /// <summary><c>activity</c> 任务状态行：转圈或进度条 + 文字 + 说明 + 右侧按钮，value 为 <c>{ text, sub?, busy?, progress?, severity?, actions? }</c>。</summary>
    public const string Activity = "activity";

    /// <summary><c>metrics</c> 大号指标行：value 为 <c>{ title?, severity?, actions?, items: [{ label, value, unit?, tone? }], note? }</c>。</summary>
    public const string Metrics = "metrics";

    /// <summary><c>table</c> 的 <c>page_size</c> 分页。</summary>
    public const string TablePaging = "table_paging";

    /// <summary><c>table</c> 的 <c>expandable</c> 行展开详情。</summary>
    public const string TableRowDetail = "table_row_detail";

    /// <summary>分组 <c>fill</c> 占满页面剩余高度，其中的表格虚拟化滚动。</summary>
    public const string SectionFill = "section_fill";

    /// <summary>分组 <c>overlay</c>：弹出为覆盖在页面上方的浮层，不推动页面内容（主程序 2.0.6 起，见 <see cref="UiSection.Overlay"/>）。</summary>
    public const string Overlay = "overlay";

    /// <summary>分组 <c>global</c>：浮层在任何页面都弹出（对端请求等），插件不必跳转到自己的页面（主程序 2.0.6 起，见 <see cref="UiSection.Global"/>）。</summary>
    public const string GlobalOverlay = "global_overlay";

    /// <summary>
    /// <c>chips</c> 紧凑标签行（主程序 2.0.8 起）：value 为 <c>[{ text, tip?, icon?, severity? }]</c>，标签宽度随文字，
    /// <c>tip</c> 悬停显示完整说明；severity 缺省为灰色。用于把状态 / 能力等长文字压成几个小标签。
    /// </summary>
    public const string Chips = "chips";

    /// <summary>
    /// <c>tile_grid</c> 缩略图网格（主程序 2.0.8 起）：value 为 <c>[{ id, image_base64?, placeholder?, chips: [chip], actions: [{ id, label, style?, disabled? }] }]</c>，
    /// 每格缩略图占满宽度、按图片比例，下面一行小标签和操作按钮；点按钮回传 <c>action: 操作 id</c> + <c>row_id</c>，点缩略图等同第一个可用操作。
    /// </summary>
    public const string TileGrid = "tile_grid";

    /// <summary>
    /// <c>viewport</c> 的居中提示（主程序 2.0.12 起）：更新 viewport 控件的 value 为 <c>{ message }</c>（或字符串），
    /// message 非空时画面区域显示深色背景与居中文字（原生画面暂时隐藏），为空时恢复显示画面。
    /// 紧凑工具栏里不带 label 的 <c>select</c> 与按钮排在同一行。
    /// </summary>
    public const string ViewportMessage = "viewport_message";

    /// <summary><c>layout: "viewer"</c> 使用无边距画面；viewport 的 <c>value</c> 可提供 session、width、height 用于初次调整窗口。</summary>
    public const string ViewerLayout = "viewer_layout";

    /// <summary>分组 <c>tabs</c> 页签与控件 <c>tab</c> 归属（主程序 2.1.0 起，见 <see cref="UiSection.Tabs"/>）。</summary>
    public const string SectionTabs = "section_tabs";

    /// <summary>
    /// <c>tile_grid</c> 扩展（主程序 2.1.0 起）：<c>selectable</c> 选中高亮（<see cref="UiItem.Selectable"/>），格子的 <c>title</c> / <c>subtitle</c> 文字、
    /// <c>image</c>（base64 或 <c>asset:id</c>），以及 <c>min</c> 指定最小格宽（自动列数，缺省为固定两栏）。
    /// </summary>
    public const string TileSelect = "tile_select";

    /// <summary>
    /// <c>chart</c> 扩展（主程序 2.1.0 起）：序列可带 <c>kind</c>（<c>line</c> 缺省 / <c>area</c> 面积 / <c>bar</c> 柱状）；
    /// 顶层 <c>x_labels</c>（柱状图的分类名，按 x 取整索引）与 <c>y_max</c>（固定纵轴上限）。
    /// </summary>
    public const string ChartKinds = "chart_kinds";

    /// <summary>
    /// <c>tree</c> 树形列表（主程序 2.1.0 起）：value 为节点数组 <c>[{ id, title, subtitle?, icon?, status?, tone?, expanded?, children?: [...], actions?: [{ id, label?, icon?, style? }], menu? }]</c>。
    /// 展开 / 收起由宿主处理并回传 <c>toggle</c>（row_id，value 为是否展开）；点击行回传 <c>select</c>；行按钮回传其 id；菜单回传 <c>menu</c>（value 为菜单项 id）。
    /// </summary>
    public const string Tree = "tree";

    /// <summary>
    /// <c>canvas</c> 自绘画布（主程序 2.1.0 起）：插件给出矢量形状，宿主绘制并把点击 / 拖动 / 右键回传给插件，
    /// 用于拓扑图、平面图、自定义示意图等现有控件做不到的界面。格式见《插件开发规范》4.11 节。
    /// </summary>
    public const string Canvas = "canvas";

    /// <summary>
    /// 顶栏小标签（主程序 2.1.0 起）：<c>layout: "title"</c> 的分组不进页面，其中的 <c>chips</c> 显示在主窗口顶栏页面标题右侧
    /// （只允许 <c>chips</c>，多个 <c>chips</c> 之间用细竖线分隔），用于页面级状态与本机能力。独立窗口 / 旧主程序里按普通小标签行显示在页面顶部。
    /// </summary>
    public const string TitleChips = "title_chips";

    /// <summary>
    /// 图标开关（主程序 2.1.0 起）：带 <c>icon</c> 的 <c>switch</c> / <c>checkbox</c> 显示为图标按钮，关闭时图标右下角带叉号，
    /// 悬停提示为“开启 / 关闭 + label”（禁用时为 <c>subtitle</c>）；相邻的图标开关排成一行，紧挨在前面的 <c>segmented</c> 与它们同一行（在左侧）。
    /// </summary>
    public const string IconToggle = "icon_toggle";

    /// <summary>
    /// 顶栏小控件（主程序 2.2.1 起）：<c>layout: "title"</c> 分组里除 <c>chips</c> 外还可放图标开关、<c>icon_button</c>、<c>button</c>、<c>select</c>，
    /// 按顺序显示在顶栏（高 30，<c>select</c> 不显示标签、<c>label</c> 作悬停提示），相邻控件为一段，与 <c>chips</c> 之间用细竖线分隔。
    /// 用于观看画面等需要占满页面的工具栏。旧主程序忽略这些控件：插件应按能力退回页面内的工具栏。
    /// </summary>
    public const string TitleControls = "title_controls";

    /// <summary>
    /// 顶栏数字框（主程序 3.0.8 起）：<c>layout: "title"</c> 分组里的 <c>number</c> 显示为紧凑输入框（高 30，<c>label</c> 作悬停提示，<c>unit</c> 显示在右侧），
    /// 回车、失去焦点或滚轮 / 上下键调节时回传。旧主程序忽略顶栏里的 <c>number</c>：插件应按能力退回 <c>select</c>。
    /// </summary>
    public const string TitleNumber = "title_number";

    /// <summary>
    /// 画面上的小标签（主程序 2.2.5 起）：<c>viewport</c> 所在分组里 <c>style: "overlay"</c> 的 <c>chips</c> 显示在画面左上角，约 2/3 不透明、不挡键鼠输入，
    /// 用于观看对象、分辨率、解码方式等，顶栏不再拥挤。原生子窗口嵌入（hwnd）时画面会盖住叠加层，这些小标签改为排在画面上方。
    /// 旧主程序不显示 viewport 分组里的其他控件：插件应按能力退回顶栏小标签。
    /// </summary>
    public const string ViewportOverlay = "viewport_overlay";

    /// <summary>
    /// 紧凑列表的勾选列（主程序 2.2.5 起）：<c>item_list</c> 带 <c>columns</c> 时，每列在行右侧（行操作之前）显示一个复选框，
    /// 列表上方有一行列头（徽标 <c>badge</c> / <c>color</c> 与勾选数量，<c>label</c> 作悬停提示）。行数据 <c>checks: { "&lt;列 key&gt;": true/false }</c>，
    /// 省略的列不显示复选框，<c>checks_disabled: ["&lt;列 key&gt;"]</c> 的列禁用。点击回传 <c>action: "check"</c>、<c>row_id</c> 与
    /// <c>value: { column, checked }</c>（宿主先更新显示）。用于“每行写入哪些应用”这类多选，不用逐行打开菜单。旧主程序不显示：插件应退回行操作菜单。
    /// </summary>
    public const string ItemListChecks = "item_list_checks";

    /// <summary>
    /// 勾选列的文字链接（主程序 2.2.9 起）：<c>item_list</c> 带 <c>columns</c> 时，<c>style: "link"</c> 的行操作（如“登录”）紧跟在行标题后面（靠左，3.0.0 起；2.2.9–2.2.15 排在复选框左侧），
    /// 不占最右侧行操作槽的宽度；其余行操作仍在最右侧。旧主程序把它排在复选框右侧的行操作槽里：插件应退回“⋯”菜单项。
    /// </summary>
    public const string ItemListCheckLinks = "item_list_check_links";

    /// <summary>
    /// 勾选列的地址（主程序 3.0.0 起）：<c>item_list</c> 带 <c>columns</c> 时，行的 <c>addr</c>（如 <c>10.10.0.9:65002</c>）显示在复选框左侧，
    /// 固定宽度（按 <c>255.255.255.255:65535</c> 预留）、靠右对齐，空串只占位。旧主程序不显示。
    /// </summary>
    public const string ItemListCheckAddr = "item_list_check_addr";

    /// <summary>
    /// <c>item_list</c> 行可展开（主程序 3.0.2 起）：控件设 <c>expandable: true</c>，行数据带 <c>detail</c>
    /// （<c>[{ title, text? }]</c> 逐行显示，或一段文字如“正在读取…”）的行左侧有箭头，点击行展开 / 收起，回传 <c>action: "toggle"</c> +
    /// <c>row_id</c> + <c>value: { expanded }</c>（插件可在展开时刷新详情）。行数据更新后保持展开状态。旧主程序不显示详情。
    /// </summary>
    public const string ItemListExpand = "item_list_expand";

    /// <summary>
    /// <c>item_list</c> 两列单行（主程序 3.0.4 起）：<c>style: "inline_grid"</c>（<see cref="UiItemStyles.InlineGrid"/>）的行与 <c>inline</c> 相同，
    /// 宽度够时排成两列（每列不小于 260），不够时一列。旧主程序按普通两行显示。
    /// </summary>
    public const string ItemListGrid = "item_list_grid";

    /// <summary>
    /// <c>network_config</c> EasyTier 网络配置编辑器（主程序 2.2.11 起）：与主程序网络配置页相同的普通设置 / 高级设置（含访问控制、端口转发）/ 运行日志标签，
    /// 编辑插件给出的一份 TOML。value 为 <c>{ toml, logs?, hostname?, dev_name?, busy?, restart_label?, tabs? }</c>（tabs 如 <c>["advanced","logs"]</c> 时只显示列出的标签，主程序 2.2.12 起）；
    /// 回传 <c>action: "save"</c> / <c>"save_restart"</c>（value 为编辑后的 TOML）与 <c>"refresh_logs"</c>。
    /// 分组只含这一个控件且没有标题时，编辑器本身就是卡片（可与 <c>fill</c> 一起占满剩余高度）。
    /// </summary>
    public const string NetworkConfig = "network_config";

    /// <summary>
    /// <c>card_list</c> 整卡点击（主程序 3.1.0 起）：控件设 <c>card_action</c>（如 <c>"copy"</c>）时，
    /// 点击卡片任意区域（除按钮外）直接触发该操作，省去单独的操作按钮。旧主程序忽略。
    /// </summary>
    public const string CardClick = "card_click";

    /// <summary>
    /// 整页文件拖放（<see cref="UiPageSchema.FileDrop"/>，主程序 3.1.9 起）：检测到从系统拖动文件进入插件区域时，
    /// 整个插件区域自动铺满拖放覆盖层，松开后回传 <c>action: "drop"</c>（value 为本地路径数组），无需先点击展开。
    /// </summary>
    public const string PageFileDrop = "page_file_drop";

    /// <summary>
    /// 分组标题行内联可点胶囊标签（主程序 3.2.5 起）：<see cref="UiSection.HeaderItems"/> 支持 <c>chips</c>；
    /// 标签支持 <c>id</c>（点击回传 <c>action: "click"</c> + <c>row_id</c>）、<c>pill: true</c>（圆点胶囊样式）与 <c>disabled</c>。
    /// </summary>
    public const string HeaderChips = "header_chips";

    /// <summary>
    /// 屏幕排列多组与写入锁支持（主程序 3.2.5 起）：<c>screen_layout</c> value 支持 <c>free_groups</c>（松手不强制贴边，允许多组并存）、
    /// <c>drag_events</c>（拖动开始/无位移结束回传 <c>drag_start</c> / <c>drag_end</c>）、<c>locked</c> / <c>lock_hint</c>（整画布锁定提示）、
    /// <c>placeholder</c>（空画布动态提示）与屏幕项的 <c>badge</c> / <c>badge_severity</c>（角落角标）。
    /// </summary>
    public const string ScreenLayoutGroups = "screen_layout_groups";

    /// <summary>本宿主支持的全部能力。</summary>
    public static readonly string[] All = [ItemStyle, ScreenLayoutContext, ScreenLayoutPointer, ScreenLayoutMenu, SectionHeader, FileList, DropZone, PathBar,
        Visibility, RowActionMenu, ItemList, Activity, Metrics, TablePaging, TableRowDetail, SectionFill, Overlay, GlobalOverlay, Chips, TileGrid, ViewportMessage, ViewerLayout,
        SectionTabs, TileSelect, ChartKinds, Tree, Canvas, TitleBar, TitleChips, IconToggle, TitleControls, TitleNumber, ViewportOverlay, ItemListChecks, ItemListCheckLinks,
        NetworkConfig, ItemListCheckAddr, ItemListExpand, ItemListGrid, CardClick, PageFileDrop, HeaderChips, ScreenLayoutGroups];
}

public sealed class UiSelectOption
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public JsonElement Value { get; set; }

    /// <summary>选项文字颜色（<see cref="UiTones"/>，主程序 2.2.3 起 <c>select</c> 使用：下拉项与选中后的文字都用这个颜色）；旧主程序忽略。</summary>
    [JsonPropertyName("tone")]
    public string? Tone { get; set; }
}

public sealed class UiTableColumn
{
    /// <summary>可选的行数据字段，用作该单元格的悬停提示。</summary>
    [JsonPropertyName("tooltip_key")]
    public string? TooltipKey { get; set; }

    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    /// <summary>
    /// <c>item_list</c> 勾选列（<see cref="UiFeatures.ItemListChecks"/>）的列头小徽标：1~3 个字符（如应用名称的缩写），<see cref="Label"/> 作悬停提示。
    /// 省略时取 label 的第一个字符。
    /// </summary>
    [JsonPropertyName("badge")]
    public string? Badge { get; set; }

    /// <summary>勾选列列头徽标的底色（#RRGGBB）；省略时为灰色。</summary>
    [JsonPropertyName("color")]
    public string? Color { get; set; }

    /// <summary>
    /// 勾选列列头的图标（PNG 等，base64 或 <c>asset:&lt;id&gt;</c>，透明背景，按 22×22 显示）：给出时代替 <see cref="Badge"/>；
    /// 加载失败或旧主程序（2.2.7 之前）仍显示徽标，所以 badge / color 也要给。
    /// </summary>
    [JsonPropertyName("image")]
    public string? Image { get; set; }
}

public sealed class UiRowAction
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("when_key")]
    public string? WhenKey { get; set; }

    [JsonPropertyName("when_equals")]
    public JsonElement? WhenEquals { get; set; }

    /// <summary><c>path</c> 的操作样式（<see cref="UiItemStyles"/>）：<c>link</c> 为紧跟路径的下划线链接，其余靠右显示为文字按钮。<c>icon</c> 且 <see cref="Icon"/> 为已知图标时只显示图标（<c>item_list</c>，<c>card_list</c> 主程序 2.2.8 起）。</summary>
    [JsonPropertyName("style")]
    public string? Style { get; set; }

    /// <summary><c>path</c> 的操作图标（<see cref="UiIconNames"/>）；<c>external</c> 显示在文字后，其余在文字前。</summary>
    [JsonPropertyName("icon")]
    public string? Icon { get; set; }

    /// <summary>
    /// 点击后弹出的菜单（<see cref="UiFeatures.RowActionMenu"/>，<c>table</c> / <c>item_list</c>），格式同 <c>screen_layout</c> 的 <c>menu</c>。
    /// 行数据里的 <c>menus: { "&lt;操作 id&gt;": [...] }</c> 优先（可按行显示勾选状态）。选中后回传 <c>action: &lt;id&gt;</c>、<c>row_id</c> 与 <c>value: &lt;菜单项 id&gt;</c>；
    /// 旧主程序忽略菜单、直接回传 <c>action</c>（没有 value），插件应退回到页面内的选择。
    /// </summary>
    [JsonPropertyName("menu")]
    public JsonElement? Menu { get; set; }
}

public sealed class UiSourceCard
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("thumbnail_base64")]
    public string? ThumbnailBase64 { get; set; }
}

public sealed class UiSourcePickerState
{
    [JsonPropertyName("active_tab")]
    public string? ActiveTab { get; set; }

    [JsonPropertyName("selected_id")]
    public string? SelectedId { get; set; }

    [JsonPropertyName("cards")]
    public List<UiSourceCard>? Cards { get; set; }
}
