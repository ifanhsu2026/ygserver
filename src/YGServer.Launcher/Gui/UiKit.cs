using System.Drawing;
using System.Text.Json.Nodes;
using System.Windows.Forms;

namespace YGServer.Launcher.Gui;

/// <summary>现代化商业级 WinForms 视觉组件与 JSON 辅助工具。</summary>
public static class UiKit
{
    public static readonly Color SidebarBg = Color.FromArgb(18, 28, 45);
    public static readonly Color SidebarHover = Color.FromArgb(30, 44, 68);
    public static readonly Color SidebarActive = Color.FromArgb(37, 99, 235);
    public static readonly Color PageBg = Color.FromArgb(243, 246, 251);
    public static readonly Color CardBg = Color.White;
    public static readonly Color BorderColor = Color.FromArgb(224, 230, 240);
    public static readonly Color TextPrimary = Color.FromArgb(20, 30, 48);
    public static readonly Color TextMuted = Color.FromArgb(100, 116, 139);
    public static readonly Color PrimaryBlue = Color.FromArgb(37, 99, 235);
    public static readonly Color SuccessGreen = Color.FromArgb(22, 163, 74);
    public static readonly Color WarnAmber = Color.FromArgb(217, 119, 6);
    public static readonly Color DangerRed = Color.FromArgb(220, 38, 38);

