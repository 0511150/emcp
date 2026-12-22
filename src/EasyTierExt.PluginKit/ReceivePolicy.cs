using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace EasyTierExt.PluginKit;

/// <summary>接收权限默认关闭。按设备设置的例外不影响发送。</summary>
public sealed class ReceivePolicy
{
    public bool DefaultEnabled { get; init; }
    public ConcurrentDictionary<string, bool> Overrides { get; init; } = new(StringComparer.Ordinal);

    [JsonIgnore]
    public bool AnyEnabled => DefaultEnabled || Overrides.Values.Any(value => value);

    public bool Allows(string id) => !string.IsNullOrWhiteSpace(id) && Overrides.GetValueOrDefault(id, DefaultEnabled);

    public void Set(string id, bool enabled)
    {
        if (enabled == DefaultEnabled) Overrides.TryRemove(id, out _);
        else Overrides[id] = enabled;
    }
}
