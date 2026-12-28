using System.Text.Json;
using PreySense.Core.Configuration;

namespace PreySense.Tests;

[TestClass]
public class ConfigurationPersistenceHardeningTests
{
    private string _dir = null!;
    private string _path = null!;

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "PreySensePersist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, ConfigurationService.ConfigFileName);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [TestMethod]
    public void ScheduleUpdate_CoalescesThenFlushPersists()
    {
        var service = new ConfigurationService(_path, coalesceDelay: TimeSpan.FromMilliseconds(50));
        service.ScheduleUpdate(c => c.General.Language = "es-ES");
        service.ScheduleUpdate(c => c.General.Language = "fr-FR");
        Assert.AreEqual("fr-FR", service.GetCurrent().General.Language);
        var result = service.Flush();
        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual("fr-FR", new ConfigurationService(_path).GetCurrent().General.Language);
    }

    [TestMethod]
    public void FailedPersist_LeavesExistingFileIntact()
    {
        var service = new ConfigurationService(_path);
        service.Update(c => c.General.Language = "zh-CN");
        string before = File.ReadAllText(_path);
        Assert.Throws<ArgumentOutOfRangeException>(() => service.Update(c => c.Session.ActivePowerMode = 99));
        Assert.AreEqual(before, File.ReadAllText(_path));
    }

    [TestMethod]
    public void DurableUpdate_ThrowsOnLockedFileWithoutAcceptingInMemory()
    {
        var service = new ConfigurationService(_path);
        service.Update(c => c.General.Language = "en-US");
        using var locked = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Throws<IOException>(() => service.Update(c => c.General.Language = "zh-CN"));
        Assert.AreEqual("en-US", service.GetCurrent().General.Language);
    }

