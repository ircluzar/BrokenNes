using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using NesEmulator.Menus;

namespace BrokenNes.Windows
{
    /// <summary>
    /// Binds the shared menu tree (NesEmulator.Menus.AppMenuModel, also rendered by Lite) onto the desktop's ToolStrip menus.
    /// - every desktop item that matches a model node (same path, same text) gets Name = node id;
    /// - a model node the desktop doesn't have yet (added for Lite, or LiteOnly) is inserted in model order, greyed with a tag,
    ///   or live when the desktop registered a handler for its id (Handlers) - so an item added on one side shows on the other;
    /// - Dump() returns the live tree plus the drift both ways, for GET /api/menu and the UAT menu check.
    /// Dynamic nodes (core lists, recent ROMs, backgrounds...) are filled by the app; neither side descends into them.
    /// </summary>
    internal static class MenuModelBinder
    {
        /// <summary>Desktop handlers for model ids the original ToolStrip code doesn't build (filled by MainForm before Bind).</summary>
        public static readonly Dictionary<string, Action> Handlers = new();

        public const string LiteTag = "  [Lite]";
        public const string NotYetTag = "  [not yet]";

        public static void Bind(MenuStrip strip)
        {
            BindLevel(strip.Items, AppMenuModel.Top, top: true);
        }

        private static List<ToolStripItem> Real(ToolStripItemCollection items) => items.Cast<ToolStripItem>().ToList();

        private static ToolStripMenuItem? FindItem(ToolStripItemCollection items, MenuNode n) =>
            items.OfType<ToolStripMenuItem>().FirstOrDefault(i => Matches(i, n));

        /// <summary>Same node: bound id, or the same text (no mnemonic, no "..."); a Dynamic node also matches a text that starts with
        /// its own (the desktop's "Volume : 50%").</summary>
        private static bool Matches(ToolStripMenuItem i, MenuNode n)
        {
            if (i.Name == n.Id || (i.Tag as string) == "model:" + n.Id) return true;
            var a = MenuNode.MatchKey(i.Text ?? ""); var b = MenuNode.MatchKey(n.Text);
            return a == b || (n.Kind == MenuKind.Dynamic && a.StartsWith(b + " ", StringComparison.Ordinal))
                || (a.Length == 0 && MenuNode.MatchKey(i.AccessibleName ?? "") == b);   // owner-drawn buttons (Volume) carry their name here
        }

        private static void BindLevel(ToolStripItemCollection items, IReadOnlyList<MenuNode> nodes, bool top)
        {
            ToolStripItem? prev = null;
            foreach (var n in nodes)
            {
                if (n.IsSeparator) continue;
                var it = FindItem(items, n);
                if (it == null)
                {
                    if (top) continue;   // top-level menus are the desktop's own (BrokenDev is dev-only there); never invent one
                    it = MakeMissing(n);
                    int at = prev != null ? items.IndexOf(prev) + 1 : 0;
                    items.Insert(Math.Min(at, items.Count), it);
                }
                if (string.IsNullOrEmpty(it.Name)) it.Name = n.Id;
                prev = it;
                if (n.Kind == MenuKind.Submenu && n.Children.Count > 0) BindLevel(it.DropDownItems, n.Children, top: false);
            }
        }

        private static ToolStripMenuItem MakeMissing(MenuNode n)
        {
            bool has = Handlers.TryGetValue(n.Id, out var act);
            var text = n.Text;
            if (!has) text += n.Avail == MenuAvail.LiteOnly ? LiteTag : NotYetTag;
            var item = new ToolStripMenuItem(text) { Name = n.Id, Tag = "model:" + n.Id, Enabled = has };
            item.ToolTipText = has ? n.Tip : (n.Avail == MenuAvail.LiteOnly ? "In BrokenNes Lite (the browser app)." : "In BrokenNes Lite; not in the desktop app yet.") + (n.Tip != null ? " " + n.Tip : "");
            if (has && act != null) item.Click += (_, _) => act();
            if (n.Kind == MenuKind.Submenu)
                foreach (var c in n.Children)
                    item.DropDownItems.Add(c.IsSeparator ? new ToolStripSeparator() : MakeMissing(c));
            return item;
        }

        // ------------------------------------------------------------------ dump + drift
        public sealed record DumpItem(string Text, string? Id, bool Enabled, bool Checked, bool Visible, List<DumpItem>? Children);

        public static object Dump(MenuStrip strip)
        {
            var unmatched = new List<string>();     // desktop items with no model node (the check wants this empty)
            var missing = new List<string>();       // model nodes the desktop shows neither real nor greyed
            var tree = DumpLevel(Real(strip.Items), AppMenuModel.Top, "", unmatched, missing, top: true);
            return new { success = true, model = AppMenuModel.All().Count(n => !n.IsSeparator), tree, unmatched, missing };
        }

        private static List<DumpItem> DumpLevel(List<ToolStripItem> items, IReadOnlyList<MenuNode>? nodes, string path, List<string> unmatched, List<string> missing, bool top)
        {
            var list = new List<DumpItem>();
            var used = new HashSet<MenuNode>();
            foreach (var it in items)
            {
                if (it is ToolStripSeparator) { list.Add(new DumpItem("-", null, true, false, it.Available, null)); continue; }
                if (it is not ToolStripMenuItem mi) { list.Add(new DumpItem(it.Text ?? "", null, it.Enabled, false, it.Available, null)); continue; }   // status labels (AutoTAS badge, REC mark)
                var node = nodes?.FirstOrDefault(n => !n.IsSeparator && !used.Contains(n) && Matches(mi, n));
                var text = mi.Text ?? "";
                var p = path + "/" + MenuNode.StripMnemonic(text);
                if (node != null) used.Add(node);
                else if (nodes != null && !top_status(mi)) unmatched.Add(p);
                List<DumpItem>? kids = null;
                if (node == null || node.Kind != MenuKind.Dynamic)
                {
                    var sub = Real(mi.DropDownItems);
                    if (sub.Count > 0 || node?.Kind == MenuKind.Submenu)
                        kids = DumpLevel(sub, node == null ? null : node.Children, p, unmatched, missing, top: false);
                }
                list.Add(new DumpItem(text, node?.Id, mi.Enabled, mi.Checked, mi.Available, kids));
            }
            if (nodes != null)
                foreach (var n in nodes)
                    if (!n.IsSeparator && !used.Contains(n) && !(top && n.Avail == MenuAvail.LiteOnly) && !(top && n.Id == "brokendev"))
                        missing.Add(path + "/" + n.Plain);
            return list;
        }

        private static bool top_status(ToolStripMenuItem mi) => (mi.Tag as string) == "status";
    }
}
