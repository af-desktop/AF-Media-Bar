// 使用测试自有 HWND 验证 UIA 不将媒体栏自身当作任务栏占用；窗口和探测器由测试释放。
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using AFMediaBar.Classes.Models.Layout;
using AFMediaBar.Classes.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static AFMediaBar.Classes.Interop.NativeMethods;

namespace AFMediaBar.Layout.Tests;

[TestClass]
[TestCategory("Native")]
[DoNotParallelize]
public sealed class TaskbarProbeSelfExclusionTests
{
    [TestMethod]
    public async Task OwnInteractiveDescendantsDoNotConsumeVerticalTaskbarSpace()
    {
        if (await NativeTestProcess.RunIfNeededAsync(typeof(TaskbarProbeSelfExclusionTests).FullName + "." +
            nameof(OwnInteractiveDescendantsDoNotConsumeVerticalTaskbarSpace))) return;
        StaTest.Run(async dispatcher =>
        {
            var button = new Button { Width = 36, Height = 120, Content = "Own media control" };
            var window = new Window
            {
                Width = 48,
                Height = 600,
                Left = 20,
                Top = 20,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = button
            };
            using var probe = new TaskbarOccupiedAreaProbe();
            try
            {
                window.Show();
                await dispatcher.InvokeAsync(() => window.UpdateLayout(),
                    System.Windows.Threading.DispatcherPriority.ContextIdle);
                var handle = new WindowInteropHelper(window).Handle;
                Assert.IsTrue(GetWindowRect(handle, out var rect));
                var result = new TaskCompletionSource<IReadOnlyList<TaskbarPrimaryRange>>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                probe.Start(handle, rect, LayoutOrientation.Vertical, 1, 0,
                    ranges => result.TrySetResult(ranges), () => result.TrySetException(new Exception("Probe failed.")));
                var ranges = await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
                CollectionAssert.AreEqual(new[] { new TaskbarPrimaryRange(0, rect.Bottom - rect.Top) }, ranges.ToArray(),
                    "Showing the bar's own buttons must not subtract the bar from its next safe range.");
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public async Task RepeatedRealTaskbarProbesKeepPrivateMemoryBounded()
    {
        if (await NativeTestProcess.RunIfNeededAsync(typeof(TaskbarProbeSelfExclusionTests).FullName + "." +
            nameof(RepeatedRealTaskbarProbesKeepPrivateMemoryBounded))) return;

        var taskbarHandle = FindWindow("Shell_TrayWnd", null);
        RECT rect = default;
        if (taskbarHandle == IntPtr.Zero || !GetWindowRect(taskbarHandle, out rect))
            Assert.Inconclusive("Shell_TrayWnd is unavailable in this environment.");

        using var probe = new TaskbarOccupiedAreaProbe();
        async Task<IReadOnlyList<TaskbarPrimaryRange>> ProbeOnceAsync()
        {
            var tcs = new TaskCompletionSource<IReadOnlyList<TaskbarPrimaryRange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            probe.Start(taskbarHandle, rect, LayoutOrientation.Horizontal, 1, 0,
                ranges => tcs.TrySetResult(ranges),
                () => tcs.TrySetResult([]));
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // Warmup so COM/UIA DLLs and one-time caches settle before measuring.
        IReadOnlyList<TaskbarPrimaryRange> lastRanges = [];
        for (var i = 0; i < 20; i++)
            lastRanges = await ProbeOnceAsync();

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        process.Refresh();
        var baselinePrivateBytes = process.PrivateMemorySize64;
        var baselineHandles = process.HandleCount;

        for (var i = 0; i < 200; i++)
            lastRanges = await ProbeOnceAsync();

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        process.Refresh();
        var deltaPrivateMb = (process.PrivateMemorySize64 - baselinePrivateBytes) / 1048576.0;
        var deltaHandles = process.HandleCount - baselineHandles;

        Console.WriteLine($"200 real taskbar probes: baseline={baselinePrivateBytes / 1048576.0:F2} MB, delta={deltaPrivateMb:+0.00;-0.00} MB, handlesDelta={deltaHandles:+0;-0}, freeRanges={lastRanges.Count}");
        Assert.IsTrue(lastRanges.Count > 0, "Expected at least one safe range on Shell_TrayWnd.");
        Assert.IsTrue(deltaPrivateMb < 8.0,
            $"200 taskbar UIA probes grew PrivateMemorySize64 by {deltaPrivateMb:F2} MB (handles delta={deltaHandles}).");
    }
}
