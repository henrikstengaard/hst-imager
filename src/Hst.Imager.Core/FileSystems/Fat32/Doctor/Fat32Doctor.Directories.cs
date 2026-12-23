using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

/// <summary>
/// Checking directories, dot entries, subdirectories and files.
/// </summary>
public partial class Fat32Doctor
{
    private async Task<DirectoryState> ReadDirectory(uint firstCluster, string path, CancellationToken token)
    {
        var clusters = FollowChain(firstCluster, path);
        var data = new byte[clusters.Count * Layout.ClusterSize];
        await _volume.ReadClusters(clusters, data, token);
        var directory = new DirectoryState(firstCluster, path, clusters, data);
        _directories.Add(directory);
        return directory;
    }

    /// <summary>
    /// Check root directory and all directories and files in it. Returns root directory or null, if root
    /// directory can't be read.
    /// </summary>
    private async Task<DirectoryState> CheckDirectories(CancellationToken token)
    {
        _log("Checking directories and files");

        var rootCluster = Layout.RootCluster;
        if (!Fat32DoctorVolume.IsUsed(_fat[rootCluster]))
        {
            AddIssue("RootDirectory", rootCluster, "/",
                $"Root directory cluster {rootCluster} is {(IsFree(rootCluster) ? "free" : "marked bad")} in file allocation table");
            SetEntry(rootCluster, Fat32DoctorVolume.EndOfChainMarker);
            _usedClusters++;
        }

        var root = await ReadDirectory(rootCluster, "/", token);
        var queue = new Queue<DirectoryWork>();
        queue.Enqueue(new DirectoryWork(root, 0));

        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var work = queue.Dequeue();
            await CheckDirectory(work, queue, token);
        }

