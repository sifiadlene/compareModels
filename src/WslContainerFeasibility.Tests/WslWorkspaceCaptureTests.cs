using System.Formats.Tar;
using Xunit;

namespace WslContainerFeasibility.Tests;

public sealed class WslWorkspaceCaptureTests : IDisposable
{
    private readonly DirectoryInfo _artifacts = Directory.CreateTempSubdirectory("comparemodels-archive-");

    [Fact]
    public async Task RetainsOnlyTheCompleteOpaqueArchive()
    {
        byte[] archive = CreateArchive("workspace/sample.txt", "workspace/result.bin");

        string path = await WslWorkspaceCapture.RetainAsync(archive, _artifacts.FullName);

        Assert.Equal(archive, await File.ReadAllBytesAsync(path));
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(_artifacts.FullName)));
    }

    [Theory]
    [InlineData("workspace/..")]
    [InlineData("workspace/SAMPLE.txt")]
    [InlineData("workspace/NUL.txt")]
    public async Task DoesNotPublishAnArchiveWithNonportableOrConflictingPaths(string name)
    {
        byte[] archive = CreateArchive("workspace/sample.txt", name);

        await Assert.ThrowsAsync<InvalidDataException>(() => WslWorkspaceCapture.RetainAsync(archive, _artifacts.FullName));
        Assert.Empty(Directory.GetFileSystemEntries(_artifacts.FullName));
    }

    [Theory]
    [InlineData("missing payload block")]
    [InlineData("nonzero data after terminator")]
    [InlineData("oversized file")]
    public async Task DoesNotPublishAnArchiveWithInvalidPayloadOrFraming(string condition)
    {
        byte[] archive = condition == "oversized file"
            ? CreateArchive("workspace/sample.txt", null, 8 * 1024 * 1024 + 1)
            : CreateArchive("workspace/sample.txt", null, 513);
        if (condition == "missing payload block")
        {
            archive = [.. archive.AsSpan(0, 3 * 512), .. archive.AsSpan(4 * 512)];
        }
        if (condition == "nonzero data after terminator")
        {
            archive = [.. archive, .. new byte[512]];
            archive[^1] = 1;
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => WslWorkspaceCapture.RetainAsync(archive, _artifacts.FullName));
        Assert.Empty(Directory.GetFileSystemEntries(_artifacts.FullName));
    }

    public void Dispose() => _artifacts.Delete(recursive: true);

    private static byte[] CreateArchive(string name, string? secondName, int length = 1)
    {
        using var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Ustar, leaveOpen: true))
        {
            writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "workspace/"));
            using var contents = new MemoryStream(new byte[length]);
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = contents });
            if (secondName is not null)
            {
                writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, secondName));
            }
        }
        return stream.ToArray();
    }
}
