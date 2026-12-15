namespace Hst.Imager.Core.UaeMetadatas;

public enum UaeMetadata
{
    /// <summary>
    /// No UAE metadata
    /// </summary>
    None,
    /// <summary>
    /// UAE metadata supported by WinUAE and FS-UAE emulators
    /// </summary>
    UaeFsDb,
    /// <summary>
    /// UAE metadata supported by FS-UAE emulator
    /// </summary>
    UaeMetafile,
    /// <summary>
    /// Automatically detect and read both UAEFSDB and UAE metafile metadata. UAEFSDB is used, if a file has both.
    /// Only supported for reading UAE metadata.
    /// </summary>
    Auto
}