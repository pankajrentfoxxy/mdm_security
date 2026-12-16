namespace Rdc.Agent.SessionHost;

/// <summary>
/// The Lost mode disclosure (ADR-0025): says who is receiving this laptop's location, for as long as they do. It stays on top and has no
/// close button, but takes no focus and leaves the rest of the screen usable; it can be moved between the top and the bottom edge.
/// </summary>
internal sealed class LostBanner : Form
{
    private readonly Label _text;
    private bool _bottom;

    public LostBanner(string text)
    {
        Text = "Devisafe Everywhere";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = true;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(0x7C, 0x2D, 0x12);
        ForeColor = Color.White;
        Font = new Font("Segoe UI Semibold", 11f);
        var move = new Button
        {
            Text = "Move", AccessibleName = "Move this banner to the other edge of the screen", Dock = DockStyle.Right, AutoSize = true,
            FlatStyle = FlatStyle.Flat, ForeColor = Color.White, BackColor = BackColor,
        };
        move.Click += (_, _) => { _bottom = !_bottom; Place(); };
        _text = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, UseMnemonic = false, Padding = new Padding(12, 6, 12, 6) };
        Controls.Add(_text);
        Controls.Add(move);
        Set(text);
    }

    protected override bool ShowWithoutActivation => true;

    public void Set(string text)
    {
        _text.Text = text;
        AccessibleName = text;
        Place();
    }

    private void Place()
    {
        var area = Screen.PrimaryScreen!.WorkingArea;
        var needed = TextRenderer.MeasureText(_text.Text, Font, new Size(area.Width - 160, 0), TextFormatFlags.WordBreak);
        var height = needed.Height + 20;
        Bounds = new Rectangle(area.Left, _bottom ? area.Bottom - height : area.Top, area.Width, height);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) e.Cancel = true; // Alt+F4: it ends with Lost mode, not before
        base.OnFormClosing(e);
    }
}
