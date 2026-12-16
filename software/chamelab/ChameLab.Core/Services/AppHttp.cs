using System;
using System.Net.Http;

namespace ChameLab.Services;

/// <summary>Creates configured <see cref="HttpClient"/> instances for app web requests.</summary>
public static class AppHttp
{
    /// <summary>
    /// Creates an <see cref="HttpClient"/> with the given <paramref name="timeout"/> and the app's
    /// <c>User-Agent</c> header outside the browser.
    /// </summary>
    public static HttpClient Create(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        // A browser sends its own; setting User-Agent triggers a CORS preflight in Safari
        // that hosts like GitHub reject, causing requests to fail with "Load failed".
        if (!OperatingSystem.IsBrowser())
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ChameLab");
        return http;
    }
}
