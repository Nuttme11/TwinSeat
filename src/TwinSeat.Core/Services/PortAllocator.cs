using TwinSeat.Core.Abstractions;
using TwinSeat.Core.Common;
using TwinSeat.Core.Models;

namespace TwinSeat.Core.Services;

/// <summary>
/// Allocates a conflict-free port block for Sunshine (Seat 2), explicitly skipping Apollo's default range.
/// </summary>
public sealed class PortAllocator(INetworkInspector networkInspector)
{
    public const int DefaultSeat2BasePort = 48989;
    public const int ApolloDefaultBasePort = 47989;
    public const int BlockStride = 100;

    public Result<StreamingPortBlock> Allocate(int preferredBasePort = DefaultSeat2BasePort, int maxAttempts = 10)
    {
        var candidate = Math.Abs(preferredBasePort - ApolloDefaultBasePort) < 50
            ? DefaultSeat2BasePort
            : preferredBasePort;

        for (var attempt = 0; attempt < maxAttempts; attempt++, candidate += BlockStride)
        {
            if (candidate is < 1024 or > 65000)
                continue;

            // Avoid overlapping Apollo's default block (47984..48010)
            if (Math.Abs(candidate - ApolloDefaultBasePort) < 50)
                continue;

            var block = new StreamingPortBlock(candidate);
            var allFree = block.AllTcpPorts.Concat(block.AllUdpPorts).All(networkInspector.IsPortAvailable);
            if (allFree)
                return Result<StreamingPortBlock>.Success(block);
        }

        return Result<StreamingPortBlock>.Failure(
            $"No free Sunshine port block found starting from {preferredBasePort}.",
            "PORT_BLOCK_UNAVAILABLE");
    }
}
