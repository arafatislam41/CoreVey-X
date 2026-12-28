using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CoreVeyX.Core.Localization;

namespace CoreVeyX.App.Services;

/// <summary>
/// Runtime WPF localization service powered by CoreVeyX.Core.Localization.LocalizationCatalog.
/// Populates DynamicResource keys ("Loc.<Key>") for instant zero-restart switching between English (en) and Bengali (bn).
/// </summary>
public sealed class LocalizationService
{
    private const string SentinelKey = "__CoreVeyX_LocalizationDictionary__";

    public string CurrentLanguageCode { get; private set; } = LocalizationCatalog.EnglishCode;

    public event EventHandler<string>? LanguageChanged;

    public string Get(string key) => LocalizationCatalog.Get(key, CurrentLanguageCode);

    private static void Remeasure(DependencyObject visual)
    {
        if (visual is UIElement element)
        {
            if (element.Visibility == Visibility.Collapsed) return;
            element.InvalidateMeasure();
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); ++i)
            Remeasure(VisualTreeHelper.GetChild(visual, i));
    }

    public void ApplyLanguage(string? languageCode)
    {
        var normalized = LocalizationCatalog.NormalizeCode(languageCode);
        CurrentLanguageCode = normalized;

        var app = Application.Current;
        if (app is not null && !app.Dispatcher.HasShutdownStarted && !app.Dispatcher.HasShutdownFinished && app.Dispatcher.Thread.IsAlive)
        {
            void ApplyOnUiThread()
            {
                var dict = new ResourceDictionary { [SentinelKey] = normalized };
                foreach (var kv in LocalizationCatalog.GetStrings(normalized))
                    dict[$"Loc.{kv.Key}"] = kv.Value;

                var merged = app.Resources.MergedDictionaries;
                var existing = merged.FirstOrDefault(d => d.Contains(SentinelKey));
                if (existing is not null)
                {
                    int idx = merged.IndexOf(existing);
                    merged[idx] = dict;
                }
                else
                {
                    merged.Add(dict);
                }

                UiLanguage.Current.Set(normalized);
                // Theme and language dictionaries may change in one dispatcher turn.
                // Re-measure the generated presenters after resource bindings have settled.
                if (existing?[SentinelKey] as string != normalized)
                {
                    app.Dispatcher.InvokeAsync(() =>
                    {
                        foreach (Window window in app.Windows)
                            if (window.IsVisible) Remeasure(window);
                    }, DispatcherPriority.Loaded);
                }
            }

            if (app.Dispatcher.CheckAccess())
                ApplyOnUiThread();
            else
                app.Dispatcher.Invoke(ApplyOnUiThread);
        }

        LanguageChanged?.Invoke(this, normalized);
    }
}
