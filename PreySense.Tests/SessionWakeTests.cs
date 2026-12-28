using PreySense.Core.Services;
using PreySense.Frontend.Services;
using PreySense.Frontend.ViewModels;

namespace PreySense.Tests;

[TestClass]
[TestCategory("UI")]
[DoNotParallelize]
public class SessionWakeTests
{
    [TestMethod]
    public async Task BackgroundWakeWaitsForUserAndDuplicateNotificationsDoNotQueueAgain()
    {
        Task resume = Task.CompletedTask;
        WpfTestApplication.Invoke(() =>
        {
            using var vm = new MainViewModel(new MockHardwareService());
            Task initial = vm.SessionResumeTask;
            vm.OnSessionDisplayChanged(0);
            vm.OnSessionPowerChanged(SessionPowerEvent.Suspend);
            vm.OnSessionPowerChanged(SessionPowerEvent.ResumeAutomatic);
            vm.OnSessionPowerChanged(SessionPowerEvent.ResumeAutomatic);
            Assert.AreSame(initial, vm.SessionResumeTask);

            vm.OnSessionDisplayChanged(1);
            resume = vm.SessionResumeTask;
            Assert.AreNotSame(initial, resume);
            vm.OnSessionPowerChanged(SessionPowerEvent.ResumeInteractive);
            Assert.AreSame(resume, vm.SessionResumeTask);

            // A second suspend invalidates the queued restore before the dispatcher runs it.
            vm.OnSessionPowerChanged(SessionPowerEvent.Suspend);
        });
        await resume.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
