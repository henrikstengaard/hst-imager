using Hst.Imager.Core.Commands.FsCommands;
using Hst.Imager.Core.Commands.GptCommands;
using Hst.Imager.Core.Helpers;

namespace Hst.Imager.ConsoleApp
{
    using System;
    using System.Collections.Generic;
    using System.CommandLine;
    using System.CommandLine.Parsing;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Threading.Tasks;
    using Core;
    using Core.Commands;
    using Core.Commands.FsCommands;
    using Core.Extensions;
    using Core.Models;
    using Hst.Core;
    using Core.Commands.MbrCommands;
    using Core.Commands.PartitionCommands;
    using Core.Commands.RdbCommands;
    using Core.Commands.RecoveryCommands;
    using Hst.Amiga.RigidDiskBlocks.Recovery;
    using Core.UaeMetadatas;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Logging;
    using Presenters;
    using Serilog;

    public static class CommandHandler
    {
        private static readonly ServiceProvider ServiceProvider = new ServiceCollection()
            .AddLogging(loggingBuilder => loggingBuilder.AddSerilog(dispose: true))
            .BuildServiceProvider();

        private static readonly IList<IoError> SrcIoErrors = new List<IoError>();
        private static readonly IList<IoError> DestIoErrors = new List<IoError>();

        private static ILogger<T> GetLogger<T>()
        {
            var loggerFactory = ServiceProvider.GetService<ILoggerFactory>();
            return loggerFactory.CreateLogger<T>();
        }

        private static bool _commandLoggerSubscribed;

        private static ICommandHelper GetCommandHelper(bool useCache = false)
        {
            var commandHelper = new CommandHelper(GetLogger<CommandHelper>(), User.IsAdministrator,
                AppState.Instance.Settings.SparseFiles,
                AppState.Instance.Settings.UseCache && useCache, AppState.Instance.Settings.CacheType);

            commandHelper.DebugMessage += (_, message) => { Log.Logger.Debug(message); };
            commandHelper.WarningMessage += (_, message) => { Log.Logger.Warning(message); };
            commandHelper.InformationMessage += (_, message) => { Log.Logger.Information(message); };
            commandHelper.DataProcessed += async (sender, args) => await WriteProcessMessage(sender, args);

            SubscribeCommandLogger();

            return commandHelper;
        }

        /// <summary>
        /// Subscribe to command logger once, as it's a singleton and scripts run multiple commands in same process.
        /// </summary>
        private static void SubscribeCommandLogger()
        {
            if (_commandLoggerSubscribed)
            {
                return;
            }

            _commandLoggerSubscribed = true;
            CommandLogger.Instance.DebugMessage += (_, message) => { Log.Logger.Debug(message); };
            CommandLogger.Instance.WarningMessage += (_, message) => { Log.Logger.Warning(message); };
            CommandLogger.Instance.InformationMessage += (_, message) => { Log.Logger.Information(message); };
            CommandLogger.Instance.DataProcessed += async (sender, args) => await WriteProcessMessage(sender, args);
        }

        private static async Task<IEnumerable<IPhysicalDrive>> GetPhysicalDrives()
        {
            if (!User.IsAdministrator)
            {
                return new List<IPhysicalDrive>();
            }

            var physicalDriveManager = new PhysicalDriveManagerFactory(ServiceProvider.GetService<ILoggerFactory>())
                .Create();
            return (await physicalDriveManager.GetPhysicalDrives(AppState.Instance.Settings.AllPhysicalDrives)).ToList();
        }

