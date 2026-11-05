// SPDX-License-Identifier: MIT
// Copyright (c) 2026 skulitom
// Adapted from Anode, commit 0bae98b0d7d9ef2be26474e0c2b8b878ef123578.
// See third-party/Anode-MIT.txt.

using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;

namespace BackDesk.Interop;

/// <summary>
/// The COM interfaces of the Remote Desktop ActiveX control that Anode needs.
/// <c>IMsRdpExtendedSettings</c> carries the
/// "ConnectToChildSession" property that turns an ordinary loopback connection into a
/// child session, and <c>IMsTscAxEvents</c> is the control's event dispinterface.
///
/// They are declared by hand rather than through an interop assembly so the build has
/// no dependency on tlbimp or on a Visual Studio install.
/// </summary>
[ComImport]
[Guid("302D8188-0052-4807-806A-362B628F9AC5")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMsRdpExtendedSettings
{
    // This is an IUnknown vtable, with put before get and a VARIANT* input.
    // Declaring IDispatch instead can silently write the control's Server property.
    void SetProperty([MarshalAs(UnmanagedType.BStr)] string propertyName,
        [In, MarshalAs(UnmanagedType.Struct)] ref object value);

    [return: MarshalAs(UnmanagedType.Struct)]
    object GetProperty([MarshalAs(UnmanagedType.BStr)] string propertyName);
}

/// <summary>Only the credential-prompt properties of the immutable NS5 vtable.</summary>
[ComImport]
[Guid("4F6996D5-D7B1-412C-B0FF-063718566907")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMsRdpCredentialPrompt
{
    // Slot counts exclude IUnknown and match the installed mstscax type library.
    void _VtblGap1_16();
    void SetPromptForCredentials([MarshalAs(UnmanagedType.VariantBool)] bool enabled);
    [return: MarshalAs(UnmanagedType.VariantBool)] bool GetPromptForCredentials();
    void _VtblGap2_24();
    void SetAllowCredentialSaving([MarshalAs(UnmanagedType.VariantBool)] bool enabled);
    [return: MarshalAs(UnmanagedType.VariantBool)] bool GetAllowCredentialSaving();
    void SetPromptForCredsOnClient([MarshalAs(UnmanagedType.VariantBool)] bool enabled);
    [return: MarshalAs(UnmanagedType.VariantBool)] bool GetPromptForCredsOnClient();
    void _VtblGap3_14();
    void SetAllowPromptingForCredentials([MarshalAs(UnmanagedType.VariantBool)] bool enabled);
    [return: MarshalAs(UnmanagedType.VariantBool)] bool GetAllowPromptingForCredentials();
}

// Installed mstscax type-library contract: password setter at slot 3,
// ResetPassword at slot 12. The BSTR remains owned by the caller.
[ComImport]
[Guid("C1E6743A-41C1-4A74-832A-0DD06C1C7A0E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMsTscPassword
{
    void SetClearTextPassword(nint password);
    void _VtblGap1_8();
    void ResetPassword();
}

/// <summary>Event dispinterface of the Remote Desktop ActiveX control.</summary>
[ComImport]
[Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
internal interface IMsTscAxEvents
{
    [DispId(1)] void OnConnecting();
    [DispId(2)] void OnConnected();
    [DispId(3)] void OnLoginComplete();
    [DispId(4)] void OnDisconnected(int discReason);
    [DispId(5)] void OnEnterFullScreenMode();
    [DispId(6)] void OnLeaveFullScreenMode();
    [DispId(7)] void OnChannelReceivedData(string channelName, string data);
    [DispId(8)] void OnRequestGoFullScreen();
    [DispId(9)] void OnRequestLeaveFullScreen();
    [DispId(10)] void OnFatalError(int errorCode);
    [DispId(11)] void OnWarning(int warningCode);
    [DispId(12)] void OnRemoteDesktopSizeChange(int width, int height);
    [DispId(13)] void OnIdleTimeoutNotification();
    [DispId(14)] void OnRequestContainerMinimize();
    [DispId(15)] [return: MarshalAs(UnmanagedType.VariantBool)] bool OnConfirmClose();
    [DispId(16)] [return: MarshalAs(UnmanagedType.VariantBool)] bool OnReceivedTSPublicKey(string publicKey);
    [DispId(17)] int OnAutoReconnecting(int disconnectReason, int attemptCount);
    [DispId(18)] void OnAuthenticationWarningDisplayed();
    [DispId(19)] void OnAuthenticationWarningDismissed();
    [DispId(20)] void OnRemoteProgramResult(string remoteProgramName, int result, bool displayErrorDialog);
    [DispId(21)] void OnRemoteProgramDisplayed(bool displayed, uint exeStyle);
    [DispId(22)] void OnLogonError(int errorCode);
    [DispId(23)] void OnFocusReleased(int direction);
    [DispId(24)] void OnUserNameAcquired(string userName);
    [DispId(26)] void OnMouseInputModeChanged(bool absoluteMouseMode);
    [DispId(28)] void OnServiceMessageReceived(string serviceMessage);
    [DispId(29)] void OnRemoteWindowDisplayed(bool displayed, IntPtr hwnd, int windowState);
    [DispId(30)] void OnConnectionBarPullDown();
    [DispId(32)] void OnNetworkStatusChanged(uint quality, int bandwidth, int rtt);
    [DispId(33)] void OnAutoReconnected();
    [DispId(34)] void OnAutoReconnecting2(int disconnectReason, bool networkAvailable, int attemptCount, int maxAttempts);
    [DispId(35)] void OnDevicesButtonPressed();
}

/// <summary>Late-bound helpers for the parts of the control that have no hand-written interface.</summary>
internal static class Dispatch
{
    public static object? Get(object target, string name) =>
        Invoke(target, name, BindingFlags.GetProperty, null);

    public static void Set(object target, string name, object? value) =>
        Invoke(target, name, BindingFlags.SetProperty, new[] { value });

    public static object? Call(object target, string name, params object?[] arguments) =>
        Invoke(target, name, BindingFlags.InvokeMethod, arguments);

    private static object? Invoke(object target, string name, BindingFlags flags, object?[]? arguments)
    {
        try { return target.GetType().InvokeMember(name, flags, null, target, arguments); }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    /// <summary>
    /// Sets a property, swallowing the failure. Used for the settings that are nice to
    /// have but differ between Windows builds; a missing one must not stop the seat.
    /// </summary>
    public static bool TrySet(object target, string name, object? value)
    {
        try { Set(target, name, value); return true; }
        catch { return false; }
    }
}

