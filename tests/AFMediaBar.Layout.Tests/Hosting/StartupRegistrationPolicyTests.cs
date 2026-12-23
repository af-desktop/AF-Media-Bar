// 验证 StartupApproved\Run 审批状态字节识别与用户主动启用时的字节重置，不触碰真实注册表。
using AFMediaBar.Classes.Services;
using AFMediaBar.Classes.Settings;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AFMediaBar.Layout.Tests;

/// <summary>开机自启审批状态的奇偶位识别与恢复回归。</summary>
[TestClass]
[DoNotParallelize]
public sealed class StartupRegistrationPolicyTests
{
    [TestMethod]
    public void IsStartupApprovedRecognizesAllStandardEnableAndDisableBytes()
    {
        Assert.IsTrue(StartupRegistrationPolicy.IsStartupApproved(null));
        Assert.IsTrue(StartupRegistrationPolicy.IsStartupApproved(MakeApproval(0x00)));
        Assert.IsTrue(StartupRegistrationPolicy.IsStartupApproved(MakeApproval(0x02)));
        Assert.IsTrue(StartupRegistrationPolicy.IsStartupApproved(MakeApproval(0x06)));

        Assert.IsFalse(StartupRegistrationPolicy.IsStartupApproved(MakeApproval(0x01)));
        Assert.IsFalse(StartupRegistrationPolicy.IsStartupApproved(MakeApproval(0x03)));
        Assert.IsFalse(StartupRegistrationPolicy.IsStartupApproved(MakeApproval(0x07)));
    }

    [TestMethod]
    public void IsStartupApprovedRejectsMalformedOrUnknownApprovals()
    {
        Assert.IsNull(StartupRegistrationPolicy.IsStartupApproved(new byte[8]));
        Assert.IsNull(StartupRegistrationPolicy.IsStartupApproved(new byte[] { 0x01, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }));
        Assert.IsNull(StartupRegistrationPolicy.IsStartupApproved(MakeApproval(0x04)));
        Assert.IsNull(StartupRegistrationPolicy.IsStartupApproved(MakeApproval(0xFF)));
        Assert.IsNull(StartupRegistrationPolicy.IsStartupApproved("02"));
    }

    [TestMethod]
    public void BuildEnabledApprovalClearsTimestampForDisabledRecordsIncluding0x01()
    {
        var from01 = StartupRegistrationPolicy.BuildEnabledApproval(MakeApproval(0x01, 0x48));
        Assert.IsNotNull(from01);
        CollectionAssert.AreEqual(MakeApproval(0x02), from01);

        var from03 = StartupRegistrationPolicy.BuildEnabledApproval(MakeApproval(0x03, 0x22));
        Assert.IsNotNull(from03);
        CollectionAssert.AreEqual(MakeApproval(0x02), from03);

        var from07 = StartupRegistrationPolicy.BuildEnabledApproval(MakeApproval(0x07, 0x33));
        Assert.IsNotNull(from07);
        CollectionAssert.AreEqual(MakeApproval(0x06), from07);

        Assert.IsNull(StartupRegistrationPolicy.BuildEnabledApproval(MakeApproval(0x00)));
        Assert.IsNull(StartupRegistrationPolicy.BuildEnabledApproval(MakeApproval(0x02)));
        Assert.IsNull(StartupRegistrationPolicy.BuildEnabledApproval(MakeApproval(0x06)));
        Assert.IsNull(StartupRegistrationPolicy.BuildEnabledApproval(MakeApproval(0x04)));
        Assert.IsNull(StartupRegistrationPolicy.BuildEnabledApproval(null));
    }

    [TestMethod]
    public void ServiceRecoversFrom0x01DisabledStateWhenUserEnablesStartup()
    {
        var previous = SettingsManager.Current;
        try
        {
            var approval = MakeApproval(0x01, 0x48);
            using var service = new StartupRegistrationService(
                applyRegistration: (enabled, userAsked) =>
                {
                    if (enabled && userAsked && StartupRegistrationPolicy.BuildEnabledApproval(approval) is { } restored)
                        approval = restored;
                    return null;
                },
                readRegistration: () => StartupRegistrationPolicy.IsStartupApproved(approval));

            SettingsManager.Current = new AppSettings { LaunchAtStartup = true };
            service.Start();
            Assert.IsFalse(service.RegistrationStateUnknown);
            Assert.IsFalse(SettingsManager.Current.LaunchAtStartup);

            service.SetLaunchAtStartup(true);
            Assert.IsFalse(service.RegistrationStateUnknown);
            Assert.IsTrue(SettingsManager.Current.LaunchAtStartup);
            Assert.AreEqual((byte)0x02, approval[0]);
            Assert.AreEqual((byte)0x00, approval[4]);
        }
        finally
        {
            SettingsManager.Current = previous;
        }
    }

    private static byte[] MakeApproval(byte status, byte timestampByte = 0)
        => [status, 0, 0, 0, timestampByte, 0, 0, 0, 0, 0, 0, 0];
}
