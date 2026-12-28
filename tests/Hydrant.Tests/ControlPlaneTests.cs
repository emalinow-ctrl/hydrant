using System.Text.Json;
using Hydrant.Core;
using Xunit;

namespace Hydrant.Tests;

public sealed class ControlPlaneTests
{
    [Fact]
    public async Task NamedPipeControlPlane_SupportsMultiMountAddListDehydrateRemoveAndStop()
    {
        string pipeName = "hydrant-test-" + Guid.NewGuid().ToString("N")[..12];
        var handler = new FakeControlPlaneHandler();
        using var server = new ControlPlaneServer(handler, pipeName);

        // 1. Add two concurrent mounts dynamically over IPC
        string add1Json = await ControlPlaneServer.SendRequestAsync(
            new ControlRequestDto { Action = "mount-add", Args = ["mount", "/store1", "/mnt/one"] },
            pipeName);
        var add1 = JsonSerializer.Deserialize(add1Json, ControlPlaneJsonContext.Default.ControlActionDto)!;
        Assert.True(add1.Ok);

        string add2Json = await ControlPlaneServer.SendRequestAsync(
            new ControlRequestDto { Action = "mount-add", Args = ["mount-s3", "https://s3.example.com", "bkt", "/mnt/two"] },
            pipeName);
        var add2 = JsonSerializer.Deserialize(add2Json, ControlPlaneJsonContext.Default.ControlActionDto)!;
        Assert.True(add2.Ok);

        // 2. Query mounts list
        string statusJson = await ControlPlaneServer.SendRequestAsync(
            new ControlRequestDto { Action = "mounts" },
            pipeName);
        var status = JsonSerializer.Deserialize(statusJson, ControlPlaneJsonContext.Default.DaemonStatusDto)!;
        Assert.Equal(2, status.ActiveMountCount);
        Assert.Equal(2, status.Mounts.Count);
        Assert.Contains(status.Mounts, m => m.SyncRoot == "/mnt/one");
        Assert.Contains(status.Mounts, m => m.SyncRoot == "/mnt/two");

        // 3. Dehydrate-all
        string dehydJson = await ControlPlaneServer.SendRequestAsync(
            new ControlRequestDto { Action = "dehydrate-all" },
            pipeName);
        var dehyd = JsonSerializer.Deserialize(dehydJson, ControlPlaneJsonContext.Default.ControlActionDto)!;
        Assert.True(dehyd.Ok);
        Assert.Equal(1, handler.DehydrateCalls);

        // 4. Remove one mount
        string remJson = await ControlPlaneServer.SendRequestAsync(
            new ControlRequestDto { Action = "mount-remove", SyncRoot = "/mnt/one", Unregister = true },
            pipeName);
        var rem = JsonSerializer.Deserialize(remJson, ControlPlaneJsonContext.Default.ControlActionDto)!;
        Assert.True(rem.Ok);

        string statusAfterJson = await ControlPlaneServer.SendRequestAsync(
            new ControlRequestDto { Action = "status" },
            pipeName);
        var statusAfter = JsonSerializer.Deserialize(statusAfterJson, ControlPlaneJsonContext.Default.DaemonStatusDto)!;
        Assert.Equal(1, statusAfter.ActiveMountCount);

        // 5. Stop daemon
        string stopJson = await ControlPlaneServer.SendRequestAsync(
            new ControlRequestDto { Action = "stop" },
            pipeName);
        var stop = JsonSerializer.Deserialize(stopJson, ControlPlaneJsonContext.Default.ControlActionDto)!;
        Assert.True(stop.Ok);
        Assert.True(handler.StopRequested);
    }

    private sealed class FakeControlPlaneHandler : IControlPlaneHandler
    {
        private readonly List<MountSummaryDto> _mounts = [];
        public int DehydrateCalls { get; private set; }
        public bool StopRequested { get; private set; }

        public DaemonStatusDto GetStatus() => new()
        {
            Version = "0.8.0",
            UptimeSeconds = 12,
            ActiveMountCount = _mounts.Count,
            Mounts = _mounts.ToList(),
        };

        public ControlActionDto AddMount(string[] commandAndArgs)
        {
            if (commandAndArgs.Length < 3)
            {
                return new ControlActionDto { Ok = false, Action = "mount-add", Message = "Too few args" };
            }
            string root = commandAndArgs[^1];
            _mounts.Add(new MountSummaryDto
            {
                Kind = commandAndArgs[0],
                Source = commandAndArgs[1],
                SyncRoot = root,
                Policy = "partial",
                Mode = "Range",
            });
            return new ControlActionDto { Ok = true, Action = "mount-add", Message = $"Mounted {root}" };
        }

        public ControlActionDto RemoveMount(string syncRoot, bool unregister)
        {
            int removed = _mounts.RemoveAll(m => m.SyncRoot == syncRoot);
            return new ControlActionDto
            {
                Ok = removed > 0,
                Action = "mount-remove",
                Message = removed > 0 ? $"Removed {syncRoot}" : "Not found",
            };
        }

        public ControlActionDto DehydrateAll()
        {
            DehydrateCalls++;
            return new ControlActionDto { Ok = true, Action = "dehydrate-all", Message = "Dehydrated 4 files." };
        }

        public ControlActionDto RequestStop()
        {
            StopRequested = true;
            return new ControlActionDto { Ok = true, Action = "stop", Message = "Stopping daemon." };
        }
    }
}
