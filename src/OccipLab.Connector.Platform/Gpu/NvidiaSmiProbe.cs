using OccipLab.Connector.Api;
using OccipLab.Connector.Platform;

namespace OccipLab.Connector.Gpu;

/// <summary>What the probe found: the GPUs, and a sentence for each line it had to skip (never a throw, 04 section 5).</summary>
public sealed record GpuProbeResult(IReadOnlyList<GpuInfo> Gpus, IReadOnlyList<string> Warnings);

/// <summary>
/// The machine's GPUs through <c>nvidia-smi</c> (04 section 5). GPUs are named by UUID everywhere after the probe: nvidia-smi and
/// CUDA number them differently, a UUID is the same in both. A missing driver or a failing exit is an empty list, not an
/// exception; a malformed line is skipped and reported in <see cref="GpuProbeResult.Warnings"/>.
/// </summary>
public sealed class NvidiaSmiProbe(ICommandRunner runner) : IGpuProbe
{
    // Two arguments, not one string with a space in it: nvidia-smi rejects the second option when it arrives glued to the first (the first real
    // run found no GPU because of that).
    private static readonly string[] QueryArguments =
    [
        "--query-gpu=index,uuid,name,memory.total,memory.free,compute_cap,driver_version",
        "--format=csv,noheader,nounits",
    ];

    private readonly ICommandRunner _runner = runner;

    public async Task<IReadOnlyList<GpuInfo>> ProbeAsync(CancellationToken cancellationToken) =>
        (await ProbeWithWarningsAsync(cancellationToken)).Gpus;

    public async Task<GpuProbeResult> ProbeWithWarningsAsync(CancellationToken cancellationToken)
    {
        CommandResult result;
        try
        {
            result = await _runner.RunAsync("nvidia-smi", QueryArguments, cancellationToken).ConfigureAwait(false);
        }
        catch (SystemException)
        {
            // No nvidia-smi on this machine (or the process could not start): there is simply no GPU to offer.
            return new GpuProbeResult([], []);
        }

        if (result.ExitCode != 0)
        {
            return new GpuProbeResult([], ["nvidia-smi failed; the NVIDIA driver may be missing or broken"]);
        }

        var gpus = new List<GpuInfo>();
        var warnings = new List<string>();
        foreach (var rawLine in result.Output.Split('\n'))
        {
            var line = rawLine.Trim().TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var gpu = ParseLine(line);
            if (gpu is null)
            {
                warnings.Add("a line from nvidia-smi could not be read and was skipped");
            }
            else
            {
                gpus.Add(gpu);
            }
        }

        return new GpuProbeResult(gpus, warnings);
    }

    /// <summary>Splits a CSV line whose name field may hold commas: the first two and last four fields are fixed, the middle is the name.</summary>
    private static GpuInfo? ParseLine(string line)
    {
        var fields = line.Split(',');
        if (fields.Length < 7)
        {
            return null;
        }

        if (!int.TryParse(fields[0].Trim(), out var index) || index < 0)
        {
            return null;
        }

        var uuid = fields[1].Trim();
        var name = string.Join(",", fields[2..(fields.Length - 4)]).Trim();
        if (uuid.Length == 0 || name.Length == 0)
        {
            return null;
        }

        if (!int.TryParse(fields[fields.Length - 4].Trim(), out var vramMb) || vramMb <= 0
            || !int.TryParse(fields[fields.Length - 3].Trim(), out var freeVramMb) || freeVramMb < 0)
        {
            return null;
        }

        var computeCapability = fields[fields.Length - 2].Trim();
        var driver = fields[^1].Trim();
        if (computeCapability.Length == 0 || driver.Length == 0)
        {
            return null;
        }

        return new GpuInfo(index, uuid, name, vramMb, freeVramMb, computeCapability, driver);
    }
}
