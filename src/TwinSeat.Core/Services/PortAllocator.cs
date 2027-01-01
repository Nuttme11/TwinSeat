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

    /// <summary>
    /// Lists candidate port blocks for the interactive Port Picker UI, including availability status.
    /// Explicitly skips Apollo's default block (47984..48010).
    /// </summary>
    public IReadOnlyList<PortCandidateInfo> ListCandidates(int currentBasePort, int count = 8)
    {
        var basePorts = new List<int>();
        if (currentBasePort is >= 1024 and <= 65000)
            basePorts.Add(currentBasePort);

        for (var i = 0; basePorts.Count < count && i < count + 4; i++)
        {
            var candidate = DefaultSeat2BasePort + (i * BlockStride);
            if (candidate is < 1024 or > 65000) continue;
            if (!basePorts.Contains(candidate))
                basePorts.Add(candidate);
        }

        return basePorts
            .OrderBy(p => p)
            .Select(bp =>
            {
                var block = new StreamingPortBlock(bp);
                var allPorts = block.AllTcpPorts.Concat(block.AllUdpPorts).ToList();
                var busyCount = allPorts.Count(p => !networkInspector.IsPortAvailable(p));
                var overlapsApollo = Math.Abs(bp - ApolloDefaultBasePort) < 50;
                return new PortCandidateInfo(
                    bp,
                    block.HttpsPort,
                    block.WebUiPort,
                    block.RtspPort,
                    busyCount == 0 && !overlapsApollo,
                    busyCount,
                    bp == currentBasePort,
                    overlapsApollo);
            })
            .ToList();
    }

    /// <summary>
    /// Describes every port in a Sunshine/Apollo streaming block with its exact role in Russian.
    /// </summary>
    public static IReadOnlyList<PortPurposeDescriptor> DescribePortBlock(StreamingPortBlock block, string category = "SEAT_02") =>
    [
        new(block.HttpPort, "TCP", "Moonlight API — этот порт вводится в Moonlight", category),
        new(block.WebUiPort, "TCP", "Web-UI (PIN UI) — веб-панель ввода PIN в браузере", category),
        new(block.HttpsPort, "TCP", "HTTPS — защищённое подключение и привязка клиента", category),
        new(block.RtspPort, "TCP", "RTSP — управление запуском видеопотока", category),
        new(block.VideoUdpPort, "UDP", "Видеопоток — передача картинки с RTX/GPU", category),
        new(block.ControlUdpPort, "UDP", "Управление — мышь, клавиатура и геймпад", category),
        new(block.AudioUdpPort, "UDP", "Звук — передача аудиопотока в Moonlight", category)
    ];
}
