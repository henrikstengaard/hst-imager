namespace Hst.Imager.Core.Tests.CommandTests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Commands;
using Commands.FsCommands;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Directory = System.IO.Directory;

public class GivenFsExtractCommandWithAdf : FsCommandTestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenExtractingAllRecursivelyFromAdfToLocalDirectoryThenDirectoriesAndFilesAreExtracted(
        bool recursive)
    {
        var srcPath = $"{Guid.NewGuid()}.adf";
        var destPath = $"{Guid.NewGuid()}-extract";

        try
        {
            // arrange - create dos3 formatted adf with files
            await CreateDos3FormattedAdf(srcPath);
            await CreateDos3AdfFiles(srcPath);

            // arrange - create destination directory
            Directory.CreateDirectory(destPath);
            
            using var testCommandHelper = new TestCommandHelper();
            var cancellationTokenSource = new CancellationTokenSource();

            // arrange - create fs extract command
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(),
                srcPath, destPath, recursive, false, true);

            // act - extract
            var result = await fsExtractCommand.Execute(cancellationTokenSource.Token);
            Assert.True(result.IsSuccess);

            // assert - get extracted files
            var files = Directory.GetFiles(destPath, "*.*", SearchOption.AllDirectories).OrderBy(x => x).ToArray();

            // assert - 5 files was extracted
            Assert.Equal(5, files.Length);

            // assert - files are extracted
            var expectedFiles = new[]
            {
                Path.Combine(destPath, "dir1", "dir2", "file4.txt"),
                Path.Combine(destPath, "dir1", "file3.txt"),
                Path.Combine(destPath, "dir1", "test.txt"),
                Path.Combine(destPath, "file1.txt"),
                Path.Combine(destPath, "file2.txt")
            };
            Assert.Equal(expectedFiles, files);
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }

    [Fact]
    public async Task
        WhenExtractingAllRecursivelyFromAdfSubdirectoryToLocalDirectoryThenDirectoriesAndFilesAreExtracted()
    {
        var srcPath = $"{Guid.NewGuid()}.adf";
        var destPath = $"{Guid.NewGuid()}-extract";
        const bool recursive = true;

        try
        {
            // arrange - create dos3 formatted adf with files
            await CreateDos3FormattedAdf(srcPath);
            await CreateDos3AdfFiles(srcPath);

            // arrange - create destination directory
            Directory.CreateDirectory(destPath);
            
            using var testCommandHelper = new TestCommandHelper();
            var cancellationTokenSource = new CancellationTokenSource();

            // arrange - create fs extract command
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(),
                Path.Combine(srcPath, "dir1"), destPath, recursive, false, true);

            // act - extract
            var result = await fsExtractCommand.Execute(cancellationTokenSource.Token);
            Assert.True(result.IsSuccess);

            // assert - get extracted files
            var files = Directory.GetFiles(destPath, "*.*", SearchOption.AllDirectories).OrderBy(x => x).ToArray();

            // assert - 3 files was extracted
            Assert.Equal(3, files.Length);

            // assert - files are extracted
            var expectedFiles = new[]
            {
                Path.Combine(destPath, "dir2", "file4.txt"),
                Path.Combine(destPath, "file3.txt"),
                Path.Combine(destPath, "test.txt")
            };
            Assert.Equal(expectedFiles, files);
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }

    [Fact]
    public async Task
        WhenExtractingAllRecursivelyFromAdfWithWildcardToLocalDirectoryThenDirectoriesAndFilesAreExtracted()
    {
        var srcPath = $"{Guid.NewGuid()}.adf";
        var destPath = $"{Guid.NewGuid()}-extract";
        const bool recursive = true;

        try
        {
            // arrange - create dos3 formatted adf with files
            await CreateDos3FormattedAdf(srcPath);
            await CreateDos3AdfFiles(srcPath);

            // arrange - create destination directory
            Directory.CreateDirectory(destPath);
            
            using var testCommandHelper = new TestCommandHelper();
            var cancellationTokenSource = new CancellationTokenSource();

            // arrange - create fs extract command
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(),
                Path.Combine(srcPath, "file*.txt"), destPath, recursive, false, true);

            // act - extract
            var result = await fsExtractCommand.Execute(cancellationTokenSource.Token);
            Assert.True(result.IsSuccess);

            // assert - get extracted files
            var files = Directory.GetFiles(destPath, "*.*", SearchOption.AllDirectories).OrderBy(x => x).ToArray();

            // assert - 4 files was extracted
            Assert.Equal(4, files.Length);

            // assert - files are extracted
            var expectedFiles = new[]
            {
                Path.Combine(destPath, "dir1", "dir2", "file4.txt"),
                Path.Combine(destPath, "dir1", "file3.txt"),
                Path.Combine(destPath, "file1.txt"),
                Path.Combine(destPath, "file2.txt")
            };
            Assert.Equal(expectedFiles, files);
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }

    [Fact]
    public async Task WhenExtractingAFileFromAdfToLocalDirectoryThenFileIsExtracted()
    {
        var srcPath = $"{Guid.NewGuid()}.adf";
        var destPath = $"{Guid.NewGuid()}-extract";
        const bool recursive = true;

        try
        {
            // arrange - create dos3 formatted adf with files
            await CreateDos3FormattedAdf(srcPath);
            await CreateDos3AdfFiles(srcPath);

            // arrange - create destination directory
            Directory.CreateDirectory(destPath);
            
            using var testCommandHelper = new TestCommandHelper();
            var cancellationTokenSource = new CancellationTokenSource();

            // arrange - create fs extract command
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(),
                Path.Combine(srcPath, "file1.txt"), destPath, recursive, false, true);

            // act - extract
            var result = await fsExtractCommand.Execute(cancellationTokenSource.Token);
            Assert.True(result.IsSuccess);

            // assert - no directories extracted
            var actualDirs = Directory.GetDirectories(destPath, "*.*", SearchOption.AllDirectories);
            Assert.Empty(actualDirs);
            
            // assert - get extracted files
            var files = Directory.GetFiles(destPath, "*.*", SearchOption.AllDirectories);
            Assert.Single(files);

            var file1 = Path.Combine(destPath, "file1.txt");
            Assert.Equal(file1, files.FirstOrDefault(x => x.Equals(file1, StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }

    [Fact]
    public async Task WhenExtractingAFileFromAdfSubdirectoryToLocalDirectoryThenFileIsExtracted()
    {
        var srcPath = $"{Guid.NewGuid()}.adf";
        var destPath = $"{Guid.NewGuid()}-extract";

        try
        {
            // arrange - create dos3 formatted adf with files
            await CreateDos3FormattedAdf(srcPath);
            await CreateDos3AdfFiles(srcPath);

            // arrange - create destination directory
            Directory.CreateDirectory(destPath);
            
            using var testCommandHelper = new TestCommandHelper();
            var cancellationTokenSource = new CancellationTokenSource();

            // arrange - create fs extract command
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(),
                Path.Combine(srcPath, "dir1", "file3.txt"), destPath, true, false, true);

            // act - extract
            var result = await fsExtractCommand.Execute(cancellationTokenSource.Token);
            Assert.True(result.IsSuccess);

            // assert - no directories extracted
            var actualDirs = Directory.GetDirectories(destPath, "*.*", SearchOption.AllDirectories);
            Assert.Empty(actualDirs);
            
            // assert - get extracted files
            var files = Directory.GetFiles(destPath, "*.*", SearchOption.AllDirectories);

            // assert - 1 file was extracted
            Assert.Single(files);

            // assert - file3.txt file was extracted
            var file3TxtPath = Path.Combine(destPath, "file3.txt");
            Assert.Equal(file3TxtPath,
                files.FirstOrDefault(x => x.Equals(file3TxtPath, StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }
    
    [Fact]
    public async Task When_ExtractingNonExistingFileFromAdfToLocalDirectory_Then_NoDirectoriesOrFilesAreExtracted()
    {
        var srcPath = $"{Guid.NewGuid()}.adf";
        var destPath = $"{Guid.NewGuid()}-extract";
        var extractPath = Path.Combine(srcPath, "non-existing-file*");

        try
        {
            // arrange - create dos3 formatted adf with files
            await CreateDos3FormattedAdf(srcPath);
            await CreateDos3AdfFiles(srcPath);

            // arrange - create destination directory
            Directory.CreateDirectory(destPath);
            
            using var testCommandHelper = new TestCommandHelper();
            var cancellationTokenSource = new CancellationTokenSource();

            // arrange - create fs extract command
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(),
                extractPath, destPath, true, false, true);

            // act - extract
            var result = await fsExtractCommand.Execute(cancellationTokenSource.Token);
            Assert.True(result.IsSuccess);

            // assert - no files extracted
            var dirs = Directory.GetDirectories(destPath, "*.*", SearchOption.AllDirectories);
            Assert.Empty(dirs);
            
            // assert - no files extracted
            var files = Directory.GetFiles(destPath, "*.*", SearchOption.AllDirectories);
            Assert.Empty(files);
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }

    [Fact]
    public async Task When_ExtractingSingleFileFromAdfToLocalDirectoryRenamed_ThenFileIsExtracted()
    {
        var srcPath = $"{Guid.NewGuid()}.adf";
        var destPath = $"{Guid.NewGuid()}-extract";
        var extractSrcPath = Path.Combine(srcPath, "file1.txt");
        var extractDestPath = Path.Combine(destPath, "file1_extracted.txt");
        const bool recursive = false;
        
        try
        {
            // arrange - create dos3 formatted adf with files
            await CreateDos3FormattedAdf(srcPath);
            await CreateDos3AdfFiles(srcPath);

            // arrange - create destination directory
            Directory.CreateDirectory(destPath);
            
            using var testCommandHelper = new TestCommandHelper();

            // arrange - create fs extract command
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(),
                extractSrcPath, extractDestPath, recursive, false, true);//, uaeMetadata: uaeMetadata);

            // act - extract
            var result = await fsExtractCommand.Execute(CancellationToken.None);
            Assert.True(result.IsSuccess);

            // assert - no directories extracted
            var actualDirs = Directory.GetDirectories(destPath, "*.*", SearchOption.AllDirectories);
            Assert.Empty(actualDirs);
            
            // assert - 1 file extracted
            var expectedFiles = new[]
            {
                Path.Combine(destPath, "file1_extracted.txt")
            };
            var actualFiles = Directory.GetFiles(destPath, "*.*", SearchOption.AllDirectories);
            Array.Sort(actualFiles);
            Assert.Equal(expectedFiles, actualFiles);
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }

    [Fact]
    public async Task When_ExtractingSingleFileFromAdfToLocalDirectoryRenamedRecursively_ThenErrorIsReturned()
    {
        var srcPath = $"{Guid.NewGuid()}.adf";
        var destPath = $"{Guid.NewGuid()}-extract";
        var extractSrcPath = Path.Combine(srcPath, "file1.txt");
        var extractDestPath = Path.Combine(destPath, "file1_extracted.txt");
        const bool recursive = true;
        
        try
        {
            // arrange - create dos3 formatted adf with files
            await CreateDos3FormattedAdf(srcPath);
            await CreateDos3AdfFiles(srcPath);

            // arrange - create destination directory
            Directory.CreateDirectory(destPath);
            
            using var testCommandHelper = new TestCommandHelper();

            // arrange - create fs extract command
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(),
                extractSrcPath, extractDestPath, recursive, false, true);

            // act - extract
            var result = await fsExtractCommand.Execute(CancellationToken.None);
            
            // assert
            Assert.False(result.IsSuccess);
            Assert.True(result.IsFaulted);
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }

    [Fact]
    public async Task When_ExtractingAFileToAnExistingFile_Then_ErrorIsReturned()
    {
        var srcPath = $"{Guid.NewGuid()}.txt";
        var destPath = $"{Guid.NewGuid()}.adf";
        const bool force = false;
        
        try
        {
            // arrange - create dos3 formatted adf
            await CreateDos3FormattedAdf(srcPath);

            // arrange - create destination file
            await File.WriteAllBytesAsync(destPath, []);
            
            using var testCommandHelper = new TestCommandHelper();

            // arrange - create fs extract command
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(),
                srcPath, destPath, false, false, true, forceOverwrite: force);

            // act - extract
            var result = await fsExtractCommand.Execute(CancellationToken.None);
            
            // assert - copy failed with file exists error
            Assert.True(result.IsFaulted);
            Assert.IsType<PathExistsError>(result.Error);
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }

    [Fact]
    public async Task When_ExtractingAFileToAnExistingFileWithForce_Then_FileIsCopied()
    {
        var srcPath = $"{Guid.NewGuid()}.txt";
        var destPath = $"{Guid.NewGuid()}.adf";
        const bool force = true;
        
        try
        {
            // arrange - create dos3 formatted adf
            await CreateDos3FormattedAdf(srcPath);

            // arrange - create destination file
            await File.WriteAllBytesAsync(destPath, []);
            
            using var testCommandHelper = new TestCommandHelper();

            // arrange - create fs extract command
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(),
                srcPath, destPath, false, false, true, forceOverwrite: force);

            // act - extract
            var result = await fsExtractCommand.Execute(CancellationToken.None);
            
            // assert - copy is successful and dest file is same length as source file
            Assert.True(result.IsSuccess);
            Assert.Equal(0, new FileInfo(destPath).Length);
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }

    [Fact]
    public async Task When_ExtractingAFileFromAdfToLocalDirectoryUsingCapitalLetters_ThenFileIsExtracted()
    {
        var srcPath = $"{Guid.NewGuid()}.adf";
        var destPath = $"{Guid.NewGuid()}-extract";
        var extractPath = Path.Combine(srcPath, "DIR1", "FILE3.TXT");

        try
        {
            // arrange - create dos3 formatted adf with files
            await CreateDos3FormattedAdf(srcPath);
            await CreateDos3AdfFiles(srcPath);

            // arrange - create destination directory
            Directory.CreateDirectory(destPath);
            
            // arrange - create test command helper
            using var testCommandHelper = new TestCommandHelper();

            // arrange - create fs extract command
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(),
                extractPath, destPath, true, false, true);
        
            // act - extract
            var result = await fsExtractCommand.Execute(CancellationToken.None);
            Assert.True(result.IsSuccess);

            // assert - get extracted files
            Assert.True(Directory.Exists(destPath));
            var actualFiles = Directory.GetFiles(destPath, "*.*", SearchOption.AllDirectories);
        
            // assert - single file is extracted
            Assert.Single(actualFiles);
            string[] expectedFiles =
            [
                Path.Combine(destPath, "file3.txt")
            ];
            Assert.Equal(expectedFiles, actualFiles);
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }
}