using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using CoreVeyX.Core.Localization;
using CoreVeyX.Core.Models;

namespace CoreVeyX.App.Services;

// A DataGridColumn is outside the visual tree. Bind to the UI language explicitly
// so headers and formatted bindings also refresh on an in-place language switch.
public sealed class LocalizedTextExtension(string resource) : MarkupExtension, IMultiValueConverter
{
    public string? Path { get; set; }
    public string? NullKey { get; set; }
    private readonly string _key = resource.StartsWith("Loc.", StringComparison.Ordinal) ? resource[4..] : resource;

    public override object ProvideValue(IServiceProvider serviceProvider)
        => CreateBinding().ProvideValue(serviceProvider);

    internal MultiBinding CreateBinding()
    {
        var binding = new MultiBinding { Converter = this, Mode = BindingMode.OneWay };
        binding.Bindings.Add(new Binding(nameof(UiLanguage.Code)) { Source = UiLanguage.Current });
        if (Path is not null)
            binding.Bindings.Add(new Binding(Path) { Mode = BindingMode.OneWay });
        return binding;
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var code = values[0] as string;
        if (values.Length == 1) return LocalizationCatalog.Get(_key, code);
        var value = values[1];
        if (value == DependencyProperty.UnsetValue) return "";
        if (value is null && NullKey is not null) return LocalizationCatalog.Get(NullKey, code);
        if (value is UiMessage message)
            return string.Format(culture, LocalizationCatalog.Get(message.Key, code), message.Arguments);
        if (_key == "Caption") return Caption(value, code);
        if (_key == "Safety") return SafetyCaption(value, code);
        if (_key is "Format.CdiState" or "Format.SmartState")
            value = Caption(value, code);
        if (_key is "DriveValue" or "DriveDetail" && value is KeyValueRow row)
            return Specification(row, _key == "DriveDetail", code);
        if (_key is "PageTitle" or "PageSubtitle" && value is string module)
            return LocalizationCatalog.Get($"Page.{module}.{_key[4..]}", code);
        if (_key == "Dashboard.PowerDuration") return FormatHours(value as long?, code);
        if (_key == "Option")
        {
            if (value is not Enum option) return value?.ToString() ?? "";
            var key = $"Option.{option.GetType().Name}.{option}";
            return LocalizationCatalog.GetStrings(code).TryGetValue(key, out var label) ? label : option.ToString();
        }

        if (value is bool flag) value = LocalizationCatalog.Get(flag ? "Option.Yes" : "Option.No", code);
        if (value is PawnIoDriverState state)
            value = LocalizationCatalog.Get("Option.PawnIoDriverState." + state, code);
        return string.Format(culture, LocalizationCatalog.Get(_key, code), value);
    }

    // System reports and CSV files keep their original invariant labels. The UI
    // translates only a finite set of known captions, never free-form device data.
    private static readonly Dictionary<string, string> CaptionKeys = LocalizationCatalog
        .GetStrings(LocalizationCatalog.EnglishCode)
        .Where(pair => pair.Key.StartsWith("Caption.", StringComparison.Ordinal))
        .ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

    internal static string Caption(object? value, string? code)
    {
        var original = value?.ToString() ?? "";
        if (code != LocalizationCatalog.BengaliCode) return original;
        if (CaptionKeys.TryGetValue(original, out var key)) return LocalizationCatalog.Get(key, code);
        return original;
    }

