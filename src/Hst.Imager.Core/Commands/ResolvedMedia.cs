namespace Hst.Imager.Core.Commands;

/// <summary>
/// Media resolved from a path: the part of the path pointing to a media file or physical drive, the virtual path
/// in the media and modifiers like byte swap.
/// </summary>
public class ResolvedMedia
{
    public bool Exists { get; set; }
    
    /// <summary>
    /// Full path
    /// </summary>
    public string FullPath { get; set; }
    
    /// <summary>
    /// part of path pointing to a media file (img, hdf, adf, iso, lha, zip)
    /// </summary>
    public string MediaPath { get; set; }
    
    /// <summary>
    /// Virtual path in media (rename from file system path to virtual path)
    /// </summary>
    public string FileSystemPath { get; set; }
    
    public string DirectorySeparatorChar { get; set; }
    
    public ModifierEnum Modifiers { get; set; }
    public bool ByteSwap { get; set; }
}