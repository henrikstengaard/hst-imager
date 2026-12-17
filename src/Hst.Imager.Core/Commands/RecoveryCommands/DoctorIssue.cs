namespace Hst.Imager.Core.Commands.RecoveryCommands;

/// <summary>
/// Issue found by fast file system, smart file system, FAT32, NTFS, exFAT or ext doctor.
/// </summary>
internal record DoctorIssue(string Type, uint Block, string Path, string Message, bool Warning, bool Fixed);
