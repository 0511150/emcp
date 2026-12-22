using System.Text.Json;
using System.Text.Json.Serialization;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.Contracts.Ipc;

public static class IpcJsonContext
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed class JsonRpcMessage
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; set; } = "2.0";

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("params")]
    public JsonElement? Params { get; set; }

    [JsonPropertyName("result")]
    public JsonElement? Result { get; set; }

    [JsonPropertyName("error")]
    public JsonRpcError? Error { get; set; }
}

public sealed class JsonRpcError
{
    [JsonPropertyName("code")]
    public int Code { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class PluginHelloParams
{
    [JsonPropertyName("plugin_id")]
    public string PluginId { get; set; } = string.Empty;

    [JsonPropertyName("token")]
    public string Token { get; set; } = string.Empty;
}

public sealed class PluginHelloResult
{
    [JsonPropertyName("host_version")]
    public string HostVersion { get; set; } = "1.0.0";

    /// <summary>
    /// 宿主支持的通用扩展能力（<see cref="HostFeatures"/>，主程序 2.0.1 起），可缺省：旧宿主不返回，视为都不支持。
    /// 与 viewport 相关的能力仍在 <see cref="UiGetViewportHostResult.Features"/> 中声明。
    /// </summary>
    [JsonPropertyName("features")]
    public string[]? Features { get; set; }

    /// <summary>宿主是否声明了某项能力（大小写敏感，缺省视为不支持）。</summary>
    public bool HasFeature(string feature) =>
        Features is { } features && Array.IndexOf(features, feature) >= 0;

    /// <summary>
    /// 宿主声明式界面渲染器支持的扩展能力（<see cref="EasyTierExt.Contracts.Models.UiFeatures"/>），可缺省：旧宿主不返回，视为都不支持。
    /// </summary>
    [JsonPropertyName("ui_features")]
    public string[]? UiFeatures { get; set; }

    /// <summary>宿主是否声明了某项界面能力（大小写敏感，缺省视为不支持）。</summary>
    public bool HasUiFeature(string feature) =>
        UiFeatures is { } features && Array.IndexOf(features, feature) >= 0;
}

/// <summary><see cref="PluginHelloResult.Features"/> 的取值。</summary>
public static class HostFeatures
{
    /// <summary>支持 <c>ui.pickFiles</c>（宿主弹出“打开文件”对话框）。</summary>
    public const string PickFiles = "pick_files";

    /// <summary>支持 <c>ui.pickFolder</c>（宿主弹出“选择文件夹”对话框）。</summary>
    public const string PickFolder = "pick_folder";

    /// <summary>支持 <c>ui.openPath</c>（宿主用默认程序打开文件 / 文件夹，或在文件管理器中显示）。</summary>
    public const string OpenPath = "open_path";

    /// <summary>支持 <c>ui.notify</c>（主窗口顶栏的一行临时通知）。</summary>
    public const string Notify = "notify";

    /// <summary>
    /// <c>ui.notify</c> 可带 <c>actions</c> 按钮（主程序 2.1.0 起）：点击后通知关闭，宿主发送 <c>event.notifyAction</c>
    /// （<see cref="EventNotifyActionParams"/>）；旧宿主忽略按钮，只显示文字。
    /// </summary>
    public const string NotifyActions = "notify_actions";

    /// <summary>支持 <c>ui.putAssets</c> / <c>ui.removeAssets</c> 图片资源（主程序 2.1.0 起，引用写法见 <see cref="EasyTierExt.Contracts.Models.UiAssetRef"/>）。</summary>
    public const string Assets = "assets";

    /// <summary>
    /// 支持 <c>ui.showScreenLabels</c>（主程序 2.1.0 起）：在本机各显示器上显示大号标签（如“识别显示器”的编号），
    /// 插件不必为每个平台各写一份置顶窗口。
    /// </summary>
    public const string ScreenLabels = "screen_labels";

    /// <summary>支持 <c>gateway.register</c>：统一端口 65000 网关（见 <see cref="PortGatewayProtocol"/>，主程序 3.0.0 起）。</summary>
    public const string PortGateway = "port_gateway";
}

/// <summary>插件 → 宿主请求 <c>ui.putAssets</c>：上传（或替换）图片资源。返回 <c>{ ok: true }</c>。</summary>
public sealed class UiPutAssetsParams
{
    /// <summary>单个资源的大小上限（解码后的字节数）。</summary>
    public const int MaxAssetBytes = 4 * 1024 * 1024;

    /// <summary>每个插件最多保留的资源数；超出时最早上传的资源被丢弃。</summary>
    public const int MaxAssetsPerPlugin = 512;

    [JsonPropertyName("assets")]
    public List<UiAsset> Assets { get; set; } = [];
}

/// <summary>一张图片资源：<c>id</c> 为插件内唯一的名字（字母、数字、<c>-_.:</c>，最长 128），<c>data_base64</c> 为 PNG / JPEG / BMP / GIF / WebP 字节。</summary>
public sealed class UiAsset
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("data_base64")]
    public string DataBase64 { get; set; } = string.Empty;