    [TestMethod]
    public void SessionAcAndBatteryModes_AreValidated()
    {
        var service = new ConfigurationService(_path);
        Assert.Throws<ArgumentOutOfRangeException>(() => service.Update(c => c.Session.AcPowerMode = 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => service.Update(c => c.Session.BatteryPowerMode = 3));
    }

    [TestMethod]
    public void CloneRoundTrip_PreservesGeneralTheme()
    {
        var service = new ConfigurationService(_path);
        service.Update(c => c.General.Theme = ApplicationTheme.Charcoal);
        var loaded = service.Reload();
        Assert.AreEqual(ApplicationTheme.Charcoal, loaded.General.Theme);
    }

    [TestMethod]
    public void OrphanTempFiles_AreRemovedOnConstruct()
    {
        File.WriteAllText(Path.Combine(_dir, ConfigurationService.ConfigFileName + ".deadbeef.tmp"), "{}");
        File.WriteAllText(_path, """{"SchemaVersion":4}""");
        _ = new ConfigurationService(_path);
        Assert.IsEmpty(Directory.GetFiles(_dir, ConfigurationService.ConfigFileName + ".*.tmp"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConfigurationChanged_FiresForAcceptAndPersist(bool unchanged)
    {
        using var service = new ConfigurationService(_path);
        service.Update(c => c.Overlay.ScalePercent = 100);
        long previous = service.PersistedRevision;
        var changes = new List<ConfigurationChangeEventArgs>();
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ConfigurationChanged += (_, e) =>
        {
            changes.Add(e);
            if (e.Kind == ConfigurationPersistKind.Persisted) persisted.SetResult();
        };
        service.Update(c => c.Overlay.ScalePercent = unchanged ? 100 : 110);
        await persisted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.HasCount(2, changes);
        Assert.AreEqual(ConfigurationPersistKind.AcceptedInMemory, changes[0].Kind);
        Assert.AreEqual(ConfigurationPersistKind.Persisted, changes[1].Kind);
        Assert.AreEqual(previous, changes[0].PersistedRevision);
        Assert.AreEqual(service.Revision, changes[0].Revision);
        Assert.AreEqual(service.Revision, changes[1].PersistedRevision);
        Assert.AreNotSame(changes[0].Snapshot, changes[1].Snapshot);
    }

    [TestMethod]
    public void FailedCoalescedSave_StaysPendingAndReportsPersistFailed()
    {
        var service = new ConfigurationService(_path, coalesceDelay: TimeSpan.FromMilliseconds(30));
        service.Update(c => c.General.Language = "en-US");
        int failed = 0;
        service.ConfigurationChanged += (_, e) =>
        {
            if (e.Kind == ConfigurationPersistKind.PersistFailed) Interlocked.Increment(ref failed);
        };

        // Exclusive lock so File.Replace cannot succeed (FileShare.Read is insufficient on some CI runners).
        using (var locked = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            service.ScheduleUpdate(c => c.General.Language = "zh-CN");
            var start = DateTime.UtcNow;
            while (DateTime.UtcNow - start < TimeSpan.FromSeconds(5) && Volatile.Read(ref failed) < 1)
                Thread.Sleep(20);
            Assert.IsGreaterThanOrEqualTo(1, Volatile.Read(ref failed));
            Assert.AreEqual("zh-CN", service.GetCurrent().General.Language);
            Assert.IsGreaterThan(0, service.PersistedRevision);
            Assert.IsGreaterThan(service.PersistedRevision, service.Revision);
        }

        var flushed = service.Flush();
        Assert.IsTrue(flushed.Succeeded);
        Assert.AreEqual("zh-CN", new ConfigurationService(_path).GetCurrent().General.Language);
    }

    [TestMethod]
    public void Shutdown_FlushesPendingCoalescedUpdates()
    {
        var service = new ConfigurationService(_path, coalesceDelay: TimeSpan.FromSeconds(30));
        service.ScheduleUpdate(c => c.Battery.ChargeLimitEnabled = false);
        var result = service.Shutdown();
        Assert.IsTrue(result.Succeeded);
        Assert.IsFalse(new ConfigurationService(_path).GetCurrent().Battery.ChargeLimitEnabled);
    }

    [TestMethod]
    public void Shutdown_IsIdempotent_BlocksLateWrites_AndAllowsSafeFlush()
    {
        var service = new ConfigurationService(_path, coalesceDelay: TimeSpan.FromSeconds(30));
        service.ScheduleUpdate(c => c.General.Language = "es-ES");

        var first = service.Shutdown();
        Assert.IsTrue(first.Succeeded);
        Assert.IsFalse(first.SkippedUnchanged);

        var second = service.Shutdown();
        Assert.IsTrue(second.Succeeded);
        Assert.IsTrue(second.SkippedUnchanged);

        var lateFlush = service.Flush();
        Assert.IsTrue(lateFlush.Succeeded);
        Assert.IsTrue(lateFlush.SkippedUnchanged);

        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            service.ScheduleUpdate(c => c.General.Language = "fr-FR"));
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            service.Commit(c => c.General.Language = "fr-FR"));

        Assert.AreEqual("es-ES", new ConfigurationService(_path).GetCurrent().General.Language);
    }

    [TestMethod]
    public void ConcurrentUpdates_DoNotDropUnrelatedChanges()
    {
        var service = new ConfigurationService(_path);
        Exception? error = null;
        var language = Task.Run(() =>
        {
            try { for (int i = 0; i < 40; i++) service.Update(c => c.General.Language = "fr-FR"); }
            catch (Exception ex) { Interlocked.CompareExchange(ref error, ex, null); }
        });
        var theme = Task.Run(() =>
        {
            try { for (int i = 0; i < 40; i++) service.Update(c => c.General.Theme = ApplicationTheme.Nord); }
            catch (Exception ex) { Interlocked.CompareExchange(ref error, ex, null); }
        });
        Task.WaitAll(language, theme);
        Assert.IsNull(error);
        var current = service.GetCurrent();
        Assert.AreEqual("fr-FR", current.General.Language);
        Assert.AreEqual(ApplicationTheme.Nord, current.General.Theme);
    }

    [TestMethod]
    public void NewConfiguration_DefaultsToGraphiteAndRetainsTrueBlackDark()
    {
        var service = new ConfigurationService(_path);
        Assert.AreEqual(ApplicationTheme.Graphite, service.GetCurrent().General.Theme);
        Assert.AreEqual("#000000", ThemePalettes.Application(ApplicationTheme.Dark).Background);
        Assert.AreEqual("#0C0D10", ThemePalettes.Application(ApplicationTheme.Charcoal).Background);
    }

    [TestMethod]
    public void UpdateCore_IsolatesSnapshotsAndRecoversOnFailedDurableWrite()
    {
        var service = new ConfigurationService(_path);

        PreySenseConfig? capturedDraft = null;
        service.Update(c =>
        {
            c.General.Language = "fr-FR";
            capturedDraft = c;
        });

        // Mutating the captured draft after Update() returns must not affect the stored snapshot.
        capturedDraft!.General.Language = "es-ES";
        capturedDraft.Tuning.Balanced.CpuPl1Watts = 99;
        var current = service.GetCurrent();
        Assert.AreEqual("fr-FR", current.General.Language);
        Assert.AreNotEqual(99, current.Tuning.Balanced.CpuPl1Watts);

        // Failed durable write while file is locked must leave the stored settings intact.
        using (File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<IOException>(() => service.Update(c =>
            {
                c.General.Language = "zh-CN";
            }));
        }

        var recovered = service.GetCurrent();
        Assert.AreEqual("fr-FR", recovered.General.Language);
    }
}
