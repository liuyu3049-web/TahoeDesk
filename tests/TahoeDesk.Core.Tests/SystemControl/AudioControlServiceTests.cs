using System.Threading.Tasks;
using TahoeDesk.Core.SystemControl;
using Xunit;
using Xunit.Abstractions;

namespace TahoeDesk.Core.Tests.SystemControl;

public sealed class AudioControlServiceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task AudioControlService_ConcurrentWithWatcher_EnumeratesDevicesAndSessions()
    {
        using var watcher = new AudioVolumeWatcher();
        watcher.Start();

        var svc = new AudioControlService();
        var state = await Task.Run(() => svc.GetState());
        var devTask = Task.Run(() => svc.GetOutputDevices());
        var sessTask = Task.Run(() => svc.GetAppSessions());
        await Task.WhenAll(devTask, sessTask);
        var devs = await devTask;
        var sess = await sessTask;

        output.WriteLine($"State: avail={state.IsAvailable} vol={state.VolumePercent} muted={state.IsMuted}");
        output.WriteLine($"Devices: {devs.Count}");
        foreach (var d in devs) output.WriteLine($"  Dev: {d.FriendlyName} (default={d.IsDefault})");
        output.WriteLine($"Sessions: {sess.Count}");
        foreach (var s in sess) output.WriteLine($"  Sess: {s.DisplayName} pid={s.ProcessId} vol={s.VolumePercent} sys={s.IsSystemSounds}");
        Assert.True(state.IsAvailable);
        Assert.NotEmpty(devs);
    }
}