    // The exporter retains the original row. Localize app-generated descriptions
    // separately from model names, firmware, serial numbers and device messages.
    internal static string Specification(KeyValueRow row, bool detail, string? code)
    {
        string value = detail ? row.Detail ?? "" : row.Value;
        if (code != LocalizationCatalog.BengaliCode) return value;
        string Format(string key, params object[] args) =>
            string.Format(LocalizationCatalog.Get("Format." + key, code), args);
        if (!detail)
        {
            if (row.Property == "Power-On Time" && value.IndexOf(" hrs (", StringComparison.Ordinal) is > 0 and var end
                && long.TryParse(value.AsSpan(0, end), NumberStyles.Integer | NumberStyles.AllowThousands,
                    CultureInfo.CurrentCulture, out long hours))
                return FormatHours(hours, code);
            if (row.Property == "Sector Integrity")
            {
                var parts = value.Split(" · ");
                if (parts.Length == 3)
                    return Format("SpecSectors", parts[0].Split(": ")[^1], parts[1].Split(": ")[^1], parts[2].Split(": ")[^1]);
            }
            return row.Property is "Identity" or "CrystalDiskInfo Health" ? Caption(value, code) : value;
        }

        var pair = value.Split(" · ");
        string Field(string part) => Caption(part.Split(": ")[^1], code);
        return row.Property switch
        {
            "Power-On Time" => Format("SpecCycles", Field(value)),
            "Interface Standard" => Format("SpecVendor", Field(value)),
            "Transfer Mode (Current | Max)" => Format("SpecBus", Field(value)),
            "CrystalDiskInfo Health" when pair.Length == 2 => Format("SpecSmart", Field(pair[0]), Field(pair[1])),
            "Wear & Lifetime Summary" when pair.Length == 2 => Format("SpecWear", Field(pair[0]), Field(pair[1])),
            _ => Caption(value, code)
        };
    }

    internal static string SafetyCaption(object? value, string? code)
    {
        var message = value?.ToString() ?? "";
        if (code != LocalizationCatalog.BengaliCode) return message;
        const string missing = "BENCHMARK BLOCKED (UNVERIFIED): No physical SMART mapping found for ";
        const string blocked = ". Intensive disk I/O is refused to prevent bypassing unhealthy-drive protection.";
        if (message.StartsWith(missing, StringComparison.Ordinal) && message.EndsWith(blocked, StringComparison.Ordinal))
            return string.Format(LocalizationCatalog.Get("Format.NoPhysicalDrive", code), message[missing.Length..^blocked.Length]);

        const string stale = "Hardware thermal telemetry is paused or stale. Resume live monitoring before starting ";
        const string reason = " so thermal safety cutoffs remain active.";
        if (message.StartsWith(stale, StringComparison.Ordinal) && message.EndsWith(reason, StringComparison.Ordinal))
        {
            string tool = message[stale.Length..^reason.Length];
            var module = tool switch
            {
                "CpuStressTest" => "cpu-stress", "GpuStressTest" => "gpu-stress",
                "RamTester" => "ram-test", "VramTester" => "vram-test",
                "CpuBenchmark" => "cpu-bench", "GpuBenchmark" => "gpu-bench",
                "MemoryBenchmark" => "mem-bench", "DiskBenchmark" => "benchmark",
                _ => null
            };
            return string.Format(LocalizationCatalog.Get("Format.StaleThermals", code),
                module is null ? tool : LocalizationCatalog.Get($"Page.{module}.Title", code));
        }

        // Never suppress or shorten a block reason from the safety evaluator.
        return Caption(message, code);
    }

    internal static string FormatHours(long? value, string? code) =>
        value is long h && h >= 0
            ? string.Format(LocalizationCatalog.Get("Dashboard.PowerDuration", code), h, h / 24.0, h / 8760.0)
            : "N/A";

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

// Keep format arguments typed until the UI chooses a language. Sensor and
// hardware values pass through unchanged, even when a language changes mid-pause.
public sealed record UiMessage(string Key, params object[] Arguments);

internal sealed class UiLanguage : INotifyPropertyChanged
{
    [ThreadStatic] private static UiLanguage? _current;
    public static UiLanguage Current => _current ??= new();
    public string Code { get; private set; } = LocalizationCatalog.EnglishCode;
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Set(string code)
    {
        if (Code == code) return;
        Code = code;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Code)));
    }
}
