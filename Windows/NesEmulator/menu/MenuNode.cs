using System;
using System.Collections.Generic;
using System.Text;

namespace NesEmulator.Menus;

/// <summary>Which app can run a menu item. The other app still SHOWS it (greyed, tagged), never hides it.</summary>
public enum MenuAvail { Both, DesktopOnly, LiteOnly }

public enum MenuKind { Action, Check, Submenu, Separator, Dynamic, Label }

/// <summary>
/// One node of the shared menu tree (AppMenuModel.Top). Both apps are generated / checked from the same tree:
/// the desktop binds it onto its ToolStrip menus (Windows/MainForm/MenuModelBinder.cs), Lite renders its AppMenu from it.
/// Text is the desktop's text including the '&amp;' mnemonic; Lite strips the '&amp;'.
/// A node with no handler in an app is shown greyed there: "Desktop app" when DesktopOnly, "Not yet" otherwise.
/// </summary>
public sealed class MenuNode
{
    public string Id { get; }
    public string Text { get; }
    public MenuKind Kind { get; }
    public MenuAvail Avail { get; }
    /// <summary>For Kind.Dynamic: what fills it ("consoles", "recent-roms", "cores.cpu", "backgrounds", "null-providers", "webmodules", ...).
    /// The apps fill dynamic menus themselves; the checks don't descend into them.</summary>
    public string? Source { get; }
    public string? Tip { get; }
    public IReadOnlyList<MenuNode> Children { get; }

    public MenuNode(string id, string text, MenuKind kind = MenuKind.Action, MenuAvail avail = MenuAvail.Both, string? source = null, string? tip = null, IReadOnlyList<MenuNode>? children = null)
    {
        Id = id; Text = text; Kind = kind; Avail = avail; Source = source; Tip = tip;
        Children = children ?? Array.Empty<MenuNode>();
    }

    /// <summary>Text without the '&amp;' mnemonic ("&amp;&amp;" stays one '&amp;').</summary>
    public string Plain => StripMnemonic(Text);

    public bool IsSeparator => Kind == MenuKind.Separator;

    public static string StripMnemonic(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '&') { if (i + 1 < s.Length && s[i + 1] == '&') { sb.Append('&'); i++; } continue; }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    /// <summary>The key both checks match by: no mnemonic, no trailing "..."/"…", lower case, trimmed.</summary>
    public static string MatchKey(string s)
    {
        var t = StripMnemonic(s).Trim();
        if (t.EndsWith("...", StringComparison.Ordinal)) t = t[..^3];
        if (t.EndsWith("…", StringComparison.Ordinal)) t = t[..^1];
        return t.Trim().ToLowerInvariant();
    }
}

/// <summary>Short builders so AppMenuModel reads like the menu it describes.</summary>
public static class M
{
    private static int sep;
    public static MenuNode Item(string id, string text, MenuAvail avail = MenuAvail.Both, string? tip = null) => new(id, text, MenuKind.Action, avail, tip: tip);
    public static MenuNode Check(string id, string text, MenuAvail avail = MenuAvail.Both, string? tip = null) => new(id, text, MenuKind.Check, avail, tip: tip);
    public static MenuNode Sub(string id, string text, params MenuNode[] children) => new(id, text, MenuKind.Submenu, children: children);
    public static MenuNode SubA(string id, string text, MenuAvail avail, params MenuNode[] children) => new(id, text, MenuKind.Submenu, avail, children: children);
    public static MenuNode Dyn(string id, string text, string source, MenuAvail avail = MenuAvail.Both, string? tip = null) => new(id, text, MenuKind.Dynamic, avail, source, tip);
    public static MenuNode Label(string id, string text) => new(id, text, MenuKind.Label);
    public static MenuNode Sep() => new($"sep{++sep}", "-", MenuKind.Separator);
    public static MenuNode Desk(string id, string text, string? tip = null) => new(id, text, MenuKind.Action, MenuAvail.DesktopOnly, tip: tip);
    public static MenuNode Lite(string id, string text, string? tip = null) => new(id, text, MenuKind.Action, MenuAvail.LiteOnly, tip: tip);
}

public static partial class AppMenuModel
{
    /// <summary>Every node, depth first (separators included).</summary>
    public static IEnumerable<MenuNode> All()
    {
        var stack = new Stack<MenuNode>();
        for (int i = Top.Count - 1; i >= 0; i--) stack.Push(Top[i]);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            for (int i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]);
        }
    }

    public static MenuNode? Find(string id)
    {
        foreach (var n in All()) if (n.Id == id) return n;
        return null;
    }

    /// <summary>Model sanity: unique ids, children only on submenus. Returns problems (empty = fine).</summary>
    public static List<string> Validate()
    {
        var problems = new List<string>();
        var seen = new HashSet<string>();
        foreach (var n in All())
        {
            if (!seen.Add(n.Id)) problems.Add($"duplicate id {n.Id}");
            if (n.Children.Count > 0 && n.Kind != MenuKind.Submenu) problems.Add($"{n.Id}: children on a {n.Kind}");
        }
        return problems;
    }
}
