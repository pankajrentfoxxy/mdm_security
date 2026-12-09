using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using Rdc.Agent.Core;

namespace Rdc.Agent.Service;

/// <summary>
/// Local channel to RdcSessionHost in the user's session: a named pipe (not a network port) that only SYSTEM, the service account
/// and interactive users can open; network logons are denied. The client's Windows session comes from the OS
/// (GetNamedPipeClientSessionId), never from the message. If no host is connected for the console session, one is started there.
/// </summary>
internal sealed partial class SessionBridge(AgentSettings settings, ILogger<SessionBridge> log) : BackgroundService
{
    public const string PipeName = "rdc-session-host";
    private const int WarningSeconds = 60;
    private readonly ConcurrentDictionary<uint, NamedPipeServerStream> _hosts = new();
    private readonly SemaphoreSlim _lockGate = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, Security());
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var session)) throw new Win32Exception();
                if (_hosts.TryRemove(session, out var old)) await old.DisposeAsync();
                _hosts[session] = pipe;
                LogHostConnected(log, session);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync();
                throw;
            }
            catch (Exception e) when (e is IOException or Win32Exception)
            {
                await pipe.DisposeAsync();
            }
        }
    }

    private PipeSecurity Security()
    {
        var s = new PipeSecurity();
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return s;
    }

    /// <summary>Warn the console user for 60 s, then lock. Codes: docs/api/failure-codes.md.</summary>
    public async Task<ExecutionResult> LockAsync(Guid commandId, CancellationToken ct)
    {
        await _lockGate.WaitAsync(ct);
        try
        {
            var session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF || !UserLoggedOn(session)) return ExecutionResult.Fail("user_not_logged_on");
            if (!_hosts.TryGetValue(session, out var pipe) || !pipe.IsConnected)
            {
                StartHost(session);
                var until = DateTime.UtcNow.AddSeconds(15);
                while ((!_hosts.TryGetValue(session, out pipe) || !pipe.IsConnected) && DateTime.UtcNow < until) await Task.Delay(250, ct);
                if (pipe is not { IsConnected: true }) return ExecutionResult.Fail("notice_ui_unavailable", "session host did not connect");
            }
            try
            {
                using var reader = new StreamReader(pipe, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                await writer.WriteLineAsync(new JsonObject
                {
                    ["op"] = "lock", ["command_id"] = commandId.ToString(), ["warning_seconds"] = WarningSeconds,
                }.ToJsonString().AsMemory(), ct);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(WarningSeconds + 30));
                var line = await reader.ReadLineAsync(timeout.Token);
                var code = line is null ? null : JsonNode.Parse(line)?["result_code"]?.GetValue<string>();
                return code switch
                {
                    "ok" => ExecutionResult.Ok,
                    "session_already_locked" => ExecutionResult.Fail("session_already_locked"),
                    null => ExecutionResult.Fail("notice_ui_unavailable", "session host disconnected"),
                    _ => ExecutionResult.Fail("internal_error", "LockWorkStation failed"),
                };
            }
            catch (Exception e) when (e is IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                _hosts.TryRemove(session, out _);
                return ExecutionResult.Fail("notice_ui_unavailable", e.GetType().Name);
            }
        }
        finally { _lockGate.Release(); }
    }

    private void StartHost(uint session)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "RdcSessionHost.exe");
        if (!settings.MachineScope)
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false }); // dev: we already are the console user
            return;
        }
        if (!WTSQueryUserToken(session, out var userToken)) { LogLaunchFailed(log, Marshal.GetLastPInvokeError()); return; }
        using (userToken)
        {
            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>(), lpDesktop = "winsta0\\default" };
            if (!CreateEnvironmentBlock(out var env, userToken, false)) env = IntPtr.Zero;
            try
            {
                const uint CREATE_UNICODE_ENVIRONMENT = 0x400;
                if (!CreateProcessAsUserW(userToken, exe, null, IntPtr.Zero, IntPtr.Zero, false, CREATE_UNICODE_ENVIRONMENT, env,
                        AppContext.BaseDirectory, ref si, out var pi))
                {
                    LogLaunchFailed(log, Marshal.GetLastPInvokeError());
                    return;
                }
                CloseHandle(pi.hProcess);
                CloseHandle(pi.hThread);
            }
            finally { if (env != IntPtr.Zero) DestroyEnvironmentBlock(env); }
        }
    }

    private static bool UserLoggedOn(uint session)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, session, 5 /* WTSUserName */, out var buf, out _)) return false;
        try { return !string.IsNullOrEmpty(Marshal.PtrToStringUni(buf)); }
        finally { WTSFreeMemory(buf); }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Session host connected from Windows session {Session}")]
    private static partial void LogHostConnected(ILogger l, uint session);
    [LoggerMessage(Level = LogLevel.Error, Message = "Could not start the session host (Win32 error {Error})")]
    private static partial void LogLaunchFailed(ILogger l, int error);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool WTSQueryUserToken(uint sessionId, out SafeAccessTokenHandle token);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("userenv.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);

    [DllImport("userenv.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application, string? commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory, ref STARTUPINFOW startupInfo,
        out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CloseHandle(IntPtr handle);
}
