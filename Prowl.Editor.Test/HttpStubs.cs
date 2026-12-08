// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Net;
using System.Text;

namespace Prowl.Editor.Test;

/// <summary>Answers each request with what the callback returns, 404 for null, and records every url asked.</summary>
internal sealed class HttpStub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>> answer) : HttpMessageHandler
{
    public List<string> Asked { get; } = [];

    public HttpStub(Func<HttpRequestMessage, HttpResponseMessage?> answer) : this((r, _) => Task.FromResult(answer(r))) { }

    public static HttpStub ByUrl(Func<string, HttpResponseMessage?> answer) => new(r => answer(r.RequestUri!.ToString()));

    public static HttpStub Always(Func<HttpResponseMessage> answer) => new(_ => answer());

    public static HttpStub Stalled() => new(async (_, cancel) => { await Task.Delay(Timeout.Infinite, cancel); return null; });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        lock (Asked) Asked.Add(request.RequestUri!.ToString());
        return await answer(request, cancel) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Bytes(byte[] body) => new() { Content = new ByteArrayContent(body) };

    /// <summary>GitHub's answer once the rate limit of <paramref name="resource"/> is used up.</summary>
    public static HttpResponseMessage RateLimited(string? resource = null)
    {
        HttpResponseMessage response = Json("""{"message":"API rate limit exceeded"}""", HttpStatusCode.Forbidden);
        response.Headers.Add("X-RateLimit-Remaining", "0");
        response.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (resource != null) response.Headers.Add("X-RateLimit-Resource", resource);
        return response;
    }
}
