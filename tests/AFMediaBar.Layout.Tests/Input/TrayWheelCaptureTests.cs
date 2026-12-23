// 验证托盘滚轮跨源去重、卡死按压状态免疫、时钟微偏与指针离开边界；不安装全局钩子，不发送系统输入。
using System.Reflection;
using AFMediaBar.Classes.Models;
using AFMediaBar.Classes.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AFMediaBar.Layout.Tests;

[TestClass]
public sealed class TrayWheelCaptureTests
{
    [TestMethod]
    public void DeduplicatorCancelsCrossSourceDuplicateInEitherOrderWithoutDroppingRapidScrolls()
    {
        var dedup = new TrayWheelDeduplicator();

        // HoverHook 先到、RawInput 后到：同一格只放行一次。
        Assert.IsTrue(dedup.Accept(TrayWheelSource.HoverHook, 120, 1000));
        Assert.IsFalse(dedup.Accept(TrayWheelSource.RawInput, 120, 1002));

        // 紧接着高速滚轮第二格：同一源连续到达必须全部放行。
        Assert.IsTrue(dedup.Accept(TrayWheelSource.HoverHook, 120, 1015));
        Assert.IsTrue(dedup.Accept(TrayWheelSource.HoverHook, 120, 1025));
        Assert.IsFalse(dedup.Accept(TrayWheelSource.RawInput, 120, 1026));
        Assert.IsFalse(dedup.Accept(TrayWheelSource.RawInput, 120, 1027));

        // RawInput 先到、HoverHook 后到：同样 1:1 抵消。
        Assert.IsTrue(dedup.Accept(TrayWheelSource.RawInput, -120, 2000));
        Assert.IsFalse(dedup.Accept(TrayWheelSource.HoverHook, -120, 2005));

        // 超出窗口或方向不同不抵消。
        Assert.IsTrue(dedup.Accept(TrayWheelSource.HoverHook, 120, 3000));
        Assert.IsTrue(dedup.Accept(TrayWheelSource.RawInput, -120, 3005));
        Assert.IsTrue(dedup.Accept(TrayWheelSource.RawInput, 120, 3060));

        // 32 位 TickCount 回绕边界下仍能正常去重。
        Assert.IsTrue(dedup.Accept(TrayWheelSource.HoverHook, 120, uint.MaxValue - 5));
        Assert.IsFalse(dedup.Accept(TrayWheelSource.RawInput, 120, 5));
    }

