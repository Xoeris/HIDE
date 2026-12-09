using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace HIDE.Extensibility;

/// <summary>Extension-contributed sidebar panels. Built-in panels are not in here, so extensions can never replace them.</summary>
public sealed class SidebarPanelRegistry
{
    private readonly List<ISidebarPanelContribution> _panels = new();
    private readonly Dictionary<string, Control> _content = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised on the UI thread whenever the set of panels changes.</summary>
    public event Action? PanelsChanged;

    private static readonly string[] Reserved = { "hide.explorer", "hide.search", "hide.git", "hide.run", "hide.extensions", "hide.assistant" };

    public IReadOnlyList<ISidebarPanelContribution> GetPanels(SidebarSide side)
    {
        lock (_panels) return _panels.Where(p => p.Side == side).ToList();
    }

    public ISidebarPanelContribution? Find(string id)
    {
        lock (_panels) return _panels.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public void Register(ISidebarPanelContribution p)
    {
        if (p == null || string.IsNullOrWhiteSpace(p.Id) || Reserved.Contains(p.Id, StringComparer.OrdinalIgnoreCase)) return;
        lock (_panels)
        {
            _panels.RemoveAll(x => string.Equals(x.Id, p.Id, StringComparison.OrdinalIgnoreCase));
            _content.Remove(p.Id);
            _panels.Add(p);
        }
        Notify();
    }

    public void Unregister(string id)
    {
        bool removed;
        lock (_panels) { removed = _panels.RemoveAll(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) > 0; _content.Remove(id); }
        if (removed) Notify();
    }

    public Control? GetOrCreateContent(string id)
    {
        lock (_panels)
        {
            if (_content.TryGetValue(id, out var cached)) return cached;
            var p = _panels.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (p == null) return null;
            Control view;
            try { view = p.CreatePanelContent(); }
            catch (Exception ex)
            {
                view = new Border
                {
                    Padding = new Avalonia.Thickness(16),
                    Child = new TextBlock { Text = "Error loading panel: " + ex.Message, Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap },
                };
            }
            _content[id] = view;
            return view;
        }
    }

    private void Notify()
    {
        if (Dispatcher.UIThread.CheckAccess()) PanelsChanged?.Invoke();
        else Dispatcher.UIThread.Post(() => PanelsChanged?.Invoke());
    }
}