        private static readonly Regex IntRegex =
            new("^(\\d+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex HexRegex =
            new("^0x([\\da-f])+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static uint? ParseHexOrIntegerValue(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }
            
            if (HexRegex.IsMatch(value))
            {
                return Convert.ToUInt32(value, 16);
            }

            if (IntRegex.IsMatch(value) && uint.TryParse(value, out var uintValue))
            {
                return uintValue;
            }
            
            throw new ArgumentException("Invalid hex or integer value", nameof(value));
        }
        
        private static readonly Regex SizeUnitRegex =
            new("^(\\d+)([\\.]{1}\\d+)?(kb|mb|gb|tb|%)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static Size ParseSize(string size)
        {
            if (string.IsNullOrWhiteSpace(size) || size.Equals("*"))
            {
                return new Size();
            }

            var sizeUnitMatch = SizeUnitRegex.Match(size);

            if (!sizeUnitMatch.Success)
            {
                throw new ArgumentException("Invalid size", nameof(size));
            }

            if (!double.TryParse(string.Concat(sizeUnitMatch.Groups[1].Value, sizeUnitMatch.Groups[2].Value),
                    NumberStyles.Any, CultureInfo.InvariantCulture, out var sizeValue))
            {
                throw new ArgumentException("Invalid size", nameof(size));
            }

            return sizeUnitMatch.Groups[3].Value.ToLower() switch
            {
                "" => new Size(sizeValue, Unit.Bytes),
                "%" => new Size(sizeValue, Unit.Percent),
                "kb" => new Size(sizeValue * 1024, Unit.Bytes),
                "mb" => new Size(sizeValue * (long)Math.Pow(1024, 2), Unit.Bytes),
                "gb" => new Size(sizeValue * (long)Math.Pow(1024, 3), Unit.Bytes),
                "tb" => new Size(sizeValue * (long)Math.Pow(1024, 4), Unit.Bytes),
                _ => throw new ArgumentException("Invalid size", nameof(size))
            };
        }

        /// <summary>
        /// Parse cluster size in bytes, e.g. 4096 or 32kb. Empty or auto returns 0 for optimal cluster size.
        /// </summary>
        private static int ParseClusterSize(string clusterSize)
        {
            if (string.IsNullOrWhiteSpace(clusterSize) || clusterSize.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            Size size;
            try
            {
                size = ParseSize(clusterSize);
            }
            catch (ArgumentException)
            {
                throw new ArgumentException("Invalid cluster size", nameof(clusterSize));
            }

            if (size.Unit != Unit.Bytes || size.Value < 0 || size.Value > int.MaxValue || size.Value % 1 != 0)
            {
                throw new ArgumentException("Invalid cluster size", nameof(clusterSize));
            }

            return (int)size.Value;
        }

        private static async Task Execute(CommandBase command)
        {
            command.DebugMessage += (_, message) => { Log.Logger.Debug(message); };
            command.WarningMessage += (_, message) => { Log.Logger.Warning(message); };
            command.InformationMessage += (_, message) => { Log.Logger.Information(message); };
            command.DataProcessed += async (sender, args) => await WriteProcessMessage(sender, args);

            var cancellationTokenSource = new CancellationTokenSource();
            Result result = null;
            try
            {
                result = await command.Execute(cancellationTokenSource.Token);
            }
            catch (Exception e)
            {
                Log.Logger.Error(e, $"Failed to execute command '{command.GetType()}'");
                Environment.Exit(1);
            }

            if (result.IsFaulted)
            {
                Log.Logger.Error($"{result.Error}");
                Environment.Exit(1);
            }

            Log.Logger.Information("Done");
        }

        public static Task SettingsList()
        {
            Log.Logger.Information(SettingsPresenter.PresentSettings(AppState.Instance.Settings));

            return Task.CompletedTask;
        }

        public static async Task SettingsUpdate(bool? allPhysicalDrives, int? retries, bool? force, bool? verify,
            bool? skipUnusedSectors, bool? useCache, CacheType? cacheType, bool? sparseFiles)
        {
            var settingsUpdated = false;
            
            if (allPhysicalDrives.HasValue)
            {
                AppState.Instance.Settings.AllPhysicalDrives = allPhysicalDrives.Value;
                settingsUpdated = true;
            }

            if (retries.HasValue)
            {
                AppState.Instance.Settings.Retries = retries.Value;
                settingsUpdated = true;
            }

            if (force.HasValue)
            {
                AppState.Instance.Settings.Force = force.Value;
                settingsUpdated = true;
            }

            if (verify.HasValue)
            {
                AppState.Instance.Settings.Verify = verify.Value;
                settingsUpdated = true;
            }

            if (skipUnusedSectors.HasValue)
            {
                AppState.Instance.Settings.SkipUnusedSectors = skipUnusedSectors.Value;
                settingsUpdated = true;
            }

            if (useCache.HasValue)
            {
                AppState.Instance.Settings.UseCache = useCache.Value;
                settingsUpdated = true;
            }

            if (cacheType.HasValue)
            {
                AppState.Instance.Settings.CacheType = cacheType.Value;
                settingsUpdated = true;
            }

            if (sparseFiles.HasValue)
            {
                AppState.Instance.Settings.SparseFiles = sparseFiles.Value;
                settingsUpdated = true;
            }

            Log.Logger.Information(SettingsPresenter.PresentSettings(AppState.Instance.Settings));
            
            if (!settingsUpdated)
            {
                return;
            }

            var appDataPath = ApplicationDataHelper.GetApplicationDataDir(Core.Models.Constants.AppName);
            await ApplicationDataHelper.WriteSettings(appDataPath, Core.Models.Constants.AppName, AppState.Instance.Settings);
        }

        public static async Task Script(string path)
        {
            var lines = await File.ReadAllLinesAsync(path);
            var scriptLines = lines.Where(x => !string.IsNullOrWhiteSpace(x) && !x.Trim().StartsWith("#"))
                .Select(CommandLineParser.SplitCommandLine).ToList();

            var rootCommand = CommandFactory.CreateRootCommand();
            foreach (var scriptLine in scriptLines)
            {
                var args = scriptLine.ToArray();

                Log.Logger.Information($"[CMD] {string.Join(" ", args)}");

                if (await rootCommand.Parse(args).InvokeAsync(new InvocationConfiguration()) != 0)
                {
                    Environment.Exit(1);
                }
            }
        }

        public static async Task Info(string path, bool showUnallocated)
        {
            using var commandHelper = GetCommandHelper();
            var command = new InfoCommand(GetLogger<InfoCommand>(), commandHelper, await GetPhysicalDrives(), path, 
                false);
            command.DiskInfoRead += (_, args) =>
            {
                Log.Logger.Information(InfoPresenter.PresentInfo(args.MediaInfo.DiskInfo, showUnallocated));
            };
            await Execute(command);
        }

        public static async Task List()
        {
            using var commandHelper = GetCommandHelper();
            var command = new ListCommand(GetLogger<ListCommand>(), commandHelper, await GetPhysicalDrives());
            command.ListRead += (_, args) => { Log.Logger.Information(InfoPresenter.PresentInfo(args.MediaInfos)); };
            await Execute(command);
        }

        public static async Task Transfer(string sourcePath, string destinationPath, string size, bool verify,
            long? srcStart, long? destStart)
        {
            SrcIoErrors.Clear();
            DestIoErrors.Clear();
            using var commandHelper = GetCommandHelper();
            var command = new TransferCommand(commandHelper, sourcePath,
                destinationPath, ParseSize(size), verify, srcStart, destStart,
                AppState.Instance.Settings.SparseFiles);
            command.SrcError += (_, args) => SrcIoErrors.Add(args.IoError);
            command.DestError += (_, args) => DestIoErrors.Add(args.IoError);
            await Execute(command);
            WriteIoErrors("Source", SrcIoErrors);
            WriteIoErrors("Destination", DestIoErrors);
        }

        public static async Task Optimize(string path, string size, PartitionTable? partitionTable, bool compact,
            bool fileSystems)
        {
            using var commandHelper = GetCommandHelper();
            var command = new OptimizeCommand(commandHelper, path, ParseSize(size),
                partitionTable, compact, fileSystems);
            await Execute(command);
        }

        public static async Task Read(string sourcePath, string destinationPath, string size, int? retries, bool? verify,
            bool? force, long? start)
        {
            SrcIoErrors.Clear();
            DestIoErrors.Clear();
            using var commandHelper = GetCommandHelper();
            var command = new ReadCommand(GetLogger<ReadCommand>(), commandHelper, await GetPhysicalDrives(),
                sourcePath,
                destinationPath,
                ParseSize(size),
                retries ?? AppState.Instance.Settings.Retries,
                verify ?? AppState.Instance.Settings.Verify,
                force ?? AppState.Instance.Settings.Force,
                start,
                AppState.Instance.Settings.SparseFiles);
            command.SrcError += (_, args) => SrcIoErrors.Add(args.IoError);
            command.DestError += (_, args) => DestIoErrors.Add(args.IoError);
            await Execute(command);
            WriteIoErrors("Source", SrcIoErrors);
            WriteIoErrors("Destination", DestIoErrors);

        }

        public static async Task Compare(string sourcePath, string destinationPath, long? srcStartOffset,
            long? destStartOffset, string size, bool? skipUnusedSectors, int? retries, bool? force)
        {
            SrcIoErrors.Clear();
            DestIoErrors.Clear();
            using var commandHelper = GetCommandHelper();
            var command = new CompareCommand(GetLogger<CompareCommand>(), commandHelper, await GetPhysicalDrives(),
                sourcePath,
                srcStartOffset ?? 0,
                destinationPath,
                destStartOffset ?? 0,
                ParseSize(size),
                retries ?? AppState.Instance.Settings.Retries,
                force ?? AppState.Instance.Settings.Force,
                skipUnusedSectors ?? AppState.Instance.Settings.SkipUnusedSectors);
            command.SrcError += (_, args) => SrcIoErrors.Add(args.IoError);
            command.DestError += (_, args) => DestIoErrors.Add(args.IoError);
            await Execute(command);
            WriteIoErrors("Source", SrcIoErrors);
            WriteIoErrors("Destination", DestIoErrors);
        }

        public static async Task Write(string sourcePath, string destinationPath, string size, int? retries, bool? verify,
            bool? force, bool? skipUnusedSectors, long? start)
        {
            SrcIoErrors.Clear();
            DestIoErrors.Clear();
            using var commandHelper = GetCommandHelper();
            var command = new WriteCommand(GetLogger<WriteCommand>(), commandHelper, await GetPhysicalDrives(),
                sourcePath,
                destinationPath, ParseSize(size),
                retries ?? AppState.Instance.Settings.Retries,
                verify ?? AppState.Instance.Settings.Verify,
                force ?? AppState.Instance.Settings.Force,
                skipUnusedSectors ?? AppState.Instance.Settings.SkipUnusedSectors,
                start);
            command.SrcError += (_, args) => SrcIoErrors.Add(args.IoError);
            command.DestError += (_, args) => DestIoErrors.Add(args.IoError);
            await Execute(command);
            WriteIoErrors("Source", SrcIoErrors);
            WriteIoErrors("Destination", DestIoErrors);
        }

        public static async Task Blank(string path, string size, bool compatibleSize)
        {
            Log.Logger.Warning("The 'blank' command is obsolete and will be removed in a future release. Use 'create disk' instead.");
            await CreateDisk(path, size, compatibleSize);
        }

        public static async Task CreateDisk(string path, string size, bool compatibleSize)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new CreateDiskCommand(GetLogger<CreateDiskCommand>(), commandHelper, path, ParseSize(size),
                compatibleSize));
        }

        public static async Task Format(string path, FormatType formatType, string fileSystem,
            string fileSystemPath, string size, string maxPartitionSize, bool useExperimental,
            bool kickstart31, string clusterSize)
        {
            if (IsPfs3Format(formatType, fileSystem) && string.IsNullOrWhiteSpace(fileSystemPath))
            {
                fileSystemPath = GetFileSystemDownloadPath("PFS3", "pfs3aio", FormatCommand.Pfs3AioLhaUrl);
            }

            if (IsSmartFileSystemFormat(formatType, fileSystem) && string.IsNullOrWhiteSpace(fileSystemPath))
            {
                fileSystemPath = GetFileSystemDownloadPath("SFS", "SmartFilesystem", FormatCommand.SmartFileSystemLhaUrl);
            }

            using var commandHelper = GetCommandHelper();
            await Execute(new FormatCommand(GetLogger<FormatCommand>(),
                ServiceProvider.GetService<ILoggerFactory>(),
                commandHelper, await GetPhysicalDrives(), path,
                formatType, fileSystem, fileSystemPath,
                AppState.Instance.AppPath, ParseSize(size), ParseSize(maxPartitionSize), useExperimental,
                kickstart31, ParseClusterSize(clusterSize)));
        }

        private static bool IsRdbFormatType(FormatType formatType) =>
            formatType is FormatType.Rdb or FormatType.PiStorm or FormatType.PiStormMbr or FormatType.PiStormGpt;

        private static bool IsPfs3Format(FormatType formatType, string fileSystem) =>
            IsRdbFormatType(formatType) &&
            (string.Equals(fileSystem, "pfs3", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(fileSystem, "pds3", StringComparison.OrdinalIgnoreCase));

        private static bool IsSmartFileSystemFormat(FormatType formatType, string fileSystem) =>
            IsRdbFormatType(formatType) &&
            string.Equals(fileSystem, "sfs0", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Get path to file system file to download. Uses previously downloaded file, if it exists.
        /// Otherwise the user is asked before downloading file system from url.
        /// </summary>
        /// <param name="dosType">Dos type requiring file system, e.g. PFS3.</param>
        /// <param name="fileSystemName">Name of file system, e.g. pfs3aio.</param>
        /// <param name="url">Url to download file system from.</param>
        /// <returns>Path or url to file system file, null if user declined download.</returns>
        private static string GetFileSystemDownloadPath(string dosType, string fileSystemName, string url)
        {
            var downloadedPath = Path.Combine(AppState.Instance.AppPath, Path.GetFileName(url));
            if (File.Exists(downloadedPath))
            {
                return downloadedPath;
            }

            if (Console.IsInputRedirected)
            {
                return null;
            }

            Console.Write($"{dosType} file system requires {fileSystemName}. Download {fileSystemName} from '{url}'? [y/N] ");
            var answer = Console.ReadLine();

            return string.Equals(answer?.Trim(), "y", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(answer?.Trim(), "yes", StringComparison.OrdinalIgnoreCase)
                ? url
                : null;
        }

        public static async Task GptInfo(string path, bool showUnallocated)
        {
            using var commandHelper = GetCommandHelper();
            var command = new GptInfoCommand(GetLogger<GptInfoCommand>(), commandHelper,
                await GetPhysicalDrives(), path);
            command.GptInfoRead += (_, args) =>
            {
                Log.Logger.Information(GuidPartitionTablePresenter.Present(args.MediaInfo, showUnallocated));
            };
            await Execute(command);
        }

        public static async Task GptInit(string path)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new GptInitCommand(GetLogger<GptInitCommand>(), commandHelper,
                await GetPhysicalDrives(), path));
        }

        public static async Task GptPartAdd(string path, string type, string name, string size, long? startSector)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new GptPartAddCommand(GetLogger<GptPartAddCommand>(), commandHelper,
                await GetPhysicalDrives(), path, type, name, ParseSize(size), startSector, null));
        }

