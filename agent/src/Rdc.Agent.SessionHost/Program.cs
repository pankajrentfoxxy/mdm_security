using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Rdc.Agent.SessionHost;

/// <summary>
/// Runs in the interactive user session (started by the service on demand, see SessionBridge). Connects to the service's
/// named pipe. On a lock request it shows a 60-second warning, then calls LockWorkStation() — the normal Windows lock;
/// the user unlocks with their own credentials as usual. On a notice request it shows the server-approved text in a
/// window, branded with the managing organisation's name, that the user can close. It collects nothing and has no network access of its own.
/// </summary>
internal static partial class Program
{
    public const string PipeName = "rdc-session-host";
    private static volatile bool _locked;

    [STAThread]
    private static int Main()
    {
        using var single = new Mutex(true, @"Local\RdcSessionHost", out var first);
        if (!first) return 0;
        ApplicationConfiguration.Initialize();
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock) _locked = true;
            else if (e.Reason == SessionSwitchReason.SessionUnlock) _locked = false;
        };
        var ui = new Form { ShowInTaskbar = false, WindowState = FormWindowState.Minimized, Visible = false };
        _ = ui.Handle; // creates the UI thread's window so pipe work can marshal onto it
        var sync = SynchronizationContext.Current!;
        _ = Task.Run(() => PipeLoopAsync(sync));
        Application.Run();
        return 0;
    }

    private static async Task PipeLoopAsync(SynchronizationContext ui)
    {
        while (true)
        {
            try
            {
                await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(10_000);
                using var reader = new StreamReader(pipe);
                await using var writer = new StreamWriter(pipe) { AutoFlush = true };
                var gate = new SemaphoreSlim(1, 1);
                async Task SendAsync(JsonObject o)
                {
                    await gate.WaitAsync();
                    try { await writer.WriteLineAsync(o.ToJsonString()); }
                    finally { gate.Release(); }
                }
                while (await reader.ReadLineAsync() is { } line)
                {
                    var req = JsonNode.Parse(line)!.AsObject();
                    var id = req["command_id"]?.GetValue<string>();
                    switch (req["op"]?.GetValue<string>())
                    {
                        case "lock":
                            var code = _locked ? "session_already_locked"
                                : await WarnThenLockAsync(ui, req["warning_seconds"]?.GetValue<int>() ?? 60, req["message"]?.GetValue<string>());
                            await SendAsync(new JsonObject { ["command_id"] = id, ["result_code"] = code });
                            break;
                        case "lost_banner":
                            await SetBannerAsync(ui, req["text"]?.GetValue<string>());
                            await SendAsync(new JsonObject { ["command_id"] = id, ["result_code"] = "ok" });
                            break;
                        case "notice":
                            await ShowNoticeAsync(ui, req["text"]?.GetValue<string>() ?? "", req["support_contact"]?.GetValue<string>() ?? "", req["vendor_name"]?.GetValue<string>(),
                                onClosed: () => _ = SendAsync(new JsonObject { ["op"] = "dismissed", ["command_id"] = id }));
                            await SendAsync(new JsonObject { ["command_id"] = id, ["result_code"] = "ok" });
                            break;
                    }
                }
            }
            catch (Exception e) when (e is IOException or TimeoutException or JsonException or UnauthorizedAccessException) { }
            // No service, no location: the banner must not claim otherwise. The service puts it back before it reads the next position.
            await SetBannerAsync(ui, null);
            await Task.Delay(TimeSpan.FromSeconds(10));
        }
    }

    private static LostBanner? _banner; // UI thread only

    /// <summary>Completes once the banner is visible with this text (or gone, for null).</summary>
    private static Task SetBannerAsync(SynchronizationContext ui, string? text)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(_ =>
        {
            try
            {
                if (text is null)
                {
                    _banner?.Dispose();
                    _banner = null;
                }
                else if (_banner is null)
                {
                    _banner = new LostBanner(text);
                    _banner.Show();
                }
                else _banner.Set(text);
                done.TrySetResult();
            }
            catch (Exception e) { done.TrySetException(new IOException("banner", e)); } // the service gets no answer and reads no position
        }, null);
        return done.Task;
    }

    private static Task<string> WarnThenLockAsync(SynchronizationContext ui, int seconds, string? message)
    {
        // Re-lock while restricted: no countdown (M3). Otherwise a visible warning first.
        if (seconds <= 0) return Task.FromResult(LockWorkStation() ? "ok" : "internal_error");
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(_ =>
        {
            var form = new LockWarning(seconds, message ?? LockWarning.Message);
            form.FormClosed += (_, _) => done.TrySetResult(LockWorkStation() ? "ok" : "internal_error");
            form.Show();
            form.Activate();
        }, null);
        return done.Task;
    }

    /// <summary>Completes once the window is visible; <paramref name="onClosed"/> runs when the user closes it.</summary>
    private static Task ShowNoticeAsync(SynchronizationContext ui, string text, string support, string? vendor, Action onClosed)
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(_ =>
        {
            var form = new NoticeWindow(text, support, vendor);
            form.Shown += (_, _) => shown.TrySetResult();
            form.FormClosed += (_, _) => onClosed();
            form.Show();
            form.Activate();
        }, null);
        return shown.Task;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LockWorkStation();
}