    public static readonly Font FontRegular = new("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
    public static readonly Font FontBold = new("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
    public static readonly Font FontSmall = new("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
    public static readonly Font FontTitle = new("Microsoft YaHei UI", 13f, FontStyle.Bold);
    public static readonly Font FontSection = new("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
    public static readonly Font FontMetric = new("Microsoft YaHei UI", 15f, FontStyle.Bold);
    public static readonly Font FontMono = new("Consolas", 9.5f, FontStyle.Regular);

    public static Panel Card(Padding? padding = null)
    {
        var p = new Panel
        {
            BackColor = CardBg,
            Padding = padding ?? new Padding(16),
            Margin = new Padding(0, 0, 0, 12),
        };
        p.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderColor, 1);
            e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
        };
        p.Resize += (_, _) => p.Invalidate();
        return p;
    }

    public static Button Btn(string text, Color? bg = null, Color? fg = null, int minWidth = 96, int height = 34)
    {
        var back = bg ?? Color.FromArgb(248, 250, 252);
        var fore = fg ?? (bg != null ? Color.White : TextPrimary);
        var b = new Button
        {
            Text = text,
            Font = bg != null ? FontBold : FontRegular,
            BackColor = back,
            ForeColor = fore,
            FlatStyle = FlatStyle.Flat,
            AutoSize = true,
            MinimumSize = new Size(minWidth, height),
            Padding = new Padding(10, 3, 10, 3),
            Margin = new Padding(0, 0, 8, 0),
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderColor = bg ?? BorderColor;
        b.FlatAppearance.BorderSize = 1;
        return b;
    }

    public static Button PrimaryBtn(string text, int minWidth = 104, int height = 34) =>
        Btn(text, PrimaryBlue, Color.White, minWidth, height);

    public static Button SuccessBtn(string text, int minWidth = 128, int height = 36) =>
        Btn(text, SuccessGreen, Color.White, minWidth, height);

    public static Button DangerBtn(string text, int minWidth = 88, int height = 34) =>
        Btn(text, DangerRed, Color.White, minWidth, height);

    public static Label SectionTitle(string text) => new()
    {
        Text = text,
        Font = FontSection,
        ForeColor = TextPrimary,
        AutoSize = true,
        Margin = new Padding(0, 0, 0, 6),
    };

    public static Label PageTitle(string text) => new()
    {
        Text = text,
        Font = FontTitle,
        ForeColor = TextPrimary,
        AutoSize = true,
        Margin = new Padding(0, 0, 12, 0),
    };

    public static Label MutedLabel(string text) => new()
    {
        Text = text,
        Font = FontSmall,
        ForeColor = TextMuted,
        AutoSize = true,
        Margin = new Padding(0, 4, 0, 6),
    };

    public static TextBox Input(string text = "", int width = 260, bool readOnly = false, bool password = false)
    {
        return new TextBox
        {
            Text = text,
            Width = width,
            Font = FontRegular,
            ReadOnly = readOnly,
            UseSystemPasswordChar = password,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(0, 2, 10, 6),
        };
    }

    public static TextBox MultiLineInput(string text = "", int height = 140, bool mono = false, bool readOnly = false)
    {
        return new TextBox
        {
            Text = text,
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            Height = height,
            Dock = DockStyle.Fill,
            Font = mono ? FontMono : FontRegular,
            ReadOnly = readOnly,
            BackColor = readOnly ? Color.FromArgb(248, 250, 252) : Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            AcceptsReturn = true,
            AcceptsTab = true,
        };
    }

    public static DataGridView Grid(params (string header, string prop, int fillWeight)[] cols)
    {
        var g = new DataGridView
        {
            Dock = DockStyle.Fill,
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.None,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            GridColor = Color.FromArgb(236, 240, 246),
            AutoGenerateColumns = false,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            ReadOnly = true,
            MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            EnableHeadersVisualStyles = false,
            Font = FontRegular,
        };
        g.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.FromArgb(248, 250, 252),
            ForeColor = TextMuted,
            Font = FontBold,
            SelectionBackColor = Color.FromArgb(248, 250, 252),
            SelectionForeColor = TextMuted,
            Padding = new Padding(6, 6, 6, 6),
        };
        g.ColumnHeadersHeight = 36;
        g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        g.RowTemplate.Height = 36;
        g.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.White,
            ForeColor = TextPrimary,
            SelectionBackColor = Color.FromArgb(232, 241, 255),
            SelectionForeColor = TextPrimary,
            Padding = new Padding(6, 2, 6, 2),
        };

        foreach (var (header, prop, weight) in cols)
        {
            g.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = header,
                DataPropertyName = prop,
                Name = prop,
                FillWeight = weight,
                SortMode = DataGridViewColumnSortMode.Automatic,
            });
        }
        return g;
    }

    public static Panel LabeledField(string label, Control control, int width = 260)
    {
        var box = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 2,
            AutoSize = true,
            Width = width,
            Margin = new Padding(0, 0, 14, 8),
        };
        box.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        box.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var lbl = new Label { Text = label, Font = FontSmall, ForeColor = TextMuted, AutoSize = true, Margin = new Padding(0, 0, 0, 3) };
        control.Width = width - 4;
        box.Controls.Add(lbl, 0, 0);
        box.Controls.Add(control, 0, 1);
        return box;
    }

    public static Form DialogShell(string title, int width = 760, int height = 620)
    {
        return new Form
        {
            Text = title,
            Size = new Size(width, height),
            MinimumSize = new Size(Math.Min(width, 560), Math.Min(height, 420)),
            StartPosition = FormStartPosition.CenterParent,
            BackColor = PageBg,
            Font = FontRegular,
            MaximizeBox = true,
            MinimizeBox = false,
        };
    }

    // ===== JSON 安全读取辅助 =====
    public static string S(JsonNode? n, string key, string fallback = "")
    {
        try { return n?[key]?.GetValue<string>() ?? fallback; }
        catch { return n?[key]?.ToString() ?? fallback; }
    }

    public static int I(JsonNode? n, string key, int fallback = 0)
    {
        try
        {
            var v = n?[key];
            if (v == null) return fallback;
            if (v is JsonValue jv && jv.TryGetValue<int>(out var i)) return i;
            if (v is JsonValue jvl && jvl.TryGetValue<long>(out var l)) return (int)l;
            return int.TryParse(v.ToString(), out var p) ? p : fallback;
        }
        catch { return fallback; }
    }

    public static long L(JsonNode? n, string key, long fallback = 0)
    {
        try
        {
            var v = n?[key];
            if (v == null) return fallback;
            if (v is JsonValue jv && jv.TryGetValue<long>(out var l)) return l;
            return long.TryParse(v.ToString(), out var p) ? p : fallback;
        }
        catch { return fallback; }
    }

    public static bool B(JsonNode? n, string key, bool fallback = false)
    {
        try
        {
            var v = n?[key];
            if (v == null) return fallback;
            if (v is JsonValue jv && jv.TryGetValue<bool>(out var b)) return b;
            return fallback;
        }
        catch { return fallback; }
    }

    public static List<string> StrList(JsonNode? n, string key)
    {
        var list = new List<string>();
        if (n?[key] is not JsonArray arr) return list;
        foreach (var item in arr)
        {
            var s = item?.ToString();
            if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
        }
        return list;
    }

    public static string FmtBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1048576) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1073741824) return $"{bytes / 1048576.0:0.1} MB";
        return $"{bytes / 1073741824.0:0.2} GB";
    }

    public static string FmtTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "—";
        return DateTimeOffset.TryParse(iso, out var dt) ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : iso;
    }

    public static string? PromptInput(IWin32Window owner, string title, string label, string initialValue = "", bool password = false)
    {
        using var dlg = DialogShell(title, 460, 210);
        dlg.MaximizeBox = false;
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var lbl = new Label { Text = label, AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
        var box = Input(initialValue, 400, password: password);
        box.Dock = DockStyle.Top;

        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        var ok = PrimaryBtn("确定", 88);
        var cancel = Btn("取消", minWidth: 80);
        ok.Click += (_, _) => { dlg.DialogResult = DialogResult.OK; dlg.Close(); };
        cancel.Click += (_, _) => { dlg.DialogResult = DialogResult.Cancel; dlg.Close(); };
        bar.Controls.Add(cancel);
        bar.Controls.Add(ok);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;

        root.Controls.Add(lbl, 0, 0);
        root.Controls.Add(box, 0, 1);
        root.Controls.Add(bar, 0, 2);
        dlg.Controls.Add(root);

        return dlg.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
    }
}

public interface IAdminPage
{
    Control View { get; }
    Task RefreshPageAsync();
}
