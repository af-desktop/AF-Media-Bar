// 验证音频端点 GUID 在系统/驱动升级后的保守自动迁移、重复清理与防误迁边界。
using AFMediaBar.Classes.Models;
using AFMediaBar.Classes.Services.Audio;
using AFMediaBar.Classes.Settings;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AFMediaBar.Layout.Tests;

/// <summary>音频设备 GUID 跨更新迁移策略回归。</summary>
[TestClass]
public sealed class AudioDeviceMigrationTests
{
    [TestMethod]
    public void MigratesBlacklistOrderAndAliasInPlaceAndIsIdempotent()
    {
        var settings = new AudioDeviceSettings
        {
            OutputBlacklist = [new("old-line", "Line 1 (Virtual Audio Cable)")],
            Preferences =
            [
                new(AudioDeviceDirection.Output, "old-speakers", "Speakers") { Alias = "Main" },
                new(AudioDeviceDirection.Output, "old-line", "Line 1 (Virtual Audio Cable)") { Alias = "Cable" }
            ]
        };

        var currentOs = new AudioDeviceSnapshot[]
        {
            new("new-speakers", "Speakers"),
            new("new-line", "Line 1 (Virtual Audio Cable)")
        };

        var (migrated, changed) = AudioDeviceMigrationPolicy.Reconcile(settings, AudioDeviceDirection.Output, currentOs);

        Assert.IsTrue(changed);
        Assert.AreEqual(1, migrated.OutputBlacklist.Count);
        Assert.AreEqual("new-line", migrated.OutputBlacklist[0].EndpointId);
        Assert.IsFalse(migrated.IsAllowed(AudioDeviceDirection.Output, "new-line"));
        Assert.IsTrue(migrated.IsAllowed(AudioDeviceDirection.Output, "new-speakers"));
        Assert.AreEqual("new-speakers", migrated.Preferences[0].EndpointId);
        Assert.AreEqual("Main", migrated.Preferences[0].Alias);
        Assert.AreEqual("new-line", migrated.Preferences[1].EndpointId);
        Assert.AreEqual("Cable", migrated.Preferences[1].Alias);

        var (second, changedAgain) = AudioDeviceMigrationPolicy.Reconcile(migrated, AudioDeviceDirection.Output, currentOs);
        Assert.IsFalse(changedAgain);
        Assert.AreEqual(migrated.OutputBlacklist.Count, second.OutputBlacklist.Count);
    }

    [TestMethod]
    public void CollapsesMultipleDefunctHistoricalEntriesIntoSingleCurrentGuid()
    {
        var settings = new AudioDeviceSettings
        {
            OutputBlacklist =
            [
                new("gen1", "27G1R (HD Audio Driver for Display Audio)"),
                new("gen2", "27G1R (HD Audio Driver for Display Audio)"),
                new("gen3", "27G1R (HD Audio Driver for Display Audio)")
            ],
            Preferences =
            [
                new(AudioDeviceDirection.Output, "gen1", "27G1R (HD Audio Driver for Display Audio)"),
                new(AudioDeviceDirection.Output, "gen2", "27G1R (HD Audio Driver for Display Audio)") { Alias = "Monitor" },
                new(AudioDeviceDirection.Output, "gen3", "27G1R (HD Audio Driver for Display Audio)")
            ]
        };

        var (migrated, changed) = AudioDeviceMigrationPolicy.Reconcile(
            settings,
            AudioDeviceDirection.Output,
            [new("gen4", "27G1R (HD Audio Driver for Display Audio)")]);

        Assert.IsTrue(changed);
        Assert.AreEqual(1, migrated.OutputBlacklist.Count);
        Assert.AreEqual("gen4", migrated.OutputBlacklist[0].EndpointId);
        Assert.AreEqual(1, migrated.Preferences.Count);
        Assert.AreEqual("gen4", migrated.Preferences[0].EndpointId);
        Assert.AreEqual("Monitor", migrated.Preferences[0].Alias);
    }

