namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

public class ExtDoctorStats
{
    public int Directories { get; set; }
    public int Files { get; set; }
    public int Symlinks { get; set; }
    public int BlockSize { get; set; }
    public long Blocks { get; set; }
    public long FreeBlocks { get; set; }
    public long Inodes { get; set; }
    public long FreeInodes { get; set; }
}
