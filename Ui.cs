using System.Drawing.Drawing2D;

namespace ServerHub;

/// <summary>Colours, scaling and the few controls shared by all pages.</summary>
internal static class Ui
{
    // Same colours as AssetHub
    public static readonly Color Navy = Color.FromArgb(10, 37, 77), NavyDark = Color.FromArgb(8, 26, 56),
        Accent = Color.FromArgb(21, 101, 192), AccentLight = Color.FromArgb(30, 136, 229),
        ContentBg = Color.FromArgb(236, 242, 249), Border = Color.FromArgb(218, 227, 238),
        TextDark = Color.FromArgb(22, 33, 52), TextMuted = Color.FromArgb(96, 108, 128),
        Green = Color.FromArgb(46, 160, 67), Orange = Color.FromArgb(200, 100, 10), Red = Color.FromArgb(211, 47, 47);

    public const string IconFont = "Segoe MDL2 Assets";
    private static readonly float Scale = GetScale();

    private static float GetScale() { using var g = Graphics.FromHwnd(IntPtr.Zero); return g.DpiX / 96f; }

    /// <summary>Pixels at 100% -> pixels on this screen.</summary>
    public static int S(int px) => (int)Math.Round(px * Scale);

    public static Font Font(float size, bool bold = false) => new(bold ? "Segoe UI Semibold" : "Segoe UI", size);

