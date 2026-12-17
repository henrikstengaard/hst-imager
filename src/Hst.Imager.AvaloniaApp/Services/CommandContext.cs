using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Hst.Imager.AvaloniaApp.Models;
using Hst.Imager.Core;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.PhysicalDrives;
using Microsoft.Extensions.Logging;

namespace Hst.Imager.AvaloniaApp.Services;

/// <summary>
/// Shared setup for running core commands: physical drives, command helper and media paths.
/// </summary>
internal sealed class CommandContext
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly AppStateModel _appState;

    public CommandContext(ILoggerFactory loggerFactory, AppStateModel appState)
    {
        _loggerFactory = loggerFactory;
        _appState = appState;
    }

    public async Task<List<IPhysicalDrive>> GetPhysicalDrivesAsync()
    {
        var physicalDriveManager = CreatePhysicalDriveManager();
        return (await physicalDriveManager.GetPhysicalDrives(_appState.Settings.AllPhysicalDrives)).ToList();
    }

    /// <summary>
    /// Create command helper using settings. Use cache can be disabled for commands, which must not use the same
    /// cache as running tasks.
    /// </summary>
    public CommandHelper CreateCommandHelper(bool useCache = true) =>
        new(_loggerFactory.CreateLogger<ICommandHelper>(),
            _appState.IsAdministrator,
            _appState.Settings.SparseFiles,
            useCache && _appState.Settings.UseCache,
            _appState.Settings.CacheType);

    /// <summary>
    /// Get media path with byte swap modifier, if byteswap is enabled.
    /// </summary>
    public static string GetMediaPath(string path, bool byteswap) =>
        string.Concat(byteswap ? "+bs:" : string.Empty, path);

    private IPhysicalDriveManager CreatePhysicalDriveManager()
    {
        try
        {
            return new PhysicalDriveManagerFactory(_loggerFactory).Create();
        }
        catch (NotSupportedException)
        {
            return new StaticPhysicalDriveManager([]);
        }
    }
}