    /// <summary>资源 id 是否合法。</summary>
    public static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');
}

/// <summary>插件 → 宿主请求 <c>ui.removeAssets</c>：删除资源（<c>ids</c> 为空时删除本插件的全部资源）。返回 <c>{ ok: true }</c>。</summary>
public sealed class UiRemoveAssetsParams
{
    [JsonPropertyName("ids")]
    public List<string>? Ids { get; set; }
}

/// <summary><c>ui.notify</c> 的按钮（<see cref="HostFeatures.NotifyActions"/>，最多 2 个）。</summary>
public sealed class UiNotifyAction
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;
}

/// <summary>宿主 → 插件通知 <c>event.notifyAction</c>：用户点击了通知上的按钮。</summary>
public sealed class EventNotifyActionParams
{
    /// <summary>通知的 id（<see cref="UiNotifyParams.Id"/>），插件没给时为空。</summary>
    [JsonPropertyName("notify_id")]
    public string? NotifyId { get; set; }

    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;
}

/// <summary>插件 → 宿主请求 <c>ui.showScreenLabels</c>：在本机显示器上显示大号标签，到时自动消失；新请求替换本插件之前的标签。返回 <c>{ ok: true }</c>。</summary>
public sealed class UiShowScreenLabelsParams
{
    public const int MaxLabels = 16;
    public const int MaxDurationMs = 10000;

    /// <summary>为空时清除本插件当前显示的标签。</summary>
    [JsonPropertyName("labels")]
    public List<UiScreenLabel> Labels { get; set; } = [];

    /// <summary>显示时长（毫秒），缺省 2500，最长 10 秒。</summary>
    [JsonPropertyName("duration_ms")]
    public int? DurationMs { get; set; }
}

/// <summary>
/// 一个屏幕标签：显示在桌面坐标（物理像素，与系统的显示器坐标一致）矩形 <c>x, y, w, h</c> 的中央；
/// 省略矩形时按 <c>display</c>（显示器序号，从 0 开始，按宿主枚举顺序）定位到该显示器中央。
/// </summary>
public sealed class UiScreenLabel
{
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    /// <summary>标签下方的小字（如设备名），可缺省。</summary>
    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("x")]
    public int? X { get; set; }

    [JsonPropertyName("y")]
    public int? Y { get; set; }

    [JsonPropertyName("w")]
    public int? W { get; set; }

    [JsonPropertyName("h")]
    public int? H { get; set; }

    [JsonPropertyName("display")]
    public int? Display { get; set; }
}

/// <summary>
/// 插件 → 宿主请求 <c>ui.notify</c>：在主窗口顶栏弹出一行临时通知（类似手机通知，浮在顶栏上，不改变布局）。
/// 宿主在文字前加上插件名称（“插件名 · 文本”），新通知替换旧通知。返回 <c>{ ok: true }</c>。
/// </summary>
public sealed class UiNotifyParams
{
    /// <summary>文本的最大长度（字符）；超出部分由宿主截断（末尾加省略号）。</summary>
    public const int MaxTextLength = 120;