        public static async Task GptPartDel(string path, int partitionNumber)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new GptPartDelCommand(GetLogger<GptPartDelCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber));
        }

        public static async Task GptPartFormat(string path, int partitionNumber, GptPartType type, string name,
            string clusterSize)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new GptPartFormatCommand(GetLogger<GptPartFormatCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber, type, name, ParseClusterSize(clusterSize)));
        }

        public static async Task MbrInfo(string path, bool showUnallocated)
        {
            using var commandHelper = GetCommandHelper();
            var command = new MbrInfoCommand(GetLogger<MbrInfoCommand>(), commandHelper,
                await GetPhysicalDrives(), path);
            command.MbrInfoRead += (_, args) =>
            {
                Log.Logger.Information(MasterBootRecordPresenter.Present(args.MediaInfo, showUnallocated));
            };
            await Execute(command);
        }

        public static async Task MbrInit(string path)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new MbrInitCommand(GetLogger<MbrInitCommand>(), commandHelper,
                await GetPhysicalDrives(), path));
        }

        public static async Task PartMove(PartitionTableType tableType, string path, int partitionNumber,
            long startSector)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new PartMoveCommand(GetLogger<PartMoveCommand>(), commandHelper,
                await GetPhysicalDrives(), tableType, path, partitionNumber, startSector));
        }

        public static async Task PartResize(PartitionTableType tableType, string path, int partitionNumber,
            string size, long? startSector, bool dryRun)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new PartResizeCommand(GetLogger<PartResizeCommand>(), commandHelper,
                await GetPhysicalDrives(), tableType, path, partitionNumber, ParseSize(size), startSector, dryRun));
        }

        public static async Task PartMinSize(PartitionTableType tableType, string path, int partitionNumber)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new PartMinSizeCommand(GetLogger<PartMinSizeCommand>(), commandHelper,
                await GetPhysicalDrives(), tableType, path, partitionNumber));
        }

        public static async Task PartLabel(PartitionTableType tableType, string path, int partitionNumber, string name)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new PartLabelCommand(GetLogger<PartLabelCommand>(), commandHelper,
                await GetPhysicalDrives(), tableType, path, partitionNumber, name));
        }

        public static async Task MbrPartAdd(string path, string type, string size, long? startSector, bool active)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new MbrPartAddCommand(GetLogger<MbrPartAddCommand>(), commandHelper,
                await GetPhysicalDrives(), path, type, ParseSize(size), startSector, null, active));
        }

        public static async Task MbrPartDel(string path, int partitionNumber)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new MbrPartDelCommand(GetLogger<MbrPartDelCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber));
        }

        public static async Task MbrPartFormat(string path, int partitionNumber, string name, string fileSystem,
            string clusterSize)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new MbrPartFormatCommand(GetLogger<MbrPartFormatCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber, name, fileSystem, ParseClusterSize(clusterSize)));
        }

        public static async Task MbrPartExport(string sourcePath, string partition, string destinationPath)
        {
            using var commandHelper = GetCommandHelper();
            var command = new MbrPartExportCommand(GetLogger<MbrPartExportCommand>(), commandHelper,
                await GetPhysicalDrives(), sourcePath, partition, destinationPath);
            await Execute(command);
        }

        public static async Task MbrPartImport(string sourcePath, string destinationPath, string partition)
        {
            using var commandHelper = GetCommandHelper();
            var command = new MbrPartImportCommand(GetLogger<MbrPartImportCommand>(), commandHelper,
                await GetPhysicalDrives(), sourcePath, destinationPath, partition);
            await Execute(command);
        }

        public static async Task MbrPartClone(string srcPath, int srcPartitionNumber, string destPath,
            int destPartitionNumber)
        {
            using var commandHelper = GetCommandHelper();
            var command = new MbrPartCloneCommand(GetLogger<MbrPartCloneCommand>(), commandHelper,
                await GetPhysicalDrives(), srcPath, srcPartitionNumber, destPath, destPartitionNumber);
            await Execute(command);
        }

        public static async Task RdbInfo(string path, bool showUnallocated)
        {
            using var commandHelper = GetCommandHelper();
            var command = new RdbInfoCommand(GetLogger<RdbInfoCommand>(), commandHelper,
                await GetPhysicalDrives(), path);
            command.RdbInfoRead += (_, args) =>
            {
                Log.Logger.Information(RigidDiskBlockPresenter.Present(args.MediaInfo, showUnallocated));
            };
            await Execute(command);
        }

        public static async Task RdbInit(string path, string size, string name, string chs, int rdbBlockLo)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbInitCommand(GetLogger<RdbInitCommand>(), commandHelper,
                await GetPhysicalDrives(), path, name, ParseSize(size), chs, rdbBlockLo));
        }

        public static async Task RdbResize(string path, string size)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbResizeCommand(GetLogger<RdbResizeCommand>(), commandHelper,
                await GetPhysicalDrives(), path, ParseSize(size)));
        }

        public static async Task RdbUpdate(string path, uint? flags, uint? hostId, string diskProduct,
            string diskRevision, string diskVendor)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbUpdateCommand(GetLogger<RdbUpdateCommand>(), commandHelper,
                await GetPhysicalDrives(), path, flags, hostId, diskProduct, diskRevision, diskVendor));
        }

        public static async Task RdbBackup(string path, string backupPath)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbBackupCommand(GetLogger<RdbBackupCommand>(), commandHelper,
                await GetPhysicalDrives(), path, backupPath));
        }

        public static async Task RdbRestore(string backupPath, string path)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbRestoreCommand(GetLogger<RdbRestoreCommand>(), commandHelper,
                await GetPhysicalDrives(), backupPath, path));
        }

        public static async Task RdbFsAdd(string path, string fileSystemPath, string dosType, string fileSystemName,
            int? version, int? revision)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbFsAddCommand(GetLogger<RdbFsAddCommand>(), commandHelper,
                await GetPhysicalDrives(), path, fileSystemPath, dosType, fileSystemName, version, revision));
        }

        public static async Task RdbFsDel(string path, int fileSystemNumber)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbFsDelCommand(GetLogger<RdbFsDelCommand>(), commandHelper,
                await GetPhysicalDrives(), path, fileSystemNumber));
        }

        public static async Task RdbFsImport(string path, string fileSystemPath, string dosType, string fileSystemName)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbFsImportCommand(GetLogger<RdbFsImportCommand>(), commandHelper,
                await GetPhysicalDrives(), path, fileSystemPath, dosType, fileSystemName, AppState.Instance.AppPath));
        }

        public static async Task RdbFsExport(string path, int fileSystemNumber, string fileSystemPath)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbFsExportCommand(GetLogger<RdbFsExportCommand>(), commandHelper,
                await GetPhysicalDrives(), path, fileSystemNumber, fileSystemPath));
        }

        public static async Task RdbFsUpdate(string path, int fileSystemNumber, string dosType, string fileSystemName,
            string fileSystemPath, int? version, int? revision)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbFsUpdateCommand(GetLogger<RdbFsUpdateCommand>(), commandHelper,
                await GetPhysicalDrives(), path, fileSystemNumber, dosType, fileSystemName, fileSystemPath, version,
                revision));
        }

        public static async Task RdbPartAdd(string path, string name, string dosType, string size, uint? reserved,
            uint? preAlloc, uint? buffers, string maxTransfer, string mask, bool noMount, bool bootable, int? priority,
            int? fileSystemBlockSize, bool useExperimental, uint? startCylinder)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbPartAddCommand(GetLogger<RdbPartAddCommand>(), commandHelper,
                await GetPhysicalDrives(), path, name, dosType, ParseSize(size), reserved, preAlloc, buffers,
                ParseHexOrIntegerValue(maxTransfer), ParseHexOrIntegerValue(mask), noMount, bootable, priority,
                fileSystemBlockSize, useExperimental, startCylinder));
        }

        public static async Task RdbPartUpdate(string path, int partitionNumber, string name, string dosType,
            int? reserved,
            int? preAlloc, int? buffers, string maxTransfer, string mask, bool? noMount, bool? bootable,
            int? bootPriority, int? fileSystemBlockSize)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbPartUpdateCommand(GetLogger<RdbPartUpdateCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber, name, dosType, reserved, preAlloc, buffers,
                ParseHexOrIntegerValue(maxTransfer), ParseHexOrIntegerValue(mask), noMount, bootable, bootPriority,
                fileSystemBlockSize));
        }

        public static async Task RdbPartDel(string path, int partitionNumber)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbPartDelCommand(GetLogger<RdbPartDelCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber));
        }

        public static async Task RdbPartCopy(string sourcePath, int partitionNumber, string destinationPath,
            string name, string dosType)
        {
            using var commandHelper = GetCommandHelper();
            var command = new RdbPartCopyCommand(GetLogger<RdbPartCopyCommand>(), commandHelper,
                await GetPhysicalDrives(), sourcePath, partitionNumber, destinationPath, name, dosType);
            await Execute(command);
        }

        public static async Task RdbPartExport(string sourcePath, int partitionNumber, string destinationPath)
        {
            using var commandHelper = GetCommandHelper();
            var command = new RdbPartExportCommand(GetLogger<RdbPartExportCommand>(), commandHelper,
                await GetPhysicalDrives(), sourcePath, partitionNumber, destinationPath);
            await Execute(command);
        }

        public static async Task RdbPartImport(string sourcePath, string destinationPath,
            string name, string dosType, int fileSystemBlockSize, bool bootable)
        {
            using var commandHelper = GetCommandHelper();
            var command = new RdbPartImportCommand(GetLogger<RdbPartImportCommand>(), commandHelper,
                await GetPhysicalDrives(), sourcePath, destinationPath, name, dosType, fileSystemBlockSize, bootable);
            await Execute(command);
        }

        public static async Task RdbPartFormat(string path, int partitionNumber, string name, bool nonRdb, string chs,
            string dosType)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbPartFormatCommand(GetLogger<RdbPartFormatCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber, name, nonRdb, chs, dosType));
        }

        public static async Task RdbPartKill(string path, int partitionNumber, string hexBootBytes)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbPartKillCommand(GetLogger<RdbPartKillCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber, hexBootBytes));
        }

        public static async Task RdbPartMove(string path, int partitionNumber, uint startCylinder)
        {
            using var commandHelper = GetCommandHelper();
            var command = new RdbPartMoveCommand(GetLogger<RdbPartMoveCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber, startCylinder);
            await Execute(command);
        }

        public static async Task RdbPartResize(string path, int partitionNumber, string size, uint? startCylinder,
            bool useExperimental, bool dryRun)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbPartResizeCommand(GetLogger<RdbPartResizeCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber, ParseSize(size), startCylinder, useExperimental,
                dryRun));
        }

        public static async Task RdbPartMinSize(string path, int partitionNumber)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbPartMinSizeCommand(GetLogger<RdbPartMinSizeCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber));
        }

        public static async Task RdbPartLabel(string path, int partitionNumber, string name)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new RdbPartLabelCommand(GetLogger<RdbPartLabelCommand>(), commandHelper,
                await GetPhysicalDrives(), path, partitionNumber, name));
        }

        public static async Task BlockRead(string path, string outputPath, int blockSize, bool used, long? start, long? end)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new BlockReadCommand(GetLogger<BlockReadCommand>(), commandHelper,
                await GetPhysicalDrives(), path, outputPath, blockSize, used, start, end));
        }

        public static async Task BlockView(string path, int blockSize, long? start)
        {
            using var commandHelper = GetCommandHelper();
            await Execute(new BlockViewCommand(GetLogger<BlockViewCommand>(), commandHelper,
                await GetPhysicalDrives(), path, blockSize, start));
        }
        
        public static async Task FsDir(string path, bool recursive, UaeMetadata uaeMetadata, AttributesMode attributesMode,
            FormatEnum format)
        {
            using var commandHelper = GetCommandHelper(useCache: true);
            var command = new FsDirCommand(GetLogger<FsDirCommand>(), commandHelper,
                await GetPhysicalDrives(), path, recursive, uaeMetadata: uaeMetadata);
            command.EntriesRead += (_, args) =>
            {
                Console.Write(EntriesPresenter.PresentEntries(args.EntriesInfo, attributesMode, format));
            };
            await Execute(command);
        }

        public static async Task FsMkDir(string path)
        {
            using var commandHelper = GetCommandHelper(useCache: true);
            var command = new FsMkDirCommand(commandHelper, await GetPhysicalDrives(), path);
            await Execute(command);
        }

        public static async Task FsDelete(string path)
        {
            using var commandHelper = GetCommandHelper(useCache: true);
            var command = new FsDelCommand(commandHelper, await GetPhysicalDrives(), path);
            await Execute(command);
        }

        public static async Task FsAttrib(string path, IEnumerable<string> attributes, bool recursive,
            AttributesMode attributesMode, UaeMetadata uaeMetadata)
        {
            using var commandHelper = GetCommandHelper(useCache: true);
            var command = new FsAttribCommand(commandHelper, await GetPhysicalDrives(), path, attributes, recursive,
                attributesMode, uaeMetadata);
            await Execute(command);
        }
        
        public static async Task FsDate(string path, string date, bool recursive, UaeMetadata uaeMetadata)
        {
            using var commandHelper = GetCommandHelper(useCache: true);
            var command = new FsDateCommand(commandHelper, await GetPhysicalDrives(), path, date, recursive,
                uaeMetadata);
            await Execute(command);
        }

        public static async Task FsComment(string path, string comment, bool recursive, UaeMetadata uaeMetadata)
        {
            using var commandHelper = GetCommandHelper(useCache: true);
            var command = new FsCommentCommand(commandHelper, await GetPhysicalDrives(), path, comment, recursive,
                uaeMetadata);
            await Execute(command);
        }

        public static async Task FsMkLink(string linkPath, string targetPath)
        {
            using var commandHelper = GetCommandHelper(useCache: true);
            var command = new FsMkLinkCommand(commandHelper, await GetPhysicalDrives(), linkPath, targetPath);
            await Execute(command);
        }

        public static async Task FsCopy(string srcPath, string destPath, bool recursive, bool skipAttributes, bool quiet,
            UaeMetadata uaeMetadata, bool makeDirectory, bool forceOverwrite)
        {
            using var commandHelper = GetCommandHelper(useCache: true);
            var command = new FsCopyCommand(GetLogger<FsCopyCommand>(), commandHelper,
                await GetPhysicalDrives(), srcPath, destPath, recursive, skipAttributes, quiet, uaeMetadata: uaeMetadata,
                makeDirectory: makeDirectory, forceOverwrite: forceOverwrite);
            await Execute(command);
        }

        public static async Task FsMove(string srcPath, string destPath, UaeMetadata uaeMetadata,
            bool makeDirectory, bool forceOverwrite)
        {
            using var commandHelper = GetCommandHelper(useCache: true);
            var command = new FsMoveCommand(GetLogger<FsMoveCommand>(), commandHelper,
                await GetPhysicalDrives(), srcPath, destPath, forceOverwrite: forceOverwrite,
                uaeMetadata: uaeMetadata, makeDirectory: makeDirectory);
            await Execute(command);
        }

        public static async Task FsExtract(string srcPath, string destPath, bool recursive, bool skipAttributes,
            bool quiet, UaeMetadata uaeMetadata, bool makeDirectory, bool forceOverwrite)
        {
            using var commandHelper = GetCommandHelper(useCache: true);
            var command = new FsExtractCommand(GetLogger<FsExtractCommand>(), commandHelper,
                await GetPhysicalDrives(), srcPath, destPath, recursive, skipAttributes, quiet, uaeMetadata: uaeMetadata,
                makeDirectory: makeDirectory, forceOverwrite: forceOverwrite);
            await Execute(command);
        }
        
        public static async Task AdfCreate(string adfPath, bool format, string name, string dosType, bool recursive)
        {
            using var commandHelper = GetCommandHelper();
            var command = new AdfCreateCommand(GetLogger<AdfCreateCommand>(), commandHelper,
                await GetPhysicalDrives(), adfPath, format, name, dosType, recursive);
            await Execute(command);
        }

        public static async Task RecoveryPartitionTableScan(string path, PartitionTableType? partitionTableType,
            string recoveryLogPath)
        {
            using var commandHelper = GetCommandHelper();
            var command = new PartitionTableScanCommand(GetLogger<PartitionTableScanCommand>(), commandHelper,
                await GetPhysicalDrives(), path, recoveryLogPath, partitionTableType);
            await ExecuteRecovery(command, true);
        }

        public static async Task RecoveryPartitionTableRepair(string path, PartitionTableType? partitionTableType,
            RecoveryMode rdbMode, bool yes, string recoveryLogPath)
        {
            if (!ConfirmRepair("partition table", path, yes))
            {
                Environment.Exit(1);
            }

            using var commandHelper = GetCommandHelper();
            var command = new PartitionTableRepairCommand(GetLogger<PartitionTableRepairCommand>(), commandHelper,
                await GetPhysicalDrives(), path, recoveryLogPath, partitionTableType, rdbMode);
            await ExecuteRecovery(command, false);
        }

        public static async Task RecoveryFsScan(string path, string recoveryLogPath)
        {
            using var commandHelper = GetCommandHelper();
            var command = new FsScanCommand(GetLogger<FsScanCommand>(), commandHelper, await GetPhysicalDrives(),
                path, recoveryLogPath);
            await ExecuteRecovery(command, true);
        }

        public static async Task RecoveryFsRepair(string path, bool yes, string recoveryLogPath)
        {
            if (!ConfirmRepair("file system", path, yes))
            {
                Environment.Exit(1);
            }

            using var commandHelper = GetCommandHelper();
            var command = new FsRepairCommand(GetLogger<FsRepairCommand>(), commandHelper, await GetPhysicalDrives(),
                path, recoveryLogPath);
            await ExecuteRecovery(command, false);
        }

        public static async Task RecoveryFullScan(string path, string recoveryLogPath)
        {
            using var commandHelper = GetCommandHelper();
            var command = new FullScanCommand(GetLogger<FullScanCommand>(), commandHelper,
                await GetPhysicalDrives(), path, recoveryLogPath);
            await ExecuteRecovery(command, true);
        }

        public static async Task RecoveryFullRepair(string path, RecoveryMode rdbMode, bool yes,
            string recoveryLogPath)
        {
            if (!ConfirmRepair("partition tables and file systems", path, yes))
            {
                Environment.Exit(1);
            }

            using var commandHelper = GetCommandHelper();
            var command = new FullRepairCommand(GetLogger<FullRepairCommand>(), commandHelper,
                await GetPhysicalDrives(), path, recoveryLogPath, rdbMode);
            await ExecuteRecovery(command, false);
        }

        public static async Task RecoveryFsSalvage(string path, string outputPath, UaeMetadata uaeMetadata,
            bool salvageOrphans, string recoveryLogPath)
        {
            using var commandHelper = GetCommandHelper();
            var command = new FsSalvageCommand(GetLogger<FsSalvageCommand>(), commandHelper,
                await GetPhysicalDrives(), path, outputPath, uaeMetadata, salvageOrphans, recoveryLogPath);
            await ExecuteRecovery(command, false);
        }

        /// <summary>
        /// Execute recovery command and present report. Scan commands exit with code 2, if errors are found.
        /// </summary>
        private static async Task ExecuteRecovery<T>(T command, bool exitWithErrorsFound)
            where T : CommandBase, IRecoveryCommand
        {
            RecoveryReport report = null;
            command.RecoveryReportRead += (_, args) =>
            {
                report = args.Report;
                Log.Logger.Information(RecoveryPresenter.PresentReport(args.Report));
            };

            await Execute(command);

            if (exitWithErrorsFound && report is { IsValid: false })
            {
                Environment.Exit(2);
            }
        }

        /// <summary>
        /// Warn user repair can potentially corrupt data further and ask user to confirm repair.
        /// </summary>
        /// <returns>True, if repair is confirmed.</returns>
        private static bool ConfirmRepair(string target, string path, bool yes)
        {
            Log.Logger.Warning(
                $"WARNING: Repair writes changes to '{path}' and can potentially corrupt the {target} further. Repair should only be done on a backup of the disk or image file.");

            if (yes)
            {
                Log.Logger.Information("Repair confirmed by --yes option");
                return true;
            }

            if (Console.IsInputRedirected)
            {
                Log.Logger.Error("Repair must be confirmed. Use --yes option to confirm repair, when input is redirected");
                return false;
            }

            Console.Write($"Repair {target} in '{path}'? [y/N] ");
            var answer = Console.ReadLine();

            var confirmed = string.Equals(answer?.Trim(), "y", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(answer?.Trim(), "yes", StringComparison.OrdinalIgnoreCase);
            if (!confirmed)
            {
                Log.Logger.Information("Repair cancelled");
            }

            return confirmed;
        }

        private static Task WriteProcessMessage(object sender, DataProcessedEventArgs args)
        {
            if (args.PercentComplete >= 100)
            {
                Console.Write(string.Concat(new string(' ', ConsoleHelper.ConsoleWindowWidth), "\r"));
                return Task.CompletedTask;
            }
            
            var parts = new List<string>();

            if (!args.Indeterminate)
            {
                parts.Add($"{args.PercentComplete:0.0}%");
            }
            parts.Add($"[{args.BytesPerSecond.FormatBytes(format: "0.0")}/s]");
            parts.Add($"[{args.BytesProcessed.FormatBytes()}{(!args.Indeterminate ? $" / {args.BytesTotal.FormatBytes()}" : string.Empty)}]");
            parts.Add($"[{args.TimeElapsed.FormatElapsed()}{(!args.Indeterminate ? $" / {args.TimeTotal.FormatElapsed()}" : string.Empty)}]");
            parts.Add($"{(args.PercentComplete >= 100 ? "      " : "   ")}\r");
            
            Console.Write(string.Join(" ", parts));
            
            return Task.CompletedTask;
        }
        
        private static void WriteIoErrors(string target, IList<IoError> ioErrors)
        {
            if (!ioErrors.Any())
            {
                return;
            }

            Console.WriteLine();
            Console.WriteLine($"{ioErrors.Count} {target} error{(ioErrors.Count <= 1 ? string.Empty : "s")}:");
            foreach (var ioError in ioErrors)
            {
                Console.WriteLine(
                    $"Offset {ioError.Offset}, Length {ioError.Length}, Error = '{ioError.ErrorMessage}'");
            }
        }
    }
}