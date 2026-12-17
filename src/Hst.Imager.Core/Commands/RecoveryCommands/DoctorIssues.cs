using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

internal static class DoctorIssues
{
    /// <summary>
    /// Add issues found by doctor to report. Issues fixed reported by doctor isn't always reliable, so when repair
    /// leaves errors not fixed, repaired volume is checked and errors not found by check are fixed. Errors found by
    /// check, which weren't found by repair, are added as not fixed.
    /// </summary>
    public static async Task Add(FileSystemDoctorCallbacks callbacks, bool repair, IList<DoctorIssue> issues,
        Func<Task<IList<DoctorIssue>>> check)
    {
        IList<DoctorIssue> remaining = null;
        if (repair && issues.Any(x => !x.Warning && !x.Fixed))
        {
            callbacks.Log("Verifying repaired file system");
            remaining = (await check()).Where(x => !x.Warning).ToList();
            callbacks.Log($"{remaining.Count} error(s) left after repair");
        }

        foreach (var issue in issues)
        {
            var isFixed = issue.Fixed ||
                          (remaining != null && !issue.Warning && !remaining.Any(x => IsSame(x, issue)));
            callbacks.AddIssue(issue.Warning ? RecoveryIssueLevel.Warning : RecoveryIssueLevel.Error,
                $"{issue.Type}: {issue.Message}", issue.Block, issue.Path, isFixed);
        }

        foreach (var issue in (remaining ?? []).Where(x => !issues.Any(i => IsSame(i, x))))
        {
            callbacks.AddIssue(RecoveryIssueLevel.Error, $"{issue.Type}: {issue.Message}", issue.Block,
                issue.Path, false);
        }
    }

    private static bool IsSame(DoctorIssue a, DoctorIssue b) => a.Type == b.Type && a.Block == b.Block;
}
