using System.Formats.Tar;
using System.IO.Compression;
using Kaimo_File_Server.Core.Storage;

namespace Kaimo_File_Server.Infrastructure.Storage;

// Archive creation (zip / tar.gz) and extraction.
public partial class FileSystemStorage
{
    public async Task ArchiveAsync(List<string> sourcePaths, string targetPath, string format)
    {
        var fullTargetPath = ToAbsolutePath(targetPath);

        if (File.Exists(fullTargetPath))
            throw new IOException($"File already exists: '{targetPath}'");
        if (format is not (".zip" or ".tar.gz"))
            throw new NotSupportedException($"Archive format '{format}' is not supported.");
        // The archive size is unknown up front: checked now and again while it is written.
        _diskSpace?.EnsureRoomFor(_rootPath, 0);

        await Task.Run(() =>
        {
            Stream file = new FileStream(fullTargetPath, FileMode.CreateNew, FileAccess.ReadWrite);
            if (_diskSpace is not null)
                file = new ReserveCheckingStream(file, _diskSpace, _rootPath);
            try
            {
                if (format == ".zip")
                    CreateZip(sourcePaths, file);
                else
                    CreateTarGz(sourcePaths, file);
            }
            catch
            {
                // Created by this call: never leave a half-written archive behind.
                file.Dispose();
                try { File.Delete(fullTargetPath); } catch { /* keep the original exception */ }
                throw;
            }
        });
    }


    private void CreateZip(List<string> sourcePaths, Stream target)
    {
        using var zip = new ZipArchive(target, ZipArchiveMode.Create);
    
        foreach (var sourcePath in sourcePaths)
        {
            var fullPath = ToAbsolutePath(sourcePath);
    
            if (Directory.Exists(fullPath))
                AddDirectoryToZip(zip, fullPath, Path.GetFileName(fullPath));
            else if (File.Exists(fullPath))
                zip.CreateEntryFromFile(fullPath, Path.GetFileName(fullPath));
        }
    }
    
    private void AddDirectoryToZip(ZipArchive zip, string dirPath, string entryBase)
    {
        foreach (var file in Directory.GetFiles(dirPath, "*", WithoutLinksRecursive))
        {
            var entryName = Path.Combine(entryBase, Path.GetRelativePath(dirPath, file))
                .Replace('\\', '/');
            zip.CreateEntryFromFile(file, entryName);
        }
    }
    
    private void CreateTarGz(List<string> sourcePaths, Stream target)
    {
        using var fileStream = target;
        using var gzipStream = new GZipStream(fileStream, CompressionLevel.Optimal);
        using var tarWriter = new TarWriter(gzipStream);
    
        foreach (var sourcePath in sourcePaths)
        {
            var fullPath = ToAbsolutePath(sourcePath);
    
            if (Directory.Exists(fullPath))
                AddDirectoryToTar(tarWriter, fullPath, Path.GetFileName(fullPath));
            else if (File.Exists(fullPath))
                tarWriter.WriteEntry(fullPath, Path.GetFileName(fullPath));
        }
    }
    
    private void AddDirectoryToTar(TarWriter tarWriter, string dirPath, string entryBase)
    {
        foreach (var file in Directory.GetFiles(dirPath, "*", WithoutLinksRecursive))
        {
            var entryName = Path.Combine(entryBase, Path.GetRelativePath(dirPath, file))
                .Replace('\\', '/');
            tarWriter.WriteEntry(file, entryName);
        }
    }

    public async Task UnzipAsync(string zipPath, string targetPath)
    {
        var fullZipPath = ToAbsolutePath(zipPath);
        var fullTargetPath = ToAbsolutePath(targetPath);

        if (Directory.Exists(fullTargetPath))
            throw new IOException($"Directory already exists: '{targetPath}'");

        await Task.Run(() =>
        {
            using var zip = ZipFile.OpenRead(fullZipPath);
            // The declared uncompressed sizes: a small archive can unpack to far more.
            _diskSpace?.EnsureRoomFor(_rootPath, zip.Entries.Sum(e => e.Length));
            try
            {
                zip.ExtractToDirectory(fullTargetPath);
            }
            catch (Exception exception)
            {
                // The target did not exist before, so whatever is in it came from the archive.
                if (Directory.Exists(fullTargetPath) && Directory.EnumerateFileSystemEntries(fullTargetPath).Any())
                    PartialChange.Mark(exception);
                throw;
            }
        });
    }
}
