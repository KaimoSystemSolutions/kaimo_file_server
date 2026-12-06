using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Infrastructure.ExternalStorage;
using Kaimo_File_Server.Web.Components.ViewModels;
using Moq;
using Xunit;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Cloud;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Protocols;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Smb;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Ssh;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage;

public sealed class ProtocolStorageProviderTests : IDisposable
{
    private readonly string _temporaryRoot = Path.Combine(
        Path.GetTempPath(), $"kaimo-protocol-tests-{Guid.NewGuid():N}");

    public ProtocolStorageProviderTests() => Directory.CreateDirectory(_temporaryRoot);

    [Fact]
    public async Task LegacyCloudRevoke_NeverAuthorizedConnection_DropsCachedClientWithoutCredentials()
    {
        // A pending OneDrive/Dropbox connection has no credential payload; deleting it
        // used to fail in RevokeAsync ("not ready for this provider") after the record was gone.
        var connection = new StorageConnection
        {
            ProviderId = "onedrive",
            AuthorizationMode = StorageAuthorizationMode.DeviceCode,
            State = StorageConnectionState.PendingAuthorization
        };
        var factory = new Mock<Kaimo_File_Server.Infrastructure.ExternalStorage.Cloud.ICloudProviderFactory>();
        var provider = new LegacyCloudStorageConnectionProvider(
            "onedrive", "Microsoft OneDrive", StorageProviderCapabilities.None,
            new HashSet<StorageAuthorizationMode> { StorageAuthorizationMode.DeviceCode },
            Mock.Of<ICredentialVault>(MockBehavior.Strict), Mock.Of<Core.Repositories.ExternalStorage.IStorageConnectionRepository>(),
            factory.Object);

        await provider.RevokeAsync(connection);

        factory.Verify(x => x.DisposeConnectionAsync(Guid.Empty, It.Is<SyncedFolder>(folder =>
            folder.Data["connectionId"] == connection.Id.ToString("D"))), Times.Once);
    }

    [Fact]
    public void RsyncItemize_MapsOnlyReceivedRegularFilesToAbsolutePaths()
    {
        string root = _temporaryRoot;
        string Expected(string relative) =>
            Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

        // ">f" = a regular file received into the local tree; path starts at column 12.
        Assert.Equal(
            Expected("docs/new file.txt"),
            RsyncProcessRunner.ReceivedFileAbsolutePath(root, ">f+++++++++ docs/new file.txt"));
        Assert.Equal(
            Expected("report.pdf"),
            RsyncProcessRunner.ReceivedFileAbsolutePath(root, ">f.st...... report.pdf"));
        // rsync escapes non-ASCII bytes in the container's C locale.
        Assert.Equal(
            Expected("docs/Übersicht.txt"),
            RsyncProcessRunner.ReceivedFileAbsolutePath(root, @">f+++++++++ docs/\#303\#234bersicht.txt"));
        Assert.Null(RsyncProcessRunner.ReceivedFileAbsolutePath(root, @">f+++++++++ \#056\#056/escape.txt"));
        // A name that is not UTF-8 (Latin-1 "Büro") cannot be rebuilt exactly; no wrong path is guessed.
        Assert.Null(RsyncProcessRunner.ReceivedFileAbsolutePath(root, @">f+++++++++ B\#374ro.txt"));

        // Not local content additions → skipped.
        Assert.Null(RsyncProcessRunner.ReceivedFileAbsolutePath(root, "cd+++++++++ docs/"));
        Assert.Null(RsyncProcessRunner.ReceivedFileAbsolutePath(root, ".d..t...... docs/"));
        Assert.Null(RsyncProcessRunner.ReceivedFileAbsolutePath(root, "*deleting   gone.txt"));
        Assert.Null(RsyncProcessRunner.ReceivedFileAbsolutePath(root, "<f+++++++++ pushed.txt"));

        // A traversal in the reported path never resolves outside the transfer root.
        Assert.Null(RsyncProcessRunner.ReceivedFileAbsolutePath(root, ">f+++++++++ ../escape.txt"));
    }

    [Fact]
    public void Catalog_RejectsDuplicateProviderIdsIgnoringCase()
    {
        var first = new Mock<IStorageConnectionProvider>();
        first.SetupGet(provider => provider.Id).Returns("SMB");
        var second = new Mock<IStorageConnectionProvider>();
        second.SetupGet(provider => provider.Id).Returns("smb");

        Assert.Throws<ArgumentException>(() =>
            new StorageConnectionProviderCatalog([first.Object, second.Object]));
    }

