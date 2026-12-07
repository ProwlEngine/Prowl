// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Net;
using System.Net.Http;
using System.Threading;

namespace Prowl.Editor.Packages;

internal static class PackageHttp
{
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    /// <summary>
    /// The client for plain downloads (zip files, icons). GitHub refuses API calls without a user agent, so one is set;
    /// it names the tool, not the user. Each request sets its own time limit, so the client's is off.
    /// </summary>
    public static HttpClient Create(HttpMessageHandler? handler = null)
    {
        var http = handler == null ? new HttpClient(CreateHandler()) : new HttpClient(handler, disposeHandler: false);
        http.Timeout = Timeout.InfiniteTimeSpan;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Prowl-Editor-PackageManager/1.0");
        return http;
    }
}
