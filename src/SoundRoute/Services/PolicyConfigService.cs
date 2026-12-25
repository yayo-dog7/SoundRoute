using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SoundRoute.Services;

/// <summary>
/// Isolated adapter for switching Windows default audio endpoints via the undocumented
/// IPolicyConfig COM interface. Failures are captured and returned without throwing.
/// Never modifies audio formats or mixer routing.
/// </summary>
public interface IDefaultDeviceSwitcher
{
    bool TrySetDefaultEndpoint(string endpointId, bool includeCommunications, out string? errorMessage);
}

/// <summary>
/// Phase 2.21: per-application default render endpoint (the same
/// undocumented AudioPolicyConfig mechanism behind Settings &gt; Sound &gt;
/// Volume mixer, also used by EarTrumpet / SoundSwitch). Setting an
/// endpoint routes that process only; it never changes the system
/// default device or any endpoint format, so the FiiO K11 path and
/// normal playback are untouched. A null/empty endpoint id clears the
/// per-app preference back to the Windows default.
/// </summary>
public interface IAppAudioPolicy
{
    bool TrySetAppDefaultEndpoint(uint processId, string? endpointId, out string? errorMessage);
    bool TryGetAppDefaultEndpoint(uint processId, out string? endpointId, out string? errorMessage);
}

public sealed class PolicyConfigService : IDefaultDeviceSwitcher, IAppAudioPolicy
{
    private readonly LocalLogger _logger;
    // Phase 5.18: cache the IPolicyConfig instance instead of
    // Activator.CreateInstance + ReleaseComObject on every switch.
    // Calls are serialized on _policyLock (the VM already serializes
    // default switches; this also covers any other caller).
    private readonly object _policyLock = new();
    private IPolicyConfig? _policyConfig;

    public PolicyConfigService(LocalLogger logger)
    {
        _logger = logger;
    }

    public bool TrySetDefaultEndpoint(string endpointId, bool includeCommunications, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            errorMessage = "Endpoint ID が空のため既定デバイスを切り替えられません。";
            return false;
        }

        var watch = Stopwatch.StartNew();
        lock (_policyLock)
        {
            var lockWaitMs = watch.ElapsedMilliseconds;
            try
            {
                if (_policyConfig == null)
                {
                    var policyConfigType = Type.GetTypeFromCLSID(new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9"));
                    if (policyConfigType == null)
                    {
                        errorMessage = "IPolicyConfig CLSID を解決できませんでした。";
                        _logger.Error(errorMessage);
                        return false;
                    }

                    var rawInstance = Activator.CreateInstance(policyConfigType);
                    if (rawInstance is not IPolicyConfig created)
                    {
                        errorMessage = "IPolicyConfig COM インターフェイスを取得できませんでした。";
                        _logger.Error(errorMessage);
                        return false;
                    }
                    _policyConfig = created;
                }

                // Phase 5.18: per-role timing in the log line, so a slow
                // switch shows which SetDefaultEndpoint call (if any)
                // is the bottleneck vs. session migration afterwards.
                var t0 = watch.ElapsedMilliseconds;
                var hrConsole = _policyConfig.SetDefaultEndpoint(endpointId, ERole.eConsole);
                var t1 = watch.ElapsedMilliseconds;
                var hrMultimedia = _policyConfig.SetDefaultEndpoint(endpointId, ERole.eMultimedia);
                var t2 = watch.ElapsedMilliseconds;
                var hrComm = includeCommunications
                    ? _policyConfig.SetDefaultEndpoint(endpointId, ERole.eCommunications)
                    : 0;
                var t3 = watch.ElapsedMilliseconds;

                if (hrConsole != 0 || hrMultimedia != 0 || hrComm != 0)
                {
                    errorMessage = $"既定デバイス切替に失敗しました (HRESULT: 0x{hrConsole:X8} / 0x{hrMultimedia:X8} / 0x{hrComm:X8})。";
                    _logger.Warn(errorMessage);
                    return false;
                }

                _logger.Info(
                    $"Switched default endpoint to '{endpointId}' (includeComm={includeCommunications}) " +
                    $"in {t3}ms (lockWait={lockWaitMs}ms console={t1 - t0}ms " +
                    $"multimedia={t2 - t1}ms comm={t3 - t2}ms).");
                return true;
            }
            catch (Exception ex)
            {
                // Drop the cached instance so the next switch recreates
                // it (e.g. audio service restart invalidated it).
                _policyConfig = null;
                errorMessage = $"既定デバイス切替エラー: {ex.Message}";
                _logger.Error($"IPolicyConfig failed for endpoint '{endpointId}'.", ex);
                return false;
            }
        }
    }