    [Fact]
    public async Task DirectoryTargetResolver_ResolvesPathWithoutRequiringStableItemId()
    {
        var files = new Mock<IRemoteFileStore>();
        files.Setup(candidate => candidate.ListAsync("/Team/Documents", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        files.Setup(candidate => candidate.ListAsync("/Team", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteStorageItem("Documents", "/Team/Documents", true, null, null)]);
        var session = new Mock<IStorageSession>();
        session.SetupGet(candidate => candidate.RemoteFiles).Returns(files.Object);
        var provider = new Mock<IStorageConnectionProvider>();
        provider.SetupGet(candidate => candidate.Id).Returns("smb");
        provider.SetupGet(candidate => candidate.Capabilities)
            .Returns(StorageProviderCapabilities.Browse | StorageProviderCapabilities.Sync);
        provider.Setup(candidate => candidate.OpenSessionAsync(
                It.IsAny<StorageConnection>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(session.Object);
        var resolver = new StorageDirectoryTargetResolver(
            new StorageConnectionProviderCatalog([provider.Object]));

        var target = await resolver.ResolveDirectoryAsync(
            new StorageConnection { ProviderId = "smb" }, "//Team//Documents/");

        Assert.Equal("/Team/Documents", target.Path);
        Assert.Null(target.StableId);
        session.Verify(candidate => candidate.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task DirectoryTargetResolver_RejectsTraversalBeforeOpeningProviderSession()
    {
        var provider = new Mock<IStorageConnectionProvider>();
        provider.SetupGet(candidate => candidate.Id).Returns("mock-storage");
        provider.SetupGet(candidate => candidate.Capabilities).Returns(StorageProviderCapabilities.Browse);
        var resolver = new StorageDirectoryTargetResolver(
            new StorageConnectionProviderCatalog([provider.Object]));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resolver.ResolveDirectoryAsync(
            new StorageConnection { ProviderId = "mock-storage" }, "/exports/../private"));

        provider.Verify(candidate => candidate.OpenSessionAsync(
            It.IsAny<StorageConnection>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SmbProvider_ListsSharesThroughDirectAuthenticatedConnection()
    {
        IReadOnlyList<string>? invokedArguments = null;
        string? authenticationFile = null;
        var runner = new Mock<IProtocolCommandRunner>();
        runner.Setup(candidate => candidate.RunAsync(
                "smbclient", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>(), true))
            .Callback((string _, IReadOnlyList<string> arguments, CancellationToken _, bool _) =>
            {
                invokedArguments = arguments.ToArray();
                authenticationFile = arguments[arguments.ToList().IndexOf("-A") + 1];
                Assert.Contains("username = alice", File.ReadAllText(authenticationFile));
            })
            .ReturnsAsync(new ProtocolCommandResult(0, "Disk|Team|Shared files\nDisk|IPC$|IPC\n"));
        var provider = new SmbStorageConnectionProvider(CredentialVault(), runner.Object);
        var connection = Connection(
            "smb", StorageAuthorizationMode.UsernamePassword,
            new SmbConnectionSettings("files.example.test"));
        connection.EncryptedCredentialPayload = "protected";

        await using var session = await provider.OpenSessionAsync(connection);
        var shares = await session.RemoteFiles!.ListAsync("/");

        Assert.True(session.Capabilities.HasFlag(StorageProviderCapabilities.DirectFileAccess));
        Assert.False(session.Capabilities.HasFlag(StorageProviderCapabilities.RequiresHostMount));
        Assert.Collection(shares, share =>
        {
            Assert.Equal("Team", share.Name);
            Assert.Equal("/Team", share.Path);
        });
        Assert.DoesNotContain(invokedArguments!, argument => argument.Contains("secret", StringComparison.Ordinal));
        Assert.False(File.Exists(authenticationFile));
    }

    [Fact]
    public async Task SmbProvider_ParsesClassicDirectoryListingsAndBrowsesNestedDirectories()
    {
        var commands = new List<string>();
        var runner = new Mock<IProtocolCommandRunner>();
        // Directory listings run through the stop-at-output-limit entry point.
        runner.Setup(candidate => candidate.RunUntilOutputLimitAsync(
                "smbclient", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>(), It.IsAny<int?>()))
            .Callback((string _, IReadOnlyList<string> arguments, CancellationToken _, int? _) =>
                commands.Add(Command(arguments)))
            .ReturnsAsync((string _, IReadOnlyList<string> arguments, CancellationToken _, int? _) =>
            {
                string command = Command(arguments);
                string output = command == "ls"
                    ? "  .                                   D        0  Wed Aug 19 10:00:00 2026\n"
                      + "  ..                                  D        0  Wed Aug 19 10:00:00 2026\n"
                      + "  Project files                       D        0  Wed Aug 19 10:00:00 2026\n"
                      + "  quarterly report.pdf                A     4711  Wed Aug 19 10:01:00 2026\n"
                      + "                123456 blocks of size 4096. 65432 blocks available\n"
                    : "  Nested folder                       D        0  Wed Aug 19 10:02:00 2026\n";
                return new ProtocolCommandResult(0, output);
            });
        var provider = SmbProvider(runner.Object);

        await using var session = await provider.OpenSessionAsync(SmbConnection());
        var root = await session.RemoteFiles!.ListAsync("/Team");
        var nested = await session.RemoteFiles.ListAsync("/Team/Project files");

        Assert.Collection(root,
            directory =>
            {
                Assert.Equal("Project files", directory.Name);
                Assert.Equal("/Team/Project files", directory.Path);
                Assert.True(directory.IsDirectory);
            },
            file =>
            {
                Assert.Equal("quarterly report.pdf", file.Name);
                Assert.Equal(4711, file.Size);
                Assert.False(file.IsDirectory);
                Assert.Equal(2026, file.ModifiedAtUtc?.Year);
            });
        Assert.Collection(nested, directory =>
        {
            Assert.Equal("Nested folder", directory.Name);
            Assert.Equal("/Team/Project files/Nested folder", directory.Path);
        });
        Assert.Equal(["ls", "cd \"Project files\"; ls"], commands);
    }

    [Theory]
    [InlineData("AP 1 HT 2018 zweiter fall.PNG", 21938)]
    [InlineData("Ap 1 HT 2018 zweiter fall lösung.PNG", 35952)]
    [InlineData("AP 1 HT 2019 Lösung dritter fall.PNG", 29168)]
    [InlineData("Report A 2024 final", 12)]
    [InlineData("Notes DS 7 draft.txt", 0)]
    public async Task SmbProvider_ClassicListingKeepsNamesThatContainAttributeAndSizeLikeTokens(
        string name, long size)
    {
        var runner = RunnerReturning($"  {name,-30}      A {size,8}  Sun Mar  7 16:14:00 2021\n");
        await using var session = await SmbProvider(runner.Object).OpenSessionAsync(SmbConnection());

        var items = await session.RemoteFiles!.ListAsync("/Team");

        Assert.Collection(items, item =>
        {
            Assert.Equal(name, item.Name);
            Assert.Equal(size, item.Size);
            Assert.False(item.IsDirectory);
            Assert.Equal(new DateTime(2021, 3, 7), item.ModifiedAtUtc?.ToLocalTime().Date);
        });
    }

    [Theory]
    [InlineData("D|0|Wed Aug 19 10:00:00 2026|Documents")]
    [InlineData("Documents|D|0|Wed Aug 19 10:00:00 2026")]
    public async Task SmbProvider_AcceptsKnownPipeDirectoryFormats(string output)
    {
        var runner = RunnerReturning(output);
        await using var session = await SmbProvider(runner.Object).OpenSessionAsync(SmbConnection());

        var items = await session.RemoteFiles!.ListAsync("/Team");

        Assert.Collection(items, item =>
        {
            Assert.Equal("Documents", item.Name);
            Assert.True(item.IsDirectory);
        });
    }

    [Fact]
    public async Task SmbProvider_ExecutesCreateMoveAndDeleteOperationsWithShareRelativePaths()
    {
        var calls = new List<(string Command, bool ThrowOnFailure)>();
        var runner = new Mock<IProtocolCommandRunner>();
        runner.Setup(candidate => candidate.RunAsync(
                "smbclient", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .Callback((string _, IReadOnlyList<string> arguments, CancellationToken _, bool throwOnFailure) =>
                calls.Add((Command(arguments), throwOnFailure)))
            .ReturnsAsync((string _, IReadOnlyList<string> arguments, CancellationToken _, bool _) =>
                new ProtocolCommandResult(Command(arguments).StartsWith("del ", StringComparison.Ordinal) ? 1 : 0, ""));
        await using var session = await SmbProvider(runner.Object).OpenSessionAsync(SmbConnection());
        var files = session.RemoteFiles!;

        await files.CreateDirectoryAsync("/Team/Parent/New folder");
        await files.MoveAsync("/Team/Parent/old.txt", "/Team/Archive/new.txt");
        await files.DeleteAsync("/Team/Archive/new.txt", recursive: false);
        await files.DeleteAsync("/Team/Parent/New folder", recursive: true);

        Assert.Equal([
            ("mkdir \"Parent\\New folder\"", true),
            ("rename \"Parent\\old.txt\" \"Archive\\new.txt\"", true),
            ("del \"Archive\\new.txt\"", false),
            ("rmdir \"Archive\\new.txt\"", true),
            ("deltree \"Parent\\New folder\"", true)
        ], calls);
    }

    [Fact]
    public async Task SmbProvider_RoundTripsReadAndWriteStreamsThroughTemporaryFiles()
    {
        string? uploaded = null;
        var runner = new Mock<IProtocolCommandRunner>();
        runner.Setup(candidate => candidate.RunAsync(
                "smbclient", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>(), true))
            .Callback((string _, IReadOnlyList<string> arguments, CancellationToken _, bool _) =>
            {
                string command = Command(arguments);
                string[] quoted = QuotedArguments(command);
                if (command.StartsWith("put ", StringComparison.Ordinal))
                    uploaded = File.ReadAllText(quoted[0]);
                else if (command.StartsWith("get ", StringComparison.Ordinal))
                    File.WriteAllText(quoted[1], "downloaded-content");
            })
            .ReturnsAsync(new ProtocolCommandResult(0, ""));
        await using var session = await SmbProvider(runner.Object).OpenSessionAsync(SmbConnection());
        var files = session.RemoteFiles!;

        await files.WriteAsync("/Team/Folder/upload.txt",
            new MemoryStream(Encoding.UTF8.GetBytes("uploaded-content")), overwrite: true);
        await using var downloaded = await files.OpenReadAsync("/Team/Folder/download.txt");
        using var reader = new StreamReader(downloaded, Encoding.UTF8);

        Assert.Equal("uploaded-content", uploaded);
        Assert.Equal("downloaded-content", await reader.ReadToEndAsync());
    }

    [Fact]
    public void SmbProvider_KeepsLocalPathsNativeAndNormalizesOnlyRemotePaths()
    {
        Assert.Equal("\"/tmp/kaimo upload.tmp\"",
            SmbCommandRemoteFileStore.QuoteLocal("/tmp/kaimo upload.tmp"));
        Assert.Equal("\"Folder\\file.txt\"",
            SmbCommandRemoteFileStore.QuoteRemote("Folder/file.txt"));
    }

    [Theory]
    [InlineData("NT_STATUS_ACCESS_DENIED opening remote file")]
    [InlineData("NT_STATUS_PRIVILEGE_NOT_HELD")]
    [InlineData("Permission denied")]
    public void ProtocolRunner_RecognizesRemotePermissionFailures(string output)
        => Assert.True(ProtocolCommandRunner.IsAccessDeniedOutput(output));

    [Fact]
    public async Task SmbProvider_PropagatesRemotePermissionFailureFromUpload()
    {
        var runner = new Mock<IProtocolCommandRunner>();
        runner.Setup(candidate => candidate.RunAsync(
                "smbclient", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>(), true))
            .ThrowsAsync(new RemoteStorageAccessDeniedException("denied"));
        await using var session = await SmbProvider(runner.Object).OpenSessionAsync(SmbConnection());

        await Assert.ThrowsAsync<RemoteStorageAccessDeniedException>(() =>
            session.RemoteFiles!.WriteAsync(
                "/Team/upload.txt", new MemoryStream([1, 2, 3]), overwrite: true));
    }

    [Fact]
    public void VirtualShare_MapsRemotePermissionFailureToExplicitUserMessage()
    {
        string message = RemoteCloudAccessFileBrowserViewModel.WriteError(
            new RemoteStorageAccessDeniedException("denied"), "fallback");

        Assert.Equal(
            Core.Language.Resources.ResourceManager.GetString("Web_ExternalStorage_RemoteWriteDenied"),
            message);
        Assert.NotEqual(Core.Language.Resources.Web_Error_AccessDenied, message);
    }

    [Fact]
    public async Task SmbProvider_WriteWithoutOverwriteRejectsExistingRemoteFile()
    {
        var runner = RunnerReturning(
            "  existing.txt                         A       12  Wed Aug 19 10:00:00 2026\n");
        await using var session = await SmbProvider(runner.Object).OpenSessionAsync(SmbConnection());

        await Assert.ThrowsAsync<IOException>(() => session.RemoteFiles!.WriteAsync(
            "/Team/Folder/existing.txt", new MemoryStream([1, 2, 3]), overwrite: false));

        runner.Verify(candidate => candidate.RunAsync(
            "smbclient",
            It.Is<IReadOnlyList<string>>(arguments => Command(arguments).StartsWith("put ", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>(), true), Times.Never);
    }

    [Fact]
    public async Task SmbProvider_RequiresStrongTransportSettings()
    {
        var connection = Connection(
            "smb", StorageAuthorizationMode.UsernamePassword,
            new SmbConnectionSettings("files.example.test", RequireEncryption: false));
        connection.EncryptedCredentialPayload = "protected";

        var result = await new SmbStorageConnectionProvider(
            CredentialVault(), Mock.Of<IProtocolCommandRunner>()).TestAsync(connection);

        Assert.Equal(StorageConnectionHealthState.InvalidConfiguration, result.State);
        Assert.Equal("transport_policy_unsafe", result.Code);
    }

    [Fact]
    public async Task RsyncSshProvider_RequiresPinnedKnownHostAndExposesNoBrowseContract()
    {
        string privateKey = WriteFile("id_ed25519", "private-key-placeholder");
        byte[] publicKey = RandomNumberGenerator.GetBytes(32);
        string knownHosts = WriteFile(
            "known_hosts",
            $"backup.example.test ssh-ed25519 {Convert.ToBase64String(publicKey)}");
        string fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(publicKey)).TrimEnd('=');
        var runner = new Mock<IRsyncProcessRunner>();
        runner.Setup(candidate => candidate.TestSshAsync(
                It.IsAny<RsyncSshConnectionSettings>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var provider = new RsyncSshStorageConnectionProvider(runner.Object);
        var connection = Connection(
            "rsync-ssh",
            StorageAuthorizationMode.SshKey,
            new RsyncSshConnectionSettings(
                "backup.example.test", 22, "backup", "/srv/archive", fingerprint,
                privateKey, knownHosts));

        await using var session = await provider.OpenSessionAsync(connection);
        var health = await provider.TestAsync(connection);

        Assert.True(health.IsHealthy);
        Assert.True(session.Capabilities.HasFlag(StorageProviderCapabilities.Sync));
        Assert.True(session.Capabilities.HasFlag(StorageProviderCapabilities.OptimizedSync));
        Assert.False(session.Capabilities.HasFlag(StorageProviderCapabilities.Browse));
        Assert.Null(session.RemoteFiles);
        Assert.NotNull(session.OptimizedSync);
    }

    [Fact]
    public async Task RsyncSshProvider_ReportsPinnedHostMismatchAsIdentityFailure()
    {
        string privateKey = WriteFile("mismatch-key", "private-key-placeholder");
        string knownHosts = WriteFile(
            "mismatch-known-hosts",
            $"backup.example.test ssh-ed25519 {Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))}");
        string differentFingerprint = "SHA256:"
                                      + Convert.ToBase64String(SHA256.HashData(RandomNumberGenerator.GetBytes(32)))
                                          .TrimEnd('=');
        var connection = Connection(
            "rsync-ssh",
            StorageAuthorizationMode.SshKey,
            new RsyncSshConnectionSettings(
                "backup.example.test", 22, "backup", "/srv/archive", differentFingerprint,
                privateKey, knownHosts));

        var result = await new RsyncSshStorageConnectionProvider(Mock.Of<IRsyncProcessRunner>())
            .TestAsync(connection);

        Assert.Equal(StorageConnectionHealthState.IdentityMismatch, result.State);
        Assert.Equal("host_key_mismatch", result.Code);
    }

    [Fact]
    public async Task RsyncSshProvider_MaterializesProtectedKeyOnlyForOperationLifetime()
    {
        byte[] privateKeyBytes = Encoding.UTF8.GetBytes("protected-private-key");
        byte[] publicKey = RandomNumberGenerator.GetBytes(32);
        string knownHosts = WriteFile(
            "managed-known-hosts",
            $"backup.example.test ssh-ed25519 {Convert.ToBase64String(publicKey)}");
        string fingerprint = "SHA256:"
                             + Convert.ToBase64String(SHA256.HashData(publicKey)).TrimEnd('=');
        var connection = Connection(
            "rsync-ssh",
            StorageAuthorizationMode.SshKey,
            new RsyncSshConnectionSettings(
                "backup.example.test", 22, "backup", "/srv/archive", fingerprint,
                null, knownHosts));
        connection.EncryptedCredentialPayload = "protected";
        var vault = new Mock<ICredentialVault>();
        vault.Setup(candidate => candidate.Unprotect<Dictionary<string, string>>(
                "protected", It.IsAny<CredentialContext>()))
            .Returns(new Dictionary<string, string>
            {
                ["privateKeyBase64"] = Convert.ToBase64String(privateKeyBytes)
            });
        string? materializedPath = null;
        var runner = new Mock<IRsyncProcessRunner>();
        runner.Setup(candidate => candidate.TestSshAsync(
                It.IsAny<RsyncSshConnectionSettings>(), It.IsAny<CancellationToken>()))
            .Returns<RsyncSshConnectionSettings, CancellationToken>((settings, _) =>
            {
                materializedPath = settings.PrivateKeySecretReference;
                Assert.NotNull(materializedPath);
                Assert.Equal(privateKeyBytes, File.ReadAllBytes(materializedPath));
                return Task.FromResult(true);
            });
        var provider = new RsyncSshStorageConnectionProvider(runner.Object, vault.Object);

        var health = await provider.TestAsync(connection);

        Assert.True(health.IsHealthy);
        Assert.NotNull(materializedPath);
        Assert.False(File.Exists(materializedPath));
    }

    [Fact]
    public async Task RsyncSshSetup_PersistsAndRevokesOnlyValidatedManagedKnownHost()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string encoded = Convert.ToBase64String(key);
        string fingerprint = "SHA256:"
                             + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');
        var candidate = new RsyncSshHostKeyCandidate(
            "ssh-ed25519",
            fingerprint,
            $"backup.example.test ssh-ed25519 {encoded}");
        var service = new RsyncSshSetupService(_temporaryRoot);

        string path = await service.PersistKnownHostAsync(candidate);

        Assert.True(File.Exists(path));
        Assert.Equal(candidate.KnownHostsLine, (await File.ReadAllTextAsync(path)).Trim());
        await service.DeleteManagedKnownHostAsync(path);
        Assert.False(File.Exists(path));

        var tampered = candidate with { FingerprintSha256 = fingerprint + "x" };
        await Assert.ThrowsAsync<ProtocolConfigurationException>(
            () => service.PersistKnownHostAsync(tampered));
    }

    [Fact]
    public void SftpProvider_ExposesBrowsableReadWriteFileContract()
    {
        var provider = new SftpStorageConnectionProvider(CredentialVault());

        Assert.Equal("sftp", provider.Id);
        Assert.True(provider.Capabilities.HasFlag(StorageProviderCapabilities.Browse));
        Assert.True(provider.Capabilities.HasFlag(StorageProviderCapabilities.Read));
        Assert.True(provider.Capabilities.HasFlag(StorageProviderCapabilities.Write));
        Assert.True(provider.Capabilities.HasFlag(StorageProviderCapabilities.DirectFileAccess));
        Assert.False(provider.Capabilities.HasFlag(StorageProviderCapabilities.OptimizedSync));
        Assert.Equal(
            [StorageAuthorizationMode.UsernamePassword, StorageAuthorizationMode.SshKey],
            provider.AuthorizationModes.Order());
    }

    [Fact]
    public void PinnedSshSettings_AcceptsKeyAndPasswordModeOnly()
    {
        var settings = new RsyncSshConnectionSettings(
            "backup.example.test", 22, "backup", "/srv/archive", SampleFingerprint(),
            PrivateKeySecretReference: null, KnownHostsSecretReference: string.Empty);

        foreach (string providerId in new[] { "sftp", "rsync-ssh" })
        {
            var parsed = PinnedSshSettings.ParseAndValidate(
                Connection(providerId, StorageAuthorizationMode.UsernamePassword, settings), providerId, requireKnownHosts: false);
            Assert.Equal("backup", parsed.Username);
        }

        var exception = Assert.Throws<ProtocolConfigurationException>(() => PinnedSshSettings.ParseAndValidate(
            Connection("rsync-ssh", StorageAuthorizationMode.HostMount, settings), "rsync-ssh", requireKnownHosts: false));
        Assert.Equal("connection_mode_invalid", exception.Code);
    }

    [Fact]
    public async Task SftpProvider_PasswordModeWithoutStoredPasswordIsInvalidConfiguration()
    {
        var connection = Connection(
            "sftp",
            StorageAuthorizationMode.UsernamePassword,
            new RsyncSshConnectionSettings(
                "backup.example.test", 22, "backup", "/srv/archive", SampleFingerprint(),
                PrivateKeySecretReference: null, KnownHostsSecretReference: string.Empty));
        connection.EncryptedCredentialPayload = null;

        var result = await new SftpStorageConnectionProvider(CredentialVault()).TestAsync(connection);

        Assert.Equal(StorageConnectionHealthState.InvalidConfiguration, result.State);
        Assert.Equal("ssh_password_missing", result.Code);
    }

    [Fact]
    public void SftpConnectFailure_AfterSuccessfulSignIn_IsSftpUnavailable()
    {
        // Synology and similar servers accept the login but refuse the sftp subsystem.
        var refused = new Renci.SshNet.Common.SshException("Subsystem 'sftp' could not be executed.");

        Assert.Equal("sftp_unavailable", SftpStorageConnectionProvider.ConnectFailureCode(
            refused, hostKeyReceived: true, hostKeyMatched: true, authenticated: true));
        Assert.Null(SftpStorageConnectionProvider.ConnectFailureCode(
            refused, hostKeyReceived: true, hostKeyMatched: true, authenticated: false));
        Assert.Null(SftpStorageConnectionProvider.ConnectFailureCode(
            new Renci.SshNet.Common.SshAuthenticationException("Permission denied (password)."),
            hostKeyReceived: true, hostKeyMatched: true, authenticated: false));
    }

    [Fact]
    public void SftpConnectFailure_ReportsHostKeyMismatchOnlyWhenAKeyWasReceived()
    {
        Assert.Equal("host_key_mismatch", SftpStorageConnectionProvider.ConnectFailureCode(
            new Renci.SshNet.Common.SshConnectionException("Key exchange negotiation failed."),
            hostKeyReceived: true, hostKeyMatched: false, authenticated: false));
        // An unreachable host fails before any host key arrives: that is not an identity change.
        Assert.Null(SftpStorageConnectionProvider.ConnectFailureCode(
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused),
            hostKeyReceived: false, hostKeyMatched: false, authenticated: false));
    }

    [Fact]
    public void SftpTestFailure_MapsRemoteRootErrorsToExistingCodes()
    {
        Assert.Equal("remote_path_missing", SftpStorageConnectionProvider.TestFailureCode(
            new Renci.SshNet.Common.SftpPathNotFoundException("No such file")));
        Assert.Equal("remote_access_denied", SftpStorageConnectionProvider.TestFailureCode(
            new Renci.SshNet.Common.SftpPermissionDeniedException("Permission denied")));
        Assert.Equal("ssh_authentication_failed", SftpStorageConnectionProvider.TestFailureCode(
            new Renci.SshNet.Common.SshAuthenticationException("Permission denied (password).")));
        Assert.Equal("ssh_connection_failed", SftpStorageConnectionProvider.TestFailureCode(
            new Renci.SshNet.Common.SshOperationTimeoutException("timeout")));
        Assert.Equal("ssh_connection_failed", SftpStorageConnectionProvider.TestFailureCode(new IOException()));
        Assert.Equal("ssh_connection_failed", SftpStorageConnectionProvider.TestFailureCode(
            new System.Net.Sockets.SocketException()));
        Assert.Null(SftpStorageConnectionProvider.TestFailureCode(new InvalidOperationException()));
    }

    [Theory]
    [InlineData("ssh_connection_failed")]
    [InlineData("ssh_authentication_failed")]
    [InlineData("sftp_unavailable")]
    [InlineData("host_key_mismatch")]
    public void SftpErrorCodes_HaveTextInBothLanguages(string code)
    {
        // tryParents: false, so a missing German entry does not silently fall back to English.
        var manager = Kaimo_File_Server.Core.Language.Resources.ResourceManager;
        foreach (var culture in new[] { System.Globalization.CultureInfo.InvariantCulture, new System.Globalization.CultureInfo("de") })
            Assert.False(string.IsNullOrWhiteSpace(manager.GetResourceSet(culture, createIfNotExists: true, tryParents: false)
                ?.GetString($"Web_ExternalStorage_ErrorCode_{code}")));
    }

    [Fact]
    public void DeleteUnreferencedKnownHosts_RemovesOnlyOldOrphans()
    {
        var service = new RsyncSshSetupService(_temporaryRoot);
        string root = Path.Combine(_temporaryRoot, ".external-storage", "rsync-ssh");
        string File(string name, bool old)
        {
            string path = Path.Combine(root, name);
            System.IO.File.WriteAllText(path, "host ssh-ed25519 AAAA\n");
            if (old) System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
            return path;
        }
        string referenced = File("known-hosts-referenced", old: true);
        string orphan = File("known-hosts-orphan", old: true);
        string fresh = File("known-hosts-fresh", old: false);
        string unrelated = File("other-file", old: true);
        string settings = JsonSerializer.Serialize(new { KnownHostsSecretReference = referenced });

        int deleted = service.DeleteUnreferencedKnownHosts([settings, "{}"], TimeSpan.FromHours(1));

        Assert.Equal(1, deleted);
        Assert.False(System.IO.File.Exists(orphan));
        Assert.True(System.IO.File.Exists(referenced));
        Assert.True(System.IO.File.Exists(fresh));
        Assert.True(System.IO.File.Exists(unrelated));
    }

    [Fact]
    public void SftpProvider_ParseValidatesFingerprintWithoutRequiringKnownHostsFile()
    {
        string fingerprint = SampleFingerprint();
        var connection = Connection(
            "sftp",
            StorageAuthorizationMode.SshKey,
            new RsyncSshConnectionSettings(
                "backup.example.test", 22, "backup", "/srv/archive", fingerprint,
                PrivateKeySecretReference: null, KnownHostsSecretReference: string.Empty));

        var settings = PinnedSshSettings.ParseAndValidate(connection, "sftp", requireKnownHosts: false);
        Assert.Equal("/srv/archive", settings.RemoteRoot);

        var tampered = Connection(
            "sftp",
            StorageAuthorizationMode.SshKey,
            new RsyncSshConnectionSettings(
                "backup.example.test", 22, "backup", "/srv/archive", "not-a-fingerprint",
                PrivateKeySecretReference: null, KnownHostsSecretReference: string.Empty));
        var exception = Assert.Throws<ProtocolConfigurationException>(
            () => PinnedSshSettings.ParseAndValidate(tampered, "sftp", requireKnownHosts: false));
        Assert.Equal("host_key_invalid", exception.Code);
    }

    [Fact]
    public async Task SftpProvider_MissingPrivateKeyIsInvalidConfiguration()
    {
        var connection = Connection(
            "sftp",
            StorageAuthorizationMode.SshKey,
            new RsyncSshConnectionSettings(
                "backup.example.test", 22, "backup", "/srv/archive", SampleFingerprint(),
                PrivateKeySecretReference: null, KnownHostsSecretReference: string.Empty));
        // No credential payload and no external key reference: resolution must
        // fail before any network access is attempted.
        connection.EncryptedCredentialPayload = null;

        var result = await new SftpStorageConnectionProvider(CredentialVault()).TestAsync(connection);

        Assert.Equal(StorageConnectionHealthState.InvalidConfiguration, result.State);
        Assert.Equal("private_key_missing", result.Code);
    }

    [Fact]
    public void SftpPaths_RejectTraversalAndResolveBeneathRemoteRoot()
    {
        Assert.Equal("/", SftpPaths.NormalizeStorePath(null));
        Assert.Equal("/foo/bar", SftpPaths.NormalizeStorePath("foo\\bar"));
        Assert.Throws<ProtocolConfigurationException>(() => SftpPaths.NormalizeStorePath("/foo/../etc"));
        Assert.Throws<ProtocolConfigurationException>(() => SftpPaths.NormalizeStorePath("/a\nb"));

        Assert.Equal("/srv/archive", SftpPaths.ToServerPath("/srv/archive/", "/"));
        Assert.Equal("/srv/archive/team/docs", SftpPaths.ToServerPath("/srv/archive", "/team/docs"));
        Assert.Equal("/team/docs", SftpPaths.CombineChild("/team", "docs"));
        Assert.Equal("/docs", SftpPaths.CombineChild("/", "docs"));
    }

    private static string SampleFingerprint()
        => "SHA256:" + Convert.ToBase64String(
            SHA256.HashData(RandomNumberGenerator.GetBytes(32))).TrimEnd('=');

    public void Dispose()
    {
        if (Directory.Exists(_temporaryRoot))
            Directory.Delete(_temporaryRoot, recursive: true);
    }

    private string CreateDirectory(string name)
    {
        string path = Path.Combine(_temporaryRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private string WriteFile(string name, string content)
    {
        string path = Path.Combine(_temporaryRoot, name);
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    private static ICredentialVault CredentialVault()
    {
        var vault = new Mock<ICredentialVault>();
        vault.Setup(candidate => candidate.Unprotect<Dictionary<string, string>>(
                It.IsAny<string>(), It.IsAny<CredentialContext>()))
            .Returns(new Dictionary<string, string>
            {
                ["username"] = "alice",
                ["password"] = "secret"
            });
        return vault.Object;
    }

    private static SmbStorageConnectionProvider SmbProvider(IProtocolCommandRunner runner)
        => new(CredentialVault(), runner);

    private static StorageConnection SmbConnection()
    {
        var connection = Connection(
            "smb", StorageAuthorizationMode.UsernamePassword,
            new SmbConnectionSettings("files.example.test"));
        connection.EncryptedCredentialPayload = "protected";
        return connection;
    }

    private static Mock<IProtocolCommandRunner> RunnerReturning(string output)
    {
        var runner = new Mock<IProtocolCommandRunner>();
        runner.Setup(candidate => candidate.RunAsync(
                "smbclient", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync(new ProtocolCommandResult(0, output));
        // Directory listings run through the stop-at-output-limit entry point.
        runner.Setup(candidate => candidate.RunUntilOutputLimitAsync(
                "smbclient", It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>(), It.IsAny<int?>()))
            .ReturnsAsync(new ProtocolCommandResult(0, output));
        return runner;
    }

    private static string Command(IReadOnlyList<string> arguments)
    {
        int index = arguments.ToList().IndexOf("-c");
        return index < 0 ? string.Empty : arguments[index + 1];
    }

    private static string[] QuotedArguments(string command)
        => Regex.Matches(command, "\\\"(?<value>[^\\\"]*)\\\"")
            .Select(match => match.Groups["value"].Value)
            .ToArray();

    private static StorageConnection Connection<T>(
        string providerId,
        StorageAuthorizationMode authorizationMode,
        T settings) => new()
    {
        ProviderId = providerId,
        AuthorizationMode = authorizationMode,
        SettingsJson = JsonSerializer.Serialize(settings),
        State = StorageConnectionState.Ready
    };
}
