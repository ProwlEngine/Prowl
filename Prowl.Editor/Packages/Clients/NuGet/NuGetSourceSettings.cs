// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Runtime;

namespace Prowl.Editor.Packages;

/// <summary>An extra feed, public or needing a sign-in. The secret is read from an environment variable, never saved with the preferences.</summary>
public sealed class NuGetFeedSettings
{
    [Tooltip("The feed's service index, a v3 address ending in index.json.")]
    public string Url = "";

    [Tooltip("The sign-in name, when the feed needs one. Many feeds accept any name when the password is a token.")]
    public string Username = "";

    [Tooltip("The name of the environment variable that holds the password or token. Leave empty for a feed that needs no sign-in.")]
    public string PasswordVariable = "";

    [Tooltip("Ask this feed after the main feed instead of before it. The first feed with a package supplies it.")]
    public bool AfterMainFeed;
}

/// <summary>Options of the NuGet source.</summary>
[PackageSource("NuGet", Order = 30)]
public sealed class NuGetSourceSettings : PackageSourceSettings
{
    [Tooltip("The main feed's service index, a v3 address ending in index.json. nuget.org by default.")]
    public string Feed = NuGetClient.NuGetOrgIndex;

    [Tooltip("More feeds, public or with a sign-in. Each is asked before or after the main feed, in this order, and the first one with a package supplies it.")]
    public List<NuGetFeedSettings> ExtraFeeds = [];

    public override IPackageSource CreateSource() => new NuGetSource();

    public override void Apply(IPackageSource source)
    {
        if (source is not NuGetSource nuget) return;
        var before = new List<NuGetClient>();
        var after = new List<NuGetClient>();
        foreach (NuGetFeedSettings? feed in ExtraFeeds ?? [])
        {
            if (feed == null || !IsFeedAddress(feed.Url, out Uri? uri)) continue;
            string? password = string.IsNullOrWhiteSpace(feed.PasswordVariable) ? null : Environment.GetEnvironmentVariable(feed.PasswordVariable.Trim());
            string? problem = !string.IsNullOrWhiteSpace(feed.PasswordVariable) && string.IsNullOrEmpty(password)
                ? $"The feed {uri.Host} signs in with the environment variable {feed.PasswordVariable.Trim()}, which is not set. Set it and restart the editor."
                : null;
            (feed.AfterMainFeed ? after : before).Add(new NuGetClient(uri.ToString(), null, feed.Username?.Trim(), password, problem));
        }
        List<NuGetClient> clients = before;
        if (IsFeedAddress(Feed, out Uri? mainFeed)) clients.Add(new NuGetClient(mainFeed.ToString()));
        clients.AddRange(after);
        nuget.UseFeeds(clients);
    }

    private static bool IsFeedAddress(string? text, out Uri uri)
    {
        uri = null!;
        return Uri.TryCreate(text?.Trim(), UriKind.Absolute, out Uri? parsed) && parsed.Scheme is "https" or "http" && (uri = parsed) != null;
    }
}