    // ---- Phase 2.21: per-app output endpoint (AudioPolicyConfig) ----
    // Activated via RoGetActivationFactory("Windows.Media.Internal.
    // AudioPolicyConfig"). The vtable layout is identical across
    // Windows 10/11 builds (0-2 IUnknown, 3-5 IInspectable, 6-24
    // opaque volume-group/chat methods, 25 SetPersisted..., 26
    // GetPersisted..., 27 ClearAll...); only the activation IID
    // changed at build 21390 (21H2). Both IIDs are tried. Calls go
    // through explicit vtable slots because .NET 5+ removed the
    // built-in WinRT HSTRING/IInspectable marshalling.
    private const int SlotSetPersistedDefaultAudioEndpoint = 25;
    private const int SlotGetPersistedDefaultAudioEndpoint = 26;
    private const int EDataFlowRender = 0;
    private const string RenderInterfaceSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    private const string MmdevapiPrefix = @"\\?\SWD#MMDEVAPI#";

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(
        string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(
        IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetPersistedDefaultAudioEndpointDelegate(
        IntPtr self, uint processId, int flow, int role, IntPtr deviceId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPersistedDefaultAudioEndpointDelegate(
        IntPtr self, uint processId, int flow, int role, out IntPtr deviceId);

    /// <summary>Wrap a plain endpoint id ("{0.0.0...}.{guid}") into the
    /// device-interface path form the per-app API stores. Already
    /// wrapped values pass through; empty stays empty (= default).</summary>
    internal static string ToPolicyEndpointId(string? endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            return string.Empty;
        var id = endpointId.Trim();
        if (id.StartsWith(MmdevapiPrefix, StringComparison.OrdinalIgnoreCase))
            return id;
        return MmdevapiPrefix + id + RenderInterfaceSuffix;
    }

    /// <summary>Inverse of <see cref="ToPolicyEndpointId"/>.</summary>
    internal static string? FromPolicyEndpointId(string? policyId)
    {
        if (string.IsNullOrWhiteSpace(policyId))
            return null;
        var id = policyId.Trim();
        if (id.StartsWith(MmdevapiPrefix, StringComparison.OrdinalIgnoreCase))
            id = id[MmdevapiPrefix.Length..];
        if (id.EndsWith(RenderInterfaceSuffix, StringComparison.OrdinalIgnoreCase))
            id = id[..^RenderInterfaceSuffix.Length];
        return id.Length == 0 ? null : id;
    }

    private bool TryCreateAudioPolicyFactory(out IntPtr factory, out string? errorMessage)
    {
        factory = IntPtr.Zero;
        errorMessage = null;
        var className = IntPtr.Zero;
        try
        {
            var hr = WindowsCreateString(
                "Windows.Media.Internal.AudioPolicyConfig",
                (uint)"Windows.Media.Internal.AudioPolicyConfig".Length,
                out className);
            if (hr != 0 || className == IntPtr.Zero)
            {
                errorMessage = $"AudioPolicyConfig クラス名の作成に失敗しました (HRESULT: 0x{hr:X8})。";
                return false;
            }

            // 21H2+ IID first, pre-21H2 IID as fallback.
            var iids = Environment.OSVersion.Version.Build >= 21390
                ? new[]
                {
                    new Guid("AB3D4648-E242-459F-B02F-541C70306324"),
                    new Guid("2A59116D-6C4F-45E0-A74F-707E3FEF9258")
                }
                : new[]
                {
                    new Guid("2A59116D-6C4F-45E0-A74F-707E3FEF9258"),
                    new Guid("AB3D4648-E242-459F-B02F-541C70306324")
                };

            var lastHr = 0;
            foreach (var iid in iids)
            {
                var candidate = iid;
                lastHr = RoGetActivationFactory(className, ref candidate, out factory);
                if (lastHr == 0 && factory != IntPtr.Zero)
                    return true;
                factory = IntPtr.Zero;
            }

            errorMessage = $"AudioPolicyConfig を取得できませんでした (HRESULT: 0x{lastHr:X8})。";
            _logger.Warn(errorMessage);
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = $"AudioPolicyConfig 取得エラー: {ex.Message}";
            _logger.Error("RoGetActivationFactory failed.", ex);
            return false;
        }
        finally
        {
            if (className != IntPtr.Zero)
                WindowsDeleteString(className);
        }
    }

    private static IntPtr VtableSlot(IntPtr instance, int slot)
    {
        var vtable = Marshal.ReadIntPtr(instance);
        return Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
    }

    public bool TrySetAppDefaultEndpoint(uint processId, string? endpointId, out string? errorMessage)
    {
        errorMessage = null;
        if (processId == 0)
        {
            errorMessage = "プロセスIDが無いためアプリ別出力先を設定できません。";
            return false;
        }
        if (!TryCreateAudioPolicyFactory(out var factory, out errorMessage))
            return false;

        var deviceHString = IntPtr.Zero;
        try
        {
            var policyId = ToPolicyEndpointId(endpointId);
            var hr = WindowsCreateString(policyId, (uint)policyId.Length, out deviceHString);
            if (hr != 0)
            {
                errorMessage = $"出力先IDの作成に失敗しました (HRESULT: 0x{hr:X8})。";
                return false;
            }

            var setPersisted = Marshal.GetDelegateForFunctionPointer<SetPersistedDefaultAudioEndpointDelegate>(
                VtableSlot(factory, SlotSetPersistedDefaultAudioEndpoint));
            foreach (var role in new[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications })
            {
                hr = setPersisted(factory, processId, EDataFlowRender, (int)role, deviceHString);
                if (hr != 0)
                {
                    errorMessage = $"アプリ別出力先の設定に失敗しました (PID {processId}, HRESULT: 0x{hr:X8})。";
                    _logger.Warn(errorMessage);
                    return false;
                }
            }

            _logger.Info(
                $"Set app default endpoint: pid={processId} endpoint='{endpointId ?? "(default)"}'.");
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"アプリ別出力先の設定エラー: {ex.Message}";
            _logger.Error($"SetPersistedDefaultAudioEndpoint failed for pid {processId}.", ex);
            return false;
        }
        finally
        {
            if (deviceHString != IntPtr.Zero)
                WindowsDeleteString(deviceHString);
            if (factory != IntPtr.Zero)
                Marshal.Release(factory);
        }
    }

    public bool TryGetAppDefaultEndpoint(uint processId, out string? endpointId, out string? errorMessage)
    {
        endpointId = null;
        errorMessage = null;
        if (processId == 0)
        {
            errorMessage = "プロセスIDが無いためアプリ別出力先を取得できません。";
            return false;
        }
        if (!TryCreateAudioPolicyFactory(out var factory, out errorMessage))
            return false;

        var deviceHString = IntPtr.Zero;
        try
        {
            var getPersisted = Marshal.GetDelegateForFunctionPointer<GetPersistedDefaultAudioEndpointDelegate>(
                VtableSlot(factory, SlotGetPersistedDefaultAudioEndpoint));
            var hr = getPersisted(factory, processId, EDataFlowRender,
                (int)ERole.eConsole, out deviceHString);
            if (hr != 0)
            {
                errorMessage = $"アプリ別出力先の取得に失敗しました (PID {processId}, HRESULT: 0x{hr:X8})。";
                _logger.Warn(errorMessage);
                return false;
            }

            if (deviceHString != IntPtr.Zero)
            {
                var buffer = WindowsGetStringRawBuffer(deviceHString, out var length);
                var raw = buffer == IntPtr.Zero || length == 0
                    ? string.Empty
                    : Marshal.PtrToStringUni(buffer, (int)length) ?? string.Empty;
                endpointId = FromPolicyEndpointId(raw);
            }
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"アプリ別出力先の取得エラー: {ex.Message}";
            _logger.Error($"GetPersistedDefaultAudioEndpoint failed for pid {processId}.", ex);
            return false;
        }
        finally
        {
            if (deviceHString != IntPtr.Zero)
                WindowsDeleteString(deviceHString);
            if (factory != IntPtr.Zero)
                Marshal.Release(factory);
        }
    }

    private enum ERole
    {
        eConsole = 0,
        eMultimedia = 1,
        eCommunications = 2
    }

    // Private COM vtable layout for Windows 10/11 IPolicyConfig.
    // Only SetDefaultEndpoint is ever invoked by SoundRoute.
    // Remaining slots are required strictly to preserve vtable offsets and are never called.
    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, bool bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, bool bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ERole role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, bool bVisible);
    }
}