/// <summary>The 60-second warning. Neutral wording (spec "Safety UX"); the lock happens when the countdown ends or on "Lock now".</summary>
internal sealed class LockWarning : Form
{
    public const string Message = "Your administrator has requested this device be locked. Save your work.";
    private int _remaining;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };

    public LockWarning(int seconds, string text)
    {
        _remaining = seconds;
        Text = "Devisafe Everywhere";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ControlBox = false;
        TopMost = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(20);
        Font = new Font("Segoe UI", 11f);
        AccessibleName = text;

        var message = new Label { Text = text, AutoSize = true, MaximumSize = new Size(440, 0) };
        var countdown = new Label { AutoSize = true, Margin = new Padding(0, 12, 0, 12) };
        var lockNow = new Button { Text = "Lock now", AutoSize = true };
        lockNow.Click += (_, _) => Close();
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
        layout.Controls.AddRange([message, countdown, lockNow]);
        Controls.Add(layout);
        AcceptButton = lockNow;

        void Tick()
        {
            countdown.Text = $"This device will lock in {_remaining} seconds. Unlock it afterwards as usual.";
            if (_remaining-- <= 0) Close();
        }
        _timer.Tick += (_, _) => Tick();
        Tick();
        _timer.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Dispose();
        base.OnFormClosed(e);
    }
}

/// <summary>
/// The notice window (RDC-006): branded with the organisation that manages the device (ADR-0023), shows only the text the backend signed, the support contact, and a
/// close button. It never blocks the desktop and never asks for anything.
/// </summary>
internal sealed class NoticeWindow : Form
{
    public NoticeWindow(string text, string support, string? vendor)
    {
        var org = vendor ?? "The organisation that manages this laptop";
        Text = $"{org}: message about this device";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        TopMost = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(20);
        Font = new Font("Segoe UI", 11f);
        AccessibleName = $"Notice from {org}: {text}";

        var brand = new Label { Text = org, AutoSize = true, UseMnemonic = false, MaximumSize = new Size(460, 0), Font = new Font("Segoe UI Semibold", 16f), ForeColor = Color.FromArgb(0xC2, 0x41, 0x0C) };
        var who = new Label
        {
            Text = $"This laptop is managed by {org}. This message comes from {org} through Devisafe Everywhere.", AutoSize = true, UseMnemonic = false,
            MaximumSize = new Size(460, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(0, 0, 0, 12),
        };
        var body = new Label { Text = text, AutoSize = true, MaximumSize = new Size(460, 0), UseMnemonic = false };
        var contact = new Label { Text = "Support: " + support, AutoSize = true, MaximumSize = new Size(460, 0), UseMnemonic = false, Margin = new Padding(0, 12, 0, 12) };
        var close = new Button { Text = "Close", AutoSize = true };
        close.Click += (_, _) => Close();
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
        layout.Controls.AddRange([brand, who, body, contact, close]);
        Controls.Add(layout);
        AcceptButton = close;
        CancelButton = close;
    }
}