    /// <summary>未指定 <see cref="DurationMs"/> 时的显示时长（毫秒）。</summary>
    public const int DefaultDurationMs = 4000;

    /// <summary><c>error</c> 级别未指定时长时的显示时长（毫秒）。</summary>
    public const int ErrorDurationMs = 6000;

    /// <summary>显示时长的下限（毫秒），更短的夹到此值。</summary>
    public const int MinDurationMs = 1500;

    /// <summary>显示时长的上限（毫秒），更长的夹到此值。</summary>
    public const int MaxDurationMs = 10000;

    /// <summary>通知文本：一行、精简（建议不超过 20 个汉字），不带时间戳与句号，不重复插件名。宿主去掉换行与控制字符。</summary>
    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    /// <summary>级别（<see cref="UiNotifySeverities"/>）：<c>info</c>（缺省）/ <c>success</c> / <c>warning</c> / <c>error</c>，未知取值按 <c>info</c> 处理。</summary>
    [JsonPropertyName("severity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Severity { get; set; }

    /// <summary>显示时长（毫秒），缺省为 4 秒（<c>error</c> 为 6 秒），夹在 1.5–10 秒之间。</summary>
    [JsonPropertyName("duration_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DurationMs { get; set; }

    /// <summary>通知按钮（<see cref="HostFeatures.NotifyActions"/>，最多 2 个），如“打开”“撤销”；带按钮的通知至少显示 6 秒。</summary>
    [JsonPropertyName("actions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UiNotifyAction>? Actions { get; set; }

    /// <summary>通知 id，随 <c>event.notifyAction</c> 回传，用于区分是哪条通知的按钮。</summary>
    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    /// <summary>通知最多带几个按钮。</summary>
    public const int MaxActions = 2;

    /// <summary>带按钮时显示时长的下限（毫秒）。</summary>
    public const int ActionMinDurationMs = 6000;

    /// <summary>按级别与请求的时长算出实际显示时长（毫秒）。</summary>
    public static int ResolveDurationMs(string? severity, int? durationMs) =>
        Math.Clamp(durationMs ?? (severity == UiNotifySeverities.Error ? ErrorDurationMs : DefaultDurationMs), MinDurationMs, MaxDurationMs);
}

/// <summary><see cref="UiNotifyParams.Severity"/> 的取值。</summary>
public static class UiNotifySeverities
{
    public const string Info = "info";
    public const string Success = "success";
    public const string Warning = "warning";
    public const string Error = "error";

    /// <summary>白名单内的取值原样返回，其余（含缺省、大小写不符）按 <see cref="Info"/> 处理。</summary>
    public static string Normalize(string? severity) =>
        severity is Success or Warning or Error ? severity : Info;
}

/// <summary>插件 → 宿主请求 <c>ui.openPath</c>：用系统默认程序打开本地文件 / 文件夹，或在文件管理器中显示。</summary>
public sealed class UiOpenPathParams
{
    /// <summary>路径的最大长度（字符）。</summary>
    public const int MaxPathLength = 4096;

    /// <summary>发起请求的菜单（必须是本插件清单声明的菜单，且该页面正在显示）。</summary>
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    /// <summary>本地绝对路径（必须存在）。</summary>
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    /// <summary>true：在文件管理器中显示（选中该项）；false：用默认程序打开文件 / 打开文件夹。</summary>
    [JsonPropertyName("reveal")]
    public bool Reveal { get; set; }
}

public sealed class UiOpenPathResult
{
    /// <summary>实际做法：true 表示在文件管理器中显示（插件要求的，或文件属于可执行 / 脚本等不直接打开的类型）。</summary>
    [JsonPropertyName("revealed")]
    public bool Revealed { get; set; }
}

/// <summary>插件 → 宿主请求 <c>ui.pickFiles</c>：弹出系统“打开文件”对话框。</summary>
public sealed class UiPickFilesParams
{
    /// <summary>对话框标题的最大长度（字符）；超出部分由宿主截断。</summary>
    public const int MaxTitleLength = 120;

    /// <summary>发起请求的菜单（必须是本插件清单声明的菜单，且该页面正在显示）。</summary>
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    /// <summary>对话框标题，可缺省；宿主去掉控制字符并截断到 <see cref="MaxTitleLength"/> 字。</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>是否允许多选。</summary>
    [JsonPropertyName("allow_multiple")]
    public bool AllowMultiple { get; set; }
}

public sealed class UiPickFilesResult
{
    /// <summary>所选文件的本地绝对路径；用户取消时为空数组（不是错误）。</summary>
    [JsonPropertyName("paths")]
    public string[] Paths { get; set; } = [];
}

/// <summary>插件 → 宿主请求 <c>ui.pickFolder</c>：弹出系统“选择文件夹”对话框。</summary>
public sealed class UiPickFolderParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string? Title { get; set; }
}

public sealed class UiPickFolderResult
{
    /// <summary>所选文件夹的本地绝对路径；用户取消时为 null。</summary>
    [JsonPropertyName("path")]
    public string? Path { get; set; }
}

public sealed class GetPeersParams
{
    [JsonPropertyName("network_id")]
    public string? NetworkId { get; set; }
}

public sealed class DiscoveryRegisterParams
{
    [JsonPropertyName("port")]
    public int Port { get; set; }

    [JsonPropertyName("proto")]
    public string Proto { get; set; } = "tcp";

    [JsonPropertyName("meta")]
    public JsonElement Meta { get; set; }

    [JsonPropertyName("network_ids")]
    public List<string>? NetworkIds { get; set; }
}

public sealed class DiscoveryUpdateMetaParams
{
    [JsonPropertyName("meta")]
    public JsonElement Meta { get; set; }

    [JsonPropertyName("network_ids")]
    public List<string>? NetworkIds { get; set; }
}

public sealed class UiSetSchemaParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    [JsonPropertyName("schema")]
    public UiPageSchema Schema { get; set; } = new();
}

public sealed class UiUpdateValuesParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    [JsonPropertyName("values")]
    public Dictionary<string, JsonElement> Values { get; set; } = [];
}

public sealed class UiNavigateToParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;
}

public sealed class UiGetViewportHostParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    /// <summary>
    /// 插件能用的嵌入方式（<see cref="ViewportModes"/>），按偏好排序，可缺省（主程序 2.2.0 起）：宿主选第一个本机支持的，
    /// 结果的 <see cref="UiGetViewportHostResult.Mode"/> 为实际采用的方式。缺省或都不支持时用平台默认（Windows hwnd，其他 shared_memory）。
    /// 同一菜单再次请求不同的方式时，宿主换用新的方式（旧画面作废）。
    /// </summary>
    [JsonPropertyName("modes")]
    public string[]? Modes { get; set; }
}

public sealed class UiGetViewportHostResult
{
    /// <summary>Windows 上为宿主容器 HWND；<see cref="Mode"/> 为 shared_memory 时恒为 0。</summary>
    [JsonPropertyName("hwnd")]
    public long Hwnd { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    /// <summary>
    /// 嵌入方式（主程序 2.0.0 起）：<c>hwnd</c>（Windows，插件 SetParent 到 <see cref="Hwnd"/>）
    /// 或 <c>shared_memory</c>（Linux / macOS，插件写共享内存帧，宿主负责绘制）。旧版主程序不返回该字段，按 hwnd 处理。
    /// </summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = ViewportModes.Hwnd;

    /// <summary>
    /// 宿主支持的 viewport 扩展能力（<see cref="ViewportFeatures"/>），可缺省：旧宿主不返回，视为都不支持。
    /// 2.0 宿主返回 <c>["popout","cursor"]</c>。
    /// </summary>
    [JsonPropertyName("features")]
    public string[]? Features { get; set; }

    /// <summary>
    /// shared_texture 模式：宿主渲染所用显卡的 LUID（DXGI_ADAPTER_DESC.AdapterLuid，低 32 位 + 高 32 位 &lt;&lt; 32）。
    /// 插件必须在这块显卡上创建 D3D11 设备与共享纹理。取不到时为 null（插件用默认显卡）。
    /// </summary>
    [JsonPropertyName("adapter_luid")]
    public long? AdapterLuid { get; set; }

    /// <summary>宿主是否声明了某项能力（大小写敏感，缺省视为不支持）。</summary>
    public bool HasFeature(string feature) =>
        Features is { } features && Array.IndexOf(features, feature) >= 0;
}

public static class ViewportModes
{
    public const string Hwnd = "hwnd";
    public const string SharedMemory = "shared_memory";

