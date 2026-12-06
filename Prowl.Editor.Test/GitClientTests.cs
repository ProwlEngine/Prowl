// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Net;
using System.Net.Sockets;
using System.Text;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

public sealed class GitClientTests
{
    [Fact]
    public async Task AGitHubTokenIsSentByGitToGitHubsAddress()
    {
        if (!LocalGitRepository.GitIsInstalled()) return;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<string> request = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            NetworkStream stream = client.GetStream();
            var head = new StringBuilder();
            byte[] buffer = new byte[4096];
            while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                int read = await stream.ReadAsync(buffer);
                if (read == 0) break;
                head.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            return head.ToString();
        });

        var git = new GitClient { GitHubBase = $"http://127.0.0.1:{port}/", GitHubToken = "secret-token" };
        await Assert.ThrowsAnyAsync<PackageException>(() => git.ResolveCommitAsync(git.GitHubUrl("acme", "tool"), null, CancellationToken.None, interactive: false));

        string sent = await request.WaitAsync(TimeSpan.FromSeconds(30));
        string expected = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:secret-token"));
        Assert.Contains($"authorization: basic {expected}", sent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SettingsForGitGoAfterAnyTheEnvironmentHas()
    {
        var environment = new Dictionary<string, string?> { ["GIT_CONFIG_COUNT"] = "1", ["GIT_CONFIG_KEY_0"] = "core.longpaths", ["GIT_CONFIG_VALUE_0"] = "true" };
        GitClient.AddConfig(environment, "http.https://github.com/.extraheader", "AUTHORIZATION: basic abc");

        Assert.Equal("2", environment["GIT_CONFIG_COUNT"]);
        Assert.Equal("core.longpaths", environment["GIT_CONFIG_KEY_0"]);
        Assert.Equal("http.https://github.com/.extraheader", environment["GIT_CONFIG_KEY_1"]);
        Assert.Equal("AUTHORIZATION: basic abc", environment["GIT_CONFIG_VALUE_1"]);
    }

    [Fact]
    public async Task WithoutGitInstalledTheMessageSaysToInstallIt()
    {
        var client = new GitClient("prowl-no-such-git-program");
        PackageException ex = await Assert.ThrowsAsync<PackageException>(() => client.ResolveCommitAsync("https://gitlab.com/acme/tool.git", null, CancellationToken.None));
        Assert.Contains("git-scm.com", ex.Message);
        Assert.False(await client.IsAvailableAsync());
    }
}
