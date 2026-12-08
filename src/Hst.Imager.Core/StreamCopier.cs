namespace Hst.Imager.Core
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Threading;
    using System.Threading.Tasks;
    using Commands;
    using Extensions;
    using Helpers;
    using Hst.Core;

    public class StreamCopier : IDisposable
    {
        private readonly bool verify;
        private readonly int bufferSize;
        private readonly byte[] buffer;
        private readonly byte[] verifyBuffer;
        private readonly int retries;
        private readonly bool force;
        private readonly System.Timers.Timer timer;
        private DataProcessedEventArgs dataProcessedEventArgs;

        public event EventHandler<DataProcessedEventArgs> DataProcessed;
        public event EventHandler<IoErrorEventArgs> SrcError;
        public event EventHandler<IoErrorEventArgs> DestError;

        public StreamCopier(int bufferSize = 1024 * 1024, int retries = 0, bool force = false, bool verify = false)
        {
            this.verify = verify;
            this.bufferSize = bufferSize;
            buffer = new byte[this.bufferSize];
            verifyBuffer = new byte[this.bufferSize];
            this.retries = retries;
            this.force = force;
            timer = new System.Timers.Timer();
            timer.Enabled = true;
            timer.Interval = 1000;
            timer.Elapsed += SendDataProcessed;
            dataProcessedEventArgs = null;
        }
        
        /// <summary>
        /// Bytes processed by last copy. Set before copy returns, so it can be used to check bytes processed instead
        /// of data processed events, which timer thread can send after final data processed event.
        /// </summary>
        public long BytesProcessed { get; private set; }

        /// <summary>
        /// Send latest data processed, which is taken atomically, so it's only sent once.
        /// </summary>
        private void SendDataProcessed(object sender, EventArgs args)
        {
            var eventArgs = Interlocked.Exchange(ref dataProcessedEventArgs, null);
            if (eventArgs == null)
            {
                return;
            }

            DataProcessed?.Invoke(this, eventArgs);
        }

        /// <summary>
        /// Copy size bytes from source to destination. Size 0 copies until end of source stream, used for sources
        /// with unknown size, e.g. gzip compressed images, and data processed is reported as indeterminate.
        /// </summary>
        /// <param name="maxSize">Max size to copy, when size is 0. Copy fails, if source has more data than max size,
        /// e.g. when source is larger than destination. Max size 0 copies until end of source stream.</param>
        public async Task<Result> Copy(CancellationToken token, Stream source, Stream destination, long size,
            long sourceOffset = 0, long destinationOffset = 0, bool skipZeroFilled = false, long maxSize = 0)
        {
            var stopwatch = new Stopwatch();
            stopwatch.Start();

            if (source == destination)
            {
                if (size == 0)
                {
                    throw new IOException("Size can not be 0 when source and destination is the same");
                }

                if (!source.CanSeek)
                {
                    throw new IOException("Source stream does not support seek");
                }

                if (!destination.CanSeek)
                {
                    throw new IOException("Destination stream does not support seek");
                }
            }

            // copy right to left, if source and destination are the same,
            // destination offset is higher than source offset and
            // destination offset is less than source offset + size to copy
            var copyRightToLeft = source == destination &&
                destinationOffset > sourceOffset &&
                destinationOffset < sourceOffset + size;

            // zero filled data can only be skipped, if destination supports seek. otherwise skipped data is lost,
            // e.g. for compressed destinations like .gz and .zip that doesn't support seek
            skipZeroFilled = skipZeroFilled && destination.CanSeek;

            var startOffset = size < bufferSize ? 0 : size - this.bufferSize;

            var srcOffset = sourceOffset + (copyRightToLeft ? startOffset : 0);
            var destOffset = destinationOffset + (copyRightToLeft ? startOffset : 0);

            OnDataProcessed(size == 0, 0, 0, size, size, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 0);
            
            timer.Start();

            long bytesProcessed = 0;
            BytesProcessed = 0;
            var bytesRead = 0;
            bool endOfStream;
            do
            {
                if (token.IsCancellationRequested)
                {
                    return new Result<Error>(new Error("Cancelled"));
                }

                // limit copy to max size, when size is unknown
                var limit = size == 0 ? maxSize : size;

                if (size == 0 && maxSize > 0 && bytesProcessed >= maxSize)
                {
                    // fail, if source has more data than max size
                    if (source.CanSeek)
                    {
                        source.Seek(srcOffset, SeekOrigin.Begin);
                    }

                    if (await source.ReadAsync(this.buffer, 0, 1, token) > 0)
                    {
                        return new Result(new SourceSizeTooLargeError(maxSize,
                            $"Source is larger than max size {maxSize.FormatBytes()} ({maxSize} bytes)"));
                    }

                    break;
                }

                var readBytes = limit == 0
                    ? bufferSize
                    : Convert.ToInt32(bytesProcessed + bufferSize > limit ? limit - bytesProcessed : bufferSize);

                bool srcReadFailed;
                var srcRetry = 0;
                do
                {
                    try
                    {
                        if (source.CanSeek)
                        {
                            source.Seek(srcOffset, SeekOrigin.Begin);
                        }

                        bytesRead = await source.ReadAsync(this.buffer, 0, readBytes, token);
                        srcReadFailed = false;
                    }
                    catch (Exception e)
                    {
                        srcReadFailed = true;
                        if (!force && srcRetry >= retries)
                        {
                            throw;
                        }
                        
                        OnSrcError(srcOffset, readBytes, e.ToString());
                    }

                    srcRetry++;
                } while (srcReadFailed && srcRetry <= retries);
                
                // write if not skipping zero filled or if buffer is not zero filled
                if (!skipZeroFilled || !DataSectorReader.IsZeroFilled(this.buffer, 0, bytesRead))
                {
                    var writeBytes = size > 0 && bytesProcessed + bytesRead > size
                        ? (int)(size - (bytesProcessed + bytesRead))
                        : bytesRead;
                    
                    bool destWriteFailed;
                    var destRetry = 0;
                    do
                    {
                        try
                        {
                            if (destination.CanSeek)
                            {
                                destination.Seek(destOffset, SeekOrigin.Begin);
                            }

                            await destination.WriteAsync(buffer, 0, writeBytes, token);
                            destWriteFailed = false;
                                
                            if (verify && !await Verify(this.buffer, destination,
                                    destOffset, writeBytes, token))
                            {
                                OnDestError(destOffset, writeBytes, "Verify error");
                                destWriteFailed = true;
                            }
                        }
                        catch (Exception e)
                        {
                            destWriteFailed = true;
                            if (!force && destRetry >= retries)
                            {
                                throw;
                            }

                            OnDestError(destOffset, writeBytes, e.ToString());
                        }

                        destRetry++;
                    } while (destWriteFailed && destRetry <= retries);
                }

                bytesProcessed += bytesRead;
                var bytesRemaining = size == 0 ? 0 : size - bytesProcessed;
                var percentComplete = size == 0 || bytesProcessed == 0 ? 0 : Math.Round((double)100 / size * bytesProcessed, 1);
                var timeElapsed = stopwatch.Elapsed;
                var timeRemaining = size == 0 ? TimeSpan.Zero : TimeHelper.CalculateTimeRemaining(percentComplete, timeElapsed);
                var timeTotal = size == 0 ? TimeSpan.Zero : timeElapsed + timeRemaining;
                var bytesPerSecond = Convert.ToInt64(bytesProcessed / timeElapsed.TotalSeconds);

                var srcDecrementStep = srcOffset - bufferSize < sourceOffset ? srcOffset - sourceOffset : bufferSize;
                var srcIncrementStep = bytesRead;

                var destDecrementStep = destOffset - bufferSize < destinationOffset ? destOffset - destinationOffset : bufferSize;
                var destIncrementStep = bytesRead;

                srcOffset += copyRightToLeft ? -srcDecrementStep : srcIncrementStep;
                destOffset += copyRightToLeft ? -destDecrementStep : destIncrementStep;

                var indeterminate = size == 0;
                OnDataProcessed(indeterminate, percentComplete, bytesProcessed, bytesRemaining, size,
                    timeElapsed, timeRemaining, timeTotal, bytesPerSecond);

                endOfStream = size == 0 ? bytesRead == 0 : bytesRead == 0 || bytesProcessed >= size;
            } while (!endOfStream);

            timer.Stop();
            stopwatch.Stop();
            BytesProcessed = bytesProcessed;

            OnDataProcessed(size == 0, 100, bytesProcessed, 0, size, stopwatch.Elapsed, TimeSpan.Zero, stopwatch.Elapsed, 0);

            return new Result();
        }

        private async Task<bool> Verify(byte[] srcBytes, Stream destStream, long offset, int length, CancellationToken token)
        {
            destStream.Seek(offset, SeekOrigin.Begin);
            var verifyBytes = await destStream.ReadAsync(this.verifyBuffer, 0, length, token);

            if (verifyBytes != length)
            {
                return false;
            }

            for (var i = 0; i < verifyBytes; i++)
            {
                if (srcBytes[i] != this.verifyBuffer[i])
                {
                    return false;
                }
            }

            return true;
        }

        private void OnDataProcessed(bool indeterminate, double percentComplete, long bytesProcessed, long bytesRemaining, long bytesTotal,
            TimeSpan timeElapsed, TimeSpan timeRemaining, TimeSpan timeTotal, long bytesPerSecond)
        {
            Interlocked.Exchange(ref dataProcessedEventArgs, new DataProcessedEventArgs(indeterminate,
                percentComplete, bytesProcessed, bytesRemaining, bytesTotal, timeElapsed, timeRemaining, timeTotal,
                bytesPerSecond));
                        
            if (percentComplete >= 100)
            {
                SendDataProcessed(this, EventArgs.Empty);
            }
        }
        
        private void OnSrcError(long offset, int count, string errorMessage)
        {
            SrcError?.Invoke(this, new IoErrorEventArgs(new IoError(offset, count, errorMessage)));
        }
        
        private void OnDestError(long offset, int count, string errorMessage)
        {
            DestError?.Invoke(this, new IoErrorEventArgs(new IoError(offset, count, errorMessage)));
        }

        public void Dispose()
        {
            timer.Elapsed -= SendDataProcessed;
            timer.Stop();
            SendDataProcessed(this, EventArgs.Empty);
            timer?.Dispose();
        }
    }
}