using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace SoundRoute.Services;

/// <summary>Phase 3: one Voicemeeter strip as read through the Remote API.</summary>
public sealed record VoicemeeterStripInfo(
    int Index,
    string Label,
    string DeviceName,
    float GainDb,
    float Comp,
    bool SendB1,
    bool SendB2,
    bool SendB3);

/// <summary>
/// Phase 3: Voicemeeter Remote API (VoicemeeterRemote64.dll) client.
///
/// Safety rules:
/// - The DLL is loaded dynamically from the Voicemeeter install folder;
///   when it is missing or login fails, every call simply reports
///   "not connected" and the app keeps working display-only.
/// - Only Strip gain / compressor / B1 / B2 / B3 sends are ever written.
///   A-bus assignments, default devices and formats are never touched,
///   so the FiiO K11 direct path cannot be affected from here.
/// - All native calls are serialized behind one lock.
/// </summary>
public sealed class VoicemeeterRemoteService : IDisposable
{
    private readonly LocalLogger _logger;
    private readonly object _lock = new();
    private IntPtr _dll;
    private bool _loggedIn;
    private bool _disposed;
    private DateTime _lastLoginAttemptUtc = DateTime.MinValue;

    // VBVMR_* delegates (Voicemeeter Remote API, __stdcall + ANSI strings;
    // on x64 the calling convention is unified either way).
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate int LoginDelegate();
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate int LogoutDelegate();
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate int RunVoicemeeterDelegate(int type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate int IsParametersDirtyDelegate();
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate int GetVoicemeeterTypeDelegate(ref int type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate int GetParameterFloatDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string name, ref float value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate int SetParameterFloatDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string name, float value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate int GetParameterStringDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string name, StringBuilder buffer);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int GetParameterStringWDelegate(
        [MarshalAs(UnmanagedType.LPWStr)] string name, StringBuilder buffer);

    private LoginDelegate? _login;
    private LogoutDelegate? _logout;
    private RunVoicemeeterDelegate? _runVoicemeeter;
    private IsParametersDirtyDelegate? _isParametersDirty;
    private GetVoicemeeterTypeDelegate? _getVoicemeeterType;
    private GetParameterFloatDelegate? _getParameterFloat;
    private SetParameterFloatDelegate? _setParameterFloat;
    private GetParameterStringDelegate? _getParameterString;
    private GetParameterStringWDelegate? _getParameterStringW;

    public VoicemeeterRemoteService(LocalLogger logger)
    {
        _logger = logger;
    }

    /// <summary>True when VoicemeeterRemote64.dll was found and loaded.</summary>
    public bool IsDllAvailable { get; private set; }

    /// <summary>True after a successful VBVMR_Login.</summary>
    public bool IsLoggedIn => _loggedIn;

    /// <summary>True when the Voicemeeter application itself is running
    /// (login result 0, or GetVoicemeeterType answers). Login result 1
    /// means registered but the app is not launched yet.</summary>
    public bool IsServerRunning { get; private set; }

    /// <summary>1 = Voicemeeter, 2 = Banana, 3 = Potato, 0 = unknown.</summary>
    public int VoicemeeterType { get; private set; }

    public string VoicemeeterTypeName => VoicemeeterType switch
    {
        1 => "Voicemeeter",
        2 => "Voicemeeter Banana",
        3 => "Voicemeeter Potato",
        _ => "Voicemeeter"
    };

    /// <summary>Hardware input strips (Potato 5 / Banana 3 / basic 2).</summary>
    public int HardwareStripCount => VoicemeeterType switch { 3 => 5, 2 => 3, 1 => 2, _ => 5 };

    /// <summary>Total strips including virtual inputs (Potato 8 / Banana 5 / basic 3).</summary>
    public int StripCount => VoicemeeterType switch { 3 => 8, 2 => 5, 1 => 3, _ => 8 };

    private static IEnumerable<string> CandidateDllPaths()
    {
        // Registry: uninstall entry carries the install location.
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            string? location = null;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = baseKey.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\VB:Voicemeeter {17359A74-1236-5467}");
                location = key?.GetValue("InstallLocation") as string;
            }
            catch
            {
                // Registry probing must never break startup.
            }
            if (!string.IsNullOrWhiteSpace(location))
                yield return Path.Combine(location, "VoicemeeterRemote64.dll");
        }

        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
                 })
        {
            if (!string.IsNullOrWhiteSpace(root))
                yield return Path.Combine(root, "VB", "Voicemeeter", "VoicemeeterRemote64.dll");
        }
    }

    private bool EnsureDllLoaded()
    {
        if (_dll != IntPtr.Zero)
            return true;
        foreach (var path in CandidateDllPaths())
        {
            try
            {
                if (!File.Exists(path))
                    continue;
                _dll = NativeLibrary.Load(path);
                _login = GetDelegate<LoginDelegate>("VBVMR_Login");
                _logout = GetDelegate<LogoutDelegate>("VBVMR_Logout");
                _runVoicemeeter = GetDelegate<RunVoicemeeterDelegate>("VBVMR_RunVoicemeeter");
                _isParametersDirty = GetDelegate<IsParametersDirtyDelegate>("VBVMR_IsParametersDirty");
                _getVoicemeeterType = GetDelegate<GetVoicemeeterTypeDelegate>("VBVMR_GetVoicemeeterType");
                _getParameterFloat = GetDelegate<GetParameterFloatDelegate>("VBVMR_GetParameterFloat");
                _setParameterFloat = GetDelegate<SetParameterFloatDelegate>("VBVMR_SetParameterFloat");
                _getParameterString = GetDelegate<GetParameterStringDelegate>("VBVMR_GetParameterStringA");
                _getParameterStringW = GetDelegate<GetParameterStringWDelegate>("VBVMR_GetParameterStringW");
                IsDllAvailable = _login != null && _getParameterFloat != null && _setParameterFloat != null;
                _logger.Info($"VoicemeeterRemote64.dll loaded: {path} (available={IsDllAvailable})");
                return IsDllAvailable;
            }
            catch (Exception ex)
            {
                _logger.Warn($"VoicemeeterRemote64.dll load failed ({path}): {ex.Message}");
            }
        }
        IsDllAvailable = false;
        return false;
    }

    private T? GetDelegate<T>(string exportName) where T : Delegate
    {
        try
        {
            return NativeLibrary.TryGetExport(_dll, exportName, out var address)
                ? Marshal.GetDelegateForFunctionPointer<T>(address)
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Make sure we are logged in. VBVMR_Login returns 0 when Voicemeeter
    /// is running, 1 when the login worked but the app is not launched
    /// yet, and a negative value on failure. Retried at most every 5s.
    /// </summary>
    public bool EnsureLoggedIn()
    {
        lock (_lock)
        {
            if (_disposed)
                return false;
            if (_loggedIn && IsServerRunning)
                return true;
            var now = DateTime.UtcNow;
            if (now - _lastLoginAttemptUtc < TimeSpan.FromSeconds(2))
                return _loggedIn;
            _lastLoginAttemptUtc = now;
            if (!EnsureDllLoaded() || _login == null)
                return false;
            try
            {
                // Login is once per client lifetime; when already logged
                // in but the app was not launched, only probe the type
                // (a second Login returns -2 unexpected login).
                if (!_loggedIn)
                {
                    var result = _login();
                    _loggedIn = result >= 0;
                    IsServerRunning = result == 0;
                    _logger.Info($"VBVMR_Login result={result}");
                }
                if (_loggedIn)
                    ProbeServerRunningLocked(logChange: true);
                return _loggedIn;
            }
            catch (Exception ex)
            {
                _logger.Warn($"VBVMR_Login failed: {ex.Message}");
                _loggedIn = false;
                return false;
            }
        }
    }

    /// <summary>Ask Voicemeeter to launch. Phase 5.2: real-machine
    /// evidence (2026-12-25) is VBVMR_Login result=0 type=2, i.e. this
    /// PC runs Banana — RunVoicemeeter(6) (Potato x64) launched
    /// nothing, just like (3) before it. RunVoicemeeter also returns
    /// 0 for a wrong type, so each attempt is verified by probing
    /// GetVoicemeeterType until the server answers; only then is the
    /// next candidate tried. Order: 5 (Banana x64) -> 2 (Banana) ->
    /// 6 (Potato x64) -> 3 (Potato) -> exe files enumerated in the
    /// install folder (voicemeeter*.exe, Banana names first).
    /// Synchronous and may take a few seconds; call off the UI thread.
    /// Never throws.</summary>
    public bool RunVoicemeeter()
    {
        // _lock is taken per native call only, never across the
        // launch waits: EnsureLoggedIn is called from the UI-thread
        // snapshot and must not freeze behind a launch attempt.
        if (_disposed)
            return false;
        EnsureLoggedInForRun();
        if (ProbeServerRunning())
            return true; // already running
        if (EnsureDllLoaded() && _runVoicemeeter != null)
        {
            foreach (var type in new[] { 5, 2, 6, 3 })
            {
                if (_disposed)
                    return false;
                try
                {
                    int result;
                    lock (_lock)
                        result = _runVoicemeeter(type);
                    _logger.Info($"VBVMR_RunVoicemeeter({type}) result={result}");
                }
                catch (Exception ex)
                {
                    _logger.Warn($"VBVMR_RunVoicemeeter({type}) failed: {ex.Message}");
                    continue;
                }
                if (WaitForServer(TimeSpan.FromSeconds(3)))
                {
                    _logger.Info(
                        $"Voicemeeter launched via RunVoicemeeter({type}), " +
                        $"type={VoicemeeterType}");
                    _lastLoginAttemptUtc = DateTime.MinValue;
                    return true;
                }
                _logger.Info(
                    $"VBVMR_RunVoicemeeter({type}): server still not answering, trying next");
            }
        }
        // Direct exe fallback: enumerate voicemeeter*.exe in the
        // install folder(s) so the installed edition's exe is used
        // whatever it is named (Banana x64 is voicemeeter8x64.exe,
        // Potato x64 voicemeeterpro_x64.exe, ...).
        foreach (var exePath in EnumerateVoicemeeterExes())
        {
            if (_disposed)
                return false;
            try
            {
                Process.Start(new ProcessStartInfo(exePath)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exePath)
                });
                _logger.Info($"Voicemeeter exe started: {exePath}");
            }
            catch (Exception ex)
            {
                _logger.Warn($"Voicemeeter exe launch failed ({exePath}): {ex.Message}");
                continue;
            }
            if (WaitForServer(TimeSpan.FromSeconds(4)))
            {
                _logger.Info(
                    $"Voicemeeter launched via exe, type={VoicemeeterType}");
                _lastLoginAttemptUtc = DateTime.MinValue;
                return true;
            }
            _logger.Info(
                $"Voicemeeter exe {Path.GetFileName(exePath)}: " +
                "server still not answering, trying next");
        }
        _lastLoginAttemptUtc = DateTime.MinValue;
        return false;
    }

    private bool ProbeServerRunning()
    {
        lock (_lock)
            return ProbeServerRunningLocked(logChange: true);
    }

    /// <summary>Caller holds _lock. Probe GetVoicemeeterType once and
    /// update IsServerRunning / VoicemeeterType. Login must already
    /// have happened (a second Login returns -2).</summary>
    private bool ProbeServerRunningLocked(bool logChange)
    {
        if (!_loggedIn || _getVoicemeeterType == null)
            return false;
        try
        {
            var type = 0;
            var typeResult = _getVoicemeeterType(ref type);
            if (typeResult == 0 && type is >= 1 and <= 3)
            {
                if (logChange && !IsServerRunning)
                    _logger.Info($"Voicemeeter server detected: type={type}");
                VoicemeeterType = type;
                IsServerRunning = true;
            }
            else if (IsServerRunning)
            {
                IsServerRunning = false;
                if (logChange)
                    _logger.Info(
                        $"Voicemeeter server gone: GetVoicemeeterType result={typeResult} type={type}");
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"VBVMR_GetVoicemeeterType failed: {ex.Message}");
            IsServerRunning = false;
        }
        return IsServerRunning;
    }

    /// <summary>Wait (polling the type probe) for the Voicemeeter
    /// server to answer after a launch attempt. RunVoicemeeter
    /// returns 0 even for the wrong edition, so this probe is the
    /// only trustworthy success signal.</summary>
    private bool WaitForServer(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (_disposed)
                return false;
            lock (_lock)
            {
                if (ProbeServerRunningLocked(logChange: false))
                    return true;
            }
            if (DateTime.UtcNow >= deadline)
                return false;
            Thread.Sleep(250);
        }
    }

    /// <summary>voicemeeter*.exe files in the install folder(s),
    /// most-likely edition first (Banana, then Potato, then basic);
    /// helper exes (MacroButtons, setup, ...) excluded.</summary>
    private IEnumerable<string> EnumerateVoicemeeterExes()
    {
        var priority = new[]
        {
            "voicemeeter8x64.exe", "voicemeeter8.exe",
            "voicemeeterpro_x64.exe", "voicemeeterprox64.exe",
            "voicemeeterpro.exe",
            "voicemeeter_x64.exe", "voicemeeterx64.exe",
            "voicemeeter.exe"
        };
        var found = new List<string>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dllPath in CandidateDllPaths())
        {
            var dir = Path.GetDirectoryName(dllPath);
            if (string.IsNullOrEmpty(dir) || !seenDirs.Add(dir) ||
                !Directory.Exists(dir))
                continue;
            try
            {
                foreach (var exe in Directory.EnumerateFiles(dir, "voicemeeter*.exe"))
                {
                    var name = Path.GetFileName(exe);
                    if (name.Contains("macro", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("remote", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!found.Contains(exe, StringComparer.OrdinalIgnoreCase))
                        found.Add(exe);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn($"Voicemeeter exe enumeration failed ({dir}): {ex.Message}");
            }
        }
        _logger.Info(
            $"Voicemeeter exe candidates: " +
            $"{(found.Count == 0 ? "(none)" : string.Join(", ", found.Select(Path.GetFileName)))}");
        return found
            .OrderBy(exe =>
            {
                var index = Array.FindIndex(priority, p =>
                    string.Equals(p, Path.GetFileName(exe),
                        StringComparison.OrdinalIgnoreCase));
                return index < 0 ? priority.Length : index;
            })
            .ThenBy(exe => Path.GetFileName(exe), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void EnsureLoggedInForRun()
    {
        // Login must precede RunVoicemeeter.
        lock (_lock)
        {
            if (_loggedIn || !EnsureDllLoaded() || _login == null)
                return;
            try
            {
                var result = _login();
                _loggedIn = result >= 0;
                IsServerRunning = result == 0;
                _logger.Info($"VBVMR_Login (before run) result={result}");
            }
            catch (Exception ex)
            {
                _logger.Warn($"VBVMR_Login failed: {ex.Message}");
            }
        }
    }

    public bool IsParametersDirty()
    {
        lock (_lock)
        {
            if (!_loggedIn || _isParametersDirty == null)
                return false;
            try { return _isParametersDirty() == 1; }
            catch { return false; }
        }
    }

    private float? GetFloat(string name)
    {
        if (_getParameterFloat == null)
            return null;
        try
        {
            var value = 0f;
            return _getParameterFloat(name, ref value) == 0 ? value : null;
        }
        catch
        {
            return null;
        }
    }

    private string GetString(string name)
    {
        // Unicode first: strip labels / device names on a Japanese
        // Windows can contain Japanese text that the ANSI getter
        // returns empty or mangled, and name-based strip mapping
        // then silently fails (wire/gain become display-only).
        if (_getParameterStringW != null)
        {
            try
            {
                var buffer = new StringBuilder(512);
                if (_getParameterStringW(name, buffer) == 0 &&
                    buffer.Length > 0)
                    return buffer.ToString().Trim();
            }
            catch
            {
                // Fall through to the ANSI getter.
            }
        }
        if (_getParameterString == null)
            return string.Empty;
        try
        {
            var buffer = new StringBuilder(512);
            return _getParameterString(name, buffer) == 0 ? buffer.ToString().Trim() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>Read every strip (label, device, gain, comp, B1/B2 sends).
    /// Empty when not logged in or Voicemeeter is not answering.</summary>
    public IReadOnlyList<VoicemeeterStripInfo> ReadStrips()
    {
        lock (_lock)
        {
            if (!_loggedIn)
                return [];
            // Remote API synchronization: polling IsParametersDirty
            // is what refreshes the client's parameter cache.
            try { _isParametersDirty?.Invoke(); }
            catch { /* reads below report what they can */ }
            var strips = new List<VoicemeeterStripInfo>();
            for (var i = 0; i < StripCount; i++)
            {
                var gain = GetFloat($"Strip[{i}].Gain");
                if (gain == null)
                    continue; // strip does not exist / engine not answering
                var label = GetString($"Strip[{i}].Label");
                var device = GetString($"Strip[{i}].device.name");
                strips.Add(new VoicemeeterStripInfo(
                    i,
                    label,
                    device,
                    gain.Value,
                    GetFloat($"Strip[{i}].Comp") ?? 0f,
                    (GetFloat($"Strip[{i}].B1") ?? 0f) > 0.5f,
                    (GetFloat($"Strip[{i}].B2") ?? 0f) > 0.5f,
                    // B3 exists only on Potato; elsewhere the read
                    // simply fails and counts as off.
                    (GetFloat($"Strip[{i}].B3") ?? 0f) > 0.5f));
            }
            return strips;
        }
    }

    private bool SetFloat(string name, float value)
    {
        lock (_lock)
        {
            if (!_loggedIn || _setParameterFloat == null)
                return false;
            try
            {
                var result = _setParameterFloat(name, value);
                if (result != 0)
                    _logger.Warn($"VBVMR_SetParameterFloat({name}={value}) result={result}");
                return result == 0;
            }
            catch (Exception ex)
            {
                _logger.Warn($"VBVMR_SetParameterFloat({name}) failed: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>Route a strip to a virtual bus (1 = B1, 2 = B2,
    /// 3 = B3 on Potato).
    /// Only B-bus sends are written; A-bus routing is never touched.</summary>
    public bool SetStripBusSend(int stripIndex, int bus, bool enabled) =>
        bus is >= 1 and <= 3 &&
        SetFloat($"Strip[{stripIndex}].B{bus}", enabled ? 1f : 0f);

    public bool SetStripGainDb(int stripIndex, double gainDb) =>
        SetFloat($"Strip[{stripIndex}].Gain", (float)Math.Clamp(gainDb, -60, 12));

    public bool SetStripComp(int stripIndex, double comp) =>
        SetFloat($"Strip[{stripIndex}].Comp", (float)Math.Clamp(comp, 0, 10));

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                if (_loggedIn)
                    _logout?.Invoke();
            }
            catch
            {
                // Shutdown must not throw.
            }
            _loggedIn = false;
            IsServerRunning = false;
            if (_dll != IntPtr.Zero)
            {
                try { NativeLibrary.Free(_dll); }
                catch { /* ignore */ }
                _dll = IntPtr.Zero;
            }
        }
    }
}