    public static Color ColorOf(Level l) => l switch { Level.Bad => Red, Level.Warn => Orange, _ => Green };

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):0.##} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GB",
        _ => $"{bytes / (double)(1L << 20):0} MB"
    };

    public static string Date(DateTime? t) => t?.ToString("dd/MM/yyyy HH:mm:ss") ?? "-";

    public static string Span(TimeSpan t) => t.TotalDays >= 1 ? $"{(int)t.TotalDays} days {t.Hours} h" : $"{t.Hours} h {t.Minutes} min";

    public static Label Text(string text, float size = 9.5f, bool bold = false, Color? color = null) => new()
    {
        Text = text, Font = Font(size, bold), ForeColor = color ?? TextDark, AutoSize = true, UseMnemonic = false,
        BackColor = Color.Transparent, Margin = new Padding(0), Anchor = AnchorStyles.Left
    };

    public static Button Button(string text, bool primary, Action click)
    {
        var b = new Button
        {
            Text = text, Font = Font(9.5f, primary), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(S(10), S(4), S(10), S(4)), Margin = new Padding(0, 0, S(8), 0), FlatStyle = FlatStyle.Flat,
            BackColor = primary ? AccentLight : Color.White, ForeColor = primary ? Color.White : TextDark,
            UseMnemonic = false, Cursor = Cursors.Hand, Anchor = AnchorStyles.Left
        };
        b.FlatAppearance.BorderColor = primary ? AccentLight : Border;
        b.Click += (_, _) => click();
        return b;
    }

    public static ComboBox Combo(int width, params object[] items)
    {
        var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Font = Font(9.5f), Width = S(width), Margin = new Padding(0, 0, S(8), 0), Anchor = AnchorStyles.Left };
        c.Items.AddRange(items);
        if (items.Length > 0) c.SelectedIndex = 0;
        return c;
    }

    public static TextBox Search(string hint, Action changed, int width = 200)
    {
        var t = new TextBox { PlaceholderText = hint, Font = Font(9.5f), Width = S(width), Margin = new Padding(0, 0, S(8), 0), Anchor = AnchorStyles.Left };
        t.TextChanged += (_, _) => changed();
        return t;
    }

    /// <summary>Toolbar row that wraps on small windows.</summary>
    public static FlowLayoutPanel Bar(params Control[] items)
    {
        var p = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 0, 0, S(10)), BackColor = Color.Transparent };
        p.Controls.AddRange(items);
        return p;
    }

    public static GraphicsPath Round(Rectangle r, int radius)
    {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

/// <summary>Grey pulsing bars shown while data is loading. One timer for the whole application.</summary>
internal static class Skeleton
{
    private static readonly System.Windows.Forms.Timer Timer = new() { Interval = 100 };   // light enough for Remote Desktop
    private static readonly HashSet<Control> Active = new();

    static Skeleton() => Timer.Tick += (_, _) => { foreach (var c in Active) if (c.Visible) c.Invalidate(); };

    public static void Set(Control c, bool on)
    {
        if (on) Active.Add(c); else Active.Remove(c);
        Timer.Enabled = Active.Count > 0;
        c.Invalidate();
    }

    public static void Bar(Graphics g, int x, int y, int width, int height)
    {
        if (width <= 0) return;
        double wave = (Math.Sin(Environment.TickCount64 / 220.0) + 1) / 2;
        int Mix(int dark, int light) => (int)(dark + (light - dark) * wave);
        using var b = new SolidBrush(Color.FromArgb(Mix(214, 236), Mix(223, 241), Mix(235, 247)));
        using var path = Ui.Round(new Rectangle(x, y, Math.Max(width, height), height), height / 2);
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.FillPath(b, path);
        g.SmoothingMode = old;
    }
}

/// <summary>A few skeleton lines, for pages without a table.</summary>
internal sealed class SkeletonLines : Control
{
    public SkeletonLines()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Size = new Size(Ui.S(420), Ui.S(84));
        Margin = new Padding(0, Ui.S(14), 0, 0);
        BackColor = Color.White;
        Visible = false;
    }

    public bool Loading { set { Visible = value; Skeleton.Set(this, value); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        int[] widths = { 45, 90, 70 };
        for (int i = 0; i < widths.Length; i++) Skeleton.Bar(e.Graphics, 0, Ui.S(6 + i * 26), Width * widths[i] / 100, Ui.S(12));
    }

    protected override void Dispose(bool disposing) { if (disposing) Skeleton.Set(this, false); base.Dispose(disposing); }
}

internal sealed record Row(string[] Cells, Level? Mark = null, object? Tag = null);

/// <summary>Read-only table. Only visible rows are drawn, so thousands of rows stay fast.</summary>
internal sealed class Table : DataGridView
{
    private readonly int markColumn;
    private IReadOnlyList<Row> rows = Array.Empty<Row>();
    private string empty = "";
    private bool loading;

    /// <param name="markColumn">Column that is coloured by Row.Mark (-1 = none).</param>
    /// <param name="columns">Title and width at 100%. Width 0 fills the rest.</param>
    public Table(int markColumn, params (string Title, int Width)[] columns)
    {
        this.markColumn = markColumn;
        VirtualMode = DoubleBuffered = ReadOnly = true;
        AllowUserToAddRows = AllowUserToDeleteRows = AllowUserToResizeRows = RowHeadersVisible = MultiSelect = false;
        SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithoutHeaderText;
        BorderStyle = BorderStyle.None;
        CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        BackgroundColor = Color.White;
        GridColor = Ui.Border;
        Dock = DockStyle.Fill;
        Margin = new Padding(0);
        Font = Ui.Font(9.5f);
        EnableHeadersVisualStyles = false;
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        ColumnHeadersHeight = Ui.S(34);
        RowTemplate.Height = Ui.S(28);
        ColumnHeadersDefaultCellStyle.Font = Ui.Font(9.5f, true);
        ColumnHeadersDefaultCellStyle.BackColor = ColumnHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(246, 249, 253);
        ColumnHeadersDefaultCellStyle.ForeColor = ColumnHeadersDefaultCellStyle.SelectionForeColor = Ui.TextMuted;
        DefaultCellStyle.ForeColor = DefaultCellStyle.SelectionForeColor = Ui.TextDark;
        DefaultCellStyle.SelectionBackColor = Color.FromArgb(222, 236, 252);
        DefaultCellStyle.Padding = ColumnHeadersDefaultCellStyle.Padding = new Padding(Ui.S(6), 0, Ui.S(6), 0);

        foreach (var (title, width) in columns)
            Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = title, SortMode = DataGridViewColumnSortMode.NotSortable,
                AutoSizeMode = width == 0 ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
                Width = Ui.S(width == 0 ? 200 : width), MinimumWidth = Ui.S(width == 0 ? 160 : 40)
            });
    }

    /// <summary>True: clears the table and shows the skeleton. False: SetRows must follow.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Loading
    {
        get => loading;
        set
        {
            if (value) SetRows(Array.Empty<Row>(), "");
            loading = value;
            Skeleton.Set(this, value);
        }
    }

    protected override void Dispose(bool disposing) { if (disposing) Skeleton.Set(this, false); base.Dispose(disposing); }

    private void PaintSkeleton(Graphics g)
    {
        int row = RowTemplate.Height, bar = Ui.S(11);
        using var line = new Pen(GridColor);
        for (int i = 0; i < 12; i++)
        {
            int y = ColumnHeadersHeight + i * row;
            if (y + row > ClientSize.Height) break;
            for (int c = 0; c < ColumnCount; c++)
            {
                var r = GetColumnDisplayRectangle(c, false);
                int space = r.Width - Ui.S(20);
                Skeleton.Bar(g, r.X + Ui.S(8), y + (row - bar) / 2, Math.Min(space * (50 + (i * 17 + c * 29) % 45) / 100, Ui.S(420)), bar);
            }
            g.DrawLine(line, 0, y + row - 1, ClientSize.Width, y + row - 1);
        }
    }

    public Row? Selected => CurrentCell is { } c && c.RowIndex < rows.Count ? rows[c.RowIndex] : null;
    public IReadOnlyList<Row> Data => rows;

    /// <param name="keep">Keep the scroll position and selected row (live lists). Needs a text Tag.</param>
    public void SetRows(IReadOnlyList<Row> data, string emptyText, bool keep = false)
    {
        int top = keep ? FirstDisplayedScrollingRowIndex : -1, left = keep ? HorizontalScrollingOffset : 0;
        var selected = keep ? Selected?.Tag as string : null;
        if (loading) { loading = false; Skeleton.Set(this, false); }
        rows = data;
        empty = emptyText;
        RowCount = 0;
        RowCount = data.Count;
        if (selected != null)
            for (int i = 0; i < data.Count; i++)
                if (data[i].Tag as string == selected) { CurrentCell = this[0, i]; break; }
        if (top >= 0 && top < data.Count) FirstDisplayedScrollingRowIndex = top;
        if (left > 0) HorizontalScrollingOffset = left;
        Invalidate();
    }

    protected override void OnCellValueNeeded(DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex >= rows.Count) return;
        string v = rows[e.RowIndex].Cells[e.ColumnIndex];
        int nl = v.IndexOfAny(new[] { '\r', '\n' });
        if (nl >= 0) v = v[..nl];
        e.Value = v.Length > 400 ? v[..400] : v;
    }

    protected override void OnCellFormatting(DataGridViewCellFormattingEventArgs e)
    {
        if (e.ColumnIndex == markColumn && e.RowIndex < rows.Count && rows[e.RowIndex].Mark is { } m)
        {
            e.CellStyle!.ForeColor = e.CellStyle.SelectionForeColor = Ui.ColorOf(m);
            e.CellStyle.Font = ColumnHeadersDefaultCellStyle.Font;
        }
        base.OnCellFormatting(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (loading) PaintSkeleton(e.Graphics);
        else if (rows.Count == 0 && empty != "")
            TextRenderer.DrawText(e.Graphics, empty, Font, new Rectangle(Ui.S(20), ColumnHeadersHeight, Width - Ui.S(40), Math.Max(Ui.S(40), Height - ColumnHeadersHeight)),
                Ui.TextMuted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
    }
}

/// <summary>White box with a thin border.</summary>
internal sealed class Card : Panel
{
    public Card(Control content, int padding = 1)
    {
        DoubleBuffered = ResizeRedraw = true;
        BackColor = Color.White;
        Dock = DockStyle.Fill;
        Margin = new Padding(0);
        Padding = new Padding(padding);
        content.Dock = DockStyle.Fill;
        Controls.Add(content);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Ui.Border);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }
}

