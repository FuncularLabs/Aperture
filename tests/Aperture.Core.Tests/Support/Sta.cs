using System.Runtime.ExceptionServices;
using System.Windows.Threading;

namespace Aperture.Core.Tests.Support;

/// <summary>
/// Runs a test body on its own STA thread, as WPF elements require, and rethrows what it throws. A body seen to show
/// anything on a monitor (a window, a dialog, a popup), or to activate a window, fails, whatever else it did: seen while
/// its dispatcher runs and as it ends (<see cref="OnScreen"/>).
/// </summary>
public static class Sta
{
    public static void Run(Action body) => Run(body, shown: null);

    /// <summary>As <see cref="Run(Action)"/>, with the watch's own looks (<see cref="OnScreen.Watch"/>; the watch's tests).</summary>
    internal static void Run(Action body, Func<IntPtr, bool>? shown, Func<IntPtr>? active = null)
    {
        ExceptionDispatchInfo? failure = null;
        string? seen = null;
        var thread = new Thread(() =>
        {
            var watch = OnScreen.Watch(shown, active);
            try { body(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            finally { seen = watch.Stop(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (seen is not null)
            throw new Xunit.Sdk.XunitException($"The test {seen}: everything a test shows stays off screen, not activated",
                failure?.SourceException);
        failure?.Throw();
    }

    /// <summary>
    /// Pumps this thread's dispatcher (so posted work and async continuations run) until <paramref name="done"/> is
    /// true or <paramref name="timeout"/> passes. Returns whether it came true. Call from inside <see cref="Run"/>,
    /// after installing a <see cref="DispatcherSynchronizationContext"/>.
    /// </summary>
    public static bool PumpUntil(Func<bool> done, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(10), DispatcherPriority.Background, (_, _) =>
        {
            if (done() || DateTime.UtcNow >= deadline)
                frame.Continue = false;
        }, Dispatcher.CurrentDispatcher);
        Dispatcher.PushFrame(frame);
        timer.Stop();
        return done();
    }
}
