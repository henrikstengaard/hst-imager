using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.Core.Helpers;
using Xunit;

namespace Hst.Imager.Core.Tests.HelperTests;

public class GivenFileHelper
{
    [Fact]
    public async Task When_MovingFileOverDestinationOpenedByAnotherHandle_Then_MoveIsRetriedUntilHandleIsClosed()
    {
        // arrange - source and destination files
        var sourcePath = $"{Guid.NewGuid()}.img";
        var destinationPath = $"{Guid.NewGuid()}.img";
        var sourceData = new byte[] { 1, 2, 3, 4 };
        await File.WriteAllBytesAsync(sourcePath, sourceData);
        await File.WriteAllBytesAsync(destinationPath, new byte[] { 5, 6, 7, 8 });

        try
        {
            // arrange - destination opened without delete sharing like antivirus scanning it, which prevents
            // replacing it on windows, and closed after 300 milliseconds
            var destinationStream = new FileStream(destinationPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite);
            var closeTask = Task.Run(async () =>
            {
                await Task.Delay(300);
                await destinationStream.DisposeAsync();
            });

            // act - move source over destination
            await FileHelper.Move(sourcePath, destinationPath, true, CancellationToken.None);
            await closeTask;

            // assert - destination is replaced with source and source doesn't exist
            Assert.False(File.Exists(sourcePath));
            Assert.Equal(sourceData, await File.ReadAllBytesAsync(destinationPath));
        }
        finally
        {
            File.Delete(sourcePath);
            File.Delete(destinationPath);
        }
    }

    [Fact]
    public async Task When_MovingFileThatDoesNotExist_Then_FileNotFoundExceptionIsThrown()
    {
        // arrange - source path that doesn't exist
        var sourcePath = $"{Guid.NewGuid()}.img";
        var destinationPath = $"{Guid.NewGuid()}.img";

        // act and assert - move throws file not found exception without retrying
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            FileHelper.Move(sourcePath, destinationPath, true, CancellationToken.None));
        Assert.False(File.Exists(destinationPath));
    }
}
