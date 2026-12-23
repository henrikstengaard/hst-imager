using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

/// <summary>
/// Checking lost cluster chains and saving them as files in root directory.
/// </summary>
public partial class Fat32Doctor
{
    /// <summary>
    /// Find used clusters not used by any directory or file. Repair saves lost chains as files in a FOUND.nnn
    /// directory in root directory.
    /// </summary>
    private void CheckLostChains(DirectoryState root)
    {
        _log("Checking for lost cluster chains");

        var maxCluster = _volume.MaxCluster;
        var referenced = new BitArray(_owned.Length);
        var lostClusters = 0L;
        for (var cluster = 2U; cluster <= maxCluster; cluster++)
        {
            if (!IsLost(cluster))
            {
                continue;
            }

            lostClusters++;
            var next = GetEntry(cluster);
            if (_volume.IsPointer(next) && IsLost(next) && next != cluster)
            {
                referenced[(int)next] = true;
            }
        }

        if (lostClusters == 0)
        {
            return;
        }

        // chains start with lost clusters not referenced by other lost clusters. clusters in loops without a start
        // are left, which are claimed as chains starting at first cluster left
        var chains = new List<List<uint>>();
        for (var pass = 0; pass < 2; pass++)
        {
            for (var cluster = 2U; cluster <= maxCluster; cluster++)
            {
                if (IsLost(cluster) && (pass == 1 || !referenced[(int)cluster]))
                {
                    chains.Add(FollowChain(cluster, null));
                }
            }
        }

        _result.Stats.LostChains = chains.Count;
        _result.Stats.LostClusters = lostClusters;

        foreach (var chain in chains)
        {
            AddIssue("LostChain", chain[0], null,
                $"Lost cluster chain with {chain.Count} clusters starting at cluster {chain[0]}");
        }

        SaveLostChains(root, chains);
    }

    private bool IsLost(uint cluster) => Fat32DoctorVolume.IsUsed(_fat[cluster]) && !_owned[(int)cluster];

    /// <summary>
    /// Save lost chains as files FILEnnnn.CHK in a new FOUND.nnn directory in root directory.
    /// </summary>
    private void SaveLostChains(DirectoryState root, List<List<uint>> chains)
    {
        var rootListing = Fat32DirectoryEntries.Read(root.Data);
        var existingNames = rootListing.Entries.Select(x => x.ShortName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var foundNumber = Enumerable.Range(0, MaxFoundDirectories)
            .FirstOrDefault(x => !existingNames.Contains($"FOUND.{x:D3}"), -1);
        if (foundNumber < 0)
        {
            AddIssue("LostChainsNotSaved", 0, null,
                "Lost cluster chains can't be saved, root directory already contains FOUND.000 to FOUND.999", false,
                false);
            return;
        }

        // found directory has '.' and '..' entries and an entry for each lost chain
        var chainCount = Math.Min(chains.Count, 10000);
        var entries = 2 + chainCount;
        var entriesPerCluster = (int)(Layout.ClusterSize / Fat32DirectoryEntries.EntrySize);
        var clusterCount = (entries + entriesPerCluster - 1) / entriesPerCluster;
        var foundClusters = AllocateClusters(clusterCount);
        if (foundClusters == null)
        {
            AddIssue("LostChainsNotSaved", 0, null,
                "Lost cluster chains can't be saved, file system doesn't have free clusters for FOUND directory",
                false, false);
            return;
        }

        var rootIndex = GetFreeEntryIndex(root, rootListing);
        if (rootIndex < 0)
        {
            AddIssue("LostChainsNotSaved", 0, null,
                "Lost cluster chains can't be saved, root directory can't be extended", false, false);
            foreach (var cluster in foundClusters)
            {
                SetEntry(cluster, 0);
                _owned[(int)cluster] = false;
            }

            return;
        }

        var now = DateTime.Now;
        var foundName = $"FOUND.{foundNumber:D3}";
        var data = new byte[clusterCount * Layout.ClusterSize];
        Fat32DirectoryEntries.Create(".          ", Fat32DirectoryEntries.AttributeDirectory, foundClusters[0], 0,
            now).CopyTo(data, 0);
        Fat32DirectoryEntries.Create("..         ", Fat32DirectoryEntries.AttributeDirectory, 0, 0, now)
            .CopyTo(data, Fat32DirectoryEntries.EntrySize);
        for (var i = 0; i < chainCount; i++)
        {
            var chain = chains[i];
            var size = (uint)Math.Min(uint.MaxValue, chain.Count * Layout.ClusterSize);
            Fat32DirectoryEntries.Create($"FILE{i:D4}CHK", Fat32DirectoryEntries.AttributeArchive, chain[0], size,
                    now)
                .CopyTo(data, (2 + i) * Fat32DirectoryEntries.EntrySize);
        }

        var foundDirectory = new DirectoryState(foundClusters[0], $"/{foundName}", foundClusters, data)
        {
            Changed = true
        };
        _directories.Add(foundDirectory);

        Fat32DirectoryEntries.Create($"FOUND   {foundNumber:D3}", Fat32DirectoryEntries.AttributeDirectory,
            foundClusters[0], 0, now).CopyTo(root.GetEntry(rootIndex));
        root.Changed = true;

        _log($"Lost cluster chains are saved as files in '{foundDirectory.Path}'");
        if (chainCount < chains.Count)
        {
            AddIssue("LostChainsNotSaved", 0, null,
                $"Only {chainCount} of {chains.Count} lost cluster chains are saved", false, false);
        }
    }

    /// <summary>
    /// Allocate chain of free clusters. Returns null, if there are not enough free clusters.
    /// </summary>
    private List<uint> AllocateClusters(int count)
    {
        var clusters = new List<uint>();
        for (var cluster = 2U; cluster <= _volume.MaxCluster && clusters.Count < count; cluster++)
        {
            if (IsFree(cluster) && !_owned[(int)cluster])
            {
                clusters.Add(cluster);
            }
        }

        if (clusters.Count < count)
        {
            return null;
        }

        for (var i = 0; i < clusters.Count; i++)
        {
            SetEntry(clusters[i], i + 1 < clusters.Count ? clusters[i + 1] : Fat32DoctorVolume.EndOfChainMarker);
            _owned[(int)clusters[i]] = true;
        }

        return clusters;
    }

    /// <summary>
    /// Get index of free entry in directory. Directory is extended with a new cluster, if it doesn't have a free
    /// entry. Returns -1, if there are no free clusters.
    /// </summary>
    private int GetFreeEntryIndex(DirectoryState directory, Fat32DirectoryListing listing)
    {
        var count = directory.Data.Length / Fat32DirectoryEntries.EntrySize;
        for (var index = 0; index < count; index++)
        {
            var first = directory.GetEntry(index)[0];
            if (first == 0 || first == Fat32DirectoryEntries.DeletedMarker)
            {
                // entries after end of directory entry must be 0, so new entry is placed at end of directory
                return index >= listing.EndIndex ? listing.EndIndex : index;
            }
        }

        var newClusters = AllocateClusters(1);
        if (newClusters == null)
        {
            return -1;
        }

        SetEntry(directory.Clusters[^1], newClusters[0]);
        directory.Clusters.Add(newClusters[0]);
        var data = new byte[directory.Data.Length + Layout.ClusterSize];
        directory.Data.CopyTo(data, 0);
        directory.Data = data;
        return count;
    }
}
