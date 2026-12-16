using System;
using System.Runtime.CompilerServices;

namespace ChameLab.Services;

/// <summary>
/// Named runtime limits that currently map to the browser WASM target, so call sites say
/// why they take a fallback path rather than naming the OS.
/// </summary>
public static class PlatformLimits
{
    /// <summary>WASM runs on one thread: parallel work uses a single worker.</summary>
    public static bool SingleThreaded
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => OperatingSystem.IsBrowser();
    }

    /// <summary>The UI thread cannot block on storage or I/O: take the async path.</summary>
    public static bool UiThreadMustNotBlock
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => OperatingSystem.IsBrowser();
    }

    /// <summary>No raw UDP or TCP sockets: no LAN discovery or direct LAN sync.</summary>
    public static bool NoSockets
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => OperatingSystem.IsBrowser();
    }
}