    /// <summary>
    /// Windows（主程序 2.2.0 起，渲染后端支持时）：插件在宿主给的显卡上解码并把画面写入 D3D11 共享纹理，宿主零拷贝显示，
    /// 并负责缩放、光标（ui.viewportCursor）、输入（event.viewportInput）与独立窗口。见 <see cref="UiAttachViewportTextureParams"/>。
    /// </summary>
    public const string SharedTexture = "shared_texture";
}

/// <summary><see cref="UiGetViewportHostResult.Features"/> 的取值。</summary>
public static class ViewportFeatures
{
    /// <summary>支持 <c>ui.setViewportPopout</c> 与 <c>event.viewportPopoutChanged</c>（独立窗口）。</summary>
    public const string Popout = "popout";

    /// <summary>支持 <c>ui.viewportCursor</c>（只对 shared_memory 模式有效）。</summary>
    public const string Cursor = "cursor";
}

/// <summary>插件 → 宿主请求 <c>ui.setViewportPopout</c>：把 viewport 画面弹出到独立窗口（或收回到页面）。</summary>
public sealed class UiSetViewportPopoutParams
{
    /// <summary>独立窗口标题的最大长度（字符）；超出部分由宿主截断。</summary>
    public const int MaxTitleLength = 120;

    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    /// <summary>true = 弹出到独立窗口；false = 收回到页面。重复请求幂等。</summary>
    [JsonPropertyName("popped_out")]
    public bool PoppedOut { get; set; }

