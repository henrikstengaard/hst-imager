namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

public class Fat32DoctorStats
{
    public int Directories { get; set; }
    public int Files { get; set; }
    public long ClusterSize { get; set; }
    public long Clusters { get; set; }
    public long UsedClusters { get; set; }
    public long FreeClusters { get; set; }
    public long BadClusters { get; set; }
    public int LostChains { get; set; }
    public long LostClusters { get; set; }
}