        return root;
    }

    private async Task CheckDirectory(DirectoryWork work, Queue<DirectoryWork> queue, CancellationToken token)
    {
        var directory = work.Directory;
        var isRoot = directory.FirstCluster == Layout.RootCluster && directory.Path == "/";
        var listing = Fat32DirectoryEntries.Read(directory.Data);

        if (listing.OrphanLongNameIndexes.Count > 0)
        {
            AddIssue("OrphanLongName", directory.FirstCluster, directory.Path,
                $"Directory has {listing.OrphanLongNameIndexes.Count} long name entries without a valid short name entry",
                true);
            foreach (var index in listing.OrphanLongNameIndexes)
            {
                directory.GetEntry(index)[0] = Fat32DirectoryEntries.DeletedMarker;
            }

            directory.Changed = true;
        }

        if (!isRoot)
        {
            CheckDotEntries(directory, listing, work.ParentCluster);
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in listing.Entries)
        {
            if (entry.IsDotEntry)
            {
                if (isRoot)
                {
                    AddIssue("DotEntryInRoot", directory.FirstCluster, directory.Path,
                        $"Root directory contains '{entry.ShortName}' entry", true, false);
                }

                continue;
            }

            var path = isRoot ? $"/{entry.Name}" : $"{directory.Path}/{entry.Name}";
            var rawEntry = directory.GetEntry(entry.Index);

            if (!Fat32DirectoryEntries.IsValidShortName(rawEntry))
            {
                AddIssue("InvalidName", directory.FirstCluster, path,
                    $"Short name '{entry.ShortName}' contains invalid characters", true, false);
            }

            if (!names.Add(entry.Name) || (entry.Name != entry.ShortName && !names.Add(entry.ShortName)))
            {
                AddIssue("DuplicateName", directory.FirstCluster, path,
                    $"Directory contains more than one entry with name '{entry.Name}'", true, false);
            }

            if (entry.IsDirectory)
            {
                await CheckSubdirectory(directory, entry, path, queue, token);
            }
            else
            {
                CheckFile(directory, entry, path);
            }
        }

        if (!isRoot)
        {
            _result.Stats.Directories++;
        }
    }

    private void CheckDotEntries(DirectoryState directory, Fat32DirectoryListing listing, uint parentCluster)
    {
        var dot = listing.Entries.FirstOrDefault(x => x.ShortName == ".");
        var dotDot = listing.Entries.FirstOrDefault(x => x.ShortName == "..");

        if (dot == null || dotDot == null)
        {
            AddIssue("MissingDotEntry", directory.FirstCluster, directory.Path,
                $"Directory doesn't have '{(dot == null ? "." : "..")}' entry", false, false);
        }

        if (dot != null && dot.Cluster != directory.FirstCluster)
        {
            AddIssue("DotEntry", directory.FirstCluster, directory.Path,
                $"Directory '.' entry points to cluster {dot.Cluster}, expected {directory.FirstCluster}");
            Fat32DirectoryEntries.SetCluster(directory.GetEntry(dot.Index), directory.FirstCluster);
            directory.Changed = true;
        }

        // '..' entry in directory in root directory points to cluster 0, some implementations use root cluster
        var parentIsRoot = parentCluster == Layout.RootCluster;
        if (dotDot != null && dotDot.Cluster != (parentIsRoot ? 0 : parentCluster) &&
            !(parentIsRoot && dotDot.Cluster == Layout.RootCluster))
        {
            var expected = parentIsRoot ? 0 : parentCluster;
            AddIssue("DotDotEntry", directory.FirstCluster, directory.Path,
                $"Directory '..' entry points to cluster {dotDot.Cluster}, expected {expected}");
            Fat32DirectoryEntries.SetCluster(directory.GetEntry(dotDot.Index), expected);
            directory.Changed = true;
        }
    }

    private async Task CheckSubdirectory(DirectoryState directory, Fat32DirectoryEntry entry, string path,
        Queue<DirectoryWork> queue, CancellationToken token)
    {
        if (entry.Size != 0)
        {
            AddIssue("DirectorySize", directory.FirstCluster, path,
                $"Directory has size {entry.Size}, expected 0", true);
            Fat32DirectoryEntries.SetSize(directory.GetEntry(entry.Index), 0);
            directory.Changed = true;
        }

        if (!IsUsable(entry.Cluster))
        {
            AddIssue("InvalidDirectoryCluster", entry.Cluster, path,
                $"Directory uses {DescribeInvalidCluster(entry.Cluster)}, directory entry is removed");
            DeleteEntry(directory, entry);
            return;
        }

        var subdirectory = await ReadDirectory(entry.Cluster, path, token);
        queue.Enqueue(new DirectoryWork(subdirectory, directory.FirstCluster));
    }

    private void CheckFile(DirectoryState directory, Fat32DirectoryEntry entry, string path)
    {
        _result.Stats.Files++;
        var rawEntry = directory.GetEntry(entry.Index);

        if (entry.Cluster == 0)
        {
            if (entry.Size != 0)
            {
                AddIssue("FileSize", directory.FirstCluster, path,
                    $"File has size {entry.Size} bytes, but doesn't have any clusters. Size is set to 0");
                Fat32DirectoryEntries.SetSize(rawEntry, 0);
                directory.Changed = true;
            }

            return;
        }

        if (!IsUsable(entry.Cluster))
        {
            AddIssue("InvalidFileCluster", entry.Cluster, path,
                $"File uses {DescribeInvalidCluster(entry.Cluster)}, file is truncated to 0 bytes");
            Fat32DirectoryEntries.SetCluster(rawEntry, 0);
            Fat32DirectoryEntries.SetSize(rawEntry, 0);
            directory.Changed = true;
            return;
        }

        var clusters = FollowChain(entry.Cluster, path);
        var expectedClusters = (int)((entry.Size + Layout.ClusterSize - 1) / Layout.ClusterSize);

        if (clusters.Count > expectedClusters)
        {
            AddIssue("ChainTooLong", entry.Cluster, path,
                $"File has size {entry.Size} bytes using {expectedClusters} clusters, but its cluster chain has {clusters.Count} clusters. Chain is truncated");
            if (expectedClusters == 0)
            {
                FreeClusters(clusters, 0);
                Fat32DirectoryEntries.SetCluster(rawEntry, 0);
                directory.Changed = true;
            }
            else
            {
                SetEntry(clusters[expectedClusters - 1], Fat32DoctorVolume.EndOfChainMarker);
                FreeClusters(clusters, expectedClusters);
            }
        }
        else if (clusters.Count < expectedClusters)
        {
            var size = (uint)Math.Min(uint.MaxValue, clusters.Count * Layout.ClusterSize);
            AddIssue("FileSize", entry.Cluster, path,
                $"File has size {entry.Size} bytes, but its cluster chain only has {clusters.Count} clusters. Size is set to {size} bytes");
            Fat32DirectoryEntries.SetSize(rawEntry, size);
            directory.Changed = true;
        }
    }

    private string DescribeInvalidCluster(uint cluster)
    {
        if (!_volume.IsPointer(cluster))
        {
            return $"invalid cluster {cluster}";
        }

        if (_owned[(int)cluster])
        {
            return $"cluster {cluster}, which is already used by another directory or file";
        }

        return IsFree(cluster) ? $"free cluster {cluster}" : $"bad cluster {cluster}";
    }

    private static void DeleteEntry(DirectoryState directory, Fat32DirectoryEntry entry)
    {
        foreach (var index in entry.LongNameIndexes.Append(entry.Index))
        {
            directory.GetEntry(index)[0] = Fat32DirectoryEntries.DeletedMarker;
        }

        directory.Changed = true;
    }
}
