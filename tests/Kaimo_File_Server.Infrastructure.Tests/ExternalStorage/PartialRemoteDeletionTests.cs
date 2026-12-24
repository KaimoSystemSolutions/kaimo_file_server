using System.Net;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Protocols;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Smb;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Ssh;
using Kaimo_File_Server.Infrastructure.ExternalStorage.WebDav;
using Moq;
using Renci.SshNet;
using Renci.SshNet.Sftp;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage;

/// <summary>
/// Remote folders are deleted item by item. When that stops half way, the failure says so, because
/// the audit log must not keep quiet about the items that are gone.
/// </summary>
public sealed class PartialRemoteDeletionTests
{
    private static ISftpFile Item(string path, bool isDirectory = false) => Mock.Of<ISftpFile>(f =>
        f.Name == path.Substring(path.LastIndexOf('/') + 1) && f.FullName == path && f.IsDirectory == isDirectory);

    private static async IAsyncEnumerable<ISftpFile> Listing(params ISftpFile[] items)
    {
        await Task.CompletedTask;
        foreach (var item in items)
            yield return item;
    }

    [Theory]
    [InlineData("/data/dir/a.txt", false)]
    [InlineData("/data/dir/b.txt", true)]
    public async Task Sftp_MarksTheFailure_OnlyAfterAnItemIsGone(string undeletable, bool expected)
    {
        var client = new Mock<ISftpClient>();
        client.Setup(c => c.GetAsync("/data/dir", It.IsAny<CancellationToken>())).ReturnsAsync(Item("/data/dir", isDirectory: true));
        client.Setup(c => c.ListDirectoryAsync("/data/dir", It.IsAny<CancellationToken>()))
            .Returns(() => Listing(Item("/data/dir/a.txt"), Item("/data/dir/b.txt")));
        client.Setup(c => c.DeleteFileAsync(undeletable, It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("denied"));

        var failure = await Assert.ThrowsAsync<IOException>(() => new SftpRemoteFileStore(client.Object, "/data").DeleteAsync("dir", recursive: true));

        Assert.Equal(expected, PartialChange.IsMarked(failure));
    }

    // A multistatus is a success to HttpClient, but the way a server names the members it could not delete.
    [Theory]
    [InlineData("HTTP/1.1 423 Locked", true)]
    [InlineData("HTTP/1.1 204 No Content", false)]
    public async Task WebDav_FailsAsPartial_WhenTheServerKeptAMember(string memberStatus, bool isFailure)
    {
        var body = $"""<d:multistatus xmlns:d="DAV:"><d:response><d:href>/dav/dir/a.txt</d:href><d:status>{memberStatus}</d:status></d:response></d:multistatus>""";
        var store = new WebDavRemoteFileStore(new HttpClient(new MultiStatusHandler(body)), "https://nas.example/dav");

        var failure = await Record.ExceptionAsync(() => store.DeleteAsync("dir", recursive: true));

        Assert.Equal(isFailure, failure is IOException && PartialChange.IsMarked(failure));
        Assert.Equal(isFailure, failure is not null);
    }

    private sealed class MultiStatusHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = new StringContent(body) });
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public async Task Smb_MarksTheFailure_OnlyWhenFewerItemsAreLeft(int filesLeft, bool expected)
    {
        var files = 2;
        Task<ProtocolCommandResult> Run(IReadOnlyList<string> arguments)
        {
            if (arguments[^1].StartsWith("deltree", StringComparison.Ordinal))
            {
                files = filesLeft;
                throw new IOException("NT_STATUS_SHARING_VIOLATION");
            }
            var entries = Enumerable.Range(0, files).Select(i => $"  {$"f{i}.txt",-36}{"A",-2}{1,9}  Sat Nov  7 10:00:00 2026");
            return Task.FromResult(new ProtocolCommandResult(0, string.Join("\n", entries)
                + "\n\t\t61255652 blocks of size 1024. 23711420 blocks available\nCurrent directory is \\\\files.example.test\\Team\\\n"));
        }
        var runner = new Mock<IProtocolCommandRunner>();
        runner.Setup(r => r.RunAsync("smbclient", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Returns((string _, IReadOnlyList<string> arguments, CancellationToken _, bool _) => Run(arguments));
        runner.Setup(r => r.RunUntilOutputLimitAsync("smbclient", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>(), It.IsAny<int?>()))
            .Returns((string _, IReadOnlyList<string> arguments, CancellationToken _, int? _) => Run(arguments));
        var store = new SmbCommandRemoteFileStore(new SmbConnectionSettings("files.example.test"), new SmbCredentials("user", "secret", null), runner.Object);

        var failure = await Assert.ThrowsAsync<IOException>(() => store.DeleteAsync("/Team/dir", recursive: true));

        Assert.Equal(expected, PartialChange.IsMarked(failure));
    }
}
