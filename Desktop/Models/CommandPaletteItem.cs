using System;

namespace HIDE.Models;

public class CommandPaletteItem
{
    public string Name { get; set; } = "";
    public string Subtext { get; set; } = "";
    public Action? Action { get; set; }
}