    [TestMethod]
    public void DoesNotMigrateWhenOldGuidStillExistsInOsOrSystemNameIsAmbiguous()
    {
        var settings = new AudioDeviceSettings
        {
            OutputBlacklist =
            [
                new("unplugged-old", "USB Headset"),
                new("dup-old", "Generic Audio")
            ],
            Preferences =
            [
                new(AudioDeviceDirection.Output, "unplugged-old", "USB Headset"),
                new(AudioDeviceDirection.Output, "dup-old", "Generic Audio")
            ]
        };

        var currentOs = new AudioDeviceSnapshot[]
        {
            new("unplugged-old", "USB Headset"),
            new("unplugged-new", "USB Headset"),
            new("dup-a", "Generic Audio"),
            new("dup-b", "Generic Audio")
        };

        var (migrated, changed) = AudioDeviceMigrationPolicy.Reconcile(settings, AudioDeviceDirection.Output, currentOs);
        Assert.IsFalse(changed);
        Assert.IsFalse(migrated.IsAllowed(AudioDeviceDirection.Output, "unplugged-old"));
        Assert.IsTrue(migrated.IsAllowed(AudioDeviceDirection.Output, "unplugged-new"));
        Assert.IsFalse(migrated.IsAllowed(AudioDeviceDirection.Output, "dup-old"));
        Assert.IsTrue(migrated.IsAllowed(AudioDeviceDirection.Output, "dup-a"));
    }

    [TestMethod]
    public void ReconcileRespectsDirectionAndDoesNotReBlacklistAlreadyKnownAllowedEndpoint()
    {
        var settings = new AudioDeviceSettings
        {
            OutputBlacklist = [new("old-out", "Shared Name")],
            InputBlacklist = [new("old-in", "Shared Name")],
            Preferences = [new(AudioDeviceDirection.Output, "new-out", "Shared Name")]
        };

        var (migrated, changed) = AudioDeviceMigrationPolicy.Reconcile(
            settings,
            AudioDeviceDirection.Output,
            [new("new-out", "Shared Name")]);

        Assert.IsFalse(changed);
        Assert.IsTrue(migrated.IsAllowed(AudioDeviceDirection.Output, "new-out"));
        Assert.IsFalse(migrated.IsAllowed(AudioDeviceDirection.Output, "old-out"));
        Assert.IsFalse(migrated.IsAllowed(AudioDeviceDirection.Input, "old-in"));
    }

    [TestMethod]
    public void PrunesStaleBlacklistDuplicatesWhenNewGuidIsAlreadyBlacklisted()
    {
        var settings = new AudioDeviceSettings
        {
            OutputBlacklist =
            [
                new("old-1", "Line 1 (Virtual Audio Cable)"),
                new("old-2", "Line 1 (Virtual Audio Cable)"),
                new("current", "Line 1 (Virtual Audio Cable)")
            ],
            Preferences =
            [
                new(AudioDeviceDirection.Output, "old-1", "Line 1 (Virtual Audio Cable)") { Alias = "MyCable" },
                new(AudioDeviceDirection.Output, "current", "Line 1 (Virtual Audio Cable)")
            ]
        };

        var (migrated, changed) = AudioDeviceMigrationPolicy.Reconcile(
            settings,
            AudioDeviceDirection.Output,
            [new("current", "Line 1 (Virtual Audio Cable)")]);

        Assert.IsTrue(changed);
        Assert.AreEqual(1, migrated.OutputBlacklist.Count);
        Assert.AreEqual("current", migrated.OutputBlacklist[0].EndpointId);
        Assert.AreEqual(1, migrated.Preferences.Count);
        Assert.AreEqual("current", migrated.Preferences[0].EndpointId);
        Assert.AreEqual("MyCable", migrated.Preferences[0].Alias);
    }
}
