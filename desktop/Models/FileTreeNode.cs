using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace HIDE.Models;

/// <summary>Explorer tree node with lazy child loading (children load the first time it is expanded).</summary>
public partial class FileTreeNode : ObservableObject
{
    public string FullPath { get; set; } = "";
    public bool IsFolder { get; set; }
    public FileTreeNode? Parent { get; set; }
    public bool IsLoaded { get; set; }
    public ObservableCollection<FileTreeNode> Children { get; } = new();

    /// <summary>Set by the workspace service; invoked when a folder is expanded for the first time.</summary>
    internal Action<FileTreeNode>? ChildrenLoader;

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _editText = "";
    private bool _isExpanded;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!SetProperty(ref _isExpanded, value)) return;
            if (value && IsFolder && !IsLoaded) ChildrenLoader?.Invoke(this);
            OnPropertyChanged(nameof(IconGeometry));
        }
    }

    public Geometry IconGeometry => IsFolder
        ? (IsExpanded ? ExplorerIcons.FolderOpen : ExplorerIcons.Folder)
        : ExplorerIcons.FileOutline;

    public IBrush IconBrush => IsFolder ? ExplorerIcons.FolderBrush : ExplorerIcons.GetFileBrush(Name);

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(IconBrush));

    public IEnumerable<FileTreeNode> Descendants()
    {
        foreach (var c in Children)
        {
            yield return c;
            foreach (var d in c.Descendants()) yield return d;
        }
    }
}