    [TestMethod]
    public void TrayWheelUsesLivePhysicalButtonsSoMissedButtonUpDoesNotBlockScroll()
    {
        StaTest.Run(dispatcher =>
        {
            var bounds = new TrayIconBounds(1700, 1040, 1732, 1072);
            var cursor = (X: 1716, Y: 1056);
            using var monitor = new NativeMouseInputMonitor(
                null!,
                dispatcher,
                isKeyDown: _ => false,
                getTrayBounds: () => bounds,
                getCursorPos: () => cursor);

            var received = new List<TrayWheelEventArgs>();
            monitor.WheelChanged += (_, args) => received.Add(args);

            var now = unchecked((uint)Environment.TickCount);
            SetMinimumInputTime(monitor, unchecked(now - 60_000));

            // 模拟前一次点击进入提权窗口后丢失左键松键包，紧接着在托盘图标上普通滚轮。
            InvokeOnRawMouse(monitor, new RawMousePacket(new IntPtr(1), 1, 0, unchecked(now - 20), 500, 500));
            InvokeOnRawMouse(monitor, new RawMousePacket(new IntPtr(1), 0x0400, 120, now, cursor.X, cursor.Y));
            Drain(monitor);

            Assert.AreEqual(1, received.Count);
            Assert.AreEqual(120, received[0].Delta);
            Assert.IsFalse(received[0].IsLeftButtonDown, "物理左键未按下时，丢失的松键包不得把普通滚轮误判成左键组合手势。");
            Assert.IsFalse(received[0].IsRightButtonDown);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void HoverHookFallbackDeliversOnceAndDeduplicatesMatchingRawWheel()
    {
        StaTest.Run(dispatcher =>
        {
            var bounds = new TrayIconBounds(1700, 1040, 1732, 1072);
            var cursor = (X: 1716, Y: 1056);
            using var monitor = new NativeMouseInputMonitor(
                null!,
                dispatcher,
                isKeyDown: _ => false,
                getTrayBounds: () => bounds,
                getCursorPos: () => cursor);

            var received = new List<TrayWheelEventArgs>();
            monitor.WheelChanged += (_, args) => received.Add(args);

            var now = unchecked((uint)Environment.TickCount);
            SetMinimumInputTime(monitor, unchecked(now - 60_000));

            // 场景 1：仅悬停兜底收到滚轮（前台提权窗口 UIPI 阻断 Raw Input 或精确触控板）。
            monitor.OnHoverWheel(new RawMousePacket(IntPtr.Zero, 0x0400, 120, now, cursor.X, cursor.Y));
            // 场景 2：同一格在两通道同时到达时只发布一次。
            monitor.OnHoverWheel(new RawMousePacket(IntPtr.Zero, 0x0400, -120, unchecked(now + 2), cursor.X, cursor.Y));
            InvokeOnRawMouse(monitor, new RawMousePacket(new IntPtr(1), 0x0400, -120, unchecked(now + 3), cursor.X, cursor.Y));
            Drain(monitor);

            Assert.AreEqual(2, received.Count);
            Assert.AreEqual(120, received[0].Delta);
            Assert.AreEqual(-120, received[1].Delta);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public void RejectsStaleWheelAndPointerOutsideTrayBounds()
    {
        StaTest.Run(dispatcher =>
        {
            var bounds = new TrayIconBounds(1700, 1040, 1732, 1072);
            var cursor = (X: 1716, Y: 1056);
            using var monitor = new NativeMouseInputMonitor(
                null!,
                dispatcher,
                isKeyDown: _ => false,
                getTrayBounds: () => bounds,
                getCursorPos: () => cursor);

            var received = new List<TrayWheelEventArgs>();
            monitor.WheelChanged += (_, args) => received.Add(args);

            var now = unchecked((uint)Environment.TickCount);
            SetMinimumInputTime(monitor, unchecked(now - 60_000));

            // 过期超过 250ms 的滚轮丢弃。
            monitor.OnHoverWheel(new RawMousePacket(IntPtr.Zero, 0x0400, 120, unchecked(now - 400), cursor.X, cursor.Y));
            // 捕获时坐标在图标外的滚轮丢弃。
            monitor.OnHoverWheel(new RawMousePacket(IntPtr.Zero, 0x0400, 120, now, 100, 100));
            Drain(monitor);
            Assert.AreEqual(0, received.Count);

            // 指针移出托盘后，迟到排空也不得触发动作。
            monitor.OnHoverWheel(new RawMousePacket(IntPtr.Zero, 0x0400, 120, now, cursor.X, cursor.Y));
            cursor = (X: 100, Y: 100);
            Drain(monitor);
            Assert.AreEqual(0, received.Count);
            return Task.CompletedTask;
        });
    }

    private static void SetMinimumInputTime(NativeMouseInputMonitor monitor, uint value) =>
        typeof(NativeMouseInputMonitor)
            .GetField("_minimumInputTime", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(monitor, value);

    private static void InvokeOnRawMouse(NativeMouseInputMonitor monitor, RawMousePacket packet) =>
        typeof(NativeMouseInputMonitor)
            .GetMethod("OnRawMouse", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(monitor, [packet]);

    private static void Drain(NativeMouseInputMonitor monitor) =>
        typeof(NativeMouseInputMonitor)
            .GetMethod("DrainNotifications", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(monitor, null);
}
