namespace Hst.Imager.ConsoleApp;

using System.CommandLine;
using System.CommandLine.Parsing;
using Core.UaeMetadatas;

public static class UaeMetadataOptionHelper
{
    /// <summary>
    /// Add validator to UAE metadata option rejecting auto UAE metadata, which is only supported for reading
    /// UAE metadata.
    /// </summary>
    /// <param name="option">UAE metadata option to add validator to.</param>
    /// <returns>UAE metadata option.</returns>
    public static Option<UaeMetadata> RejectAuto(Option<UaeMetadata> option)
    {
        option.Validators.Add((OptionResult result) =>
        {
            if (result.GetValueOrDefault<UaeMetadata>() == UaeMetadata.Auto)
            {
                result.AddError($"UAE metadata '{UaeMetadata.Auto}' is only supported by fs dir and fs copy commands.");
            }
        });

        return option;
    }
}
