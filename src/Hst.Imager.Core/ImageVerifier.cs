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

    public class ImageVerifier : IDisposable
    {
        private readonly int retries;
        private readonly bool force;
        private readonly int bufferSize;
        private readonly System.Timers.Timer timer;
        private DataProcessedEventArgs dataProcessedEventArgs;

        public event EventHandler<DataProcessedEventArgs> DataProcessed;
        public event EventHandler<IoErrorEventArgs> SrcError;
        public event EventHandler<IoErrorEventArgs> DestError;

        public ImageVerifier(int bufferSize = 1024 * 1024, int retries = 0, bool force = false)
        {
            this.bufferSize = bufferSize;
            this.retries = retries;
            this.force = force;
            timer = new System.Timers.Timer();
            timer.Enabled = true;
            timer.Interval = 1000;
            timer.Elapsed += SendDataProcessed;
            dataProcessedEventArgs = null;
        }

        /// <summary>
        /// Bytes processed by last verify. Set before verify returns, so it can be used to check bytes processed
        /// instead of data processed events, which timer thread can send after final data processed event.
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
        /// Verify size bytes of source and destination are equal. Size 0 verifies until end of source stream, used
        /// for sources with unknown size, e.g. gzip compressed images, and data processed is reported as indeterminate.
        /// </summary>
        /// <param name="maxSize">Max size to verify, when size is 0. Verify fails, if source has more data than
        /// max size, e.g. when source is larger than destination. Max size 0 verifies until end of source stream.</param>
        public async Task<Result> Verify(CancellationToken token, Stream source, long sourceOffset, Stream destination,
            long destinationOffset, long size, bool skipZeroFilled = false, long maxSize = 0)
        {
            var stopwatch = new Stopwatch();
            stopwatch.Start();

            if (source.CanSeek)
            {
                source.Seek(sourceOffset, SeekOrigin.Begin);
            }

            if (destination.CanSeek)
            {
                destination.Seek(destinationOffset, SeekOrigin.Begin);
            }

            OnDataProcessed(size == 0, 0, 0, size, size, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 0);
            
            timer.Start();
            
            var srcBuffer = new byte[bufferSize];
            var destBuffer = new byte[bufferSize];

            long bytesProcessed = 0;
            BytesProcessed = 0;
            var srcBytesRead = 0;
            bool endOfStream;
            do
            {
                if (token.IsCancellationRequested)
                {
                    return new Result<Error>(new Error("Cancelled"));
                }

                // limit verify to max size, when size is unknown
                var limit = size == 0 ? maxSize : size;

                if (size == 0 && maxSize > 0 && bytesProcessed >= maxSize)
                {
                    // fail, if source has more data than max size
                    if (source.CanSeek)
                    {
                        source.Seek(sourceOffset, SeekOrigin.Begin);
                    }

                    if (await source.ReadAsync(srcBuffer, 0, 1, token) > 0)
                    {
                        return new Result(new SourceSizeTooLargeError(maxSize,
                            $"Source is larger than max size {maxSize.FormatBytes()} ({maxSize} bytes)"));
                    }

                    break;
                }

                var verifyBytes = limit == 0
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
                            source.Seek(sourceOffset, SeekOrigin.Begin);
                        }

                        srcBytesRead = await source.ReadAsync(srcBuffer, 0, verifyBytes, token);
                        srcReadFailed = false;
                    }
                    catch (Exception e)
                    {
                        srcReadFailed = true;
                        if (!force && srcRetry >= retries)
                        {
                            throw;
                        }
                        
                        OnSrcError(bytesProcessed, verifyBytes, e.ToString());
                    }

                    srcRetry++;
                } while (srcReadFailed && srcRetry <= retries);

                bool destReadFailed;
                var destBytesRead = 0;
                var destRetry = retries;
                do
                {
                    try
                    {
                        if (destination.CanSeek)
                        {
                            destination.Seek(destinationOffset, SeekOrigin.Begin);
                        }

                        destBytesRead = await destination.ReadAsync(destBuffer, 0, verifyBytes, token);
                        destReadFailed = false;
                    }
                    catch (Exception e)
                    {
                        destReadFailed = true;
                        if (!force && destRetry >= retries)
                        {
                            throw;
                        }

                        OnDestError(bytesProcessed, verifyBytes, e.ToString());
                    }

                    destRetry++;
                } while (destReadFailed && destRetry <= retries);
                
                if (size == 0)
                {
                    // end of source stream, when size is unknown
                    if (srcBytesRead == 0)
                    {
                        break;
                    }

                    // fail, if destination has less data than source
                    if (destBytesRead < srcBytesRead)
                    {
                        return new Result(new SizeNotEqualError(bytesProcessed + destBytesRead,
                            bytesProcessed + destBytesRead, bytesProcessed + srcBytesRead));
                    }

                    verifyBytes = srcBytesRead;
                }
                else
                {
                    if (size < bufferSize)
                    {
                        verifyBytes = (int)size;
                    }

                    if (srcBytesRead != destBytesRead)
                    {
                        var minBytesRead = Math.Min(srcBytesRead, destBytesRead);
                        verifyBytes = Math.Min(minBytesRead, verifyBytes);
                    }

                    if (verifyBytes < bufferSize && bytesProcessed + verifyBytes != size)
                    {
                        return new Result(new SizeNotEqualError(bytesProcessed, bytesProcessed + verifyBytes, size));
                    }
                }

                // compare, if not skipping zero filled or if src buffer is not zero filled.
                // skip zero filled doesn't apply to dest buffer.
                if (!skipZeroFilled ||
                    !DataSectorReader.IsZeroFilled(srcBuffer, 0, verifyBytes))
                {
                    for (var i = 0; i < verifyBytes; i++)
                    {
                        if (srcBuffer[i] == destBuffer[i])
                        {
                            continue;
                        }

                        return new Result(new ByteNotEqualError(bytesProcessed + i, srcBuffer[i], destBuffer[i]));
                    }
                }

                bytesProcessed += verifyBytes;
                var bytesRemaining = size == 0 ? 0 : size - bytesProcessed;
                var percentComplete = size == 0 || bytesProcessed == 0 ? 0 : Math.Round((double)100 / size * bytesProcessed, 1);
                var timeElapsed = stopwatch.Elapsed;
                var timeRemaining = size == 0 ? TimeSpan.Zero : TimeHelper.CalculateTimeRemaining(percentComplete, timeElapsed);
                var timeTotal = size == 0 ? TimeSpan.Zero : timeElapsed + timeRemaining;
                var bytesPerSecond = Convert.ToInt64(bytesProcessed / timeElapsed.TotalSeconds);

                sourceOffset += srcBytesRead;
                destinationOffset += srcBytesRead;
                
                var indeterminate = size == 0;
                OnDataProcessed(indeterminate, percentComplete, bytesProcessed, bytesRemaining, size,
                    timeElapsed, timeRemaining, timeTotal, bytesPerSecond);
                endOfStream = srcBytesRead == 0 || (size > 0 && bytesProcessed >= size);
            } while (!endOfStream);

            timer.Stop();
            stopwatch.Stop();
            BytesProcessed = bytesProcessed;

            OnDataProcessed(size == 0, 100, bytesProcessed, 0, bytesProcessed, stopwatch.Elapsed, TimeSpan.Zero, stopwatch.Elapsed, 0);
            
            return new Result();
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