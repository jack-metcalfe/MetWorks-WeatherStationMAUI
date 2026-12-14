using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MetWorks.DI.Declarative.Generator.Utils;
using Xunit;

public sealed class FileHelpersTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "MetWorks-FileHelpers-" + Guid.NewGuid().ToString("N"));

    public FileHelpersTests()
    {
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void MissingFileIsCreated()
    {
        var path = Path.Combine(_directory, "nested", "output.bin");
        byte[] content = { 1, 2, 3 };

        Assert.True(FileHelpers.WriteFileIfDifferent(path, content));
        Assert.Equal(content, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    public void IdenticalFileIsNotRewritten()
    {
        var path = Path.Combine(_directory, "output.bin");
        var content = new byte[100_000];
        new Random(42).NextBytes(content);
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var lastWrite = File.GetLastWriteTimeUtc(path);

        Assert.False(FileHelpers.WriteFileIfDifferent(path, content));
        Assert.Equal(lastWrite, File.GetLastWriteTimeUtc(path));
        Assert.Equal(content, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void DifferentFileIsReplaced()
    {
        var path = Path.Combine(_directory, "output.bin");
        var original = new byte[100_000];
        var content = (byte[])original.Clone();
        content[90_000] = 1;
        File.WriteAllBytes(path, original);

        Assert.True(FileHelpers.WriteFileIfDifferent(path, content));
        Assert.Equal(content, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void FailedMoveCleansUpTemporaryFile()
    {
        var path = Path.Combine(_directory, "existing-directory");
        Directory.CreateDirectory(path);

        var exception = Record.Exception(() => FileHelpers.WriteFileIfDifferent(path, new byte[] { 1 }));
        Assert.True(exception is IOException or UnauthorizedAccessException);
        Assert.True(Directory.Exists(path));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void LockedTargetIsPreservedWhenReplacementFailsOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var path = Path.Combine(_directory, "output.bin");
        byte[] original = { 1, 2, 3 };
        File.WriteAllBytes(path, original);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var exception = Record.Exception(() => FileHelpers.WriteFileIfDifferent(path, new byte[] { 4, 5, 6 }));
            Assert.True(exception is IOException or UnauthorizedAccessException);
        }

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task ConcurrentWritersDoNotShareTemporaryFiles()
    {
        var path = Path.Combine(_directory, "output.bin");
        File.WriteAllBytes(path, new byte[100_000]);
        var contents = Enumerable.Range(1, 12).Select(i => Enumerable.Repeat((byte)i, 100_000).ToArray()).ToArray();

        var results = await Task.WhenAll(contents.Select(content => Task.Run(() =>
            (Content: content, Error: Record.Exception(() => FileHelpers.WriteFileIfDifferent(path, content))))));

        Assert.Contains(results, result => result.Error is null);
        Assert.All(results, result => Assert.True(result.Error is null or IOException or UnauthorizedAccessException));
        var actual = File.ReadAllBytes(path);
        Assert.Contains(results, result => result.Error is null && result.Content.SequenceEqual(actual));
        var remaining = Directory.GetFiles(_directory, "*.tmp");
        Assert.True(remaining.Length == 0, $"Remaining: {string.Join(", ", remaining)}; errors: {string.Join("; ", results.Where(r => r.Error != null).Select(r => r.Error!.ToString()))}");
    }

    [Fact]
    public void ExistingPredictableTemporaryFileIsNotTouched()
    {
        var path = Path.Combine(_directory, "output.bin");
        var otherTempFile = path + ".tmp";
        byte[] otherContent = { 7, 8, 9 };
        File.WriteAllBytes(otherTempFile, otherContent);

        Assert.True(FileHelpers.WriteFileIfDifferent(path, new byte[] { 1, 2, 3 }));
        Assert.Equal(otherContent, File.ReadAllBytes(otherTempFile));
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }
}