    /// <summary>独立窗口标题（可缺省，缺省为“画面”）；宿主去掉控制字符并截断到 <see cref="MaxTitleLength"/> 字。</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }
}

public sealed class UiSetViewportPopoutResult
{
    /// <summary>请求处理后的实际状态。</summary>
    [JsonPropertyName("popped_out")]
    public bool PoppedOut { get; set; }
}

/// <summary>
/// 宿主 → 插件通知 <c>event.viewportPopoutChanged</c>：画面弹出 / 收回的每一次状态变化
/// （插件请求、用户关闭独立窗口、点“收回到页面”或宿主自行关闭）都会发送，插件按幂等处理。
/// </summary>
public sealed class EventViewportPopoutChangedParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    [JsonPropertyName("popped_out")]
    public bool PoppedOut { get; set; }
}

/// <summary><see cref="UiViewportCursorParams.Mode"/> 的取值。</summary>
public static class ViewportCursorModes
{
    /// <summary>系统默认光标，不叠加绘制。</summary>
    public const string Default = "default";

    /// <summary>主控：控件上的系统光标换成该形状（visible = false 时隐藏光标）。</summary>
    public const string System = "system";

    /// <summary>只看：系统光标保持默认箭头，在 (x, y) 处叠加绘制该形状（visible = false 时不绘制）。</summary>
    public const string Overlay = "overlay";

    public static bool IsValid(string? mode) => mode is Default or System or Overlay;
}

/// <summary>光标形状位图：RGBA PNG（base64），宽高 1–256，热点在位图范围内。</summary>
public sealed class ViewportCursorShape
{
    /// <summary>形状宽高上限（像素）。</summary>
    public const int MaxSize = 256;

