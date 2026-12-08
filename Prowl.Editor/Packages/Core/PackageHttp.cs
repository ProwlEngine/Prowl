// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Net;
using System.Net.Http;
using System.Threading;

namespace Prowl.Editor.Packages;

internal static class PackageHttp
{
    // A bigger archive is refused rather than left to fill the disk.
    public const long MaxDownloadBytes = 1L * 1024 * 1024 * 1024;
    public static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    // GitHub refuses API calls without a user agent. Each request sets its own time limit, so the client's is off.
    public static HttpClient Create(HttpMessageHandler? handler = null)
    {
        var http = handler == null ? new HttpClient(CreateHandler()) : new HttpClient(handler, disposeHandler: false);
        http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Prowl-Editor-PackageManager/1.0");
        return http;
    }

    public static CancellationTokenSource Timeout(TimeSpan after, CancellationToken cancel)
    {
        CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        source.CancelAfter(after);
        return source;
    }

    public static PackageException NoAnswer(string who) => new($"{who} did not answer in time. Check the connection and try again.");
}
