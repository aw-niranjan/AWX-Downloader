using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;

namespace AWXDownloader.App;

/// <summary>
/// Translation. The English text is the key: <c>L.T("Add download")</c> returns the same phrase in
/// the chosen language, or the English when there is no translation. Languages are JSON files in
/// the app's "Languages" folder, so adding one needs no rebuild.
/// </summary>
public static class L
{
    public sealed record LanguageInfo(string Code, string Name);

    private static Dictionary<string, string> _strings = new(StringComparer.Ordinal);

    public static string Code { get; private set; } = "";

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "Languages");

    /// <summary>English first, then every language file found, by name.</summary>
    public static IReadOnlyList<LanguageInfo> Available()
    {
        var list = new List<LanguageInfo> { new("", "English") };
        if (!Directory.Exists(Folder)) return list;
        foreach (var file in Directory.GetFiles(Folder, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var code = Path.GetFileNameWithoutExtension(file);
            if (code.Equals("en", StringComparison.OrdinalIgnoreCase)) continue; // the template translators start from
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(file));
                var name = document.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
                list.Add(new LanguageInfo(code, string.IsNullOrWhiteSpace(name) ? code : name));
            }
            catch (Exception ex) when (ex is JsonException or IOException) { /* a damaged file is simply not offered */ }
        }
        return list;
    }

    /// <summary>Switches language. An unknown or unreadable language leaves the app in English.</summary>
    public static void Load(string? code)
    {
        _strings = new Dictionary<string, string>(StringComparer.Ordinal);
        Code = "";
        if (string.IsNullOrWhiteSpace(code)) return;
        var file = Path.Combine(Folder, Path.GetFileName(code) + ".json");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var entry in document.RootElement.GetProperty("strings").EnumerateObject())
                if (entry.Value.GetString() is { Length: > 0 } translation) _strings[entry.Name] = translation;
            Code = code;
        }
        catch (Exception ex) when (ex is JsonException or IOException or KeyNotFoundException or InvalidOperationException) { }
    }

    public static string T(string english) => _strings.TryGetValue(english, out var translation) ? translation : english;

    /// <summary>A phrase with values in it: <c>L.F("{0} downloading", 3)</c>.</summary>
    public static string F(string english, params object?[] values) => string.Format(CultureInfo.CurrentCulture, T(english), values);

    /// <summary>
    /// Translates the fixed text of a window: everything written in its XAML. Text that comes from
    /// data or is set from code is left alone here; code translates that itself with T and F.
    /// </summary>
    public static void Apply(DependencyObject root)
    {
        if (_strings.Count == 0) return;
        Visit(root, new HashSet<DependencyObject>());
    }

    private static string Translate(string text)
    {
        // XAML text may carry line breaks and indentation; the key is the text as a person reads it.
        var key = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return key.Length > 0 && _strings.TryGetValue(key, out var translation) ? translation : text;
    }

    private static void Visit(DependencyObject node, HashSet<DependencyObject> seen)
    {
        if (!seen.Add(node)) return;

        if (node is Window window) window.Title = Translate(window.Title);

        if (node is TextBlock block && !BindingOperations.IsDataBound(block, TextBlock.TextProperty))
        {
            var runs = block.Inlines.OfType<Run>().ToList();
            if (block.Inlines.Count > 1)
            {
                foreach (var run in runs)
                    if (!BindingOperations.IsDataBound(run, Run.TextProperty) && run.Text.Trim().Length > 0)
                    {
                        // Keep the spaces that join this piece to its neighbours.
                        var lead = run.Text[..(run.Text.Length - run.Text.TrimStart().Length)];
                        var tail = run.Text[run.Text.TrimEnd().Length..];
                        var translated = Translate(run.Text);
                        if (!ReferenceEquals(translated, run.Text)) run.Text = (lead.Length > 0 ? " " : "") + translated + (tail.Length > 0 ? " " : "");
                    }
            }
            else if (block.Text.Length > 0)
            {
                block.Text = Translate(block.Text);
            }
        }

        if (node is ContentControl { Content: string content } control && !BindingOperations.IsDataBound(control, ContentControl.ContentProperty))
            control.Content = Translate(content);
        if (node is HeaderedContentControl { Header: string header } headed) headed.Header = Translate(header);
        if (node is HeaderedItemsControl { Header: string itemsHeader } headedItems) headedItems.Header = Translate(itemsHeader);
        if (node is DataGrid grid)
            foreach (var column in grid.Columns)
                if (column.Header is string columnHeader) column.Header = Translate(columnHeader);

        if (node is FrameworkElement element)
        {
            if (element.ToolTip is string tip && !BindingOperations.IsDataBound(element, FrameworkElement.ToolTipProperty)) element.ToolTip = Translate(tip);
            if (AutomationProperties.GetName(element) is { Length: > 0 } name) AutomationProperties.SetName(element, Translate(name));
            if (element.ContextMenu is { } menu) Visit(menu, seen); // a context menu is not a child of its owner
        }

        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>()) Visit(child, seen);
    }
}
