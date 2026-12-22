using System.Text.Json;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.PluginKit;

/// <summary>构造声明式界面里的值。</summary>
public static class UiValues
{
    public static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value);

    public static UiSelectOption Option<T>(string label, T value) => new() { Label = label, Value = Json(value) };
}