/// <summary>Title, big value, one line of detail and an optional usage bar.</summary>
internal sealed class Stat : Control
{
    private readonly string title;
    private readonly Font small = Ui.Font(9f), big = Ui.Font(17f, true);
    private string value = "-", detail = "";
    private Level? level;
    private int? percent;
    private bool loading;

    public Stat(string title)
    {
        this.title = title;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Dock = DockStyle.Fill;
        BackColor = Color.White;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Loading
    {
        get => loading;
        set { loading = value; if (value) AccessibleName = title + ": loading"; Skeleton.Set(this, value); }
    }

    protected override void Dispose(bool disposing) { if (disposing) Skeleton.Set(this, false); base.Dispose(disposing); }

    public void Set(string value, string detail, Level? level = null, int? percent = null)
    {
        if (loading) Loading = false;
        (this.value, this.detail, this.level, this.percent) = (value, detail, level, percent);
        AccessibleName = $"{title}: {value}. {detail}";
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        using (var pen = new Pen(Ui.Border)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        int x = Ui.S(16), w = Width - 2 * x;
        const TextFormatFlags f = TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        TextRenderer.DrawText(g, title, small, new Rectangle(x, Ui.S(12), w, Ui.S(20)), Ui.TextMuted, f);
        if (loading)
        {
            Skeleton.Bar(g, x, Ui.S(43), w * 55 / 100, Ui.S(18));
            Skeleton.Bar(g, x, Ui.S(77), w * 80 / 100, Ui.S(10));
            return;
        }
        TextRenderer.DrawText(g, value, big, new Rectangle(x, Ui.S(33), w, Ui.S(36)), level is { } l && l != Level.Ok ? Ui.ColorOf(l) : Ui.TextDark, f);
        TextRenderer.DrawText(g, detail, small, new Rectangle(x, Ui.S(72), w, Ui.S(20)), Ui.TextMuted, f);
        if (percent is not { } p) return;
        var bar = new Rectangle(x, Ui.S(98), w, Ui.S(6));
        using var back = new SolidBrush(Ui.Border);
        using var fill = new SolidBrush(level is { } c && c != Level.Ok ? Ui.ColorOf(c) : Ui.AccentLight);
        g.FillRectangle(back, bar);
        g.FillRectangle(fill, bar.X, bar.Y, bar.Width * Math.Clamp(p, 0, 100) / 100, bar.Height);
    }
}

/// <summary>Sidebar menu item.</summary>
internal sealed class NavButton : Button
{
    private readonly string icon;
    private readonly Font iconFont = new(Ui.IconFont, 12f);
    private bool active, hover;
    private string badge = "";

    public NavButton(string icon, string text)
    {
        this.icon = icon;
        Text = text;
        AccessibleName = text;
        Font = Ui.Font(10f);
        Dock = DockStyle.Top;
        Height = Ui.S(44);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public bool Active { set { active = value; Invalidate(); } }
    public string Badge { set { badge = value; Invalidate(); } }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Ui.Navy);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var box = new Rectangle(Ui.S(10), Ui.S(3), Width - Ui.S(20), Height - Ui.S(6));
        if (active || hover || Focused)
        {
            using var path = Ui.Round(box, Ui.S(6));
            using var b = new SolidBrush(active ? Ui.AccentLight : Color.FromArgb(28, 58, 104));
            g.FillPath(b, path);
        }
        const TextFormatFlags mid = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(g, icon, iconFont, new Rectangle(box.X + Ui.S(6), 0, Ui.S(32), Height), Color.White, mid | TextFormatFlags.HorizontalCenter);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(box.X + Ui.S(42), 0, box.Width - Ui.S(42), Height), Color.White, mid | TextFormatFlags.Left);
        if (badge == "") return;
        var dot = new Rectangle(box.Right - Ui.S(34), (Height - Ui.S(20)) / 2, Ui.S(26), Ui.S(20));
        using var bp = Ui.Round(dot, Ui.S(9));
        using var red = new SolidBrush(Ui.Red);
        g.FillPath(red, bp);
        using var bf = Ui.Font(8f, true);
        TextRenderer.DrawText(g, badge, bf, dot, Color.White, mid | TextFormatFlags.HorizontalCenter);
    }
}