    /// <summary><see cref="Png"/>（base64 文本）的最大长度：512 KB。</summary>
    public const int MaxPngBase64Length = 512 * 1024;

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("hotspot_x")]
    public int HotspotX { get; set; }

    [JsonPropertyName("hotspot_y")]
    public int HotspotY { get; set; }

    /// <summary>RGBA PNG 的 base64。</summary>
    [JsonPropertyName("png")]
    public string Png { get; set; } = string.Empty;
}

/// <summary>
/// 插件 → 宿主通知 <c>ui.viewportCursor</c>（只对 shared_memory 模式生效，hwnd 模式宿主忽略）。
/// 参数非法（模式未知、坐标非有限值、形状尺寸 / 热点 / PNG 大小越界、shape_id 为负）时整条通知被忽略。
/// </summary>
public sealed class UiViewportCursorParams
{
    /// <summary>宿主每个 viewport 缓存的形状数上限。</summary>
    public const int MaxCachedShapes = 64;

    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    /// <summary><see cref="ViewportCursorModes"/>。</summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = ViewportCursorModes.Default;

    /// <summary>光标是否可见：system 模式下 false 隐藏控件上的光标；overlay 模式下 false 不绘制。</summary>
    [JsonPropertyName("visible")]
    public bool Visible { get; set; } = true;

    /// <summary>相对共享内存帧图像的 0–1 坐标（overlay 模式用于定位热点）。</summary>
    [JsonPropertyName("x")]
    public double X { get; set; }

    [JsonPropertyName("y")]
    public double Y { get; set; }

    /// <summary>
    /// 0 = 本机默认箭头；≥ 1 时宿主按 id 缓存形状（每个 viewport 最多 <see cref="MaxCachedShapes"/> 个，
    /// 按收到形状的先后淘汰：超出时丢弃最早收到的，使用不改变顺序）。id 未知且未附带形状时按默认箭头处理。
    /// </summary>
    [JsonPropertyName("shape_id")]
    public long ShapeId { get; set; }

    /// <summary>宿主没见过 <see cref="ShapeId"/> 时必须附带（插件按“自本次 attachViewportSurface 以来已发送的 id”跟踪）。</summary>
    [JsonPropertyName("shape")]
    public ViewportCursorShape? Shape { get; set; }
}

/// <summary>插件 → 宿主：登记 viewport 的共享内存帧文件（由插件通过 <see cref="ViewportSharedBuffer.CreateWriter"/> 创建）。</summary>
public sealed class UiAttachViewportSurfaceParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;
}

/// <summary>
/// 插件 → 宿主请求 <c>ui.attachViewportTexture</c>（shared_texture 模式）：登记画面纹理。纹理要求：在
/// <see cref="UiGetViewportHostResult.AdapterLuid"/> 显卡上创建的 2D 纹理，B8G8R8A8_UNORM、1 级 mip、绑定 ShaderResource | RenderTarget、
/// MiscFlags = SHARED_KEYEDMUTEX；<see cref="Handle"/> 为 IDXGIResource::GetSharedHandle 的全局共享句柄。
/// 同步：插件 AcquireSync(0) → 写入 → ReleaseSync(1) → 发 ui.viewportFrame（带 <see cref="TextureId"/>）；宿主 AcquireSync(1) → 取用 → ReleaseSync(0)。
/// 每条帧通知宿主都会取用一次，因此只在 ReleaseSync(1) 之后发送、每次 ReleaseSync(1) 只发一条。
/// 宿主导入完成后才响应；之后插件可以释放自己对旧纹理的引用。尺寸变化时创建新纹理并重新登记。
/// 登记会清空宿主的光标形状缓存（同 ui.attachViewportSurface）。
/// </summary>
public sealed class UiAttachViewportTextureParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    /// <summary>插件指定的纹理编号（每次登记新纹理递增），帧通知用它指明纹理，宿主忽略旧纹理迟到的通知。</summary>
    [JsonPropertyName("texture_id")]
    public long TextureId { get; set; }

    [JsonPropertyName("handle")]
    public long Handle { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }
}

