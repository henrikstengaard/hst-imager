namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

public class NtfsDoctorStats
{
    public long Records { get; set; }
    public long RecordsInUse { get; set; }
    public int Directories { get; set; }
    public int Files { get; set; }
    public long ClusterSize { get; set; }
    public long Clusters { get; set; }
    public long UsedClusters { get; set; }
    public long FreeClusters { get; set; }
    public long BadClusters { get; set; }
}
