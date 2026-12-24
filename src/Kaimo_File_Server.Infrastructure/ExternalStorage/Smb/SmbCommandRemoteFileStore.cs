using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Protocols;

namespace Kaimo_File_Server.Infrastructure.ExternalStorage.Smb;

internal sealed record SmbCredentials(string Username, string Password, string? Domain);
internal sealed partial class SmbCommandRemoteFileStore(
    SmbConnectionSettings settings,
    SmbCredentials credentials,
    IProtocolCommandRunner runner) : IRemoteFileStore
{
    // A folder's listing may pass the runner's general output limit: 32M characters hold roughly
    // 350,000 entries. A larger folder fails to list instead of being cut short.
    // ponytail: the output is buffered whole (about three times its size in memory at peak);
    // parse it as a stream if folders beyond that size must be listed.
    private const int DirectoryListingOutputCharacters = 32 * 1024 * 1024;

    public async Task<IReadOnlyList<RemoteStorageItem>> ListAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        string normalized = Normalize(path);
        if (normalized == "/")
        {
            ProtocolCommandResult result = Complete(await RunAsync(null, null, listShares: true, cancellationToken));
            return ParseShares(result.StandardOutput);
        }
        (string share, string relative) = Split(normalized);
        // smbclient's ls argument is a mask in the current directory, not a
        // directory to enter. Change directory first so nested browsing lists
        // the children instead of merely matching the selected folder itself.
        string command = relative.Length == 0 ? "ls" : $"cd {QuoteRemote(relative)}; ls";
        // Stopped at the listing limit instead of drained: output beyond it is rejected anyway.
        ProtocolCommandResult listing = Complete(await RunAsync(
            share, command, false, cancellationToken,
            stopAtOutputLimit: true, outputLimit: DirectoryListingOutputCharacters));
        return ParseDirectory(share, relative, listing.StandardOutput);
    }

    /// <summary>
    /// Rejects a listing that is not the complete content of the requested folder, which a sync
    /// would read as deletions: output cut off at the limit (not an <see cref="IOException"/>, so it
    /// is not retried as transient), a failed <c>cd</c>, or a failed helper. smbclient runs the next
    /// <c>-c</c> command after a failed one, in the old directory, and exits with that command's
    /// code, so after a failed <c>cd</c> the share root would come back as the folder's content.
    /// </summary>
    private static ProtocolCommandResult Complete(ProtocolCommandResult result)
    {
        if (result.OutputTruncated)
            throw new InvalidDataException("The SMB folder has too many entries to list them completely.");
        Match failedCd = FailedCd().Match(result.StandardOutput + "\n" + result.StandardError);
        if (failedCd.Success)
        {
            string status = failedCd.Groups["status"].Value;
            if (status.Contains("NOT_FOUND", StringComparison.Ordinal))
                throw new DirectoryNotFoundException("The SMB folder does not exist.");
            if (ProtocolCommandRunner.IsAccessDeniedOutput(status))
                throw new RemoteStorageAccessDeniedException("The remote storage system denied the requested operation.");
            throw new IOException($"The SMB folder could not be opened ({status}).");
        }
        ProtocolCommandRunner.ThrowIfFailed(result);
        return result;
    }

    [GeneratedRegex(@"^cd .*: (?<status>NT_STATUS_\w+)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex FailedCd();

    public async Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default)
    {
        (string share, string relative) = SplitFile(path);
        string temporary = ProtocolTemporaryFile.CreatePath();
        try
        {
            await RunAsync(share, $"get {QuoteRemote(relative)} {QuoteLocal(temporary)}", false, cancellationToken);
            return ProtocolTemporaryFile.OpenDeleteOnClose(temporary);
        }
        catch { File.Delete(temporary); throw; }
    }

    /// <summary>Streams the file from smbclient's standard output ("-" as the local name).</summary>
    public async Task DownloadToAsync(string path, Stream target, CancellationToken cancellationToken = default)
    {
        (string share, string relative) = SplitFile(path);
        await RunAsync(share, $"get {QuoteRemote(relative)} -", false, cancellationToken, outputTarget: target);
    }

    public async Task WriteAsync(
        string path,
        Stream content,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        (string share, string relative) = SplitFile(path);
        if (!overwrite)
        {
            int separator = relative.LastIndexOf('/');
            string parent = separator < 0 ? $"/{share}" : $"/{share}/{relative[..separator]}";
            string name = relative[(separator + 1)..];
            if ((await ListAsync(parent, cancellationToken)).Any(item =>
                    string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("The remote item already exists.");
        }
        string temporary = ProtocolTemporaryFile.CreatePath();
        try
        {
            await using (var target = new FileStream(
                             temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                await content.CopyToAsync(target, cancellationToken);
            await RunAsync(share, $"put {QuoteLocal(temporary)} {QuoteRemote(relative)}", false, cancellationToken);
        }
        finally { File.Delete(temporary); }
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        (string share, string relative) = SplitFile(path);
        await RunAsync(share, $"mkdir {QuoteRemote(relative)}", false, cancellationToken);
    }

    public async Task DeleteAsync(string path, bool recursive, CancellationToken cancellationToken = default)
    {
        (string share, string relative) = SplitFile(path);
        if (recursive)
        {
            // smbclient does not tell how far it got, so the entries are counted.
            int? before = await CountEntriesAsync(path, cancellationToken);
            try
            {
                await RunAsync(share, $"deltree {QuoteRemote(relative)}", false, cancellationToken);
            }
            catch (Exception exception) when (before > 0)
            {
                // Its own token: a cancelled deletion may have got part of the way as well.
                if (await CountEntriesAsync(path, CancellationToken.None) < before)
                    PartialChange.Mark(exception);
                throw;
            }
            return;
        }
        ProtocolCommandResult deleted = await RunAsync(
            share, $"del {QuoteRemote(relative)}", false, cancellationToken, throwOnFailure: false);
        if (deleted.ExitCode != 0)
            await RunAsync(share, $"rmdir {QuoteRemote(relative)}", false, cancellationToken);
    }

    /// <summary>Null when the folder cannot be listed, which must not stop its deletion.</summary>
    private async Task<int?> CountEntriesAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return (await TryListTreeAsync(path, cancellationToken))?.Sum(folder => folder.Value.Count);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    public async Task MoveAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        (string sourceShare, string source) = SplitFile(sourcePath);
        (string destinationShare, string destination) = SplitFile(destinationPath);
        if (!string.Equals(sourceShare, destinationShare, StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("SMB items cannot be moved between shares in one operation.");
        await RunAsync(sourceShare,
            $"rename {QuoteRemote(source)} {QuoteRemote(destination)}", false, cancellationToken);
    }

    public Task TrySetModifiedTimeAsync(
        string path, DateTime modifiedUtc, CancellationToken cancellationToken = default)
        => TrySetTimesAsync(path, modifiedUtc, createdUtc: null, cancellationToken);

    /// <summary>
    /// Stamps the times with smbclient's <c>utimes &lt;name&gt; &lt;create&gt; &lt;access&gt; &lt;write&gt; &lt;change&gt;</c>
    /// ("-1" = unchanged). It is path based, so it works for files and folders alike. The access
    /// time follows the write time: the copy was not opened since it was written.
    /// </summary>
    public async Task TrySetTimesAsync(
        string path, DateTime modifiedUtc, DateTime? createdUtc, CancellationToken cancellationToken = default)
    {
        (string share, string relative) = SplitFile(path);
        string modified = UtimesTime(modifiedUtc);
        string created = createdUtc is { } creation ? UtimesTime(creation) : "-1";
        await RunAsync(share, $"utimes {QuoteRemote(relative)} {created} {modified} {modified} -1",
            false, cancellationToken, environment: UtcEnvironment);
    }

    public Task TrySetDirectoryTimesAsync(
        string path, DateTime modifiedUtc, DateTime? createdUtc, CancellationToken cancellationToken = default)
        => TrySetTimesAsync(path, modifiedUtc, createdUtc, cancellationToken);

    /// <summary>
    /// smbclient converts <c>utimes</c> arguments with mktime on a zeroed struct tm (<c>tm_isdst</c> = 0),
    /// which reads them as standard time: in a local zone on summer time every stamp would land an hour
    /// off. <c>TZ=UTC0</c> (a POSIX zone string, no tzdata needed) has no DST, so UTC times are exact.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> UtcEnvironment =
        new Dictionary<string, string> { ["TZ"] = "UTC0" };

    /// <summary>A time in <c>utimes</c> syntax, as UTC wall-clock time (see <see cref="UtcEnvironment"/>).</summary>
    internal static string UtimesTime(DateTime utc)
        => utc.ToUniversalTime().ToString("yyyy:MM:dd-HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>smbclient's debug line (level 5) for a message it sent encrypted.</summary>
    internal const string EncryptedMessageMarker = "Encrypted SMB2 message";

    /// <summary>
    /// Connects to <paramref name="share"/> with SMB 3 but without requesting signing or encryption,
    /// at debug level 5, and returns the result without throwing. Samba's client always encrypts
    /// when the server requires it, so <see cref="EncryptedMessageMarker"/> in the output shows that
    /// the server enforces encryption for this share (used for clients that cannot require it
    /// themselves, such as rclone for restic SMB repositories).
    /// </summary>
    internal Task<ProtocolCommandResult> ProbeServerEncryptionAsync(string share, CancellationToken cancellationToken)
        => RunAsync(Split(Normalize(share)).Share, "pwd", false, cancellationToken, throwOnFailure: false, encryptionProbe: true);

    private async Task<ProtocolCommandResult> RunAsync(
        string? share,
        string? command,
        bool listShares,
        CancellationToken cancellationToken,
        bool throwOnFailure = true,
        bool encryptionProbe = false,
        IReadOnlyDictionary<string, string>? environment = null,
        bool stopAtOutputLimit = false,
        int? outputLimit = null,
        Stream? outputTarget = null)
    {
        string authFile = ProtocolTemporaryFile.CreatePath();
        try
        {
            var auth = new StringBuilder()
                .Append("username = ").AppendLine(credentials.Username)
                .Append("password = ").AppendLine(credentials.Password);
            if (!string.IsNullOrWhiteSpace(credentials.Domain))
                auth.Append("domain = ").AppendLine(credentials.Domain);
            await ProtocolTemporaryFile.WriteRestrictedTextAsync(authFile, auth.ToString(), cancellationToken);
            var arguments = new List<string> { "-g" };
            if (listShares)
                arguments.AddRange(["-L", $"//{settings.Server}"]);
            else
                arguments.Add($"//{settings.Server}/{share}");
            arguments.AddRange(["-A", authFile, "-p", settings.Port.ToString(CultureInfo.InvariantCulture)]);
            string minimumProtocol = settings.MinimumDialect switch
            {
                "3.1.1" => "SMB3_11",
                "3.02" => "SMB3_02",
                _ => "SMB3"
            };
            arguments.AddRange(["--option", $"client min protocol={minimumProtocol}"]);
            if (encryptionProbe)
                arguments.AddRange(["--client-protection=off", "-d", "5"]);
            else
                arguments.Add("--client-protection=encrypt");
            if (command is not null)
                arguments.AddRange(["-c", command]);
            if (outputTarget is not null)
            {
                await runner.StreamOutputAsync("smbclient", arguments, outputTarget, cancellationToken);
                return new ProtocolCommandResult(0, string.Empty);
            }
            if (stopAtOutputLimit)
                return await runner.RunUntilOutputLimitAsync("smbclient", arguments, cancellationToken, outputLimit);
            return environment is null
                ? await runner.RunAsync("smbclient", arguments, cancellationToken, throwOnFailure)
                : await runner.RunAsync("smbclient", arguments, environment, cancellationToken, throwOnFailure);
        }
        finally { File.Delete(authFile); }
    }

    private static IReadOnlyList<RemoteStorageItem> ParseShares(string output)
        => output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('|'))
            .Where(fields => fields.Length >= 2 && string.Equals(fields[0], "Disk", StringComparison.OrdinalIgnoreCase))
            .Where(fields => !fields[1].EndsWith('$'))
            .Select(fields => new RemoteStorageItem(
                fields[1], $"/{fields[1]}", true, null, null, $"smb-share:{fields[1]}"))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static IReadOnlyList<RemoteStorageItem> ParseDirectory(string share, string parent, string output)
    {
        var result = new List<RemoteStorageItem>();
        foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryParseDirectoryLine(
                    line, out string name, out string attributes, out long? size, out DateTime? modifiedAtUtc))
                continue;
            if (name is "." or ".." || name.Length == 0)
                continue;
            bool directory = attributes.Contains('D', StringComparison.OrdinalIgnoreCase);
            string child = string.Join('/', new[] { share, parent, name }.Where(value => value.Length > 0));
            result.Add(new RemoteStorageItem(
                name, $"/{child}", directory, directory ? null : size, modifiedAtUtc));
        }
        return result;
    }

    private static bool TryParseDirectoryLine(
        string line,
        out string name,
        out string attributes,
        out long? size,
        out DateTime? modifiedAtUtc)
    {
        name = string.Empty;
        attributes = string.Empty;
        size = null;
        modifiedAtUtc = null;

        // Some downstream Samba builds expose a pipe-delimited directory
        // format. Accept both known field orders without confusing timestamps
        // with names.
        string[] fields = line.Split('|');
        if (fields.Length >= 4)
        {
            if (IsAttributeField(fields[0]) && TrySize(fields[1], out size))
            {
                attributes = fields[0].Trim();
                name = fields[^1].Trim();
                modifiedAtUtc = ParseDate(fields[2]);
                return name.Length > 0;
            }
            if (IsAttributeField(fields[1]) && TrySize(fields[2], out size))
            {
                name = fields[0].Trim();
                attributes = fields[1].Trim();
                modifiedAtUtc = ParseDate(string.Join('|', fields.Skip(3)));
                return name.Length > 0;
            }
        }

        // Upstream smbclient applies --grepable to server/share discovery but
        // normally keeps the classic fixed-column directory representation.
        // Parse from the attribute/size boundary so names may contain spaces.
        // The date is anchored to smbclient's fixed "Sun Mar  7 16:14:00 2021"
        // form at the line end and the name is greedy, so the last boundary wins:
        // a name such as "AP 1 HT 2018 x.png" must not be cut at "HT 2018".
        Match match = Regex.Match(
            line,
            @"^\s*(?<name>.+)\s+(?<attributes>[ADHNRSTV]+)\s+(?<size>\d+)\s+(?<date>[a-z]{3}\s+[a-z]{3}\s+\d{1,2}\s+\d{1,2}:\d{2}:\d{2}\s+\d{4})\s*$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        if (!match.Success || !TrySize(match.Groups["size"].Value, out size))
            return false;
        name = match.Groups["name"].Value.Trim();
        attributes = match.Groups["attributes"].Value;
        modifiedAtUtc = ParseDate(match.Groups["date"].Value);
        return name.Length > 0;
    }

    private static bool IsAttributeField(string value)
    {
        string candidate = value.Trim();
        return candidate.Length > 0 && candidate.All(character => "ADHNRSTV".Contains(
            char.ToUpperInvariant(character), StringComparison.Ordinal));
    }

    private static bool TrySize(string value, out long? size)
    {
        bool parsed = long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long result);
        size = parsed ? result : null;
        return parsed;
    }

    private static DateTime? ParseDate(string value)
    {
        string normalized = value.Trim();
        if (DateTime.TryParseExact(
                normalized,
                "ddd MMM d HH:mm:ss yyyy",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal,
                out DateTime classic))
            return classic.ToUniversalTime();
        return DateTimeOffset.TryParse(
            normalized,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal,
            out DateTimeOffset parsed)
            ? parsed.UtcDateTime
            : null;
    }

    private static (string Share, string Relative) Split(string path)
    {
        string[] segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            throw new ProtocolConfigurationException("remote_path_invalid", "Select an SMB share first.");
        return (segments[0], string.Join('/', segments.Skip(1)));
    }

    private static (string Share, string Relative) SplitFile(string path)
    {
        var split = Split(Normalize(path));
        if (split.Relative.Length == 0)
            throw new ProtocolConfigurationException("remote_path_invalid", "The SMB share root is not a file path.");
        return split;
    }

    private static string Normalize(string path)
    {
        string normalized = string.IsNullOrWhiteSpace(path) ? "/" : "/" + path.Replace('\\', '/').Trim('/');
        foreach (string segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (segment is "." or ".." || segment.IndexOfAny(['\r', '\n', '"', ';']) >= 0)
                throw new ProtocolConfigurationException("remote_path_invalid", "The SMB path is invalid.");
        return normalized;
    }

    internal static string QuoteRemote(string value) => $"\"{value.Replace('/', '\\')}\"";
    internal static string QuoteLocal(string value) => $"\"{value}\"";
}