/// <summary>插件 → 宿主通知：共享内存的某个槽位（或 shared_texture 模式的纹理）写好了一帧，宿主据此拷贝并重绘。</summary>
public sealed class UiViewportFrameParams
{
    /// <summary>shared_texture 模式：写入的纹理编号（<see cref="UiAttachViewportTextureParams.TextureId"/>），<see cref="Slot"/> 填 0。</summary>
    [JsonPropertyName("texture_id")]
    public long TextureId { get; set; }

    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    [JsonPropertyName("slot")]
    public int Slot { get; set; }

    [JsonPropertyName("seq")]
    public long Seq { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }
}

public static class ViewportInputKinds
{
    public const string MouseMove = "mouse_move";
    public const string MouseDown = "mouse_down";
    public const string MouseUp = "mouse_up";
    public const string Wheel = "wheel";
    public const string KeyDown = "key_down";
    public const string KeyUp = "key_up";
    /// <summary>viewport 失去键盘焦点：插件应释放所有仍按下的键。</summary>
    public const string FocusLost = "focus_lost";
}

[Flags]
public enum ViewportModifiers
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
    Meta = 8
}

/// <summary>
/// 宿主 → 插件通知（shared_memory 模式）：用户在 viewport 上的键鼠操作。
/// 坐标为相对“画面图像区域”的归一化值 0~1（已扣除宿主等比缩放留下的黑边），
/// 键盘使用 PC/AT Set-1 扫描码（与 Windows SendInput 的 wScan 一致，E0 前缀键 <see cref="Extended"/> = true）。
/// </summary>
public sealed class EventViewportInputParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = ViewportInputKinds.MouseMove;

    [JsonPropertyName("x")]
    public double X { get; set; }

    [JsonPropertyName("y")]
    public double Y { get; set; }

    /// <summary>left / right / middle / x1 / x2（仅鼠标按键事件）。</summary>
    [JsonPropertyName("button")]
    public string? Button { get; set; }

    /// <summary>滚轮刻度，1.0 = 一格（Windows WHEEL_DELTA 120）；向上 / 向右为正。</summary>
    [JsonPropertyName("delta_x")]
    public double DeltaX { get; set; }

    [JsonPropertyName("delta_y")]
    public double DeltaY { get; set; }

    [JsonPropertyName("scan_code")]
    public int ScanCode { get; set; }

    [JsonPropertyName("extended")]
    public bool Extended { get; set; }

    [JsonPropertyName("modifiers")]
    public ViewportModifiers Modifiers { get; set; }

    /// <summary><c>mouse_down</c> 时为连击次数（1 = 单击，2 = 双击 …）；其他事件为 0。</summary>
    [JsonPropertyName("click_count")]
    public int ClickCount { get; set; }
}

public sealed class EventNetworksChangedParams
{
    [JsonPropertyName("networks")]
    public List<HostNetworkStatus> Networks { get; set; } = [];
}

public sealed class EventPeersUpdatedParams
{
    [JsonPropertyName("network_id")]
    public string NetworkId { get; set; } = string.Empty;

    [JsonPropertyName("peers")]
    public List<HostPeerInfo> Peers { get; set; } = [];
}

public sealed class EventDiscoveryUpdatedParams
{
    [JsonPropertyName("service_peers")]
    public List<ServicePeerInfo> ServicePeers { get; set; } = [];
}

public sealed class EventUiActionParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public JsonElement? Value { get; set; }

    [JsonPropertyName("row_id")]
    public string? RowId { get; set; }
}

public sealed class EventPageOpenedParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;
}

public sealed class EventViewportChangedParams
{
    [JsonPropertyName("menu_id")]
    public string MenuId { get; set; } = string.Empty;

    [JsonPropertyName("visible")]
    public bool Visible { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }
}
